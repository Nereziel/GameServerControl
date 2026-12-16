# GameServerControl - Windows installer / updater (Agent + API + Web UI + optional tray helper).
#
# Run from ordinary PowerShell after downloading GameServerControl-Install-Windows.ps1
# and verifying it against the SHA256SUMS asset from the same GitHub Release.
# The installer requests UAC automatically before installing/updating Windows services.
#
# Release artifacts are self-contained. No preinstalled .NET runtime is required.
#
# Override variables:
#   $env:GSC_REPO       - owner/name (default: Nereziel/GameServerControl)
#   $env:GSC_INSTALL    - install root (default: C:\GameServerControl)
#   $env:GSC_VERSION    - pin a tag like v1.1.0 (default: latest)
#   $env:GSC_SILENT_UPDATE - when set, skip interactive shortcut/token/tray replacement output
#   $env:GSC_FROM_TRAY  - internal: updater was started by the tray helper

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$isElevated = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)

$repo      = if ($env:GSC_REPO) { $env:GSC_REPO } else { 'Nereziel/GameServerControl' }
$installRt = if ($env:GSC_INSTALL) { $env:GSC_INSTALL } else { 'C:\GameServerControl' }
$agentDir  = Join-Path $installRt 'Agent'
$previousAgentDir = Join-Path $installRt 'Agent.previous'
$runnerDir = Join-Path $installRt 'Runner'
$previousRunnerDir = Join-Path $installRt 'Runner.previous'
$runnerExe = Join-Path $runnerDir 'GameServerControl.Runner.exe'
$trayDir   = Join-Path $installRt 'Tray'
$trayExe   = Join-Path $trayDir 'GameServerControl.Tray.exe'
$legacyClientDir = Join-Path $installRt 'Client'
$pinnedTag = $env:GSC_VERSION
$svcName   = 'GameServerControlAgent'
$silentUpdate = -not [string]::IsNullOrWhiteSpace($env:GSC_SILENT_UPDATE)
$fromTray = -not [string]::IsNullOrWhiteSpace($env:GSC_FROM_TRAY)
$hadPreviousAgent = $false
$hadPreviousRunner = $false
$runningRunnerServiceNames = @()
$agentWasRunning = $false
$servicesTouched = $false
$agentSwapStarted = $false
$runnerSwapStarted = $false
$serviceConfigChanged = $false
$previousService = $null
$updateHealthTokenPath = $null
$tmpRoot = $null

function Write-Step($msg) { Write-Host ''; Write-Host "==> $msg" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "    OK: $msg" -ForegroundColor Green }
function Write-Skip($msg) { Write-Host "    -- $msg" -ForegroundColor DarkGray }
function Write-Warn2($msg){ Write-Host "    !! $msg" -ForegroundColor Yellow }

function Get-ExpectedSha256 {
    param(
        [Parameter(Mandatory = $true)][string]$ManifestPath,
        [Parameter(Mandatory = $true)][string]$AssetName
    )
    $found = @()
    foreach ($line in Get-Content -LiteralPath $ManifestPath) {
        if ($line -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
            $name = $Matches[2].Trim()
            if ($name -eq $AssetName) { $found += $Matches[1].ToUpperInvariant() }
        }
    }
    if ($found.Count -ne 1) {
        throw "SHA256SUMS must contain exactly one checksum for $AssetName; found $($found.Count)."
    }
    return $found[0]
}

function Assert-ReleaseAssetHash {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$AssetName,
        [Parameter(Mandatory = $true)][string]$ManifestPath
    )
    $expected = Get-ExpectedSha256 -ManifestPath $ManifestPath -AssetName $AssetName
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actual -ne $expected) {
        throw "SHA-256 verification failed for $AssetName. Expected $expected but downloaded $actual."
    }
}

# Preserve the failed candidate and restore the old directory using exact
# same-volume renames. Never delete a possibly useful previous payload.
function Restore-PreviousPayload {
    param([string]$Current, [string]$Previous, [string]$Failed)
    $old = Get-Item -LiteralPath $Previous -Force -ErrorAction Stop
    if (-not $old.PSIsContainer -or ($old.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Invalid previous payload: $Previous"
    }
    if (Test-Path -LiteralPath $Failed) { throw "Failed-payload destination already exists: $Failed" }
    $item = Get-Item -LiteralPath $Current -Force -ErrorAction SilentlyContinue
    if ($null -ne $item) {
        if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Invalid replacement payload: $Current"
        }
        [IO.Directory]::Move($Current, $Failed)
    }
    [IO.Directory]::Move($Previous, $Current)
}

function Assert-PreviousPayloadAbsent {
    param([string]$Path)
    try { $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop }
    catch [System.Management.Automation.ItemNotFoundException] { return }
    throw "Unresolved previous payload exists at $($item.FullName). Inspect/recover it before retrying; it will not be deleted."
}

# Privileged scripts/payload roots must not be writable or replaceable by
# ordinary accounts. Ancestors may permit creating other children (e.g.
# ProgramData), but not deleting/replacing existing path components.
function Assert-TrustedUpdatePath {
    param([string]$Path, [switch]$File, [switch]$AncestorOnly)
    if (-not [IO.Path]::IsPathRooted($Path)) { throw "Updater path must be absolute: $Path" }
    $current = [IO.Path]::GetFullPath($Path)
    if ([IO.Path]::GetPathRoot($current) -notmatch '^[A-Za-z]:\\$') {
        throw 'Updater requires a local drive path.'
    }
    $trusted = @('S-1-5-18','S-1-5-32-544','S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    $first = $true
    $index = 0
    while ($current) {
        $item = Get-Item -LiteralPath $current -Force -ErrorAction Stop
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
            ($first -and $File -and $item.PSIsContainer) -or
            ((-not $first -or -not $File) -and -not $item.PSIsContainer)) {
            throw "Updater path is not a plain file/directory: $current"
        }
        $acl = Get-Acl -LiteralPath $current -ErrorAction Stop
        $raw = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(), 0)
        if ($raw.Owner.Value -notin $trusted -or $null -eq $raw.DiscretionaryAcl) {
            throw "Updater path has an untrusted owner or unrestricted ACL: $current"
        }
        # GenericAll/GenericWrite, DELETE, WRITE_DAC, WRITE_OWNER,
        # DELETE_CHILD, WRITE_ATTRIBUTES, WRITE_EA; also ADD_FILE/ADD_SUBDIRECTORY
        # on the helper and direct installation directory.
        $mask = if (-not $AncestorOnly -and ($index -eq 0 -or ($File -and $index -eq 1))) { 0x500D0156 } else { 0x500D0150 }
        foreach ($ace in $raw.DiscretionaryAcl) {
            if ($ace -isnot [Security.AccessControl.CommonAce] -or $ace.IsCallback -or
                $ace.AceQualifier -notin @([Security.AccessControl.AceQualifier]::AccessAllowed,[Security.AccessControl.AceQualifier]::AccessDenied)) {
                throw "Updater path has an unsupported ACL entry: $current"
            }
            if ((([int]$ace.AceFlags) -band ([int][Security.AccessControl.AceFlags]::InheritOnly)) -ne 0) { continue }
            if ($ace.AceQualifier -eq [Security.AccessControl.AceQualifier]::AccessAllowed -and
                $ace.SecurityIdentifier.Value -notin $trusted -and ($ace.AccessMask -band $mask) -ne 0) {
                throw ("Updater path can be modified or replaced by an untrusted account: {0}; SID {1}; access mask 0x{2:X8}" -f $current, $ace.SecurityIdentifier.Value, $ace.AccessMask)
            }
        }
        $parent = [IO.Directory]::GetParent($current)
        $current = if ($null -eq $parent) { $null } else { $parent.FullName }
        $first = $false
        $index++
    }
}

# Create directories with the final protected DACL atomically, before any
# privileged bytes are downloaded/extracted. Never reuse an existing path.
function New-TrustedUpdateDirectory {
    param([string]$Path, [switch]$PublicRead, [switch]$InheritPublicRead)
    $parent = [IO.Directory]::GetParent([IO.Path]::GetFullPath($Path))
    if ($null -eq $parent) { throw 'Refusing to create a volume root.' }
    Assert-TrustedUpdatePath -Path $parent.FullName -AncestorOnly
    if (Test-Path -LiteralPath $Path) { throw "Directory already exists: $Path" }
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $acl.SetOwner($admins)
    $inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    foreach ($sid in @($admins,$system)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $sid, [Security.AccessControl.FileSystemRights]::FullControl, $inherit,
            [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow))
    }
    if ($PublicRead -or $InheritPublicRead) {
        $users = [Security.Principal.SecurityIdentifier]::new('S-1-5-11')
        $readInheritance = if ($InheritPublicRead) { $inherit } else { [Security.AccessControl.InheritanceFlags]::None }
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $users, [Security.AccessControl.FileSystemRights]::ReadAndExecute, $readInheritance,
            [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow))
    }
    $directory = [IO.DirectoryInfo]::new($Path)
    if ($PSVersionTable.PSEdition -eq 'Desktop') {
        $directory.Create($acl)
    } else {
        [IO.FileSystemAclExtensions]::Create($directory, $acl)
    }
    Assert-TrustedUpdatePath -Path $Path
}

function New-PrivateUpdateStaging {
    $parent = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
    if ([string]::IsNullOrWhiteSpace($parent)) { throw 'Cannot resolve the system Program Files directory.' }
    # ProgramData normally grants additional effective write-attribute
    # rights to ordinary users. Do not waive ancestor validation there;
    # use a protected system directory for privileged executable bytes.
    $path = Join-Path $parent ('gsc-verified-update-' + [Guid]::NewGuid().ToString('N'))
    New-TrustedUpdateDirectory -Path $path
    return $path
}

# Repair only the installation root's effective permissions if needed.
# Preserve pre-existing child inheritance as inherit-only ACEs. No recursive
# changes to game or backup directories; ordinary accounts retain root read.
function Initialize-UpdateInstallRoot {
    param([string]$Path)
    $parent = [IO.Directory]::GetParent([IO.Path]::GetFullPath($Path))
    if ($null -eq $parent) { throw 'Refusing to use a volume root as install root.' }
    Assert-TrustedUpdatePath -Path $parent.FullName -AncestorOnly
    if (-not (Test-Path -LiteralPath $Path)) {
        New-TrustedUpdateDirectory -Path $Path -PublicRead
        return
    }
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw 'Install root must be a plain local directory.'
    }
    try { Assert-TrustedUpdatePath -Path $Path; return } catch { }
    $acl = Get-Acl -LiteralPath $Path -ErrorAction Stop
    $admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $users = [Security.Principal.SecurityIdentifier]::new('S-1-5-11')
    $trusted = @($admins.Value,$system.Value,'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    # Rewrite exact ACEs, not FileSystemAccessRules: the latter normalize
    # access masks (including Synchronize) and can merge/split inheritance.
    # Preserve each child's inherited grant, but remove its effect on the root.
    $raw = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(), 0)
    if ($null -eq $raw.DiscretionaryAcl) { throw 'Refusing to repair an unrestricted installation ACL.' }
    $denies = @()
    $allows = @()
    foreach ($ace in $raw.DiscretionaryAcl) {
        if ($ace -isnot [Security.AccessControl.CommonAce] -or $ace.IsCallback -or
            $ace.AceQualifier -notin @([Security.AccessControl.AceQualifier]::AccessAllowed,[Security.AccessControl.AceQualifier]::AccessDenied)) {
            throw 'Installation root has an unsupported ACL entry.'
        }
        # Protected DACL: convert inherited ACEs into equivalent explicit ACEs.
        $flags = ([int]$ace.AceFlags) -band (-bnot ([int][Security.AccessControl.AceFlags]::Inherited))
        if ($ace.AceQualifier -eq [Security.AccessControl.AceQualifier]::AccessAllowed -and
            $ace.SecurityIdentifier.Value -notin $trusted -and
            ($flags -band ([int][Security.AccessControl.AceFlags]::InheritOnly)) -eq 0 -and
            ($ace.AccessMask -band 0x500D0156) -ne 0) {
            if (($flags -band 3) -eq 0) { continue }
            $flags = $flags -bor ([int][Security.AccessControl.AceFlags]::InheritOnly)
        }
        $entry = [Security.AccessControl.CommonAce]::new([Security.AccessControl.AceFlags]$flags,
            $ace.AceQualifier, $ace.AccessMask, $ace.SecurityIdentifier, $false, $null)
        if ($ace.AceQualifier -eq [Security.AccessControl.AceQualifier]::AccessDenied) { $denies += $entry }
        else { $allows += $entry }
    }
    foreach ($sid in @($admins,$system,$users)) {
        $rights = if ($sid -eq $users) { [int][Security.AccessControl.FileSystemRights]::ReadAndExecute -bor 0x100000 }
                  else { [int][Security.AccessControl.FileSystemRights]::FullControl }
        $allows += [Security.AccessControl.CommonAce]::new([Security.AccessControl.AceFlags]::None,
            [Security.AccessControl.AceQualifier]::AccessAllowed, $rights, $sid, $false, $null)
    }
    $dacl = [Security.AccessControl.RawAcl]::new($raw.DiscretionaryAcl.Revision, ($denies.Count + $allows.Count))
    foreach ($entry in ($denies + $allows)) { $dacl.InsertAce($dacl.Count, $entry) }
    $raw.DiscretionaryAcl = $dacl
    $raw.Owner = $admins
    $raw.SetFlags([Security.AccessControl.ControlFlags](([int]$raw.ControlFlags) -bor ([int][Security.AccessControl.ControlFlags]::DiscretionaryAclProtected)))
    $bytes = [byte[]]::new($raw.BinaryLength)
    $raw.GetBinaryForm($bytes, 0)
    $sections = [Security.AccessControl.AccessControlSections]::Access -bor [Security.AccessControl.AccessControlSections]::Owner
    $acl.SetSecurityDescriptorBinaryForm($bytes, $sections)
    Set-Acl -LiteralPath $Path -AclObject $acl -ErrorAction Stop
    Assert-TrustedUpdatePath -Path $Path
    Write-Host '    -- Repaired unsafe effective permissions on the install root only.'
}

function Write-TrustedUpdateHelper {
    param([string]$Path, [string]$Content)
    $parent = [IO.Directory]::GetParent([IO.Path]::GetFullPath($Path))
    Assert-TrustedUpdatePath -Path $parent.FullName
    $temp = Join-Path $parent.FullName ('.updater-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    $acl = [Security.AccessControl.FileSecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $users = [Security.Principal.SecurityIdentifier]::new('S-1-5-11')
    $acl.SetOwner($admins)
    foreach ($sid in @($admins,$system)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $sid,[Security.AccessControl.FileSystemRights]::FullControl,[Security.AccessControl.AccessControlType]::Allow))
    }
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        $users,[Security.AccessControl.FileSystemRights]::ReadAndExecute,[Security.AccessControl.AccessControlType]::Allow))
    try {
        # Create with the protected DACL, not a writable inherited file that
        # is fixed only after opening/writing it.
        if ($PSVersionTable.PSEdition -eq 'Desktop') {
            $stream = [IO.FileStream]::new($temp,[IO.FileMode]::CreateNew,[Security.AccessControl.FileSystemRights]::FullControl,
                [IO.FileShare]::None,4096,[IO.FileOptions]::None,$acl)
        } else {
            $stream = [IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($temp),
                [IO.FileMode]::CreateNew,[Security.AccessControl.FileSystemRights]::FullControl,
                [IO.FileShare]::None,4096,[IO.FileOptions]::None,$acl)
        }
        try {
            $writer = [IO.StreamWriter]::new($stream,[Text.UTF8Encoding]::new($true))
            try { $writer.Write($Content) } finally { $writer.Dispose() }
        } finally { $stream.Dispose() }
        Assert-TrustedUpdatePath -Path $temp -File
        try { $existing = Get-Item -LiteralPath $Path -Force -ErrorAction Stop }
        catch [System.Management.Automation.ItemNotFoundException] { $existing = $null }
        if ($null -ne $existing) {
            if ($existing.PSIsContainer -or ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Refusing to overwrite an updater reparse point or directory.'
            }
            Remove-Item -LiteralPath $Path -Force -ErrorAction Stop
        }
        # Same-directory rename retains the new protected DACL. Do not edit
        # the previous file in place or preserve its potentially unsafe ACL.
        [IO.File]::Move($temp,$Path)
        Assert-TrustedUpdatePath -Path $Path -File
    } finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force -ErrorAction SilentlyContinue } }
}

function Set-AgentDirectoryAcl {
    param([Parameter(Mandatory = $true)][string]$Path)
    # The caller expects an existing payload. Do not treat access denied as absence.

    # The privileged Agent must not load binaries or configuration writable by
    # an unelevated account. Machine-scope DPAPI is not per-user isolation.
    # Equivalent grants: SYSTEM:(OI)(CI)F and BUILTIN\Administrators:(OI)(CI)F.
    # Inspect existing ACLs first; never rewrite a descriptor already satisfying
    # this boundary. Do not recursively strip safe inheritance on every upgrade.
    $system = [System.Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $admins = [System.Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $trusted = @($system.Value, $admins.Value)
    $full = [long][System.Security.AccessControl.FileSystemRights]::FullControl
    $both = [System.Security.AccessControl.InheritanceFlags]::ObjectInherit -bor [System.Security.AccessControl.InheritanceFlags]::ContainerInherit

    function Test-AgentItemAcl {
        param($Item, $Acl, [bool]$IsRoot)
        # Do not let a later change to the install parent's ACL weaken this root.
        if ($IsRoot -and (-not $Item.PSIsContainer -or -not $Acl.AreAccessRulesProtected)) { return $false }
        if ($Acl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value -notin $trusted) {
            # An arbitrary owner could rewrite the DACL even without a write ACE.
            return $false
        }
        $effective = @{}
        $inheritable = @{}
        foreach ($sid in $trusted) { $effective[$sid] = 0L; $inheritable[$sid] = 0L }
        foreach ($rule in $Acl.GetAccessRules($true, $true, [System.Security.Principal.SecurityIdentifier])) {
            $sid = $rule.IdentityReference.Value
            if ($sid -notin $trusted -or $rule.AccessControlType -ne [System.Security.AccessControl.AccessControlType]::Allow) {
                return $false
            }
            if (($rule.PropagationFlags -band [System.Security.AccessControl.PropagationFlags]::InheritOnly) -eq 0) {
                $effective[$sid] = $effective[$sid] -bor [long]$rule.FileSystemRights
            }
            if (($rule.InheritanceFlags -band $both) -eq $both -and
                ($rule.PropagationFlags -band [System.Security.AccessControl.PropagationFlags]::NoPropagateInherit) -eq 0) {
                $inheritable[$sid] = $inheritable[$sid] -bor [long]$rule.FileSystemRights
            }
        }
        foreach ($sid in $trusted) {
            if (($effective[$sid] -band $full) -ne $full) { return $false }
            if ($Item.PSIsContainer -and ($inheritable[$sid] -band $full) -ne $full) { return $false }
        }
        return $true
    }

    $pending = [System.Collections.Generic.Stack[string]]::new()
    $pending.Push($Path)
    $repaired = 0
    $first = $true
    while ($pending.Count -gt 0) {
        $item = Get-Item -LiteralPath ($pending.Pop()) -Force -ErrorAction Stop
        $isRoot = $first
        $first = $false
        if ($isRoot -and -not $item.PSIsContainer) { throw 'Agent payload root must be a directory.' }
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to traverse a reparse point in the privileged Agent payload: $($item.FullName)"
        }
        $acl = Get-Acl -LiteralPath $item.FullName -ErrorAction Stop
        if (-not (Test-AgentItemAcl $item $acl $isRoot)) {
            # Repair only a noncompliant object, not the entire subtree.
            $acl.SetAccessRuleProtection($true, $false)
            foreach ($rule in @($acl.GetAccessRules($true, $false, [System.Security.Principal.SecurityIdentifier]))) {
                $acl.RemoveAccessRuleSpecific($rule)
            }
            $acl.SetOwner($admins)
            $inherit = if ($item.PSIsContainer) { $both } else { [System.Security.AccessControl.InheritanceFlags]::None }
            foreach ($identity in @($system, $admins)) {
                $rule = [System.Security.AccessControl.FileSystemAccessRule]::new(
                    $identity, [System.Security.AccessControl.FileSystemRights]::FullControl,
                    $inherit, [System.Security.AccessControl.PropagationFlags]::None,
                    [System.Security.AccessControl.AccessControlType]::Allow)
                $acl.AddAccessRule($rule)
            }
            Set-Acl -LiteralPath $item.FullName -AclObject $acl -ErrorAction Stop
            $verified = Get-Acl -LiteralPath $item.FullName -ErrorAction Stop
            if (-not (Test-AgentItemAcl $item $verified $isRoot)) {
                throw "Could not verify restricted Agent permissions: $($item.FullName)"
            }
            $repaired++
        }
        if ($item.PSIsContainer) {
            foreach ($child in @(Get-ChildItem -LiteralPath $item.FullName -Force -ErrorAction Stop)) {
                $pending.Push($child.FullName)
            }
        }
    }
    if ($repaired -gt 0) { Write-Host "    -- Secured $repaired noncompliant Agent ACL(s)." }
}

# Copy only known committed state, not the old binaries or arbitrary directory contents.
# Destination must already have the protected Agent ACL.
function Copy-AgentState {
    param([Parameter(Mandatory = $true)][string]$Source,
          [Parameter(Mandatory = $true)][string]$Destination)

    function Get-PlainStateItem {
        param([string]$Path)
        try { $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop }
        catch [System.Management.Automation.ItemNotFoundException] { return $null }
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Refusing to preserve reparse-point state: $Path"
        }
        return $item
    }

    $sourceItem = Get-PlainStateItem $Source
    $destItem = Get-PlainStateItem $Destination
    if ($null -eq $sourceItem -or -not $sourceItem.PSIsContainer -or
        $null -eq $destItem -or -not $destItem.PSIsContainer) {
        throw 'Agent state copy requires existing directories.'
    }

    function Copy-PlainStateFile {
        param($Item, [string]$Target)
        if ($Item.PSIsContainer -or ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Expected a regular state file: $($Item.FullName)"
        }
        $targetItem = Get-PlainStateItem $Target
        if ($null -ne $targetItem -and $targetItem.PSIsContainer) {
            throw "Expected a state file destination: $Target"
        }
        Copy-Item -LiteralPath $Item.FullName -Destination $Target -Force -ErrorAction Stop
    }

    $preserve = @('appsettings.json', 'appsettings.json.bak', 'servers.json', 'servers.json.bak', 'tokens.json', 'tokens.json.bak', 'public-relay.json', 'public-relay.json.bak', 'managed-hosts.json', 'managed-hosts.json.bak', 'remembered-browsers.json', 'remembered-browsers.json.bak', 'secret-protection.key', 'agent.pfx', 'install-jobs.json', 'install-jobs.json.bak')
    foreach ($name in $preserve) {
        $item = Get-PlainStateItem (Join-Path $Source $name)
        if ($null -ne $item) {
            Copy-PlainStateFile $item (Join-Path $Destination $name)
        }
    }

    $directories = @(
        @{ Path = 'diagnostics'; Pattern = '*.json' }
        @{ Path = 'pending-deletions'; Pattern = '*.json' }
        @{ Path = 'Logs/audit'; Pattern = 'audit-*.jsonl' }
    )
    foreach ($spec in $directories) {
        # Inspect each ancestor separately so Logs/audit cannot traverse a junction.
        $src = $Source
        $dst = $Destination
        $missing = $false
        foreach ($part in ($spec.Path -split '/')) {
            $src = Join-Path $src $part
            $dst = Join-Path $dst $part
            $item = Get-PlainStateItem $src
            if ($null -eq $item) { $missing = $true; break }
            if (-not $item.PSIsContainer) { throw "Expected a state directory: $src" }
            $targetDir = Get-PlainStateItem $dst
            if ($null -eq $targetDir) {
                New-Item -ItemType Directory -Path $dst -ErrorAction Stop | Out-Null
            } elseif (-not $targetDir.PSIsContainer) {
                throw "Expected a state directory: $dst"
            }
        }
        if ($missing) { continue }
        foreach ($item in @(Get-ChildItem -LiteralPath $src -Force -ErrorAction Stop)) {
            if ($item.Name -like $spec.Pattern) {
                Copy-PlainStateFile $item (Join-Path $dst $item.Name)
            }
        }
    }
}

function Set-RunnerDirectoryAcl {
    param([Parameter(Mandatory = $true)][string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return }

    $aclOutput = & icacls.exe $Path /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' /T /C 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Failed to restrict Runner directory ACL: $($aclOutput -join ' | ')" }
    $fileAclOutput = & icacls.exe $Path /grant '*S-1-5-18:F' '*S-1-5-32-544:F' /T /C 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Failed to grant Runner file access to SYSTEM and Administrators: $($fileAclOutput -join ' | ')" }

    foreach ($runnerService in @(Get-Service -Name 'GameServerControlRunner_*' -ErrorAction SilentlyContinue)) {
        $serviceAccount = "NT SERVICE\$($runnerService.Name)"
        $grantOutput = & icacls.exe $Path /grant "${serviceAccount}:(OI)(CI)(RX)" /T /C 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Failed to grant Runner payload access to ${serviceAccount}: $($grantOutput -join ' | ')" }
        $fileGrantOutput = & icacls.exe $Path /grant "${serviceAccount}:(RX)" /T /C 2>&1
        if ($LASTEXITCODE -ne 0) { throw "Failed to grant Runner file read/execute access to ${serviceAccount}: $($fileGrantOutput -join ' | ')" }
    }
}

function New-UpdateHealthToken {
    param([Parameter(Mandatory = $true)][string]$Path)
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $token = [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
    [IO.File]::WriteAllText($Path, $token, [Text.Encoding]::ASCII)
    return $token
}

function Get-LocalAgentHealthUrl {
    param([string]$Bind)
    if ([string]::IsNullOrWhiteSpace($Bind)) { $Bind = 'http://127.0.0.1:5099' }
    $candidate = $Bind.Trim()
    if ($candidate -match '^(https?)://(\*|\+|0\.0\.0\.0|\[::\])(?::([0-9]+))?/?$') {
        $scheme = $Matches[1]
        $port = $Matches[3]
        $localHost = if ($scheme -eq 'https') { [Environment]::MachineName.ToLowerInvariant() } else { '127.0.0.1' }
        $candidate = if ($port) { "${scheme}://${localHost}:$port" } else { "${scheme}://${localHost}" }
    }
    try { $uri = [Uri]$candidate } catch { throw "Agent:Bind is not a valid absolute URL: $Bind" }
    if ($uri.Scheme -ne 'http' -and $uri.Scheme -ne 'https') { throw "Agent:Bind must use http or https: $Bind" }
    $builder = New-Object UriBuilder($uri)
    $builder.Path = '/api/health'
    $builder.Query = ''
    $builder.Fragment = ''
    return $builder.Uri.AbsoluteUri
}

function Test-AgentUpdateHealth {
    param(
        [Parameter(Mandatory = $true)][string]$Url,
        [Parameter(Mandatory = $true)][string]$Token,
        [Parameter(Mandatory = $true)][string]$ExpectedVersion,
        [int]$TimeoutSeconds = 30,
        [int]$RequiredConsecutiveSuccesses = 3
    )
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $consecutiveSuccesses = 0
    $stableProcessId = $null
    while ([DateTime]::UtcNow -lt $deadline) {
        $service = Get-Service -Name $svcName -ErrorAction SilentlyContinue
        if (-not $service -or $service.Status -ne 'Running') {
            $consecutiveSuccesses = 0
            $stableProcessId = $null
        } else {
            try {
                $response = Invoke-WebRequest -UseBasicParsing -Uri $Url -Method Get -TimeoutSec 3 -Headers @{ Authorization = "Bearer $Token" }
                $body = $response.Content | ConvertFrom-Json
                $version = [string]$response.Headers['X-GameServerControl-Version']
                $processId = [string]$response.Headers['X-GameServerControl-Pid']
                $valid = $response.StatusCode -eq 200 -and $body.ok -eq $true -and $version -eq $ExpectedVersion -and $processId -match '^[1-9][0-9]*$'
                if ($valid) {
                    if ($stableProcessId -eq $processId) { $consecutiveSuccesses += 1 }
                    else { $stableProcessId = $processId; $consecutiveSuccesses = 1 }
                } else {
                    $consecutiveSuccesses = 0
                    $stableProcessId = $null
                }
            } catch {
                $consecutiveSuccesses = 0
                $stableProcessId = $null
            }
        }
        if ($consecutiveSuccesses -ge $RequiredConsecutiveSuccesses) { return $true }
        Start-Sleep -Seconds 2
    }
    return $false
}

# User-facing shortcuts and Tray belong to the interactive user, not to
# the administrator account used to approve the service installation.
function Complete-UserInstall {
    param([string]$InstallRoot, [switch]$FromTray, [switch]$StartTray)
    try {
        $agentExe = Join-Path $InstallRoot 'Agent\GameServerControl.Agent.exe'
        $trayExe = Join-Path $InstallRoot 'Tray\GameServerControl.Tray.exe'
        $helper = Join-Path $InstallRoot 'Update-GameServerControl.ps1'
        $desktop = [Environment]::GetFolderPath('DesktopDirectory')
        if (-not [string]::IsNullOrWhiteSpace($desktop) -and (Test-Path -LiteralPath $desktop)) {
            $legacy = Join-Path $desktop 'GameServerControl.lnk'
            if (Test-Path -LiteralPath $legacy) { Remove-Item -LiteralPath $legacy -Force }
            @"
[InternetShortcut]
URL=http://localhost:5099/
IconFile=$agentExe
IconIndex=0
"@ | Set-Content -LiteralPath (Join-Path $desktop 'GameServerControl.url') -Encoding ASCII
            $shell = New-Object -ComObject WScript.Shell
            $shortcut = $shell.CreateShortcut((Join-Path $desktop 'Update GameServerControl.lnk'))
            $shortcut.TargetPath = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
            $shortcut.Arguments = "-NoProfile -ExecutionPolicy Bypass -File " + [char]34 + $helper + [char]34
            $shortcut.WorkingDirectory = [Environment]::SystemDirectory
            $shortcut.Description = 'Update GameServerControl'
            $shortcut.Save()
            if (Test-Path -LiteralPath $trayExe) {
                $shortcut = $shell.CreateShortcut((Join-Path $desktop 'GameServerControl Tray.lnk'))
                $shortcut.TargetPath = $trayExe
                $shortcut.Arguments = '--url http://localhost:5099/'
                $shortcut.WorkingDirectory = [Environment]::SystemDirectory
                $shortcut.Save()
            }
        }
        if (Test-Path -LiteralPath $trayExe) {
            Assert-TrustedUpdatePath -Path $trayExe -File
            $runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
            New-Item -Path $runKey -Force | Out-Null
            Set-ItemProperty -Path $runKey -Name 'GameServerControlTray' -Value ('"' + $trayExe + '" --url "http://localhost:5099/"')
            if ($StartTray -and -not $FromTray) {
                Start-Process -FilePath $trayExe -WorkingDirectory ([Environment]::SystemDirectory) -ArgumentList '--url','http://localhost:5099/'
                Write-Host 'Tray helper started in the current user session.'
            }
        }
        Write-Host 'Open http://localhost:5099/ or use the GameServerControl Tray.'
    } catch { Write-Warning "Installation succeeded, but user shortcuts or Tray could not be configured: $($_.Exception.Message)" }
}

# Elevate only the explicitly launched installer/bootstrap. Never re-open a
# user-writable script as Administrator: copy the selected bytes into protected
# staging and require the pre-UAC hash before executing them.
function Invoke-InstallerElevation {
    param([string]$SourcePath)
    if (-not $SourcePath) { throw 'Save the release script to a file before running it.' }
    $sourceHash = (Get-FileHash -LiteralPath $SourcePath -Algorithm SHA256).Hash
    $settings = @{ Path = $SourcePath; Hash = $sourceHash; Overrides = @{} }
    foreach ($name in @('GSC_REPO','GSC_INSTALL','GSC_VERSION','GSC_SILENT_UPDATE','GSC_FROM_TRAY')) {
        $settings.Overrides[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    }
    $data = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($settings | ConvertTo-Json -Depth 4 -Compress)))
    $definitions = foreach ($name in @('Assert-TrustedUpdatePath','New-TrustedUpdateDirectory','New-PrivateUpdateStaging')) {
        'function ' + $name + ' {' + (Get-Command -Name $name -CommandType Function).Definition + '}'
    }
    $launcher = @'
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$stage = $null
try {
    $settings = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($data)) | ConvertFrom-Json
    $stage = New-PrivateUpdateStaging
    $script = Join-Path $stage 'GameServerControl-Setup.ps1'
    [IO.File]::Copy([string]$settings.Path, $script, $false)
    if ((Get-FileHash -LiteralPath $script -Algorithm SHA256).Hash -ne $settings.Hash) {
        throw 'Setup file changed during elevation. Download it again.'
    }
    Assert-TrustedUpdatePath -Path $script -File
    foreach ($property in $settings.Overrides.PSObject.Properties) {
        [Environment]::SetEnvironmentVariable($property.Name, $property.Value, 'Process')
    }
    $env:GSC_DEFER_USER_SETUP = '1'
    & $script
    exit 0
} catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    if (-not $env:GSC_SILENT_UPDATE) { Read-Host 'Press Enter to close' | Out-Null }
    exit 1
} finally {
    if ($stage) { Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue }
}
'@
    $command = '$data = ' + "'" + $data + "'" + [Environment]::NewLine + ($definitions -join [Environment]::NewLine) + [Environment]::NewLine + $launcher
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
    $powerShell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    Write-Host 'Administrator approval is needed to install/update Windows services.'
    try {
        $process = Start-Process -FilePath $powerShell -WorkingDirectory ([Environment]::SystemDirectory) -Verb RunAs -PassThru -ArgumentList "-NoProfile -ExecutionPolicy Bypass -EncodedCommand $encoded"
    } catch { throw 'Administrator approval was cancelled or could not be requested. Setup did not start.' }
    $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "Setup failed (exit code $($process.ExitCode)). See the setup window for details." }
}

if (-not $isElevated) {
    Invoke-InstallerElevation -SourcePath $PSCommandPath
    if (-not $silentUpdate) { Complete-UserInstall -InstallRoot $installRt -FromTray:$fromTray -StartTray }
    return
}

# Serialize by the fixed Windows service name so concurrent GUI/tray/CLI
# upgrades cannot overwrite one another's rollback state.
$installerMutex = [Threading.Mutex]::new($false, 'Global\GameServerControlAgentInstaller')
$lockOwned = $false
try {
    try { $lockOwned = $installerMutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $lockOwned = $true }
    if (-not $lockOwned) { throw 'Another Agent installation/update is already running.' }

Write-Host ''
Write-Host 'GameServerControl installer (Windows)'
Write-Host '-------------------------------------'
Write-Host "Repository: $repo"
Write-Ok 'Web-only administration: Agent + API + browser UI.'
Write-Ok 'Optional tray helper provides quick local service controls.'
Write-Ok 'Self-contained release - system .NET runtime is not required.'

Write-Step 'Resolving release from GitHub'
$apiUrl = if ($pinnedTag) {
    "https://api.github.com/repos/$repo/releases/tags/$pinnedTag"
} else {
    "https://api.github.com/repos/$repo/releases/latest"
}
$headers = @{ 'User-Agent' = 'gsc-installer' }
try { $release = Invoke-RestMethod -Uri $apiUrl -Headers $headers -UseBasicParsing }
catch { throw "Could not resolve GitHub release at $apiUrl. $($_.Exception.Message)" }
$tag = [string]$release.tag_name
if ([string]::IsNullOrWhiteSpace($tag)) { throw 'Resolved release does not contain a tag name.' }
if ($pinnedTag -and $tag -ne $pinnedTag) { throw "Resolved release tag '$tag' does not match requested tag '$pinnedTag'." }
Write-Ok "Tag: $tag  |  Published: $($release.published_at)"

$asset = $release.assets | Where-Object { $_.name -eq 'GameServerControl-Agent-windows.zip' } | Select-Object -First 1
if (-not $asset) { throw 'Release asset not found: GameServerControl-Agent-windows.zip' }
$runnerAsset = $release.assets | Where-Object { $_.name -eq 'GameServerControl-Runner-windows.zip' } | Select-Object -First 1
if (-not $runnerAsset) { throw 'Release asset not found: GameServerControl-Runner-windows.zip' }
$trayAsset = $release.assets | Where-Object { $_.name -eq 'GameServerControl-Tray-windows.zip' } | Select-Object -First 1
$checksumAsset = $release.assets | Where-Object { $_.name -eq 'SHA256SUMS' } | Select-Object -First 1
if (-not $checksumAsset) { throw 'Release asset not found: SHA256SUMS' }
$installTray = (-not $silentUpdate) -and ($null -ne $trayAsset)

Initialize-UpdateInstallRoot -Path $installRt
Assert-PreviousPayloadAbsent -Path $previousAgentDir
Assert-PreviousPayloadAbsent -Path $previousRunnerDir

Write-Step 'Downloading and verifying Agent + Web UI'
$tmpRoot = New-PrivateUpdateStaging
$checksumsPath = Join-Path $tmpRoot 'SHA256SUMS'
Invoke-WebRequest -UseBasicParsing -Uri $checksumAsset.browser_download_url -OutFile $checksumsPath

$agentZip = Join-Path $tmpRoot 'agent.zip'
Invoke-WebRequest -UseBasicParsing -Uri $asset.browser_download_url -OutFile $agentZip
Assert-ReleaseAssetHash -Path $agentZip -AssetName $asset.name -ManifestPath $checksumsPath
Write-Ok 'Agent package downloaded and SHA-256 verified.'

$runnerZip = Join-Path $tmpRoot 'runner.zip'
Invoke-WebRequest -UseBasicParsing -Uri $runnerAsset.browser_download_url -OutFile $runnerZip
Assert-ReleaseAssetHash -Path $runnerZip -AssetName $runnerAsset.name -ManifestPath $checksumsPath
Write-Ok 'Runner package downloaded and SHA-256 verified.'

$trayZip = Join-Path $tmpRoot 'tray.zip'
if ($installTray) {
    Invoke-WebRequest -UseBasicParsing -Uri $trayAsset.browser_download_url -OutFile $trayZip
    Assert-ReleaseAssetHash -Path $trayZip -AssetName $trayAsset.name -ManifestPath $checksumsPath
    Write-Ok 'Tray helper package downloaded and SHA-256 verified.'
} elseif (-not $trayAsset) {
    Write-Warn2 'This release has no Windows tray helper asset; Agent installation will continue without it.'
} elseif ($silentUpdate) {
    Write-Skip 'Silent Agent update: keeping the currently running tray helper untouched.'
}

# The entire stopped-service replacement is one rollback boundary, including
# extraction, secret copying, ACL repair, service registration and health.
try {
$svc = Get-Service -Name $svcName -ErrorAction SilentlyContinue
$previousService = Get-CimInstance Win32_Service -Filter "Name='$svcName'" -ErrorAction Stop
$agentWasRunning = $null -ne $svc -and $svc.Status -in @('Running', 'StartPending', 'ContinuePending')
$runnerServices = @(Get-Service -Name 'GameServerControlRunner_*' -ErrorAction SilentlyContinue)
$runningRunnerServiceNames = @($runnerServices | Where-Object { $_.Status -in @('Running', 'StartPending', 'ContinuePending') } | ForEach-Object { $_.Name })
$servicesTouched = $true
if ($svc -and $svc.Status -ne 'Stopped') {
    Write-Step "Stopping existing $svcName service"
    Stop-Service -Name $svcName -Force
    $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
    Write-Ok 'Stopped.'
}

$runnersToStop = @($runnerServices | Where-Object { $_.Status -ne 'Stopped' })
if ($runnersToStop.Count -gt 0) {
    Write-Step 'Stopping existing per-server Runner services'
    foreach ($runnerService in $runnersToStop) {
        Stop-Service -Name $runnerService.Name -Force -ErrorAction Stop
        (Get-Service -Name $runnerService.Name).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20))
    }
    Write-Ok "Stopped $($runnersToStop.Count) Runner service(s)."
}

if (Test-Path -LiteralPath $agentDir) {
    Write-Step 'Restricting existing Agent state before upgrade'
    Set-AgentDirectoryAcl -Path $agentDir
    Write-Ok 'Existing Agent directory restricted to SYSTEM and local Administrators.'
}

Write-Step "Installing Agent to $agentDir"
# Rollback previous Agent payload: keep the complete old directory until the replacement service is healthy.
Assert-PreviousPayloadAbsent -Path $previousAgentDir
if (Test-Path $agentDir) {
    Move-Item -LiteralPath $agentDir -Destination $previousAgentDir
    $hadPreviousAgent = $true
}
$agentSwapStarted = $true
New-TrustedUpdateDirectory -Path $agentDir
Set-AgentDirectoryAcl -Path $agentDir
Expand-Archive -Path $agentZip -DestinationPath $agentDir -Force
if ($hadPreviousAgent) {
    # Never stage machine-decryptable DPAPI state in the interactive user's TEMP.
    # Agent.previous remains intact for rollback if copying or health checks fail.
    Copy-AgentState -Source $previousAgentDir -Destination $agentDir
    Write-Ok 'Preserved Agent configuration, credentials, certificate, sessions, diagnostics and recovery journals.'
}

$appSettings = Join-Path $agentDir 'appsettings.json'
$appSettingsExample = Join-Path $agentDir 'appsettings.json.example'
if (-not (Test-Path $appSettings)) {
    if (-not (Test-Path $appSettingsExample)) { throw 'Release artifact is missing appsettings.json.example.' }
    Copy-Item $appSettingsExample $appSettings -Force
    Write-Ok 'Created appsettings.json from template.'
}

$svcExePath = Join-Path $agentDir 'GameServerControl.Agent.exe'
if (-not (Test-Path $svcExePath)) { throw "Agent executable missing after extraction: $svcExePath" }
Write-Ok 'Agent unpacked.'

Write-Step "Installing low-privilege Runner to $runnerDir"
Assert-PreviousPayloadAbsent -Path $previousRunnerDir
if (Test-Path $runnerDir) {
    Set-RunnerDirectoryAcl -Path $runnerDir
    Move-Item -LiteralPath $runnerDir -Destination $previousRunnerDir
    $hadPreviousRunner = $true
}
$runnerSwapStarted = $true
New-TrustedUpdateDirectory -Path $runnerDir
Set-RunnerDirectoryAcl -Path $runnerDir
Expand-Archive -Path $runnerZip -DestinationPath $runnerDir -Force
Set-RunnerDirectoryAcl -Path $runnerDir
if (-not (Test-Path $runnerExe)) { throw "Runner executable missing after extraction: $runnerExe" }
Write-Ok 'Runner unpacked and restricted to SYSTEM, Administrators and existing Runner service SIDs.'

# Remove the retired desktop client on upgrades from pre-1.1 releases.
if (Test-Path $legacyClientDir) {
    Write-Step 'Removing retired desktop client'
    try {
        Get-Process -Name 'GameServerControl' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Remove-Item $legacyClientDir -Recurse -Force
        Write-Ok 'Legacy Client directory removed.'
    } catch { Write-Warn2 "Could not fully remove legacy client: $_" }
}

if ($installTray) {
    Write-Step "Installing tray helper to $trayDir"
    Get-Process -Name 'GameServerControl.Tray' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
    if (Test-Path $trayDir) { Remove-Item $trayDir -Recurse -Force }
    New-TrustedUpdateDirectory -Path $trayDir -InheritPublicRead
    Expand-Archive -Path $trayZip -DestinationPath $trayDir -Force
    if (-not (Test-Path $trayExe)) { throw "Tray executable missing after extraction: $trayExe" }
    Write-Ok "Tray helper: $trayExe"
}

Write-Step 'SteamCMD'
$steamCmdDir = Join-Path $agentDir 'SteamCMD'
$steamCmdExe = Join-Path $steamCmdDir 'steamcmd.exe'
if (-not (Test-Path $steamCmdExe)) {
    New-Item -ItemType Directory -Force -Path $steamCmdDir | Out-Null
    $steamZip = Join-Path $tmpRoot 'steamcmd.zip'
    Invoke-WebRequest -UseBasicParsing -Uri 'https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip' -OutFile $steamZip
    Expand-Archive -Path $steamZip -DestinationPath $steamCmdDir -Force
}
if (-not (Test-Path $steamCmdExe)) { throw "SteamCMD extraction completed but steamcmd.exe is missing: $steamCmdExe" }
Write-Ok "SteamCMD: $steamCmdExe"

try {
    $cfgObj = Get-Content -LiteralPath $appSettings -Raw | ConvertFrom-Json
    if (-not $cfgObj.Agent) { throw 'Agent section missing in appsettings.json' }
    $cfgObj.Agent | Add-Member -NotePropertyName 'SteamCmdPath' -NotePropertyValue $steamCmdExe -Force
    $cfgObj.Agent | Add-Member -NotePropertyName 'Repo' -NotePropertyValue $repo -Force
    $cfgObj | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $appSettings -Encoding UTF8
    Write-Ok 'Configured Agent:SteamCmdPath and Agent:Repo.'
} catch { throw "Failed to update $appSettings : $_" }

Write-Step 'Restricting installed Agent state permissions'
Set-AgentDirectoryAcl -Path $agentDir
Write-Ok 'Agent directory restricted to SYSTEM and local Administrators.'

function Invoke-Sc {
    param([string[]]$ScArgs, [string]$Label)
    $out = & sc.exe @ScArgs 2>&1
    if ($LASTEXITCODE -ne 0) { throw "$Label failed (sc.exe exit $LASTEXITCODE): $($out -join ' | ')" }
    $out
}

$existing = Get-Service -Name $svcName -ErrorAction SilentlyContinue
if ($existing) {
    Write-Step "Refreshing $svcName service"
    $serviceConfigChanged = $true
    # Retain administrator-configured startup mode on existing services.
    Invoke-Sc -ScArgs @('config', $svcName, 'binPath=', "`"$svcExePath`"") -Label 'sc.exe config' | Out-Null
} else {
    Write-Step "Registering $svcName Windows service"
    # A failed fresh install must not start its incomplete payload on reboot.
    Invoke-Sc -ScArgs @('create', $svcName, 'binPath=', "`"$svcExePath`"", 'start=', 'demand', 'DisplayName=', 'GameServerControl Agent') -Label 'sc.exe create' | Out-Null
}
try {
    Invoke-Sc -ScArgs @('description', $svcName, "GameServerControl Agent/API/Web UI. github.com/$repo") -Label 'sc.exe description' | Out-Null
    Invoke-Sc -ScArgs @('failure', $svcName, 'reset=', '86400', 'actions=', 'restart/5000/restart/15000/restart/60000') -Label 'sc.exe failure' | Out-Null
} catch { Write-Warn2 "Could not set optional service metadata/recovery: $_" }

# This helper lives outside Agent so the service can replace its own directory safely.
# It resolves a concrete release, verifies the release installer with SHA256SUMS, pins
# GSC_VERSION to that exact tag, and executes only the verified local file.
$updateHelper = Join-Path $installRt 'Update-GameServerControl.ps1'
$updateHelperContent = @'
param([switch]$Silent, [switch]$FromTray, [switch]$ElevatedChild, [string]$Tag)
$ErrorActionPreference = 'Stop'
# Privileged scripts/payload roots must not be writable or replaceable by
# ordinary accounts. Ancestors may permit creating other children (e.g.
# ProgramData), but not deleting/replacing existing path components.
function Assert-TrustedUpdatePath {
    param([string]$Path, [switch]$File, [switch]$AncestorOnly)
    if (-not [IO.Path]::IsPathRooted($Path)) { throw "Updater path must be absolute: $Path" }
    $current = [IO.Path]::GetFullPath($Path)
    if ([IO.Path]::GetPathRoot($current) -notmatch '^[A-Za-z]:\\$') {
        throw 'Updater requires a local drive path.'
    }
    $trusted = @('S-1-5-18','S-1-5-32-544','S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    $first = $true
    $index = 0
    while ($current) {
        $item = Get-Item -LiteralPath $current -Force -ErrorAction Stop
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
            ($first -and $File -and $item.PSIsContainer) -or
            ((-not $first -or -not $File) -and -not $item.PSIsContainer)) {
            throw "Updater path is not a plain file/directory: $current"
        }
        $acl = Get-Acl -LiteralPath $current -ErrorAction Stop
        $raw = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(), 0)
        if ($raw.Owner.Value -notin $trusted -or $null -eq $raw.DiscretionaryAcl) {
            throw "Updater path has an untrusted owner or unrestricted ACL: $current"
        }
        # GenericAll/GenericWrite, DELETE, WRITE_DAC, WRITE_OWNER,
        # DELETE_CHILD, WRITE_ATTRIBUTES, WRITE_EA; also ADD_FILE/ADD_SUBDIRECTORY
        # on the helper and direct installation directory.
        $mask = if (-not $AncestorOnly -and ($index -eq 0 -or ($File -and $index -eq 1))) { 0x500D0156 } else { 0x500D0150 }
        foreach ($ace in $raw.DiscretionaryAcl) {
            if ($ace -isnot [Security.AccessControl.CommonAce] -or $ace.IsCallback -or
                $ace.AceQualifier -notin @([Security.AccessControl.AceQualifier]::AccessAllowed,[Security.AccessControl.AceQualifier]::AccessDenied)) {
                throw "Updater path has an unsupported ACL entry: $current"
            }
            if ((([int]$ace.AceFlags) -band ([int][Security.AccessControl.AceFlags]::InheritOnly)) -ne 0) { continue }
            if ($ace.AceQualifier -eq [Security.AccessControl.AceQualifier]::AccessAllowed -and
                $ace.SecurityIdentifier.Value -notin $trusted -and ($ace.AccessMask -band $mask) -ne 0) {
                throw ("Updater path can be modified or replaced by an untrusted account: {0}; SID {1}; access mask 0x{2:X8}" -f $current, $ace.SecurityIdentifier.Value, $ace.AccessMask)
            }
        }
        $parent = [IO.Directory]::GetParent($current)
        $current = if ($null -eq $parent) { $null } else { $parent.FullName }
        $first = $false
        $index++
    }
}

# Create directories with the final protected DACL atomically, before any
# privileged bytes are downloaded/extracted. Never reuse an existing path.
function New-TrustedUpdateDirectory {
    param([string]$Path, [switch]$PublicRead, [switch]$InheritPublicRead)
    $parent = [IO.Directory]::GetParent([IO.Path]::GetFullPath($Path))
    if ($null -eq $parent) { throw 'Refusing to create a volume root.' }
    Assert-TrustedUpdatePath -Path $parent.FullName -AncestorOnly
    if (Test-Path -LiteralPath $Path) { throw "Directory already exists: $Path" }
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    $acl.SetOwner($admins)
    $inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    foreach ($sid in @($admins,$system)) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $sid, [Security.AccessControl.FileSystemRights]::FullControl, $inherit,
            [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow))
    }
    if ($PublicRead -or $InheritPublicRead) {
        $users = [Security.Principal.SecurityIdentifier]::new('S-1-5-11')
        $readInheritance = if ($InheritPublicRead) { $inherit } else { [Security.AccessControl.InheritanceFlags]::None }
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $users, [Security.AccessControl.FileSystemRights]::ReadAndExecute, $readInheritance,
            [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow))
    }
    $directory = [IO.DirectoryInfo]::new($Path)
    if ($PSVersionTable.PSEdition -eq 'Desktop') {
        $directory.Create($acl)
    } else {
        [IO.FileSystemAclExtensions]::Create($directory, $acl)
    }
    Assert-TrustedUpdatePath -Path $Path
}

function New-PrivateUpdateStaging {
    $parent = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
    if ([string]::IsNullOrWhiteSpace($parent)) { throw 'Cannot resolve the system Program Files directory.' }
    # ProgramData normally grants additional effective write-attribute
    # rights to ordinary users. Do not waive ancestor validation there;
    # use a protected system directory for privileged executable bytes.
    $path = Join-Path $parent ('gsc-verified-update-' + [Guid]::NewGuid().ToString('N'))
    New-TrustedUpdateDirectory -Path $path
    return $path
}

Assert-TrustedUpdatePath -Path $PSCommandPath -File
$powerShell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
# Pass the pinned release across the UAC elevation boundary, not just
# through environment variables that ShellExecute may not preserve.
$requestedTag = if ($Tag) { $Tag } else { $env:GSC_VERSION }
if ($requestedTag -and $requestedTag -notmatch '^v[0-9]+[.][0-9]+[.][0-9]+$') {
    throw 'Updater tag must be a stable vMAJOR.MINOR.PATCH release.'
}
$ProgressPreference = 'SilentlyContinue'
$isElevated = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)

function Start-TrayAgain {
    $trayExe = Join-Path (Split-Path $PSCommandPath -Parent) 'Tray\GameServerControl.Tray.exe'
    if (Test-Path $trayExe) {
        Assert-TrustedUpdatePath -Path $trayExe -File
        Start-Sleep -Milliseconds 500
        Start-Process -FilePath $trayExe -WorkingDirectory ([Environment]::SystemDirectory) -ArgumentList '--url', 'http://localhost:5099/'
    }
}

function Get-ExpectedSha256 {
    param([string]$ManifestPath, [string]$AssetName)
    $found = @()
    foreach ($line in Get-Content -LiteralPath $ManifestPath) {
        if ($line -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
            $name = $Matches[2].Trim()
            if ($name -eq $AssetName) { $found += $Matches[1].ToUpperInvariant() }
        }
    }
    if ($found.Count -ne 1) { throw "SHA256SUMS must contain exactly one checksum for $AssetName; found $($found.Count)." }
    return $found[0]
}

function Assert-ReleaseAssetHash {
    param([string]$Path, [string]$AssetName, [string]$ManifestPath)
    $expected = Get-ExpectedSha256 -ManifestPath $ManifestPath -AssetName $AssetName
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToUpperInvariant()
    if ($actual -ne $expected) { throw "SHA-256 verification failed for $AssetName." }
}

if (-not $isElevated) {
    $flags = @('-ElevatedChild')
    if ($Silent) { $flags += '-Silent' }
    if ($FromTray) { $flags += '-FromTray' }
    if ($requestedTag) { $flags += '-Tag'; $flags += $requestedTag }
    $flagText = $flags -join ' '
    try {
        $p = Start-Process -FilePath $powerShell -WorkingDirectory ([Environment]::SystemDirectory) -Verb RunAs -PassThru -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" $flagText"
    } catch {
        if ($FromTray) {
            Start-TrayAgain
            Add-Type -AssemblyName System.Windows.Forms
            [System.Windows.Forms.MessageBox]::Show(
                'GameServerControl update could not request administrator approval. The Agent was not updated.',
                'GameServerControl update',
                [System.Windows.Forms.MessageBoxButtons]::OK,
                [System.Windows.Forms.MessageBoxIcon]::Warning) | Out-Null
        }
        exit 1
    }
    $p.WaitForExit()
    if ($FromTray) {
        Start-TrayAgain
        if ($p.ExitCode -ne 0) {
            Add-Type -AssemblyName System.Windows.Forms
            [System.Windows.Forms.MessageBox]::Show(
                "GameServerControl update was cancelled or failed (exit code $($p.ExitCode)). " +
                "The previous Agent may have been restored. Check the installed version and run the verified installer manually for detailed errors.",
                'GameServerControl update',
                [System.Windows.Forms.MessageBoxButtons]::OK,
                [System.Windows.Forms.MessageBoxIcon]::Warning) | Out-Null
        }
    } elseif (-not $Silent) {
        Write-Host ''
        Read-Host 'Update finished. Press Enter to close'
    }
    exit $p.ExitCode
}

if ($Silent) { $env:GSC_SILENT_UPDATE = '1'; Start-Sleep -Seconds 3 }
if ($FromTray) { $env:GSC_FROM_TRAY = '1'; Start-Sleep -Seconds 2 }
$repo = if ($env:GSC_REPO) { $env:GSC_REPO } else { 'Nereziel/GameServerControl' }
$apiUrl = if ($requestedTag) {
    "https://api.github.com/repos/$repo/releases/tags/$requestedTag"
} else {
    "https://api.github.com/repos/$repo/releases/latest"
}
$headers = @{ 'User-Agent' = 'gsc-updater' }
$release = Invoke-RestMethod -Uri $apiUrl -Headers $headers -UseBasicParsing
$tag = [string]$release.tag_name
if ([string]::IsNullOrWhiteSpace($tag)) { throw 'Resolved release does not contain a tag name.' }
if ($requestedTag -and $tag -ne $requestedTag) { throw "Resolved release tag '$tag' does not match requested tag '$requestedTag'." }

$installerAsset = $release.assets | Where-Object { $_.name -eq 'GameServerControl-Install-Windows.ps1' } | Select-Object -First 1
$checksumAsset = $release.assets | Where-Object { $_.name -eq 'SHA256SUMS' } | Select-Object -First 1
if (-not $installerAsset) { throw 'Release asset not found: GameServerControl-Install-Windows.ps1' }
if (-not $checksumAsset) { throw 'Release asset not found: SHA256SUMS' }

$tmpRoot = New-PrivateUpdateStaging
try {
    $installerPath = Join-Path $tmpRoot 'GameServerControl-Install-Windows.ps1'
    $manifestPath = Join-Path $tmpRoot 'SHA256SUMS'
    Invoke-WebRequest -UseBasicParsing -Uri $installerAsset.browser_download_url -OutFile $installerPath
    Invoke-WebRequest -UseBasicParsing -Uri $checksumAsset.browser_download_url -OutFile $manifestPath
    Assert-ReleaseAssetHash -Path $installerPath -AssetName $installerAsset.name -ManifestPath $manifestPath

    $env:GSC_REPO = $repo
    $env:GSC_VERSION = $tag
    $installRoot = Split-Path $PSCommandPath -Parent
    if (-not $env:GSC_INSTALL) { $env:GSC_INSTALL = $installRoot }

    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$installerPath`"")
    $installerProcess = Start-Process -FilePath $powerShell -WorkingDirectory ([Environment]::SystemDirectory) -PassThru -Wait -ArgumentList ($arguments -join ' ')
    if ($installerProcess.ExitCode -ne 0) { throw "Verified release installer exited with code $($installerProcess.ExitCode)." }
} finally {
    Remove-Item $tmpRoot -Recurse -Force -ErrorAction SilentlyContinue
}

# Only the non-elevated parent may restart Tray. If an old elevated Tray
# invoked the helper, the user can start it normally from the desktop.
if ($FromTray -and -not $ElevatedChild) {
    Write-Host 'Update complete. Start Tray from your normal Windows desktop.'
}
'@
Write-TrustedUpdateHelper -Path $updateHelper -Content $updateHelperContent
Write-Ok "Updater helper: $updateHelper"

$expectedVersion = if ($tag.StartsWith('v', [StringComparison]::OrdinalIgnoreCase)) { $tag.Substring(1) } else { $tag }
$healthUrl = Get-LocalAgentHealthUrl -Bind ([string]$cfgObj.Agent.Bind)
$updateHealthTokenPath = Join-Path $agentDir '.update-health-token'
$updateHealthToken = New-UpdateHealthToken -Path $updateHealthTokenPath
Set-AgentDirectoryAcl -Path $agentDir
Write-Skip 'Prepared restricted health-only update credential.'

Write-Step "Starting $svcName"
try {
    Start-Service -Name $svcName
    (Get-Service -Name $svcName).WaitForStatus('Running', [TimeSpan]::FromSeconds(20))
} catch { Write-Warn2 "Service start did not reach Running before health verification: $($_.Exception.Message)" }

$healthPassed = Test-AgentUpdateHealth -Url $healthUrl -Token $updateHealthToken -ExpectedVersion $expectedVersion -TimeoutSeconds 30 -RequiredConsecutiveSuccesses 3
Remove-Item -LiteralPath $updateHealthTokenPath -Force -ErrorAction Stop
$updateHealthTokenPath = $null
$updateHealthToken = $null

$runnerRestartPassed = $true
if ($healthPassed -and $runningRunnerServiceNames.Count -gt 0) {
    Write-Step 'Restarting Runner services that were active before update'
    try {
        Set-RunnerDirectoryAcl -Path $runnerDir
        foreach ($runnerServiceName in $runningRunnerServiceNames) {
            Start-Service -Name $runnerServiceName -ErrorAction Stop
            (Get-Service -Name $runnerServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(20))
        }
        Write-Ok "Restarted $($runningRunnerServiceNames.Count) Runner service(s)."
    } catch {
        $runnerRestartPassed = $false
        Write-Warn2 "Runner restart verification failed: $($_.Exception.Message)"
    }
}

if (-not $healthPassed -or -not $runnerRestartPassed) {
    throw 'New Agent/Runner update failed health or Runner restart verification.'
}
if ($null -eq $previousService) {
    Invoke-Sc -ScArgs @('config', $svcName, 'start=', 'auto') -Label 'enable verified fresh Agent service' | Out-Null
}
} catch {
    $failure = $_
    try {
        # Stop any replacement service before moving its payload. If a stop
        # fails, keep both directories intact for manual recovery.
        if ($agentSwapStarted -or $runnerSwapStarted) {
            $agentService = Get-Service -Name $svcName -ErrorAction SilentlyContinue
            if ($agentService -and $agentService.Status -ne 'Stopped') {
                Stop-Service -Name $svcName -Force -ErrorAction Stop
                $agentService.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
            }
            foreach ($runnerService in @(Get-Service -Name 'GameServerControlRunner_*' -ErrorAction SilentlyContinue)) {
                if ($runnerService.Status -ne 'Stopped') {
                    Stop-Service -Name $runnerService.Name -Force -ErrorAction Stop
                    $runnerService.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
                }
            }
        }
        if ($updateHealthTokenPath) {
            Remove-Item -LiteralPath $updateHealthTokenPath -Force -ErrorAction SilentlyContinue
            $updateHealthTokenPath = $null
        }
        $suffix = '.failed-' + [Guid]::NewGuid().ToString('N')
        if ($hadPreviousAgent) {
            Restore-PreviousPayload -Current $agentDir -Previous $previousAgentDir -Failed ($agentDir + $suffix)
            Write-Ok 'Previous Agent payload restored.'
        }
        if ($hadPreviousRunner) {
            Restore-PreviousPayload -Current $runnerDir -Previous $previousRunnerDir -Failed ($runnerDir + $suffix)
            Set-RunnerDirectoryAcl -Path $runnerDir
            Write-Ok 'Previous Runner payload restored.'
        }
        if ($serviceConfigChanged -and $null -ne $previousService) {
            Invoke-Sc -ScArgs @('config', $svcName, 'binPath=', $previousService.PathName) -Label 'restore previous service registration' | Out-Null
        }
        if ($servicesTouched) {
            if ($agentWasRunning) {
                Start-Service -Name $svcName -ErrorAction Stop
                (Get-Service -Name $svcName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
            }
            foreach ($runnerServiceName in $runningRunnerServiceNames) {
                Start-Service -Name $runnerServiceName -ErrorAction Stop
                (Get-Service -Name $runnerServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
            }
        }
        Write-Warn2 'Update did not commit. Previous payloads were restored where available; failed replacements are retained. Verify restored service health separately.'
    } catch {
        throw "Update failed: $($failure.Exception.Message). Automatic rollback also failed: $($_.Exception.Message). Inspect Agent/Runner, .previous and .failed-* paths before retrying."
    }
    throw "Update failed: $($failure.Exception.Message)"
} finally {
    if ($updateHealthTokenPath) {
        Remove-Item -LiteralPath $updateHealthTokenPath -Force -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $tmpRoot -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Ok "Authenticated health/version gate passed for $expectedVersion with a stable process."
if ($hadPreviousAgent -and (Test-Path $previousAgentDir)) {
    Remove-Item $previousAgentDir -Recurse -Force
    Write-Skip 'Removed previous Agent payload after authenticated health verification.'
}
if ($hadPreviousRunner -and (Test-Path $previousRunnerDir)) {
    Remove-Item $previousRunnerDir -Recurse -Force
    Write-Skip 'Removed Runner.previous after Agent health and Runner restart verification.'
}

if (-not $silentUpdate) {
    if (-not $env:GSC_DEFER_USER_SETUP) {
        # Already elevated manual launch: create shortcuts but never start an
        # elevated Tray. The normal launcher handles per-user setup after UAC.
        Complete-UserInstall -InstallRoot $installRt -FromTray:$fromTray
    }
    Write-Ok 'Open the tray menu > Copy Agent API token to copy the local token without displaying it.'
    Write-Ok 'Open the tray menu > Manage API tokens to create, replace or revoke additional tokens.'
    Write-Skip 'API tokens are not written to installer logs or console output.'
}

try { Remove-Item $tmpRoot -Recurse -Force -ErrorAction SilentlyContinue } catch { }
Write-Host ''
Write-Host "Installed $tag."
Write-Host "  Service: $svcName"
Write-Host '  Web UI:  http://localhost:5099/'
Write-Host "  Config:  $appSettings"
if (Test-Path $trayExe) { Write-Host "  Tray:    $trayExe" }
Write-Host ''
} finally {
    if ($tmpRoot) { Remove-Item -LiteralPath $tmpRoot -Recurse -Force -ErrorAction SilentlyContinue }
    if ($lockOwned) { $installerMutex.ReleaseMutex() }
    $installerMutex.Dispose()
}
