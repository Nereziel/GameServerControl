using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GameServerControl.Agent.Networking;
using GameServerControl.Agent.Notifications;
using GameServerControl.Agent.Security;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Servers;

public sealed class ServerStore
{
    private static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9-]{0,63}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _path;
    private readonly ServerRegistry _registry;
    private readonly ILogger<ServerStore> _logger;
    private readonly SecretProtector _protector;
    private readonly object _lock;

    public ServerStore(IConfiguration cfg, IHostEnvironment env, ServerRegistry registry, ILogger<ServerStore> logger)
    {
        _registry = registry;
        _lock = registry.PersistenceGate;
        _logger = logger;
        var configured = cfg["Agent:ServersJsonPath"] ?? "servers.json";
        _path = Path.IsPathRooted(configured) ? configured : Path.Combine(env.ContentRootPath, configured);
        var dataDir = cfg["Agent:DataDir"] ?? env.ContentRootPath;
        _protector = new SecretProtector(dataDir);
        try { SecretFilePermissions.RestrictExisting(_path); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not restrict server state permissions for {Path}", _path); }
    }

    public ServerDef Add(ServerDef def)
    {
        var normalized = Normalize(def);
        Validate(normalized);
        lock (_lock)
        {
            var list = LoadAll();
            if (list.Any(s => string.Equals(s.Id, normalized.Id, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Server with id '{normalized.Id}' already exists.");
            ValidatePortConflicts(normalized, list, excludeId: null);
            list.Add(normalized);
            SaveAll(list);
            if (!_registry.Reload()) throw new IOException("Server definitions were saved but could not be reloaded. Check the Agent log.");
        }
        return normalized;
    }

    public ServerDef Update(string id, ServerDef def, bool preserveNotifications = false)
    {
        // This is the general server-definition editor. Dedicated settings are
        // intentionally changed through narrow endpoints and must not be reset
        // by a stale edit form which was opened before those settings changed.
        lock (_lock)
        {
            var list = LoadAll();
            var idx = list.FindIndex(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) throw new KeyNotFoundException(id);
            var current = list[idx];
            var normalized = Normalize(def with
            {
                Id = id,
                BackupRetention = current.BackupRetention,
                AutoUpdateOnStart = current.AutoUpdateOnStart,
                AutoUpdateOnRestart = current.AutoUpdateOnRestart,
                DiscordWebhookUrl = preserveNotifications ? current.DiscordWebhookUrl : def.DiscordWebhookUrl,
                DiscordAlertsOnly = preserveNotifications ? current.DiscordAlertsOnly : def.DiscordAlertsOnly
            });
            Validate(preserveNotifications ? normalized with { DiscordWebhookUrl = null } : normalized);
            ValidatePortConflicts(normalized, list, id);
            list[idx] = normalized;
            SaveAll(list);
            if (!_registry.Reload()) throw new IOException("Server definitions were saved but could not be reloaded. Check the Agent log.");
            return normalized;
        }
    }

    // A settings edit must read the *latest persisted* definition under the
    // same lock used by full server edits. Never write a stale Registry.Get()
    // snapshot back to disk merely to change the backup retention field.
    public ServerDef SetBackupRetention(string id, int retention)
    {
        if (retention is < 1 or > 200)
            throw new ArgumentException("Backup retention must be between 1 and 200.", nameof(retention));
        lock (_lock)
        {
            var list = LoadAll();
            var idx = list.FindIndex(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) throw new KeyNotFoundException(id);
            var updated = list[idx] with { BackupRetention = retention };
            list[idx] = updated;
            SaveAll(list);
            if (!_registry.Reload()) throw new IOException("Server definitions were saved but could not be reloaded. Check the Agent log.");
            return updated;
        }
    }

    // Narrow update: does not round-trip credentials or reject unrelated legacy
    // fields such as an older webhook URL while changing two harmless flags.
    public ServerDef SetAutoUpdatePreferences(string id, bool onStart, bool onRestart)
    {
        lock (_lock)
        {
            var list = LoadAll();
            var index = list.FindIndex(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (index < 0) throw new KeyNotFoundException(id);
            var def = list[index];
            if ((onStart || onRestart) &&
                (def.HostingMode != HostingMode.BareMetal || string.IsNullOrWhiteSpace(def.SteamAppId)))
                throw new ArgumentException("Automatic updates require a BareMetal server with a Steam App ID.");
            var updated = def with { AutoUpdateOnStart = onStart, AutoUpdateOnRestart = onRestart };
            list[index] = updated;
            SaveAll(list);
            if (!_registry.Reload()) throw new IOException("Server definitions were saved but could not be reloaded. Check the Agent log.");
            return updated;
        }
    }

    public ServerDef SetNotifications(string id, string? webhook, bool? alertsOnly, bool disable)
    {
        lock (_lock)
        {
            var list = LoadAll();
            var index = list.FindIndex(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (index < 0) throw new KeyNotFoundException(id);
            var current = list[index];
            var url = disable ? null : string.IsNullOrWhiteSpace(webhook) ? current.DiscordWebhookUrl : webhook.Trim();
            if (!string.IsNullOrWhiteSpace(url) && !DiscordNotifier.IsValidWebhookUrl(url))
                throw new ArgumentException("Only valid Discord HTTPS webhook URLs are allowed.");
            var updated = current with { DiscordWebhookUrl = url, DiscordAlertsOnly = alertsOnly ?? current.DiscordAlertsOnly };
            list[index] = updated;
            SaveAll(list);
            if (!_registry.Reload()) throw new IOException("Server definitions were saved but could not be reloaded. Check the Agent log.");
            return updated;
        }
    }

    public void ValidateNewInstallation(ServerDef def, string installPath)
    {
        var normalized = Normalize(def);
        Validate(normalized);
        if (normalized.HostingMode != HostingMode.BareMetal ||
            !Path.IsPathFullyQualified(installPath) ||
            !Path.IsPathFullyQualified(normalized.GuestWorkingDir))
            throw new ArgumentException("Installations require an absolute local server folder.");
        var root = Path.GetFullPath(installPath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalized.GuestWorkingDir)), comparison) ||
            string.Equals(root, Path.GetPathRoot(root), comparison))
            throw new ArgumentException("Installation path must match the server working directory and cannot be a filesystem root.");
        lock (_lock)
        {
            var list = LoadAll();
            if (list.Any(other => string.Equals(other.Id, normalized.Id, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("A server with this ID is already registered.");
            ValidatePortConflicts(normalized, list, null);
            foreach (var other in list.Where(other => other.HostingMode == HostingMode.BareMetal))
            {
                if (!Path.IsPathFullyQualified(other.GuestWorkingDir)) continue;
                var otherRoot = Path.GetFullPath(other.GuestWorkingDir);
                if (string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(otherRoot), comparison) ||
                    PathContainment.IsWithinRoot(root, otherRoot) || PathContainment.IsWithinRoot(otherRoot, root))
                    throw new InvalidOperationException("Installation folder overlaps another registered server.");
            }
        }
    }

    public bool Delete(string id)
    {
        ServerDef? removedDef = null;
        lock (_lock)
        {
            var list = LoadAll();
            removedDef = list.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (removedDef is null) return false;
            list.Remove(removedDef);
            SaveAll(list);
            if (!_registry.Reload()) throw new IOException("Server definitions were saved but could not be reloaded. Check the Agent log.");
        }

        if (!WindowsFirewall.RemoveProgramRules(id, out var firewallError))
            _logger.LogWarning("Could not remove Windows Firewall rules for {Id}: {Error}", id, firewallError);
        return true;
    }

    private static ServerDef Normalize(ServerDef def)
    {
        def = CuratedNetwork.Normalize(def);
        if (def.NetworkPorts is not null) return def;
        var defaults = GameProfiles.FindFor(def)?.DefaultPorts;
        return def with { NetworkPorts = defaults?.ToArray() ?? Array.Empty<NetworkPort>() };
    }

    private static void Validate(ServerDef def)
    {
        if (string.IsNullOrWhiteSpace(def.Id) || !IdPattern.IsMatch(def.Id))
            throw new ArgumentException("Id must be lowercase letters, digits, and hyphens (e.g. 'valheim-2').");
        if (string.IsNullOrWhiteSpace(def.Name))
            throw new ArgumentException("Name is required.");
        if (!string.IsNullOrWhiteSpace(def.DiscordWebhookUrl) && !DiscordNotifier.IsValidWebhookUrl(def.DiscordWebhookUrl))
            throw new ArgumentException("Discord webhook must be an HTTPS discord.com/api/webhooks URL.");

        var profile = GameProfiles.FindFor(def);
        if (def.HostingMode == HostingMode.Vm && profile is not null && !profile.Capabilities.HyperV)
            throw new ArgumentException($"{profile.Label} is supported only in BareMetal hosting mode.");
        if (def.HostingMode == HostingMode.Vm && string.IsNullOrWhiteSpace(def.VmName))
            throw new ArgumentException("VmName is required when HostingMode is Vm.");
        if (string.IsNullOrWhiteSpace(def.GuestExePath))
            throw new ArgumentException("GuestExePath is required.");
        if ((def.AutoUpdateOnStart || def.AutoUpdateOnRestart) &&
            (def.HostingMode != HostingMode.BareMetal || string.IsNullOrWhiteSpace(def.SteamAppId)))
            throw new ArgumentException(
                "Automatic updates require a BareMetal server with a Steam App ID.");

        var ports = EffectivePorts(def);
        for (var i = 0; i < ports.Length; i++)
        {
            ValidatePort(ports[i]);
            if (def.HostingMode == HostingMode.BareMetal &&
                profile?.Key is "valheim" or "dragonwilds" && ports[i].Port < 1024)
            {
                throw new ArgumentException(
                    $"{profile.Label} ports must be 1024 or higher. The Linux Agent runs as an unprivileged service user and cannot bind privileged ports by default.");
            }
            for (var j = i + 1; j < ports.Length; j++)
            {
                if (ports[i].Protocol == ports[j].Protocol && Overlaps(ports[i], ports[j]))
                    throw new ArgumentException($"Network settings contain overlapping {ports[i].Protocol.ToString().ToUpperInvariant()} ports: {Describe(ports[i])} and {Describe(ports[j])}.");
            }
        }
    }

    private static void ValidatePortConflicts(ServerDef candidate, IEnumerable<ServerDef> all, string? excludeId)
    {
        if (candidate.HostingMode != HostingMode.BareMetal) return;
        var candidatePorts = EffectivePorts(candidate);
        if (candidatePorts.Length == 0) return;

        foreach (var other in all)
        {
            if (!string.IsNullOrWhiteSpace(excludeId) && string.Equals(other.Id, excludeId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (other.HostingMode != HostingMode.BareMetal) continue;

            foreach (var ours in candidatePorts)
            foreach (var theirs in EffectivePorts(other))
            {
                if (ours.Protocol != theirs.Protocol || !Overlaps(ours, theirs)) continue;
                throw new ArgumentException(
                    $"Port conflict with server '{other.Name}': {Describe(ours)} overlaps {Describe(theirs)}. " +
                    "Change one server's Network ports before running both on this machine.");
            }
        }
    }

    private static NetworkPort[] EffectivePorts(ServerDef def)
        => def.NetworkPorts ?? GameProfiles.FindFor(def)?.DefaultPorts ?? Array.Empty<NetworkPort>();

    private static void ValidatePort(NetworkPort p)
    {
        var end = p.EndPort ?? p.Port;
        if (p.Port is < 1 or > 65535 || end is < 1 or > 65535)
            throw new ArgumentException($"Invalid network port range '{Describe(p)}'. Ports must be between 1 and 65535.");
        if (end < p.Port)
            throw new ArgumentException($"Invalid network port range '{Describe(p)}'. End port must be greater than or equal to the start port.");
    }

    private static bool Overlaps(NetworkPort a, NetworkPort b)
    {
        var aEnd = a.EndPort ?? a.Port;
        var bEnd = b.EndPort ?? b.Port;
        return a.Port <= bEnd && b.Port <= aEnd;
    }

    private static string Describe(NetworkPort p)
    {
        var end = p.EndPort ?? p.Port;
        var range = end == p.Port ? p.Port.ToString() : $"{p.Port}-{end}";
        return $"{p.Protocol.ToString().ToUpperInvariant()} {range} ({p.Name})";
    }

    private List<ServerDef> LoadAll()
    {
        if (!File.Exists(_path)) return new List<ServerDef>();
        var json = File.ReadAllText(_path);
        var doc = JsonSerializer.Deserialize<ServersFile>(json, JsonOpts);
        return (doc?.Servers ?? Array.Empty<ServerDef>())
            .Select(s => Normalize(ServerSecretStorage.UnprotectFromStorage(s, _protector)))
            .ToList();
    }

    private void SaveAll(List<ServerDef> list)
    {
        var stored = list.Select(s => ServerSecretStorage.ProtectForStorage(s, _protector)).ToArray();
        var doc = new ServersFile { Servers = stored };
        var json = JsonSerializer.Serialize(doc, JsonOpts);
        SecretFilePermissions.WriteAllTextAtomic(_path, json, _path + ".bak");
    }

    private sealed class ServersFile
    {
        public ServerDef[]? Servers { get; set; }
    }
}
