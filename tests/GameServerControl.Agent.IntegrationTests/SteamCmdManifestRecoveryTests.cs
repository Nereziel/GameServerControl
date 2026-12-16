using GameServerControl.Agent.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class SteamCmdManifestRecoveryTests
{
    [Theory]
    [InlineData("4019830", "4019831", "success")]
    [InlineData("896660", "896661", "success")]
    [InlineData("4019830", "4019831", "retry-fails")]
    [InlineData("4019830", "4019831", "retry-recreates")]
    [InlineData("4019830", "4019831", "generic")]
    [InlineData("4019830", "4019831", "old-log")]
    [InlineData("4019830", "4019831", "wrong-app")]
    [InlineData("4019830", "4019831", "wrong-depot")]
    [InlineData("4019830", "4019831", "wrong-manifest")]
    [InlineData("4019830", "4019831", "wrong-folder")]
    [InlineData("4019830", "4019831", "same-build")]
    [InlineData("4019830", "4019831", "subscription")]
    [InlineData("4019830", "4019831", "disk-error")]
    [InlineData("4019830", "4019831", "linked-acf")]
    public async Task Only_confirmed_installed_depot_denial_triggers_a_single_metadata_recovery(
        string appId, string depotId, string scenario)
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "gsc-manifest-" + Guid.NewGuid().ToString("N"));
        var game = Path.Combine(root, "game with spaces");
        var steamapps = Path.Combine(game, "steamapps");
        var acf = Path.Combine(steamapps, $"appmanifest_{appId}.acf");
        var logs = Path.Combine(root, "logs");
        var log = Path.Combine(logs, "content_log.txt");
        var script = Path.Combine(root, "steamcmd-stub");
        var attempts = Path.Combine(root, "attempts");
        const string oldManifest = "8863145553754696730";
        Directory.CreateDirectory(steamapps);
        Directory.CreateDirectory(logs);
        try
        {
            var original = $$"""
                "AppState"
                {
                    "appid" "{{appId}}"
                    "StateFlags" "6"
                    "buildid" "26670300"
                    "TargetBuildID" "{{(scenario == "same-build" ? "26670300" : "27267061")}}"
                    "InstalledDepots"
                    {
                        "{{depotId}}"
                        {
                            "manifest" "{{oldManifest}}"
                            "size" "4607307393"
                        }
                    }
                }
                """;
            var linkedTarget = Path.Combine(root, "other-manifest.acf");
            if (scenario == "linked-acf")
            {
                File.WriteAllText(linkedTarget, original);
                File.CreateSymbolicLink(acf, linkedTarget);
            }
            else File.WriteAllText(acf, original);
            var save = Path.Combine(game, "world-save.dat");
            File.WriteAllText(save, "unchanged world");
            var unrelated = Path.Combine(steamapps, "appmanifest_999.acf");
            File.WriteAllText(unrelated, "unrelated app");
            var reportedApp = scenario == "wrong-app" ? "999" : appId;
            var reportedDepot = scenario == "wrong-depot" ? "999" : depotId;
            var reportedManifest = scenario == "wrong-manifest" ? "1858471782356652564" : oldManifest;
            var reportedFolder = scenario == "wrong-folder" ? Path.Combine(root, "other-game") : game;
            var evidence = $$"""
                [2026-12-16 19:08:04] Loaded 1 apps from install folder "{{reportedFolder}}/steamapps/appmanifest_*.acf".
                [2026-12-16 19:08:05] CDepotDownloadMgr::BYldRequestDepotManifest(App: {{reportedApp}}, Depot: {{reportedDepot}}, Manifest: {{reportedManifest}}, branch: ): Failed to get manifest request code, 'Access Denied'
                [2026-12-16 19:08:06] AppID {{appId}} update canceled : Failed downloading 1 manifests (No connection)
                """;
            File.WriteAllText(log, scenario == "old-log" ? evidence + "\n" : "previous unrelated session\n");
            var freshLog = scenario is "generic" or "old-log" ? "ordinary network failure" : evidence;
            var extraError = scenario == "subscription" ? "No subscription" :
                scenario == "disk-error" ? "Disk write failure" : "";
            var retryOutput = scenario switch
            {
                "retry-fails" => "exit 8",
                "retry-recreates" => $"printf '%s' 'new partial metadata' > '{acf}'\nexit 8",
                _ => $"printf '%s' 'new metadata' > '{acf}'\necho \"Success! App '{appId}' fully installed.\"\nexit 0"
            };

            File.WriteAllText(script, $$"""
                #!/bin/sh
                echo called >> '{{attempts}}'
                if [ -e '{{acf}}' ]; then
                  cat >> '{{log}}' <<'GSC_CONTENT_LOG'
                {{freshLog}}
                GSC_CONTENT_LOG
                  echo "Update state (0x0) unknown, progress: 0.00 (0 / 0)"
                  echo "Error! App '{{appId}}' state is 0x6 after update job."
                  echo '{{extraError}}'
                  exit 8
                fi
                {{retryOutput}}
                """);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agent:SteamCmdPath"] = script
            }).Build();
            var manager = new SteamCmdManager(config, NullLogger<SteamCmdManager>.Instance);
            var output = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var result = await manager.RunAppUpdateAsync(game, appId, (line, _) => output.Enqueue(line), CancellationToken.None);

            var expectedRecovery = scenario is "success" or "retry-fails" or "retry-recreates";
            Assert.Equal(scenario == "success", result.Ok);
            Assert.Equal(scenario == "success" ? 0 : 8, result.ExitCode);
            Assert.Equal(expectedRecovery ? 2 : 1, File.ReadAllLines(attempts).Length);
            var backups = Directory.GetFiles(steamapps, $"appmanifest_{appId}.acf.bak-*");
            if (expectedRecovery)
            {
                Assert.Single(backups);
                Assert.Equal(original, File.ReadAllText(backups[0]));
                Assert.Contains(output, line => line.Contains("Steam denied access to installed depot", StringComparison.Ordinal));
            }
            else Assert.Empty(backups);
            Assert.Equal(scenario switch { "success" => "new metadata", "retry-recreates" => "new partial metadata", _ => original }, File.ReadAllText(acf));
            Assert.Equal("unchanged world", File.ReadAllText(save));
            Assert.Equal("unrelated app", File.ReadAllText(unrelated));
            if (scenario == "linked-acf") Assert.Equal(original, File.ReadAllText(linkedTarget));
        }
        finally { Directory.Delete(root, true); }
    }
}
