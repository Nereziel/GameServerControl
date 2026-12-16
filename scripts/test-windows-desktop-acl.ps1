# Windows PowerShell 5.1 regression test. The complete package rehearsal uses
# PowerShell 7; this fixture exercises the exact ACL APIs used on home PCs.
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop' -or $env:OS -ne 'Windows_NT') {
    throw 'Run this fixture with Windows PowerShell 5.1.'
}
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This ACL rehearsal is restricted to disposable GitHub-hosted Windows CI.'
}
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Elevated CI runner required.' }

function Get-ParsedScript([string]$Source) {
    $tokens = $null; $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseInput($Source, [ref]$tokens, [ref]$errors)
    if ($errors.Count -ne 0) { throw ('PowerShell 5.1 parse failed: ' + ($errors -join '; ')) }
    return $ast
}
function Get-ProductionDefinition($Ast, [string]$Name) {
    $definition = $Ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $Name
    }, $true)
    if ($null -eq $definition) { throw "Missing $Name" }
    return [scriptblock]::Create($definition.Extent.Text)
}
function Get-UsersEffectiveMask([string]$Path) {
    $acl = Get-Acl -LiteralPath $Path
    $raw = [Security.AccessControl.RawSecurityDescriptor]::new($acl.GetSecurityDescriptorBinaryForm(), 0)
    $mask = 0
    foreach ($ace in $raw.DiscretionaryAcl) {
        if ($ace -is [Security.AccessControl.CommonAce] -and
            $ace.AceQualifier -eq [Security.AccessControl.AceQualifier]::AccessAllowed -and
            $ace.SecurityIdentifier.Value -eq 'S-1-5-32-545' -and
            (([int]$ace.AceFlags) -band 8) -eq 0) {
            $mask = $mask -bor $ace.AccessMask
        }
    }
    return $mask
}

$installer = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../deploy/windows/install.ps1') -Raw
$bootstrap = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../deploy/windows/bootstrap.ps1') -Raw
$installerAst = Get-ParsedScript $installer
$bootstrapAst = Get-ParsedScript $bootstrap
$marker = '$updateHelperContent = @'''
$start = $installer.IndexOf($marker, [StringComparison]::Ordinal)
if ($start -lt 0) { throw 'Missing generated updater.' }
$bodyStart = $installer.IndexOf([char]10, $start) + 1
$bodyEnd = $installer.IndexOf(([string][char]10 + "'@"), $bodyStart, [StringComparison]::Ordinal)
if ($bodyStart -le 0 -or $bodyEnd -lt $bodyStart) { throw 'Invalid generated updater.' }
$helperAst = Get-ParsedScript ($installer.Substring($bodyStart, $bodyEnd - $bodyStart))
$names = @('Assert-TrustedUpdatePath','New-TrustedUpdateDirectory','New-PrivateUpdateStaging')
foreach ($name in ($names + @('Initialize-UpdateInstallRoot','Write-TrustedUpdateHelper','Invoke-InstallerElevation'))) {
    . (Get-ProductionDefinition $installerAst $name)
}

$scratch = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)) ('GscDesktopAcl-' + [Guid]::NewGuid().ToString('N'))
$root = Join-Path $scratch 'GameServerControl'
$game = Join-Path $root 'games'
try {
    New-TrustedUpdateDirectory -Path $scratch
    New-Item -ItemType Directory -Path $root | Out-Null
    # Match the reported legacy root: Users have effective CI/AD and CI/WD
    # ACEs, in addition to normal inheritable read access and creator owner.
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetSecurityDescriptorSddlForm('O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)(A;CI;0x00000004;;;BU)(A;CI;0x00000002;;;BU)(A;OICIIO;FA;;;CO)')
    Set-Acl -LiteralPath $root -AclObject $acl
    New-Item -ItemType Directory -Path $game | Out-Null
    $save = Join-Path $game 'save.txt'
    [IO.File]::WriteAllText($save, 'synthetic save')
    $beforeMask = Get-UsersEffectiveMask $game
    if (((Get-UsersEffectiveMask $root) -band 6) -ne 6 -or ($beforeMask -band 6) -ne 6) { throw 'Legacy ACL fixture is not writable as intended.' }
    $rejected = $false
    try { Assert-TrustedUpdatePath -Path $root } catch {
        if ($_.Exception.Message -notlike '*can be modified or replaced*') { throw }
        $rejected = $true
    }
    if (-not $rejected) { throw 'Unsafe legacy root was not rejected.' }
    Initialize-UpdateInstallRoot -Path $root
    Assert-TrustedUpdatePath -Path $root
    if (((Get-UsersEffectiveMask $root) -band 6) -ne 0) { throw 'Effective root write rights survived repair.' }
    if ((Get-UsersEffectiveMask $game) -ne $beforeMask -or [IO.File]::ReadAllText($save) -ne 'synthetic save') {
        throw 'Game data or its effective Users permissions changed during root repair.'
    }
    $descriptor = (Get-Acl -LiteralPath $root).Sddl
    Initialize-UpdateInstallRoot -Path $root
    if ((Get-Acl -LiteralPath $root).Sddl -ne $descriptor) { throw 'Root repair is not idempotent.' }
    $helperPath = Join-Path $root 'Update-GameServerControl.ps1'
    Write-TrustedUpdateHelper -Path $helperPath -Content 'Write-Output "fixture"'
    Assert-TrustedUpdatePath -Path $helperPath -File
    Write-Host 'Windows PowerShell 5.1 legacy root ACL repair and helper creation passed.'

    # Both independent release entry points must work with Desktop ACL types.
    foreach ($ast in @($bootstrapAst,$helperAst)) {
        foreach ($name in $names) { . (Get-ProductionDefinition $ast $name) }
        Assert-TrustedUpdatePath -Path $helperPath -File
        $stage = New-PrivateUpdateStaging
        try { Assert-TrustedUpdatePath -Path $stage }
        finally { Remove-Item -LiteralPath $stage -Recurse -Force }
    }
    Write-Host 'Windows PowerShell 5.1 bootstrap and generated updater ACL checks passed.'

    # Exercise the actual elevation command in an already elevated disposable
    # runner. Stub only the UAC process launch; do not claim interactive UAC.
    $probe = Join-Path $scratch 'probe.ps1'
    [IO.File]::WriteAllText($probe, 'if ($env:GSC_VERSION -ne "v9.8.7") { throw "Lost version override" }; if ($PSCommandPath -notlike "*gsc-verified-update-*") { throw "Not staged" }')
    $previousVersion = $env:GSC_VERSION
    $previousSilent = $env:GSC_SILENT_UPDATE
    try {
        $env:GSC_VERSION = 'v9.8.7'
        $env:GSC_SILENT_UPDATE = '1'
        function Start-Process {
            param([string]$FilePath,[string]$WorkingDirectory,[string]$Verb,[switch]$PassThru,[string]$ArgumentList)
            if ($Verb -ne 'RunAs' -or $ArgumentList -notlike '*-EncodedCommand *') { throw 'Missing UAC launch.' }
            Microsoft.PowerShell.Management\Start-Process -FilePath $FilePath -WorkingDirectory $WorkingDirectory -PassThru -ArgumentList $ArgumentList
        }
        foreach ($ast in @($installerAst,$bootstrapAst)) {
            foreach ($name in ($names + @('Invoke-InstallerElevation'))) { . (Get-ProductionDefinition $ast $name) }
            Invoke-InstallerElevation -SourcePath $probe
        }
        Write-Host 'Installer/bootstrap UAC launcher staging and version forwarding passed (already elevated CI).'
    } finally {
        Remove-Item Function:\Start-Process -ErrorAction SilentlyContinue
        $env:GSC_VERSION = $previousVersion
        $env:GSC_SILENT_UPDATE = $previousSilent
    }
} finally {
    if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue }
}
