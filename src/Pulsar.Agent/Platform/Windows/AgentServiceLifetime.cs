using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pulsar.Agent.Core.Servers;
using Pulsar.Agent.Windows;

namespace Pulsar.Agent;

/// <summary>
/// The service's lifetime (docs/architecture/06, "Server hosts"). It tells why the service stops: a stop or a restart
/// leaves the game servers running in their hosts, while Windows shutting down stops them gracefully first (they would
/// die with the machine otherwise) and they start again with the agent.
/// <para>
/// Windows' fast startup (on by default) "shuts down" by hibernating instead: the service is not stopped, its processes
/// are frozen with the machine and thawed when it is turned on. What the service is told then is that the machine
/// sleeps, and Windows waits for that answer (checked on Windows 11: a service that took 20 s to answer was waited for,
/// the machine hibernated 6 s later). So the games are stopped there, saving as on any shutdown, and started again when
/// the machine wakes up (Pulsar 1.1.2). .NET's ServiceBase answers power events at once, which is why this runs the
/// service with the service control manager's API itself (<see cref="ServiceDispatcher"/>).
/// </para>
/// </summary>
internal sealed partial class AgentServiceLifetime(
    AgentShutdown shutdown,
    IHostApplicationLifetime applicationLifetime,
    IOptions<HostOptions> hostOptions,
    ILogger<AgentServiceLifetime> logger) : IHostLifetime, IServiceControls
{
    /// <summary>
    /// How long the games may take to stop before the machine sleeps. Windows waited 20 s for a service in a real check;
    /// longer is not documented, so a game slower than this is ended, and restarted when the machine wakes up.
    /// </summary>
    public static readonly TimeSpan SleepBudget = TimeSpan.FromSeconds(20);

    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _dispatcherEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset? _asleepSince;
    private volatile bool _stopAsked;

    public Task WaitForStartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.Register(() => _started.TrySetCanceled(cancellationToken));
        var thread = new Thread(() =>
        {
            try
            {
                // Blocks until the service reports it stopped.
                ServiceDispatcher.Run(AgentService.Name, this, () =>
                {
                    ServiceDispatcher.Report(ServiceDispatcher.Running);
                    _started.TrySetResult();
                    try
                    {
                        // An agent installed before 1.1.2 had Windows' 10 s to stop its games at a shutdown.
                        AgentService.EnsurePreshutdownTimeout();
                    }
                    catch (System.ComponentModel.Win32Exception ex)
                    {
                        LogPreshutdownNotSet(ex.Message);
                    }
                });
                _started.TrySetException(new InvalidOperationException("The service stopped without starting."));
                _dispatcherEnded.TrySetResult();
            }
            catch (Exception ex)
            {
                _started.TrySetException(ex);
                _dispatcherEnded.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Service dispatcher",
        };
        thread.Start(); // the dispatcher blocks: the host goes on starting meanwhile
        return _started.Task;
    }

    /// <summary>
    /// The host has stopped (whatever stopped it): the service says so, which ends the dispatcher. A stop nobody asked
    /// for, by an agent that gave up over an error (its key could not be opened), is reported with that error: Windows
    /// then starts the service again as its recovery says, which a stop reported as a clean one never gets.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        ServiceDispatcher.Report(ServiceDispatcher.Stopped, exitCode: StopExitCode(_stopAsked, Environment.ExitCode));
        await _dispatcherEnded.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The exit code a stop is reported with: the process's own unless Windows or an administrator asked for the stop.</summary>
    internal static int StopExitCode(bool asked, int exitCode) => asked ? 0 : exitCode;

    public void StopRequested()
    {
        _stopAsked = true;
        StopHost();
    }

    public void Shutdown()
    {
        LogShuttingDown();
        shutdown.StopServers = true;
        _stopAsked = true;
        StopHost();
    }

    public void Suspending()
    {
        _asleepSince = DateTimeOffset.UtcNow;
        LogSuspending();
        try
        {
            // Answered once the games stopped (or the budget ran out): until then the machine waits.
            shutdown.SleepAsync(SleepBudget).Wait(SleepBudget + TimeSpan.FromSeconds(2));
        }
        catch (AggregateException ex)
        {
            LogSuspendFailed(ex.InnerException ?? ex);
        }
    }

    public void Resumed()
    {
        var since = _asleepSince;
        _asleepSince = null;
        LogResumed();
        shutdown.Resumed(since);
    }

    private void StopHost()
    {
        // The host stops its servers within its shutdown timeout; the service says how long that may take.
        ServiceDispatcher.Report(ServiceDispatcher.StopPending, hostOptions.Value.ShutdownTimeout + TimeSpan.FromSeconds(5));
        applicationLifetime.StopApplication();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Windows is shutting down or restarting: stopping the game servers")]
    private partial void LogShuttingDown();

    [LoggerMessage(Level = LogLevel.Information, Message = "The machine is going to sleep or shutting down with Windows' fast startup: stopping the game servers")]
    private partial void LogSuspending();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stopping the game servers before the machine slept failed")]
    private partial void LogSuspendFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The time Windows gives the service to stop its games at a shutdown could not be set: {Reason}")]
    private partial void LogPreshutdownNotSet(string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The machine woke up")]
    private partial void LogResumed();
}
