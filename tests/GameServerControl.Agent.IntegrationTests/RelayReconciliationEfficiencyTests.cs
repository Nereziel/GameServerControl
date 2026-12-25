using GameServerControl.Relay;
using GameServerControl.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class RelayReconciliationEfficiencyTests
{
    [Fact]
    public async Task Unchanged_ruleset_skips_iptables_checks_but_drift_triggers_reconciliation()
    {
        if (!OperatingSystem.IsLinux()) return;

        var dir = Path.Combine(Path.GetTempPath(), "gsc-relay-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var iptables = Path.Combine(dir, "iptables");
            var iptablesSave = Path.Combine(dir, "iptables-save");
            var log = Path.Combine(dir, "calls.log");
            var ruleset = Path.Combine(dir, "ruleset.txt");

            File.WriteAllText(iptables, "#!/bin/sh\nif [ \"$1\" = \"--version\" ]; then echo 'iptables v1.8.9 (nf_tables)'; exit 0; fi\necho \"$*\" >> '" + log + "'\nexit 0\n");
            File.WriteAllText(iptablesSave,
                "#!/bin/sh\nif [ \"$1\" = \"--version\" ]; then echo 'iptables-save v1.8.9 (nf_tables)'; exit 0; fi\nprintf '# Generated at %s\\n' \"$(date +%s%N)\"\ncat '" + ruleset + "'\n");
            const string snapshot =
                "*nat\n:PREROUTING ACCEPT [0:0]\n:GSC_RELAY_DNAT - [0:0]\n:GSC_RELAY_SNAT - [0:0]\nCOMMIT\n" +
                "*filter\n:FORWARD DROP [0:0]\n:GSC_RELAY_FWD - [0:0]\nCOMMIT\n";
            File.WriteAllText(ruleset, snapshot);
            File.SetUnixFileMode(iptables,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(iptablesSave,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Relay:IptablesPath"] = iptables,
                ["Relay:IptablesSavePath"] = iptablesSave,
                ["Relay:PublicInterface"] = "ens18",
                ["Relay:TailscaleInterface"] = "tailscale0"
            }).Build();

            var relay = new IptablesRelay(config, NullLogger<IptablesRelay>.Instance);
            var routes = new[]
            {
                new RelayRouteDefinition("test", "100.100.10.1", [
                    new RelayRoutePort("Game", NetworkProtocol.Udp, 7777, null, 7777, null)
                ])
            };

            await relay.EnsureAsync(routes);
            var initialChecks = File.ReadAllLines(log).Length;
            Assert.True(initialChecks > 5);

            // Timestamp comments vary every snapshot but must not trigger repairs.
            await relay.EnsureAsync(routes);
            Assert.Equal(initialChecks, File.ReadAllLines(log).Length);

            // Built-in chain counters change under normal game traffic.
            File.WriteAllText(ruleset, snapshot.Replace("[0:0]", "[123:45678]"));
            await relay.EnsureAsync(routes);
            Assert.Equal(initialChecks, File.ReadAllLines(log).Length);

            // An out-of-band firewall change must force the original full check path.
            File.WriteAllText(ruleset, snapshot.Replace(":GSC_RELAY_SNAT - [0:0]\n",
                ":GSC_RELAY_SNAT - [0:0]\n-A GSC_RELAY_DNAT -j DROP\n"));
            await relay.EnsureAsync(routes);
            var afterDrift = File.ReadAllLines(log).Length;
            Assert.True(afterDrift > initialChecks);
            Assert.Contains(File.ReadAllLines(log).Skip(initialChecks), line => line.Contains("-F GSC_RELAY_DNAT"));

            await relay.EnsureAsync(routes);
            Assert.Equal(afterDrift, File.ReadAllLines(log).Length);

            // Explicit rebuild establishes a baseline without an immediate second rebuild.
            await relay.RebuildAsync(routes);
            var afterMutation = File.ReadAllLines(log).Length;
            await relay.EnsureAsync(routes);
            Assert.Equal(afterMutation, File.ReadAllLines(log).Length);

            // A persisted desired route change (e.g. after a failed state save)
            // must not be hidden by a cached firewall snapshot.
            var changed = new[] { routes[0] with { TargetAddress = "100.100.10.2" } };
            await relay.RebuildAsync(changed);
            var afterChanged = File.ReadAllLines(log).Length;
            await relay.EnsureAsync(routes);
            Assert.True(File.ReadAllLines(log).Length > afterChanged);
            var repaired = File.ReadAllLines(log).Length;
            await relay.EnsureAsync(routes);
            Assert.Equal(repaired, File.ReadAllLines(log).Length);

            // A true policy change must not be confused with counters.
            File.WriteAllText(ruleset, snapshot.Replace(":FORWARD DROP", ":FORWARD ACCEPT"));
            await relay.EnsureAsync(routes);
            Assert.True(File.ReadAllLines(log).Length > repaired);

            // Missing COMMIT means the snapshot is incomplete: don't cache it.
            File.WriteAllText(ruleset, snapshot[..snapshot.LastIndexOf("COMMIT", StringComparison.Ordinal)]);
            await relay.EnsureAsync(routes);
            var incomplete = File.ReadAllLines(log).Length;
            await relay.EnsureAsync(routes);
            Assert.True(File.ReadAllLines(log).Length > incomplete);
            File.WriteAllText(ruleset, snapshot);

            // Sorted range validation still rejects nested and equal endpoints,
            // while permitting independent TCP/UDP use of the same public port.
            var overlap = new[] { routes[0], new RelayRouteDefinition("other", "100.100.10.2", [
                new RelayRoutePort("Range", NetworkProtocol.Udp, 7776, 7778, 7776, 7778)]) };
            await Assert.ThrowsAsync<ArgumentException>(() => relay.RebuildAsync(overlap));
            var independent = new[] { routes[0], new RelayRouteDefinition("other", "100.100.10.2", [
                new RelayRoutePort("TCP", NetworkProtocol.Tcp, 7777, null, 7777, null)]) };
            await relay.RebuildAsync(independent);

            // Mismatched iptables backends must never enable snapshot caching.
            File.WriteAllText(iptablesSave,
                "#!/bin/sh\nif [ \"$1\" = \"--version\" ]; then echo 'iptables-save v1.8.9 (legacy)'; exit 0; fi\ncat '" + ruleset + "'\n");
            var mismatch = new IptablesRelay(config, NullLogger<IptablesRelay>.Instance);
            await mismatch.EnsureAsync(routes);
            var beforeMismatchedCheck = File.ReadAllLines(log).Length;
            await mismatch.EnsureAsync(routes);
            Assert.True(File.ReadAllLines(log).Length > beforeMismatchedCheck);

            // Without iptables-save, always fall back to the original full check.
            File.Delete(iptablesSave);
            var prior = File.ReadAllLines(log).Length;
            await relay.EnsureAsync(routes);
            Assert.True(File.ReadAllLines(log).Length > prior);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
