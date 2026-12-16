# GameServerControl Windows release-pinned bootstrap.
# Download this script plus SHA256SUMS from a versioned GitHub Release;
# verify its checksum, then execute the local file from ordinary PowerShell (UAC is automatic).
# Do NOT pipe mutable main-branch script text directly into iex.
#
# The bootstrap fetches the installer and checksum manifest from one stable GitHub Release,
# verifies the installer SHA-256, then executes the verified local file. It never executes
# downloaded installer text with Invoke-Expression.

& {
    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $isAdmin = ([Security.Principal.WindowsPrincipal] $identity).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)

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

    if (-not $isAdmin) {
        Invoke-InstallerElevation -SourcePath $PSCommandPath
        if (-not $env:GSC_SILENT_UPDATE) {
            $installRoot = if ($env:GSC_INSTALL) { $env:GSC_INSTALL } else { 'C:\GameServerControl' }
            Complete-UserInstall -InstallRoot $installRoot -FromTray:([bool]$env:GSC_FROM_TRAY) -StartTray
        }
        return
    }

    $repo = 'Nereziel/GameServerControl'
    $requestedTag = $env:GSC_VERSION
    if ($requestedTag -and $requestedTag -notmatch '^v[0-9]+\.[0-9]+\.[0-9]+$') {
        throw 'GSC_VERSION must be a stable release tag such as v1.1.3.'
    }

    $releaseUrl = if ($requestedTag) {
        "https://api.github.com/repos/$repo/releases/tags/$requestedTag"
    } else {
        "https://api.github.com/repos/$repo/releases/latest"
    }

    $release = Invoke-RestMethod -UseBasicParsing -Uri $releaseUrl -Headers @{ 'User-Agent' = 'GameServerControl-Windows-Bootstrap' }
    $tag = [string]$release.tag_name
    if ($tag -notmatch '^v[0-9]+\.[0-9]+\.[0-9]+$' -or ($requestedTag -and $tag -ne $requestedTag)) {
        throw 'The resolved GitHub Release does not match the requested stable version.'
    }

    $installerName = 'GameServerControl-Install-Windows.ps1'
    $manifestName = 'SHA256SUMS'
    $installerAssets = @($release.assets | Where-Object { $_.name -ceq $installerName })
    $manifestAssets = @($release.assets | Where-Object { $_.name -ceq $manifestName })
    if ($installerAssets.Count -ne 1 -or $manifestAssets.Count -ne 1) {
        throw "Release $tag must contain exactly one installer and one SHA256SUMS asset."
    }

    $tempRoot = New-PrivateUpdateStaging
    $originalVersion = $env:GSC_VERSION
    try {
        $installerPath = Join-Path $tempRoot $installerName
        $manifestPath = Join-Path $tempRoot $manifestName
        Invoke-WebRequest -Uri $installerAssets[0].browser_download_url -OutFile $installerPath -UseBasicParsing
        Invoke-WebRequest -Uri $manifestAssets[0].browser_download_url -OutFile $manifestPath -UseBasicParsing

        $expectedHashes = @(
            foreach ($line in Get-Content -LiteralPath $manifestPath) {
                if ($line -cmatch '^([0-9A-Fa-f]{64})\s+\*?GameServerControl-Install-Windows\.ps1\s*$') {
                    $Matches[1].ToUpperInvariant()
                }
            }
        )
        if ($expectedHashes.Count -ne 1) {
            throw 'SHA256SUMS must contain exactly one checksum for the Windows installer.'
        }

        $expected = $expectedHashes[0]
        $actual = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToUpperInvariant()
        if ($actual -ne $expected) {
            throw 'Windows installer SHA-256 mismatch. No installer code was executed.'
        }

        Write-Host "Verified Windows installer for $tag (SHA-256). Starting installation..." -ForegroundColor Green
        $env:GSC_VERSION = $tag
        $powerShell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
        & $powerShell -NoProfile -ExecutionPolicy Bypass -File $installerPath
        if ($LASTEXITCODE -ne 0) {
            throw "Windows installer exited with code $LASTEXITCODE."
        }
    } finally {
        $env:GSC_VERSION = $originalVersion
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
