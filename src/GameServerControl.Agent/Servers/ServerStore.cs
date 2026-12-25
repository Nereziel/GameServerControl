using System.Text.Json;
using System.Text.Json.Serialization;
using GameServerControl.Agent.Networking;
using GameServerControl.Agent.Notifications;
using GameServerControl.Agent.Security;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Servers;

public sealed class ServerStore
{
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
    private readonly PermanentDeletionJournal _deletionJournal;
    private readonly ServerDiagnostics? _diagnostics;
    private readonly Dictionary<string, InstallationReservation> _installations = new(StringComparer.OrdinalIgnoreCase);

    public ServerStore(IConfiguration cfg, IHostEnvironment env, ServerRegistry registry, ILogger<ServerStore> logger,
        ServerDiagnostics? diagnostics = null)
    {
        _registry = registry;
        _lock = registry.PersistenceGate;
        _logger = logger;
        _diagnostics = diagnostics;
        var configured = cfg["Agent:ServersJsonPath"] ?? "servers.json";
        _path = Path.IsPathRooted(configured) ? configured : Path.Combine(env.ContentRootPath, configured);
        var dataDir = cfg["Agent:DataDir"] ?? env.ContentRootPath;
        _protector = new SecretProtector(dataDir);
        _deletionJournal = new PermanentDeletionJournal(Path.Combine(dataDir, "pending-deletions"));
        try { SecretFilePermissions.RestrictExisting(_path); }
        catch (Exception ex) { _logger.LogWarning(ex, "Could not restrict server state permissions for {Path}", _path); }
    }

    public ServerDef Add(ServerDef def) => AddCore(def, null);

    private ServerDef AddCore(ServerDef def, InstallationReservation? reservation)
    {
        var normalized = Normalize(def);
        Validate(normalized);
        lock (_lock)
        {
            var list = LoadAll();
            if (list.Any(s => string.Equals(s.Id, normalized.Id, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Server with id '{normalized.Id}' already exists.");
            ValidateReservationConflict(normalized, reservation);
            ValidatePortConflicts(normalized, list, excludeId: null);
            // A new server must never inherit an old deletion intent for the same ID.
            _deletionJournal.Clear(normalized.Id);
            // Do not publish a new identity until any previous on-disk history is gone.
            _diagnostics?.Remove(normalized.Id);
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
            var idx = list.FindIndex(s => ServerIds.Equals(s.Id, id));
            if (idx < 0) throw new KeyNotFoundException(id);
            var current = list[idx];
            var normalized = Normalize(def with
            {
                Id = current.Id,
                BackupRetention = current.BackupRetention,
                AutoUpdateOnStart = current.AutoUpdateOnStart,
                AutoUpdateOnRestart = current.AutoUpdateOnRestart,
                DiscordWebhookUrl = preserveNotifications ? current.DiscordWebhookUrl : def.DiscordWebhookUrl,
                DiscordAlertsOnly = preserveNotifications ? current.DiscordAlertsOnly : def.DiscordAlertsOnly
            });
            Validate(preserveNotifications ? normalized with { DiscordWebhookUrl = null } : normalized);
            ValidateReservationConflict(normalized, null);
            ValidatePortConflicts(normalized, list, id);
            // Editing a name or path must not silently erase the evidence of
            // a possibly interrupted destructive operation. Only explicit
            // unregister/completed deletion resolves this identity's receipt.
            list[idx] = normalized;
            SaveAll(list);
            if (!_registry.Reload()) throw new IOException("Server definitions were saved but could not be reloaded. Check the Agent log.");
            return normalized;
        }
    }

    public ServerDef SetZomboidRuntime(string id, string[] args, NetworkPort[] ports)
    {
        lock (_lock)
        {
            var list = LoadAll();
            var index = list.FindIndex(s => ServerIds.Equals(s.Id, id));
            if (index < 0) throw new KeyNotFoundException(id);
            if (!ZomboidLayout.Supports(list[index])) throw new ArgumentException("Not a local Project Zomboid server.");
            var updated = list[index] with { StartArgs = args, NetworkPorts = ports };
            Validate(updated);
            ValidateReservationConflict(updated, null);
            ValidatePortConflicts(updated, list, id);
            list[index] = updated;
            SaveAll(list);
            if (!_registry.Reload()) throw new IOException("Could not reload server settings.");
            return updated;
        }
    }

    // A settings edit must read the *latest persisted* definition under the
    // same lock used by full server edits. Never write a stale Registry.Get()
    // snapshot back to disk merely to change the backup retention field.
    public ServerDef SetWindrosePorts(string id, NetworkPort[] ports)
    {
        lock (_lock)
        {
            var list = LoadAll();
            var idx = list.FindIndex(s => ServerIds.Equals(s.Id, id));
            if (idx < 0) throw new KeyNotFoundException(id);
            if (!WindroseLayout.Supports(list[idx])) throw new ArgumentException("Not a Windrose server.");
            var updated = list[idx] with { NetworkPorts = ports };
            Validate(updated);
            ValidatePortConflicts(updated, list, id);
            if ((list[idx].NetworkPorts ?? Array.Empty<NetworkPort>()).SequenceEqual(ports)) return list[idx];
            list[idx] = updated;
            SaveAll(list);
            if (!_registry.Reload()) throw new IOException("Could not reload Windrose network reservations.");
            return updated;
        }
    }

    public ServerDef SetBackupRetention(string id, int retention)
    {
        if (retention is < 1 or > 200)
            throw new ArgumentException("Backup retention must be between 1 and 200.", nameof(retention));
        lock (_lock)
        {
            var list = LoadAll();
            var idx = list.FindIndex(s => ServerIds.Equals(s.Id, id));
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
            var index = list.FindIndex(s => ServerIds.Equals(s.Id, id));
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
            var index = list.FindIndex(s => ServerIds.Equals(s.Id, id));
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

    /// <summary>A queued/running install owns its ID, directory and ports until it terminates.</summary>
    public sealed class InstallationReservation : IDisposable
    {
        private readonly ServerStore _owner;
        internal ServerDef Definition { get; }
        internal InstallationReservation(ServerStore owner, ServerDef definition)
        {
            _owner = owner;
            Definition = definition;
        }

        public ServerDef Register(ServerDef def) => _owner.AddCore(def, this);

        public void Dispose()
        {
            lock (_owner._lock)
            {
                if (_owner._installations.TryGetValue(Definition.Id, out var current) && ReferenceEquals(current, this))
                    _owner._installations.Remove(Definition.Id);
            }
        }
    }

    public InstallationReservation ReserveInstallation(ServerDef def, string installPath)
    {
        var normalized = Normalize(def);
        lock (_lock)
        {
            ValidateNewInstallation(normalized, installPath);
            var reservation = new InstallationReservation(this, normalized);
            _installations.Add(normalized.Id, reservation);
            return reservation;
        }
    }

    private static bool SameFolder(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), comparison);
    }

    private static bool FoldersOverlap(string left, string right) =>
        SameFolder(left, right) || PathContainment.IsWithinRoot(left, right) || PathContainment.IsWithinRoot(right, left);

    // All callers hold the same persistence gate as Add, Update and reload.
    private void ValidateReservationConflict(ServerDef candidate, InstallationReservation? own)
    {
        if (own is not null &&
            (!_installations.TryGetValue(own.Definition.Id, out var current) || !ReferenceEquals(current, own) ||
             !string.Equals(candidate.Id, own.Definition.Id, StringComparison.OrdinalIgnoreCase) ||
             candidate.HostingMode != HostingMode.BareMetal ||
             !SameFolder(candidate.GuestWorkingDir, own.Definition.GuestWorkingDir)))
            throw new InvalidOperationException("Installation reservation is missing or does not match the server definition.");

        foreach (var pending in _installations.Values)
        {
            if (ReferenceEquals(pending, own)) continue;
            var other = pending.Definition;
            if (string.Equals(other.Id, candidate.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A queued or running installation already owns this server ID.");
            if (candidate.HostingMode != HostingMode.BareMetal) continue;
            if (!string.IsNullOrWhiteSpace(candidate.GuestWorkingDir) &&
                FoldersOverlap(candidate.GuestWorkingDir, other.GuestWorkingDir))
                throw new InvalidOperationException("The server folder overlaps a queued or running installation.");
            try { ValidatePortConflicts(candidate, new[] { other }, null); }
            catch (ArgumentException ex) { throw new InvalidOperationException("Installation has reserved these network ports: " + ex.Message, ex); }
        }
    }

    public void ValidateNewInstallation(ServerDef def, string installPath, InstallationReservation? reservation = null)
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
            ValidateReservationConflict(normalized, reservation);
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

    public PermanentDeletionIntent? PendingPermanentDeletion(string id)
    {
        lock (_lock) return _deletionJournal.Read(id);
    }

    /// <summary>
    /// Hold the persistence boundary during the final checks, receipt, file deletion
    /// and registry removal. Never call this until the lifecycle gate is held and
    /// the server is stopped and Runner/schedule/Relay cleanup is staged.
    /// </summary>
    public bool CommitPermanentDeletion(ServerDef expected, string root, bool backupCreated,
        bool recoverMetadataOnly, Action verify, Action removeFiles)
    {
        lock (_lock)
        {
            var list = LoadAll();
            var current = list.FirstOrDefault(x => ServerIds.Equals(x.Id, expected.Id));
            var intent = PermanentDeletionIntent.Create(expected, root, backupCreated);
            if (current is null || !intent.Matches(current, current.GuestWorkingDir))
                throw new InvalidOperationException("Server definition changed before permanent deletion.");

            ValidateReservationConflict(current, null);
            foreach (var other in list.Where(x => x.HostingMode == HostingMode.BareMetal &&
                !string.Equals(x.Id, current.Id, StringComparison.OrdinalIgnoreCase)))
            {
                if (!string.IsNullOrWhiteSpace(other.GuestWorkingDir) && FoldersOverlap(root, other.GuestWorkingDir))
                    throw new InvalidOperationException("Server folder overlaps another registered server.");
            }

            // Includes final path, ancestor and reparse-point checks under the same
            // lock used by Add, Update and installation reservations.
            var recorded = _deletionJournal.Read(expected.Id);
            if (!recoverMetadataOnly && recorded is not null)
                throw new InvalidOperationException("An unresolved permanent deletion exists. Refusing another recursive deletion.");
            verify();
            if (recoverMetadataOnly)
            {
                if (recorded is null || !recorded.Matches(current, root) ||
                    recorded.BackupCreated != backupCreated || !PermanentDeletionJournal.ConfirmedMissing(root))
                    throw new InvalidOperationException("Previous deletion cannot be safely resumed.");
                // Recovery NEVER invokes removeFiles, even if a stale caller supplies it.
            }
            else
            {
                // Receipt must exist before the first irreversible filesystem mutation.
                _deletionJournal.Write(intent);
                removeFiles();
                if (!PermanentDeletionJournal.ConfirmedMissing(root))
                    throw new IOException("The server directory is still present after deletion.");
            }

            return Delete(current.Id);
        }
    }

    public bool Delete(string id)
    {
        ServerDef? removedDef = null;
        lock (_lock)
        {
            var list = LoadAll();
            removedDef = list.FirstOrDefault(s => ServerIds.Equals(s.Id, id));
            if (removedDef is null) return false;
            list.Remove(removedDef);
            SaveAll(list);
            if (!_registry.Reload()) throw new IOException("Server definitions were saved but could not be reloaded. Check the Agent log.");
            try { _diagnostics?.Remove(removedDef.Id); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not clear diagnostics for removed server {Id}", removedDef.Id); }
            try { _deletionJournal.Clear(removedDef.Id); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not clear completed deletion receipt for {Id}", removedDef.Id); }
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
        if (!ServerIds.IsValid(def.Id))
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
        var stored = doc?.Servers ?? Array.Empty<ServerDef>();
        ServerIds.ValidateRegistry(stored);
        return stored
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
