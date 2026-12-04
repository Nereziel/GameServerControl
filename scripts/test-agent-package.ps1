# Cross-platform package smoke: run the actual self-contained executable and
# exercise a clean configuration plus a disposable payload replacement. No
# production services, game folders, credentials, or external hosts are used.
param(
    [Parameter(Mandatory = $true)][string]$PackageDirectory,
    [Parameter(Mandatory = $true)][string]$ExpectedVersion,
    [switch]$UpgradeFromV121,
    [ValidateRange(0, 14400)][int]$SoakSeconds = 0
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('gsc-package-smoke-' + [Guid]::NewGuid().ToString('N'))
$original = Join-Path $scratch 'original'
$replacement = Join-Path $scratch 'replacement'
$process = $null
$baselineVersion = if ($UpgradeFromV121) { '1.2.1' } else { $ExpectedVersion }
$http = [Net.Http.HttpClient]::new()
$http.Timeout = [TimeSpan]::FromSeconds(3)
$executable = if ($IsWindows) { 'GameServerControl.Agent.exe' } else { 'GameServerControl.Agent' }
$bootstrap = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$healthToken = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$managed = $null

function Get-PublishedBaseline {
    # Pin both the tag and the digest from the published v1.2.1 assets.
    # Do not execute an unverified mutable latest-release download.
    $name = if ($IsWindows) { 'GameServerControl-Agent-windows.zip' } else { 'GameServerControl-Agent-linux.tar.gz' }
    $digest = if ($IsWindows) {
        'c77837886f3b32ef21a66587d7b32320d9516546267b23e819528d9f10489e5f'
    } else {
        '56218d99d9ed0724aa41d7643379c9918e78efb2d26897f469d7b2e264aa06a2'
    }
    $archive = Join-Path $scratch $name
    Invoke-WebRequest -Uri "https://github.com/Nereziel/GameServerControl/releases/download/v1.2.1/$name" -OutFile $archive -TimeoutSec 180
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $digest) {
        throw 'Published v1.2.1 package SHA-256 mismatch.'
    }
    $destination = Join-Path $scratch 'published-baseline'
    New-Item -ItemType Directory -Path $destination | Out-Null
    if ($IsWindows) {
        Expand-Archive -LiteralPath $archive -DestinationPath $destination
    } else {
        & tar -xzf $archive -C $destination
        if ($LASTEXITCODE -ne 0) { throw 'Could not extract published v1.2.1 package.' }
    }
    Write-Host 'Verified official v1.2.1 package digest.'
    return $destination
}

function Copy-Payload([string]$Destination, [string]$Payload = $package) {
    New-Item -ItemType Directory -Path $Destination -ErrorAction Stop | Out-Null
    foreach ($item in (Get-ChildItem -LiteralPath $Payload -Force)) {
        Copy-Item -LiteralPath $item.FullName -Destination $Destination -Recurse -Force -ErrorAction Stop
    }
    foreach ($required in @($executable, 'appsettings.json.example', 'WebUi/index.html', 'WebUi/core.js', 'WebUi/styles.css')) {
        if (-not (Test-Path -LiteralPath (Join-Path $Destination $required) -PathType Leaf)) {
            throw "Published Agent package is missing $required"
        }
    }
    if (-not $IsWindows) {
        # PowerShell copies may differ in their treatment of executable bits.
        & chmod u+x -- (Join-Path $Destination $executable)
        if ($LASTEXITCODE -ne 0) { throw 'Could not make copied Agent executable.' }
    }
}

function Invoke-Probe([string]$Path, [string]$Token = '', [string]$Method = 'GET', [string]$Body = '') {
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($Method), $baseUrl + $Path)
    try {
        if ($Token) {
            $request.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Token)
        }
        if ($Body) {
            $request.Content = [Net.Http.StringContent]::new($Body, [Text.Encoding]::UTF8, 'application/json')
        }
        $response = $http.SendAsync($request).GetAwaiter().GetResult()
        try {
            $headers = @{}
            foreach ($header in $response.Headers) { $headers[$header.Key] = $header.Value -join ',' }
            return @{
                Status = [int]$response.StatusCode
                Headers = $headers
                Body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            }
        } finally { $response.Dispose() }
    } finally { $request.Dispose() }
}

function Assert-Status($Response, [int]$Expected, [string]$Label) {
    if ($Response.Status -ne $Expected) {
        # The response may contain a synthetic token. Do not dump its contents.
        throw "$Label returned HTTP $($Response.Status); expected $Expected."
    }
}

function Stop-Agent {
    if ($null -ne $script:process) {
        try {
            if (-not $script:process.HasExited) { $script:process.Kill($true) }
            if (-not $script:process.WaitForExit(10000)) { throw 'Test Agent did not exit.' }
        } finally {
            $script:process.Dispose()
            $script:process = $null
        }
    }
}

function Start-Agent([string]$Directory, [string]$Phase, [string]$Version = $ExpectedVersion, [switch]$Baseline) {
    # Installers create this credential only for the scoped health/version gate.
    [IO.File]::WriteAllText((Join-Path $Directory '.update-health-token'), $healthToken)
    $launch = @{
        FilePath = (Join-Path $Directory $executable)
        WorkingDirectory = $Directory
        PassThru = $true
        RedirectStandardOutput = (Join-Path $scratch "$Phase.stdout")
        RedirectStandardError = (Join-Path $scratch "$Phase.stderr")
    }
    if ($Baseline) {
        # v1.2.1 predates the fix for configuration watchers replacing decrypted
        # bootstrap secrets. Use its supported restart-only host setting to
        # establish a working previous installation, without modifying its binaries.
        $launch.ArgumentList = @('--hostBuilder:reloadConfigOnChange=false')
    }
    $script:process = Start-Process @launch
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    $successes = 0
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($script:process.HasExited) { throw "Packaged Agent exited during $Phase with code $($script:process.ExitCode)." }
        $result = $null
        try { $result = Invoke-Probe '/api/health' $healthToken } catch { }
        if ($null -ne $result -and $result.Status -eq 200) {
            if (($result.Body | ConvertFrom-Json).ok -ne $true -or
                $result.Headers['X-GameServerControl-Version'] -ne $Version -or
                $result.Headers['X-GameServerControl-Pid'] -ne [string]$script:process.Id) {
                throw "Packaged Agent health/version/process identity did not match in $Phase."
            }
            $successes++
            if ($successes -eq 3) { return }
        } else { $successes = 0 }
        Start-Sleep -Milliseconds 400
    }
    throw "Packaged Agent did not pass authenticated health in $Phase."
}

function Verify-Access {
    Assert-Status (Invoke-Probe '/api/health') 401 'Unauthenticated health'
    Assert-Status (Invoke-Probe '/api/servers' $healthToken) 401 'Health-only credential outside health'
    Assert-Status (Invoke-Probe '/api/servers' $bootstrap) 200 'Bootstrap Admin credential'
    Assert-Status (Invoke-Probe '/') 200 'Web UI shell'
    Assert-Status (Invoke-Probe '/webui/core.js') 200 'Web UI JavaScript'
    Assert-Status (Invoke-Probe '/webui/styles.css') 200 'Web UI styles'
}

function Copy-UpgradeState {
    # Invoke exactly the installer preservation function rather than implementing
    # a second, test-only version of the upgrade.
    if ($IsWindows) {
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Join-Path $PSScriptRoot '../deploy/windows/install.ps1'), [ref]$tokens, [ref]$errors)
        if ($errors.Count -ne 0) { throw 'Windows installer parse failed.' }
        $function = $ast.Find({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Copy-AgentState'
        }, $true)
        if ($null -eq $function) { throw 'Missing Windows state-copy function.' }
        $copy = $function.Body.GetScriptBlock()
        & $copy -Source $original -Destination $replacement
    } else {
        $source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '../deploy/linux/install-from-release.sh'))
        $match = [regex]::Match($source, '(?ms)^preserve_agent_state\(\) \{\r?\n.*?^\}\r?$')
        if (-not $match.Success) { throw 'Missing Linux state-copy function.' }
        $helper = Join-Path $scratch 'copy-state.sh'
        [IO.File]::WriteAllText($helper, $match.Value.Replace("`r`n", "`n") + "`n" + 'preserve_agent_state "$1" "$2"' + "`n")
        & bash $helper $original $replacement
        if ($LASTEXITCODE -ne 0) { throw 'Linux installer state copy failed.' }
    }
}

try {
    New-Item -ItemType Directory -Path $scratch | Out-Null
    if ($UpgradeFromV121) {
        $baseline = Get-PublishedBaseline
        Copy-Payload $original $baseline
    } else {
        Copy-Payload $original
    }
    Copy-Payload $replacement

    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        $baseUrl = 'http://127.0.0.1:' + ([Net.IPEndPoint]$listener.LocalEndpoint).Port
    } finally { $listener.Stop() }

    $config = Get-Content -LiteralPath (Join-Path $original 'appsettings.json.example') -Raw | ConvertFrom-Json -AsHashtable
    $config.Agent.Bind = $baseUrl
    $config.Agent.BindHttps = ''
    $config.Agent.BindTailscale = ''
    $config.Agent.ApiToken = $bootstrap
    $config.Agent.ServersJsonPath = 'servers.json'
    $config.Agent.PublicRelay.Url = ''
    $config.Agent.PublicRelay.ApiToken = ''
    $settings = Join-Path $original 'appsettings.json'
    $config | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $settings -Encoding utf8
    [IO.File]::WriteAllText((Join-Path $original 'servers.json'), '{"Servers":[]}')

    Start-Agent $original 'clean' -Version $baselineVersion -Baseline:$UpgradeFromV121
    Verify-Access
    $created = Invoke-Probe '/api/tokens' $bootstrap 'POST' '{"id":"package-smoke","name":"Package smoke","role":"Admin"}'
    Assert-Status $created 200 'Create managed Admin'
    $managed = ($created.Body | ConvertFrom-Json).token
    if ([string]::IsNullOrWhiteSpace($managed)) { throw 'Managed token was not returned.' }
    Assert-Status (Invoke-Probe '/api/servers' $managed) 200 'Managed Admin credential'

    $stored = Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json
    $envelope = $stored.Agent.ApiToken
    if ($envelope -notlike 'enc:v1:*' -or $envelope -eq $bootstrap) {
        throw 'Bootstrap credential was not protected in persisted configuration.'
    }
    Assert-Status (Invoke-Probe '/api/servers' $envelope) 401 'Encrypted envelope must not authenticate'
    Stop-Agent
    $tokenState = Join-Path $original 'tokens.json'
    if ((Get-Content -LiteralPath $tokenState -Raw).Contains($managed)) {
        throw 'Managed token persisted as reusable plaintext.'
    }

    # Stage a replacement from the untouched distribution, then copy committed state.
    # Do not retain the old process's temporary health credential.
    Remove-Item -LiteralPath (Join-Path $original '.update-health-token') -Force
    Copy-UpgradeState
    if (Test-Path -LiteralPath (Join-Path $replacement '.update-health-token')) {
        throw 'Upgrade copied an obsolete update-health credential.'
    }
    $preserved = Get-Content -LiteralPath (Join-Path $replacement 'appsettings.json') -Raw | ConvertFrom-Json
    if ($preserved.Agent.ApiToken -ne $envelope) { throw 'Upgrade changed the encrypted bootstrap credential.' }

    Start-Agent $replacement 'replacement'
    Verify-Access
    Assert-Status (Invoke-Probe '/api/servers' $managed) 200 'Preserved managed Admin credential'
    Assert-Status (Invoke-Probe '/api/servers' $envelope) 401 'Preserved encrypted envelope must not authenticate'
    Remove-Item -LiteralPath (Join-Path $replacement '.update-health-token') -Force
    Assert-Status (Invoke-Probe '/api/health' $healthToken) 401 'Revoked update-health credential'

    if ($SoakSeconds -gt 0) {
        # Read-only workload: a stable PID, bounded memory and no mutation audit
        # growth. These generous bounds catch runaway regressions, not normal GC.
        $audit = Join-Path $replacement 'Logs/audit'
        function AuditBytes {
            $total = 0L
            if (Test-Path -LiteralPath $audit) {
                foreach ($file in (Get-ChildItem -LiteralPath $audit -Filter 'audit-*.jsonl' -File)) {
                    $total += $file.Length
                }
            }
            return $total
        }
        $auditBefore = AuditBytes
        $script:process.Refresh()
        $memoryBefore = $script:process.WorkingSet64
        $peak = $memoryBefore
        $requests = 0
        $until = [DateTime]::UtcNow.AddSeconds($SoakSeconds)
        while ([DateTime]::UtcNow -lt $until) {
            if ($script:process.HasExited) { throw 'Agent exited during soak.' }
            foreach ($path in @('/api/health', '/api/servers', '/api/status')) {
                Assert-Status (Invoke-Probe $path $managed) 200 "Soak $path"
                $requests++
            }
            $script:process.Refresh()
            $peak = [Math]::Max($peak, $script:process.WorkingSet64)
            if ($peak -gt 768MB -or $peak - $memoryBefore -gt 256MB) { throw 'Empty Agent memory grew beyond the soak bound.' }
            Start-Sleep -Seconds 1
        }
        if ((AuditBytes) -ne $auditBefore) { throw 'Read-only soak unexpectedly appended mutation audit events.' }
        Write-Host "Read-only soak: $requests successful requests; peak working set $([Math]::Round($peak / 1MB, 1)) MiB."
    }

    Stop-Agent

    if ($UpgradeFromV121) {
        # Reject a running replacement with the wrong expected version, then
        # restore the untouched previous payload at the replacement path.
        # This is an isolated payload rollback, not a system-service install.
        $rejected = $false
        try {
            Start-Agent $replacement 'rejected' -Version '9999.9999.9999'
        } catch {
            if ($_.Exception.Message -notlike '*health/version/process identity did not match*') { throw }
            $rejected = $true
        } finally { Stop-Agent }
        if (-not $rejected) { throw 'Mismatched replacement version was accepted.' }
        $failed = Join-Path $scratch 'failed-replacement'
        Move-Item -LiteralPath $replacement -Destination $failed
        Move-Item -LiteralPath $original -Destination $replacement
        Start-Agent $replacement 'rollback' -Version $baselineVersion -Baseline
        Verify-Access
        Assert-Status (Invoke-Probe '/api/servers' $managed) 200 'Restored previous managed Admin credential'
        Stop-Agent
        Write-Host 'Published v1.2.1 -> candidate upgrade and rejected-candidate payload rollback passed.'
    }
    Write-Host "Self-contained Agent ${ExpectedVersion}: clean startup, health/version, Web UI, scoped authentication and replacement-state recovery passed."
}
finally {
    Stop-Agent
    $http.Dispose()
    if (Test-Path -LiteralPath $scratch) {
        Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
    }
}
