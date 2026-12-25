using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Config;

/// <summary>
/// Windrose configuration is split across TWO files:
///
///   1. ServerDescription.json (under &lt;GuestWorkingDir&gt;\R5\) — identity & access.
///      Fields: server identity, access, networking and recovery settings.
///      Schema-relevant fields live under "ServerDescription_Persistent".
///
///   2. WorldDescription.json — world rules. Path includes a game version dir that
///      changes between releases:
///        &lt;GuestWorkingDir&gt;\R5\Saved\SaveProfiles\Default\RocksDB_v2\&lt;version&gt;\Worlds\&lt;WorldIslandId&gt;\WorldDescription.json
///      WorldIslandId comes from ServerDescription.json.
///      Fields: WorldPresetType (top-level under "WorldDescription"); the per-rule
///      Bool/Float/Tag parameters live in WorldDescription.WorldSettings.* with
///      JSON-stringified TagName keys.
///
/// We mutate only known keys and preserve everything else exactly.
/// </summary>
public sealed class WindroseConfig : IGameConfig
{
    private readonly ILogger<WindroseConfig> _logger;
    public WindroseConfig(ILogger<WindroseConfig> logger) { _logger = logger; }

    // ---------- file paths ----------

    public static string ServerDescPath(ServerDef def) => WindroseLayout.ServerDescription(def.GuestWorkingDir);
    private static bool SafeExistingFile(ServerDef def, string path) =>
        File.Exists(path) && WindroseLayout.IsSafeExisting(def.GuestWorkingDir, path);

    public static JsonObject ReadServerSection(ServerDef def)
    {
        var path = ServerDescPath(def);
        if (!SafeExistingFile(def, path)) throw new InvalidOperationException("Start Windrose once to generate its configuration.");
        return JsonNode.Parse(File.ReadAllText(path))?[PersistentSection] as JsonObject
            ?? throw new InvalidDataException("Invalid Windrose server description.");
    }

    public static IReadOnlyList<WindroseWorld> Worlds(ServerDef def)
    {
        var active = SafeExistingFile(def, ServerDescPath(def)) ? ReadServerSection(def)["WorldIslandId"]?.ToString() : null;
        var found = new Dictionary<string, WindroseWorld>(StringComparer.OrdinalIgnoreCase);
        foreach (var storage in new[] { "RocksDB_v2", "RocksDB" })
        {
            var rocks = Path.Combine(WindroseLayout.Profiles(def.GuestWorkingDir), storage);
            if (!Directory.Exists(rocks) || !WindroseLayout.IsSafeExisting(def.GuestWorkingDir, rocks)) continue;
            foreach (var versionDir in Directory.EnumerateDirectories(rocks)
                .Where(d => Version.TryParse(Path.GetFileName(d), out _) && WindroseLayout.IsSafeExisting(def.GuestWorkingDir, d))
                .OrderByDescending(d => Version.Parse(Path.GetFileName(d))))
            {
                var worlds = Path.Combine(versionDir, "Worlds");
                if (!Directory.Exists(worlds) || !WindroseLayout.IsSafeExisting(def.GuestWorkingDir, worlds)) continue;
                foreach (var dir in Directory.EnumerateDirectories(worlds))
                {
                    var id = Path.GetFileName(dir);
                    var path = Path.Combine(dir, "WorldDescription.json");
                    if (found.ContainsKey(id) || !WindroseLayout.IsWorldDescription(def.GuestWorkingDir, path)) continue;
                    try
                    {
                        var world = JsonNode.Parse(File.ReadAllText(path))?["WorldDescription"] as JsonObject;
                        if (world is null || !string.Equals(world["IslandId"]?.ToString(), id, StringComparison.OrdinalIgnoreCase)) continue;
                        found[id] = new WindroseWorld(id, world["WorldName"]?.ToString() ?? id,
                            Path.GetFileName(versionDir), storage, string.Equals(id, active, StringComparison.OrdinalIgnoreCase), path);
                    }
                    catch (JsonException) { /* A damaged world is not selectable. */ }
                }
            }
        }
        return found.Values.OrderByDescending(w => w.Active).ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public sealed record WindroseWorld(string Id, string Name, string Version, string Storage, bool Active,
        [property: System.Text.Json.Serialization.JsonIgnore] string DescriptionPath);

    public static string? FindWorldDescPath(ServerDef def)
    {
        // Older fixtures/servers may not include IslandId in the description;
        // always use the selected ID from the trusted server config, never a request path.
        var active = ReadServerSection(def)["WorldIslandId"]?.ToString();
        if (!WindroseLayout.IsWorldId(active)) return null;
        foreach (var storage in new[] { "RocksDB_v2", "RocksDB" })
        {
            var rocks = Path.Combine(WindroseLayout.Profiles(def.GuestWorkingDir), storage);
            if (!Directory.Exists(rocks) || !WindroseLayout.IsSafeExisting(def.GuestWorkingDir, rocks)) continue;
            foreach (var ver in Directory.EnumerateDirectories(rocks).Where(d => Version.TryParse(Path.GetFileName(d), out _))
                .OrderByDescending(d => Version.Parse(Path.GetFileName(d))))
            {
                var path = Path.Combine(ver, "Worlds", active!, "WorldDescription.json");
                if (WindroseLayout.IsWorldDescription(def.GuestWorkingDir, path)) return path;
            }
        }
        return null;
    }

    // ---------- key routing ----------

    // ServerDescription_Persistent section name in the server JSON.
    private const string PersistentSection = "ServerDescription_Persistent";

    // Schema keys that target ServerDescription.json.
    private static readonly HashSet<string> ServerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ServerName", "Password", "InviteCode", "MaxPlayerCount", "IsPasswordProtected",
        "UserSelectedRegion", "P2pProxyAddress", "UseDirectConnection", "DirectConnectionServerAddress",
        "DirectConnectionServerPort", "DirectConnectionProxyAddress", "AutoLoadLatestBackupIfHasBroken",
        "CanLaunchMultipleServerInstances"
    };

    // Schema keys that target the WorldDescription.json top-level (under "WorldDescription").
    private static readonly HashSet<string> WorldTopLevelKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "WorldPresetType", "WorldName"
    };

    // Schema key → WDS.Parameter.* TagName (inside WorldSettings.FloatParameters).
    private static readonly Dictionary<string, string> FloatTagNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MobHealthMultiplier"] = "WDS.Parameter.MobHealthMultiplier",
        ["MobDamageMultiplier"] = "WDS.Parameter.MobDamageMultiplier",
        ["ShipHealthMultiplier"] = "WDS.Parameter.ShipsHealthMultiplier",   // engine uses "Ships" (plural)
        ["ShipDamageMultiplier"] = "WDS.Parameter.ShipsDamageMultiplier",
        ["BoardingDifficultyMultiplier"] = "WDS.Parameter.BoardingDifficultyMultiplier",
        ["Coop_StatsCorrectionModifier"] = "WDS.Parameter.Coop.StatsCorrectionModifier",
        ["Coop_ShipStatsCorrectionModifier"] = "WDS.Parameter.Coop.ShipStatsCorrectionModifier",
    };

    // Schema key → WDS.Parameter.* TagName (inside WorldSettings.BoolParameters).
    private static readonly Dictionary<string, string> BoolTagNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CoopQuests"] = "WDS.Parameter.Coop.SharedQuests",
        ["EasyExplore"] = "WDS.Parameter.EasyExplore",
    };

    // Schema key → WDS.Parameter.* TagName (inside WorldSettings.TagParameters).
    // Values are themselves nested {"TagName":"WDS.Parameter.CombatDifficulty.<level>"}.
    private static readonly Dictionary<string, string> TagTagNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CombatDifficulty"] = "WDS.Parameter.CombatDifficulty",
    };

    /// <summary>Build the literal JSON-stringified key the engine uses inside the Parameters objects.</summary>
    private static string TagNameKey(string tagName) => $"{{\"TagName\": \"{tagName}\"}}";

    private static string ExistingTagKey(JsonObject parameters, string tag)
    {
        foreach (var pair in parameters)
        {
            try
            {
                if (JsonNode.Parse(pair.Key)?["TagName"]?.ToString() == tag) return pair.Key;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
        }
        return TagNameKey(tag);
    }

    // ---------- read ----------

    public async Task<Dictionary<string, string>> ReadAsync(ServerDef def, CancellationToken ct)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (def.HostingMode != HostingMode.BareMetal)
        {
            _logger.LogWarning("Windrose config in Vm mode not implemented");
            return dict;
        }

        await ReadServerDescAsync(def, dict, ct);
        if (SafeExistingFile(def, ServerDescPath(def)))
        {
            try { await ReadWorldDescAsync(def, dict, ct); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException)
            { _logger.LogWarning("Windrose world description unavailable."); }
        }
        return dict;
    }

    private async Task ReadServerDescAsync(ServerDef def, Dictionary<string, string> dict, CancellationToken ct)
    {
        var path = ServerDescPath(def);
        if (!SafeExistingFile(def, path)) return;
        try
        {
            var text = await File.ReadAllTextAsync(path, ct);
            var root = JsonNode.Parse(text);
            var section = (root as JsonObject)?[PersistentSection] as JsonObject;
            if (section is null) return;
            foreach (var key in ServerKeys.Concat(new[] { "PersistentServerId", "WorldIslandId" }))
                if (section.TryGetPropertyValue(key, out var v) && v is not null) dict[key] = v.ToString();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read {Path}", path);
        }
    }

    private async Task ReadWorldDescAsync(ServerDef def, Dictionary<string, string> dict, CancellationToken ct)
    {
        var path = FindWorldDescPath(def);
        if (path is null) return;
        try
        {
            var text = await File.ReadAllTextAsync(path, ct);
            var root = JsonNode.Parse(text) as JsonObject;
            var world = root?["WorldDescription"] as JsonObject;
            if (world is null) return;

            if (world["WorldName"] is { } name) dict["WorldName"] = name.ToString();
            // Top-level (e.g. WorldPresetType)
            if (world.TryGetPropertyValue("WorldPresetType", out var preset) && preset is not null)
                dict["WorldPresetType"] = preset.ToString();

            var settings = world["WorldSettings"] as JsonObject;
            if (settings is null) return;

            // Float parameters
            var floats = settings["FloatParameters"] as JsonObject;
            if (floats is not null)
            {
                foreach (var (schemaKey, tag) in FloatTagNames)
                {
                    var k = ExistingTagKey(floats, tag);
                    if (floats.TryGetPropertyValue(k, out var v) && v is not null)
                        dict[schemaKey] = v.ToString();
                }
            }

            // Bool parameters
            var bools = settings["BoolParameters"] as JsonObject;
            if (bools is not null)
            {
                foreach (var (schemaKey, tag) in BoolTagNames)
                {
                    var k = ExistingTagKey(bools, tag);
                    if (bools.TryGetPropertyValue(k, out var v) && v is not null)
                        dict[schemaKey] = bool.TryParse(v.ToString(), out var b) && b ? "true" : "false";
                }
            }

            // Tag parameters (nested objects with their own TagName)
            var tags = settings["TagParameters"] as JsonObject;
            if (tags is not null)
            {
                foreach (var (schemaKey, tag) in TagTagNames)
                {
                    var k = ExistingTagKey(tags, tag);
                    if (tags.TryGetPropertyValue(k, out var v) && v is JsonObject obj &&
                        obj.TryGetPropertyValue("TagName", out var inner) && inner is not null)
                    {
                        // "WDS.Parameter.CombatDifficulty.Normal" → "Normal"
                        var full = inner.ToString();
                        var lastDot = full.LastIndexOf('.');
                        dict[schemaKey] = lastDot >= 0 ? full[(lastDot + 1)..] : full;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read WorldDescription at {Path}", path);
        }
    }

    // ---------- write ----------

    public async Task<bool> WriteAsync(ServerDef def, Dictionary<string, string> values, CancellationToken ct)
    {
        if (def.HostingMode != HostingMode.BareMetal)
        {
            _logger.LogWarning("Windrose config in Vm mode not implemented");
            return false;
        }

        // Split incoming values by destination file
        var serverOps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var worldOps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in values)
        {
            if (ServerKeys.Contains(k)) serverOps[k] = v;
            else if (WorldTopLevelKeys.Contains(k) || FloatTagNames.ContainsKey(k) || BoolTagNames.ContainsKey(k) || TagTagNames.ContainsKey(k))
                worldOps[k] = v;
        }

        // Do not write a partial configuration before the game creates its identity/world.
        if (serverOps.Count > 0 && !SafeExistingFile(def, ServerDescPath(def))) return false;
        if (worldOps.Count > 0 && FindWorldDescPath(def) is null) return false;
        ValidateValues(serverOps, worldOps);
        var okServer = serverOps.Count == 0 || await WriteServerDescAsync(def, serverOps, ct);
        return okServer && (worldOps.Count == 0 || await WriteWorldDescAsync(def, worldOps, ct));
    }

    private async Task<bool> WriteServerDescAsync(ServerDef def, Dictionary<string, string> values, CancellationToken ct)
    {
        var path = ServerDescPath(def);
        try
        {
            if (!SafeExistingFile(def, path)) return false;
            var text = await File.ReadAllTextAsync(path, ct);
            if (JsonNode.Parse(text) is not JsonObject root ||
                root[PersistentSection] is not JsonObject section) return false;
            foreach (var key in ServerKeys)
            {
                if (!values.TryGetValue(key, out var value)) continue;
                section[key] = ParseTypedServer(key, value);
            }

            // The game requires the protection flag and password to agree.
            if (values.ContainsKey("Password") || values.ContainsKey("IsPasswordProtected"))
            {
                var protectedByPassword = !string.IsNullOrEmpty(section["Password"]?.ToString());
                if (values.TryGetValue("IsPasswordProtected", out var requested) &&
                    (requested.Equals("true", StringComparison.OrdinalIgnoreCase) || requested == "1") != protectedByPassword)
                    return false;
                section["IsPasswordProtected"] = protectedByPassword;
            }
            return await WriteJsonAtomicAsync(path, root, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Write to {Path} failed", path);
            return false;
        }
    }

    public Task<bool> WriteWorldAsync(ServerDef def, string id, Dictionary<string, string> values, CancellationToken ct)
    {
        var world = Worlds(def).FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("World not found.");
        ValidateValues(new(), values);
        return WriteWorldFileAsync(world.DescriptionPath, values, ct);
    }

    public static async Task SelectWorldAsync(ServerDef def, string id, CancellationToken ct)
    {
        var world = Worlds(def).FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("World not found.");
        var path = ServerDescPath(def);
        var root = JsonNode.Parse(await File.ReadAllTextAsync(path, ct)) as JsonObject
            ?? throw new InvalidDataException("Invalid server description.");
        root[PersistentSection]!["WorldIslandId"] = world.Id;
        await WriteJsonAtomicAsync(path, root, ct);
    }

    private Task<bool> WriteWorldDescAsync(ServerDef def, Dictionary<string, string> values, CancellationToken ct)
        => WriteWorldFileAsync(FindWorldDescPath(def), values, ct);

    private async Task<bool> WriteWorldFileAsync(string? path, Dictionary<string, string> values, CancellationToken ct)
    {
        if (path is null)
        {
            _logger.LogWarning("WorldDescription.json not found; cannot apply world-rule changes. Start the server once so the world is created, then retry.");
            return false;
        }

        try
        {
            var text = await File.ReadAllTextAsync(path, ct);
            if (JsonNode.Parse(text) is not JsonObject root ||
                root["WorldDescription"] is not JsonObject world) return false;

            if (values.TryGetValue("WorldName", out var name)) world["WorldName"] = name;
            // Detect whether any per-rule custom value is being set; if so, force preset = Custom
            // because the engine wipes WorldSettings on next launch unless preset == Custom.
            var anyCustom = values.Keys.Any(k =>
                FloatTagNames.ContainsKey(k) || BoolTagNames.ContainsKey(k) || TagTagNames.ContainsKey(k));

            if (values.TryGetValue("WorldPresetType", out var preset))
            {
                world["WorldPresetType"] = preset;
                // Leave vendor/unknown settings intact; presets are applied by the game updater.
                if (!preset.Equals("Custom", StringComparison.OrdinalIgnoreCase))
                    return await WriteJsonAtomicAsync(path, root, ct);
            }
            else if (anyCustom)
            {
                // User is tweaking individual rules without explicitly choosing Custom — set it for them.
                world["WorldPresetType"] = "Custom";
            }

            // Ensure WorldSettings exists with its three child objects
            if (world["WorldSettings"] is not JsonObject settings)
            {
                settings = new JsonObject
                {
                    ["BoolParameters"]  = new JsonObject(),
                    ["FloatParameters"] = new JsonObject(),
                    ["TagParameters"]   = new JsonObject(),
                };
                world["WorldSettings"] = settings;
            }
            var floats = settings["FloatParameters"] as JsonObject ?? new JsonObject();
            var bools  = settings["BoolParameters"]  as JsonObject ?? new JsonObject();
            var tags   = settings["TagParameters"]   as JsonObject ?? new JsonObject();
            if (settings["FloatParameters"] is not JsonObject) settings["FloatParameters"] = floats;
            if (settings["BoolParameters"] is not JsonObject) settings["BoolParameters"] = bools;
            if (settings["TagParameters"] is not JsonObject) settings["TagParameters"] = tags;

            foreach (var (k, v) in values)
            {
                if (FloatTagNames.TryGetValue(k, out var ftag) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))
                    floats[ExistingTagKey(floats, ftag)] = JsonValue.Create(d);
                else if (BoolTagNames.TryGetValue(k, out var btag))
                    bools[ExistingTagKey(bools, btag)] = JsonValue.Create(v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1");
                else if (TagTagNames.TryGetValue(k, out var ttag))
                    tags[ExistingTagKey(tags, ttag)] = new JsonObject { ["TagName"] = $"{ttag}.{v}" };
            }

            return await WriteJsonAtomicAsync(path, root, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Write to {Path} failed", path);
            return false;
        }
    }

    // ---------- shared helpers ----------

    private static async Task<bool> WriteJsonAtomicAsync(string path, JsonObject root, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new StreamWriter(stream))
                await writer.WriteAsync(json.AsMemory(), ct);
            File.Replace(tmp, path, destinationBackupFileName: null);
            return true;
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    public static bool IsWorldSetting(string key) => WorldTopLevelKeys.Contains(key) || FloatTagNames.ContainsKey(key) ||
        BoolTagNames.ContainsKey(key) || TagTagNames.ContainsKey(key);
    public static NetworkPort[] NetworkPorts(JsonObject section)
    {
        if (!bool.TryParse(section["UseDirectConnection"]?.ToString(), out var direct) || !direct) return [];
        if (!int.TryParse(section["DirectConnectionServerPort"]?.ToString(), out var port) || port is < 1 or > 65535)
            throw new ArgumentException("Direct connection port must be between 1 and 65535.");
        return [new("Direct connection", NetworkProtocol.Tcp, port), new("Direct connection", NetworkProtocol.Udp, port)];
    }
    public static NetworkPort[] PreviewNetwork(ServerDef def, Dictionary<string,string> values)
    {
        var section = ReadServerSection(def);
        foreach (var key in new[] { "UseDirectConnection", "DirectConnectionServerPort" })
            if (values.TryGetValue(key, out var value)) section[key] = ParseTypedServer(key, value);
        return NetworkPorts(section);
    }
    private static readonly HashSet<string> ToggleServerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "IsPasswordProtected", "UseDirectConnection", "AutoLoadLatestBackupIfHasBroken", "CanLaunchMultipleServerInstances"
    };
    public static void ValidateValues(Dictionary<string,string> server, Dictionary<string,string> world)
    {
        foreach (var (key,value) in server.Concat(world))
        {
            var field = ConfigSchemas.Windrose.AllFields.FirstOrDefault(f => f.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (field is null || value.Length > 512 || value.Any(char.IsControl))
                throw new ArgumentException("Invalid Windrose setting: " + key);
            if (field.Type == ConfigFieldType.Toggle && !bool.TryParse(value, out _))
                throw new ArgumentException("Invalid boolean: " + key);
            if (field.Type is ConfigFieldType.Integer or ConfigFieldType.Decimal)
            {
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                    !double.IsFinite(number) || (field.Min.HasValue && number < field.Min.Value) ||
                    (field.Max.HasValue && number > field.Max.Value) ||
                    (field.Type == ConfigFieldType.Integer && !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                    throw new ArgumentException("Invalid numeric value: " + key);
            }
            if (field.Type == ConfigFieldType.Choice && field.Choices?.Contains(value, StringComparer.Ordinal) != true)
                throw new ArgumentException("Invalid choice: " + key);
            if (key.Equals("InviteCode", StringComparison.OrdinalIgnoreCase) && (value.Length < 6 || !value.All(char.IsAsciiLetterOrDigit)))
                throw new ArgumentException("Invite code must contain at least six ASCII letters or numbers.");
            if ((key is "P2pProxyAddress" or "DirectConnectionProxyAddress") && value.Length != 0 && !System.Net.IPAddress.TryParse(value, out _))
                throw new ArgumentException("Invalid bind IP: " + key);
        }
    }

    private static JsonNode? ParseTypedServer(string key, string raw)
    {
        if (key is "MaxPlayerCount" or "DirectConnectionServerPort")
            return JsonValue.Create(int.Parse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture));
        if (ToggleServerKeys.Contains(key)) return JsonValue.Create(bool.Parse(raw));
        return JsonValue.Create(raw);
    }
}
