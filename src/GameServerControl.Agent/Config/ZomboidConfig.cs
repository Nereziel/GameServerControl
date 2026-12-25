using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Config;

/// <summary>Edits generated INI and literal Lua sandbox fields without evaluating Lua or rewriting unknown content.</summary>
public sealed class ZomboidConfig : IGameConfig, IDynamicSchemaExtension
{
    private sealed record Setting(string Key, string Value, int Line, string Prefix, string Suffix, bool Lua, bool Quoted);
    private static readonly Regex IniLine = new(@"^(\s*([A-Za-z][A-Za-z0-9_.]*)\s*=)(.*)$");
    private static readonly Regex LuaTable = new(@"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=\s*\{\s*(?:--.*)?$");
    private static readonly Regex LuaValue = new("""^(\s*([A-Za-z_][A-Za-z0-9_]*)\s*=\s*)("(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|true|false|[-+]?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)(\s*,?\s*(?:--.*)?)$""");
    private static readonly HashSet<string> TextKeys = new(StringComparer.OrdinalIgnoreCase)
    { "Mods", "WorkshopItems", "Map", "PublicName", "PublicDescription", "ServerWelcomeMessage", "SpawnPoint", "SpawnItems", "DiscordChannelID", "RCONPassword", "Password" };

    public bool Supports(ServerDef def) => ZomboidLayout.Supports(def);
    private static string[] Lines(string path) => File.Exists(path) ? File.ReadAllLines(path) : [];
    private static IEnumerable<Setting> ParseIni(string[] lines)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            var m = IniLine.Match(lines[i]);
            if (m.Success) yield return new(m.Groups[2].Value, m.Groups[3].Value, i, m.Groups[1].Value, "", false, false);
        }
    }
    private static IEnumerable<Setting> ParseLua(string[] lines)
    {
        var stack = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            if (t.StartsWith("--", StringComparison.Ordinal)) continue;
            if (t.StartsWith('}')) { if (stack.Count > 0) stack.RemoveAt(stack.Count-1); continue; }
            var table = LuaTable.Match(lines[i]);
            if (table.Success) { stack.Add(table.Groups[1].Value); continue; }
            if (stack.Count == 0 || stack[0] != "SandboxVars") continue;
            var m = LuaValue.Match(lines[i]);
            if (!m.Success || m.Groups[2].Value == "VERSION") continue;
            var raw = m.Groups[3].Value;
            var quoted = raw.StartsWith('"') || raw.StartsWith('\'');
            // Preserve vendor escapes in untouched strings; edit using a restricted literal encoder.
            var value = quoted ? raw[1..^1].Replace("\\\"", "\"").Replace("\\'", "'").Replace("\\\\", "\\") : raw;
            yield return new("Sandbox." + string.Join(".", stack.Skip(1).Append(m.Groups[2].Value)), value, i, m.Groups[1].Value, m.Groups[4].Value, true, quoted);
        }
    }
    private static List<Setting> Settings(ServerDef def) =>
        ParseIni(Lines(ZomboidLayout.Ini(def))).Concat(ParseLua(Lines(ZomboidLayout.Sandbox(def)))).ToList();

    public Task<Dictionary<string, string>> ReadAsync(ServerDef def, CancellationToken ct)
    {
        if (!Supports(def)) return Task.FromResult(new Dictionary<string, string>());
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in Settings(def)) values[s.Key] = s.Value;
        values["GscMemoryMb"] = ZomboidLayout.Arg(def.StartArgs, "-gsc-memory-mb") ?? "4096";
        return Task.FromResult(values);
    }

    public async Task<DynamicSchemaResult?> BuildAsync(ServerDef def, IReadOnlySet<string> curatedKeys, CancellationToken ct)
    {
        if (!Supports(def)) return null;
        var values = await ReadAsync(def, ct);
        var fields = Settings(def).GroupBy(s => s.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()).Where(s => !curatedKeys.Contains(s.Key))
            .Select(s =>
            {
                var field = DynamicSchemaUtils.InferField(s.Key, s.Value, s.Lua ? "SandboxVars.lua" : "server INI");
                // Values such as workshop IDs, map names and quoted sandbox strings must not be coerced to numbers.
                if (field.Type != ConfigFieldType.Password && (TextKeys.Contains(s.Key) || s.Quoted)) field = field with { Type = ConfigFieldType.Text };
                return field with { Default = null, Description = s.Lua ? "World sandbox setting; restart required." : "Server setting; restart required." };
            }).ToList();
        fields.Insert(0, new ConfigField("GscMemoryMb", "Java maximum memory (MiB)", ConfigFieldType.Integer, "Bundled JVM heap cap.", "4096", 1024, 131072, 256));
        return new(new ConfigSection("Project Zomboid: generated server and sandbox settings", fields.ToArray()), values);
    }

    public Task<bool> WriteAsync(ServerDef def, Dictionary<string, string> values, CancellationToken ct)
    {
        if (!Supports(def)) return Task.FromResult(false);
        var iniPath = ZomboidLayout.Ini(def);
        var luaPath = ZomboidLayout.Sandbox(def);
        if (!File.Exists(iniPath)) throw new InvalidOperationException("Start the server once to generate the active profile.");
        var ini = Lines(iniPath); var lua = Lines(luaPath);
        var iniChanged = Apply(ini, ParseIni(ini).ToArray(), values);
        var luaChanged = Apply(lua, ParseLua(lua).ToArray(), values);
        // Prevalidate both files before publishing either. Roll back INI if the second write fails.
        var old = File.ReadAllBytes(iniPath);
        if (iniChanged) AtomicWrite(iniPath, string.Join(Environment.NewLine, ini) + Environment.NewLine);
        try { if (luaChanged) AtomicWrite(luaPath, string.Join(Environment.NewLine, lua) + Environment.NewLine); }
        catch { if (iniChanged) AtomicWrite(iniPath, old); throw; }
        return Task.FromResult(true);
    }

    private static bool Apply(string[] lines, Setting[] settings, Dictionary<string,string> values)
    {
        var changed = false;
        foreach (var s in settings)
        {
            if (!values.TryGetValue(s.Key, out var value) || value == s.Value) continue;
            if (value.Length > 16384 || value.Any(char.IsControl)) throw new ArgumentException("Invalid value for " + s.Key);
            if (s.Key is "DefaultPort" or "UDPPort" or "RCONPort")
            {
                if (!int.TryParse(value, out var port) || port is < 1 or > 65535) throw new ArgumentException("Invalid port: " + s.Key);
            }
            if (s.Lua && s.Quoted) value = "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            else if (s.Lua && (s.Value == "true" || s.Value == "false"))
            {
                if (!bool.TryParse(value, out var flag)) throw new ArgumentException("Expected boolean: " + s.Key);
                value = flag ? "true" : "false";
            }
            else if (s.Lua && (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)))
                throw new ArgumentException("Expected numeric value: " + s.Key);
            lines[s.Line] = s.Prefix + value + s.Suffix;
            changed = true;
        }
        return changed;
    }

    internal static void AtomicWrite(string path, string content) => AtomicWrite(path, new UTF8Encoding(false).GetBytes(content));
    internal static void AtomicWrite(string path, byte[] bytes)
    {
        var temp = path + ".gsc-" + Guid.NewGuid().ToString("N");
        try { File.WriteAllBytes(temp, bytes); File.Move(temp, path, overwrite: true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static Dictionary<string,string> ReadIni(ServerDef def, string? name = null)
    {
        var result = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in ParseIni(Lines(ZomboidLayout.Ini(def, name)))) result[s.Key] = s.Value;
        return result;
    }
}
