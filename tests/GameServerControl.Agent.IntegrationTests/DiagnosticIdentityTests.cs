using System.Net;
using System.Net.Http.Json;
using GameServerControl.Agent.Notifications;
using GameServerControl.Agent.Servers;
using GameServerControl.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class DiagnosticIdentityTests
{
    [Fact]
    public async Task Removed_server_history_and_late_operation_cannot_contaminate_reused_ID()
    {
        using var factory = new AgentTestFactory();
        using var client = factory.CreateClientWithToken(AgentTestFactory.AdminToken);
        var registry = factory.Services.GetRequiredService<ServerRegistry>();
        var diagnostics = factory.Services.GetRequiredService<ServerDiagnostics>();
        var old = registry.Get("alpha")!;
        var notifier = new DiscordNotifier(NullLogger<DiscordNotifier>.Instance);
        diagnostics.Record("alpha", "UnexpectedStop", "Error", "old server event");
        var finished = new TaskCompletionSource<ActionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = diagnostics.TrackAsync("alpha", "Backup", () => finished.Task, old with { DiscordWebhookUrl = null }, notifier);
        // Use the actual registered identity for the tracked in-flight operation.
        var registeredOperation = diagnostics.TrackAsync("alpha", "Backup", () => finished.Task, old, notifier);
        Assert.NotEmpty(diagnostics.Snapshot("alpha").Events);

        try
        {
            using var removed = await client.DeleteAsync("/api/servers/alpha");
            Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
            using var added = await client.PostAsJsonAsync("/api/servers",
                old with { Name = "Replacement", DiscordWebhookUrl = null });
            Assert.Equal(HttpStatusCode.OK, added.StatusCode);
            finished.SetResult(new ActionResult(true, "old operation completed", "old"));
            await registeredOperation;
            await operation;

            var now = diagnostics.Snapshot("alpha");
            Assert.Empty(now.Events);
            Assert.Empty(now.Operations);
            Assert.Null(now.LastUnexpectedStopAt);
            var reloaded = new ServerDiagnostics(Path.Combine(factory.TempRoot, "diagnostics"));
            Assert.Empty(reloaded.Snapshot("alpha").Events);
        }
        finally
        {
            finished.TrySetResult(new ActionResult(false, "cancelled", "old"));
            await registeredOperation;
            await operation;
        }
    }
}
