using GameServerControl.Agent.Logs;
using GameServerControl.Agent.Networking;

namespace GameServerControl.Agent.Servers;

public interface IServerMaintenanceCleanup
{
    Task RemoveForDeletedServerAsync(string serverId, CancellationToken ct);
}

/// <summary>Common cleanup for unregistering a server and deleting its files permanently.
/// Callers hold the server lifecycle gate throughout both phases.</summary>
public sealed class ServerRemovalCleanup(
    IServerMaintenanceCleanup scheduler, LogTailService tail, StatusTracker tracker,
    ServerUpdateConsole updates, ServerAlertPolicy alerts, PublicRelayManager relay)
{
    public Task PrepareAsync(string id, CancellationToken ct)
        => scheduler.RemoveForDeletedServerAsync(id, ct);

    public async Task<bool> CompleteAsync(string id)
    {
        tail.Stop(id);
        tracker.Remove(id);
        updates.Remove(id);
        alerts.Remove(id);
        return await relay.RemoveServerAsync(id, CancellationToken.None);
    }
}
