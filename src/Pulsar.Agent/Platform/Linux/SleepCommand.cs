using Pulsar.Agent.Linux;

namespace Pulsar.Agent.Platform;

/// <summary>
/// <c>PulsarAgent sleep</c> and <c>PulsarAgent wake</c>, run by <see cref="SystemdUnits.SleepUnit"/> as root around the
/// machine's sleep (docs/architecture/06, "Linux"). They never fail: the machine sleeps, and wakes up, whatever the agent
/// says; systemd's journal keeps what they print.
/// </summary>
internal static class SleepCommand
{
    public static async Task<int> RunAsync(string request)
    {
        var sleeping = request == SleepChannel.Sleep;
        // The agent answers a sleep once its games stopped; systemd stops waiting for the unit 30 s after that budget.
        var answered = await SleepChannel.AskAsync(SleepChannel.DefaultPath, request,
            sleeping ? SystemdUnits.SleepBudget + TimeSpan.FromSeconds(20) : TimeSpan.FromSeconds(20));
        Console.WriteLine(answered
            ? sleeping ? "The agent stopped its game servers." : "The agent was told the machine woke up."
            : "The agent did not answer (it is not running, or took too long).");
        return 0;
    }
}
