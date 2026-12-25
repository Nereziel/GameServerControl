using GameServerControl.Agent.Config;
using GameServerControl.Shared;

var failures = new List<string>();

void Check(bool condition, string message)
{
    if (!condition) failures.Add(message);
}

void CheckSyntaxValid(string path, string content)
{
    try { ServerConfigSyntaxValidator.Validate(path, content); }
    catch (Exception ex) { failures.Add($"Expected valid {path}, got: {ex.Message}"); }
}

void CheckSyntaxInvalid(string path, string content)
{
    try
    {
        ServerConfigSyntaxValidator.Validate(path, content);
        failures.Add($"Expected invalid syntax to be rejected for {path}.");
    }
    catch (InvalidDataException) { }
}

GameProfile RequireProfile(string key)
{
    var profile = GameProfiles.FindByKey(key);
    if (profile is not null) return profile;
    failures.Add($"Missing game profile: {key}");
    return GameProfiles.All[0];
}

NetworkPort? Port(GameProfile profile, string name) =>
    profile.DefaultPorts?.FirstOrDefault(p =>
        p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

ServerDef Server(string appId, string[] args, NetworkPort[] ports) => new(
    Id: "contract-check",
    Name: "Contract check",
    VmName: "",
    GameType: GameType.SteamGeneric,
    GuestExePath: "/srv/gameservers/test/server",
    GuestWorkingDir: "/srv/gameservers/test",
    StartArgs: args,
    SaveDirs: Array.Empty<string>(),
    SteamAppId: appId,
    GuestCredentialId: null,
    LogPathInGuest: null,
    HostingMode: HostingMode.BareMetal,
    NetworkPorts: ports);

foreach (var duplicate in GameProfiles.All
             .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
             .Where(g => g.Count() > 1))
    failures.Add($"Duplicate profile key: {duplicate.Key}");

foreach (var duplicate in GameProfiles.All
             .Where(x => !string.IsNullOrWhiteSpace(x.SteamAppId))
             .GroupBy(x => x.SteamAppId!, StringComparer.OrdinalIgnoreCase)
             .Where(g => g.Count() > 1))
    failures.Add($"Duplicate Steam App ID: {duplicate.Key}");

foreach (var profile in GameProfiles.All)
{
    Check(!string.IsNullOrWhiteSpace(profile.Key), "Profile key may not be blank.");
    foreach (var port in profile.DefaultPorts ?? Array.Empty<NetworkPort>())
    {
        if (port.Port is < 1 or > 65535
            || port.EndPort is < 1 or > 65535
            || (port.EndPort is not null && port.EndPort < port.Port))
            failures.Add($"Invalid default port in profile {profile.Key}: {port.Name} {port.Port}-{port.EndPort}");
    }

    foreach (var root in GameProfileMetadata.ConfigRootsFor(profile))
    {
        var normalized = root.RelativePath.Replace('\\', '/');
        Check(!Path.IsPathRooted(root.RelativePath) && !normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Contains(".."),
            $"Config root for {profile.Key} must remain relative and may not traverse parents: {root.RelativePath}");
    }
}

var windrose = RequireProfile("windrose");
Check(windrose.SteamAppId == "4129620", "Windrose dedicated-server App ID must remain 4129620.");
Check(windrose.Installable && windrose.WindowsOnlyInstallation && windrose.HostInstallable == OperatingSystem.IsWindows(),
    "Windrose SteamCMD installation must only be available on Windows.");
Check(windrose.ExecutableRelative == @"R5\Binaries\Win64\WindroseServer-Win64-Shipping.exe",
    "Windrose must track the actual game process, not the bootstrap launcher.");
Check(windrose.SaveDirs.SequenceEqual(new[] { @"{root}\R5\Saved" }), "Windrose save directory is wrong.");
Check(windrose.LogPath == @"{root}\R5\Saved\Logs\R5.log" && windrose.Capabilities.LiveLog,
    "Windrose live log path is wrong.");
Check(windrose.Capabilities.ManagedConfig && !windrose.Capabilities.Rcon &&
    windrose.Capabilities.ConsoleMode == GameConsoleMode.LogOnly, "Windrose capabilities must reflect the supported features.");

var enshrouded = RequireProfile("enshrouded");
Check(enshrouded.SteamAppId == "2278520", "Enshrouded dedicated-server Steam App ID must remain 2278520.");
Check(!enshrouded.Installable, "Enshrouded must remain manual/discovery-only while the official dedicated server is Windows-only.");
Check(enshrouded.ExecutableRelative == "enshrouded_server.exe", "Enshrouded executable changed unexpectedly.");
Check(enshrouded.SaveDirs.Any(x => x.EndsWith("savegame", StringComparison.OrdinalIgnoreCase)), "Enshrouded savegame directory is missing.");
var enshroudedPort = Port(enshrouded, "Query / game");
Check(enshroudedPort is not null && enshroudedPort.Protocol == NetworkProtocol.Udp && enshroudedPort.Port == 15637,
    "Enshrouded query/game port must default to UDP 15637.");
Check(GameProfileMetadata.ConfigRootsFor(enshrouded).Any(x => x.RelativePath == "." && !x.Recursive),
    "Enshrouded must expose its top-level enshrouded_server.json through safe config metadata.");

var valheim = RequireProfile("valheim");
Check(valheim.SteamAppId == "896660", "Valheim Steam App ID must remain 896660.");
Check(valheim.Installable, "Valheim must remain installable.");
Check(valheim.Capabilities.ManagedConfig, "Valheim must retain managed configuration.");
Check(valheim.Capabilities.LiveLog, "Valheim must retain live log support.");
Check(valheim.Capabilities.Mods, "Valheim must retain mod support.");
Check(!valheim.Capabilities.HyperV, "Valheim curated profile must remain BareMetal-only.");
Check(valheim.ExecutableRelative == "valheim_server.exe", "Valheim Windows executable changed unexpectedly.");
Check(valheim.LinuxExecutableRelative == "valheim_server.x86_64", "Valheim Linux executable changed unexpectedly.");
var valheimGame = Port(valheim, "Game");
Check(valheimGame is not null, "Valheim Game port reservation is missing.");
if (valheimGame is not null)
{
    Check(valheimGame.Protocol == NetworkProtocol.Udp, "Valheim Game ports must use UDP.");
    Check(valheimGame.Port == 2456 && valheimGame.EndPort == 2457,
        "Valheim default reservation must remain UDP 2456-2457.");
}
Check(valheim.DefaultStartArgs.Select((x, i) => (x, i)).Any(x =>
        x.x.Equals("-port", StringComparison.OrdinalIgnoreCase) &&
        x.i + 1 < valheim.DefaultStartArgs.Length && valheim.DefaultStartArgs[x.i + 1] == "2456"),
    "Valheim Windows launch args must contain -port 2456.");
Check(valheim.LinuxDefaultStartArgs?.Select((x, i) => (x, i)).Any(x =>
        x.x.Equals("-port", StringComparison.OrdinalIgnoreCase) &&
        x.i + 1 < valheim.LinuxDefaultStartArgs.Length && valheim.LinuxDefaultStartArgs[x.i + 1] == "2456") == true,
    "Valheim Linux launch args must contain -port 2456.");
var valheimPortField = ConfigSchemas.Valheim.AllFields.FirstOrDefault(f => f.Key == "port");
Check(valheimPortField?.Min == 1024 && valheimPortField?.Max == 65534,
    "Valheim managed port field must remain 1024-65534 because port+1 is reserved.");
var legacyValheim = CuratedNetwork.Normalize(Server("896660",
    new[] { "-name", "Legacy", "-port", "2600" },
    new[] { new NetworkPort("Game", NetworkProtocol.Udp, 2456, 2457) }));
Check(legacyValheim.NetworkPorts is { Length: 1 } &&
      legacyValheim.NetworkPorts[0].Port == 2600 && legacyValheim.NetworkPorts[0].EndPort == 2601,
    "Valheim legacy reservation must normalize from the actual -port launch argument.");

var dragonwilds = RequireProfile("dragonwilds");
Check(dragonwilds.SteamAppId == "4019830", "Dragonwilds Steam App ID must remain 4019830.");
Check(dragonwilds.Installable, "Dragonwilds must remain installable.");
Check(dragonwilds.Capabilities.ManagedConfig, "Dragonwilds must retain managed configuration.");
Check(dragonwilds.Capabilities.LiveLog, "Dragonwilds must retain live log support.");
Check(!dragonwilds.Capabilities.HyperV, "Dragonwilds curated profile must remain BareMetal-only.");
Check(dragonwilds.ExecutableRelative == "RSDragonwildsServer.exe", "Dragonwilds Windows dedicated-server executable must be RSDragonwildsServer.exe.");
Check(dragonwilds.LinuxExecutableRelative == "RSDragonwildsServer.sh", "Dragonwilds Linux executable changed unexpectedly.");
var dragonGame = Port(dragonwilds, "Game");
var dragonBeacon = Port(dragonwilds, "Beacon");
Check(dragonGame is not null && dragonGame.Protocol == NetworkProtocol.Udp && dragonGame.Port == 7777,
    "Dragonwilds Game port must default to UDP 7777.");
Check(dragonBeacon is not null && dragonBeacon.Protocol == NetworkProtocol.Udp && dragonBeacon.Port == 8888,
    "Dragonwilds Beacon port must default to UDP 8888.");
Check(dragonwilds.DefaultStartArgs.Contains("-Port=7777"),
    "Dragonwilds Windows launch args must contain -Port=7777.");
Check(dragonwilds.DefaultStartArgs.Contains("-BeaconPort=8888"),
    "Dragonwilds Windows launch args must contain -BeaconPort=8888.");
Check(dragonwilds.LinuxDefaultStartArgs?.Contains("-Port=7777") == true,
    "Dragonwilds Linux launch args must contain -Port=7777.");
Check(dragonwilds.LinuxDefaultStartArgs?.Contains("-BeaconPort=8888") == true,
    "Dragonwilds Linux launch args must contain -BeaconPort=8888.");
var legacyDragonwilds = CuratedNetwork.Normalize(Server("4019830",
    new[] { "-log", "-Port=9000", "-BeaconPort=9010" },
    new[]
    {
        new NetworkPort("Game", NetworkProtocol.Udp, 7777),
        new NetworkPort("Beacon", NetworkProtocol.Udp, 8888)
    }));
Check(legacyDragonwilds.NetworkPorts is { Length: 2 } &&
      legacyDragonwilds.NetworkPorts.Any(p => p.Name == "Game" && p.Port == 9000) &&
      legacyDragonwilds.NetworkPorts.Any(p => p.Name == "Beacon" && p.Port == 9010),
    "Dragonwilds legacy reservations must normalize from -Port/-BeaconPort launch arguments.");

CheckSyntaxValid("settings.json", "{\"enabled\":true,\"port\":2456}");
CheckSyntaxInvalid("settings.json", "{\"enabled\":true");
CheckSyntaxValid("settings.jsonc", "{ // comment\n \"enabled\": true,\n}");
CheckSyntaxValid("settings.xml", "<settings><port>2456</port></settings>");
CheckSyntaxInvalid("settings.xml", "<settings>");
CheckSyntaxValid("plugin.ini", "[General]\nEnabled = true");
CheckSyntaxInvalid("plugin.ini", "[General\nEnabled = true");
CheckSyntaxValid("plugin.properties", "enabled=true\nkeyWithoutValue\nname=Example");
CheckSyntaxInvalid("plugin.properties", "name=bad\\u12G4");
CheckSyntaxValid("plugin.toml", "[server]\nenabled = true\nports = [2456, 2457]");
CheckSyntaxInvalid("plugin.toml", "[server\nenabled = true");
CheckSyntaxValid("plugin.yaml", "server:\n  enabled: true\n  description: \"multi\n    line value\"");
CheckSyntaxInvalid("plugin.yaml", "server:\n\tenabled: true");

if (failures.Count == 0)
{
    Console.WriteLine("Curated profile + config syntax contracts OK.");
    return 0;
}

Console.Error.WriteLine("Contract failures:");
foreach (var failure in failures) Console.Error.WriteLine(" - " + failure);
return 1;