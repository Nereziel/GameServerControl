using Microsoft.Extensions.Logging;

namespace GameServerControl.Agent.Servers;

public sealed class RestoreSwapStep
{
    public required string Target { get; init; }
    public required string Stage { get; init; }
    public required string Old { get; init; }
    public bool IsFile { get; init; }
    public bool HadOriginal { get; init; }
    public bool OriginalMoved { get; set; }
    public bool StageMoved { get; set; }
}

/// <summary>
/// Apply a prepared restore with a reversible phase separate from committed
/// original-data cleanup. On rollback failures never delete the last old copy.
/// </summary>
public static class BackupRestoreSwapTransactions
{
    public static void Commit(
        IReadOnlyList<RestoreSwapStep> swaps, CancellationToken ct = default,
        Action<string, string>? moveDirectory = null)
    {
        var move = moveDirectory ?? Directory.Move;
        foreach (var swap in swaps)
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(swap.Target)
                ?? throw new InvalidOperationException("Save directory has no parent."));
            if (swap.HadOriginal)
            {
                Move(swap, swap.Target, swap.Old, move);
                swap.OriginalMoved = true;
            }
            Move(swap, swap.Stage, swap.Target, move);
            swap.StageMoved = true;
        }
    }

    private static bool Exists(RestoreSwapStep step, string path) => step.IsFile ? File.Exists(path) : Directory.Exists(path);
    private static void Move(RestoreSwapStep step, string source, string destination, Action<string,string> moveDirectory)
    {
        if (step.IsFile) File.Move(source, destination);
        else moveDirectory(source, destination);
    }

    public static bool Rollback(IReadOnlyList<RestoreSwapStep> swaps, ILogger? logger = null)
    {
        var success = true;
        foreach (var swap in swaps.AsEnumerable().Reverse())
        {
            try
            {
                if (swap.OriginalMoved && Exists(swap, swap.Old))
                {
                    if (swap.StageMoved && Exists(swap, swap.Target))
                    {
                        // Retain newly restored files until the original is back.
                        if (Exists(swap, swap.Stage))
                            throw new IOException("Rollback staging directory already exists.");
                        Move(swap, swap.Target, swap.Stage, Directory.Move);
                    }
                    if (!Exists(swap, swap.Target))
                        Move(swap, swap.Old, swap.Target, Directory.Move);
                }
                else if (swap.StageMoved && !swap.HadOriginal && Exists(swap, swap.Target))
                {
                    if (Exists(swap, swap.Stage))
                        throw new IOException("Rollback staging directory already exists.");
                    Move(swap, swap.Target, swap.Stage, Directory.Move);
                }
                if (swap.OriginalMoved && Exists(swap, swap.Old))
                    success = false;
            }
            catch (Exception ex)
            {
                success = false;
                logger?.LogError(ex, "Restore rollback could not recover original at {Path}; retained copy may remain at {Old}", swap.Target, swap.Old);
            }
        }
        return success;
    }

    public static bool CleanupCommitted(
        IReadOnlyList<RestoreSwapStep> swaps, ILogger? logger = null,
        Action<string>? deleteDirectory = null)
    {
        // This is a post-commit operation; cleanup errors MUST NOT rollback.
        var delete = deleteDirectory ?? (path => Directory.Delete(path, recursive: true));
        var retained = false;
        foreach (var swap in swaps.Where(s => s.OriginalMoved))
        {
            try { if (Exists(swap, swap.Old)) { if (swap.IsFile) File.Delete(swap.Old); else delete(swap.Old); } }
            catch (Exception ex)
            {
                retained = true;
                logger?.LogWarning(ex, "Old save copy retained after restore at {Path}", swap.Old);
            }
        }
        return retained;
    }
}
