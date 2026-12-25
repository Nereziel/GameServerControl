using GameServerControl.Agent.Config;
using GameServerControl.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json.Nodes;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class WindroseConfigTests
{
    [Fact]
    public async Task ConfigPreservesGeneratedIdentityAndUsesNewestWorldVersion()
    {
        var root = Path.Combine(Path.GetTempPath(), "gsc-windrose-" + Guid.NewGuid().ToString("N"));
        const string worldId = "0123456789ABCDEF0123456789ABCDEF";
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "R5"));
            var def = new ServerDef("windrose", "Windrose", "", GameType.Windrose,
                Path.Combine(root, "server.exe"), root, [], [], "4129620", null, null,
                HostingMode: HostingMode.BareMetal);
            var config = new WindroseConfig(NullLogger<WindroseConfig>.Instance);
            var serverPath = Path.Combine(root, "R5", "ServerDescription.json");
            Assert.False(await config.WriteAsync(def, new() { ["ServerName"] = "Not initialized" }, default));
            Assert.False(File.Exists(serverPath));
            File.WriteAllText(serverPath, $$$"""
                {"Version":1,"ServerDescription_Persistent":{"WorldIslandId":"{{{worldId}}}","PersistentServerId":"generated","InviteCode":"testcode","Password":"","IsPasswordProtected":false,"ServerName":"Old"}}
                """);
            string World(string version)
            {
                var path = Path.Combine(root, "R5", "Saved", "SaveProfiles", "Default", "RocksDB_v2", version,
                    "Worlds", worldId, "WorldDescription.json");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, $$$$"""{"WorldDescription":{"IslandId":"{{{{worldId}}}}","WorldName":"Test world","WorldPresetType":"Medium","WorldSettings":{"UnknownVendorSetting":true}}}""");
                return path;
            }
            var older = World("0.9.0");
            var newer = World("0.10.0");
            Assert.True(await config.WriteAsync(def, new()
            {
                ["ServerName"] = "New", ["InviteCode"] = "ignored", ["Password"] = "secret",
                ["IsPasswordProtected"] = "true", ["UseDirectConnection"] = "true", ["DirectConnectionServerPort"] = "17777", ["UserSelectedRegion"] = "EU", ["WorldPresetType"] = "Custom", ["MobHealthMultiplier"] = "1.5"
            }, default));
            var identity = JsonNode.Parse(File.ReadAllText(serverPath))!["ServerDescription_Persistent"]!;
            Assert.Equal("generated", identity["PersistentServerId"]!.GetValue<string>());
            Assert.Equal("ignored", identity["InviteCode"]!.GetValue<string>());
            Assert.True(identity["IsPasswordProtected"]!.GetValue<bool>());
            Assert.Equal(17777, identity["DirectConnectionServerPort"]!.GetValue<int>());
            Assert.Equal("EU", identity["UserSelectedRegion"]!.GetValue<string>());
            Assert.Equal(2, WindroseConfig.NetworkPorts(identity.AsObject()).Length);
            Assert.Equal("0.10.0", Assert.Single(WindroseConfig.Worlds(def)).Version);
            Assert.Equal("Medium", JsonNode.Parse(File.ReadAllText(older))!["WorldDescription"]!["WorldPresetType"]!.GetValue<string>());
            Assert.True(JsonNode.Parse(File.ReadAllText(newer))!["WorldDescription"]!["WorldSettings"]!["UnknownVendorSetting"]!.GetValue<bool>());
            Assert.Equal("1.5", (await config.ReadAsync(def, default))["MobHealthMultiplier"]);
            Assert.False(await config.WriteAsync(def, new() { ["IsPasswordProtected"] = "false" }, default));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
