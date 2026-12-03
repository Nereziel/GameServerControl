using System.Net;
using System.Net.Http.Json;
using System.Text;
using GameServerControl.Agent.Config;
using GameServerControl.Agent.Servers;
using GameServerControl.Shared;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class PreReleaseReliabilityTests
{
    [Theory]
    [InlineData(200, "{\"success\":true,\"message\":\"done\"}", 0)]
    [InlineData(200, "{\"success\":false,\"message\":\"busy\"}", 5)]
    [InlineData(409, "{\"success\":true}", 5)]
    [InlineData(200, "{\"message\":\"missing result\"}", 5)]
    [InlineData(200, "not json", 5)]
    [InlineData(204, "", 5)]
    public async Task Scheduled_maintenance_uses_the_action_result(int status, string body, int expected)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        Assert.Equal(expected, await ScheduledMaintenanceCommand.GetExitCodeAsync(response));
    }

    [Fact]
    public async Task Conflicting_file_edits_cannot_both_overwrite_the_same_revision()
    {
        using var factory = new AgentTestFactory();
        using var client = factory.CreateClientWithToken(AgentTestFactory.AdminToken);
        var service = factory.Services.GetRequiredService<ServerConfigFileService>();
        var path = Path.Combine(factory.TempRoot, "alpha-game", "settings.json");
        await File.WriteAllTextAsync(path, "{\"value\":0}");
        var original = await service.ReadAsync("alpha", "settings.json");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Write(string value)
        {
            await ready.Task;
            try
            {
                await service.WriteAsync("alpha", new ServerConfigFileWriteRequest("settings.json", value, original.Sha256));
                return true;
            }
            catch (ServerConfigFileConflictException) { return false; }
        }
        var one = Write("{\"value\":1}");
        var two = Write("{\"value\":2}");
        ready.SetResult();
        var results = await Task.WhenAll(one, two);
        Assert.Single(results.Where(x => x));
        var history = await service.HistoryAsync("alpha", "settings.json");
        Assert.Single(history);
        Assert.Equal(results[0] ? "{\"value\":1}" : "{\"value\":2}", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task File_mod_schedule_and_backup_mutations_respect_the_lifecycle_gate()
    {
        using var factory = new AgentTestFactory();
        using var client = factory.CreateClientWithToken(AgentTestFactory.AdminToken);
        var gate = factory.Services.GetRequiredService<ServerLifecycleGate>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = gate.RunExclusiveAsync("alpha", async () =>
        {
            entered.SetResult();
            await release.Task;
            return new ActionResult(true, "done", null);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            using var config = await client.PutAsJsonAsync("/api/servers/alpha/config", new Dictionary<string, string>());
            using var file = await client.PutAsJsonAsync("/api/servers/alpha/files/content", new ServerConfigFileWriteRequest("settings.json", "{}"));
            using var restore = await client.PostAsJsonAsync("/api/servers/alpha/files/restore", new ServerConfigFileRestoreRequest("settings.json", "old.bak"));
            using var mod = await client.DeleteAsync("/api/servers/alpha/mods/example");
            using var schedule = await client.DeleteAsync("/api/servers/alpha/schedule");
            using var backupDelete = await client.DeleteAsync("/api/servers/alpha/backups/example.zip");
            foreach (var response in new[] { config, file, restore, mod, schedule, backupDelete })
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            using var backup = await client.PostAsync("/api/servers/alpha/backup", null);
            var result = await backup.Content.ReadFromJsonAsync<ActionResult>();
            Assert.False(result!.Success);
        }
        finally { release.TrySetResult(); await active; }
    }

    [Fact]
    public async Task Invalid_reload_reports_failure_and_keeps_last_valid_registry()
    {
        using var factory = new AgentTestFactory();
        using var client = factory.CreateClientWithToken(AgentTestFactory.AdminToken);
        var registry = factory.Services.GetRequiredService<ServerRegistry>();
        Assert.NotNull(registry.Get("alpha"));
        await File.WriteAllTextAsync(factory.ServersPath, "{ invalid");
        using var response = await client.PostAsync("/api/servers/reload", null);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.NotNull(registry.Get("alpha"));
    }
}
