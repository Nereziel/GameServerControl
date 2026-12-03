using GameServerControl.Agent.Servers;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class FakeMaintenanceCleanup : IServerMaintenanceCleanup
{
    public List<string> Removed { get; } = new();
    public Exception? Error { get; set; }
    public Task RemoveForDeletedServerAsync(string serverId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Error is not null) throw Error;
        Removed.Add(serverId);
        return Task.CompletedTask;
    }
}
