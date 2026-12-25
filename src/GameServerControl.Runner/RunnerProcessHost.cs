using System.Diagnostics;
using System.Runtime.InteropServices;
using GameServerControl.Shared;

namespace GameServerControl.Runner;

public sealed class RunnerProcessHost
{
    private static readonly TimeSpan GracefulStopTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ValheimGracefulStopTimeout = TimeSpan.FromSeconds(20);
    private static readonly SemaphoreSlim ConsoleCtrlGate = new(1, 1);
    private const uint CtrlCEvent = 0;

    private readonly RunnerManifest _manifest;
    private readonly ILogger<RunnerProcessHost> _logger;
    private readonly object _consoleGate = new();
    private readonly SemaphoreSlim _inputGate = new(1, 1);
    private readonly List<RunnerConsoleLine> _consoleLines = new();
    private readonly string _consoleGeneration = Guid.NewGuid().ToString("N");
    private int _consoleChars;
    private long _nextSequence;
    private Process? _attachedProcess;
    private sealed record OwnedExtraProcess(int Pid, long StartTimeUtcTicks);
    private OwnedExtraProcess[] _pendingExtras = Array.Empty<OwnedExtraProcess>();
    private volatile bool _restartDesired;
    private volatile bool _cleanExitObserved;

    private string EffectiveExecutable => _manifest.SteamAppId == ZomboidLayout.AppId ? ZomboidLauncher.Java(_manifest.WorkingDirectory) : _manifest.ExecutablePath;

    private string[] ZomboidArgs()
    {
        var def = new ServerDef(_manifest.ServerId, "Project Zomboid", "", GameType.SteamGeneric,
            EffectiveExecutable, _manifest.WorkingDirectory, _manifest.Arguments, [], ZomboidLayout.AppId, null, null,
            HostingMode: HostingMode.BareMetal);
        var args = ZomboidLayout.SetArg(_manifest.Arguments, "-cachedir", ZomboidLayout.Data(def));
        return ZomboidLayout.SetArg(args, "-servername", ZomboidLayout.Profile(def));
    }

    public bool RestartDesired => _restartDesired && !_cleanExitObserved;

    public RunnerProcessHost(RunnerManifest manifest, ILogger<RunnerProcessHost> logger)
    {
        _manifest = manifest;
        _logger = logger;
    }

    public async Task<RunnerResponse> StartAsync(CancellationToken ct)
    {
        var existing = await FindAsync(ct);
        if (!existing.Ok) return existing;
        if (existing.Pid is not null)
        {
            _cleanExitObserved = false;
            _restartDesired = true;
            return existing;
        }

        try
        {
            if (_manifest.SteamAppId == WindroseLayout.AppId)
            {
                var description = WindroseLayout.ServerDescription(_manifest.WorkingDirectory);
                if (File.Exists(description))
                {
                    if (!WindroseLayout.IsSafeExisting(_manifest.WorkingDirectory, description))
                        return new RunnerResponse(false, "Unsafe Windrose server description.");
                    var worldId = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(description, ct))?[WindroseLayout.PersistentSection]?["WorldIslandId"]?.ToString();
                    if (WindroseLayout.IsWorldId(worldId) &&
                        File.Exists(Path.Combine(WindroseLayout.Saved(_manifest.WorkingDirectory), ".gsc-windrose-pending-" + worldId)))
                        return new RunnerResponse(false, "Windrose world updater is pending. Save configuration again or restore a safety backup.");
                }
            }
            if (!File.Exists(EffectiveExecutable))
                return new RunnerResponse(false, $"Configured executable is missing or not accessible to the Runner service account: {_manifest.ExecutablePath}.");
            if (!Directory.Exists(_manifest.WorkingDirectory))
                return new RunnerResponse(false, "Working directory not found.");

            var interactive = _manifest.InteractiveConsole;
            var psi = new ProcessStartInfo
            {
                FileName = EffectiveExecutable,
                WorkingDirectory = _manifest.WorkingDirectory,
                UseShellExecute = !interactive,
                RedirectStandardInput = interactive,
                RedirectStandardOutput = interactive,
                RedirectStandardError = interactive,
                CreateNoWindow = interactive,
                WindowStyle = interactive ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Minimized
            };
            var arguments = _manifest.SteamAppId == ZomboidLayout.AppId
                ? ZomboidLauncher.Arguments(File.ReadAllText(Path.Combine(_manifest.WorkingDirectory, "StartServer64.bat")), ZomboidArgs())
                : _manifest.Arguments;
            foreach (var argument in arguments) psi.ArgumentList.Add(argument);

            var process = Process.Start(psi);
            if (process is null) return new RunnerResponse(false, "Process.Start returned null.");
            _cleanExitObserved = false;
            _restartDesired = true;
            if (interactive) AttachConsole(process);
            else
            {
                // A normal game shutdown (exit code zero) is not a crash.
                process.EnableRaisingEvents = true;
                process.Exited += (_, _) => RecordProcessExit(process);
            }
            return new RunnerResponse(true, Pid: process.Id, InputAvailable: interactive);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Runner failed to start {Executable}", _manifest.ExecutablePath);
            return new RunnerResponse(false, ex.Message);
        }
    }

    public async Task<RunnerResponse> ApplyWindroseWorldAsync(string relative, CancellationToken ct)
    {
        if (_manifest.SteamAppId != WindroseLayout.AppId)
            return new RunnerResponse(false, "Updater is only available to Windrose.");
        var root = _manifest.WorkingDirectory;
        var description = Path.Combine(root, relative);
        var executable = Path.Combine(root, "R5WorldDescriptionUpdater.exe");
        if (!WindroseLayout.IsWorldDescription(root, description) ||
            !WindroseLayout.IsSafeExisting(root, executable) || !File.Exists(executable))
            return new RunnerResponse(false, "World description or vendor updater is missing or unsafe.");
        var state = await FindAsync(ct);
        if (!state.Ok || state.Pid is not null || RestartDesired)
            return new RunnerResponse(false, "Stop Windrose before updating a world.");
        try
        {
            var psi = new ProcessStartInfo(executable) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add(description);
            using var process = Process.Start(psi);
            if (process is null) return new RunnerResponse(false, "Could not launch vendor updater.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                return new RunnerResponse(false, "World updater timed out or was cancelled; restore the safety backup if needed.");
            }
            return process.ExitCode == 0 ? new RunnerResponse(true) :
                new RunnerResponse(false, $"World updater failed (exit {process.ExitCode}); restore the safety backup if needed.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Windrose world updater failed.");
            return new RunnerResponse(false, "World updater could not complete.");
        }
    }

    public Task<RunnerResponse> FindAsync(CancellationToken ct)
    {
        try
        {
            var attached = _attachedProcess;
            if (attached is not null)
            {
                try
                {
                    if (!attached.HasExited)
                        return Task.FromResult(new RunnerResponse(true, Pid: attached.Id, InputAvailable: _manifest.InteractiveConsole));
                }
                catch { }
            }

            var name = Path.GetFileNameWithoutExtension(EffectiveExecutable);
            foreach (var process in Process.GetProcessesByName(name))
            {
                try
                {
                    if (PathsEqual(process.MainModule?.FileName, EffectiveExecutable))
                        return Task.FromResult(new RunnerResponse(true, Pid: process.Id, InputAvailable: false));
                }
                catch { }
                finally
                {
                    if (_attachedProcess is null || process.Id != _attachedProcess.Id) process.Dispose();
                }
            }
            return Task.FromResult(new RunnerResponse(true));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Runner process lookup failed");
            return Task.FromResult(new RunnerResponse(false, ex.Message));
        }
    }

    public async Task<RunnerResponse> StopAsync(bool force, CancellationToken ct)
    {
        // Operator-initiated stops must never trigger the crash-recovery monitor.
        _restartDesired = false;
        Interlocked.Exchange(ref _pendingExtras, Array.Empty<OwnedExtraProcess>());
        var process = ResolveAttachedProcess();
        if (process is null)
        {
            var found = await FindAsync(ct);
            if (!found.Ok) return found;
            if (found.Pid is null) return new RunnerResponse(true);
            try { process = Process.GetProcessById(found.Pid.Value); }
            catch { return new RunnerResponse(true); }
        }

        try
        {
            // Capture verified child identities while the root is still alive.
            // The later KillExtras command must never scan/kill by name globally.
            Interlocked.Exchange(ref _pendingExtras, CaptureOwnedExtras(process));
            if (!force)
            {
                if (_manifest.SteamAppId == ZomboidLayout.AppId && ResolveAttachedProcess() is not null)
                {
                    var sent = await SendConsoleInputAsync("quit", ct);
                    if (sent.Ok && await WaitForExitAsync(process, TimeSpan.FromSeconds(60), ct)) return new RunnerResponse(true);
                    return new RunnerResponse(false, "Project Zomboid did not shut down cleanly; use Force stop only if necessary.");
                }
                if (_manifest.SteamAppId == ZomboidLayout.AppId)
                    return new RunnerResponse(false, "No attached Project Zomboid console. Use RCON quit or Force stop.");
                if (_manifest.SteamAppId == "896660" && await TrySendValheimInterruptAsync(process, ct))
                {
                    if (await WaitForExitAsync(process, ValheimGracefulStopTimeout, ct))
                        return new RunnerResponse(true);
                }

                var closeSent = false;
                try { closeSent = process.CloseMainWindow(); } catch { }
                if (closeSent && await WaitForExitAsync(process, GracefulStopTimeout, ct))
                    return new RunnerResponse(true);
            }

            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(ct);
            return new RunnerResponse(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Runner failed to stop pid {Pid}", SafePid(process));
            return new RunnerResponse(false, ex.Message);
        }
    }

    public RunnerResponse ConsoleState(long? afterSequence = null, string? consoleGeneration = null)
    {
        var snapshot = SnapshotConsole(afterSequence, consoleGeneration);
        if (!_manifest.InteractiveConsole)
            return new RunnerResponse(true, Console: new RunnerConsoleSnapshot(
                false, false, "This server does not use a stdin console.", snapshot.LastSequence, snapshot.Lines, _consoleGeneration));

        var attached = ResolveAttachedProcess();
        if (attached is null)
            return new RunnerResponse(true, Console: new RunnerConsoleSnapshot(
                true, false, "No attached console. Restart the server through GameServerControl to attach stdin.", snapshot.LastSequence, snapshot.Lines, _consoleGeneration));

        return new RunnerResponse(true, InputAvailable: true, Console: new RunnerConsoleSnapshot(
            true, true, "Interactive console attached.", snapshot.LastSequence, snapshot.Lines, _consoleGeneration));
    }

    public async Task<RunnerResponse> SendConsoleInputAsync(string? input, CancellationToken ct)
    {
        var request = new RunnerRequest(RunnerCommand.SendConsoleInput, ConsoleInput: input);
        var validation = request.Validate();
        if (validation is not null) return new RunnerResponse(false, validation);
        if (input is null || input.Length > RunnerProtocolLimits.MaxConsoleInputChars)
            return new RunnerResponse(false, "Invalid console input.");

        var process = ResolveAttachedProcess();
        if (!_manifest.InteractiveConsole || process is null)
            return new RunnerResponse(false, "No attached console session.");

        await _inputGate.WaitAsync(ct);
        try
        {
            if (process.HasExited) return new RunnerResponse(false, "Console process has exited.");
            await process.StandardInput.WriteLineAsync(input.Trim());
            await process.StandardInput.FlushAsync();
            RecordConsole("stdin", _manifest.SteamAppId == ZomboidLayout.AppId ? "> [command sent]" : "> " + input.Trim());
            return new RunnerResponse(true, Pid: process.Id, InputAvailable: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Runner console input failed");
            return new RunnerResponse(false, ex.Message);
        }
        finally { _inputGate.Release(); }
    }

    private OwnedExtraProcess[] CaptureOwnedExtras(Process root)
    {
        var names = _manifest.StopProcessNames;
        if (names is not { Length: > 0 }) return Array.Empty<OwnedExtraProcess>();

        IReadOnlySet<int> descendants;
        long rootStart;
        try
        {
            rootStart = root.StartTime.ToUniversalTime().Ticks;
            descendants = WindowsProcessParentSnapshot.DescendantsOf(root.Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cannot establish descendant ownership for Runner {ServerId}; skipping extra cleanup.", _manifest.ServerId);
            return Array.Empty<OwnedExtraProcess>();
        }

        var captured = new List<OwnedExtraProcess>();
        foreach (var pid in descendants)
        {
            try
            {
                using var candidate = Process.GetProcessById(pid);
                var started = candidate.StartTime.ToUniversalTime().Ticks;
                if (candidate.HasExited || started < rootStart) continue;
                var image = candidate.MainModule?.FileName;
                if (!ProcessCleanupScope.IsAllowedExtra(image, _manifest.WorkingDirectory, names))
                    continue;
                captured.Add(new OwnedExtraProcess(pid, started));
            }
            catch (ArgumentException) { /* Child exited during the snapshot. */ }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unable to verify process {Pid} for Runner {ServerId}; will not terminate it.", pid, _manifest.ServerId);
            }
        }
        return captured.ToArray();
    }

    public async Task<RunnerResponse> KillExtrasAsync(CancellationToken ct)
    {
        // Only descendants identified before Stop, with the original creation
        // time, allowed executable name and a path inside this server's root.
        // An orphan or unrelated process with the same name is never enough.
        var extras = Interlocked.Exchange(ref _pendingExtras, Array.Empty<OwnedExtraProcess>());
        if (extras.Length == 0 && _manifest.StopProcessNames is { Length: > 0 })
            _logger.LogInformation("Runner {ServerId}: no verified child processes to clean up; skipping name-only termination.", _manifest.ServerId);

        foreach (var extra in extras)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var process = Process.GetProcessById(extra.Pid);
                if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != extra.StartTimeUtcTicks)
                {
                    _logger.LogWarning("Skipping extra PID {Pid}: process identity changed.", extra.Pid);
                    continue;
                }
                if (!ProcessCleanupScope.IsAllowedExtra(
                        process.MainModule?.FileName, _manifest.WorkingDirectory,
                        _manifest.StopProcessNames ?? Array.Empty<string>()))
                {
                    _logger.LogWarning("Skipping extra PID {Pid}: executable ownership could not be verified.", extra.Pid);
                    continue;
                }

                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(ct);
            }
            catch (ArgumentException) { /* Process already exited. */ }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Runner could not safely terminate owned extra PID {Pid}", extra.Pid);
            }
        }
        return new RunnerResponse(true);
    }

    private void AttachConsole(Process process)
    {
        _attachedProcess = process;
        process.EnableRaisingEvents = true;
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) RecordConsole("stdout", e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) RecordConsole("stderr", e.Data); };
        process.Exited += (_, _) =>
        {
            RecordProcessExit(process);
            if (ReferenceEquals(_attachedProcess, process)) _attachedProcess = null;
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        RecordConsole("process", $"[interactive console attached — pid {process.Id}]");
    }

    private void RecordProcessExit(Process process)
    {
        var code = "?";
        try
        {
            var exitCode = process.ExitCode;
            code = exitCode.ToString();
            if (exitCode == 0) _cleanExitObserved = true;
        }
        catch { }
        RecordConsole("process", $"[process exited with code {code}]");
    }

    private Process? ResolveAttachedProcess()
    {
        var process = _attachedProcess;
        if (process is null) return null;
        try { return process.HasExited ? null : process; }
        catch { return null; }
    }

    private void RecordConsole(string source, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (text.Length > RunnerProtocolLimits.MaxConsoleLineChars)
            text = text[..RunnerProtocolLimits.MaxConsoleLineChars] + "…";

        lock (_consoleGate)
        {
            var line = new RunnerConsoleLine(++_nextSequence, DateTimeOffset.UtcNow, source, text);
            _consoleLines.Add(line);
            _consoleChars += text.Length;
            while (_consoleLines.Count > RunnerProtocolLimits.MaxConsoleLines || _consoleChars > RunnerProtocolLimits.MaxConsoleChars)
            {
                _consoleChars -= _consoleLines[0].Text.Length;
                _consoleLines.RemoveAt(0);
            }
        }
    }

    private (long LastSequence, RunnerConsoleLine[] Lines) SnapshotConsole(long? afterSequence, string? consoleGeneration)
    {
        lock (_consoleGate)
        {
            var generationMismatch = consoleGeneration is not null
                                     && !string.Equals(consoleGeneration, _consoleGeneration, StringComparison.Ordinal);
            var lines = afterSequence is null || generationMismatch || afterSequence.Value > _nextSequence
                ? _consoleLines.ToArray()
                : _consoleLines.Where(line => line.Sequence > afterSequence.Value).ToArray();
            return (_nextSequence, lines);
        }
    }

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            try { if (process.HasExited) return true; } catch { return true; }
            await Task.Delay(250, ct);
        }
        try { return process.HasExited; } catch { return true; }
    }

    private async Task<bool> TrySendValheimInterruptAsync(Process process, CancellationToken ct)
    {
        await ConsoleCtrlGate.WaitAsync(ct);
        var attached = false;
        try
        {
            attached = AttachConsole((uint)process.Id);
            if (!attached) return false;
            SetConsoleCtrlHandler(IntPtr.Zero, true);
            var sent = GenerateConsoleCtrlEvent(CtrlCEvent, 0);
            if (sent) await Task.Delay(250, ct);
            return sent;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Runner CTRL+C delivery to Valheim pid {Pid} failed", SafePid(process));
            return false;
        }
        finally
        {
            if (attached) FreeConsole();
            SetConsoleCtrlHandler(IntPtr.Zero, false);
            ConsoleCtrlGate.Release();
        }
    }

    private static bool PathsEqual(string? a, string b)
    {
        if (string.IsNullOrWhiteSpace(a)) return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    private static int SafePid(Process process)
    {
        try { return process.Id; } catch { return -1; }
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(uint dwProcessId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetConsoleCtrlHandler(IntPtr handlerRoutine, bool add);
}
