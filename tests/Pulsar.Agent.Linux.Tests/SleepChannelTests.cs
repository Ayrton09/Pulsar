using Microsoft.Extensions.Logging.Abstractions;

namespace Pulsar.Agent.Linux.Tests;

/// <summary>How the sleep unit tells the agent the machine sleeps and wakes up (docs/architecture/06, "Linux").</summary>
public sealed class SleepChannelTests
{
    [LinuxFact]
    public async Task ASleepIsAnsweredOnceTheAgentStoppedItsGames()
    {
        var path = Path.Combine(LinuxOnly.NewFolder(), "sleep.sock");
        var stopped = new TaskCompletionSource();
        var woke = 0;
        using var cancel = new CancellationTokenSource();
        var listening = SleepChannel.ListenAsync(path, () => stopped.Task, () => woke++, NullLogger.Instance, Libc.geteuid(), cancel.Token);
        await WaitForAsync(() => File.Exists(path));

        var asking = SleepChannel.AskAsync(path, SleepChannel.Sleep, TimeSpan.FromSeconds(10));
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.False(asking.IsCompleted); // the machine waits until the games stopped
        stopped.SetResult();
        Assert.True(await asking);

        Assert.True(await SleepChannel.AskAsync(path, SleepChannel.Wake, TimeSpan.FromSeconds(10)));
        Assert.Equal(1, woke);
        await cancel.CancelAsync();
        await listening;
        Assert.False(File.Exists(path));
    }

    [LinuxFact]
    public async Task OnlyTheAllowedUserIsAnswered()
    {
        var path = Path.Combine(LinuxOnly.NewFolder(), "sleep.sock");
        var slept = false;
        using var cancel = new CancellationTokenSource();
        // As the agent: root alone (the test does not run as root).
        var listening = SleepChannel.ListenAsync(path, () => { slept = true; return Task.CompletedTask; }, () => { }, NullLogger.Instance,
            Libc.geteuid() + 1, cancel.Token);
        await WaitForAsync(() => File.Exists(path));

        Assert.False(await SleepChannel.AskAsync(path, SleepChannel.Sleep, TimeSpan.FromSeconds(5)));
        Assert.False(slept);
        await cancel.CancelAsync();
        await listening;
    }

    [LinuxFact]
    public async Task AnythingElseIsIgnoredAndTheNextRequestIsStillAnswered()
    {
        var path = Path.Combine(LinuxOnly.NewFolder(), "sleep.sock");
        var woke = 0;
        using var cancel = new CancellationTokenSource();
        var listening = SleepChannel.ListenAsync(path, () => Task.CompletedTask, () => woke++, NullLogger.Instance, Libc.geteuid(), cancel.Token);
        await WaitForAsync(() => File.Exists(path));

        Assert.False(await SleepChannel.AskAsync(path, "shutdown", TimeSpan.FromSeconds(5)));
        Assert.False(await SleepChannel.AskAsync(path, new string('x', 100), TimeSpan.FromSeconds(5)));
        Assert.True(await SleepChannel.AskAsync(path, SleepChannel.Wake, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, woke);
        await cancel.CancelAsync();
        await listening;
    }

    [LinuxFact]
    public async Task ASleepThatFailsIsNotAnsweredAndTheNextRequestIsStill()
    {
        var path = Path.Combine(LinuxOnly.NewFolder(), "sleep.sock");
        var woke = 0;
        using var cancel = new CancellationTokenSource();
        var listening = SleepChannel.ListenAsync(path, () => throw new InvalidOperationException("the servers are being disposed"), () => woke++,
            NullLogger.Instance, Libc.geteuid(), cancel.Token);
        await WaitForAsync(() => File.Exists(path));

        Assert.False(await SleepChannel.AskAsync(path, SleepChannel.Sleep, TimeSpan.FromSeconds(5)));
        Assert.True(await SleepChannel.AskAsync(path, SleepChannel.Wake, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, woke);
        Assert.False(listening.IsCompleted);
        await cancel.CancelAsync();
        await listening;
    }

    [LinuxFact]
    public async Task ASocketThatCannotBeMadeEndsTheListeningQuietly()
    {
        var path = Path.Combine(LinuxOnly.NewFolder(), "missing", "sleep.sock");

        // The agent goes on without it (its games are left frozen with the machine, as before).
        await SleepChannel.ListenAsync(path, () => Task.CompletedTask, () => { }, NullLogger.Instance, TestContext.Current.CancellationToken);
    }

    [LinuxFact]
    public async Task NoAgentListeningIsNoAnswerAtOnce()
    {
        var path = Path.Combine(LinuxOnly.NewFolder(), "sleep.sock");

        var started = DateTime.UtcNow;
        Assert.False(await SleepChannel.AskAsync(path, SleepChannel.Sleep, TimeSpan.FromSeconds(30)));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5)); // the machine is not kept waiting
    }

    [LinuxFact]
    public void TheSleepUnitRunsTheAgentBeforeSleepAndAfterIt()
    {
        var unit = SystemdUnits.SleepUnitFile("/opt/pulsar 100%/agent/PulsarAgent");

        Assert.Equal(["/opt/pulsar 100%/agent/PulsarAgent", "sleep"], SystemdUnits.SplitExecLine(SystemdUnits.ExecStartOf(unit)!));
        Assert.Contains("\nExecStop=\"/opt/pulsar 100%%/agent/PulsarAgent\" \"wake\"\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nBefore=sleep.target\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nStopWhenUnneeded=yes\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nWantedBy=sleep.target\n", unit, StringComparison.Ordinal);
        Assert.Contains("\nTimeoutStartSec=90\n", unit, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void TheSleepUnitIsOneSystemdAccepts()
    {
        var unit = Path.Combine(LinuxOnly.NewFolder(), SystemdUnits.SleepUnit);
        File.WriteAllText(unit, SystemdUnits.SleepUnitFile("/usr/bin/true"));

        var verdict = SystemdUnits.Run("systemd-analyze", ["verify", unit]);
        Assert.DoesNotContain("not absolute", verdict, StringComparison.Ordinal);
        Assert.DoesNotContain("Unknown", verdict, StringComparison.Ordinal);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}
