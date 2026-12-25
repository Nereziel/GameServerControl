using GameServerControl.Agent.Hyperv;
using GameServerControl.Agent.Servers;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Config;

/// <summary>Orchestrates stopped-only world changes. Caller owns the lifecycle gate.</summary>
public sealed class WindroseManagement(
    WindroseConfig config, BackupService backups, ServerStore store,
    LocalProcessService local, IWindowsRunnerServiceManager runners)
{
    public async Task EnsureStoppedAsync(ServerDef def, CancellationToken ct)
    {
        if (!WindroseLayout.Supports(def) || def.HostingMode != HostingMode.BareMetal)
            throw new ArgumentException("Windrose management requires a local Windrose server.");
        var (ok, pid) = await local.ObserveProcessAsync(def, ct);
        if (!ok || pid is not null) throw new InvalidOperationException("Stop Windrose and verify it is stopped before changing its world or configuration.");
    }

    private async Task SafetyAsync(ServerDef def, CancellationToken ct)
    {
        var result = await backups.CreatePreUpdateAsync(def.Id, ct, "Before Windrose world/config change");
        if (!result.Success) throw new InvalidOperationException("Windrose safety backup failed: " + result.Message);
    }

    public static string PendingMarker(ServerDef def, string description)
    {
        if (!WindroseLayout.IsWorldDescription(def.GuestWorkingDir, description))
            throw new InvalidOperationException("Unsafe world description.");
        var id = Path.GetFileName(Path.GetDirectoryName(description)!);
        return Path.Combine(WindroseLayout.Saved(def.GuestWorkingDir), ".gsc-windrose-pending-" + id);
    }
    private static void MarkPending(ServerDef def, string description)
    {
        var marker = PendingMarker(def, description);
        if (File.Exists(marker))
        {
            if (!WindroseLayout.IsSafeExisting(def.GuestWorkingDir, marker)) throw new InvalidOperationException("Unsafe world updater marker.");
            return;
        }
        using var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }
    private async Task ApplyAsync(ServerDef def, string path, CancellationToken ct)
    {
        var result = await runners.ApplyWindroseWorldAsync(def, Path.GetRelativePath(def.GuestWorkingDir, path), ct);
        if (!result.Ok) throw new InvalidOperationException((result.Error ?? "World updater failed.") + " A safety backup was retained; retry Save or restore the backup before restarting.");
        File.Delete(PendingMarker(def, path));
    }

    public async Task SaveAsync(ServerDef def, Dictionary<string,string> values, CancellationToken ct)
    {
        await EnsureStoppedAsync(def, ct);
        var current = await config.ReadAsync(def, ct);
        var changes = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            var field = ConfigSchemas.Windrose.AllFields.FirstOrDefault(f => f.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (field is null || field.ReadOnly) continue;
            if (current.TryGetValue(field.Key, out var old) && (field.Type == ConfigFieldType.Toggle
                ? string.Equals(old, value, StringComparison.OrdinalIgnoreCase) : old == value)) continue;
            if (!current.ContainsKey(field.Key) && field.Default == value) continue;
            changes[field.Key] = value;
        }
        var worldChanges = changes.Where(x => WindroseConfig.IsWorldSetting(x.Key)).ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        var serverChanges = changes.Where(x => !WindroseConfig.IsWorldSetting(x.Key)).ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        WindroseConfig.ValidateValues(serverChanges, worldChanges);
        var path = File.Exists(WindroseConfig.ServerDescPath(def)) ? WindroseConfig.FindWorldDescPath(def) : null;
        var pending = path is not null && File.Exists(PendingMarker(def, path));
        if (changes.Count == 0 && !pending) return;
        if (worldChanges.Count > 0 && path is null) throw new InvalidOperationException("Start Windrose once to create an active world.");
        if ((worldChanges.Count > 0 || pending) && !OperatingSystem.IsWindows()) throw new InvalidOperationException("The native world updater requires Windows.");
        var ports = WindroseConfig.PreviewNetwork(def, serverChanges);
        if (changes.Count > 0) await SafetyAsync(def, ct);
        await EnsureStoppedAsync(def, ct);
        var oldPorts = def.NetworkPorts ?? Array.Empty<NetworkPort>();
        store.SetWindrosePorts(def.Id, ports);
        try
        {
            if (serverChanges.Count > 0 && !await config.WriteAsync(def, serverChanges, ct))
                throw new InvalidOperationException("Could not save server settings. Verify password protection and other values.");
        }
        catch
        {
            store.SetWindrosePorts(def.Id, oldPorts);
            throw;
        }
        if (worldChanges.Count > 0 || pending)
        {
            MarkPending(def, path!);
            // The complete form includes a preset. Retain the selected preset if only
            // the name changes; individual multiplier changes select Custom explicitly.
            if (!worldChanges.ContainsKey("WorldPresetType") && worldChanges.Keys.Any(k => k != "WorldName") &&
                values.TryGetValue("WorldPresetType", out var selected))
                worldChanges["WorldPresetType"] = selected;
            if (worldChanges.Count > 0 && !await config.WriteAsync(def, worldChanges, ct))
                throw new InvalidOperationException("World settings could not be saved; safety backup retained.");
            await ApplyAsync(def, path!, ct);
        }
    }

    public async Task SelectAsync(ServerDef def, string id, CancellationToken ct)
    {
        await EnsureStoppedAsync(def, ct);
        var world = WindroseConfig.Worlds(def).FirstOrDefault(w => w.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("World not found.");
        if (world.Active) return;
        await SafetyAsync(def, ct);
        await EnsureStoppedAsync(def, ct);
        await WindroseConfig.SelectWorldAsync(def, id, ct);
    }

    public async Task RenameAsync(ServerDef def, string id, string name, CancellationToken ct)
    {
        await EnsureStoppedAsync(def, ct);
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("World name is required.");
        var world = WindroseConfig.Worlds(def).FirstOrDefault(w => w.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("World not found.");
        if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("The native world updater requires Windows.");
        await SafetyAsync(def, ct);
        await EnsureStoppedAsync(def, ct);
        MarkPending(def, world.DescriptionPath);
        if (!await config.WriteWorldAsync(def, id, new() { ["WorldName"] = name }, ct))
            throw new InvalidOperationException("World rename failed; safety backup retained.");
        await ApplyAsync(def, world.DescriptionPath, ct);
    }

    public async Task DeleteAsync(ServerDef def, string id, CancellationToken ct)
    {
        await EnsureStoppedAsync(def, ct);
        var world = WindroseConfig.Worlds(def).FirstOrDefault(w => w.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("World not found.");
        if (world.Active) throw new InvalidOperationException("Select another world before deleting the active world.");
        await SafetyAsync(def, ct);
        await EnsureStoppedAsync(def, ct);
        // Keep a reversible copy outside the engine's Worlds directory, preserving the original ID.
        var source = Path.GetDirectoryName(world.DescriptionPath)!;
        if (!WindroseLayout.IsSafeExisting(def.GuestWorkingDir, source)) throw new InvalidOperationException("Unsafe world path.");
        var target = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(source)!)!, "GscRemovedWorlds");
        if (Directory.Exists(target) && !WindroseLayout.IsSafeExisting(def.GuestWorkingDir, target))
            throw new InvalidOperationException("Unsafe removed-world directory.");
        Directory.CreateDirectory(target);
        Directory.Move(source, Path.Combine(target, world.Id + "-" + Guid.NewGuid().ToString("N")));
    }
    public sealed record ArchivedWorld(string Key, string Id, string Name, string Version,
        [property: System.Text.Json.Serialization.JsonIgnore] string DirectoryPath);

    public static IReadOnlyList<ArchivedWorld> ArchivedWorlds(ServerDef def)
    {
        var result = new List<ArchivedWorld>();
        foreach (var storage in new[] { "RocksDB_v2", "RocksDB" })
        {
            var rocks = Path.Combine(WindroseLayout.Profiles(def.GuestWorkingDir), storage);
            if (!Directory.Exists(rocks) || !WindroseLayout.IsSafeExisting(def.GuestWorkingDir, rocks)) continue;
            foreach (var ver in Directory.EnumerateDirectories(rocks))
            {
                var version = Path.GetFileName(ver);
                if (!Version.TryParse(version, out _)) continue;
                var archived = Path.Combine(ver, "GscRemovedWorlds");
                if (!Directory.Exists(archived) || !WindroseLayout.IsSafeExisting(def.GuestWorkingDir, archived)) continue;
                foreach (var dir in Directory.EnumerateDirectories(archived))
                {
                    var folder = Path.GetFileName(dir);
                    if (folder.Length != 65 || folder[32] != '-' || !WindroseLayout.IsWorldId(folder[..32]) ||
                        !WindroseLayout.IsWorldId(folder[33..])) continue;
                    var path = Path.Combine(dir, "WorldDescription.json");
                    if (!File.Exists(path) || !WindroseLayout.IsSafeExisting(def.GuestWorkingDir, path)) continue;
                    try
                    {
                        var world = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))?["WorldDescription"];
                        if (!string.Equals(world?["IslandId"]?.ToString(), folder[..32], StringComparison.OrdinalIgnoreCase)) continue;
                        result.Add(new(storage + "/" + version + "/" + folder, folder[..32],
                            world?["WorldName"]?.ToString() ?? folder[..32], version, dir));
                    }
                    catch (System.Text.Json.JsonException) { }
                }
            }
        }
        return result;
    }

    public async Task RestoreArchivedAsync(ServerDef def, string key, CancellationToken ct)
    {
        await EnsureStoppedAsync(def, ct);
        var world = ArchivedWorlds(def).FirstOrDefault(w => w.Key == key)
            ?? throw new ArgumentException("Archived world not found.");
        var worlds = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(world.DirectoryPath)!)!, "Worlds");
        if (!Directory.Exists(worlds) || !WindroseLayout.IsSafeExisting(def.GuestWorkingDir, worlds))
            throw new InvalidOperationException("Original world directory is missing or unsafe.");
        var target = Path.Combine(worlds, world.Id);
        if (Directory.Exists(target) || WindroseConfig.Worlds(def).Any(w => w.Id.Equals(world.Id, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("A world with this ID already exists. Recovery will not overwrite it.");
        await SafetyAsync(def, ct);
        await EnsureStoppedAsync(def, ct);
        Directory.Move(world.DirectoryPath, target);
    }

    public async Task ImportAsync(ServerDef def, Stream input, string version, CancellationToken ct)
    {
        await EnsureStoppedAsync(def, ct);
        if (!Version.TryParse(version, out _)) throw new ArgumentException("Select an installed world version.");
        var installed = WindroseConfig.Worlds(def).FirstOrDefault(w => w.Version == version)
            ?? throw new ArgumentException("Start a world first; import into an existing game version.");
        var worlds = Path.GetDirectoryName(Path.GetDirectoryName(installed.DescriptionPath)!)!;
        if (!WindroseLayout.IsSafeExisting(def.GuestWorkingDir, worlds)) throw new InvalidOperationException("Unsafe world directory.");
        using var zip = new System.IO.Compression.ZipArchive(input, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count is < 2 or > 20000) throw new InvalidDataException("Invalid world archive entry count.");
        var descriptions = zip.Entries.Where(e => e.Name == "WorldDescription.json").ToArray();
        if (descriptions.Length != 1 || descriptions[0].Length > 1024 * 1024) throw new InvalidDataException("ZIP must contain one WorldDescription.json.");
        string id;
        using (var stream = descriptions[0].Open())
        {
            var json = await System.Text.Json.Nodes.JsonNode.ParseAsync(stream, cancellationToken: ct);
            id = json?["WorldDescription"]?["IslandId"]?.ToString() ?? "";
        }
        if (!WindroseLayout.IsWorldId(id)) throw new InvalidDataException("Missing or invalid world ID.");
        var descriptionName = BackupSafety.NormalizeArchiveEntry(descriptions[0].FullName);
        if (descriptionName != "WorldDescription.json" && descriptionName != id + "/WorldDescription.json")
            throw new InvalidDataException("ZIP the contents of the world folder or the world ID folder itself.");
        var prefix = descriptionName == "WorldDescription.json" ? "" : id + "/";
        var target = Path.Combine(worlds, id);
        if (Directory.Exists(target) || WindroseConfig.Worlds(def).Any(w => w.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("A world with that ID already exists. Import will not overwrite it.");
        await SafetyAsync(def, ct);
        await EnsureStoppedAsync(def, ct);
        var stage = Path.Combine(worlds, ".gsc-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            long expanded = 0;
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var normalized = BackupSafety.NormalizeArchiveEntry(entry.FullName);
                if (prefix.Length > 0 && normalized == id && string.IsNullOrEmpty(entry.Name)) continue;
                if (!normalized.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("Unexpected world archive path.");
                var relative = normalized[prefix.Length..];
                if (relative.Split('/').Any(UnsafeSegment)) throw new InvalidDataException("Unsafe world archive filename.");
                var path = BackupSafety.ResolveUnderRoot(stage, relative);
                if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(path); continue; }
                if (!files.Add(relative)) throw new InvalidDataException("Duplicate archive entry.");
                expanded = checked(expanded + entry.Length);
                if (expanded > 2L * 1024 * 1024 * 1024) throw new InvalidDataException("World ZIP expands beyond 2 GiB.");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using var source = entry.Open();
                await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var buffer = new byte[81920];
                long written = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, ct)) != 0)
                {
                    written += count;
                    if (written > entry.Length) throw new InvalidDataException("World archive entry exceeded its declared length.");
                    await destination.WriteAsync(buffer.AsMemory(0, count), ct);
                }
                if (written != entry.Length) throw new InvalidDataException("Truncated world archive entry.");
            }
            if (files.Count < 2) throw new InvalidDataException("World database files are missing.");
            await EnsureStoppedAsync(def, ct);
            Directory.Move(stage, target);
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
    }
    private static bool UnsafeSegment(string segment)
    {
        if (segment.Contains(':') || segment.EndsWith('.') || segment.EndsWith(' ')) return true;
        var stem = segment.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '1' and <= '9');
    }
}
