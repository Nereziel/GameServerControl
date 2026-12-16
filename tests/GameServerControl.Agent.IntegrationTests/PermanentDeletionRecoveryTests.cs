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
    public async Task Permanent_deletion_refuses_process_restarted_during_cleanup()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return;
        using var factory = new AgentTestFactory();
        var root = Path.Combine(Path.GetTempPath(), "gsc-restarted-delete-" + Guid.NewGuid().ToString("N"));
        var game = Path.Combine(root, "alpha");
        Directory.CreateDirectory(game);
        System.Diagnostics.Process? restarted = null;
        var cleanupStarted = false;
        try
        {
            var exe = Path.Combine(game, "gsc" + Guid.NewGuid().ToString("N")[..10]);
            if (OperatingSystem.IsLinux())
            {
                File.Copy("/bin/sleep", exe);
                File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            else await File.WriteAllTextAsync(exe, "fixture only");

            using var app = factory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Agent:PermanentDeleteRoot"] = root,
                        ["Agent:DisableStatusMonitoring"] = "true",
                        ["Agent:PublicRelay:StatePath"] = Path.Combine(factory.TempRoot, "restart-relay.json")
                    }));
                builder.ConfigureServices(services =>
                    services.AddSingleton<IServerMaintenanceCleanup>(new CallbackMaintenanceCleanup(async ct =>
                    {
                        cleanupStarted = true;
                        if (!OperatingSystem.IsLinux()) return;
                        var start = new System.Diagnostics.ProcessStartInfo(exe)
                        {
                            WorkingDirectory = game,
                            UseShellExecute = false
                        };
                        start.ArgumentList.Add("60");
                        restarted = System.Diagnostics.Process.Start(start)
                            ?? throw new InvalidOperationException("Could not start fixture process.");
                        // Wait for exec to publish its process name in /proc.
                        for (var attempt = 0; attempt < 100; attempt++)
                        {
                            restarted.Refresh();
                            if (restarted.HasExited) throw new InvalidOperationException("Fixture process exited early.");
                            if (restarted.ProcessName == Path.GetFileName(exe)) return;
                            await Task.Delay(20, ct);
                        }
                        throw new InvalidOperationException("Fixture process did not become visible.");
                    })));
            });
            factory.FakeRunner.FindOverride = (_, _) => Task.FromResult(
                new RunnerResponse(true, Pid: cleanupStarted ? 1234 : null));
            using var client = app.CreateClient();
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", AgentTestFactory.AdminToken);
            var registry = app.Services.GetRequiredService<ServerRegistry>();
            var store = app.Services.GetRequiredService<ServerStore>();
            var def = store.Update("alpha", registry.Get("alpha")! with
            {
                GuestWorkingDir = game, GuestExePath = exe, DiscordWebhookUrl = null
            });

            using var response = await client.PostAsJsonAsync("/api/servers/alpha/delete-completely",
                new DeleteServerRequest(def.Name, false));
            var body = await response.Content.ReadFromJsonAsync<DeleteServerResult>();
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.NotNull(body);
            Assert.Equal("still_running", body.Code);
            Assert.False(body.Success);
            Assert.True(cleanupStarted);
            Assert.True(File.Exists(exe));
            Assert.NotNull(registry.Get(def.Id));
            Assert.Null(store.PendingPermanentDeletion(def.Id));
            Assert.Equal(0, factory.FakeRunner.DeprovisionCalls);
        }
        finally
        {
            if (restarted is not null)
            {
                using (restarted)
                {
                    if (!restarted.HasExited)
                    {
                        restarted.Kill();
                        await restarted.WaitForExitAsync();
                    }
                }
            }
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class CallbackMaintenanceCleanup(Func<CancellationToken, Task> callback) : IServerMaintenanceCleanup
    {
        public Task RemoveForDeletedServerAsync(string serverId, CancellationToken ct) => callback(ct);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Permanent_deletion_preserves_requested_backup_or_refuses_if_backup_fails(
        bool createBackup, bool missingSaveDirectory)
    {
        using var factory = new AgentTestFactory();
        var root = Path.Combine(Path.GetTempPath(), "gsc-delete-backup-" + Guid.NewGuid().ToString("N"));
        var game = Path.Combine(root, "alpha");
        var saves = Path.Combine(game, "saves");
        var backupRoot = Path.Combine(factory.TempRoot, "deletion-backups");
        Directory.CreateDirectory(saves);
        try
        {
            var exe = Path.Combine(game, "gsc" + Guid.NewGuid().ToString("N")[..10]);
            var save = Path.Combine(saves, "world.save");
            await File.WriteAllTextAsync(exe, "fixture only");
            await File.WriteAllTextAsync(save, "world before deletion");
            using var app = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Agent:PermanentDeleteRoot"] = root,
                    ["Agent:BackupRoot"] = backupRoot,
                    ["Agent:OffsiteBackupRoot"] = "",
                    ["Agent:DisableStatusMonitoring"] = "true",
                    ["Agent:PublicRelay:StatePath"] = Path.Combine(factory.TempRoot, "delete-backup-relay.json")
                })));
            using var client = app.CreateClient();
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", AgentTestFactory.AdminToken);
            var registry = app.Services.GetRequiredService<ServerRegistry>();
            var store = app.Services.GetRequiredService<ServerStore>();
            var def = store.Update("alpha", registry.Get("alpha")! with
            {
                GuestWorkingDir = game, GuestExePath = exe, DiscordWebhookUrl = null,
                SaveDirs = missingSaveDirectory ? [saves, Path.Combine(game, "missing")] : [saves]
            });
            using var response = await client.PostAsJsonAsync("/api/servers/alpha/delete-completely",
                new DeleteServerRequest(def.Name, createBackup));
            var responseText = await response.Content.ReadAsStringAsync();
            var body = await response.Content.ReadFromJsonAsync<DeleteServerResult>();
            Assert.NotNull(body);
            if (missingSaveDirectory)
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal("backup_failed", body.Code);
                Assert.False(body.Success);
                Assert.False(body.BackupCreated);
                Assert.NotNull(registry.Get(def.Id));
                Assert.Equal("world before deletion", await File.ReadAllTextAsync(save));
                Assert.True(File.Exists(exe));
                Assert.Equal(0, factory.FakeRunner.DeprovisionCalls);
            }
            else
            {
                Assert.True(response.StatusCode == HttpStatusCode.OK, responseText);
                Assert.True(body.Success, body.Message);
                Assert.Equal("deleted", body.Code);
                Assert.Equal(createBackup, body.BackupCreated);
                Assert.Null(registry.Get(def.Id));
                Assert.False(Directory.Exists(game));
            }
            Assert.Null(store.PendingPermanentDeletion(def.Id));

            var archives = Directory.Exists(backupRoot)
                ? Directory.GetFiles(backupRoot, "*.zip", SearchOption.AllDirectories)
                : Array.Empty<string>();
            if (createBackup && !missingSaveDirectory)
            {
                using var archive = System.IO.Compression.ZipFile.OpenRead(Assert.Single(archives));
                var entry = Assert.Single(archive.Entries);
                Assert.Equal("saves/world.save", entry.FullName);
                using var reader = new StreamReader(entry.Open());
                Assert.Equal("world before deletion", await reader.ReadToEndAsync());
            }
            else Assert.Empty(archives);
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
