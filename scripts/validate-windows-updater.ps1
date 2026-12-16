$ErrorActionPreference = 'Stop'

$installerPath = 'deploy/windows/install.ps1'
$source = Get-Content -LiteralPath $installerPath -Raw
$marker = '$updateHelperContent = @'''
$start = $source.IndexOf($marker, [StringComparison]::Ordinal)
if ($start -lt 0) { throw 'Could not find generated updater helper here-string.' }

$bodyStart = $source.IndexOf("`n", $start)
if ($bodyStart -lt 0) { throw 'Could not find generated updater helper body start.' }
$bodyStart++

$bodyEnd = $source.IndexOf("`n'@", $bodyStart, [StringComparison]::Ordinal)
if ($bodyEnd -lt 0) { throw 'Could not find generated updater helper body end.' }

$helper = $source.Substring($bodyStart, $bodyEnd - $bodyStart)
$tokens = $null
$parseErrors = $null
[System.Management.Automation.Language.Parser]::ParseInput($helper, [ref]$tokens, [ref]$parseErrors) | Out-Null
if ($parseErrors.Count -gt 0) {
    throw "Generated updater helper has PowerShell syntax errors:`n$((($parseErrors | ForEach-Object { $_.Message }) -join "`n"))"
}

if ($helper.Contains('Invoke-Expression', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Generated updater helper must not execute remote script text with Invoke-Expression.'
}
foreach ($required in @('SHA256SUMS', 'Get-FileHash', '$env:GSC_VERSION = $tag', 'GameServerControl-Install-Windows.ps1', 'Assert-TrustedUpdatePath -Path $PSCommandPath -File', '$tmpRoot = New-PrivateUpdateStaging')) {
    if (-not $helper.Contains($required, [StringComparison]::Ordinal)) {
        throw "Generated updater helper is missing required release-pinning behavior: $required"
    }
}

Write-Host 'Generated Windows updater helper syntax/security contract OK.'

# Release bootstrap must be downloaded and SHA-256 verified before local execution.
# It may fetch release installer bytes but must never evaluate downloaded script text.
$bootstrapPath = 'deploy/windows/bootstrap.ps1'
$bootstrapSource = Get-Content -LiteralPath $bootstrapPath -Raw
$bootstrapTokens = $null
$bootstrapErrors = $null
$bootstrapAst = [System.Management.Automation.Language.Parser]::ParseInput(
    $bootstrapSource, [ref]$bootstrapTokens, [ref]$bootstrapErrors)
if ($bootstrapErrors.Count -gt 0) {
    throw "Windows bootstrap has PowerShell syntax errors:" + (($bootstrapErrors | ForEach-Object { $_.Message }) -join '; ')
}

foreach ($required in @(
    'releases/latest',
    'releases/tags/$requestedTag',
    'SHA256SUMS',
    'GameServerControl-Install-Windows.ps1',
    'Get-FileHash',
    'if ($actual -ne $expected)',
    '$env:GSC_VERSION = $tag',
    '& $powerShell -NoProfile -ExecutionPolicy Bypass -File $installerPath'
)) {
    if (-not $bootstrapSource.Contains($required, [StringComparison]::Ordinal)) {
        throw "Windows bootstrap is missing a required release-verification step: $required"
    }
}

$unsafeCommands = @($bootstrapAst.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.CommandAst] -and
        $node.GetCommandName() -in @('Invoke-Expression', 'iex')
}, $true))
if ($unsafeCommands.Count -gt 0) {
    throw 'Windows bootstrap must execute the verified installer file, never downloaded script text with iex.'
}

if ($bootstrapSource.Contains('raw.githubusercontent.com/Nereziel/GameServerControl/main/deploy/windows/install.ps1')) {
    throw 'Windows bootstrap must not download a mutable main-branch installer.'
}

Write-Host 'Windows release-verified one-line bootstrap syntax/security contract OK.'

# Regression: inherited ACL removal must not leave Agent/Runner files with empty ACLs.
# Folder inheritance grants are supplemented by explicit permissions for descendants.
$installerSource = Get-Content -LiteralPath $installerPath -Raw
$explicitFileGrant = "icacls.exe `$Path /grant '*S-1-5-18:F' '*S-1-5-32-544:F' /T /C"
if (([regex]::Matches($installerSource, [regex]::Escape($explicitFileGrant))).Count -ne 1) {
    throw 'Runner must retain its explicit SYSTEM/Administrators file grants; Agent uses verified targeted ACL repair.'
}
if (-not $installerSource.Contains('icacls.exe $Path /grant "${serviceAccount}:(RX)" /T /C', [StringComparison]::Ordinal)) {
    throw 'Runner payloads must have explicit read/execute rights for their service account.'
}
Write-Host 'Windows Runner explicit file ACL contract OK.'

# Exercise the installer state-copy function on an isolated fixture without running the installer.
$installerTokens = $null
$installerErrors = $null
$installerAst = [System.Management.Automation.Language.Parser]::ParseInput(
    $installerSource, [ref]$installerTokens, [ref]$installerErrors)
if ($installerErrors.Count -gt 0) { throw 'Windows installer has syntax errors.' }
$copyFunction = $installerAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Copy-AgentState'
}, $true)
if ($null -eq $copyFunction) { throw 'Missing Agent state preservation function.' }
$copy = $copyFunction.Body.GetScriptBlock()
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('gsc-state-test-' + [Guid]::NewGuid().ToString('N'))
$source = Join-Path $scratch 'source'
$dest = Join-Path $scratch 'dest'
try {
    New-Item -ItemType Directory -Path $source, $dest -Force | Out-Null
    $state = @('appsettings.json', 'appsettings.json.bak', 'servers.json', 'servers.json.bak',
        'tokens.json', 'public-relay.json', 'managed-hosts.json', 'remembered-browsers.json',
        'secret-protection.key', 'agent.pfx', 'install-jobs.json', 'diagnostics/server.json',
        'pending-deletions/receipt.json', 'Logs/audit/audit-2026-12-03.jsonl')
    foreach ($name in ($state + @('obsolete.dll', '.update-health-token', 'diagnostics/partial.tmp'))) {
        $path = Join-Path $source $name
        New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force | Out-Null
        [IO.File]::WriteAllText($path, "fixture:$name")
    }
    & $copy -Source $source -Destination $dest
    foreach ($name in $state) {
        $path = Join-Path $dest $name
        if (-not (Test-Path -LiteralPath $path) -or [IO.File]::ReadAllText($path) -ne "fixture:$name") {
            throw "Agent upgrade did not preserve $name"
        }
    }
    foreach ($name in @('obsolete.dll', '.update-health-token', 'diagnostics/partial.tmp')) {
        if (Test-Path -LiteralPath (Join-Path $dest $name)) { throw "Unexpected preserved payload: $name" }
    }
    # Replacing a regular state file with a directory must fail, not silently lose state.
    Remove-Item -LiteralPath (Join-Path $source 'agent.pfx')
    New-Item -ItemType Directory -Path (Join-Path $source 'agent.pfx') | Out-Null
    $refused = $false
    try { & $copy -Source $source -Destination $dest } catch { $refused = $true }
    if (-not $refused) { throw 'State preservation accepted an invalid state file.' }
} finally {
    Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'Windows upgrade state preservation fixture passed.'

# Real filesystem fixture, not a production install. The temporary standard
# account is created only on an ephemeral GitHub-hosted Windows CI runner.
if ($IsWindows) {
    $protectFunction = $installerAst.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Set-AgentDirectoryAcl'
    }, $true)
    if ($null -eq $protectFunction) { throw 'Missing Agent ACL validation/repair function.' }
    $protect = $protectFunction.Body.GetScriptBlock()
    $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        if ($env:GITHUB_ACTIONS -eq 'true') { throw 'Windows ACL CI requires an elevated runner.' }
        Write-Host 'Skipping elevated ACL fixture on non-administrator development session.'
    } else {
        $aclRoot = Join-Path $env:ProgramData ('GscAclFixture-' + [Guid]::NewGuid().ToString('N'))
        $source = Join-Path $aclRoot 'previous'
        $dest = Join-Path $aclRoot 'replacement'
        $account = $null
        try {
            New-Item -ItemType Directory -Path $source, $dest -Force | Out-Null
            & $protect -Path $source
            & $protect -Path $dest
            $configuration = Join-Path $source 'appsettings.json'
            $binary = Join-Path $source 'GameServerControl.Agent.exe'
            [IO.File]::WriteAllText($configuration, 'synthetic secret')
            [IO.File]::WriteAllText($binary, 'synthetic executable')
            $unsafe = Get-Acl -LiteralPath $configuration
            $users = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
            $allow = [Security.AccessControl.FileSystemAccessRule]::new($users,
                [Security.AccessControl.FileSystemRights]::Read,
                [Security.AccessControl.AccessControlType]::Allow)
            $unsafe.AddAccessRule($allow)
            Set-Acl -LiteralPath $configuration -AclObject $unsafe
            & $protect -Path $source
            $rules = (Get-Acl -LiteralPath $configuration).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
            if (@($rules | Where-Object { $_.IdentityReference.Value -eq $users.Value }).Count -ne 0) {
                throw 'Unsafe explicit Users ACL survived repair.'
            }

            $before = @{}
            foreach ($path in @($source, $configuration, $binary)) {
                $before[$path] = (Get-Acl -LiteralPath $path).Sddl
            }
            & $protect -Path $source
            foreach ($path in $before.Keys) {
                if ((Get-Acl -LiteralPath $path).Sddl -ne $before[$path]) {
                    throw "Protected existing ACL was unexpectedly changed: $path"
                }
            }

            & $copy -Source $source -Destination $dest
            $newConfig = Join-Path $dest 'appsettings.json'
            $newBinary = Join-Path $dest 'GameServerControl.Agent.exe'
            [IO.File]::WriteAllText($newBinary, 'new synthetic executable')
            & $protect -Path $dest
            if ([IO.File]::ReadAllText($newConfig) -ne 'synthetic secret') {
                throw 'Restricted upgrade did not preserve configuration.'
            }
            [IO.File]::AppendAllText($newConfig, ' edited by elevated administrator')
            if (-not [IO.File]::ReadAllText($newConfig).EndsWith('edited by elevated administrator')) {
                throw 'Elevated configuration edit failed.'
            }

            if ($env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_TEMP) {
                $name = 'gscAcl' + [Guid]::NewGuid().ToString('N').Substring(0, 10)
                $password = ConvertTo-SecureString ('Gsc!9z' + [Guid]::NewGuid().ToString('N')) -AsPlainText -Force
                $account = New-LocalUser -Name $name -Password $password -AccountNeverExpires -PasswordNeverExpires
                if (@(Get-LocalGroupMember -SID $users | Where-Object { $_.SID -eq $account.SID }).Count -eq 0) {
                    Add-LocalGroupMember -SID $users -Member $account
                }
                # A hosted runner may not have an interactive desktop for
                # CreateProcessWithLogonW. Use a real standard-account token
                # and the OS access check on the impersonated thread instead.
                Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

public static class GscStandardAccountAclProbe
{
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUser(string name, string domain, IntPtr password,
        int logonType, int provider, out SafeAccessTokenHandle token);

    public static void Verify(string name, string domain, IntPtr password, string[] configs, string[] binaries)
    {
        if (!LogonUser(name, domain, password, 2, 0, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Standard-account logon failed.");
        using (token)
            WindowsIdentity.RunImpersonated(token, () =>
            {
                using var identity = WindowsIdentity.GetCurrent();
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new InvalidOperationException("Probe unexpectedly has Administrator rights.");
                foreach (var path in configs)
                {
                    Denied(() => File.ReadAllText(path), "read configuration");
                    Denied(() => File.AppendAllText(path, "untrusted edit"), "write configuration");
                }
                foreach (var path in binaries)
                    Denied(() => File.AppendAllText(path, "untrusted edit"), "write executable");
            });
    }

    private static void Denied(Action operation, string description)
    {
        try { operation(); }
        catch (UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("Standard account could " + description);
    }
}
'@
                $passwordPtr = [Runtime.InteropServices.Marshal]::SecureStringToGlobalAllocUnicode($password)
                try {
                    [GscStandardAccountAclProbe]::Verify($name, $env:COMPUTERNAME, $passwordPtr,
                        [string[]]@($configuration, $newConfig), [string[]]@($binary, $newBinary))
                } finally {
                    [Runtime.InteropServices.Marshal]::ZeroFreeGlobalAllocUnicode($passwordPtr)
                }
                Write-Host 'Real Windows standard-account read/write denial passed before and after upgrade.'
            }
            Write-Host 'Agent targeted ACL repair, stable existing ACLs and elevated configuration edit passed.'
        } finally {
            if ($null -ne $account) { Remove-LocalUser -SID $account.SID -ErrorAction SilentlyContinue }
            Remove-Item -LiteralPath $aclRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

# Test the production directory restore operation and the retry guard using
# synthetic payloads; do not touch the installed Agent or Runner.
$restoreFunction = $installerAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Restore-PreviousPayload'
}, $true)
$guardFunction = $installerAst.Find({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Assert-PreviousPayloadAbsent'
}, $true)
if ($null -eq $restoreFunction -or $null -eq $guardFunction) { throw 'Missing production rollback functions.' }
$restore = $restoreFunction.Body.GetScriptBlock()
$guard = $guardFunction.Body.GetScriptBlock()
$rollbackRoot = Join-Path ([IO.Path]::GetTempPath()) ('gsc-rollback-' + [Guid]::NewGuid().ToString('N'))
$active = Join-Path $rollbackRoot 'Agent'
$previous = Join-Path $rollbackRoot 'Agent.previous'
$failed = Join-Path $rollbackRoot 'Agent.failed'
try {
    New-Item -ItemType Directory -Path $active, $previous, $failed -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $active 'appsettings.json'), 'incomplete')
    [IO.File]::WriteAllText((Join-Path $previous 'appsettings.json'), 'old')
    $refused = $false
    try { & $guard -Path $previous } catch { $refused = $true }
    if (-not $refused) { throw 'Retry guard accepted unresolved previous payload.' }
    $refused = $false
    try { & $restore -Current $active -Previous $previous -Failed $failed } catch { $refused = $true }
    if (-not $refused) { throw 'Rollback accepted an occupied failed-payload path.' }
    if ([IO.File]::ReadAllText((Join-Path $previous 'appsettings.json')) -ne 'old') { throw 'Previous payload changed.' }
    Remove-Item -LiteralPath $failed
    & $restore -Current $active -Previous $previous -Failed $failed
    if ([IO.File]::ReadAllText((Join-Path $active 'appsettings.json')) -ne 'old' -or
        [IO.File]::ReadAllText((Join-Path $failed 'appsettings.json')) -ne 'incomplete' -or
        (Test-Path -LiteralPath $previous)) { throw 'Rollback did not restore and preserve both payloads.' }
    & $guard -Path $previous
} finally {
    Remove-Item -LiteralPath $rollbackRoot -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'Production Windows rollback directory transaction passed.'
