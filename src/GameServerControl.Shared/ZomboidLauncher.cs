using System.Text.RegularExpressions;

namespace GameServerControl.Shared;

/// <summary>Read the installed vendor launch line as data. Never run a shell or evaluate batch syntax.</summary>
public static class ZomboidLauncher
{
    public static string Java(string root) => Path.Combine(root, "jre64", "bin", "java.exe");
    public static string[] Arguments(string script, string[] gameArgs)
    {
        var lines = script.Replace("\r", "").Split('\n');
        var cp = lines.Select(x => Regex.Match(x.Trim(), @"^set\s+""?PZ_CLASSPATH=(.*?)""?$", RegexOptions.IgnoreCase))
            .FirstOrDefault(x => x.Success)?.Groups[1].Value;
        var line = lines.FirstOrDefault(x => x.Contains("zombie.network.GameServer", StringComparison.Ordinal) &&
            x.Contains("java.exe", StringComparison.OrdinalIgnoreCase) && !x.TrimStart().StartsWith("rem ", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Unsupported StartServer64.bat: Java launch line not found.");
        var args = Regex.Matches(line, @"(?:[^\s""]+|""[^""]*"")+").Select(m => m.Value.Replace("\"", "")).ToList();
        var exe = args.FindIndex(x => x.EndsWith("java.exe", StringComparison.OrdinalIgnoreCase));
        var main = args.IndexOf("zombie.network.GameServer");
        if (exe < 0 || main <= exe) throw new InvalidOperationException("Unsupported Project Zomboid Java launch line.");
        var result = args.Skip(exe + 1).Take(main - exe).ToList();
        for (var i = 0; i < result.Count; i++)
        {
            if (result[i].Equals("%PZ_CLASSPATH%", StringComparison.OrdinalIgnoreCase))
                result[i] = cp ?? throw new InvalidOperationException("Missing PZ_CLASSPATH.");
            if (result[i].Contains('%') || result[i].Contains('!') || result[i].Contains('\r') || result[i].Contains('\n'))
                throw new InvalidOperationException("Unsupported variable in Project Zomboid Java arguments.");
        }
        var ram = ZomboidLayout.Arg(gameArgs, "-gsc-memory-mb");
        if (ram is not null)
        {
            if (!int.TryParse(ram, out var mb) || mb is < 1024 or > 131072) throw new ArgumentException("Java memory must be 1024–131072 MiB.");
            result.RemoveAll(x => x.StartsWith("-Xms", StringComparison.Ordinal) || x.StartsWith("-Xmx", StringComparison.Ordinal));
            result.Add("-Xms" + Math.Min(mb, 2048) + "m"); result.Add("-Xmx" + mb + "m");
        }
        var normalized = gameArgs.Where(x => !x.StartsWith("-gsc-memory-mb=", StringComparison.OrdinalIgnoreCase)).ToList();
        if (normalized.Contains("-gsc-memory-mb")) throw new ArgumentException("Use -gsc-memory-mb=<MiB>.");
        result.Add("zombie.network.GameServer");
        result.AddRange(args.Skip(main+1).Where(x => !Regex.IsMatch(x, @"^%([0-9]|\*)$") && !x.Equals("pause", StringComparison.OrdinalIgnoreCase)));
        if (result.Any(x => x.Contains('%') || x is "&" or "&&" or "|" or ">" or "<")) throw new InvalidOperationException("Unsupported batch control syntax.");
        result.AddRange(normalized);
        return result.ToArray();
    }
}
