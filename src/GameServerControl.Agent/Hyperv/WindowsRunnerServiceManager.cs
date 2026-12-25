using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Hyperv;

public sealed class WindowsRunnerServiceManager : IWindowsRunnerServiceManager
{
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(20);
    private static readonly JsonSerializerOptions ManifestJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly WindowsRunnerPipeClient _client;
    private readonly ILogger<WindowsRunnerServiceManager> _logger;
    private readonly ConcurrentDictionary<string, string> _provisionedFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _provisionGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _startGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _deprovisioning = new(StringComparer.OrdinalIgnoreCase);

    public WindowsRunnerServiceManager(WindowsRunnerPipeClient client, ILogger<WindowsRunnerServiceManager> logger)
    {
        _client = client;
        _logger = logger;
    }

    public bool Supports(ServerDef def) => OperatingSystem.IsWindows() && def.HostingMode == HostingMode.BareMetal;

    public async Task<RunnerResponse> StartAsync(ServerDef def, CancellationToken ct = default)
    {
        if (!Supports(def)) return new RunnerResponse(false, "Windows Runner is not applicable to this server.");
        // Serialize starts per server so a manifest refresh cannot race another Start request.
        var gate = _startGates.GetOrAdd(def.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Do not change the SCM identity of a live Runner before checking its token.
            var preflight = await RefuseUnexpectedRunningAccountAsync(RunnerIdentity.ForServer(def.Id), ct);
            if (!preflight.Ok) return new RunnerResponse(false, preflight.Error);

            var provision = await EnsureProvisionedAsync(def, ct);
            if (!provision.Ok) return new RunnerResponse(false, provision.Error);
            var serviceIdentity = await EnsureExpectedServiceAccountAsync(def, provision.Identity, ct);
            if (!serviceIdentity.Ok) return new RunnerResponse(false, serviceIdentity.Error);

            var started = await EnsureRunnerServiceRunningAsync(provision.Identity, ct);
            if (!started.Ok) return new RunnerResponse(false, started.Error);

            var current = await ReadManifestAsync(ManifestPath(provision.Identity), ct);
            if (current is null)
                return new RunnerResponse(false, "Runner manifest is unavailable after provisioning.");

            var live = await SendRunnerWithStartupRetryAsync(provision.Identity, new RunnerRequest(RunnerCommand.Ping), ct);
            if (live.TransportFailure || !live.Response.Ok)
                return new RunnerResponse(false, "Cannot verify the active Runner configuration: " + live.Response.Error);

            if (!string.Equals(current.Revision(), live.Response.ManifestRevision, StringComparison.Ordinal))
            {
                // Never stop a Runner service while its game is running: an old manifest
                // can still be needed to locate and gracefully stop that process.
                var find = await SendRunnerWithStartupRetryAsync(provision.Identity, new RunnerRequest(RunnerCommand.Find), ct);
                if (find.TransportFailure || !find.Response.Ok)
                    return new RunnerResponse(false, "Cannot safely refresh Runner configuration: " + find.Response.Error);

                var decision = RunnerManifestUpdate.Decide(
                    current.Revision(), live.Response.ManifestRevision, find.Response.Pid is not null);
                if (decision == RunnerManifestUpdateAction.DeferUntilStopped)
                    return new RunnerResponse(false, "Runner settings changed while the game is running. Stop the game before starting with the new configuration.");

                if (decision == RunnerManifestUpdateAction.RestartIdle)
                {
                    var refreshed = await RestartIdleRunnerServiceAsync(provision.Identity, ct);
                    if (!refreshed.Ok) return new RunnerResponse(false, refreshed.Error);

                    live = await SendRunnerWithStartupRetryAsync(provision.Identity, new RunnerRequest(RunnerCommand.Ping), ct);
                    if (live.TransportFailure || !live.Response.Ok ||
                        !string.Equals(current.Revision(), live.Response.ManifestRevision, StringComparison.Ordinal))
                        return new RunnerResponse(false, "Runner restart did not activate the latest launch configuration.");
                }
            }

            var launch = await SendRunnerWithStartupRetryAsync(provision.Identity, new RunnerRequest(RunnerCommand.Start), ct);
            return launch.Response;
        }
        finally { gate.Release(); }
    }

    private async Task<RunnerPipeResult> SendRunnerWithStartupRetryAsync(
        RunnerIdentityInfo identity, RunnerRequest request, CancellationToken ct)
    {
        RunnerPipeResult last = default;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            last = await _client.SendDetailedAsync(identity, request, ct);
            if (!last.TransportFailure) return last;
            if (attempt < 3) await Task.Delay(350, ct);
        }
        return last;
    }

    private async Task<(bool Ok, string Error)> RestartIdleRunnerServiceAsync(
        RunnerIdentityInfo identity, CancellationToken ct)
    {
        var stopped = await RunToolAsync("sc.exe", ["stop", identity.ServiceName], ToolTimeout, ct);
        if (!stopped.Ok && !stopped.Output.Contains("1062", StringComparison.OrdinalIgnoreCase))
            return (false, "Could not stop idle Runner to refresh configuration: " + stopped.Output);

        // Do not issue sc start while the previous instance is still STOP_PENDING.
        var isStopped = false;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var query = await RunToolAsync("sc.exe", ["query", identity.ServiceName], ToolTimeout, ct);
            if (query.Ok && query.Output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
            {
                isStopped = true;
                break;
            }
            await Task.Delay(250, ct);
        }
        if (!isStopped) return (false, "Timed out waiting for idle Runner to stop before refresh.");

        var started = await EnsureRunnerServiceRunningAsync(identity, ct);
        return started.Ok ? (true, "") : (false, "Could not restart Runner with updated settings: " + started.Error);
    }

    public async Task<RunnerResponse> FindAsync(ServerDef def, CancellationToken ct = default) =>
        await SendForServerAsync(def, new RunnerRequest(RunnerCommand.Find), ct);

    public async Task<RunnerResponse> StopAsync(ServerDef def, bool force, CancellationToken ct = default) =>
        await SendForServerAsync(def, new RunnerRequest(RunnerCommand.Stop, Force: force), ct);

    public async Task<RunnerResponse> ConsoleStateAsync(ServerDef def, CancellationToken ct = default) =>
        await SendForServerAsync(def, new RunnerRequest(RunnerCommand.ConsoleState), ct);

    public Task<RunnerResponse> PollConsoleStateAsync(ServerDef def, string? consoleGeneration, long afterSequence, CancellationToken ct = default) =>
        _client.SendAsync(
            RunnerIdentity.ForServer(def.Id),
            new RunnerRequest(RunnerCommand.ConsoleState, AfterSequence: afterSequence, ConsoleGeneration: consoleGeneration),
            ct);

    public async Task<RunnerResponse> SendConsoleInputAsync(ServerDef def, string command, CancellationToken ct = default) =>
        await SendForServerAsync(def, new RunnerRequest(RunnerCommand.SendConsoleInput, ConsoleInput: command), ct);

    public async Task<RunnerResponse> ApplyWindroseWorldAsync(ServerDef def, string relative, CancellationToken ct = default)
    {
        if (!Supports(def) || !WindroseLayout.Supports(def)) return new RunnerResponse(false, "Windrose Runner required.");
        var provision = await EnsureProvisionedAsync(def, ct);
        if (!provision.Ok) return new RunnerResponse(false, provision.Error);
        // Never retry a database mutation after an ambiguous pipe failure.
        return await _client.SendAsync(provision.Identity,
            new RunnerRequest(RunnerCommand.ApplyWindroseWorld, WorldDescriptionRelative: relative), ct);
    }

    public async Task<RunnerResponse> KillExtrasAsync(ServerDef def, CancellationToken ct = default) =>
        await SendForServerAsync(def, new RunnerRequest(RunnerCommand.KillExtras), ct);

    public async Task<bool?> GetAutostartAsync(ServerDef def, CancellationToken ct = default)
    {
        if (!Supports(def)) return null;
        var identity = RunnerIdentity.ForServer(def.Id);
        var manifestPath = ManifestPath(identity);
        if (File.Exists(manifestPath))
        {
            var manifest = await ReadManifestAsync(manifestPath, ct);
            if (manifest is not null) return manifest.AutoStart;
        }
        if (!string.IsNullOrWhiteSpace(def.ScheduledTaskName))
            return await QueryLegacyTaskEnabledAsync(def.ScheduledTaskName, ct);
        return false;
    }

    public async Task<(bool Ok, string Error)> SetAutostartAsync(ServerDef def, bool enabled, CancellationToken ct = default)
    {
        if (!Supports(def)) return (false, "Windows Runner autostart applies only to Windows BareMetal servers.");
        var preflight = await RefuseUnexpectedRunningAccountAsync(RunnerIdentity.ForServer(def.Id), ct);
        if (!preflight.Ok) return preflight;
        var provision = await EnsureProvisionedAsync(def, ct);
        if (!provision.Ok) return (false, provision.Error);
        var serviceIdentity = await EnsureExpectedServiceAccountAsync(def, provision.Identity, ct);
        if (!serviceIdentity.Ok) return serviceIdentity;

        var manifestPath = ManifestPath(provision.Identity);
        var manifest = await ReadManifestAsync(manifestPath, ct);
        if (manifest is null) return (false, "Runner manifest could not be read.");
        manifest = manifest with { AutoStart = enabled };
        await WriteManifestAsync(manifestPath, manifest, ct);

        var startMode = enabled ? "auto" : "demand";
        var configured = await RunToolAsync("sc.exe", ["config", provision.Identity.ServiceName, "start=", startMode], ToolTimeout, ct);
        return configured.Ok ? (true, "") : (false, configured.Output);
    }

    public async Task<(bool Ok, string Error)> DeprovisionAsync(ServerDef def, CancellationToken ct = default)
    {
        if (!Supports(def)) return (true, "");
        if (!_deprovisioning.TryAdd(def.Id, 0))
            return (false, "Runner deprovisioning is already in progress for this server.");

        var identity = RunnerIdentity.ForServer(def.Id);
        var serviceAccount = "NT SERVICE\\" + identity.ServiceName;
        var provisionGate = _provisionGates.GetOrAdd(def.Id, _ => new SemaphoreSlim(1, 1));
        var gateAcquired = false;
        var completed = false;
        try
        {
            await provisionGate.WaitAsync(ct);
            gateAcquired = true;
            var query = await RunToolAsync("sc.exe", ["query", identity.ServiceName], ToolTimeout, ct);
            var serviceExists = query.Ok || !query.Output.Contains("1060", StringComparison.OrdinalIgnoreCase);
            if (serviceExists)
            {
                var started = await EnsureRunnerServiceRunningAsync(identity, ct);
                if (!started.Ok) return (false, started.Error);

                var stopGame = await _client.SendDetailedAsync(
                    identity,
                    new RunnerRequest(RunnerCommand.Stop, Force: true),
                    ct);
                if (stopGame.TransportFailure)
                    return (false, "Could not contact Runner to stop the managed game before deprovisioning: " + stopGame.Response.Error);
                if (!stopGame.Response.Ok)
                    return (false, "Runner refused game stop before deprovisioning: " + stopGame.Response.Error);

                await StopRunnerServiceAsync(identity, ct);
            }

            foreach (var path in DeprovisionGrantPaths(def).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) continue;
                var removed = await RemoveGrantAsync(path, serviceAccount, ct);
                if (!removed.Ok) return removed;
            }

            if (serviceExists)
            {
                var deleted = await RunToolAsync("sc.exe", ["delete", identity.ServiceName], ToolTimeout, ct);
                if (!deleted.Ok && !deleted.Output.Contains("1060", StringComparison.OrdinalIgnoreCase))
                    return (false, "Could not delete Runner service: " + deleted.Output);
            }

            var stateDirectory = StateDirectory(identity);
            if (Directory.Exists(stateDirectory))
            {
                try { Directory.Delete(stateDirectory, recursive: true); }
                catch (Exception ex) { return (false, "Could not remove Runner state directory: " + ex.Message); }
            }

            _provisionedFingerprints.TryRemove(def.Id, out _);
            completed = true;
            return (true, "");
        }
        finally
        {
            if (gateAcquired) provisionGate.Release();
            if (!completed) _deprovisioning.TryRemove(def.Id, out _);
        }
    }

    public void CompleteDeprovision(string serverId)
        => _deprovisioning.TryRemove(serverId, out _);

    private static IEnumerable<string> DeprovisionGrantPaths(ServerDef def)
    {
        yield return RunnerRoot();
        yield return def.GuestWorkingDir;
        foreach (var saveDir in def.SaveDirs ?? Array.Empty<string>())
            if (!string.IsNullOrWhiteSpace(saveDir) && !IsPathWithin(saveDir, def.GuestWorkingDir))
                yield return saveDir;
        if (def.SteamAppId == "1690800") yield return SatisfactoryLegacyRoot();
    }

    private static async Task<(bool Ok, string Error)> RemoveGrantAsync(string path, string serviceAccount, CancellationToken ct)
    {
        // Revoke explicit grants from the protected Runner payload files as well.
        var args = PathsEqual(path, RunnerRoot())
            ? RunnerServiceSecurity.PayloadRevoke(path, serviceAccount)
            : new[] { path, "/remove:g", serviceAccount };
        var result = await RunToolAsync("icacls.exe", args, ToolTimeout, ct);
        return result.Ok ? (true, "") : (false, "Could not remove Runner ACL grant from " + path + ": " + result.Output);
    }

    private async Task<RunnerResponse> SendForServerAsync(ServerDef def, RunnerRequest request, CancellationToken ct)
    {
        var provision = await EnsureProvisionedAsync(def, ct);
        if (!provision.Ok) return new RunnerResponse(false, provision.Error);
        return await SendWithRetryAsync(provision.Identity, request, ct);
    }

    private async Task<RunnerResponse> SendWithRetryAsync(RunnerIdentityInfo identity, RunnerRequest request, CancellationToken ct)
    {
        RunnerResponse last = new(false, "Runner did not respond.");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var send = await _client.SendDetailedAsync(identity, request, ct);
            last = send.Response;
            if (!IsTransportFailure(send)) return last;

            if (attempt == 0)
            {
                var started = await EnsureRunnerServiceRunningAsync(identity, ct);
                if (!started.Ok) return new RunnerResponse(false, started.Error);
            }
            else if (attempt == 1)
            {
                await StopRunnerServiceAsync(identity, ct);
                var restarted = await EnsureRunnerServiceRunningAsync(identity, ct);
                if (!restarted.Ok) return new RunnerResponse(false, restarted.Error);
            }

            if (attempt < 2) await Task.Delay(250, ct);
        }
        return last;
    }

    private static bool IsTransportFailure(RunnerPipeResult result) => result.TransportFailure;

    private async Task<(bool Ok, string Error)> RefuseUnexpectedRunningAccountAsync(
        RunnerIdentityInfo identity, CancellationToken ct)
    {
        var status = await RunToolAsync("sc.exe", ["query", identity.ServiceName], ToolTimeout, ct);
        if (!status.Ok)
            return status.Output.Contains("1060", StringComparison.OrdinalIgnoreCase)
                ? (true, "")
                : (false, "Could not verify Runner service state: " + status.Output);
        if (!status.Output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
            return (true, "");

        var query = await RunToolAsync("sc.exe", ["qc", identity.ServiceName], ToolTimeout, ct);
        var expectedAccount = "NT SERVICE\\" + identity.ServiceName;
        if (!query.Ok || !RunnerServiceSecurity.HasExpectedAccount(query.Output, expectedAccount))
            return (false, "Runner service is already running under an unexpected or unverifiable Windows account. Stop its game and Runner service before reprovisioning.");

        return (true, "");
    }

    private async Task<(bool Ok, string Error)> EnsureExpectedServiceAccountAsync(
        ServerDef def, RunnerIdentityInfo identity, CancellationToken ct)
    {
        var expectedAccount = "NT SERVICE\\" + identity.ServiceName;
        var query = await RunToolAsync("sc.exe", ["qc", identity.ServiceName], ToolTimeout, ct);
        if (!query.Ok)
            return (false, "Could not verify Runner service account: " + query.Output);
        if (RunnerServiceSecurity.HasExpectedAccount(query.Output, expectedAccount))
            return (true, "");

        // Changing a Windows service account doesn't change the token of an already
        // running service. Never continue launching a game through a possibly
        // elevated service, and never kill a running game to repair its identity.
        if (await IsRunnerServiceRunningAsync(identity, ct))
            return (false, "Runner service is running with an unexpected account. Stop the game and Runner service before it can be repaired.");

        // Bypass a previously cached provision and reapply sc.exe config + payload
        // ACLs. This heals services whose account was changed outside the Agent.
        _provisionedFingerprints.TryRemove(def.Id, out _);
        var reprovisioned = await EnsureProvisionedAsync(def, ct);
        if (!reprovisioned.Ok)
            return (false, "Could not restore isolated Runner service account: " + reprovisioned.Error);

        var verified = await RunToolAsync("sc.exe", ["qc", identity.ServiceName], ToolTimeout, ct);
        if (!verified.Ok || !RunnerServiceSecurity.HasExpectedAccount(verified.Output, expectedAccount))
            return (false, "Runner service account is not the expected isolated identity: " + identity.ServiceName);
        return (true, "");
    }

    private async Task<ProvisionResult> EnsureProvisionedAsync(ServerDef def, CancellationToken ct)
    {
        if (!Supports(def)) return ProvisionResult.Fail("Windows Runner is not applicable to this server.");
        if (_deprovisioning.ContainsKey(def.Id))
            return ProvisionResult.Fail("Runner deprovisioning is in progress for this server.");

        var identity = RunnerIdentity.ForServer(def.Id);
        var fingerprint = ProvisionFingerprint(def);
        var manifestPath = ManifestPath(identity);
        if (IsProvisionCached(def.Id, fingerprint, manifestPath))
            return ProvisionResult.Success(identity);

        var provisionGate = _provisionGates.GetOrAdd(def.Id, _ => new SemaphoreSlim(1, 1));
        await provisionGate.WaitAsync(ct);
        try
        {
            if (_deprovisioning.ContainsKey(def.Id))
                return ProvisionResult.Fail("Runner deprovisioning is in progress for this server.");
            if (IsProvisionCached(def.Id, fingerprint, manifestPath))
                return ProvisionResult.Success(identity);

            var runnerExe = RunnerExecutablePath();
            if (!File.Exists(runnerExe))
                return ProvisionResult.Fail($"Runner executable is missing: {runnerExe}");
            if (string.IsNullOrWhiteSpace(def.GuestWorkingDir) || !Directory.Exists(def.GuestWorkingDir))
                return ProvisionResult.Fail("Server working directory does not exist.");

            Directory.CreateDirectory(StateRoot());
            var stateDirectory = StateDirectory(identity);
            Directory.CreateDirectory(stateDirectory);

            var existingManifest = await ReadManifestAsync(manifestPath, ct);
            var autoStart = existingManifest?.AutoStart ?? false;
            var firstProvision = existingManifest is null;
            if (firstProvision && !string.IsNullOrWhiteSpace(def.ScheduledTaskName))
            {
                var legacy = await QueryLegacyTaskEnabledAsync(def.ScheduledTaskName, ct);
                if (legacy is null)
                    return ProvisionResult.Fail("Could not read legacy Scheduled Task state before Runner migration.");
                autoStart = legacy.Value;
            }

            var interactive = GameProfiles.FindFor(def)?.Capabilities.ConsoleMode == GameConsoleMode.Stdin;
            var manifest = new RunnerManifest(
                def.Id,
                def.GuestExePath,
                def.GuestWorkingDir,
                def.StartArgs ?? Array.Empty<string>(),
                interactive,
                WindroseLayout.Supports(def) ? WindroseLayout.AppId : def.SteamAppId,
                def.StopProcessNames,
                autoStart);
            if (manifest.Validate() is { } validation) return ProvisionResult.Fail(validation);

            await WriteManifestAsync(manifestPath, manifest, ct);

            var serviceAccount = "NT SERVICE\\" + identity.ServiceName;
            var binPath = $"\"{runnerExe}\" --manifest \"{manifestPath}\"";
            var startMode = autoStart ? "auto" : "demand";
            var query = await RunToolAsync("sc.exe", ["query", identity.ServiceName], ToolTimeout, ct);
            ToolResult serviceResult;
            if (!query.Ok)
            {
                serviceResult = await RunToolAsync("sc.exe", [
                    "create", identity.ServiceName,
                    "binPath=", binPath,
                    "start=", startMode,
                    "obj=", serviceAccount,
                    "DisplayName=", "GameServerControl Runner " + identity.Key
                ], ToolTimeout, ct);
            }
            else
            {
                serviceResult = await RunToolAsync("sc.exe", [
                    "config", identity.ServiceName,
                    "binPath=", binPath,
                    "start=", startMode,
                    "obj=", serviceAccount
                ], ToolTimeout, ct);
            }
            if (!serviceResult.Ok) return ProvisionResult.Fail("Runner service provisioning failed: " + serviceResult.Output);

            var acl = await ReconcileAclsAsync(def, identity, stateDirectory, ct);
            if (!acl.Ok) return ProvisionResult.Fail(acl.Error);

            if (firstProvision && !string.IsNullOrWhiteSpace(def.ScheduledTaskName))
            {
                var migrated = await DisableLegacyTaskAsync(def.ScheduledTaskName, ct);
                if (!migrated.Ok) return ProvisionResult.Fail(migrated.Error);
            }

            var compatibility = await EnsureSatisfactoryCompatibilityAsync(def, identity, manifest, ct);
            if (!compatibility.Ok) return ProvisionResult.Fail(compatibility.Error);

            _provisionedFingerprints[def.Id] = fingerprint;
            return ProvisionResult.Success(identity);
        }
        finally
        {
            provisionGate.Release();
        }
    }

    private bool IsProvisionCached(string serverId, string fingerprint, string manifestPath)
        => _provisionedFingerprints.TryGetValue(serverId, out var cached)
           && string.Equals(cached, fingerprint, StringComparison.Ordinal)
           && File.Exists(manifestPath)
           && File.Exists(RunnerExecutablePath());

    private static string ProvisionFingerprint(ServerDef def)
    {
        var interactive = GameProfiles.FindFor(def)?.Capabilities.ConsoleMode == GameConsoleMode.Stdin;
        var payload = JsonSerializer.Serialize(new
        {
            def.Id,
            def.GuestExePath,
            def.GuestWorkingDir,
            StartArgs = def.StartArgs ?? Array.Empty<string>(),
            SteamAppId = WindroseLayout.Supports(def) ? WindroseLayout.AppId : def.SteamAppId,
            StopProcessNames = def.StopProcessNames ?? Array.Empty<string>(),
            SaveDirs = def.SaveDirs ?? Array.Empty<string>(),
            def.ScheduledTaskName,
            Interactive = interactive
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private async Task<(bool Ok, string Error)> ReconcileAclsAsync(
        ServerDef def,
        RunnerIdentityInfo identity,
        string stateDirectory,
        CancellationToken ct)
    {
        var serviceAccount = "NT SERVICE\\" + identity.ServiceName;
        var runnerRoot = RunnerRoot();

        var stateInheritance = await RunToolAsync("icacls.exe", [stateDirectory, "/inheritance:r"], ToolTimeout, ct);
        if (!stateInheritance.Ok) return (false, "Could not protect Runner state directory: " + stateInheritance.Output);
        var stateGrant = await RunToolAsync("icacls.exe", [
            stateDirectory,
            "/grant:r",
            "*S-1-5-18:(OI)(CI)(F)",
            "*S-1-5-32-544:(OI)(CI)(F)",
            serviceAccount + ":(OI)(CI)(R)"
        ], ToolTimeout, ct);
        if (!stateGrant.Ok) return (false, "Could not grant Runner state access: " + stateGrant.Output);

        var runnerGrant = await RunToolAsync("icacls.exe",
            RunnerServiceSecurity.PayloadDirectoryGrant(runnerRoot, serviceAccount), ToolTimeout, ct);
        if (!runnerGrant.Ok) return (false, "Could not grant Runner payload access: " + runnerGrant.Output);

        // Existing EXE/DLL files have protected ACLs installed without inheritance.
        var existingPayloadGrant = await RunToolAsync("icacls.exe",
            RunnerServiceSecurity.ExistingPayloadGrant(runnerRoot, serviceAccount), ToolTimeout, ct);
        if (!existingPayloadGrant.Ok)
            return (false, "Could not grant Runner executable/library access: " + existingPayloadGrant.Output);

        var workingGrant = await GrantModifyAsync(def.GuestWorkingDir, serviceAccount, ct);
        if (!workingGrant.Ok) return workingGrant;

        foreach (var saveDir in def.SaveDirs ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(saveDir) || IsPathWithin(saveDir, def.GuestWorkingDir)) continue;
            if (def.SteamAppId == "1690800" && PathsEqual(saveDir, SatisfactoryLegacyRoot())) continue;
            if (IsDangerousGrantPath(saveDir))
                return (false, $"Refusing to grant Runner modify access to protected path: {saveDir}");
            Directory.CreateDirectory(saveDir);
            var grant = await GrantModifyAsync(saveDir, serviceAccount, ct);
            if (!grant.Ok) return grant;
        }

        return (true, "");
    }

    private async Task<(bool Ok, string Error)> GrantModifyAsync(string path, string serviceAccount, CancellationToken ct)
    {
        if (IsDangerousGrantPath(path)) return (false, $"Refusing to grant Runner modify access to protected path: {path}");
        var result = await RunToolAsync("icacls.exe", [path, "/grant", serviceAccount + ":(OI)(CI)(M)"], ToolTimeout, ct);
        return result.Ok ? (true, "") : (false, "Could not grant Runner game access: " + result.Output);
    }

    private async Task<(bool Ok, string Error)> EnsureSatisfactoryCompatibilityAsync(
        ServerDef def,
        RunnerIdentityInfo identity,
        RunnerManifest manifest,
        CancellationToken ct)
    {
        if (def.SteamAppId != "1690800") return (true, "");
        var marker = Path.Combine(StateDirectory(identity), ".satisfactory-profile-linked");
        if (File.Exists(marker)) return (true, "");

        var manifestPath = ManifestPath(identity);
        var wasRunning = await IsRunnerServiceRunningAsync(identity, ct);
        if (!wasRunning && manifest.AutoStart)
            await WriteManifestAsync(manifestPath, manifest with { AutoStart = false }, ct);

        var started = await EnsureRunnerServiceRunningAsync(identity, ct);
        if (!started.Ok) return started;
        var ping = await SendWithRetryAsync(identity, new RunnerRequest(RunnerCommand.Ping), ct);
        if (!ping.Ok || string.IsNullOrWhiteSpace(ping.LocalApplicationData))
            return (false, "Could not resolve Satisfactory Runner profile: " + ping.Error);

        var target = SatisfactoryLegacyRoot();
        Directory.CreateDirectory(target);
        var serviceAccount = "NT SERVICE\\" + identity.ServiceName;
        var targetGrant = await RunToolAsync("icacls.exe", [target, "/grant", serviceAccount + ":(OI)(CI)(M)"], ToolTimeout, ct);
        if (!targetGrant.Ok) return (false, "Could not grant Satisfactory legacy save access: " + targetGrant.Output);

        var link = Path.Combine(ping.LocalApplicationData, "FactoryGame");
        Directory.CreateDirectory(ping.LocalApplicationData);
        if (Directory.Exists(link))
        {
            var info = new DirectoryInfo(link);
            if (info.LinkTarget is null)
            {
                if (Directory.EnumerateFileSystemEntries(link).Any())
                    return (false, "Runner Satisfactory profile already contains non-empty FactoryGame data; refusing to overwrite it.");
                Directory.Delete(link);
            }
            else
            {
                var resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (resolved is not null && !PathsEqual(resolved, target))
                    return (false, "Runner Satisfactory profile points to a different FactoryGame target.");
            }
        }
        if (!Directory.Exists(link)) Directory.CreateSymbolicLink(link, target);
        await File.WriteAllTextAsync(marker, "linked", ct);

        if (!wasRunning)
        {
            await StopRunnerServiceAsync(identity, ct);
            if (manifest.AutoStart) await WriteManifestAsync(manifestPath, manifest, ct);
        }
        return (true, "");
    }

    private async Task<(bool Ok, string Error)> DisableLegacyTaskAsync(string taskName, CancellationToken ct)
    {
        var disabled = await RunToolAsync("schtasks.exe", ["/change", "/tn", taskName, "/disable"], ToolTimeout, ct);
        if (!disabled.Ok) return (false, "Could not disable legacy Scheduled Task: " + disabled.Output);
        _ = await RunToolAsync("schtasks.exe", ["/end", "/tn", taskName], ToolTimeout, ct);
        return (true, "");
    }

    private async Task<bool?> QueryLegacyTaskEnabledAsync(string taskName, CancellationToken ct)
    {
        var result = await RunToolAsync("schtasks.exe", ["/query", "/tn", taskName, "/xml"], ToolTimeout, ct);
        if (!result.Ok) return null;
        try
        {
            var doc = XDocument.Parse(result.Output);
            var enabled = doc.Descendants().FirstOrDefault(x => x.Name.LocalName == "Enabled")?.Value;
            return bool.TryParse(enabled, out var value) ? value : null;
        }
        catch { return null; }
    }

    private async Task<(bool Ok, string Error)> EnsureRunnerServiceRunningAsync(RunnerIdentityInfo identity, CancellationToken ct)
    {
        if (await IsRunnerServiceRunningAsync(identity, ct)) return (true, "");
        var result = await RunToolAsync("sc.exe", ["start", identity.ServiceName], ToolTimeout, ct);
        if (!result.Ok && !result.Output.Contains("1056", StringComparison.OrdinalIgnoreCase))
            return (false, "Could not start Runner service: " + result.Output);
        return (true, "");
    }

    private async Task<bool> IsRunnerServiceRunningAsync(RunnerIdentityInfo identity, CancellationToken ct)
    {
        var result = await RunToolAsync("sc.exe", ["query", identity.ServiceName], ToolTimeout, ct);
        return result.Ok && result.Output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
    }

    private async Task StopRunnerServiceAsync(RunnerIdentityInfo identity, CancellationToken ct)
    {
        var result = await RunToolAsync("sc.exe", ["stop", identity.ServiceName], ToolTimeout, ct);
        if (!result.Ok && !result.Output.Contains("1062", StringComparison.OrdinalIgnoreCase))
            _logger.LogDebug("Runner service stop returned: {Output}", result.Output);
    }

    private static async Task<RunnerManifest?> ReadManifestAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var json = await File.ReadAllTextAsync(path, ct);
            return JsonSerializer.Deserialize<RunnerManifest>(json, ManifestJson);
        }
        catch { return null; }
    }

    private static async Task WriteManifestAsync(string path, RunnerManifest manifest, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(manifest, ManifestJson), ct);
        File.Move(temp, path, overwrite: true);
    }

    private static string RunnerRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Runner"));

    private static string RunnerExecutablePath() => Path.Combine(RunnerRoot(), "GameServerControl.Runner.exe");

    private static string StateRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "GameServerControl",
        "Runners");

    private static string StateDirectory(RunnerIdentityInfo identity) => Path.Combine(StateRoot(), identity.StateDirectoryName);
    private static string ManifestPath(RunnerIdentityInfo identity) => Path.Combine(StateDirectory(identity), "runner.json");
    private static string SatisfactoryLegacyRoot() => @"C:\Windows\System32\config\systemprofile\AppData\Local\FactoryGame";

    private static bool IsDangerousGrantPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return true;
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (IsPathWithin(full, windows) && !PathsEqual(full, SatisfactoryLegacyRoot())) return true;
            var product = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
            if (IsPathWithin(full, product)) return true;
            var programDataState = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GameServerControl");
            return IsPathWithin(full, programDataState);
        }
        catch { return true; }
    }

    private static bool IsPathWithin(string candidate, string root)
    {
        try
        {
            var fullCandidate = Path.GetFullPath(candidate).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return fullCandidate.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)
                   || fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool PathsEqual(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    private static async Task<ToolResult> RunToolAsync(
        string fileName,
        IEnumerable<string> arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in arguments) psi.ArgumentList.Add(argument);
            using var process = Process.Start(psi);
            if (process is null) return new ToolResult(false, fileName + " returned no process.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(timeoutCts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new ToolResult(false, fileName + " timed out.");
            }
            var output = (await stdout) + (await stderr);
            return new ToolResult(process.ExitCode == 0, output.Trim());
        }
        catch (Exception ex) { return new ToolResult(false, ex.Message); }
    }

    private sealed record ToolResult(bool Ok, string Output);

    private sealed record ProvisionResult(bool Ok, RunnerIdentityInfo Identity, string Error)
    {
        public static ProvisionResult Success(RunnerIdentityInfo identity) => new(true, identity, "");
        public static ProvisionResult Fail(string error) => new(false, new RunnerIdentityInfo("", "", "", ""), error);
    }
}
