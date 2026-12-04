# Cross-platform package smoke: run the actual self-contained executable and
# exercise a clean configuration plus a disposable payload replacement. No
# production services, game folders, credentials, or external hosts are used.
param(
    [Parameter(Mandatory = $true)][string]$PackageDirectory,
    [Parameter(Mandatory = $true)][string]$ExpectedVersion,
    [switch]$UpgradeFromV121,
    [switch]$AsService,
    [ValidateRange(0, 14400)][int]$SoakSeconds = 0
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
# Service creation is only for the disposable GitHub-hosted CI VM. Never
# install, stop or remove a real user's Agent as part of this test.
if ($AsService -and (-not $UpgradeFromV121 -or $env:GITHUB_ACTIONS -ne 'true' -or
    $env:RUNNER_ENVIRONMENT -ne 'github-hosted')) {
    throw 'Native service rehearsal is restricted to a GitHub-hosted CI upgrade test.'
}
$fixtureId = [Guid]::NewGuid().ToString('N').Substring(0, 12)
$scratchBase = if ($AsService -and $IsWindows) { $env:ProgramData }
    elseif ($AsService) { '/var/lib' } else { [IO.Path]::GetTempPath() }
$scratch = Join-Path $scratchBase ('gsc-package-smoke-' + $fixtureId)
$original = Join-Path $scratch 'original'
$replacement = Join-Path $scratch 'replacement'
$active = $original
$svcName = 'GscPackageSmoke' + $fixtureId
$unitName = "gsc-package-smoke-$fixtureId.service"
$serviceUser = "gscsmoke$fixtureId"
$serviceCreated = $false
$userCreated = $false
$unitPath = "/etc/systemd/system/$unitName"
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

function Invoke-NativeChecked {
    param([string]$Program, [string[]]$Arguments)
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program failed (exit $LASTEXITCODE)." }
}

function Initialize-ServiceFixture {
    if ($IsWindows) {
        if (Get-Service -Name $svcName -ErrorAction SilentlyContinue) { throw 'Fixture service name already exists.' }
        $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
        if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'Windows service fixture requires an elevated CI runner.'
        }
        # The old executable requires this switch; the separate clean candidate
        # test already exercises the new default without it.
        $binaryPath = '"' + (Join-Path $active $executable) + '" --hostBuilder:reloadConfigOnChange=false'
        New-Service -Name $svcName -BinaryPathName $binaryPath -StartupType Manual | Out-Null
        $script:serviceCreated = $true
    } else {
        if ((& id -u) -ne '0') { throw 'Linux native service test must run as root in the hosted CI VM.' }
        if (Test-Path -LiteralPath $unitPath) { throw 'Fixture systemd unit already exists.' }
        Invoke-NativeChecked useradd @('--system', '--user-group', '--no-create-home', '--shell', '/usr/sbin/nologin', $serviceUser)
        $script:userCreated = $true
        Invoke-NativeChecked chmod @('711', '--', $scratch)
        $game = Join-Path $scratch 'games'
        $backups = Join-Path $scratch 'backups'
        New-Item -ItemType Directory -Path $game, $backups | Out-Null
        Invoke-NativeChecked chown @("$($serviceUser):$serviceUser", $game, $backups)
        # Reuse the production systemd hardening; change only fixture paths,
        # identity and the baseline's restart-only config flag.
        $unit = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../deploy/linux/gameservercontrol-agent.service') -Raw
        $unit = $unit.Replace('User=gsc', "User=$serviceUser").Replace('Group=gsc', "Group=$serviceUser")
        $unit = $unit.Replace('/opt/gameservercontrol/agent', $active).Replace('/srv/gameservers', $game).Replace('/var/lib/gameservercontrol/backups', $backups)
        $unit = $unit.Replace("ExecStart=$active/GameServerControl.Agent", "ExecStart=$active/GameServerControl.Agent --hostBuilder:reloadConfigOnChange=false")
        [IO.File]::WriteAllText($unitPath, $unit)
        $script:serviceCreated = $true
        Invoke-NativeChecked systemctl @('daemon-reload')
    }
}

function Write-LinuxServiceDiagnostics([string]$Phase, [string]$Version) {
    # Only disposable CI services using synthetic credentials reach this path.
    # Do not dump configuration files, token state or raw HTTP bodies.
    Write-Host "Service diagnostics for $Phase (expected version $Version):"
    & systemctl show $unitName --property=ActiveState,SubState,Result,ExecMainCode,ExecMainStatus,MainPID,NRestarts,WorkingDirectory
    & stat -c '%a %U:%G %n' -- $active (Join-Path $active $executable) (Join-Path $active 'appsettings.json') (Join-Path $active 'secret-protection.key') (Join-Path $active '.update-health-token')
    try {
        $health = Invoke-Probe '/api/health' $healthToken
        Write-Host "Health HTTP $($health.Status); version=$($health.Headers['X-GameServerControl-Version']); PID=$($health.Headers['X-GameServerControl-Pid'])"
    } catch { Write-Host 'No HTTP response from the fixture.' }
    $journal = (& journalctl -u $unitName -n 100 --no-pager -o cat 2>&1 | Out-String)
    foreach ($secret in @($bootstrap, $healthToken, $managed)) {
        if (-not [string]::IsNullOrWhiteSpace($secret)) { $journal = $journal.Replace($secret, '[redacted]') }
    }
    $journal = [regex]::Replace($journal, 'enc:v1:[A-Za-z0-9:+/=_-]+', '[redacted-envelope]')
    Write-Host $journal
}

function Get-ServiceFixturePid {
    if ($IsWindows) {
        return [int](Get-CimInstance Win32_Service -Filter "Name='$svcName'").ProcessId
    }
    $value = & systemctl show $unitName --property=MainPID --value
    if ($LASTEXITCODE -ne 0) { throw 'Could not query fixture systemd MainPID.' }
    return [int]$value
}

function Invoke-InstallerHealthGate([string]$Version) {
    # Exercise the actual installer health gate against the actual OS service.
    # The independent PID check below additionally binds the response to SCM/systemd.
    if ($IsWindows) {
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile(
            (Join-Path $PSScriptRoot '../deploy/windows/install.ps1'), [ref]$tokens, [ref]$errors)
        if ($errors.Count -ne 0) { throw 'Windows installer parse failed.' }
        $definition = $ast.Find({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Test-AgentUpdateHealth'
        }, $true)
        if ($null -eq $definition) { throw 'Installer health gate missing.' }
        $gate = $definition.Body.GetScriptBlock()
        return [bool](& $gate -Url ($baseUrl + '/api/health') -Token $healthToken -ExpectedVersion $Version -TimeoutSeconds 20)
    }
    $source = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../deploy/linux/install-from-release.sh') -Raw
    $match = [regex]::Match($source, '(?ms)^wait_for_agent_health\(\) \{\r?\n.*?^\}\r?$')
    if (-not $match.Success) { throw 'Linux installer health gate missing.' }
    $helper = Join-Path $scratch 'service-health.sh'
    $body = $match.Value + [Environment]::NewLine + 'UNIT_NAME="$1"; tmp_dir="$2"; wait_for_agent_health "$3" "$4" "$5"'
    [IO.File]::WriteAllText($helper, $body)
    & bash $helper $unitName $scratch ($baseUrl + '/api/health') $healthToken $Version
    $code = $LASTEXITCODE
    if ($code -notin @(0, 1)) { throw "Installer health gate failed unexpectedly ($code)." }
    return $code -eq 0
}

function Stop-Agent {
    if ($AsService) {
        if ($script:serviceCreated) {
            if ($IsWindows) {
                $service = Get-Service -Name $svcName -ErrorAction Stop
                if ($service.Status -ne 'Stopped') {
                    Stop-Service -Name $svcName -ErrorAction Stop
                    $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
                }
            } else {
                Invoke-NativeChecked systemctl @('stop', $unitName)
            }
        }
        if ($null -ne $script:process) {
            try {
                if (-not $script:process.WaitForExit(30000)) { throw 'Fixture service process did not stop.' }
            } finally {
                $script:process.Dispose()
                $script:process = $null
            }
        }
        return
    }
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
    if ($AsService) {
        if ($Directory -ne $active) { throw 'Native service must always use the same installed directory.' }
        if ($IsWindows) {
            Start-Service -Name $svcName -ErrorAction Stop
            (Get-Service -Name $svcName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
        } else {
            Invoke-NativeChecked chown @('-R', "$($serviceUser):$serviceUser", '--', $active)
            Invoke-NativeChecked chmod @('700', '--', $active)
            Invoke-NativeChecked chmod @('600', '--', (Join-Path $active '.update-health-token'))
            # Like the release installer, reload the unit after replacing the
            # payload at its stable path, and fail if systemd rejects startup.
            Invoke-NativeChecked systemctl @('daemon-reload')
            try { Invoke-NativeChecked systemctl @('start', $unitName) }
            catch {
                Write-LinuxServiceDiagnostics $Phase $Version
                throw
            }
        }
        if (-not (Invoke-InstallerHealthGate $Version)) {
            if (-not $IsWindows -and $Phase -ne 'rejected') { Write-LinuxServiceDiagnostics $Phase $Version }
            throw "Packaged Agent health/version/process identity did not match in $Phase (installer service gate)."
        }
        $servicePid = Get-ServiceFixturePid
        if ($servicePid -le 0) { throw 'Fixture service has no active process.' }
        $script:process = Get-Process -Id $servicePid -ErrorAction Stop
    } else {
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
    }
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

    if ($AsService) { Initialize-ServiceFixture }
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
    Copy-UpgradeState
    if (Test-Path -LiteralPath (Join-Path $replacement '.update-health-token')) {
        throw 'Upgrade copied an obsolete update-health credential.'
    }
    Remove-Item -LiteralPath (Join-Path $original '.update-health-token') -Force
    $preserved = Get-Content -LiteralPath (Join-Path $replacement 'appsettings.json') -Raw | ConvertFrom-Json
    if ($preserved.Agent.ApiToken -ne $envelope) { throw 'Upgrade changed the encrypted bootstrap credential.' }

    if ($AsService) {
        # The service remains registered with the original executable path.
        # Swap the payload directories while it is stopped.
        $previous = Join-Path $scratch 'previous'
        Move-Item -LiteralPath $original -Destination $previous
        Move-Item -LiteralPath $replacement -Destination $active
        $original = $previous
        $replacement = $active
    }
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
    if ($AsService) { Write-Host 'Native SCM/systemd service upgrade, installer health gate and rollback passed.' }
    Write-Host "Self-contained Agent ${ExpectedVersion}: clean startup, health/version, Web UI, scoped authentication and replacement-state recovery passed."
}
finally {
    try {
        Stop-Agent
    } finally {
        if ($AsService) {
            if ($script:serviceCreated) {
                if ($IsWindows) {
                    Invoke-NativeChecked sc.exe @('delete', $svcName)
                } else {
                    Remove-Item -LiteralPath $unitPath -Force -ErrorAction Stop
                    Invoke-NativeChecked systemctl @('daemon-reload')
                    & systemctl reset-failed $unitName 2>$null
                }
            }
            if ($script:userCreated) { Invoke-NativeChecked userdel @($serviceUser) }
        }
        $http.Dispose()
        if (Test-Path -LiteralPath $scratch) {
            Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}
