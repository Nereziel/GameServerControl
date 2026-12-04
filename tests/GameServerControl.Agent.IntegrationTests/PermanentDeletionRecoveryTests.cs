using System.Net;
using System.Net.Http.Json;
using GameServerControl.Agent.Servers;
using GameServerControl.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class PermanentDeletionRecoveryTests
{
    [Fact]
    public async Task Receipt_allows_explicit_recovery_after_files_disappear_but_never_deletes_again()
    {
        using var factory = new AgentTestFactory();
        var root = Path.Combine(Path.GetTempPath(), "gsc-permanent-delete-" + Guid.NewGuid().ToString("N"));
        var game = Path.Combine(root, "alpha");
        Directory.CreateDirectory(game);
        try
        {
            var exe = Path.Combine(game, "server.bin");
            await File.WriteAllTextAsync(exe, "fixture only");
            using var app = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Agent:PermanentDeleteRoot"] = root,
                    ["Agent:DisableStatusMonitoring"] = "true",
                    ["Agent:PublicRelay:StatePath"] = Path.Combine(factory.TempRoot, "recovery-relay.json")
                })));
            using var client = app.CreateClient();
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", AgentTestFactory.AdminToken);
            var registry = app.Services.GetRequiredService<ServerRegistry>();
            var store = app.Services.GetRequiredService<ServerStore>();
            var def = store.Update("alpha", registry.Get("alpha")! with { GuestWorkingDir = game, GuestExePath = exe, DiscordWebhookUrl = null });

            // Simulate process loss after filesystem deletion but before registry persistence.
            Assert.Throws<IOException>(() => store.CommitPermanentDeletion(def, game, true, false,
                () => { }, () => { Directory.Delete(game, true); throw new IOException("simulated interruption"); }));
            Assert.NotNull(registry.Get("alpha"));
            Assert.True(store.PendingPermanentDeletion("alpha")!.BackupCreated);

            using var wrong = await client.PostAsJsonAsync("/api/servers/alpha/delete-completely",
                new DeleteServerRequest("wrong", false));
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
            Assert.NotNull(registry.Get("alpha"));

            using var result = await client.PostAsJsonAsync("/api/servers/alpha/delete-completely",
                new DeleteServerRequest(def.Name, true));
            var responseText = await result.Content.ReadAsStringAsync();
            Assert.True(result.StatusCode == HttpStatusCode.OK, $"HTTP {(int)result.StatusCode}: {responseText}");
            var body = await result.Content.ReadFromJsonAsync<DeleteServerResult>();
            Assert.NotNull(body);
            Assert.True(body.Success, body.Message);
            Assert.Equal("deletion_recovered", body.Code);
            Assert.True(body.BackupCreated);
            Assert.Null(registry.Get("alpha"));
            Assert.Null(store.PendingPermanentDeletion("alpha"));
            Assert.False(Directory.Exists(game));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void Metadata_recovery_refuses_a_recreated_directory_and_never_invokes_file_deletion()
    {
        using var factory = new AgentTestFactory();
        using var client = factory.CreateClientWithToken(AgentTestFactory.AdminToken);
        var registry = factory.Services.GetRequiredService<ServerRegistry>();
        var store = factory.Services.GetRequiredService<ServerStore>();
        var def = registry.Get("alpha")!;
        var root = def.GuestWorkingDir;
        Assert.Throws<IOException>(() => store.CommitPermanentDeletion(def, root, false, false,
            () => { }, () => throw new IOException("simulated interruption")));
        var invoked = false;
        Assert.Throws<InvalidOperationException>(() => store.CommitPermanentDeletion(def, root, false, true,
            () => { }, () => invoked = true));
        Assert.False(invoked);
        Assert.Throws<InvalidOperationException>(() => store.CommitPermanentDeletion(def, root, false, false,
            () => { }, () => invoked = true));
        Assert.False(invoked);
        // A metadata edit cannot silently erase the prior destructive intent.
        var renamed = store.Update(def.Id, def with { Name = def.Name + " renamed", DiscordWebhookUrl = null });
        Assert.NotNull(store.PendingPermanentDeletion(renamed.Id));
        Assert.Throws<InvalidOperationException>(() => store.CommitPermanentDeletion(renamed, root, false, false,
            () => { }, () => invoked = true));
        Assert.False(invoked);
        Assert.True(File.Exists(def.GuestExePath));
        Assert.NotNull(registry.Get("alpha"));
        Assert.True(store.Delete("alpha"));
        Assert.Null(store.PendingPermanentDeletion("alpha"));
        Assert.NotNull(store.Add(def with { DiscordWebhookUrl = null }));
        Assert.Null(store.PendingPermanentDeletion("alpha"));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_of_interrupted_delete_refuses_restored_directory(bool rename)
    {
        using var factory = new AgentTestFactory();
        var root = Path.Combine(Path.GetTempPath(), "gsc-recreated-delete-" + Guid.NewGuid().ToString("N"));
        var game = Path.Combine(root, "alpha");
        Directory.CreateDirectory(game);
        try
        {
            var exe = Path.Combine(game, "server.bin");
            await File.WriteAllTextAsync(exe, "original fixture");
            using var app = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Agent:PermanentDeleteRoot"] = root,
                    ["Agent:DisableStatusMonitoring"] = "true",
                    ["Agent:PublicRelay:StatePath"] = Path.Combine(factory.TempRoot, "recreated-relay.json")
                })));
            using var client = app.CreateClient();
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", AgentTestFactory.AdminToken);
            var registry = app.Services.GetRequiredService<ServerRegistry>();
            var store = app.Services.GetRequiredService<ServerStore>();
            var def = store.Update("alpha", registry.Get("alpha")! with { GuestWorkingDir = game, GuestExePath = exe, DiscordWebhookUrl = null });
            Assert.Throws<IOException>(() => store.CommitPermanentDeletion(def, game, false, false,
                () => { }, () => { Directory.Delete(game, true); throw new IOException("interrupted"); }));
            Directory.CreateDirectory(game);
            await File.WriteAllTextAsync(exe, "replacement server");
            var save = Path.Combine(game, "world.save");
            await File.WriteAllTextAsync(save, "restored world");
            if (rename)
                def = store.Update(def.Id, def with { Name = def.Name + " restored" });

            using var response = await client.PostAsJsonAsync("/api/servers/alpha/delete-completely",
                new DeleteServerRequest(def.Name, false));
            var body = await response.Content.ReadFromJsonAsync<DeleteServerResult>();
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.NotNull(body);
            Assert.Equal("delete_recovery_conflict", body.Code);
            Assert.False(body.Success);
            Assert.Equal("replacement server", await File.ReadAllTextAsync(exe));
            Assert.Equal("restored world", await File.ReadAllTextAsync(save));
            Assert.NotNull(registry.Get(def.Id));
            Assert.NotNull(store.PendingPermanentDeletion(def.Id));

            // Ordinary unregister resolves the stale metadata without deleting
            // the operator's restored files.
            Assert.True(store.Delete(def.Id));
            Assert.Null(store.PendingPermanentDeletion(def.Id));
            Assert.True(File.Exists(save));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Permanent_deletion_never_accepts_the_volume_root()
    {
        using var factory = new AgentTestFactory();
        using var client = factory.CreateClientWithToken(AgentTestFactory.AdminToken);
        var registry = factory.Services.GetRequiredService<ServerRegistry>();
        var store = factory.Services.GetRequiredService<ServerStore>();
        var root = Path.GetPathRoot(factory.TempRoot)!;
        var def = store.Update("alpha", registry.Get("alpha")! with
        {
            GuestWorkingDir = root, DiscordWebhookUrl = null
        });
        using var response = await client.PostAsJsonAsync("/api/servers/alpha/delete-completely",
            new DeleteServerRequest(def.Name, false));
        var body = await response.Content.ReadFromJsonAsync<DeleteServerResult>();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotNull(body);
        Assert.Equal("unsafe_path", body.Code);
        Assert.Contains("drive/filesystem root", body.Message);
        Assert.NotNull(registry.Get("alpha"));
        Assert.Null(store.PendingPermanentDeletion("alpha"));
    }

}
