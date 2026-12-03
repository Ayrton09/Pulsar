using System.ComponentModel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pulsar.Agent.Core.Servers;
using Pulsar.Agent.Linux;

namespace Pulsar.Agent.Platform;

/// <summary>
/// The service's side of sleep on Linux (docs/architecture/06, "Linux"): the game servers would be frozen with the
/// machine and thawed unsaved, as if never stopped. <see cref="SystemdUnits.SleepUnit"/> runs <c>PulsarAgent sleep</c>
/// before the machine suspends or hibernates, which this answers once the running games stopped (they save, and start
/// again when the machine wakes up), and <c>PulsarAgent wake</c> after. Only the service listens: an agent run by hand
/// has no unit to tell it.
/// </summary>
internal sealed partial class LinuxMachineSleep(
    AgentShutdown shutdown,
    IHostApplicationLifetime lifetime,
    ILogger<LinuxMachineSleep> logger) : BackgroundService
{
    private DateTimeOffset? _asleepSince;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Once the service runs (systemd waits for it to start before reloading): an agent installed before had no sleep unit.
        lifetime.ApplicationStarted.Register(() => _ = Task.Run(EnsureSleepUnit, CancellationToken.None));
        return SleepChannel.ListenAsync(SleepChannel.DefaultPath, SleepingAsync, Woke, logger, stoppingToken);
    }

    private async Task SleepingAsync()
    {
        _asleepSince = DateTimeOffset.UtcNow;
        LogSleeping();
        await shutdown.SleepAsync(SystemdUnits.SleepBudget);
    }

    private void Woke()
    {
        var since = _asleepSince;
        _asleepSince = null;
        LogWoke();
        shutdown.Resumed(since);
    }

    private void EnsureSleepUnit()
    {
        try
        {
            if (SystemdService.EnsureSleepUnit(Environment.ProcessPath!))
            {
                LogSleepUnitWritten(SystemdUnits.SleepUnit);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            LogSleepUnitNotWritten(SystemdUnits.SleepUnit, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The machine is going to sleep: stopping the game servers")]
    private partial void LogSleeping();

    [LoggerMessage(Level = LogLevel.Information, Message = "The machine woke up")]
    private partial void LogWoke();

    [LoggerMessage(Level = LogLevel.Information, Message = "Wrote and enabled {Unit}: the game servers stop before the machine sleeps")]
    private partial void LogSleepUnitWritten(string unit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Unit} could not be written, so the game servers will not stop before the machine sleeps: {Reason}")]
    private partial void LogSleepUnitNotWritten(string unit, string reason);
}
