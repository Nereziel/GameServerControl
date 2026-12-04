using GameServerControl.Agent.Hyperv;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class HypervPlatformIsolationTests
{
    [Fact]
    public void Constructing_and_disposing_unused_HyperV_runner_requires_no_PowerShell_session()
    {
        using var runner = new PowerShellRunner(NullLogger<PowerShellRunner>.Instance);
    }

    [Fact]
    public async Task Linux_rejects_HyperV_commands_without_loading_a_runspace()
    {
        if (OperatingSystem.IsWindows()) return;
        using var runner = new PowerShellRunner(NullLogger<PowerShellRunner>.Instance);
        var command = await runner.RunCommandAsync("Get-VM");
        var script = await runner.RunScriptAsync("throw 'must not execute'");
        foreach (var result in new[] { command, script })
        {
            Assert.False(result.Ok);
            Assert.Empty(result.Output);
            Assert.Contains("only on Windows", result.ErrorText);
        }
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunCommandAsync("Get-VM", ct: cts.Token));
    }
}
