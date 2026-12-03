using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace GameServerControl.Agent.Servers;

/// <summary>
/// Read-only Task Scheduler COM probe. Never infer absence from localized console
/// output, permission failures, service errors or timeouts.
/// </summary>
public static class WindowsTaskQuery
{
    // One bounded, read-only RPC in flight. If a timeout occurs, the gate stays
    // owned by that worker until it actually returns; no unbounded hung workers.
    private static readonly SemaphoreSlim QueryGate = new(1, 1);

    // HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND); used ONLY after Connect and
    // GetFolder("\\") succeed, and ONLY for GetTask on that folder.
    public static bool IsMissingTaskError(int hresult) => hresult == unchecked((int)0x80070002);

    public static Task<string?> ReadXmlAsync(string taskName, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows Task Scheduler is unavailable.");
        if (string.IsNullOrWhiteSpace(taskName) || taskName.Contains('\\') || taskName.Contains('/'))
            throw new ArgumentException("Expected a task name in the root Task Scheduler folder.", nameof(taskName));

        return ReadWindowsAsync(taskName, ct);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<string?> ReadWindowsAsync(string taskName, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await QueryGate.WaitAsync(timeout.Token);
            var worker = Task.Run(() =>
            {
                try { return ReadCore(taskName); }
                finally { QueryGate.Release(); }
            });
            // Observe faults even if the bounded caller has already timed out.
            _ = worker.ContinueWith(t => { _ = t.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return await worker.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Windows Task Scheduler query timed out.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadCore(string taskName)
    {
        object? service = null, folder = null, task = null;
        try
        {
            var serviceType = Type.GetTypeFromProgID("Schedule.Service")
                ?? throw new InvalidOperationException("Windows Task Scheduler COM service is unavailable.");
            service = Activator.CreateInstance(serviceType)
                ?? throw new InvalidOperationException("Windows Task Scheduler COM service could not be activated.");
            ((dynamic)service).Connect();
            folder = ((dynamic)service).GetFolder("\\");
            if (folder is null) throw new InvalidOperationException("Windows Task Scheduler root folder is unavailable.");
            try { task = ((dynamic)folder).GetTask(taskName); }
            catch (Exception ex) when (IsMissingTaskError(ex.HResult)) { return null; }

            if (task is null) throw new InvalidOperationException("Task Scheduler returned an empty task object.");
            return (string)((dynamic)task).Xml;
        }
        catch (Exception ex)
        {
            // Do not embed XML or legacy task credentials in an API error.
            throw new InvalidOperationException($"Could not read scheduled task {taskName} (HRESULT 0x{ex.HResult:X8}). Check Task Scheduler permissions and service health.", ex);
        }
        finally
        {
            Release(task);
            Release(folder);
            Release(service);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.ReleaseComObject(value);
    }
}
