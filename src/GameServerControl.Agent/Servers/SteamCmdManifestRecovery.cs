using System.Text;
using System.Text.RegularExpressions;

namespace GameServerControl.Agent.Servers;

/// <summary>
/// A narrowly scoped workaround for Steam refusing access to the already installed
/// depot manifest. Only fresh content-log evidence from the current update and
/// the matching installed depot permit moving the local ACF aside.
/// </summary>
internal sealed class SteamCmdManifestRecovery : IDisposable
{
    private const int MaxLogBytes = 512 * 1024;
    private const int MaxAcfBytes = 128 * 1024;
    private readonly FileStream _log;
    private readonly long _offset;
    private readonly string _acf;
    private readonly string _appId;
    private readonly string _installDir;

    private SteamCmdManifestRecovery(FileStream log, string acf, string appId, string installDir)
    {
        _log = log;
        _offset = log.Length;
        _acf = acf;
        _appId = appId;
        _installDir = installDir;
    }

    private static bool IsOrdinaryPath(string path)
    {
        // Do not follow a junction/symlink into another server or protected state.
        for (string? p = Path.GetFullPath(path); p is not null; p = Path.GetDirectoryName(p))
            if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                return false;
        return true;
    }

    public static SteamCmdManifestRecovery? Capture(string exe, string installDir, string appId)
    {
        if (!Regex.IsMatch(appId, @"\A[0-9]{1,10}\z")) return null;
        FileStream? stream = null;
        try
        {
            installDir = Path.GetFullPath(installDir);
            var acf = Path.Combine(installDir, "steamapps", $"appmanifest_{appId}.acf");
            var log = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(exe))!, "logs", "content_log.txt");
            if (!File.Exists(acf) || !IsOrdinaryPath(acf) || !File.Exists(log) || !IsOrdinaryPath(log))
                return null;
            stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var snapshot = new SteamCmdManifestRecovery(stream, acf, appId, installDir);
            stream = null;
            return snapshot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        finally { stream?.Dispose(); }
    }

    public string? TryBackup(Action<string> onLine)
    {
        try
        {
            // If Steam rotated or truncated its log, do not infer anything from old records.
            var length = _log.Length - _offset;
            if (length <= 0 || length > MaxLogBytes) return null;
            _log.Position = _offset;
            using var reader = new StreamReader(_log, Encoding.UTF8, true, 4096, leaveOpen: true);
            var fresh = new char[(int)length];
            var count = reader.ReadBlock(fresh, 0, fresh.Length);
            var lines = new string(fresh, 0, count).Split('\n');

            if (!File.Exists(_acf) || !IsOrdinaryPath(_acf) || new FileInfo(_acf).Length > MaxAcfBytes)
                return null;
            var acf = File.ReadAllText(_acf);
            // Restrict recovery to an update from one build to a different known build.
            var app = Regex.Match(acf, @"""appid""\s+""([0-9]+)""");
            var build = Regex.Match(acf, @"""buildid""\s+""([0-9]+)""");
            var target = Regex.Match(acf, @"""TargetBuildID""\s+""([0-9]+)""");
            var depots = Regex.Match(acf, @"""InstalledDepots""\s*\{((?:[^{}]|\{[^{}]*\})*)\}");
            if (!app.Success || app.Groups[1].Value != _appId ||
                !build.Success || !target.Success || target.Groups[1].Value == "0" ||
                build.Groups[1].Value == target.Groups[1].Value || !depots.Success)
                return null;

            var expectedFolder = Path.Combine(_installDir, "steamapps", "appmanifest_*.acf");
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var inOurSession = false;
            foreach (var line in lines)
            {
                var loaded = Regex.Match(line, @"Loaded \d+ apps? from install folder ""([^""]+)""");
                if (loaded.Success)
                {
                    inOurSession = string.Equals(loaded.Groups[1].Value, expectedFolder, comparison);
                    continue;
                }
                if (!inOurSession) continue;
                var denied = Regex.Match(line,
                    @"BYldRequestDepotManifest\(App:\s*(\d+),\s*Depot:\s*(\d+),\s*Manifest:\s*(\d+),[^)]*\): Failed to get manifest request code, 'Access Denied'");
                if (!denied.Success || denied.Groups[1].Value != _appId) continue;
                var depot = Regex.Match(depots.Groups[1].Value,
                    "\"" + denied.Groups[2].Value + @"""\s*\{([^{}]*)\}");
                if (!depot.Success) continue;
                var manifest = Regex.Match(depot.Groups[1].Value, @"""manifest""\s+""([0-9]+)""");
                if (!manifest.Success || manifest.Groups[1].Value != denied.Groups[3].Value) continue;

                var backup = _acf + ".bak-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N");
                File.Move(_acf, backup);
                onLine($"Steam denied access to installed depot {denied.Groups[2].Value} manifest {denied.Groups[3].Value}. Saved {Path.GetFileName(backup)}; retrying with fresh installation metadata. Game validation may download additional files.");
                return backup;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            onLine("SteamCMD manifest recovery could not safely read or back up installation metadata; leaving the update failed.");
        }
        return null;
    }

    public static void RestoreIfMissing(string backup, Action<string> onLine)
    {
        // Never overwrite metadata generated by the retry, even if it failed.
        var marker = backup.LastIndexOf(".bak-", StringComparison.Ordinal);
        if (marker < 0) return;
        var acf = backup[..marker];
        try
        {
            if (!File.Exists(acf) && File.Exists(backup) && IsOrdinaryPath(backup))
            {
                File.Copy(backup, acf, overwrite: false);
                onLine("SteamCMD did not recreate installation metadata; restored the original ACF (backup retained).");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            onLine("Could not restore the original ACF automatically. The saved manifest remains available.");
        }
    }

    public void Dispose() => _log.Dispose();
}
