using GameServerControl.Agent.Hyperv;
using GameServerControl.Shared;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class FakeWindowsRunnerServiceManager : IWindowsRunnerServiceManager
{
    private int _pollConsoleCalls;
    private long _lastPollAfterSequence = -1;
    private string? _lastPollConsoleGeneration;

    public bool SupportsResult { get; set; } = true;
    public (bool Ok, string Error) DeprovisionResult { get; set; } = (true, "");
    public Func<string, bool>? ServerExists { get; set; }
    public RunnerResponse ConsoleStateResponse { get; set; } =
        new(true, Console: new RunnerConsoleSnapshot(false, false, "fake", 0, Array.Empty<RunnerConsoleLine>()));
    public RunnerResponse? PollConsoleResponse { get; set; }
    public int DeprovisionCalls { get; private set; }
    public int CompleteCalls { get; private set; }
    public bool? DeprovisionObservedServerPresent { get; private set; }
    public bool? CompleteObservedServerPresent { get; private set; }
    public int PollConsoleCalls => Volatile.Read(ref _pollConsoleCalls);
    public long LastPollAfterSequence => Interlocked.Read(ref _lastPollAfterSequence);
    public string? LastPollConsoleGeneration => _lastPollConsoleGeneration;

    public bool Supports(ServerDef def) => SupportsResult;

    public Task<RunnerResponse> StartAsync(ServerDef def, CancellationToken ct = default) =>
        Task.FromResult(new RunnerResponse(true, Pid: 1234));

    public Func<ServerDef, CancellationToken, Task<RunnerResponse>>? FindOverride { get; set; }

    public Task<RunnerResponse> FindAsync(ServerDef def, CancellationToken ct = default) =>
        FindOverride?.Invoke(def, ct) ?? Task.FromResult(new RunnerResponse(true));

    public Task<RunnerResponse> StopAsync(ServerDef def, bool force, CancellationToken ct = default) =>
        Task.FromResult(new RunnerResponse(true));

    public Task<RunnerResponse> ConsoleStateAsync(ServerDef def, CancellationToken ct = default) =>
        Task.FromResult(ConsoleStateResponse);

    public Task<RunnerResponse> PollConsoleStateAsync(ServerDef def, string? consoleGeneration, long afterSequence, CancellationToken ct = default)
    {
        _lastPollConsoleGeneration = consoleGeneration;
        Interlocked.Exchange(ref _lastPollAfterSequence, afterSequence);
        Interlocked.Increment(ref _pollConsoleCalls);
        return Task.FromResult(PollConsoleResponse ?? ConsoleStateResponse);
    }

    public Task<RunnerResponse> SendConsoleInputAsync(ServerDef def, string command, CancellationToken ct = default) =>
        Task.FromResult(new RunnerResponse(true));

    public RunnerResponse WindroseUpdaterResponse { get; set; } = new(true);
    public int WindroseUpdaterCalls { get; private set; }
    public Task<RunnerResponse> ApplyWindroseWorldAsync(ServerDef def, string relative, CancellationToken ct = default)
    {
        WindroseUpdaterCalls++;
        return Task.FromResult(WindroseUpdaterResponse);
    }

    public Task<RunnerResponse> KillExtrasAsync(ServerDef def, CancellationToken ct = default) =>
        Task.FromResult(new RunnerResponse(true));

    public Task<bool?> GetAutostartAsync(ServerDef def, CancellationToken ct = default) =>
        Task.FromResult<bool?>(false);

    public Task<(bool Ok, string Error)> SetAutostartAsync(ServerDef def, bool enabled, CancellationToken ct = default) =>
        Task.FromResult((true, ""));

    public Task<(bool Ok, string Error)> DeprovisionAsync(ServerDef def, CancellationToken ct = default)
    {
        DeprovisionCalls++;
        DeprovisionObservedServerPresent = ServerExists?.Invoke(def.Id);
        return Task.FromResult(DeprovisionResult);
    }

    public void CompleteDeprovision(string serverId)
    {
        CompleteCalls++;
        CompleteObservedServerPresent = ServerExists?.Invoke(serverId);
    }
}
