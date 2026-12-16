using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace GameServerControl.Agent.Servers;

/// <summary>
/// Resolves steamcmd in order: Agent:SteamCmdPath config, PATH, private cache under the
/// agent dir. Downloads the official Valve archive if none of those exist. The private cache is
/// also exposed on the Agent process PATH so legacy/update call-sites that execute "steamcmd"
/// use the exact same managed installation after an Agent restart.
/// </summary>
public sealed class SteamCmdManager
{
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly IConfiguration _cfg;
    private readonly ILogger<SteamCmdManager> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // SteamCMD shares its content log and cache across game installations.
    private readonly SemaphoreSlim _updateGate = new(1, 1);

    public SteamCmdManager(IConfiguration cfg, ILogger<SteamCmdManager> logger)
    {
        _cfg = cfg;
        _logger = logger;
        PrepareExistingPrivateCache();
    }

    private string ExeName => OperatingSystem.IsWindows() ? "steamcmd.exe" : "steamcmd.sh";
    private string CommandAliasName => OperatingSystem.IsWindows() ? "steamcmd.exe" : "steamcmd";

    private string DistributionUrl => OperatingSystem.IsWindows()
        ? "https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip"
        : "https://steamcdn-a.akamaihd.net/client/installer/steamcmd_linux.tar.gz";

    private string PrivateCacheDir => Path.Combine(AppContext.BaseDirectory, "SteamCMD");

    public async Task<string> EnsureAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var configured = _cfg["Agent:SteamCmdPath"];
            if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
                return configured;

            var onPath = WhichSteamCmd();
            if (onPath is not null) return onPath;

            var cached = Path.Combine(PrivateCacheDir, ExeName);
            if (File.Exists(cached))
            {
                PreparePrivateCacheCommand(cached);
                return cached;
            }

            _logger.LogInformation("steamcmd not found — downloading from {Url}", DistributionUrl);
            Directory.CreateDirectory(PrivateCacheDir);
            var archivePath = Path.Combine(PrivateCacheDir, OperatingSystem.IsWindows() ? "steamcmd.zip" : "steamcmd.tar.gz");
            using (var resp = await _http.GetAsync(DistributionUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var fs = File.Create(archivePath);
                await resp.Content.CopyToAsync(fs, ct);
            }

            if (OperatingSystem.IsWindows())
            {
                ZipFile.ExtractToDirectory(archivePath, PrivateCacheDir, overwriteFiles: true);
            }
            else
            {
                await RunShellAsync($"tar -xzf \"{archivePath}\" -C \"{PrivateCacheDir}\"", ct);
                await RunShellAsync($"chmod +x \"{cached}\"", ct);
            }
            try { File.Delete(archivePath); } catch { }

            if (!File.Exists(cached))
                throw new FileNotFoundException("Extracted steamcmd archive but binary missing. Check " + PrivateCacheDir);

            PreparePrivateCacheCommand(cached);
            _logger.LogInformation("steamcmd installed at {Path}", cached);
            return cached;
        }
        finally { _gate.Release(); }
    }

    private void PrepareExistingPrivateCache()
    {
        try
        {
            var cached = Path.Combine(PrivateCacheDir, ExeName);
            if (File.Exists(cached)) PreparePrivateCacheCommand(cached);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not expose existing private SteamCMD cache on PATH");
        }
    }

    private void PreparePrivateCacheCommand(string cached)
    {
        Directory.CreateDirectory(PrivateCacheDir);
        if (!OperatingSystem.IsWindows())
        {
            var alias = Path.Combine(PrivateCacheDir, CommandAliasName);
            try
            {
                if (!File.Exists(alias))
                {
                    File.WriteAllText(alias, "#!/bin/sh\nexec \"$(dirname \"$0\")/steamcmd.sh\" \"$@\"\n", new UTF8Encoding(false));
                    var mode = File.GetUnixFileMode(alias);
                    File.SetUnixFileMode(alias, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not create SteamCMD command alias {Alias}", alias);
            }
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var separator = OperatingSystem.IsWindows() ? ';' : ':';
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (!path.Split(separator, StringSplitOptions.RemoveEmptyEntries).Contains(PrivateCacheDir, comparer))
            Environment.SetEnvironmentVariable("PATH", PrivateCacheDir + separator + path);
    }

    private static string? WhichSteamCmd()
    {
        var candidates = OperatingSystem.IsWindows() ? new[] { "steamcmd.exe", "steamcmd" } : new[] { "steamcmd", "steamcmd.sh" };
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var sep = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (var dir in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in candidates)
            {
                var p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
        }
        return null;
    }

    private static async Task RunShellAsync(string cmd, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            Arguments = $"-c \"{cmd.Replace("\"", "\\\"")}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync(ct);
    }

    private static async Task PumpOutputAsync(StreamReader reader, Action<string> onRecord, CancellationToken ct)
    {
        var buffer = new char[2048];
        var current = new StringBuilder(256);

        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            if (read == 0) break;

            for (var i = 0; i < read; i++)
            {
                var ch = buffer[i];
                if (ch is '\r' or '\n')
                {
                    if (current.Length > 0)
                    {
                        onRecord(current.ToString());
                        current.Clear();
                    }
                    continue;
                }
                current.Append(ch);
            }
        }

        if (current.Length > 0) onRecord(current.ToString());
    }

    /// <summary>
    /// Run an anonymous SteamCMD app update. SteamCMD is unusual on its very first invocation:
    /// it may self-update and return 7, or even return 0 without ever reaching app_update. We
    /// therefore retry once when the completion marker was not observed. The caller still verifies
    /// the expected game executable on disk, which remains the final source of truth.
    /// </summary>
    public async Task<(bool Ok, int ExitCode)> RunAppUpdateAsync(
        string installDir,
        string appId,
        Action<string, int?> onLine,
        CancellationToken ct)
    {
        await _updateGate.WaitAsync(ct);
        try { return await RunAppUpdateCoreAsync(installDir, appId, onLine, ct); }
        finally { _updateGate.Release(); }
    }

    private async Task<(bool Ok, int ExitCode)> RunAppUpdateCoreAsync(
        string installDir, string appId, Action<string, int?> onLine, CancellationToken ct)
    {
        var exe = await EnsureAsync(ct);
        Directory.CreateDirectory(installDir);

        const int maxAttempts = 3; // initial attempt, one bootstrap retry, one manifest recovery
        var lastExitCode = -1;
        string? manifestBackup = null;
        try
        {
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                if (ct.IsCancellationRequested) return (false, -2);
                var args = $"+force_install_dir \"{installDir}\" +login anonymous +app_update {appId} validate +quit";
                if (attempt > 1) onLine($"Retrying SteamCMD install (attempt {attempt})…", null);
                var recovery = manifestBackup is null ? SteamCmdManifestRecovery.Capture(exe, installDir, appId) : null;

                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory
                };

                using var p = new Process { StartInfo = psi };
                var progressRegex = new Regex(@"progress:\s*([\d.]+)", RegexOptions.IgnoreCase);
                var stateGate = new object();
                var sawSuccess = false;
                var sawAppUpdateActivity = false;
                var sawHardError = false;
                var sawBootstrapRestart = false;
                var sawNonRetryableError = false;
                var sawStateSix = false;
                string? lastRecord = null;
                var lastRecordAt = DateTime.MinValue;

                void HandleRecord(string raw)
                {
                    var line = raw.Trim();
                    if (line.Length == 0) return;

                    int? pct = null;
                    var emit = true;
                    lock (stateGate)
                    {
                        if (line.Contains($"Error! App '{appId}' state is 0x6 after update job.", StringComparison.OrdinalIgnoreCase)) sawStateSix = true;
                        if (line.Contains($"Success! App '{appId}'", StringComparison.OrdinalIgnoreCase)) sawSuccess = true;
                        if (line.Contains("Update state", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("downloading", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("verifying", StringComparison.OrdinalIgnoreCase)) sawAppUpdateActivity = true;
                        if (line.Contains("ERROR!", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("No subscription", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Disk write failure", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Missing file permissions", StringComparison.OrdinalIgnoreCase)) sawHardError = true;
                        if (line.Contains("Update complete, launching", StringComparison.OrdinalIgnoreCase))
                            sawBootstrapRestart = true;
                        if (line.Contains("No subscription", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Disk write failure", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("Missing file permissions", StringComparison.OrdinalIgnoreCase))
                            sawNonRetryableError = true;

                        var m = progressRegex.Match(line);
                        if (m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var v))
                            pct = (int)Math.Clamp(v, 0, 100);

                        var now = DateTime.UtcNow;
                        if (string.Equals(lastRecord, line, StringComparison.Ordinal) && now - lastRecordAt < TimeSpan.FromSeconds(1)) emit = false;
                        else { lastRecord = line; lastRecordAt = now; }
                    }
                    if (emit) onLine(line, pct);
                }

                if (!p.Start()) return (false, -1);
                var stdoutTask = PumpOutputAsync(p.StandardOutput, HandleRecord, ct);
                var stderrTask = PumpOutputAsync(p.StandardError, HandleRecord, ct);

                try
                {
                    await p.WaitForExitAsync(ct);
                    await Task.WhenAll(stdoutTask, stderrTask);
                }
                catch (OperationCanceledException)
                {
                    try { p.Kill(true); } catch { }
                    try { await Task.WhenAll(stdoutTask, stderrTask); } catch { }
                    return (false, -2);
                }

                lastExitCode = p.ExitCode;
                bool success;
                bool hardError;
                bool activity;
                bool bootstrapRestart;
                bool nonRetryableError;
                bool stateSix;
                lock (stateGate)
                {
                    success = sawSuccess;
                    hardError = sawHardError;
                    activity = sawAppUpdateActivity;
                    bootstrapRestart = sawBootstrapRestart;
                    nonRetryableError = sawNonRetryableError;
                    stateSix = sawStateSix;
                }

                if (success)
                {
                    if (lastExitCode != 0)
                        onLine($"SteamCMD reported success despite exit code {lastExitCode}; verifying files on disk…", null);
                    return (true, lastExitCode);
                }

                // SteamCMD's own updater can restart itself with exit 7 after an
                // app_update attempt emitted "Error! App ... state is 0x6".
                // That transient app error must not suppress the single bootstrap
                // retry. Never retry known permission or subscription failures.
                if (attempt == 1 && manifestBackup is null && lastExitCode == 7 &&
                    bootstrapRestart && !nonRetryableError)
                {
                    onLine("SteamCMD updated itself and exited with code 7; retrying the game update once…", null);
                    try { await Task.Delay(TimeSpan.FromSeconds(1), ct); }
                    catch (OperationCanceledException) { return (false, -2); }
                    continue;
                }

                if (manifestBackup is null && attempt < maxAttempts &&
                    lastExitCode == 8 && stateSix && !nonRetryableError && !ct.IsCancellationRequested)
                {
                    manifestBackup = recovery?.TryBackup(line => onLine(line, null));
                    if (manifestBackup is not null)
                    {
                        onLine($"Steam denied access to installed depot manifest. Saved {Path.GetFileName(manifestBackup)}; retrying with fresh installation metadata. Game validation may download additional files.", null);
                        continue;
                    }
                }

                if (hardError) return (false, lastExitCode);

                if (attempt == 1 && manifestBackup is null && (lastExitCode == 7 || !activity))
                {
                    var reason = lastExitCode == 7
                        ? "SteamCMD bootstrap exited with code 7"
                        : "SteamCMD exited before a completed app_update was observed";
                    onLine(reason + "; retrying once after bootstrap initialization…", null);
                    try { await Task.Delay(TimeSpan.FromSeconds(1), ct); }
                    catch (OperationCanceledException) { return (false, -2); }
                    continue;
                }

                // Exit code 0 by itself is not proof the game files were updated.
                // Require SteamCMD's explicit success marker for this App ID.
                if (lastExitCode == 0)
                    onLine($"SteamCMD exited without confirming App '{appId}' installation.", null);
                return (false, lastExitCode);
            }

            return (false, lastExitCode);
        }
        finally
        {
            if (manifestBackup is not null)
                SteamCmdManifestRecovery.RestoreIfMissing(manifestBackup, line => onLine(line, null));
        }
    }
}
