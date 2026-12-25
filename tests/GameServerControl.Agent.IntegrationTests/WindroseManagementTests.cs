using GameServerControl.Agent.Config;
using GameServerControl.Agent.Servers;
using GameServerControl.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class WindroseManagementTests
{
    private const string First = "11111111111111111111111111111111";
    private const string Second = "22222222222222222222222222222222";

    [Fact]
    public async Task Backup_restore_world_selection_archiving_and_direct_ports_are_integrated()
    {
        using var baseFactory = new AgentTestFactory();
        var backupRoot = Path.Combine(baseFactory.TempRoot, "windrose-backups");
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, cfg) =>
            cfg.AddInMemoryCollection(new Dictionary<string, string?> { ["Agent:BackupRoot"] = backupRoot })));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AgentTestFactory.AdminToken);
        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ServerStore>();
        var service = scope.ServiceProvider.GetRequiredService<BackupService>();
        var registry = scope.ServiceProvider.GetRequiredService<ServerRegistry>();
        var root = Path.Combine(baseFactory.TempRoot, "windrose-game");
        Directory.CreateDirectory(Path.Combine(root, "R5"));
        var exe = Path.Combine(root, "unique-windrose-fixture.exe");
        File.WriteAllText(exe, "");
        var serverPath = WindroseLayout.ServerDescription(root);
        File.WriteAllText(serverPath, $$$"""
            {"ServerDescription_Persistent":{"PersistentServerId":"fixture","InviteCode":"testcode","WorldIslandId":"{{{First}}}","Password":"","IsPasswordProtected":false,"UseDirectConnection":false,"DirectConnectionServerPort":7777}}
            """);
        string AddWorld(string id)
        {
            var dir = Path.Combine(WindroseLayout.Profiles(root), "RocksDB_v2", "0.10.0", "Worlds", id);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "WorldDescription.json"), $$$"""{"WorldDescription":{"IslandId":"{{{id}}}","WorldName":"{{{id}}}","WorldPresetType":"Medium"}}""");
            var data = Path.Combine(dir, "CURRENT");
            File.WriteAllText(data, "original");
            return data;
        }
        var firstFile = AddWorld(First);
        AddWorld(Second);
        var def = store.Add(new ServerDef("windrose-fixture", "Windrose", "", GameType.Windrose, exe, root, [], [], WindroseLayout.AppId, null, null, HostingMode: HostingMode.BareMetal));
        var api = "/api/servers/" + def.Id;
        var created = await service.CreateAsync(def.Id);
        Assert.True(created.Success, created.Message);
        var archive = Assert.Single((await service.ListAsync(def.Id)).Where(x => x.Kind == BackupKind.Archive));
        using (var zip = ZipFile.OpenRead(Path.Combine(backupRoot, def.Id, archive.CheckpointName)))
        {
            Assert.NotNull(zip.GetEntry("ServerDescription.json"));
            Assert.Contains(zip.Entries, x => x.FullName.StartsWith("Saved/") && x.Name == "CURRENT");
        }
        using (var response = await client.PutAsJsonAsync(api + "/config", new Dictionary<string, string>
            { ["UseDirectConnection"] = "true", ["DirectConnectionServerPort"] = "27777", ["ServerName"] = "New" }))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.All(registry.Get(def.Id)!.NetworkPorts!, port => Assert.Equal(27777, port.Port));
        Assert.Equal(2, registry.Get(def.Id)!.NetworkPorts!.Length);
        if (OperatingSystem.IsWindows())
        {
            baseFactory.FakeRunner.WindroseUpdaterResponse = new(false, "fixture updater failure");
            var rules = new Dictionary<string, string> { ["WorldPresetType"] = "Custom", ["MobHealthMultiplier"] = "1.5" };
            using (var response = await client.PutAsJsonAsync(api + "/config", rules))
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var marker = WindroseManagement.PendingMarker(def, WindroseConfig.FindWorldDescPath(def)!);
            Assert.True(File.Exists(marker));
            baseFactory.FakeRunner.WindroseUpdaterResponse = new(true);
            using (var response = await client.PutAsJsonAsync(api + "/config", rules))
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Assert.False(File.Exists(marker));
            Assert.Equal(2, baseFactory.FakeRunner.WindroseUpdaterCalls);
        }

        using (var response = await client.PostAsJsonAsync(api + "/windrose/worlds/select", new { id = Second }))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(Second, WindroseConfig.ReadServerSection(def)["WorldIslandId"]!.ToString());
        using (var response = await client.PostAsJsonAsync(api + "/windrose/worlds/archive", new { id = Second }))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using (var response = await client.PostAsJsonAsync(api + "/windrose/worlds/archive", new { id = First }))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Single(WindroseConfig.Worlds(def));
        var archived = Assert.Single(WindroseManagement.ArchivedWorlds(def));
        Assert.Equal(First, archived.Id);
        using (var response = await client.PostAsJsonAsync(api + "/windrose/worlds/restore", new { id = archived.Key }))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(2, WindroseConfig.Worlds(def).Count);
        File.WriteAllText(firstFile, "modified");
        var restored = await service.RestoreAsync(def.Id, archive.CheckpointName);
        Assert.True(restored.Success, restored.Message);
        Assert.Equal("original", File.ReadAllText(firstFile));
        Assert.Equal(First, WindroseConfig.ReadServerSection(def)["WorldIslandId"]!.ToString());
        Assert.Empty(registry.Get(def.Id)!.NetworkPorts!);
    }

    [Fact]
    public void Updater_protocol_rejects_traversal_and_non_windrose_paths()
    {
        Assert.Null(new RunnerRequest(RunnerCommand.ApplyWindroseWorld, WorldDescriptionRelative:
            "R5/Saved/SaveProfiles/Default/RocksDB_v2/0.10.0/Worlds/" + First + "/WorldDescription.json").Validate());
        Assert.NotNull(new RunnerRequest(RunnerCommand.ApplyWindroseWorld, WorldDescriptionRelative: "../outside.json").Validate());
        Assert.NotNull(new RunnerRequest(RunnerCommand.Find, WorldDescriptionRelative: "world.json").Validate());
        Assert.Throws<ArgumentException>(() => WindroseConfig.ValidateValues(new() { ["DirectConnectionServerPort"] = "65536" }, new()));
        Assert.Throws<ArgumentException>(() => WindroseConfig.ValidateValues(new(), new() { ["MobHealthMultiplier"] = "NaN" }));
    }
}
