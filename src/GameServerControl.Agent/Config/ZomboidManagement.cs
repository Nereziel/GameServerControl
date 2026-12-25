using GameServerControl.Agent.Hyperv;
using GameServerControl.Agent.Servers;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Config;

public sealed class ZomboidManagement(ZomboidConfig config, BackupService backups, ServerStore store, LocalProcessService local)
{
    public record World(string Name, bool Active, bool HasSave);
    public record Workshop(string[] WorkshopItems, string[] Mods, string Map);
    private static readonly string[] Suffixes = [".ini", "_SandboxVars.lua", "_spawnregions.lua", "_spawnpoints.lua"];
    public async Task EnsureStoppedAsync(ServerDef def, CancellationToken ct)
    {
        if (!ZomboidLayout.Supports(def)) throw new ArgumentException("Not a local Project Zomboid server.");
        var (ok, pid) = await local.ObserveProcessAsync(def, ct);
        if (!ok || pid is not null) throw new InvalidOperationException("Stop Project Zomboid before editing configuration, worlds or mods.");
    }
    private async Task SafetyAsync(ServerDef def, CancellationToken ct)
    {
        await EnsureStoppedAsync(def, ct);
        var backup = await backups.CreatePreUpdateAsync(def.Id, ct);
        if (!backup.Success) throw new InvalidOperationException("Safety backup failed: " + backup.Message);
        await EnsureStoppedAsync(def, ct);
    }
    public static NetworkPort[] Ports(Dictionary<string,string> values)
    {
        int Port(string key,int fallback)
        {
            if (!values.TryGetValue(key, out var raw)) return fallback;
            if (!int.TryParse(raw,out var port) || port is < 1 or > 65535) throw new ArgumentException("Invalid port: " + key);
            return port;
        }
        var game = Port("DefaultPort",16261); var direct = Port("UDPPort",16262);
        if (game == direct) throw new ArgumentException("Game and direct UDP ports must differ.");
        // RCON is deliberately not opened to the public by the firewall automation.
        return [new NetworkPort("Game", NetworkProtocol.Udp,game), new NetworkPort("Direct",NetworkProtocol.Udp,direct)];
    }
    public async Task SaveAsync(ServerDef def, Dictionary<string,string> values, CancellationToken ct)
    {
        await EnsureStoppedAsync(def,ct);
        var old = ZomboidConfig.ReadIni(def);
        var merged = new Dictionary<string,string>(old,StringComparer.OrdinalIgnoreCase);
        foreach (var (k,v) in values) if (merged.ContainsKey(k)) merged[k]=v;
        var ports = Ports(merged);
        var args = def.StartArgs;
        if (values.TryGetValue("GscMemoryMb",out var memory))
        {
            if (!int.TryParse(memory,out var mb) || mb is < 1024 or > 131072) throw new ArgumentException("Java memory must be 1024–131072 MiB.");
            args = ZomboidLayout.SetArg(args,"-gsc-memory-mb",memory);
        }
        await SafetyAsync(def,ct);
        store.SetZomboidRuntime(def.Id,args,ports);
        try { if (!await config.WriteAsync(def,values,ct)) throw new InvalidOperationException("Could not save Project Zomboid settings."); }
        catch { store.SetZomboidRuntime(def.Id,def.StartArgs,def.NetworkPorts ?? []); throw; }
    }
    public static IReadOnlyList<World> Worlds(ServerDef def)
    {
        var active=ZomboidLayout.Profile(def);
        var server=Path.Combine(ZomboidLayout.Data(def),"Server");
        ZomboidLayout.CheckPath(def.GuestWorkingDir,server);
        if (!Directory.Exists(server)) return [];
        return Directory.EnumerateFiles(server,"*.ini").Select(Path.GetFileNameWithoutExtension)
            .Where(ZomboidLayout.ValidName).Select(name => new World(name!,name!.Equals(active,StringComparison.OrdinalIgnoreCase),
                Directory.Exists(SavePath(def,name)))).OrderByDescending(w=>w.Active).ThenBy(w=>w.Name).ToArray();
    }
    private static string SavePath(ServerDef def,string name)
    {
        if (!ZomboidLayout.ValidName(name)) throw new ArgumentException("Invalid world name.");
        var path=Path.Combine(ZomboidLayout.Data(def),"Saves","Multiplayer",name);
        ZomboidLayout.CheckPath(def.GuestWorkingDir,path); return path;
    }
    private static string Database(ServerDef def,string name)
    {
        if (!ZomboidLayout.ValidName(name)) throw new ArgumentException("Invalid world name.");
        var path=Path.Combine(ZomboidLayout.Data(def),"db",name+".db");
        ZomboidLayout.CheckPath(def.GuestWorkingDir,path); return path;
    }
    private static bool Exists(string path) => File.Exists(path)||Directory.Exists(path);
    private static IEnumerable<string> WorldPaths(ServerDef def,string name)
    {
        foreach (var suffix in Suffixes) yield return ZomboidLayout.ConfigFile(def,name,suffix);
        yield return SavePath(def,name);
        var db=Database(def,name);
        foreach(var path in new[]{db,db+"-wal",db+"-shm",db+"-journal"})
        { ZomboidLayout.CheckPath(def.GuestWorkingDir,path); yield return path; }
    }
    private static World Find(ServerDef def,string name) => Worlds(def).FirstOrDefault(w=>w.Name.Equals(name,StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("World not found.");
    public async Task SelectAsync(ServerDef def,string name,CancellationToken ct)
    {
        var world=Find(def,name);
        await SafetyAsync(def,ct);
        var args=ZomboidLayout.SetArg(def.StartArgs,"-servername",world.Name);
        store.SetZomboidRuntime(def.Id,args,Ports(ZomboidConfig.ReadIni(def,world.Name)));
    }
    public async Task CreateAsync(ServerDef def,string name,CancellationToken ct)
    {
        if (!ZomboidLayout.ValidName(name)) throw new ArgumentException("Use 1–64 letters, digits, hyphens or underscores.");
        if (WorldPaths(def,name).Any(Exists)) throw new InvalidOperationException("World already exists.");
        var current=Find(def,ZomboidLayout.Profile(def));
        await SafetyAsync(def,ct);
        var copied=new List<string>();
        try
        {
            foreach(var suffix in Suffixes)
            {
                var from=ZomboidLayout.ConfigFile(def,current.Name,suffix);
                if (!File.Exists(from)) continue;
                var to=ZomboidLayout.ConfigFile(def,name,suffix);
                File.Copy(from,to,false); copied.Add(to);
                if(suffix=="_spawnregions.lua") RewriteSpawnReference(to,current.Name,name);
            }
        }
        catch { foreach(var path in copied) File.Delete(path); throw; }
    }
    public async Task ArchiveAsync(ServerDef def,string name,bool reset,CancellationToken ct)
    {
        var world=Find(def,name);
        if(world.Active && !reset) throw new InvalidOperationException("Select another world before archiving the active world.");
        await SafetyAsync(def,ct);
        var data=ZomboidLayout.Data(def);
        var paths=WorldPaths(def,world.Name).Where(x=>Exists(x) && (!reset || !x.StartsWith(Path.Combine(data,"Server")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))).ToArray();
        var archive=Path.Combine(data,"GscArchivedWorlds",world.Name+"-"+Guid.NewGuid().ToString("N"));
        ZomboidLayout.CheckPath(def.GuestWorkingDir,archive);
        var moved=new List<(string Source,string Target)>();
        try
        {
            foreach(var path in paths)
            {
                var target=Path.Combine(archive,Path.GetRelativePath(data,path));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if(Directory.Exists(path)) Directory.Move(path,target); else File.Move(path,target);
                moved.Add((path,target));
            }
        }
        catch
        {
            foreach(var (source,target) in moved.AsEnumerable().Reverse())
                if (Directory.Exists(target)) Directory.Move(target,source); else File.Move(target,source);
            throw;
        }
    }
    public record ArchivedWorld(string Key,string Name);
    public static IReadOnlyList<ArchivedWorld> Archived(ServerDef def)
    {
        var root=Path.Combine(ZomboidLayout.Data(def),"GscArchivedWorlds");
        ZomboidLayout.CheckPath(def.GuestWorkingDir,root);
        if(!Directory.Exists(root)) return [];
        return Directory.EnumerateDirectories(root).Select(path=>
        {
            ZomboidLayout.CheckPath(def.GuestWorkingDir,path);
            var key=Path.GetFileName(path);
            if(key.Length<34||key[^33]!='-'||!Guid.TryParseExact(key[^32..],"N",out _)) return null;
            var name=key[..^33];
            return ZomboidLayout.ValidName(name) && WorldPaths(def,name).Any(target=>Exists(Path.Combine(path,Path.GetRelativePath(ZomboidLayout.Data(def),target)))) ?new ArchivedWorld(key,name):null;
        }).OfType<ArchivedWorld>().ToArray();
    }
    public async Task RestoreArchivedAsync(ServerDef def,string key,CancellationToken ct)
    {
        var world=Archived(def).FirstOrDefault(w=>w.Key==key)??throw new ArgumentException("Archived world not found.");
        var data=ZomboidLayout.Data(def);
        var root=Path.Combine(data,"GscArchivedWorlds",world.Key);
        var pairs=WorldPaths(def,world.Name).Select(target=>(Source:Path.Combine(root,Path.GetRelativePath(data,target)),Target:target)).Where(p=>Exists(p.Source)).ToArray();
        if(pairs.Length==0||pairs.Any(p=>Exists(p.Target))) throw new InvalidOperationException("Recovery will not overwrite existing world files.");
        await SafetyAsync(def,ct);
        var moved=new List<(string Source,string Target)>();
        try
        {
            foreach(var pair in pairs)
            {
                ZomboidLayout.CheckPath(def.GuestWorkingDir,pair.Source);
                Directory.CreateDirectory(Path.GetDirectoryName(pair.Target)!);
                if(Directory.Exists(pair.Source)) Directory.Move(pair.Source,pair.Target); else File.Move(pair.Source,pair.Target);
                moved.Add(pair);
            }
        }
        catch
        {
            foreach(var (source,target) in moved.AsEnumerable().Reverse())
                if (Directory.Exists(target)) Directory.Move(target,source); else File.Move(target,source);
            throw;
        }
        // Empty archived folders are ignored by the list. Do not recursively delete unknown files.
    }

    private static void RewriteSpawnReference(string path,string oldName,string newName)
    {
        if(!File.Exists(path))return;
        var old=File.ReadAllText(path);
        var updated=old.Replace("\""+oldName+"_spawnpoints.lua\"","\""+newName+"_spawnpoints.lua\"",StringComparison.Ordinal)
            .Replace("'"+oldName+"_spawnpoints.lua'","'"+newName+"_spawnpoints.lua'",StringComparison.Ordinal);
        if(updated!=old) ZomboidConfig.AtomicWrite(path,updated);
    }
    public async Task RenameAsync(ServerDef def,string name,string newName,CancellationToken ct)
    {
        var world=Find(def,name);
        if (!ZomboidLayout.ValidName(newName)||WorldPaths(def,newName).Any(Exists)) throw new ArgumentException("Invalid or existing world name.");
        await SafetyAsync(def,ct);
        var pairs=WorldPaths(def,world.Name).Zip(WorldPaths(def,newName)).Where(p=>Exists(p.First)).ToArray();
        var moved=new List<(string Source,string Target)>();
        try
        {
            foreach(var (source,target) in pairs)
            {
                if (Directory.Exists(source)) Directory.Move(source,target); else File.Move(source,target);
                moved.Add((source,target));
            }
            RewriteSpawnReference(ZomboidLayout.ConfigFile(def,newName,"_spawnregions.lua"),world.Name,newName);
            if(world.Active) store.SetZomboidRuntime(def.Id,ZomboidLayout.SetArg(def.StartArgs,"-servername",newName),Ports(ZomboidConfig.ReadIni(def,newName)));
        }
        catch
        {
            foreach(var (source,target) in moved.AsEnumerable().Reverse())
                if (Directory.Exists(target)) Directory.Move(target,source); else File.Move(target,source);
            RewriteSpawnReference(ZomboidLayout.ConfigFile(def,world.Name,"_spawnregions.lua"),newName,world.Name);
            throw;
        }
    }

    public async Task ImportAsync(ServerDef def,Stream input,CancellationToken ct)
    {
        await EnsureStoppedAsync(def,ct);
        using var zip=new System.IO.Compression.ZipArchive(input,System.IO.Compression.ZipArchiveMode.Read,leaveOpen:true);
        if(zip.Entries.Count is < 2 or > 100000) throw new InvalidDataException("Invalid world archive entry count.");
        var files=zip.Entries.Where(e=>!string.IsNullOrEmpty(e.Name)).Select(e=>(Entry:e,Relative:BackupSafety.NormalizeArchiveEntry(e.FullName))).ToArray();
        var inis=files.Where(x=>x.Relative.StartsWith("Server/",StringComparison.Ordinal) && x.Relative.EndsWith(".ini",StringComparison.OrdinalIgnoreCase) && x.Relative.Count(c=>c=='/')==1).ToArray();
        if(inis.Length!=1) throw new InvalidDataException("ZIP must contain exactly one Server/profile.ini.");
        var name=Path.GetFileNameWithoutExtension(inis[0].Relative);
        if(!ZomboidLayout.ValidName(name)||WorldPaths(def,name).Any(Exists)) throw new InvalidOperationException("Invalid or existing world name.");
        var allowed=Suffixes.Select(s=>"Server/"+name+s).Concat(new[]{"db/"+name+".db","db/"+name+".db-wal","db/"+name+".db-shm","db/"+name+".db-journal"}).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var savePrefix="Saves/Multiplayer/"+name+"/";
        if (!files.Any(x=>x.Relative.StartsWith(savePrefix,StringComparison.Ordinal))) throw new InvalidDataException("ZIP must contain the matching Multiplayer save.");
        var unique=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total=0;
        foreach(var (entry,relative) in files)
        {
            if ((!allowed.Contains(relative)&&!relative.StartsWith(savePrefix,StringComparison.Ordinal)) || !unique.Add(relative) ||
                relative.Split('/').Any(s=>s.EndsWith('.')||s.EndsWith(' ')||s.Contains(':')||s.Any(char.IsControl)||
                    System.Text.RegularExpressions.Regex.IsMatch(s,@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                throw new InvalidDataException("ZIP contains an unsafe or unexpected path.");
            total=checked(total+entry.Length);
            if(total>4L*1024*1024*1024) throw new InvalidDataException("Uncompressed world exceeds 4 GiB.");
        }
        await SafetyAsync(def,ct);
        var data=ZomboidLayout.Data(def);
        var stage=Path.Combine(data,".gsc-import-"+Guid.NewGuid().ToString("N"));
        ZomboidLayout.CheckPath(def.GuestWorkingDir,stage);
        Directory.CreateDirectory(stage);
        var moved=new List<string>();
        try
        {
            foreach(var (entry,relative) in files)
            {
                var target=BackupSafety.ResolveUnderRoot(stage,relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var from=entry.Open();
                await using var to=new FileStream(target,FileMode.CreateNew);
                var buffer = new byte[81920];
                long written=0;
                int count;
                while((count=await from.ReadAsync(buffer,ct))>0)
                {
                    written+=count;
                    if(written>entry.Length) throw new InvalidDataException("ZIP entry exceeded declared length.");
                    await to.WriteAsync(buffer.AsMemory(0,count),ct);
                }
                if(written!=entry.Length) throw new InvalidDataException("ZIP entry length mismatch.");
            }
            foreach(var destination in WorldPaths(def,name))
            {
                var source=Path.Combine(stage,Path.GetRelativePath(data,destination));
                if(!Exists(source)) continue;
                if(Exists(destination)) throw new InvalidOperationException("Import will not overwrite existing files.");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if(Directory.Exists(source)) Directory.Move(source,destination); else File.Move(source,destination);
                moved.Add(destination);
            }
        }
        catch
        {
            foreach(var path in moved.AsEnumerable().Reverse())
                if(Directory.Exists(path)) Directory.Delete(path,true); else File.Delete(path);
            throw;
        }
        finally { if(Directory.Exists(stage)) Directory.Delete(stage,true); }
    }

    public async Task SetSpawnAsync(ServerDef def,ZomboidSpawnConfig.Files files,CancellationToken ct)
    {
        if(files.Regions is null||files.Points is null) throw new ArgumentException("Both spawn text fields are required.");
        var old=ZomboidSpawnConfig.Read(def);
        // Existing custom, nonliteral files can remain untouched; new edits must be literal.
        if(files.Regions!=old.Regions) ZomboidSpawnConfig.Validate(files.Regions,"SpawnRegions");
        if(files.Points!=old.Points) ZomboidSpawnConfig.Validate(files.Points,"SpawnPoints");
        await SafetyAsync(def,ct);
        var name=ZomboidLayout.Profile(def);
        var regions=ZomboidLayout.ConfigFile(def,name,"_spawnregions.lua");
        var points=ZomboidLayout.ConfigFile(def,name,"_spawnpoints.lua");
        var existed=File.Exists(regions);
        if(files.Regions!=old.Regions) ZomboidConfig.AtomicWrite(regions,files.Regions);
        try { if(files.Points!=old.Points) ZomboidConfig.AtomicWrite(points,files.Points); }
        catch
        {
            if(files.Regions!=old.Regions)
            { if(existed) ZomboidConfig.AtomicWrite(regions,old.Regions); else File.Delete(regions); }
            throw;
        }
    }

    public static Workshop GetWorkshop(ServerDef def)
    {
        var ini=ZomboidConfig.ReadIni(def);
        string[] Split(string k)=>ini.GetValueOrDefault(k,"").Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        return new(Split("WorkshopItems"),Split("Mods"),ini.GetValueOrDefault("Map",""));
    }
    public async Task SetWorkshopAsync(ServerDef def,Workshop request,CancellationToken ct)
    {
        if(request.WorkshopItems is null || request.Mods is null || request.Map is null ||
           request.WorkshopItems.Length>1000 || request.Mods.Length>1000 ||
           request.WorkshopItems.Any(x=>!ulong.TryParse(x,out var id)||id==0||x.Any(c=>!char.IsAsciiDigit(c))) ||
           request.Mods.Any(x=>string.IsNullOrWhiteSpace(x)||x.Length>150||x.Any(c=>char.IsControl(c)||c==';')) ||
           request.Map.Any(char.IsControl)) throw new ArgumentException("Invalid Workshop ID, Mod ID or map.");
        var current=ZomboidConfig.ReadIni(def);
        if(!current.ContainsKey("WorkshopItems")||!current.ContainsKey("Mods")||!current.ContainsKey("Map")) throw new InvalidOperationException("Start once to generate Workshop settings.");
        await SaveAsync(def,new() { ["WorkshopItems"]=string.Join(';',request.WorkshopItems.Distinct()),["Mods"]=string.Join(';',request.Mods.Distinct()),["Map"]=request.Map },ct);
    }
}
