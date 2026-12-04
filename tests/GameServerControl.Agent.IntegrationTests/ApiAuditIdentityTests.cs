using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GameServerControl.Agent.Servers;
using GameServerControl.Shared;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class ApiAuditIdentityTests
{
    [Fact]
    public async Task Identity_and_deletion_use_standard_auth_and_audit_records_denials_and_business_failure()
    {
        using var factory = new AgentTestFactory();
        using var admin = factory.CreateClientWithToken(AgentTestFactory.AdminToken);
        using var viewer = factory.CreateClientWithToken(factory.CreateReadOnlyToken());
        using var anonymous = factory.CreateClient();
        using var identity = await admin.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, identity.StatusCode);
        using var me = JsonDocument.Parse(await identity.Content.ReadAsStringAsync());
        Assert.Equal("Admin", me.RootElement.GetProperty("role").GetString());
        using var viewerIdentity = await viewer.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, viewerIdentity.StatusCode);
        using var absent = await anonymous.GetAsync("/api/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, absent.StatusCode);

        using var denied = await viewer.PostAsJsonAsync("/api/servers/alpha/delete-completely",
            new DeleteServerRequest("Alpha", false));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var invalid = await admin.PostAsync("/api/servers/alpha/delete-completely",
            new StringContent("{invalid", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("invalid_request", (await invalid.Content.ReadFromJsonAsync<DeleteServerResult>())!.Code);
        using var incorrect = await admin.PostAsJsonAsync("/api/servers/alpha/delete-completely",
            new DeleteServerRequest("not the name", false));
        Assert.Equal(HttpStatusCode.BadRequest, incorrect.StatusCode);
        Assert.Equal("confirmation_mismatch", (await incorrect.Content.ReadFromJsonAsync<DeleteServerResult>())!.Code);

        var gate = factory.Services.GetRequiredService<ServerLifecycleGate>();
        using var backup = await gate.RunExclusiveAsync("alpha",
            () => admin.PostAsync("/api/servers/alpha/backup", null),
            () => throw new InvalidOperationException("test gate unexpectedly busy"));
        Assert.Equal(HttpStatusCode.OK, backup.StatusCode);
        Assert.False((await backup.Content.ReadFromJsonAsync<ActionResult>())!.Success);

        var entries = Directory.EnumerateFiles(Path.Combine(factory.TempRoot, "audit"), "audit-*.jsonl")
            .SelectMany(File.ReadLines).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Assert.Contains(entries, e => e.GetProperty("path").GetString() == "/api/servers/alpha/delete-completely" &&
            e.GetProperty("status").GetInt32() == 403);
        Assert.Contains(entries, e => e.GetProperty("resultCode").GetString() == "confirmation_mismatch" &&
            !e.GetProperty("success").GetBoolean());
        Assert.Contains(entries, e => e.GetProperty("path").GetString() == "/api/servers/alpha/backup" &&
            e.GetProperty("status").GetInt32() == 200 && !e.GetProperty("success").GetBoolean());
        Assert.NotNull(factory.Services.GetRequiredService<ServerRegistry>().Get("alpha"));
    }

    [Fact]
    public async Task Noncanonical_ID_cannot_mutate_an_existing_server_and_duplicate_reload_is_rejected()
    {
        using var factory = new AgentTestFactory();
        using var admin = factory.CreateClientWithToken(AgentTestFactory.AdminToken);
        var registry = factory.Services.GetRequiredService<ServerRegistry>();
        var store = factory.Services.GetRequiredService<ServerStore>();
        var def = registry.Get("alpha")!;
        Assert.Null(registry.Get("ALPHA"));
        Assert.Throws<KeyNotFoundException>(() => store.Update("ALPHA", def));
        Assert.False(store.Delete("ALPHA"));
        Assert.False(ServerIds.IsValid("alpha\n"));
        using var response = await admin.PutAsJsonAsync("/api/servers/ALPHA", def);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var denied = await admin.DeleteAsync("/api/servers/ALPHA");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

        var good = File.ReadAllText(factory.ServersPath);
        var root = System.Text.Json.Nodes.JsonNode.Parse(good)!.AsObject();
        var entries = root["Servers"]!.AsArray();
        entries.Add(entries[0]!.DeepClone());
        File.WriteAllText(factory.ServersPath, root.ToJsonString());
        Assert.False(registry.Reload());
        Assert.Equal(2, registry.All.Count);
        Assert.Throws<InvalidDataException>(() => store.Add(def with { Id = "gamma", DiscordWebhookUrl = null }));
    }
}
