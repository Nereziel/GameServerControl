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

    // Persist remote cleanup before removing the definition; a crash afterward
    // cannot orphan the route merely because the server is no longer registered.
    public Task<bool> StageRelayAsync(string id, CancellationToken ct)
        => relay.RemoveServerAsync(id, ct);

    public void Complete(string id)
    {
        tail.Stop(id);
        tracker.Remove(id);
        updates.Remove(id);
        alerts.Remove(id);
    }
}
