using System.Text.RegularExpressions;

namespace GameServerControl.Shared;

/// <summary>One isolated cache directory per installation; server names are portable leaf names.</summary>
public static class ZomboidLayout
{
    public const string AppId = "380870";
    public static bool Supports(ServerDef def) => def.SteamAppId == AppId && def.HostingMode == HostingMode.BareMetal;
    public static bool ValidName(string? name) => name is not null &&
        Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z") &&
        !Regex.IsMatch(name, @"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\z", RegexOptions.IgnoreCase);
    public static string Profile(ServerDef def)
    {
        var name = Arg(def.StartArgs, "-servername") ?? "servertest";
        return ValidName(name) ? name : throw new ArgumentException("Invalid Project Zomboid profile name.");
    }
    public static string Data(ServerDef def)
    {
        var root = Path.GetFullPath(def.GuestWorkingDir);
        var data = Arg(def.StartArgs, "-cachedir") ?? Path.Combine(root, "data");
        data = Path.GetFullPath(Path.IsPathRooted(data) ? data : Path.Combine(root, data));
        if (!PathContainment.IsWithinRoot(root, data)) throw new ArgumentException("Project Zomboid cache must be inside its installation.");
        CheckPath(root, data);
        return data;
    }
    public static string? Arg(string[] args, string key)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)) return args[i][(key.Length+1)..].Trim('"');
            if (args[i].Equals(key, StringComparison.OrdinalIgnoreCase) && i+1 < args.Length) return args[i+1].Trim('"');
        }
        return null;
    }
    public static string[] SetArg(string[] args, string key, string value)
    {
        var result = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(key, StringComparison.OrdinalIgnoreCase)) { if (i+1 < args.Length) i++; continue; }
            if (args[i].StartsWith(key + "=", StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(args[i]);
        }
        if (key.Equals("-servername", StringComparison.OrdinalIgnoreCase)) { result.Add(key); result.Add(value); } else result.Add(key + "=" + value);
        return result.ToArray();
    }
    public static string Ini(ServerDef def, string? name = null) => ConfigFile(def, name ?? Profile(def), ".ini");
    public static string Sandbox(ServerDef def, string? name = null) => ConfigFile(def, name ?? Profile(def), "_SandboxVars.lua");
    public static string ConfigFile(ServerDef def, string name, string suffix)
    {
        if (!ValidName(name)) throw new ArgumentException("Invalid Project Zomboid profile name.");
        var path = Path.Combine(Data(def), "Server", name + suffix);
        CheckPath(def.GuestWorkingDir, path);
        return path;
    }
    public static void CheckPath(string root, string path)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        path = Path.GetFullPath(path);
        if (!PathContainment.IsWithinRoot(root, path)) throw new ArgumentException("Path outside Project Zomboid installation.");
        for (string? p = path; p is not null; p = Path.GetDirectoryName(p))
        {
            try { if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException("Linked Project Zomboid paths are not permitted."); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            if (string.Equals(p, root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) break;
        }
    }
}
