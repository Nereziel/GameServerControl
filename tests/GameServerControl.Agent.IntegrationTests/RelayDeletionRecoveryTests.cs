using System.Net;
using GameServerControl.Agent.Networking;
using GameServerControl.Agent.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class RelayDeletionRecoveryTests
{
    [Fact]
    public async Task Failed_relay_delete_is_retried_after_agent_restart_and_removed_only_after_acknowledgment()
    {
        using var factory = new AgentTestFactory();
        using var client = factory.CreateClientWithToken(AgentTestFactory.AdminToken);
        var registry = factory.Services.GetRequiredService<ServerRegistry>();
        var env = factory.Services.GetRequiredService<IHostEnvironment>();
        var statePath = Path.Combine(factory.TempRoot, "relay-recovery.json");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agent:DataDir"] = factory.TempRoot,
            ["Agent:PublicRelay:StatePath"] = statePath,
            ["Agent:PublicRelay:Url"] = "https://relay.example.invalid",
            ["Agent:PublicRelay:ApiToken"] = "integration-relay-token-0123456789",
            ["Agent:PublicRelay:NodeId"] = "node"
        }).Build();

        var first = new RelayHandler(HttpStatusCode.ServiceUnavailable);
        using var firstHttp = new HttpClient(first);
        var manager = new PublicRelayManager(config, env, registry, NullLogger<PublicRelayManager>.Instance, firstHttp);
        Assert.False(await manager.RemoveServerAsync("alpha"));
        Assert.Equal(new[] { "DELETE /api/routes/node-alpha" }, first.Requests);
        Assert.Contains("node-alpha", await File.ReadAllTextAsync(statePath));
        Assert.DoesNotContain("integration-relay-token-0123456789", await File.ReadAllTextAsync(statePath));

        var next = new RelayHandler(HttpStatusCode.NoContent);
        using var nextHttp = new HttpClient(next);
        var restarted = new PublicRelayManager(config, env, registry, NullLogger<PublicRelayManager>.Instance, nextHttp);
        await restarted.RetryPendingDeletesAsync();
        Assert.Equal(new[] { "DELETE /api/routes/node-alpha" }, next.Requests);
        await restarted.RetryPendingDeletesAsync();
        Assert.Single(next.Requests);
        Assert.DoesNotContain("node-alpha", await File.ReadAllTextAsync(statePath));

        var again = new PublicRelayManager(config, env, registry, NullLogger<PublicRelayManager>.Instance, nextHttp);
        await again.RetryPendingDeletesAsync();
        Assert.Single(next.Requests);
    }

    private sealed class RelayHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.Method.Method + " " + request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }
}
