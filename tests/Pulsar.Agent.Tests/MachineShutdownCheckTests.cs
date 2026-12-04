using Pulsar.Agent.Core.Servers;

namespace Pulsar.Agent.Tests;

/// <summary>A machine shutting down stops the game servers with the agent; a plain stop of the agent leaves them running.</summary>
public sealed class MachineShutdownCheckTests
{
    [Fact]
    public async Task AMachineShuttingDownStopsTheServersWithTheAgent()
    {
        var shutdown = new AgentShutdown();

        await new MachineShutdownCheck(shutdown, () => true).StopAsync(TestContext.Current.CancellationToken);

        Assert.True(shutdown.StopServers);
    }

    [Fact]
    public async Task APlainStopLeavesThemRunningInTheirHosts()
    {
        var shutdown = new AgentShutdown();

        await new MachineShutdownCheck(shutdown, () => false).StopAsync(TestContext.Current.CancellationToken);

        Assert.False(shutdown.StopServers);
    }

    [Fact]
    public async Task AStopAlreadyAskedForStaysAskedFor()
    {
        var shutdown = new AgentShutdown { StopServers = true };

        await new MachineShutdownCheck(shutdown, () => false).StopAsync(TestContext.Current.CancellationToken);

        Assert.True(shutdown.StopServers);
    }
}

/// <summary>What the service tells Windows when it stops (audit of 1.1.4): an error only for a stop nobody asked for.</summary>
public sealed class ServiceStopExitCodeTests
{
    [Theory]
    [InlineData(false, 1, 1)] // the agent gave up (its key could not be opened): Windows starts it again
    [InlineData(false, 0, 0)]
    [InlineData(true, 1, 0)] // an administrator or Windows asked for the stop: it stays stopped
    [InlineData(true, 0, 0)]
    public void AStopNobodyAskedForKeepsTheProcesssExitCode(bool asked, int exitCode, int reported) =>
        Assert.Equal(reported, AgentServiceLifetime.StopExitCode(asked, exitCode));
}
