# Run the production installer only in a clean, disposable hosted Windows VM.
# Substitute release downloads, not service control, ACLs, checksums or health.
param(
    [Parameter(Mandatory = $true)][string]$AgentPackage,
    [Parameter(Mandatory = $true)][string]$RunnerPackage,
    [Parameter(Mandatory = $true)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$ExpectedVersion
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Full installer rehearsal is restricted to GitHub-hosted Windows CI.'
}
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Elevated CI runner required.' }
$agentServiceName = 'GameServerControlAgent'
if (Get-Service -Name $agentServiceName -ErrorAction SilentlyContinue) { throw 'Existing Agent service.' }
if (Get-Service -Name 'GameServerControlRunner_*' -ErrorAction SilentlyContinue) { throw 'Existing Runner services.' }

$agentPayload = (Resolve-Path -LiteralPath $AgentPackage).Path
$runnerPayload = (Resolve-Path -LiteralPath $RunnerPackage).Path
$id = [Guid]::NewGuid().ToString('N')
$scratch = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)) ('GscInstallerFixture-' + $id)
$fixtureRoot = Join-Path $scratch 'installed'
$installedAgent = Join-Path $fixtureRoot 'Agent'
$installedRunner = Join-Path $fixtureRoot 'Runner'
$fixtureState = Join-Path $scratch 'runner-state'
$fixtureGame = Join-Path $scratch 'game'
$serverId = 'fixture-' + $id
$key = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($serverId))).ToLowerInvariant().Substring(0,16)
$runnerServiceName = 'GameServerControlRunner_' + $key
$runnerAccount = 'NT SERVICE\' + $runnerServiceName
$pipeName = 'gsc-runner-' + $key
$installer = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../deploy/windows/install.ps1')).Path
$fixtureToken = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$fixtureManagedToken = ''
$http = [Net.Http.HttpClient]::new()
$http.Timeout = [TimeSpan]::FromSeconds(5)
$baseUrl = 'http://127.0.0.1:5099'
$agentAssetName = 'GameServerControl-Agent-windows.zip'
$runnerAssetName = 'GameServerControl-Runner-windows.zip'

# The functions are scoped to this test. Only exact fixture URLs are allowed;
# the installer's authenticated loopback health probe uses the real cmdlet.
function Invoke-RestMethod {
    [CmdletBinding()]
    param([uri]$Uri, [hashtable]$Headers, [switch]$UseBasicParsing)
    if ($Uri.AbsoluteUri -ne "https://api.github.com/repos/Nereziel/GameServerControl/releases/tags/v$ExpectedVersion") {
        throw 'Unexpected installer metadata request.'
    }
    Get-Content -LiteralPath (Join-Path $env:GSC_FIXTURE_FEED 'release.json') -Raw | ConvertFrom-Json
}
function Invoke-WebRequest {
    [CmdletBinding()]
    param([uri]$Uri, [string]$OutFile, [switch]$UseBasicParsing, [string]$Method, [int]$TimeoutSec, [hashtable]$Headers)
    if ($Uri.AbsoluteUri -eq 'http://127.0.0.1:5099/api/health' -and -not $OutFile) {
        return Microsoft.PowerShell.Utility\Invoke-WebRequest @PSBoundParameters
    }
    if ([string]::IsNullOrWhiteSpace($OutFile)) { throw 'Expected a fixture download destination.' }
    if ($Uri.AbsoluteUri -eq 'https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip') {
        Copy-Item -LiteralPath $env:GSC_FIXTURE_STEAM -Destination $OutFile
        return
    }
    $name = $Uri.Segments[-1]
    if ($Uri.Host -ne 'gsc-fixture.invalid' -or $name -notin @('GameServerControl-Agent-windows.zip','GameServerControl-Runner-windows.zip','SHA256SUMS')) {
        throw 'Unexpected installer download URL.'
    }
    Copy-Item -LiteralPath (Join-Path $env:GSC_FIXTURE_FEED $name) -Destination $OutFile
}
function Invoke-ScChecked([string[]]$Arguments) {
    $result = & sc.exe @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "SC fixture operation failed: $($result -join ' | ')" }
}
function Invoke-AgentProbe([string]$Path, [string]$Token, [string]$Method = 'GET', [string]$Body = '') {
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($Method), $baseUrl + $Path)
    try {
        $request.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Token)
        if ($Body) { $request.Content = [Net.Http.StringContent]::new($Body, [Text.Encoding]::UTF8, 'application/json') }
        $response = $http.SendAsync($request).GetAwaiter().GetResult()
        try {
            if (-not $response.IsSuccessStatusCode) { throw "Agent probe returned HTTP $([int]$response.StatusCode) for $Path." }
            return $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        } finally { $response.Dispose() }
    } finally { $request.Dispose() }
}
function Get-RunnerRevision {
    # Verify a real framed Ping, not just SCM's Running flag.
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, [IO.Pipes.PipeDirection]::InOut, [IO.Pipes.PipeOptions]::Asynchronous)
    $cts = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(5))
    $phase = 'connect'
    try {
        [void]$pipe.ConnectAsync($cts.Token).GetAwaiter().GetResult()
        $request = [Text.Encoding]::UTF8.GetBytes('{"command":"Ping"}')
        $header = [BitConverter]::GetBytes([int]$request.Length)
        $phase = 'write request'
        [void]$pipe.WriteAsync($header, 0, $header.Length, $cts.Token).GetAwaiter().GetResult()
        [void]$pipe.WriteAsync($request, 0, $request.Length, $cts.Token).GetAwaiter().GetResult()
        [void]$pipe.FlushAsync($cts.Token).GetAwaiter().GetResult()
        $phase = 'read response header'
        # ReadExactlyAsync returns ValueTask. Its awaiter does not guarantee
        # synchronous blocking on an incomplete IValueTaskSource. Convert it
        # to a Task before waiting in PowerShell, rather than racing the pipe.
        [void]$pipe.ReadExactlyAsync($header, 0, 4, $cts.Token).AsTask().GetAwaiter().GetResult()
        $length = [BitConverter]::ToInt32($header, 0)
        if ($length -le 0 -or $length -gt 524288) { throw 'Invalid Runner frame length.' }
        $phase = 'read response payload'
        $buffer = [byte[]]::new($length)
        [void]$pipe.ReadExactlyAsync($buffer, 0, $length, $cts.Token).AsTask().GetAwaiter().GetResult()
        $phase = 'validate Ping response'
        $reply = [Text.Encoding]::UTF8.GetString($buffer) | ConvertFrom-Json
        if (-not $reply.ok -or $reply.manifestRevision -notmatch '^[0-9a-f]{64}$') { throw 'Runner Ping failed.' }
        return $reply.manifestRevision
    } catch {
        throw "Runner IPC fixture failed during $($phase): $($_.Exception.GetBaseException().Message)"
    } finally { $cts.Dispose(); $pipe.Dispose() }
}
function Assert-Services([string]$ExpectedRevision = '') {
    $deadline = [DateTime]::UtcNow.AddSeconds(35)
    $last = 'No response.'
    while ([DateTime]::UtcNow -lt $deadline) {
        try {
            $agentSvc = Get-CimInstance Win32_Service -Filter "Name='$agentServiceName'"
            $runnerSvc = Get-CimInstance Win32_Service -Filter "Name='$runnerServiceName'"
            if ($agentSvc.State -ne 'Running' -or $runnerSvc.State -ne 'Running' -or
                $agentSvc.ProcessId -le 0 -or $runnerSvc.ProcessId -le 0 -or $runnerSvc.StartName -ine $runnerAccount) {
                throw 'Expected running Agent and virtual-account Runner.'
            }
            $health = Invoke-AgentProbe '/api/health' $fixtureToken | ConvertFrom-Json
            if ($health.ok -ne $true) { throw 'Agent is unhealthy.' }
            Invoke-AgentProbe '/api/servers' $fixtureManagedToken | Out-Null
            $revision = Get-RunnerRevision
            if ($ExpectedRevision -and $revision -ne $ExpectedRevision) { throw 'Runner manifest changed.' }
            if (Test-Path -LiteralPath (Join-Path $installedAgent '.update-health-token')) { throw 'Obsolete health credential retained.' }
            return $revision
        } catch { $last = $_.Exception.Message; Start-Sleep -Seconds 1 }
    }
    throw "Agent/Runner did not return to authenticated operation: $last"
}
function Invoke-Install([string]$Mode) {
    $env:GSC_FIXTURE_FEED = Join-Path (Join-Path $scratch 'feed') $Mode
    & $installer
}
function Assert-InstallerFailure([string]$Mode, [string]$ExpectedMessage) {
    $failure = $null
    try { Invoke-Install $Mode } catch { $failure = $_ }
    if ($null -eq $failure) { throw "Installer unexpectedly accepted $Mode." }
    if ($failure.Exception.Message -notlike "*$ExpectedMessage*" -or $failure.Exception.Message -like '*Automatic rollback also failed*') {
        throw "Unexpected failure/recovery outcome for $($Mode): $($failure.Exception.Message)"
    }
}

try {
    # Use the same protected directory creation as the production installer.
    $installerTokens = $null; $installerErrors = $null
    $installerAst = [System.Management.Automation.Language.Parser]::ParseFile($installer,[ref]$installerTokens,[ref]$installerErrors)
    if ($installerErrors.Count -ne 0) { throw 'Production installer has parse errors.' }
    foreach ($functionName in @('Assert-TrustedUpdatePath','New-TrustedUpdateDirectory')) {
        $definition = $installerAst.Find({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $functionName
        },$true)
        if ($null -eq $definition) { throw "Missing $functionName" }
        . ([scriptblock]::Create($definition.Extent.Text))
    }
    New-TrustedUpdateDirectory -Path $scratch
    New-Item -ItemType Directory -Path $fixtureState, $fixtureGame -Force | Out-Null
    $stageAgent = Join-Path $scratch 'payload-agent'
    $stageRunner = Join-Path $scratch 'payload-runner'
    New-Item -ItemType Directory -Path $stageAgent, $stageRunner | Out-Null
    Copy-Item -Path (Join-Path $agentPayload '*') -Destination $stageAgent -Recurse -Force
    Copy-Item -Path (Join-Path $runnerPayload '*') -Destination $stageRunner -Recurse -Force
    $example = Join-Path $stageAgent 'appsettings.json.example'
    $config = Get-Content -LiteralPath $example -Raw | ConvertFrom-Json -AsHashtable
    $config.Agent.Bind = $baseUrl
    $config.Agent.BindHttps = ''
    $config.Agent.BindTailscale = ''
    $config.Agent.ApiToken = $fixtureToken
    $config.Agent.PublicRelay.Url = ''
    $config.Agent.PublicRelay.ApiToken = ''
    $config | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $example -Encoding utf8
    $goodFeed = Join-Path $scratch 'feed/good'
    New-Item -ItemType Directory -Path $goodFeed -Force | Out-Null
    Compress-Archive -Path (Join-Path $stageAgent '*') -DestinationPath (Join-Path $goodFeed $agentAssetName)
    Compress-Archive -Path (Join-Path $stageRunner '*') -DestinationPath (Join-Path $goodFeed $runnerAssetName)
    $steamFixture = Join-Path $scratch 'steamcmd.exe'
    [IO.File]::WriteAllText($steamFixture, 'SteamCMD is not executed during this fixture.')
    Compress-Archive -LiteralPath $steamFixture -DestinationPath (Join-Path $scratch 'steamcmd.zip')
    foreach ($mode in @('early','runner-fails')) {
        $dir = Join-Path $scratch "feed/$mode"
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $goodFeed $agentAssetName) -Destination $dir
        $broken = Join-Path $scratch "broken-$mode"
        New-Item -ItemType Directory -Path $broken | Out-Null
        $file = if ($mode -eq 'early') { 'incomplete.txt' } else { 'GameServerControl.Runner.exe' }
        [IO.File]::WriteAllText((Join-Path $broken $file), 'Intentionally invalid fixture, not an executable.')
        Compress-Archive -Path (Join-Path $broken '*') -DestinationPath (Join-Path $dir $runnerAssetName)
    }
    foreach ($mode in @('good','early','runner-fails')) {
        $dir = Join-Path $scratch "feed/$mode"
        $assets = foreach ($name in @($agentAssetName, $runnerAssetName, 'SHA256SUMS')) {
            @{name=$name;browser_download_url="https://gsc-fixture.invalid/$name"}
        }
        @{tag_name="v$ExpectedVersion";published_at='fixture';assets=@($assets)} |
            ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $dir 'release.json') -Encoding utf8
        @($agentAssetName, $runnerAssetName) | ForEach-Object {
            (Get-FileHash -LiteralPath (Join-Path $dir $_) -Algorithm SHA256).Hash + '  ' + $_
        } | Set-Content -LiteralPath (Join-Path $dir 'SHA256SUMS') -Encoding ascii
    }

    $env:GSC_REPO = 'Nereziel/GameServerControl'
    $env:GSC_INSTALL = $fixtureRoot
    $env:GSC_VERSION = "v$ExpectedVersion"
    $env:GSC_SILENT_UPDATE = '1'
    $env:GSC_FIXTURE_STEAM = Join-Path $scratch 'steamcmd.zip'
    Invoke-Install 'good'
    $installedHelper = Join-Path $fixtureRoot 'Update-GameServerControl.ps1'
    Assert-TrustedUpdatePath -Path $installedHelper -File
    $tokenResult = Invoke-AgentProbe '/api/tokens' $fixtureToken 'POST' '{"id":"installer-smoke","name":"Installer smoke","role":"Admin"}' | ConvertFrom-Json
    $fixtureManagedToken = $tokenResult.token
    if ([string]::IsNullOrWhiteSpace($fixtureManagedToken)) { throw 'No managed token was returned.' }

    # Actual idle Runner using a distinct virtual account. No game is started.
    $manifestPath = Join-Path $fixtureState 'runner.json'
    @{
        ServerId=$serverId;ExecutablePath=(Join-Path $fixtureGame 'not-started.exe')
        WorkingDirectory=$fixtureGame;Arguments=@();InteractiveConsole=$false;AutoStart=$false
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding utf8
    $runnerExe = Join-Path $installedRunner 'GameServerControl.Runner.exe'
    $binPath = '"' + $runnerExe + '" --manifest "' + $manifestPath + '"'
    Invoke-ScChecked @('create', $runnerServiceName, 'binPath=', $binPath, 'start=', 'demand', 'obj=', $runnerAccount)
    $tokens = $null; $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($installer,[ref]$tokens,[ref]$errors)
    if ($errors.Count -ne 0) { throw 'Production installer has parse errors.' }
    foreach ($functionName in @('Set-AgentDirectoryAcl','Set-RunnerDirectoryAcl')) {
        $definition = $ast.Find({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $functionName
        },$true)
        if ($null -eq $definition) { throw "Missing $functionName" }
        $helper = $definition.Body.GetScriptBlock()
        if ($functionName -eq 'Set-AgentDirectoryAcl') { & $helper -Path $fixtureState }
        else { & $helper -Path $installedRunner }
    }
    & icacls.exe $fixtureState /grant ($runnerAccount + ':(OI)(CI)(R)') /T /C | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Runner manifest ACL grant failed.' }
    & icacls.exe $manifestPath /grant ($runnerAccount + ':(R)') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Runner manifest file read grant failed.' }
    Start-Service -Name $runnerServiceName
    $revision = Assert-Services
    Set-Service -Name $agentServiceName -StartupType Manual
    $agentHash = (Get-FileHash -LiteralPath (Join-Path $installedAgent 'GameServerControl.Agent.exe')).Hash
    $runnerHash = (Get-FileHash -LiteralPath $runnerExe).Hash
    $manifestHash = (Get-FileHash -LiteralPath $manifestPath).Hash

    function Assert-Restored {
        Assert-Services $revision | Out-Null
        if ((Get-FileHash -LiteralPath (Join-Path $installedAgent 'GameServerControl.Agent.exe')).Hash -ne $agentHash -or
            (Get-FileHash -LiteralPath $runnerExe).Hash -ne $runnerHash -or
            (Get-FileHash -LiteralPath $manifestPath).Hash -ne $manifestHash) {
            throw 'Restored Agent/Runner payload or manifest changed.'
        }
        if ((Get-CimInstance Win32_Service -Filter "Name='$agentServiceName'").StartMode -ne 'Manual') { throw 'Agent startup mode changed.' }
        foreach ($previous in @("$installedAgent.previous", "$installedRunner.previous")) {
            if (Test-Path -LiteralPath $previous) { throw 'Unexpected unresolved previous payload after rollback.' }
        }
    }

    Invoke-Install 'good'
    Assert-Restored
    Write-Host 'Complete Windows installer: clean installation and successful Agent/Runner update passed.'

    Assert-InstallerFailure 'early' 'Runner executable missing'
    Assert-Restored
    Write-Host 'Complete Windows installer: early extraction failure restored Agent and Runner.'

    Assert-InstallerFailure 'runner-fails' 'failed health or Runner restart verification'
    Assert-Restored
    if (@(Get-ChildItem -LiteralPath $fixtureRoot -Directory -Filter 'Agent.failed-*').Count -ne 2 -or
        @(Get-ChildItem -LiteralPath $fixtureRoot -Directory -Filter 'Runner.failed-*').Count -ne 2) {
        throw 'Failed Agent/Runner payloads were not preserved.'
    }
    Write-Host 'Complete Windows installer: failed virtual-account Runner restart restored both payloads and authenticated IPC.'
} finally {
    $http.Dispose()
    foreach ($name in @($runnerServiceName,$agentServiceName)) {
        $service = Get-Service -Name $name -ErrorAction SilentlyContinue
        if ($service) {
            try {
                Stop-Service -Name $name -Force -ErrorAction Stop
                $service.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30))
                Invoke-ScChecked @('delete',$name)
            } catch { Write-Warning "Fixture service cleanup failed for $($name): $($_.Exception.Message)" }
        }
    }
    if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue }
}
