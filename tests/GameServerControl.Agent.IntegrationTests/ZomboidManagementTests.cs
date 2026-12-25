using GameServerControl.Agent.Config;
using GameServerControl.Agent.Rcon;
using GameServerControl.Agent.Servers;
using GameServerControl.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class ZomboidManagementTests
{
    [Fact]
    public async Task Config_profiles_workshop_and_backups_preserve_data()
    {
        using var baseFactory=new AgentTestFactory();
        var backupRoot=Path.Combine(baseFactory.TempRoot,"pz-backups");
        using var factory=baseFactory.WithWebHostBuilder(builder=>builder.ConfigureAppConfiguration((_,cfg)=>cfg.AddInMemoryCollection(new Dictionary<string,string?>{["Agent:BackupRoot"]=backupRoot})));
        using var client=factory.CreateClient();
        client.DefaultRequestHeaders.Authorization=new("Bearer",AgentTestFactory.AdminToken);
        var root=Path.Combine(baseFactory.TempRoot,"pz");
        var data=Path.Combine(root,"data");
        Directory.CreateDirectory(Path.Combine(data,"Server"));
        var exe=Path.Combine(root,"unique-pz-test.exe");File.WriteAllText(exe,"");
        var def=new ServerDef("pz-test","Project Zomboid","",GameType.SteamGeneric,exe,root,
            ["-cachedir="+data,"-servername","First"],[],ZomboidLayout.AppId,null,null,HostingMode:HostingMode.BareMetal);
        File.WriteAllText(ZomboidLayout.Ini(def),"PublicName=Original\nPassword=secret\nDefaultPort=16261\nUDPPort=16262\nRCONPort=27015\nRCONPassword=local-secret\nWorkshopItems=\nMods=\nMap=Muldraugh, KY\nUnknownVendorKey=value\n");
        File.WriteAllText(ZomboidLayout.Sandbox(def),"""
            SandboxVars = {
                VERSION = 5,
                Zombies = 4,
                ZombieLore = {
                    Speed = 2,
                    Unknown = true,
                },
                Text = "a value",
            }
            """);
        var save=Path.Combine(data,"Saves","Multiplayer","First");
        Directory.CreateDirectory(save);File.WriteAllText(Path.Combine(save,"map.bin"),"original");
        Directory.CreateDirectory(Path.Combine(data,"db"));File.WriteAllText(Path.Combine(data,"db","First.db"),"players");
        var store=factory.Services.GetRequiredService<ServerStore>();store.Add(def);
        var backups=factory.Services.GetRequiredService<BackupService>();
        var registry=factory.Services.GetRequiredService<ServerRegistry>();
        var service=factory.Services.GetRequiredService<ZomboidConfig>();
        var schema=await service.BuildAsync(def,new HashSet<string>(),default);
        Assert.Contains(schema!.Section.Fields,f=>f.Key=="Sandbox.ZombieLore.Speed");
        Assert.Contains(schema.Section.Fields,f=>f.Key=="RCONPassword" && f.Type==ConfigFieldType.Password && f.Default==null);
        Assert.DoesNotContain(schema.Section.Fields,f=>f.Key=="Sandbox.VERSION");
        var backup=await backups.CreateAsync(def.Id);Assert.True(backup.Success,backup.Message);
        var archive=Assert.Single((await backups.ListAsync(def.Id)).Where(x=>x.Kind==BackupKind.Archive));
        var api="/api/servers/"+def.Id;
        using(var response=await client.PutAsJsonAsync(api+"/config",new Dictionary<string,string>
        {["PublicName"]="Changed",["Sandbox.ZombieLore.Speed"]="3",["DefaultPort"]="26261",["UDPPort"]="26262",["GscMemoryMb"]="8192"}))
            Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        Assert.Contains("Speed = 3",File.ReadAllText(ZomboidLayout.Sandbox(def)));
        Assert.Contains("UnknownVendorKey=value",File.ReadAllText(ZomboidLayout.Ini(def)));
        Assert.Equal(26261,registry.Get(def.Id)!.NetworkPorts![0].Port);
        using(var response=await client.PutAsJsonAsync(api+"/zomboid/workshop",new {workshopItems=new[]{"123456789"},mods=new[]{"ExampleMod"},map="Muldraugh, KY"}))
            Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        Assert.Equal("123456789",ZomboidConfig.ReadIni(def)["WorkshopItems"]);
        using(var response=await client.PostAsJsonAsync(api+"/zomboid/worlds/create",new{name="Second"}))
            Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        using(var response=await client.PostAsJsonAsync(api+"/zomboid/worlds/select",new{name="Second"}))
            Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        Assert.Equal("Second",ZomboidLayout.Profile(registry.Get(def.Id)!));
        using(var response=await client.PostAsJsonAsync(api+"/zomboid/worlds/archive",new{name="First"}))
            Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        Assert.False(Directory.Exists(save));
        var restored=await backups.RestoreAsync(def.Id,archive.CheckpointName);
        Assert.True(restored.Success,restored.Message);
        Assert.Equal("original",File.ReadAllText(Path.Combine(save,"map.bin")));
        Assert.Equal("players",File.ReadAllText(Path.Combine(data,"db","First.db")));
        Assert.Equal("First",ZomboidLayout.Profile(registry.Get(def.Id)!));
        Assert.Equal("Original",ZomboidConfig.ReadIni(def)["PublicName"]);
        Assert.Equal(16261,registry.Get(def.Id)!.NetworkPorts![0].Port);
    }

    [Fact]
    public void Launcher_uses_vendor_java_arguments_without_shell_and_rcon_uses_usernames()
    {
        var script="""
            @echo off
            SET PZ_CLASSPATH=java/;java/projectzomboid.jar
            ".\jre64\bin\java.exe" -Xms16g -Xmx16g -cp %PZ_CLASSPATH% zombie.network.GameServer -statistic 0 %1 %2
            PAUSE
            """;
        var args=ZomboidLauncher.Arguments(script,["-gsc-memory-mb=4096","-cachedir=C:/Games/PZ/data","-servername","test"]);
        Assert.Contains("-Xmx4096m",args);
        Assert.Contains("java/;java/projectzomboid.jar",args);
        Assert.DoesNotContain("-Xmx16g",args);
        Assert.Contains("zombie.network.GameServer",args);
        Assert.DoesNotContain("%1",args);
        Assert.Equal("kickuser \"Survivor\"",ZomboidRcon.Command(RconStandardCommand.KickPlayer,"Survivor"));
        Assert.Equal("Survivor",Assert.Single(ZomboidRcon.ParsePlayers("Players connected (1):\n-Survivor")).Name);
        Assert.Throws<ArgumentException>(()=>ZomboidRcon.Quote("bad\nquit"));
        Assert.False(ZomboidLayout.ValidName("../outside"));
        Assert.False(ZomboidLayout.ValidName("NUL"));
    }
}
