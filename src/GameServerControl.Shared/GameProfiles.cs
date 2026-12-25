namespace GameServerControl.Shared;

public enum GameConsoleMode
{
    None,
    LogOnly,
    Rcon,
    Stdin
}

public sealed record GameCapabilities(
    bool ManagedConfig = false,
    bool Mods = false,
    bool Rcon = false,
    bool PlayerManagement = false,
    bool LiveLog = false,
    bool HyperV = true,
    bool ScheduledTask = true,
    GameConsoleMode ConsoleMode = GameConsoleMode.None);

public sealed record GameProfile(
    string Key,
    string Label,
    string Icon,
    GameType GameType,
    string? SteamAppId,
    string InstallDirectoryName,
    string ExecutableRelative,
    string[] DefaultStartArgs,
    string[] SaveDirs,
    string? LogPath,
    GameCapabilities Capabilities,
    int? DefaultRconPort = null,
    string? Notes = null,
    bool Installable = false,
    string? EstimatedSize = null,
    NetworkPort[]? DefaultPorts = null,
    string? LinuxExecutableRelative = null,
    string[]? LinuxDefaultStartArgs = null,
    string[]? LinuxSaveDirs = null,
    string? LinuxLogPath = null,
    bool WindowsOnlyInstallation = false)
{
    public bool HostInstallable => Installable && (!WindowsOnlyInstallation || OperatingSystem.IsWindows());

    public string DefaultWindowsInstallPath => string.IsNullOrWhiteSpace(InstallDirectoryName)
        ? ""
        : $@"C:\GameServers\{InstallDirectoryName}";

    public string DefaultInstallPath => string.IsNullOrWhiteSpace(InstallDirectoryName)
        ? ""
        : OperatingSystem.IsWindows()
            ? DefaultWindowsInstallPath
            : $"/srv/gameservers/{InstallDirectoryName}";

    public string HostExecutableRelative =>
        !OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(LinuxExecutableRelative)
            ? LinuxExecutableRelative
            : ExecutableRelative;

    public string[] HostDefaultStartArgs =>
        !OperatingSystem.IsWindows() && LinuxDefaultStartArgs is not null
            ? LinuxDefaultStartArgs
            : DefaultStartArgs;

    public string[] HostSaveDirs =>
        !OperatingSystem.IsWindows() && LinuxSaveDirs is not null
            ? LinuxSaveDirs
            : SaveDirs;

    public string? HostLogPath =>
        !OperatingSystem.IsWindows() && LinuxLogPath is not null
            ? LinuxLogPath
            : LogPath;

    public string BuildExecutablePath(string root)
        => string.IsNullOrWhiteSpace(root) ? HostExecutableRelative : Path.Combine(root, HostExecutableRelative);

    public string[] BuildStartArgs(string root)
        => HostDefaultStartArgs.Select(x => Expand(x, root)).ToArray();

    public string[] BuildSaveDirs(string root)
        => HostSaveDirs.Select(x => Expand(x, root)).ToArray();

    public string? BuildLogPath(string root)
        => string.IsNullOrWhiteSpace(HostLogPath) ? null : Expand(HostLogPath, root);

    private static string Expand(string value, string root)
        => value.Replace("{root}", root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Single source of truth for game capabilities, safe defaults, network-port reservations and installability.
/// The Agent API exposes these profiles directly to the Web UI so unsupported settings
/// cannot drift between backend and frontend implementations.
/// </summary>
public static class GameProfiles
{
    private static readonly GameCapabilities Basic = new();

    public static readonly GameProfile[] All =
    {
        new("custom", "Custom / blank", "🖥", GameType.Custom, null, "", "", Array.Empty<string>(), Array.Empty<string>(), null, Basic,
            Notes: "Advanced/manual server definition."),

        new("windrose", "Windrose", "🌹", GameType.Windrose, "4129620", "WindroseServer", @"R5\Binaries\Win64\WindroseServer-Win64-Shipping.exe",
            new[]{ "-log" }, new[]{ @"{root}\R5\Saved" }, @"{root}\R5\Saved\Logs\R5.log",
            new GameCapabilities(ManagedConfig: true, LiveLog: true, HyperV: false, ConsoleMode: GameConsoleMode.LogOnly),
            Notes: "Windows SteamCMD install. Start once and stop before editing configuration. Invite-code connections are the default; direct IP requires matching TCP and UDP port reservations (normally 7777). World-rule changes require the vendor world updater before restart. Linux hosting uses the vendor Docker image, not this installer.",
            Installable: true, EstimatedSize: "~35 GB disk recommended", WindowsOnlyInstallation: true),

        new("enshrouded", "Enshrouded", "🔥", GameType.SteamGeneric, "2278520", "EnshroudedServer", "enshrouded_server.exe",
            Array.Empty<string>(), new[]{ @"{root}\savegame" }, null, Basic,
            Notes: "Windows dedicated server. First start creates enshrouded_server.json in the server folder; edit it from the Files tab. Automatic install is disabled because the official dedicated server is Windows-only.",
            DefaultPorts: new[]{ new NetworkPort("Query / game", NetworkProtocol.Udp, 15637) }),

        new("valheim", "Valheim", "⚔", GameType.SteamGeneric, "896660", "Valheim", "valheim_server.exe",
            new[]{ "-nographics", "-batchmode", "-name", "MyServer", "-port", "2456", "-world", "MyWorld", "-password", "change-me",
                   "-savedir", @"{root}\data", "-logFile", @"{root}\logs\valheim.log" },
            new[]{ @"{root}\data" }, @"{root}\logs\valheim.log",
            new GameCapabilities(ManagedConfig: true, Mods: true, LiveLog: true, HyperV: false, ConsoleMode: GameConsoleMode.LogOnly),
            Notes: "BareMetal profile. Steam backend uses a configurable pair of UDP ports (2456-2457 by default). Crossplay uses PlayFab relay. World data plus admin/banned/permitted lists stay under the configured save directory.",
            Installable: true, EstimatedSize: "~1 GB",
            DefaultPorts: new[]{ new NetworkPort("Game", NetworkProtocol.Udp, 2456, 2457) },
            LinuxExecutableRelative: "valheim_server.x86_64",
            LinuxDefaultStartArgs: new[]{ "-nographics", "-batchmode", "-name", "MyServer", "-port", "2456", "-world", "MyWorld", "-password", "change-me",
                                          "-savedir", "{root}/data", "-logFile", "{root}/logs/valheim.log" },
            LinuxSaveDirs: new[]{ "{root}/data" },
            LinuxLogPath: "{root}/logs/valheim.log"),

        new("dragonwilds", "RuneScape: Dragonwilds", "🐉", GameType.SteamGeneric, "4019830", "Dragonwilds", "RSDragonwildsServer.exe",
            new[]{ "-log", "-NewConsole", "-Port=7777", "-BeaconPort=8888" },
            new[]{ @"{root}\RSDragonwilds\Saved\Savegames" }, @"{root}\RSDragonwilds\Saved\Logs\RSDragonwilds.log",
            new GameCapabilities(ManagedConfig: true, LiveLog: true, HyperV: false, ConsoleMode: GameConsoleMode.LogOnly),
            Notes: "BareMetal profile. UDP game and beacon ports default to 7777/8888. Configure Owner Player ID (in-game My Player ID, not SteamID64), server name and default world name. Join password is optional. Legacy AdminPassword is preserved but never required or restored. AdministratorList remains available as an optional advanced field; the game's in-game Player List is recommended for assigning permissions.",
            Installable: true, EstimatedSize: "~20 GB disk recommended",
            DefaultPorts: new[]{ new NetworkPort("Game", NetworkProtocol.Udp, 7777), new NetworkPort("Beacon", NetworkProtocol.Udp, 8888) },
            LinuxExecutableRelative: "RSDragonwildsServer.sh",
            LinuxDefaultStartArgs: new[]{ "-Port=7777", "-BeaconPort=8888" },
            LinuxSaveDirs: new[]{ "{root}/RSDragonwilds/Saved/Savegames" },
            LinuxLogPath: "{root}/RSDragonwilds/Saved/Logs/RSDragonwilds.log"),

        new("ark-asa", "ARK: Survival Ascended", "🦖", GameType.SteamGeneric, "2430930", "ArkAscended", @"ShooterGame\Binaries\Win64\ArkAscendedServer.exe",
            new[]{ "TheIsland_WP?listen?MaxPlayers=20?ServerPassword=?ServerAdminPassword=change-me" },
            new[]{ @"{root}\ShooterGame\Saved" }, null,
            new GameCapabilities(Mods: true), Installable: true, EstimatedSize: "~50 GB",
            DefaultPorts: new[]{ new NetworkPort("Game + peer", NetworkProtocol.Udp, 7777, 7778), new NetworkPort("Query", NetworkProtocol.Udp, 27015) }),

        new("ark-se", "ARK: Survival Evolved", "🦖", GameType.SteamGeneric, "376030", "ArkSE", @"ShooterGame\Binaries\Win64\ShooterGameServer.exe",
            new[]{ "TheIsland?listen?MaxPlayers=20?ServerAdminPassword=change-me", "-server", "-log" },
            new[]{ @"{root}\ShooterGame\Saved" }, null,
            new GameCapabilities(Mods: true), Installable: true, EstimatedSize: "~14 GB",
            DefaultPorts: new[]{ new NetworkPort("Game + peer", NetworkProtocol.Udp, 7777, 7778), new NetworkPort("Query", NetworkProtocol.Udp, 27015) }),

        new("palworld", "Palworld", "🐾", GameType.SteamGeneric, "2394010", "PalServer", @"PalServer\PalServer.exe",
            new[]{ "-useperfthreads", "-NoAsyncLoadingThread", "-UseMultithreadForDS", "EpicApp=PalServer" },
            new[]{ @"{root}\Pal\Saved" }, null,
            new GameCapabilities(ManagedConfig: true, Mods: true, Rcon: true, PlayerManagement: true, ConsoleMode: GameConsoleMode.Rcon),
            DefaultRconPort: 25575,
            Notes: "RCON is optional. Enable it in Palworld server settings, then enter its port and password.",
            Installable: true, EstimatedSize: "~7 GB",
            DefaultPorts: new[]{ new NetworkPort("Game", NetworkProtocol.Udp, 8211), new NetworkPort("Query", NetworkProtocol.Udp, 27015) }),

        new("satisfactory", "Satisfactory", "⚙", GameType.SteamGeneric, "1690800", "Satisfactory", "FactoryServer.exe",
            new[]{ "-log", "-unattended" },
            new[]{ @"C:\Windows\System32\config\systemprofile\AppData\Local\FactoryGame\Saved\SaveGames\server" },
            @"{root}\FactoryGame\Saved\Logs\FactoryGame.log",
            new GameCapabilities(ManagedConfig: true, Mods: true, LiveLog: true, ConsoleMode: GameConsoleMode.LogOnly),
            Notes: "Satisfactory does not document a save-root override. The default GameServerControl Windows service runs as LocalSystem, so saves remain in that service profile; logs are install-relative.",
            Installable: true, EstimatedSize: "~12 GB",
            DefaultPorts: new[]{ new NetworkPort("Game / API", NetworkProtocol.Udp, 7777), new NetworkPort("Game / API", NetworkProtocol.Tcp, 7777), new NetworkPort("Reliable messaging", NetworkProtocol.Tcp, 8888) }),

        new("zomboid", "Project Zomboid", "🧟", GameType.SteamGeneric, "380870", "ProjectZomboid", @"jre64\bin\java.exe",
            new[]{ @"-cachedir={root}\data", "-servername", "GameServerControl", "-gsc-memory-mb=4096" },
            new[]{ @"{root}\data" }, null,
            new GameCapabilities(ManagedConfig: true, Mods: true, Rcon: true, PlayerManagement: true, HyperV: false, ScheduledTask: false, ConsoleMode: GameConsoleMode.Stdin),
            DefaultRconPort: 27015, Notes: "Windows native bundled Java, isolated data folder. Start once to generate the active profile; use the console for initial administrator setup. Stop before editing or backing up. Workshop downloads are performed by the game at startup.",
            Installable: true, EstimatedSize: "~10 GB", WindowsOnlyInstallation: true,
            DefaultPorts: new[]{ new NetworkPort("Game", NetworkProtocol.Udp, 16261), new NetworkPort("Direct", NetworkProtocol.Udp, 16262) }),

        new("vrising", "V Rising", "🩸", GameType.SteamGeneric, "1829350", "VRising", "VRisingServer.exe",
            new[]{ "-persistentDataPath", @"{root}\data", "-serverName", "My V Rising Server", "-saveName", "world1", "-logFile", @"{root}\logs\VRisingServer.log" },
            new[]{ @"{root}\data" }, @"{root}\logs\VRisingServer.log",
            new GameCapabilities(LiveLog: true, ConsoleMode: GameConsoleMode.LogOnly), Installable: true, EstimatedSize: "~3 GB"),

        new("conan", "Conan Exiles", "🗿", GameType.SteamGeneric, "443030", "Conan", "ConanSandboxServer.exe",
            new[]{ "-log", "-MULTIHOME=0.0.0.0", "-Port=7777", "-QueryPort=27015" },
            new[]{ @"{root}\ConanSandbox\Saved" }, null, Basic, Installable: true, EstimatedSize: "~50 GB",
            DefaultPorts: new[]{ new NetworkPort("Game", NetworkProtocol.Udp, 7777), new NetworkPort("Query", NetworkProtocol.Udp, 27015) }),

        new("squad", "Squad", "🎯", GameType.SteamGeneric, "403240", "Squad", "SquadGameServer.exe",
            new[]{ "-log", "-Port=7787", "-QueryPort=27165", "-MultiHome=0.0.0.0" },
            new[]{ @"{root}\SquadGame\Saved" }, null, Basic, Installable: true, EstimatedSize: "~40 GB",
            DefaultPorts: new[]{ new NetworkPort("Game", NetworkProtocol.Udp, 7787), new NetworkPort("Query", NetworkProtocol.Udp, 27165) }),

        new("soulmask", "Soulmask", "🗿", GameType.SteamGeneric, "3017310", "Soulmask", @"WS\Binaries\Win64\WSServer.exe",
            new[]{ "-log", "Level01_Main", "-server", "-SteamServerName=My Soulmask Server" },
            new[]{ @"{root}\WS\Saved" }, null, Basic, Installable: true, EstimatedSize: "~20 GB"),

        new("rust", "Rust", "🔧", GameType.SteamGeneric, "258550", "Rust", "RustDedicated.exe",
            new[]{ "-batchmode", "+server.port", "28015", "+server.hostname", "My Rust Server" },
            new[]{ @"{root}\server" }, null, Basic,
            Notes: "Rust supports RCON, but GameServerControl leaves it disabled until a Rust RCON handler is implemented.", Installable: true, EstimatedSize: "~8 GB",
            DefaultPorts: new[]{ new NetworkPort("Game", NetworkProtocol.Udp, 28015) }),

        new("7dtd", "7 Days to Die", "🧟", GameType.SteamGeneric, "294420", "SevenDaysToDie", "7DaysToDieServer.exe",
            new[]{ "-quit", "-batchmode", "-nographics", "-configfile=serverconfig.xml", @"-UserDataFolder={root}\data" },
            new[]{ @"{root}\data" }, null, Basic,
            Notes: "The supported -UserDataFolder override keeps generated worlds and saves under the server folder.", Installable: true, EstimatedSize: "~2 GB"),

        new("terraria", "Terraria", "🌳", GameType.SteamGeneric, "105600", "Terraria", "TerrariaServer.exe",
            new[]{ "-world", @"{root}\worlds\World.wld", "-autocreate", "2", "-worldname", "World", "-port", "7777", "-maxplayers", "8" },
            new[]{ @"{root}\worlds" }, null,
            new GameCapabilities(ConsoleMode: GameConsoleMode.Stdin),
            Notes: "Creates/loads World.wld under the server folder. The vanilla dedicated-server console is attached to GameServerControl when the server is started from the panel.",
            Installable: true, EstimatedSize: "~0.5 GB",
            DefaultPorts: new[]{ new NetworkPort("Game", NetworkProtocol.Tcp, 7777) }),

        new("dst", "Don't Starve Together", "❄", GameType.SteamGeneric, "343050", "DST", @"bin\dontstarve_dedicated_server_nullrenderer.exe",
            new[]{ "-console", "-persistent_storage_root", @"{root}\data", "-conf_dir", "DST", "-cluster", "MyCluster", "-shard", "Master" },
            new[]{ @"{root}\data\DST\MyCluster" }, null, Basic,
            Notes: "Klei's -persistent_storage_root override keeps the cluster under the server folder.", Installable: true, EstimatedSize: "~1 GB"),

        new("minecraft", "Minecraft Java – Vanilla", "⛏", GameType.Minecraft, null, "MinecraftJava", "java",
            new[]{ "-Xms1G", "-Xmx4G", "-jar", "server.jar", "nogui" },
            new[]{ @"{root}\world", @"{root}\world_nether", @"{root}\world_the_end" }, @"{root}\logs\latest.log",
            new GameCapabilities(LiveLog: true, HyperV: false, ConsoleMode: GameConsoleMode.Stdin),
            Notes: "Official Mojang Java server. Needs a compatible Java runtime installed and explicit Minecraft EULA acceptance.",
            Installable: true, EstimatedSize: "~1 GB + world",
            DefaultPorts: new[]{ new NetworkPort("Game", NetworkProtocol.Tcp, 25565) },
            LinuxSaveDirs: new[]{ "{root}/world", "{root}/world_nether", "{root}/world_the_end" },
            LinuxLogPath: "{root}/logs/latest.log"),

        new("minecraft-paper", "Minecraft Java – Paper (plugins)", "⛏", GameType.Minecraft, null, "MinecraftPaper", "java",
            new[]{ "-Xms1G", "-Xmx4G", "-jar", "server.jar", "nogui" },
            new[]{ @"{root}\world", @"{root}\world_nether", @"{root}\world_the_end" }, @"{root}\logs\latest.log",
            new GameCapabilities(Mods: true, LiveLog: true, HyperV: false, ConsoleMode: GameConsoleMode.Stdin),
            Notes: "PaperMC stable builds and server plugins in plugins/. A compatible Java runtime is required.",
            Installable: true, EstimatedSize: "~1 GB + plugins/world",
            DefaultPorts: new[]{ new NetworkPort("Game", NetworkProtocol.Tcp, 25565) },
            LinuxSaveDirs: new[]{ "{root}/world", "{root}/world_nether", "{root}/world_the_end" },
            LinuxLogPath: "{root}/logs/latest.log"),

        new("minecraft-fabric", "Minecraft Java – Fabric (mods)", "⛏", GameType.Minecraft, null, "MinecraftFabric", "java",
            new[]{ "-Xms1G", "-Xmx4G", "-jar", "server.jar", "nogui" },
            new[]{ @"{root}\world", @"{root}\world_nether", @"{root}\world_the_end" }, @"{root}\logs\latest.log",
            new GameCapabilities(Mods: true, LiveLog: true, HyperV: false, ConsoleMode: GameConsoleMode.Stdin),
            Notes: "Fabric launcher and mods in mods/. Fabric API is frequently required. A compatible Java runtime is required.",
            Installable: true, EstimatedSize: "~1 GB + mods/world",
            DefaultPorts: new[]{ new NetworkPort("Game", NetworkProtocol.Tcp, 25565) },
            LinuxSaveDirs: new[]{ "{root}/world", "{root}/world_nether", "{root}/world_the_end" },
            LinuxLogPath: "{root}/logs/latest.log"),

        new("minecraft-bedrock", "Minecraft Bedrock – Official", "⛏", GameType.Minecraft, null, "MinecraftBedrock", "bedrock_server.exe",
            Array.Empty<string>(), new[]{ @"{root}\worlds" }, null,
            new GameCapabilities(Mods: true, LiveLog: true, HyperV: false, ConsoleMode: GameConsoleMode.Stdin),
            Notes: "Official Bedrock Dedicated Server, UDP 19132. Supported on Windows and Ubuntu Linux; uses behavior/resource packs, not Java plugins.",
            Installable: true, EstimatedSize: "~1 GB + worlds",
            DefaultPorts: new[]{ new NetworkPort("Game", NetworkProtocol.Udp, 19132) },
            LinuxExecutableRelative: "bedrock_server",
            LinuxSaveDirs: new[]{ "{root}/worlds" }),
    };

    public static GameProfile? FindByKey(string? key)
        => string.IsNullOrWhiteSpace(key) ? null : All.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    public static GameProfile? FindFor(ServerDef def)
        => All.FirstOrDefault(x => !string.IsNullOrWhiteSpace(def.GameProfileKey)
               && x.Key.Equals(def.GameProfileKey, StringComparison.OrdinalIgnoreCase)
               && x.GameType == def.GameType)
           ?? All.FirstOrDefault(x => !string.IsNullOrWhiteSpace(def.SteamAppId) && x.SteamAppId == def.SteamAppId)
           ?? All.FirstOrDefault(x => x.GameType == def.GameType && x.GameType != GameType.SteamGeneric);
}
