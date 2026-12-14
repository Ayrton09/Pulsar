using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pulsar.Agent.Core.Backups;
using Pulsar.Agent.Core.Files;
using Pulsar.Agent.Core.Panel;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Steam;
using Pulsar.Contracts;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Servers;

public sealed class ServerHostOptions
{
    /// <summary>
    /// How long the agent's stop may take (the service control manager waits ~30 s): operations in flight are cancelled
    /// and get up to a quarter of it to end, then servers get the rest to stop gracefully.
    /// </summary>
    public TimeSpan ShutdownBudget { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>How long after the machine wakes up its games start again (Pulsar 1.1.2): its network comes up first.</summary>
    public TimeSpan ResumeDelay { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How often the usage of running servers is sent to the panel.</summary>
    public TimeSpan MetricsInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Characters of console output each server keeps in memory for browsers that start watching.</summary>
    public int ConsoleBufferCapacity { get; set; } = ConsoleBuffer.DefaultCapacity;

    /// <summary>The console history on disk; null keeps none.</summary>
    public ConsoleLogOptions? ConsoleLog { get; set; } = new();

    /// <summary>
    /// How often the agent notes how far it read the consoles of games in host processes: after a crash of the agent,
    /// its next run shows again at most this much of their output (an orderly stop notes it exactly). The console log on
    /// disk is written about as often, in the background, so it can miss up to that much from right before a crash.
    /// </summary>
    public TimeSpan HostCheckpointInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Whether games run in host processes (<c>Pulsar:ServerHosts</c>), given a <see cref="GameHostManager"/>. When off,
    /// the manager only ends the hosts an earlier run of the agent left: a game started here would run beside them.
    /// </summary>
    public bool GamesInHosts { get; set; } = true;

    /// <summary>
    /// Whether backups of running games read a snapshot of their volume (<c>Pulsar:BackupSnapshots</c>); when off, they
    /// read the files live, as before Phase 15, and say so.
    /// </summary>
    public bool BackupSnapshots { get; set; } = true;

    /// <summary>
    /// The platform whose runtime of a manifest this agent starts (<c>windows-x64</c>; <c>linux-x64</c> for the Linux agent).
    /// The same as its inventory reports to the panel.
    /// </summary>
    public string Platform { get; set; } = ManifestValidator.WindowsX64;
}

/// <summary>
/// Whether the agent's game servers stop when it stops (docs/architecture/06, "Server hosts"). Games in host processes
/// keep running through a restart or an update of the agent; they stop when Windows shuts down (the service is told)
/// and when the node is unenrolled (<see cref="AgentPaths.StopServersMarker"/>).
/// </summary>
public sealed class AgentShutdown
{
    public bool StopServers { get; set; }

    /// <summary>Set by the server host: stops the running games before the machine sleeps (Pulsar 1.1.2).</summary>
    public Func<TimeSpan, Task>? Sleeping { get; set; }

    /// <summary>
    /// The machine is about to sleep or hibernate, which Windows' fast startup does on "Shut down": the service is not
    /// stopped then, and its games would be frozen with the machine. Completes once they stopped, within the budget.
    /// </summary>
    public Task SleepAsync(TimeSpan budget) => Sleeping?.Invoke(budget) ?? Task.CompletedTask;

    /// <summary>The machine woke up (Pulsar 1.1.2); the argument is when it went to sleep, when the service was told.</summary>
    public event Action<DateTimeOffset?>? MachineResumed;

    public void Resumed(DateTimeOffset? since) => MachineResumed?.Invoke(since);
}

/// <summary>
/// The servers of this node: their stored specs, their supervisors, and the commands and operations the panel sends
/// for them (docs/architecture/05). Operations (provision, install, update, delete, backups) run in the background, one
/// at a time per server, and their results are kept until the panel has received them. All but a backup are exclusive:
/// while one runs, the server cannot start and its files cannot change. Started before the panel connection, so the
/// first Hello already reports every server; stopped before it, so the panel sees the servers stop.
/// </summary>
public sealed partial class ServerHost(
    AgentConfigStore configs,
    ServerStore store,
    IServerProvisioner provisioner,
    IGameProcessManager processes,
    InstallSteps installSteps,
    SteamCmdRunner steamCmd,
    IServerFiles files,
    IRconConnector rcon,
    IServerFirewall firewall,
    FileCommands fileCommands,
    BackupStore backups,
    InstallOptions installOptions,
    PanelChannel panel,
    SupervisorOptions supervisorOptions,
    ServerHostOptions options,
    TimeProvider clock,
    ILoggerFactory loggerFactory,
    IServerQuery? query = null,
    GameHostManager? hosts = null,
    AgentShutdown? shutdown = null,
    IVolumeSnapshots? snapshots = null,
    PanelBlockKeeper? panelBlock = null,
    FileArchives? archives = null,
    IHttpUrlReservations? urls = null) : IHostedService, IServerEventSink, IGameHostRecords, IDisposable
{
    private readonly IHttpUrlReservations _urls = urls ?? new NoHttpUrlReservations();
    private readonly WorkshopDownloader _workshop = new((job, console, cancellationToken) => steamCmd.RunAsync(job, (_, _) => Task.CompletedTask, console, cancellationToken),
        files, clock);

    // The panel waits for the ack: deleting a remote copy gets a bounded time.
    private static readonly TimeSpan s_remoteDeleteTimeout = TimeSpan.FromSeconds(20);

    /// <summary>How long the panel may take to restore the game's database once it has its dump (1.0.37).</summary>
    private static readonly TimeSpan s_databaseRestoreTimeout = TimeSpan.FromHours(2);

    /// <summary>How long reading a backup's index may take: the panel waits for the answer.</summary>
    private static readonly TimeSpan s_backupListTimeout = TimeSpan.FromSeconds(20);

    private static readonly IVolumeSnapshots s_noSnapshots = new NoVolumeSnapshots();


    private readonly ILogger _logger = loggerFactory.CreateLogger<ServerHost>();
    private readonly ConcurrentDictionary<Guid, Server> _servers = new();
    private readonly ConcurrentDictionary<Guid, RunningOperation> _operations = new(); // server → operation in flight
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _cancellations = new(); // operation → its cancellation
    private readonly ConcurrentDictionary<Guid, bool> _checks = new(); // servers whose update check is in flight
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _endingOperations = new(); // the agent stops: operations end first
    private readonly Lock _recordLock = new();
    private readonly ConcurrentDictionary<Guid, Func<ServerRecord, ServerRecord>> _unsavedRecords = new(); // changes a failed write left
    private readonly ConcurrentDictionary<Guid, OperationCompleted> _unsavedResults = new(); // operation → result a failed write left in memory
    private readonly Lock _hostLock = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _specTurns = new(); // server → specs applied one at a time
    private readonly ConcurrentDictionary<Guid, GameHostRecord> _savedHosts = new(); // host records as last written
    private readonly ConcurrentDictionary<Guid, StrandedHost> _strandedHosts = new(); // hosts left running that this agent cannot drive
    private readonly ConsoleRelay _relay = new(panel, clock);
    private AgentConfig? _config;
    private Task _metrics = Task.CompletedTask;
    private Task _checkpoints = Task.CompletedTask;

    /// <summary>Completes once the stored servers are loaded (the Hello waits for it).</summary>
    public Task Loaded => _loaded.Task;

    /// <summary>What starts and takes over games in host processes; null when games run in the agent.</summary>
    private GameHostManager? Hosts => options.GamesInHosts ? hosts : null;

    /// <summary>Capabilities this host adds to the agent's Hello.</summary>
    public IEnumerable<string> Capabilities
    {
        get
        {
            yield return AgentCapabilities.ProvisionServer;
            yield return AgentCapabilities.InstallServer;
            yield return AgentCapabilities.StartServer;
            yield return AgentCapabilities.StopServer;
            yield return AgentCapabilities.RestartServer;
            yield return AgentCapabilities.KillServer;
            yield return AgentCapabilities.DeleteServer;
            yield return AgentCapabilities.UpdateServer;
            yield return AgentCapabilities.CheckGameUpdate;
            yield return AgentCapabilities.ApplyServerSpec;
            yield return AgentCapabilities.CancelOperation;
            yield return AgentCapabilities.ConsoleInput;
            yield return AgentCapabilities.ConsoleSubscribe;
            yield return AgentCapabilities.ConsoleUnsubscribe;
            foreach (var capability in FileCommands.Capabilities)
            {
                yield return capability;
            }

            yield return AgentCapabilities.CreateBackup;
            yield return AgentCapabilities.RestoreBackup;
            yield return AgentCapabilities.DeleteBackup;
            yield return AgentCapabilities.SendBackup;
            yield return AgentCapabilities.RemoteBackups;
            yield return AgentCapabilities.CleanRestore;
            yield return AgentCapabilities.Limits;
            yield return AgentCapabilities.SteamAccounts;
            yield return AgentCapabilities.InstallAddon;
            yield return AgentCapabilities.RemoveAddon;
            yield return AgentCapabilities.GameSettings;
            yield return AgentCapabilities.MoreConfigFormats;
            yield return AgentCapabilities.ManifestCommands;
            yield return AgentCapabilities.PlayerCommands;
            yield return AgentCapabilities.PipesCtrlC;
            yield return AgentCapabilities.IniSections;
            yield return AgentCapabilities.LogFileConsole;
            yield return AgentCapabilities.UserProfile;
            yield return AgentCapabilities.TarAddons;
            yield return AgentCapabilities.TextConfig;
            yield return AgentCapabilities.LuaConfig;
            yield return AgentCapabilities.GitHubReleaseInstall;
            yield return AgentCapabilities.ReleaseKeep;
            yield return AgentCapabilities.HttpUrls;
            yield return AgentCapabilities.GameDatabase;
            yield return AgentCapabilities.DotnetRuntime;
            yield return AgentCapabilities.MinecraftTypes;
            yield return AgentCapabilities.ChangeMods;
            yield return AgentCapabilities.InstallModpack;
            yield return AgentCapabilities.UmodPlugins;
            yield return AgentCapabilities.ThunderstorePackages;
            yield return AgentCapabilities.CatalogLists;
            yield return AgentCapabilities.PlainLists;
            yield return AgentCapabilities.IniLists;
            yield return AgentCapabilities.XmlLists;
            yield return AgentCapabilities.WorkshopDownloads;
            yield return AgentCapabilities.RequiredWhen;
            yield return AgentCapabilities.ReadyCommands;
            yield return AgentCapabilities.MinecraftFolia;
            yield return AgentCapabilities.SavePoll;
            yield return AgentCapabilities.ListVariables;
            yield return AgentCapabilities.VintageStory;
            yield return AgentCapabilities.Factorio;
            yield return AgentCapabilities.JavaRuntime;
            yield return AgentCapabilities.GitHubReleaseFile;
            yield return AgentCapabilities.Download;
            yield return AgentCapabilities.SatisfactoryApi;
            yield return AgentCapabilities.XmlAttributes;
            yield return AgentCapabilities.YamlSections;
            yield return AgentCapabilities.PrivatePaths;
            yield return AgentCapabilities.CursorAnswers;
            yield return AgentCapabilities.AddonKeep;
            yield return AgentCapabilities.AddonLayouts;
            yield return AgentCapabilities.SteamBranches;
            yield return AgentCapabilities.GoldSrcRcon;
            yield return AgentCapabilities.CoverAoQuery;
            yield return AgentCapabilities.ReleaseUpdater;
            yield return AgentCapabilities.OtherLogFiles;
            yield return AgentCapabilities.ChangeGame;
            yield return AgentCapabilities.ReceiveBackup;
            yield return AgentCapabilities.WholeBackup;
            yield return AgentCapabilities.GameDatabaseBackups;
            yield return AgentCapabilities.PartialRestore;
            yield return AgentCapabilities.ListBackupFiles;
            yield return AgentCapabilities.ChosenRconPassword;
            if (archives is not null)
            {
                yield return AgentCapabilities.CompressFiles;
                yield return AgentCapabilities.ExtractArchive;
            }

            if (options.Platform == ManifestValidator.WindowsX64)
            {
                // Windows only: a game's windows are closed on its own desktop.
                yield return AgentCapabilities.CloseWindow;
            }

            // Its install accepts the server only signed by Microsoft, and the Steam client's libraries only signed by Valve: an
            // agent that cannot check signatures does not offer them.
            if (installOptions.CodeSignatures is not null)
            {
                yield return AgentCapabilities.MinecraftBedrock;
                yield return AgentCapabilities.SteamClient;
            }
            else if (options.Platform == ManifestValidator.LinuxX64)
            {
                // Linux copies the server's own steamclient.so into its own home: nothing to check a signature of (InstallSteps.CopyLinuxSteamClient).
                // Mojang's Linux Bedrock server is not signed: only its hosts over HTTPS vouch for it (MinecraftBedrockInstaller).
                yield return AgentCapabilities.MinecraftBedrock;
                yield return AgentCapabilities.SteamClient;
                if (installOptions.Wine)
                {
                    yield return AgentCapabilities.Wine;
                }

                if (installOptions.VirtualDisplay)
                {
                    yield return AgentCapabilities.VirtualDisplay;
                }
            }

            if (installOptions.TestGameAvailable)
            {
                yield return AgentCapabilities.TestGame;
            }

            if (firewall.Enabled)
            {
                yield return AgentCapabilities.Firewall;
            }

            if (Hosts is not null)
            {
                yield return AgentCapabilities.ServerHosts;
            }
        }
    }

    public void Dispose()
    {
        _relay.Dispose();
        _stopping.Dispose();
        _endingOperations.Dispose();
    }

    public IReadOnlyList<ServerSnapshot> Snapshots() => [.. _servers.Values.Select(s => s.Supervisor.Snapshot)];

    /// <summary>A server's console (tests).</summary>
    /// <summary>Tests: a server's supervisor.</summary>
    internal ServerSupervisor? SupervisorOf(Guid serverId) => _servers.TryGetValue(serverId, out var server) ? server.Supervisor : null;

    internal ConsoleBuffer? ConsoleOf(Guid serverId) => _servers.TryGetValue(serverId, out var server) ? server.Supervisor.Console.Buffer : null;

    /// <summary>The consoles the panel wants after a Hello (browsers were watching them); unknown servers are skipped.</summary>
    public void SubscribeConsoles(IReadOnlyList<ConsoleSubscription> subscriptions)
    {
        ArgumentNullException.ThrowIfNull(subscriptions);
        foreach (var subscription in subscriptions)
        {
            if (_servers.TryGetValue(subscription.ServerId, out var server))
            {
                _relay.Subscribe(subscription.ServerId, server.Supervisor.Console.Buffer, subscription.FromSequence);
            }
        }
    }

    /// <summary>
    /// Operations still running, and finished ones whose result waits in the outbox: the panel must not mark those as
    /// interrupted, since the result follows right after the Hello.
    /// </summary>
    public IReadOnlyList<Guid> OperationsInFlight() =>
        [.. _operations.Values.Select(o => o.Id).Concat(_unsavedResults.Keys).Concat(store.PendingResults().Select(r => r.OperationId)).Distinct()];

    /// <summary>The servers stopped because the machine went to sleep: started again when it wakes up.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _asleep = new();

    /// <summary>
    /// The servers the machine's wake-up will start or restart, once its delay is over: a server the user starts, stops,
    /// restarts or kills meanwhile is left to them.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, byte> _resuming = new();

    /// <summary>The user took a server over: whatever the machine's sleep had planned for it is dropped.</summary>
    private void ForgetSleep(Guid serverId)
    {
        _resuming.TryRemove(serverId, out _);
        if (_asleep.TryRemove(serverId, out _))
        {
            UpdateRecord(serverId, r => r with { ResumeOnStart = false });
        }
    }

    private void OnMachineResumed(DateTimeOffset? since) => _ = RestartAfterResumeAsync(since, _stopping.Token);

    /// <summary>
    /// Before the machine sleeps or hibernates (Windows' fast startup "shut down"): every starting or running game stops
    /// as when the agent stops (it saves), within <paramref name="budget"/>, and is marked to start again, when the machine
    /// wakes up or, if it comes back from a real shutdown instead, when the agent starts.
    /// </summary>
    public async Task SleepAsync(TimeSpan budget)
    {
        var servers = _servers.Values.ToList();
        LogMachineSleeping(servers.Count);
        const string Note = "[Pulsar] This machine is going to sleep (or shutting down with Windows' fast startup): stopping the server so it saves. It starts again when the machine is back.";
        // Each on its own: one that cannot be asked (a server being deleted right now, its supervisor gone) must not leave
        // the others, which did stop, without the mark that starts them again.
        await Task.WhenAll(servers.Select(async server =>
        {
            try
            {
                if (await server.Supervisor.SleepAsync(Note, budget))
                {
                    var id = server.Supervisor.ServerId;
                    _asleep[id] = 0;
                    UpdateRecord(id, r => r with { ResumeOnStart = true });
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                LogSleepSkipped(server.Supervisor.ServerId, ex.Message);
            }
        }));
    }

    /// <summary>
    /// Restarts, in an orderly way, every game that was starting or running while the machine slept: each saves its world
    /// (still in memory) as it stops, and starts again fresh, with new connections and its uptime from now, as after a
    /// real shutdown. The console says why.
    /// </summary>
    public async Task RestartAfterResumeAsync(DateTimeOffset? since, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var id in _servers.Keys)
            {
                _resuming[id] = 0;
            }

            await Task.Delay(options.ResumeDelay, clock, cancellationToken);
            var note = since is { } at
                ? $"[Pulsar] This machine was asleep (or shut down with Windows' fast startup) since {at.ToLocalTime():yyyy-MM-dd HH:mm} (the game was frozen with it): restarting the server so it saves and starts fresh."
                : "[Pulsar] This machine was asleep (or shut down with Windows' fast startup) (the game was frozen with it): restarting the server so it saves and starts fresh.";
            LogMachineResumed(since);
            await Task.WhenAll(_servers.Values.Select(async s =>
            {
                var id = s.Supervisor.ServerId;
                if (!_resuming.TryRemove(id, out _))
                {
                    // The user started, stopped, restarted or killed it since the machine woke up.
                    return;
                }

                if (_asleep.TryRemove(id, out _))
                {
                    // Stopped before the machine slept: started again, as an orderly agent stop's servers are.
                    UpdateRecord(id, r => r with { ResumeOnStart = false });
                    await s.Supervisor.StartAsync(StateChangeReason.AgentStarted);
                }
                else
                {
                    // Frozen with the machine (it slept before the agent could stop it, or the agent was not told).
                    await s.Supervisor.RestartAfterResumeAsync(note);
                }
            }));
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (shutdown is not null)
        {
            shutdown.Sleeping = SleepAsync;
            shutdown.MachineResumed += OnMachineResumed;
        }


        panel.OnConnected(DeliverPendingResultsAsync);
        panel.OnConnected(DeliverLatestStatesAsync);
        _config = configs.Load();
        if (_config is null)
        {
            _loaded.TrySetResult();
            return;
        }

        DeleteStaleStopServersMarker();
        var resume = new List<ServerSupervisor>();
        try
        {
            // Games a previous run of the agent left running in their hosts are taken over before the first Hello, which
            // then reports them running.
            var running = hosts is null ? [] : store.LoadHosts().ToDictionary(h => h.ServerId);
            if (Hosts is { } manager)
            {
                manager.Records = this;
            }
            else
            {
                // Games run in the agent now (Pulsar:ServerHosts is off): one left in its host would run beside them.
                foreach (var left in running.Values)
                {
                    LogLeftHostEnded(left.ServerId, left.Host.ProcessId);
                    if (hosts!.End(left.Host))
                    {
                        ForgetHost(left.ServerId); // a host that could not be ended keeps its record, for the next run
                    }
                }

                running.Clear();
            }

            // An unreadable record is set aside by the store; one that cannot be loaded is skipped: neither may keep
            // the other servers from loading, or the Hello from being sent.
            var loaded = new List<(ServerRecord Record, ServerSupervisor Supervisor)>();
            foreach (var record in store.LoadAll())
            {
                try
                {
                    loaded.Add((record, Add(record.ServerId, record.Spec, record.RconPassword, record.FormerRconPasswords)));
                }
                catch (Exception ex) when (ex is LaunchPlanException or GameProcessException or ArgumentException)
                {
                    LogServerNotLoaded(ex, record.ServerId);
                    continue;
                }

                DeleteLentSteamLogin(record.ServerId, record.Spec.ShortId);
            }

            // Every account is kept from the panel before its game starts or is taken over, then kept so (doc 06).
            panelBlock?.Start(ServerAccounts, _stopping.Token);

            // All at once: a host slow to answer (a machine busy starting) does not hold up the others.
            var occupied = await Task.WhenAll(loaded.Select(l => running.Remove(l.Record.ServerId, out var host)
                ? ReattachAsync(l.Supervisor, l.Record, host, cancellationToken)
                : Task.FromResult(false)));
            for (var i = 0; i < loaded.Count; i++)
            {
                if (!occupied[i] && (loaded[i].Record.Spec.AutoStart || loaded[i].Record.ResumeOnStart))
                {
                    resume.Add(loaded[i].Supervisor);
                }
            }

            foreach (var orphan in running.Values)
            {
                if (store.Exists(orphan.ServerId))
                {
                    // The server is still the node's, but its record could not be loaded (or read, and was set aside):
                    // its game is left running, and its host record kept, for whoever repairs it.
                    LogHostOfUnloadedServer(orphan.ServerId, orphan.Host.ProcessId);
                    _savedHosts[orphan.ServerId] = orphan;
                    continue;
                }

                // Hosts of servers this node no longer has: nothing may keep running unwatched.
                LogOrphanHost(orphan.ServerId, orphan.Host.ProcessId);
                if (hosts!.End(orphan.Host))
                {
                    ForgetHost(orphan.ServerId); // kept when it could not be ended: the next run tries again
                }
            }

            hosts?.CleanUpPrograms([.. _savedHosts.Values.Select(h => h.Host)]);

            var serversRoot = _config.ServersRootOrDefault(configs.Paths);
            LogLoaded(_servers.Count, serversRoot);
            try
            {
                // Rules an earlier version left on it are brought up to date (1.1.2: games may list it).
                provisioner.SecureRoot(serversRoot);
            }
            catch (Exception ex) when (ex is GameProcessException or IOException or UnauthorizedAccessException)
            {
                LogServersRootNotSecured(ex.Message);
            }

            try
            {
                backups.CleanUp(BackupsRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogBackupsNotCleaned(ex.Message);
            }

            // A backup the previous run did not finish may have left a taken-over game not saving (Minecraft's save-off).
            await BackupSource.ResumePausedAsync(store, id => _servers.TryGetValue(id, out var server) ? server.Supervisor : null, _logger);
        }
        finally
        {
            _loaded.TrySetResult();
        }

        _metrics = SendMetricsAsync(_stopping.Token);
        if (Hosts is not null)
        {
            _checkpoints = SaveHostCheckpointsAsync(_stopping.Token);
        }

        foreach (var supervisor in resume)
        {
            UpdateRecord(supervisor.ServerId, r => r with { ResumeOnStart = false });
            await supervisor.StartAsync(StateChangeReason.AgentStarted);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (shutdown is not null)
        {
            shutdown.Sleeping = null;
            shutdown.MachineResumed -= OnMachineResumed;
        }

        await fileCommands.StopAsync();
        // Operations end while the servers are still attached (a backup that paused its game's saving resumes it), in at
        // most a quarter of the shutdown budget; the servers get what is left.
        var ending = System.Diagnostics.Stopwatch.StartNew();
        await EndOperationsAsync(options.ShutdownBudget / 4);
        var remaining = options.ShutdownBudget > ending.Elapsed ? options.ShutdownBudget - ending.Elapsed : TimeSpan.Zero;
        var servers = _servers.Values.ToList();
        var marker = configs.Paths.StopServersMarker;
        var keepRunning = Hosts is not null && shutdown?.StopServers != true && !File.Exists(marker);
        var detached = keepRunning ? await Task.WhenAll(servers.Select(s => s.Supervisor.DetachAsync())) : new bool[servers.Count];
        for (var i = 0; i < servers.Count; i++)
        {
            if (detached[i])
            {
                PersistHost(servers[i].Supervisor.ServerId);
            }
        }

        var left = detached.Count(d => d);
        if (left > 0)
        {
            LogLeftRunning(left);
        }

        var results = await Task.WhenAll(servers.Select((s, i) => detached[i] ? Task.FromResult(false) : s.Supervisor.ShutdownAsync(remaining)));
        for (var i = 0; i < servers.Count; i++)
        {
            if (results[i])
            {
                // Running before an orderly stop: started again when the agent starts (docs/architecture/05).
                UpdateRecord(servers[i].Supervisor.ServerId, r => r with { ResumeOnStart = true });
            }

            await servers[i].Supervisor.DisposeAsync();
            await servers[i].Supervisor.Console.DisposeAsync(); // the end of its history reaches the disk
        }

        RetryUnsavedRecords();

        // The panel should see the servers stop. State changes are sent without waiting and the connection closes right
        // after this, so the last state of each server is delivered again, waiting until the panel has processed it (an
        // already received change carries the same sequence and changes nothing).
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var change in servers.Select(s => s.Supervisor.LastChange).OfType<ServerStateChanged>())
        {
            if (!await panel.DeliverAsync(nameof(IAgentHub.ServerStateChanged), change, deadline.Token))
            {
                break;
            }
        }

        await _stopping.CancelAsync();
        _relay.Clear();
        await _metrics;
        await _checkpoints;
        if (File.Exists(marker))
        {
            try
            {
                File.Delete(marker);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Deleted when the agent starts next (it is older than that run): only this stop was asked to stop them.
            }
        }
    }

    /// <summary>
    /// A stop-servers marker older than this run of the agent was left by an earlier one (which could not delete it):
    /// it was meant for that run's stop. A marker written while this run goes on is for this run's stop.
    /// </summary>
    private void DeleteStaleStopServersMarker()
    {
        var marker = configs.Paths.StopServersMarker;
        try
        {
            if (File.Exists(marker) && File.GetLastWriteTimeUtc(marker) < System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime())
            {
                File.Delete(marker);
                LogStaleStopServersMarker();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStopServersMarkerNotDeleted(ex.Message);
        }
    }

    /// <summary>
    /// Takes over a game the previous run of the agent left in its host. False when the host is gone, so the server may
    /// start; true when its game runs, taken over or in a host of another protocol version this agent leaves alone.
    /// </summary>
    private async Task<bool> ReattachAsync(ServerSupervisor supervisor, ServerRecord record, GameHostRecord host, CancellationToken cancellationToken)
    {
        IHostedGameProcess? process;
        try
        {
            process = await Hosts!.ReattachAsync(host.Host, host.ConsoleOffset, cancellationToken);
        }
        catch (GameProcessException ex) when (ex.Code is "host.incompatible" or GameHostManager.HostUnverifiable)
        {
            // Its record stays for an agent that speaks its protocol (or can check it); the server must not start beside it
            // meanwhile. A host that could not be checked is handled the same way: it may well be running.
            _savedHosts[record.ServerId] = host;
            _strandedHosts[record.ServerId] = new StrandedHost(host, unverifiable: ex.Code == GameHostManager.HostUnverifiable);
            return true;
        }

        if (process is not null)
        {
            _savedHosts[record.ServerId] = host;
            var state = new GameHostState(host.Host, host.ConsoleOffset, host.LogPosition, host.Ready, host.Stopping);
            if (await supervisor.AttachAsync(process, state, record.DesiredRunning))
            {
                return true;
            }

            await process.DisposeAsync();
        }

        // The host ended (the machine restarted, say) and its game with it: the server is as after an agent crash.
        LogHostGone(record.ServerId);
        ForgetHost(record.ServerId);
        return false;
    }

    /// <summary>Keeps where the server's game runs (its host) and how far its console was read, when that changed.</summary>
    private void PersistHost(Guid serverId)
    {
        if (!_servers.TryGetValue(serverId, out var server))
        {
            return;
        }

        // Read under the lock: a checkpoint must not write what it read before the host was released (or replaced).
        lock (_hostLock)
        {
            if (server.Supervisor.HostState is not { } state)
            {
                ForgetHost(serverId);
                return;
            }

            SaveHost(new GameHostRecord(serverId, state.Host, state.ConsoleOffset, state.LogPosition, state.Ready, state.Stopping));
        }
    }

    private void SaveHost(GameHostRecord record)
    {
        lock (_hostLock)
        {
            if (_savedHosts.TryGetValue(record.ServerId, out var saved) && saved == record)
            {
                return;
            }

            try
            {
                store.SaveHost(record);
                _savedHosts[record.ServerId] = record;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogHostNotSaved(record.ServerId, ex.Message);
            }
        }
    }

    void IGameHostRecords.HostLaunched(Guid serverId, GameHostReference host) =>
        SaveHost(new GameHostRecord(serverId, host, ConsoleOffset: 0, LogPosition: 0, Ready: false));

    void IGameHostRecords.HostAbandoned(Guid serverId, GameHostReference host)
    {
        lock (_hostLock)
        {
            if (_savedHosts.TryGetValue(serverId, out var saved) && saved.Host == host)
            {
                ForgetHost(serverId);
            }
        }
    }

    /// <summary>
    /// Ends the host a server's game was left in that this agent cannot drive (another protocol version, or a host that could
    /// not be checked): a stop, kill or delete of the server. The entry stays until the host is really gone, and one command
    /// at a time ends it (ending can take seconds): a start that arrives meanwhile waits, and finds it gone or still there.
    /// </summary>
    private bool EndStrandedHost(Guid serverId) => EndStrandedHost(serverId, out _);

    private bool EndStrandedHost(Guid serverId, out StrandedHost? ended)
    {
        ended = null;
        if (!_strandedHosts.TryGetValue(serverId, out var stranded))
        {
            return false;
        }

        lock (stranded)
        {
            if (!_strandedHosts.TryGetValue(serverId, out var current) || current != stranded)
            {
                return false; // another command ended it while this one waited
            }

            LogStrandedHostEnded(serverId, stranded.Record.Host.ProcessId);
            if (!hosts!.End(stranded.Record.Host))
            {
                return false; // still there, or it cannot be checked: its record stays, and the server does not start beside it
            }

            _strandedHosts.TryRemove(serverId, out _);
            ForgetHost(serverId);
            ended = stranded;
            return true;
        }
    }

    /// <summary>
    /// A host that could not be checked is looked at again, whatever the command: gone (its pipe is, or its process is), its
    /// record is dropped and the server is as after any agent restart. Nothing is killed here.
    /// </summary>
    private void RecheckUnverifiableHost(Guid serverId)
    {
        if (!_strandedHosts.TryGetValue(serverId, out var stranded) || !stranded.Unverifiable)
        {
            return;
        }

        lock (stranded)
        {
            if (_strandedHosts.TryGetValue(serverId, out var current) && current == stranded && hosts!.IsGone(stranded.Record.Host))
            {
                _strandedHosts.TryRemove(serverId, out _);
                ForgetHost(serverId);
            }
        }
    }

    /// <summary>As above, for a server that stays: its console tells the user what became of the game they could not see.</summary>
    private bool EndStrandedHost(Server server)
    {
        if (!EndStrandedHost(server.Supervisor.ServerId, out var ended))
        {
            return false;
        }

        server.Supervisor.Console.Note(ended!.Unverifiable
            ? "The agent had lost track of this server's game, left running by an earlier run, and it could not be checked: it is ended now " +
              "(killed, without saving, if it still ran)."
            : "An earlier version of the agent had left this server's game running, which this version cannot manage: " +
              "ended the game (killed, without saving).", clock.GetUtcNow());
        return true;
    }

    private void ForgetHost(Guid serverId)
    {
        lock (_hostLock)
        {
            try
            {
                store.DeleteHost(serverId);
                _savedHosts.TryRemove(serverId, out _);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogHostNotSaved(serverId, ex.Message);
            }
        }
    }

    /// <summary>Handles a verified server command; the ack says whether it was accepted, not that it finished.</summary>
    public async Task<CommandAck> ExecuteAsync(CommandEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (_config is null)
        {
            return Rejected(envelope, "agent.not_enrolled", "The agent has no configuration.");
        }

        return envelope.Command switch
        {
            ProvisionServerCommand provision => Provision(envelope, provision),
            InstallServerCommand install => Install(envelope, install),
            DeleteServerCommand delete => Delete(envelope, delete),
            UpdateServerCommand update => Update(envelope, update),
            CheckGameUpdateCommand check => CheckGameUpdate(envelope, check),
            InstallAddonCommand install => InstallAddon(envelope, install),
            RemoveAddonCommand remove => RemoveAddon(envelope, remove),
            ChangeModsCommand mods => ChangeMods(envelope, mods),
            InstallModpackCommand modpack => InstallModpack(envelope, modpack),
            ApplyServerSpecCommand apply => await ApplySpecAsync(envelope, apply),
            CancelOperationCommand cancel => Cancel(envelope, cancel),
            CreateBackupCommand create => CreateBackup(envelope, create),
            CompressFilesCommand compress => CompressFiles(envelope, compress),
            ExtractArchiveCommand extract => ExtractArchive(envelope, extract),
            RestoreBackupCommand restore => RestoreBackup(envelope, restore),
            DeleteBackupCommand delete => await DeleteBackupAsync(envelope, delete),
            SendBackupCommand send => await SendBackupAsync(envelope, send),
            ListBackupFilesCommand list => await ListBackupFilesAsync(envelope, list),
            StartServerCommand start => await Control(envelope, start.ServerId, s => s.StartAsync(), allowedDuringOperation: false),
            StopServerCommand stop => await Control(envelope, stop.ServerId, s => s.StopAsync(), allowedDuringOperation: true),
            RestartServerCommand restart => await Control(envelope, restart.ServerId, s => s.RestartAsync(), allowedDuringOperation: false),
            KillServerCommand kill => await Control(envelope, kill.ServerId, s => s.KillAsync(), allowedDuringOperation: true),
            SendConsoleInputCommand input => await ConsoleInputAsync(envelope, input),
            SubscribeConsoleCommand subscribe => SubscribeConsole(envelope, subscribe),
            UnsubscribeConsoleCommand unsubscribe => new CommandAck(envelope.CommandId,
                _relay.Unsubscribe(unsubscribe.ServerId) ? AckStatus.Accepted : AckStatus.AlreadyInState, null, null),
            var command when FileCommands.ServerOf(command) is { } serverId => await FilesAsync(envelope, serverId),
            _ => new CommandAck(envelope.CommandId, AckStatus.UnsupportedCommand, "command.unsupported", null),
        };
    }

    /// <summary>File manager commands: off the connection's thread (a large deletion takes a while).</summary>
    private async Task<CommandAck> FilesAsync(CommandEnvelope envelope, Guid serverId)
    {
        if (!_servers.TryGetValue(serverId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        var provisioned = Describe(server);
        var busy = Exclusive(serverId);
        return await Task.Run(() => fileCommands.Execute(envelope, provisioned, busy));
    }

    private async Task<CommandAck> ConsoleInputAsync(CommandEnvelope envelope, SendConsoleInputCommand command)
    {
        if (!_servers.TryGetValue(command.ServerId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        if (!ConsoleInput.IsValid(command.Line))
        {
            return Rejected(envelope, "console.invalid_input", $"A command is one line of up to {ConsoleInput.MaxLength} characters.");
        }

        return await server.Supervisor.SendInputAsync(command.Line) switch
        {
            AckStatus.Accepted => new CommandAck(envelope.CommandId, AckStatus.Accepted, null, null),
            AckStatus.Busy => Rejected(envelope, "console.not_reading", "The game is not reading its console input (it may be frozen)."),
            _ => Rejected(envelope, "server.not_running", "The server is not running."),
        };
    }

    private CommandAck SubscribeConsole(CommandEnvelope envelope, SubscribeConsoleCommand command)
    {
        if (!_servers.TryGetValue(command.ServerId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        _relay.Subscribe(command.ServerId, server.Supervisor.Console.Buffer, command.FromSequence);
        return new CommandAck(envelope.CommandId, AckStatus.Accepted, null, null);
    }

    /// <summary>The usage of every running server, every few seconds (nothing while none runs).</summary>
    private async Task SendMetricsAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(options.MetricsInterval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                RetryUnsavedRecords();
                var samples = await Task.WhenAll(_servers.Values.Select(s => SampleAsync(s.Supervisor)));
                var running = samples.OfType<ServerMetrics>().ToList();
                if (running.Count > 0)
                {
                    _ = await panel.SendAsync(nameof(IAgentHub.Metrics), new MetricsBatch(clock.GetUtcNow(), running), cancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The agent is stopping.
        }
    }

    /// <summary>How far the consoles of games in hosts were read, noted when it changed (<see cref="ServerHostOptions.HostCheckpointInterval"/>).</summary>
    private async Task SaveHostCheckpointsAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(options.HostCheckpointInterval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                foreach (var server in _servers.Values.Where(s => s.Supervisor.HostState is not null))
                {
                    PersistHost(server.Supervisor.ServerId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The agent is stopping (it notes them once more, exactly).
        }
    }

    private static async Task<ServerMetrics?> SampleAsync(ServerSupervisor supervisor)
    {
        try
        {
            // A supervisor busy starting a process answers late: that sample is skipped, not waited for.
            return await supervisor.SampleAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) when (ex is TimeoutException or ObjectDisposedException)
        {
            return null;
        }
    }

    void IServerEventSink.StateChanged(ServerStateChanged change) =>
        _ = panel.SendAsync(nameof(IAgentHub.ServerStateChanged), change, _stopping.Token);

    void IServerEventSink.DesiredChanged(Guid serverId, bool running) => UpdateRecord(serverId, r => r with { DesiredRunning = running });

    void IServerEventSink.HostChanged(Guid serverId) => PersistHost(serverId);

    private CommandAck Provision(CommandEnvelope envelope, ProvisionServerCommand command)
    {
        if (envelope.OperationId is not { } operationId)
        {
            return Rejected(envelope, "command.operation_required", "Provisioning is an operation.");
        }

        var spec = command.Spec;
        if (!ServerShortId.IsValid(spec.ShortId)
            || _servers.Values.Any(s => s.Supervisor.ServerId != command.ServerId && s.ShortId == spec.ShortId)
            || (_servers.TryGetValue(command.ServerId, out var existing) && existing.ShortId != spec.ShortId))
        {
            return Rejected(envelope, "server.invalid_short_id", "The short id is invalid or belongs to another server.");
        }

        GameManifest manifest;
        try
        {
            manifest = Parse(spec);
            // With the chosen RCON password, if any (a stand-in otherwise): refused here, before the record is saved.
            if (LaunchPlanRenderer.Check(manifest, options.Platform, Binding(spec, spec.RconPassword)) is { } error)
            {
                return Rejected(envelope, "server.invalid_spec", error);
            }

            if (spec.Limits is { IsValid: false })
            {
                return Rejected(envelope, "server.invalid_spec", "The server's limits are out of range.");
            }

            if (spec.SteamBranch is { } branch && !SteamBranch.IsName(branch))
            {
                return Rejected(envelope, "server.invalid_spec", "The server's Steam branch is not a branch name.");
            }

            if (spec.RconPassword is not null && !RconPasswords.IsValid(spec.RconPassword))
            {
                return Rejected(envelope, "server.invalid_spec", "The server's RCON password is not one Pulsar uses.");
            }

            if (manifest.Install?.Steps.OfType<TestGameServerStep>().Any() == true && !installOptions.TestGameAvailable)
            {
                return Rejected(envelope, "install.test_game_unavailable", "This agent was not started with the test game server.");
            }
        }
        catch (LaunchPlanException ex)
        {
            return Rejected(envelope, "server.invalid_spec", ex.Message);
        }

        // The RCON password chosen for the server, or a new one at every provisioning (a reinstall rotates it), generated
        // here. So the server must be stopped, as for an install: a running game (or one taken over after the agent
        // restarts) keeps the password it was started with.
        var rconPassword = manifest.Runtime.GetValueOrDefault(options.Platform)?.Console.Rcon is null ? null : spec.RconPassword ?? NewRconPassword();
        const string stopFirst = "Stop the server before provisioning it again.";
        if (_servers.TryGetValue(command.ServerId, out var current) && current.Supervisor.Snapshot.State is not (RuntimeState.Offline or RuntimeState.Crashed))
        {
            return Rejected(envelope, "server.running", stopFirst);
        }

        // In the server's spec turn (ApplySpecAsync) from the record to the server in memory: a spec of the old game that
        // arrives meanwhile is refused as another manifest's, never saved over the new one.
        return RunOperation(envelope, command.ServerId, operationId, stoppedMessage: stopFirst, work: _ignored => InSpecTurnAsync(command.ServerId, async () =>
        {
            var root = _config!.ServersRootOrDefault(configs.Paths);
            // The record first: should creating the folder or the account fail midway, a delete still finds what to remove.
            IReadOnlyList<string>? formers;
            lock (_recordLock)
            {
                var previous = store.Load(command.ServerId);
                formers = Formers(manifest, previous?.RconPassword, previous?.FormerRconPasswords, rconPassword);
                store.Save(new ServerRecord(command.ServerId, spec, previous?.DesiredRunning ?? false, ResumeOnStart: false, rconPassword, formers));
            }

            if (command.Clean)
            {
                // Another game: nothing of the old one stays, its files nor its account (a process of it either).
                TerminateStrays(command.ServerId, provisioner.Describe(root, spec.ShortId).Identity);
                RemoveFirewallRules(command.ServerId, spec.ShortId);
                _urls.Remove(spec.ShortId);
                await Task.Run(() => provisioner.Deprovision(root, spec.ShortId), CancellationToken.None); // never left half done
                LogCleaned(command.ServerId, spec.ShortId);
            }

            await Task.Run(() => provisioner.Provision(root, spec.ShortId));
            // Before anything runs as the new account (SteamCMD installs as it).
            panelBlock?.Ensure(new ServerAccount(spec.ShortId, provisioner.Describe(root, spec.ShortId).Identity));
            if (_servers.TryGetValue(command.ServerId, out var server))
            {
                await server.Supervisor.UpdateAsync(Definition(command.ServerId, spec, rconPassword, formers));
                _servers[command.ServerId] = server with { Manifest = manifest, Spec = spec, RconPassword = rconPassword, FormerRconPasswords = formers };
            }
            else
            {
                Add(command.ServerId, spec, rconPassword, formers);
            }

            LogProvisioned(command.ServerId, spec.ShortId);
            return true;
        }));
    }

    private CommandAck Install(CommandEnvelope envelope, InstallServerCommand command) =>
        RunSteps(envelope, command.ServerId, s => s.Manifest.Install?.Steps ?? [], validate: null, update: false, command.Login);

    private CommandAck Update(CommandEnvelope envelope, UpdateServerCommand command) =>
        _servers.TryGetValue(command.ServerId, out var server) && server.Manifest.Update is null
            ? Rejected(envelope, "server.update_unsupported", "This game has no update steps.")
            : RunSteps(envelope, command.ServerId, s => s.Manifest.Update!.Steps, command.Validate ? true : null, update: true, command.Login);

    /// <summary>
    /// Checks whether the game has an update (Pulsar 1.0.9): answered at once, what it found reported when known (asking
    /// Steam takes longer than an ack may). Each update step that can tell is asked: the server's SteamCMD for the latest
    /// build of its app on its branch, Mojang for Minecraft. Not while an operation keeps the server's files changing.
    /// </summary>
    private CommandAck CheckGameUpdate(CommandEnvelope envelope, CheckGameUpdateCommand command)
    {
        if (!_servers.TryGetValue(command.ServerId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        var steps = server.Manifest.Update?.Steps.Where(InstallSteps.IsCheckable).ToList() ?? [];
        if (steps.Count == 0)
        {
            return Rejected(envelope, "server.update_check_unsupported", "This game's updates cannot be checked.");
        }

        if (Exclusive(command.ServerId))
        {
            return new CommandAck(envelope.CommandId, AckStatus.Busy, "server.busy", "An operation is running on this server.");
        }

        if (!_checks.TryAdd(command.ServerId, true))
        {
            return new CommandAck(envelope.CommandId, AckStatus.AlreadyInState, null, "A check is already running.");
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var check = await CheckGameUpdateAsync(server, steps, _stopping.Token);
                LogUpdateChecked(command.ServerId, check.Installed, check.Latest, check.Available, check.ErrorCode);
                await panel.SendAsync(nameof(IAgentHub.GameUpdateChecked), check, _stopping.Token);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                // The agent stops: the panel asks again later.
            }
            finally
            {
                _checks.TryRemove(command.ServerId, out _);
            }
        }, CancellationToken.None);
        return new CommandAck(envelope.CommandId, AckStatus.Accepted, null, null);
    }

    private async Task<GameUpdateCheck> CheckGameUpdateAsync(Server server, IReadOnlyList<InstallStep> steps, CancellationToken cancellationToken)
    {
        var serverId = server.Supervisor.ServerId;
        try
        {
            var provisioned = Describe(server);
            var variables = VariableValues.Resolve(server.Manifest, server.Spec.Variables);
            var builds = new List<GameBuild>();
            IReadOnlyList<SteamBranch>? branches = null;
            foreach (var step in steps)
            {
                if (step is SteamCmdStep steam)
                {
                    var app = await steamCmd.AppBuildsAsync(new SteamBuildQuery(serverId, provisioned.Directory, provisioned.Identity, steam.AppId,
                        BranchOf(server.Spec, server.Manifest, steam) ?? SteamBuilds.PublicBranch), cancellationToken);
                    var installed = SteamBuilds.Installed(files, provisioned.Directory, steam.AppId);
                    builds.Add(new GameBuild(installed, app.Latest, installed != app.Latest));
                    // The game's own app has the branches a server may follow (Pulsar 1.0.14).
                    if (steam.AppId == GameApp(server.Manifest))
                    {
                        branches ??= app.Branches;
                    }
                }
                else if (await installSteps.CheckAsync(step, provisioned.Directory, variables, cancellationToken) is { } build)
                {
                    builds.Add(build);
                }
            }

            // A game of two apps names both builds.
            var installedBuilds = builds.Select(b => b.Installed).ToList();
            return new GameUpdateCheck(serverId, installedBuilds.Contains(null) ? null : Build(string.Join(" + ", installedBuilds)),
                Build(string.Join(" + ", builds.Select(b => b.Latest))), builds.Any(b => b.Available), null, null, clock.GetUtcNow(), branches);
        }
        catch (GameProcessException ex)
        {
            return new GameUpdateCheck(serverId, null, null, null, ex.Code, Cut(ex.Message), clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The node's paths stay in its log: whoever sees the server sees the message.
            LogUpdateCheckFailed(ex, serverId);
            return new GameUpdateCheck(serverId, null, null, null, "update_check.failed", "The server's files could not be read.", clock.GetUtcNow());
        }

        static string Build(string text) => text.Length <= GameUpdateCheck.MaxBuildLength ? text : text[..GameUpdateCheck.MaxBuildLength];

        static string Cut(string text) => text.Length <= GameUpdateCheck.MaxMessageLength ? text : text[..GameUpdateCheck.MaxMessageLength];
    }

    private AddonInstaller Addons => new(files, installOptions.HttpHandler, platform: options.Platform);

    /// <summary>
    /// The SteamCMD runs of one step (<see cref="SteamCmdStep.WindowsFirstOnLinux"/>): an app not installed yet gets its
    /// Windows files first, then its Linux ones with every file checked; an app installed but without the game's Linux
    /// program (a first install cut off between the two runs: SteamCMD already counts the Windows build as installed) gets
    /// its Linux files with every file checked; a game run with Wine (<see cref="GameManifest.RunsWithWine"/>) gets the
    /// app's Windows files on every run; any other run is the job as it is.
    /// </summary>
    internal static IReadOnlyList<SteamCmdJob> SteamRuns(SteamCmdJob job, bool windowsFirst, Func<bool> installed, Func<bool> programThere, bool wine = false)
    {
        if (wine)
        {
            return [job with { ForcePlatform = "windows" }];
        }

        if (!windowsFirst)
        {
            return [job];
        }

        if (!installed())
        {
            return [job with { ForcePlatform = "windows" }, job with { Validate = true }];
        }

        return programThere() ? [job] : [job with { Validate = true }];
    }

    /// <summary>Whether the game's program for this node's platform is in the server's folder.</summary>
    private bool ProgramThere(string directory, GameManifest manifest)
    {
        if (manifest.Runtime.GetValueOrDefault(options.Platform)?.Executable is not { } executable)
        {
            return false;
        }

        return Readable(directory, executable);
    }

    /// <summary>Whether SteamCMD has installed <paramref name="appId"/> in the server's folder (its app manifest is there).</summary>
    private bool Installed(string directory, int appId) =>
        Readable(directory, $"steamapps/appmanifest_{appId.ToString(System.Globalization.CultureInfo.InvariantCulture)}.acf");

    /// <summary>
    /// Whether the file is in the server's folder and can be read as one: what cannot (a link, a pipe the server's account
    /// left there) counts as missing, and a run with every file checked puts it right.
    /// </summary>
    private bool Readable(string directory, string relativePath)
    {
        try
        {
            using var file = files.OpenRead(directory, relativePath);
            return file is not null;
        }
        catch (Exception ex) when (ex is GameProcessException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The Steam branch a step installs (Pulsar 1.0.14): the server's own for the game's app, the template's otherwise.
    /// Once set it is always passed (<c>public</c> included): SteamCMD stays on a branch it installed until told another.
    /// </summary>
    internal static string? BranchOf(ServerRuntimeSpec spec, GameManifest manifest, SteamCmdStep step) =>
        spec.SteamBranch is { } branch && step.AppId == GameApp(manifest) ? branch : step.Beta;

    /// <summary>The game's own Steam app: its install's first SteamCMD step's.</summary>
    private static int? GameApp(GameManifest manifest) => (manifest.Install?.Steps ?? []).OfType<SteamCmdStep>().FirstOrDefault()?.AppId;

    /// <summary>Installs one of the manifest's addons, or brings it to its latest release (docs/architecture/04, "Addons").</summary>
    private CommandAck InstallAddon(CommandEnvelope envelope, InstallAddonCommand command) =>
        AddonOperation(envelope, command.ServerId, command.AddonKey, (server, addon, directory, operationId, cancellationToken) =>
            NotedAsync<CommandResult?>(server, $"Installing {addon.Name}", login: null, async () =>
            {
                var record = await Addons.InstallAsync(directory, addon, force: false,
                    new InstallConsole(server.Supervisor.Console, clock, (stage, percent) => SendProgressAsync(operationId, stage, percent)).ReportAsync,
                    cancellationToken);
                LogAddonInstalled(command.ServerId, addon.Key, record.Release);
                return new AddonsResult([new AddonRelease(addon.Key, record.Release)]);
            }, cancellationToken));

    /// <summary>Removes an addon; game files it had replaced come back with a validating update.</summary>
    private CommandAck RemoveAddon(CommandEnvelope envelope, RemoveAddonCommand command) =>
        AddonOperation(envelope, command.ServerId, command.AddonKey, (server, addon, directory, operationId, cancellationToken) =>
            NotedAsync<CommandResult?>(server, $"Removing {addon.Name}", command.Login, async () =>
            {
                var replaced = Addons.Remove(directory, addon);
                if (replaced.Count > 0 && server.Manifest.Update is { } update)
                {
                    // The game's own files it had replaced come back.
                    server.Supervisor.Console.Note("Updating the game, checking every file, to bring back the files it had replaced", clock.GetUtcNow());
                    _ = await RunStepsAsync(server, operationId, update.Steps, validate: true, command.Login, cancellationToken);
                }

                LogAddonRemoved(command.ServerId, addon.Key, replaced.Count);
                return new AddonsResult([new AddonRelease(addon.Key, null)]);
            }, cancellationToken));

    private CommandAck AddonOperation(CommandEnvelope envelope, Guid serverId, string key,
        Func<Server, AddonDefinition, string, Guid, CancellationToken, Task<CommandResult?>> work)
    {
        if (envelope.OperationId is not { } operationId)
        {
            return Rejected(envelope, "command.operation_required", "Changing addons is an operation.");
        }

        if (!_servers.TryGetValue(serverId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        if (server.Manifest.AddonList.FirstOrDefault(a => a.Key == key) is not { } addon)
        {
            return Rejected(envelope, "addon.unknown", "The server's game has no such addon.");
        }

        const string stopFirst = "Stop the server before changing its addons.";
        if (server.Supervisor.Snapshot.State is not (RuntimeState.Offline or RuntimeState.Crashed))
        {
            return Rejected(envelope, "server.running", stopFirst);
        }

        return RunOperation(envelope, serverId, operationId, exclusive: true, async cancellationToken =>
        {
            var provisioned = Describe(server);
            TerminateStrays(serverId, provisioned.Identity);
            return await work(server, addon, provisioned.Directory, operationId, cancellationToken);
        }, stopFirst);
    }

    /// <summary>
    /// Puts a mod catalog's files into the stopped server and deletes others (Pulsar 1.0.9), only in the folders its
    /// manifest names for its catalogs; while it runs too when the game picks them up (uMod's plugins, Pulsar 1.0.14).
    /// </summary>
    private CommandAck ChangeMods(CommandEnvelope envelope, ChangeModsCommand command)
    {
        if (envelope.OperationId is not { } operationId)
        {
            return Rejected(envelope, "command.operation_required", "Changing mods is an operation.");
        }

        if (!_servers.TryGetValue(command.ServerId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        var folders = ModFiles.Folders(server.Manifest);
        var packageFolders = ModFiles.PackageFolders(server.Manifest);
        if (folders.Count == 0 && packageFolders.Count == 0)
        {
            return Rejected(envelope, "mods.unsupported", "The server's game takes no mods from a catalog.");
        }

        // Read from the manifest this node has, not taken from the panel: the game's own catalog says it loads them live.
        const string stopFirst = "Stop the server before changing its mods.";
        var live = ModFiles.WhileRunning(server.Manifest, (command.Add ?? []).Select(a => a.Path).Concat(command.Remove ?? []));
        if (!live && server.Supervisor.Snapshot.State is not (RuntimeState.Offline or RuntimeState.Crashed))
        {
            return Rejected(envelope, "server.running", stopFirst);
        }

        return RunOperation(envelope, command.ServerId, operationId, exclusive: !live, stoppedMessage: live ? null : stopFirst, work: cancellationToken =>
            NotedAsync<CommandResult?>(server, "Changing the mods", login: null, async () =>
            {
                var provisioned = Describe(server);
                if (!live)
                {
                    TerminateStrays(command.ServerId, provisioned.Identity); // never the game a live change leaves running
                }

                foreach (var file in command.Add ?? [])
                {
                    server.Supervisor.Console.Note($"Downloading {file.Path}", clock.GetUtcNow());
                }

                foreach (var path in command.Remove ?? [])
                {
                    server.Supervisor.Console.Note($"Deleting {path}", clock.GetUtcNow());
                }

                await new ModInstaller(files, installOptions.HttpHandler).ChangeAsync(provisioned.Directory, folders, command.Add ?? [], command.Remove ?? [],
                    new InstallConsole(server.Supervisor.Console, clock, (stage, percent) => SendProgressAsync(operationId, stage, percent)).ReportAsync,
                    cancellationToken, packageFolders);
                LogModsChanged(command.ServerId, command.Add?.Count ?? 0, command.Remove?.Count ?? 0);
                return null;
            }, cancellationToken));
    }

    /// <summary>
    /// Installs a Modrinth modpack on the stopped server (Pulsar 1.0.9): the pack and its files are downloaded and checked
    /// first; then the manifest's install steps run as the pack's server type, game version and loader version, and the
    /// pack's files replace the previous pack's.
    /// </summary>
    private CommandAck InstallModpack(CommandEnvelope envelope, InstallModpackCommand command)
    {
        if (envelope.OperationId is not { } operationId)
        {
            return Rejected(envelope, "command.operation_required", "Installing a modpack is an operation.");
        }

        if (!_servers.TryGetValue(command.ServerId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        // The manifest the node holds says which variables the pack sets, and which of its types take its mods.
        var source = server.Manifest.ModList.FirstOrDefault(s => s.Modpacks is not null);
        var variables = server.Manifest.VariableList.ToDictionary(v => v.Key, StringComparer.Ordinal);
        if (source?.Modpacks is not { } modpacks || !variables.TryGetValue(modpacks.LoaderVar, out var loaderVariable)
            || source.VersionVar is not { } versionVar || source.TypeVar is not { } typeVar || !variables.TryGetValue(versionVar, out var versionVariable))
        {
            return Rejected(envelope, "modpack.unsupported", "The server's game takes no modpacks.");
        }

        if (command.Pack is null || source.Types.GetValueOrDefault(command.ServerType) is not { ProjectType: "mod" } kind || !kind.LoaderList.Contains(command.Loader)
            || VariableValues.Check(versionVariable, command.GameVersion) is not null || command.GameVersion == MinecraftServerStep.Latest)
        {
            return Rejected(envelope, "modpack.invalid", "The modpack's server type, loader or game version is not one this server takes.");
        }

        const string stopFirst = "Stop the server before installing a modpack.";
        if (server.Supervisor.Snapshot.State is not (RuntimeState.Offline or RuntimeState.Crashed))
        {
            return Rejected(envelope, "server.running", stopFirst);
        }

        return RunOperation(envelope, command.ServerId, operationId, exclusive: true, stoppedMessage: stopFirst, work: cancellationToken =>
            NotedAsync<CommandResult?>(server, "Installing the modpack", login: null, async () =>
            {
                var progress = new InstallConsole(server.Supervisor.Console, clock, (stage, percent) => SendProgressAsync(operationId, stage, percent));
                var installer = new ModpackInstaller(files, installOptions.HttpHandler);
                using var prepared = await installer.PrepareAsync(command.Pack, command.ServerPack, command.Loader, command.GameVersion,
                    version => VariableValues.Check(loaderVariable, version), progress.ReportAsync, cancellationToken);
                server.Supervisor.Console.Note($"Modpack {prepared.Name ?? "?"}: {prepared.Count} files, {command.Loader} {prepared.LoaderVersion} on {command.GameVersion}",
                    clock.GetUtcNow());

                // The pack's type and versions over the server's own: the panel records them once it reports success.
                var values = new Dictionary<string, string?>(server.Spec.Variables, StringComparer.Ordinal)
                {
                    [typeVar] = command.ServerType,
                    [versionVar] = command.GameVersion,
                    [modpacks.LoaderVar] = prepared.LoaderVersion,
                };
                var (directory, version) = await RunStepsAsync(server, operationId, server.Manifest.Install?.Steps ?? [], validate: null, login: null,
                    cancellationToken, values);
                await progress.ReportAsync(Steam.InstallStages.Installing, null);
                var written = installer.Apply(directory, prepared);
                LogModpackInstalled(command.ServerId, prepared.Count);
                return new ModpackResult(version, prepared.LoaderVersion, written);
            }, cancellationToken));
    }

    /// <summary>Install or update: the manifest's steps, SteamCMD ones as the server's account, the others by the agent.</summary>
    /// <param name="update">An update: the installed addons the game's update overwrites are installed again afterwards.</param>
    private CommandAck RunSteps(CommandEnvelope envelope, Guid serverId, Func<Server, IReadOnlyList<InstallStep>> steps, bool? validate, bool update,
        SteamLogin? login)
    {
        if (envelope.OperationId is not { } operationId)
        {
            return Rejected(envelope, "command.operation_required", "Installing is an operation.");
        }

        if (!_servers.TryGetValue(serverId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        const string stopFirst = "Stop the server before installing it.";
        if (server.Supervisor.Snapshot.State is not (RuntimeState.Offline or RuntimeState.Crashed))
        {
            return Rejected(envelope, "server.running", stopFirst);
        }

        var what = !update ? "Installing the game" : validate == true ? "Updating the game, checking every file" : "Updating the game";
        return RunOperation(envelope, serverId, operationId, exclusive: true, stoppedMessage: stopFirst, work: cancellationToken =>
            NotedAsync<CommandResult?>(server, what, login, async () =>
            {
                var (directory, version) = await RunStepsAsync(server, operationId, steps(server), validate, login, cancellationToken);
                LogInstalled(serverId);
                if (!update)
                {
                    return version is null ? null : new InstalledResult(version, []);
                }

                // Oxide and the like: the game's update put its own files back. What is installed is what this node recorded
                // (the spec catches up only at the next start).
                var reinstalled = new List<AddonRelease>();
                foreach (var addon in server.Manifest.AddonList.Where(a => a.ReinstallAfterUpdate && Addons.Read(directory, a.Key) is not null))
                {
                    server.Supervisor.Console.Note($"Installing {addon.Name} again: the update put the game's own files back", clock.GetUtcNow());
                    var record = await Addons.InstallAsync(directory, addon, force: true,
                        new InstallConsole(server.Supervisor.Console, clock, (stage, percent) => SendProgressAsync(operationId, stage, percent)).ReportAsync,
                        cancellationToken);
                    LogAddonInstalled(serverId, addon.Key, record.Release);
                    reinstalled.Add(new AddonRelease(addon.Key, record.Release));
                }

                // The game's version goes with what was installed again (a panel of 1.0.9 reads both).
                return version is not null ? new InstalledResult(version, reinstalled) : reinstalled.Count > 0 ? new AddonsResult(reinstalled) : null;
            }, cancellationToken));
    }

    /// <summary>Runs install or update steps; returns the server's folder and the game's version, when a step knows it.</summary>
    /// <param name="login">The Steam account SteamCMD signs in with; null: anonymous.</param>
    /// <param name="values">The variables' values the steps run with; null: the server's.</param>
    private async Task<(string Directory, string? GameVersion)> RunStepsAsync(Server server, Guid operationId, IReadOnlyList<InstallStep> steps,
        bool? validate, SteamLogin? login, CancellationToken cancellationToken, IReadOnlyDictionary<string, string?>? values = null)
    {
        values ??= server.Spec.Variables;
        string? version = null;
        var serverId = server.Supervisor.ServerId;
        var console = server.Supervisor.Console;
        var provisioned = Describe(server);
        TerminateStrays(serverId, provisioned.Identity);
        foreach (var step in steps)
        {
            if (step is SteamCmdStep steam)
            {
                if (steam.NeedsAccount && login is null)
                {
                    throw new GameProcessException("steamcmd.account_required", "Only a Steam account that owns this game's dedicated server may download it.");
                }

                // The server's own branch replaces the template's, whose password is not for it.
                var beta = BranchOf(server.Spec, server.Manifest, steam);
                var betaPassword = beta == steam.Beta && steam.BetaPasswordVar is { } key ? values.GetValueOrDefault(key) : null;
                var job = new SteamCmdJob(serverId, provisioned.Directory, provisioned.Identity, steam.AppId, beta, betaPassword,
                    validate ?? steam.Validate, login);
                var wine = server.Manifest.RunsWithWine(options.Platform);
                var runs = SteamRuns(job, steam.WindowsFirstOnLinux && options.Platform == ManifestValidator.LinuxX64,
                    () => Installed(provisioned.Directory, steam.AppId), () => ProgramThere(provisioned.Directory, server.Manifest), wine);
                if (runs.Count > 1)
                {
                    console.Note("Steam lists this server for Windows only until it is installed: its Windows files come first, then its Linux ones",
                        clock.GetUtcNow());
                }

                foreach (var run in runs)
                {
                    await steamCmd.RunAsync(run, (stage, percent) => SendProgressAsync(operationId, stage, percent), console, cancellationToken);
                }
                if (options.Platform == ManifestValidator.LinuxX64 && !wine)
                {
                    // Every Linux game gets them where Steam for Linux keeps them (TF2's and PVKII's servers find Steam
                    // only there); a manifest that names steamClient cannot do without them.
                    var home = server.Manifest.Runtime.GetValueOrDefault(options.Platform)?.UserProfile;
                    try
                    {
                        installSteps.CopyLinuxSteamClient(provisioned.Directory, home);
                    }
                    catch (Exception ex) when ((ex is GameProcessException or IOException or UnauthorizedAccessException) && steam.SteamClient is null)
                    {
                        console.Note($"Steam's client libraries were not copied to {(home is null ? "" : home + "/")}.steam: {ex.Message}", clock.GetUtcNow());
                    }
                }
                else if (steam.SteamClient is { } windowsFolder)
                {
                    console.Note($"Copying Steam's client libraries to {windowsFolder}", clock.GetUtcNow());
                    installSteps.CopySteamClient(provisioned.Directory, windowsFolder);
                }
            }
            else
            {
                var variables = VariableValues.Resolve(server.Manifest, values);
                console.Note(InstallSteps.Describe(step, variables), clock.GetUtcNow());
                version = await installSteps.RunAsync(step, provisioned.Directory, variables,
                    new InstallConsole(console, clock, (stage, percent) => SendProgressAsync(operationId, stage, percent)).ReportAsync,
                    new InstallContext(serverId, provisioned.Identity, text => console.Write(text, clock.GetUtcNow())), cancellationToken) ?? version;
            }
        }

        return (provisioned.Directory, version is { Length: > 0 and <= InstalledResult.MaxGameVersionLength } ? version : null);
    }

    /// <summary>
    /// Runs an install, an update or an addon change with its start and its end noted in the server's console, as other
    /// panels show them (what SteamCMD prints goes there too): the console shows what the server is doing while it cannot
    /// run.
    /// </summary>
    /// <param name="what">What is done, as the notes say it ("Installing the game").</param>
    /// <param name="login">The Steam account SteamCMD signs in with: its name is kept out of the console (SteamCMD's failures quote it).</param>
    private async Task<T> NotedAsync<T>(Server server, string what, SteamLogin? login, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        var console = server.Supervisor.Console;
        console.Note($"{what}…", clock.GetUtcNow());
        try
        {
            var result = await work();
            console.Note($"{what}: done", clock.GetUtcNow());
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            console.Note($"{what}: cancelled", clock.GetUtcNow());
            throw;
        }
        catch (Exception ex)
        {
            console.Note($"{what}: failed. {SteamCmdRunner.HideAccount(login, ex.Message)}", clock.GetUtcNow());
            throw;
        }
    }

    /// <summary>New variables, ports, arguments or restart policy for the next start; never a different manifest.</summary>
    private async Task<CommandAck> ApplySpecAsync(CommandEnvelope envelope, ApplyServerSpecCommand command)
    {
        // One at a time per server, from what the last one left: two at once would give the supervisor one password and the
        // record the other.
        return await InSpecTurnAsync(command.ServerId, () => ApplySpecInTurnAsync(envelope, command));
    }

    /// <summary>Runs <paramref name="work"/> in the server's spec turn: what changes its spec and record, one at a time.</summary>
    private async Task<T> InSpecTurnAsync<T>(Guid serverId, Func<Task<T>> work)
    {
        var turn = _specTurns.GetOrAdd(serverId, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync();
        try
        {
            return await work();
        }
        finally
        {
            turn.Release();
        }
    }

    private async Task<CommandAck> ApplySpecInTurnAsync(CommandEnvelope envelope, ApplyServerSpecCommand command)
    {
        if (!_servers.TryGetValue(command.ServerId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        var spec = command.Spec;
        if (spec.ShortId != server.ShortId || !SameGame(spec.Manifest, server.Spec.Manifest))
        {
            return Rejected(envelope, "server.spec_mismatch", "A spec can change values, not the server's short id or manifest.");
        }

        if (spec.RconPassword is not null && !RconPasswords.IsValid(spec.RconPassword))
        {
            return Rejected(envelope, "server.invalid_spec", "The server's RCON password is not one Pulsar uses.");
        }

        // The chosen RCON password, or the one made here: kept while none is chosen, a new one when a chosen one is taken away
        // (whoever knew it no longer gets in). Changed only while the game is stopped: a running game, or one taken over
        // after the agent restarts, keeps the password it was started with.
        var rconPassword = server.RconPassword is null ? null
            : spec.RconPassword ?? (server.Spec.RconPassword is null ? server.RconPassword : NewRconPassword());
        var formers = Formers(server.Manifest, server.RconPassword, server.FormerRconPasswords, rconPassword);
        ServerDefinition definition;
        try
        {
            definition = Definition(command.ServerId, spec, rconPassword, formers);
        }
        catch (LaunchPlanException ex)
        {
            return Rejected(envelope, "server.invalid_spec", ex.Message);
        }

        // A new password only while the game is stopped, checked and applied in one step of its supervisor (a restart after a
        // crash cannot start the game with the old one in between); then kept.
        if (rconPassword != server.RconPassword)
        {
            if (await server.Supervisor.UpdateWhileStoppedAsync(definition) != AckStatus.Accepted)
            {
                return Rejected(envelope, "server.running", "Stop the server before changing its RCON password.");
            }
        }
        else
        {
            await server.Supervisor.UpdateAsync(definition);
        }

        lock (_recordLock)
        {
            var record = store.Load(command.ServerId);
            store.Save(new ServerRecord(command.ServerId, spec, record?.DesiredRunning ?? false, record?.ResumeOnStart ?? false, rconPassword, formers));
        }

        _servers[command.ServerId] = server with { Spec = spec, RconPassword = rconPassword, FormerRconPasswords = formers };
        LogSpecApplied(command.ServerId);
        return new CommandAck(envelope.CommandId, AckStatus.Accepted, null, null);
    }

    private CommandAck Cancel(CommandEnvelope envelope, CancelOperationCommand command)
    {
        if (!_cancellations.TryGetValue(command.OperationId, out var cancellation))
        {
            return new CommandAck(envelope.CommandId, AckStatus.AlreadyInState, null, null);
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Finished meanwhile.
        }

        return new CommandAck(envelope.CommandId, AckStatus.Accepted, null, null);
    }

    private void TerminateStrays(Guid serverId, ProcessIdentity identity)
    {
        if (processes.TerminateStrayProcesses(identity) is > 0 and var killed)
        {
            LogStraysKilled(serverId, killed);
        }
    }

    /// <summary>
    /// The server's firewall rules go with it, but a firewall that cannot be reached (its service stopped) must not keep it
    /// from being deleted or its game changed: the failure is logged and the rules stay, inert (they name an executable
    /// and an account that are gone), until unenroll removes every rule of the agent (docs/architecture/06).
    /// </summary>
    private void RemoveFirewallRules(Guid serverId, string shortId)
    {
        try
        {
            firewall.Remove(shortId);
        }
        catch (GameProcessException ex) when (ex.Code == "firewall.failed")
        {
            LogFirewallRulesNotRemoved(serverId, shortId, ex.Message);
        }
    }

    private CommandAck Delete(CommandEnvelope envelope, DeleteServerCommand command)
    {
        if (envelope.OperationId is not { } operationId)
        {
            return Rejected(envelope, "command.operation_required", "Deleting is an operation.");
        }

        if (!_servers.TryGetValue(command.ServerId, out var server))
        {
            ServerRecord? record;
            lock (_recordLock)
            {
                record = store.Load(command.ServerId);
            }

            if (record is not null)
            {
                // An earlier delete stopped the server but failed to clean up (the account could not be deleted, say):
                // its record is still here, so this retry finishes the job.
                return RunOperation(envelope, command.ServerId, operationId, _ignored =>
                    CleanUpDeletedAsync(command.ServerId, record.Spec.ShortId));
            }

            if (store.SetAsideRecord(command.ServerId) is { } setAside)
            {
                // Its record could not be read and was set aside: the short id naming its directory and account is inside
                // it, so nothing can be cleaned up safely. Said as a failure rather than "gone", with what is left.
                return RunOperation(envelope, command.ServerId, operationId, _ignored => Task.FromException(new GameProcessException(
                    "server.record_unreadable",
                    $"The node could not read this server's record ({setAside}: corrupt, or protected on another machine), so it cannot tell which " +
                    "folder and account were the server's: they are still on the node. Remove the server's folder (named after its short id, in the " +
                    "servers root) and its local account by hand, delete that file, and delete the server again.")));
            }

            // Already gone (a retried delete): report success so the panel can finish.
            var gone = new OperationCompleted(operationId, command.ServerId, OperationOutcome.Succeeded, null, null);
            KeepResult(gone);
            _ = DeliverResultAsync(gone);
            return new CommandAck(envelope.CommandId, AckStatus.AlreadyInState, null, null);
        }

        // In the server's spec turn: a spec being applied finishes first (its record saved, then deleted here), and one that
        // comes after finds the server gone; neither saves the record of a server this deleted.
        return RunOperation(envelope, command.ServerId, operationId, _ignored => InSpecTurnAsync(command.ServerId, async () =>
        {
            await server.Supervisor.KillAsync();
            await server.Supervisor.WaitUntilSettledAsync();
            await server.Supervisor.DisposeAsync();
            _servers.TryRemove(command.ServerId, out _);
            _relay.Unsubscribe(command.ServerId);
            await server.Supervisor.Console.DisposeAsync();
            await CleanUpDeletedAsync(command.ServerId, server.ShortId);
            return true;
        }));
    }

    /// <summary>
    /// What a deleted server leaves on disk, its record last: until everything else is gone, the record lets a retry of
    /// the delete (or the next start of the agent) find the server again.
    /// </summary>
    private async Task CleanUpDeletedAsync(Guid serverId, string shortId)
    {
        EndStrandedHost(serverId);
        DeleteConsoleLogs(shortId);
        var root = _config!.ServersRootOrDefault(configs.Paths);
        // Before the account goes: a process of a deleted account would keep running unnoticed.
        TerminateStrays(serverId, provisioner.Describe(root, shortId).Identity);
        RemoveFirewallRules(serverId, shortId);
        _urls.Remove(shortId);
        await Task.Run(() => provisioner.Deprovision(root, shortId), CancellationToken.None); // never left half done
        DeleteBackups(shortId);
        ForgetHost(serverId);
        lock (_recordLock)
        {
            store.Delete(serverId);
        }

        LogDeleted(serverId, shortId);
    }

    /// <summary>A backup while the server keeps running (docs/architecture/05: starting, stopping and editing files stay allowed).</summary>
    private CommandAck CreateBackup(CommandEnvelope envelope, CreateBackupCommand command)
    {
        if (envelope.OperationId is not { } operationId)
        {
            return Rejected(envelope, "command.operation_required", "A backup is an operation.");
        }

        if (!_servers.TryGetValue(command.ServerId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        var location = Backup(server, command.BackupId);
        return RunOperation(envelope, command.ServerId, operationId, exclusive: false, async cancellationToken =>
        {
            var provisioned = Describe(server);
            BackupProgress progress = (stage, percent) => SendProgressAsync(operationId, stage, percent);
            BackupResult made;
            // The game's database first (1.0.37): the panel holds its dump for a short while only.
            var dump = command.Database is { } database ? await FetchDumpAsync(location, database, progress, cancellationToken) : null;
            try
            {
                await using var source = await BackupSource.OpenAsync(server.Supervisor, provisioned, server.Manifest.Backup?.Save,
                    options.BackupSnapshots ? snapshots ?? s_noSnapshots : null, store, progress, clock, _logger, cancellationToken);
                made = await backups.CreateAsync(location, source.Files, command.Whole ? null : server.Manifest.Backup, progress, cancellationToken,
                    command.Whole, dump) with
                {
                    Capture = source.CaptureAfterReading(),
                };
            }
            finally
            {
                if (dump is not null)
                {
                    TryDeleteFile(dump);
                }
            }

            return command.Remote is { } remote ? await backups.CopyToRemoteAsync(location, made, remote, progress, cancellationToken) : made;
        });
    }

    /// <summary>
    /// The file manager's zip of files and folders (Pulsar 1.0.11), while the server may keep running: read as the file
    /// manager reads, so a backup's rules play no part.
    /// </summary>
    private CommandAck CompressFiles(CommandEnvelope envelope, CompressFilesCommand command) =>
        ArchiveOperation(envelope, command.ServerId, "Zipping files", (provisioned, progress, cancellationToken) =>
            archives!.CompressAsync(provisioned, command.Directory, command.Names ?? [], command.Archive, progress, cancellationToken));

    /// <summary>A zip's files written into a folder of the server (Pulsar 1.0.11), while the server may keep running.</summary>
    private CommandAck ExtractArchive(CommandEnvelope envelope, ExtractArchiveCommand command) =>
        ArchiveOperation(envelope, command.ServerId, "Unzipping a file", (provisioned, progress, cancellationToken) =>
            archives!.ExtractAsync(provisioned, command.Archive, command.Destination, command.Overwrite, progress, cancellationToken));

    private CommandAck ArchiveOperation(CommandEnvelope envelope, Guid serverId, string what,
        Func<ProvisionedServer, BackupProgress, CancellationToken, Task<ArchiveResult>> work)
    {
        if (envelope.OperationId is not { } operationId)
        {
            return Rejected(envelope, "command.operation_required", $"{what} is an operation.");
        }

        if (archives is null)
        {
            return new CommandAck(envelope.CommandId, AckStatus.UnsupportedCommand, "command.unsupported", null);
        }

        if (!_servers.TryGetValue(serverId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        return RunOperation(envelope, serverId, operationId, exclusive: false, async cancellationToken =>
        {
            var provisioned = Describe(server);
            return await work(provisioned, (stage, percent) => SendProgressAsync(operationId, stage, percent), cancellationToken);
        });
    }

    /// <summary>
    /// The dump of the game's database the panel hands a backup (1.0.37), beside the archive being made: exactly the bytes
    /// announced, hashing as announced, or the backup fails.
    /// </summary>
    private async Task<string> FetchDumpAsync(BackupLocation location, BackupDatabaseDump database, BackupProgress progress,
        CancellationToken cancellationToken)
    {
        if (database.SizeBytes is < 0 or > BackupDatabaseDump.MaxSizeBytes || !Sha256Pattern().IsMatch(database.Sha256))
        {
            throw new BackupException(BackupErrors.DatabaseFailed, "The game's database dump is not one a backup takes.");
        }

        await progress(BackupStages.Database, null);
        System.IO.Directory.CreateDirectory(location.Directory);
        FileArchives.EnsureSpace(location.Directory, database.SizeBytes);
        var path = location.Partial + ".database";
        try
        {
            await using (var output = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await fileCommands.ReceiveIntoAsync(database.Ticket, output, database.SizeBytes, _ => Task.CompletedTask, cancellationToken);
                output.Position = 0;
                var hash = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(output, cancellationToken));
                if (!string.Equals(hash, database.Sha256, StringComparison.Ordinal))
                {
                    throw new BackupException(BackupErrors.DatabaseFailed, "The game's database dump is not the one the panel announced (its SHA-256 differs).");
                }
            }

            return path;
        }
        catch (FileManagerException ex)
        {
            TryDeleteFile(path);
            throw new BackupException(BackupErrors.DatabaseFailed, $"The game's database dump did not arrive: {ex.Message}", ex);
        }
        catch
        {
            TryDeleteFile(path);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{64}\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex Sha256Pattern();

    /// <summary>A restore needs the server stopped, and nothing else happens to it until the restore ends.</summary>
    private CommandAck RestoreBackup(CommandEnvelope envelope, RestoreBackupCommand command)
    {
        if (envelope.OperationId is not { } operationId)
        {
            return Rejected(envelope, "command.operation_required", "A restore is an operation.");
        }

        if (!_servers.TryGetValue(command.ServerId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        const string stopFirst = "Stop the server before restoring a backup.";
        if (server.Supervisor.Snapshot.State is not (RuntimeState.Offline or RuntimeState.Crashed))
        {
            return Rejected(envelope, "server.running", stopFirst);
        }

        var location = Backup(server, command.BackupId);
        return RunOperation(envelope, command.ServerId, operationId, stoppedMessage: stopFirst, work: async cancellationToken =>
        {
            var provisioned = Describe(server);
            TerminateStrays(command.ServerId, provisioned.Identity);
            BackupProgress progress = (stage, percent) => SendProgressAsync(operationId, stage, percent);
            if (command.Remote is { } remote)
            {
                await backups.FetchAsync(location, remote, command.Sha256, command.SizeBytes, progress, cancellationToken);
            }
            else if (command.Ticket is { } ticket && command.SizeBytes is { } size)
            {
                // Another node's archive, relayed by the panel (a clone's, a transfer's): its progress once per percent.
                var reported = -1;
                await backups.ReceiveAsync(location, (output, token) => fileCommands.ReceiveIntoAsync(ticket, output, size, received =>
                {
                    var percent = size == 0 ? 100 : (int)(received * 100 / size);
                    return percent == reported ? Task.CompletedTask : progress(BackupStages.Downloading, reported = percent);
                }, token), command.Sha256, size, progress, cancellationToken);
            }

            // The game's database (1.0.37) goes back first, through the panel, which answers once it restored it: a refusal
            // leaves every file of the server as it was.
            Func<ZipArchiveEntry, CancellationToken, Task>? database = command.DatabaseTicket is { } databaseTicket && command.Paths is null
                ? async (entry, token) =>
                {
                    try
                    {
                        await using var content = await entry.OpenAsync(token);
                        await fileCommands.DeliverAsync(databaseTicket, content, entry.Length, s_databaseRestoreTimeout, token);
                    }
                    catch (FileManagerException ex)
                    {
                        throw new BackupException(BackupErrors.DatabaseFailed, $"The game's database was not restored: {ex.Message}", ex);
                    }
                }
            : null;
            await backups.RestoreAsync(location, provisioned, command.Sha256, command.Clean ? new CleanRestore(server.Manifest.Backup) : null,
                progress, cancellationToken, received: command.Ticket is not null, paths: command.Paths, database: database);
        });
    }

    /// <summary>The archive, then its remote copy: the panel forgets the backup only when both are gone.</summary>
    private async Task<CommandAck> DeleteBackupAsync(CommandEnvelope envelope, DeleteBackupCommand command)
    {
        if (!_servers.TryGetValue(command.ServerId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        try
        {
            var deleted = await Task.Run(() => backups.Delete(Backup(server, command.BackupId)));
            if (command.Remote is { } remote)
            {
                using var timeout = new CancellationTokenSource(s_remoteDeleteTimeout);
                await backups.DeleteRemoteAsync(remote, timeout.Token);
                deleted = true;
            }

            return new CommandAck(envelope.CommandId, deleted ? AckStatus.Accepted : AckStatus.AlreadyInState, null, null);
        }
        catch (BackupException ex)
        {
            return Rejected(envelope, ex.Code, ex.Message);
        }
    }

    private async Task<CommandAck> SendBackupAsync(CommandEnvelope envelope, SendBackupCommand command)
    {
        if (!_servers.TryGetValue(command.ServerId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        var location = Backup(server, command.BackupId);
        try
        {
            var opened = await backups.OpenAsync(location, command.Remote, CancellationToken.None);
            CommandAck ack;
            try
            {
                ack = fileCommands.Send(envelope, command.Ticket, $"backup {command.BackupId}", () => opened);
            }
            catch
            {
                opened.Dispose();
                throw;
            }

            if (ack.Status != AckStatus.Accepted)
            {
                opened.Dispose(); // refused before the transfer took it: the archive must not stay locked
            }

            return ack;
        }
        catch (BackupException ex)
        {
            return Rejected(envelope, ex.Code, ex.Message);
        }
    }

    /// <summary>One folder of a backup, read from its archive's index (whatever the server is doing).</summary>
    private async Task<CommandAck> ListBackupFilesAsync(CommandEnvelope envelope, ListBackupFilesCommand command)
    {
        if (!_servers.TryGetValue(command.ServerId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        try
        {
            using var timeout = new CancellationTokenSource(s_backupListTimeout);
            var listing = await Task.Run(() => BackupStore.ListAsync(Backup(server, command.BackupId), command.Path, timeout.Token,
                options.Platform == ManifestValidator.LinuxX64 ? FileNaming.Linux : FileNaming.Windows));
            return new CommandAck(envelope.CommandId, AckStatus.Accepted, null, null, listing);
        }
        catch (BackupException ex)
        {
            return Rejected(envelope, ex.Code, ex.Message);
        }
        catch (OperationCanceledException)
        {
            return Rejected(envelope, FileErrors.Failed, "Reading the backup's list of files took too long.");
        }
    }

    private string BackupsRoot => _config!.BackupsRootOrDefault(configs.Paths);

    private BackupLocation Backup(Server server, Guid backupId) => new(BackupsRoot, server.ShortId, backupId);

    /// <summary>A deleted server's backups go with it (the panel forgets them too).</summary>
    private void DeleteBackups(string shortId)
    {
        try
        {
            backups.DeleteAll(BackupsRoot, shortId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogBackupsNotDeleted(shortId, ex.Message);
        }
    }

    /// <summary>An operation that keeps the server from starting and its files from changing is running.</summary>
    private bool Exclusive(Guid serverId) => _operations.TryGetValue(serverId, out var operation) && operation.Exclusive;

    /// <summary>For tests: an operation still holds the server (its result may already be in the outbox).</summary>
    internal bool HoldsOperation(Guid serverId) => _operations.ContainsKey(serverId);

    private async Task<CommandAck> Control(CommandEnvelope envelope, Guid serverId, Func<ServerSupervisor, Task<AckStatus>> action,
        bool allowedDuringOperation)
    {
        if (!_servers.TryGetValue(serverId, out var server))
        {
            return Rejected(envelope, "server.unknown", "This node does not have that server.");
        }

        if (!allowedDuringOperation && Exclusive(serverId))
        {
            return new CommandAck(envelope.CommandId, AckStatus.Busy, "server.busy", "An operation is running on this server.");
        }

        ForgetSleep(serverId);
        RecheckUnverifiableHost(serverId);
        if (_strandedHosts.TryGetValue(serverId, out var stranded))
        {
            // Its game still runs in a host this agent cannot drive, and the panel shows the server offline (this agent
            // reports no game): a stop or kill ends that host (and the game); a start, the one action the panel offers
            // for an offline server, ends it first instead of running a second copy beside it. Ending it is a kill: the
            // game's console and Ctrl+C belong to that host, which does not speak this agent's protocol.
            if (envelope.Command is StopServerCommand or KillServerCommand)
            {
                var ended = EndStrandedHost(server);
                return _strandedHosts.ContainsKey(serverId)
                    ? HostNotEnded(envelope)
                    : new CommandAck(envelope.CommandId, ended ? AckStatus.Accepted : AckStatus.AlreadyInState, null, null);
            }

            if (envelope.Command is not StartServerCommand)
            {
                return stranded.Unverifiable
                    ? HostNotEnded(envelope)
                    : Rejected(envelope, "server.host_incompatible",
                        "The server's game still runs in a host process of another version of the agent, which this agent cannot manage. Stop or " +
                        "start the server to end it.");
            }

            EndStrandedHost(server);
            if (_strandedHosts.ContainsKey(serverId))
            {
                return HostNotEnded(envelope);
            }
        }

        // The supervisor refuses a start once an exclusive operation has begun, even one that began after the check above.
        var status = await action(server.Supervisor);
        return status == AckStatus.Busy
            ? new CommandAck(envelope.CommandId, AckStatus.Busy, "server.busy", "An operation is running on this server.")
            : new CommandAck(envelope.CommandId, status, null, null);
    }

    private CommandAck RunOperation(CommandEnvelope envelope, Guid serverId, Guid operationId, Func<CancellationToken, Task> work,
        string? stoppedMessage = null) =>
        RunOperation(envelope, serverId, operationId, exclusive: true, async cancellationToken =>
        {
            await work(cancellationToken);
            return null;
        }, stoppedMessage);

    /// <param name="exclusive">
    /// Nothing else may happen to the server meanwhile (everything but a backup): its supervisor refuses to start it until
    /// the operation ends (<see cref="ServerSupervisor.TryBeginExclusive"/>).
    /// </param>
    /// <param name="work">Returns what the operation produced, for its result.</param>
    /// <param name="stoppedMessage">
    /// The server must be stopped (the refusal's message, <c>server.running</c>). Checked with the supervisor's own
    /// state, so a start that was accepted but not handled yet is never missed.
    /// </param>
    private CommandAck RunOperation(CommandEnvelope envelope, Guid serverId, Guid operationId, bool exclusive,
        Func<CancellationToken, Task<CommandResult?>> work, string? stoppedMessage = null)
    {
        var running = new RunningOperation(operationId, exclusive);
        if (!_operations.TryAdd(serverId, running))
        {
            return new CommandAck(envelope.CommandId, AckStatus.Busy, "server.busy", "Another operation is running on this server.");
        }

        var gate = exclusive && _servers.TryGetValue(serverId, out var server) ? server.Supervisor : null;
        if (gate is not null && !gate.TryBeginExclusive(requireStopped: stoppedMessage is not null))
        {
            _operations.TryRemove(new KeyValuePair<Guid, RunningOperation>(serverId, running));
            return Rejected(envelope, "server.running", stoppedMessage ?? "The server is busy.");
        }

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_endingOperations.Token);
        _cancellations[operationId] = cancellation;
        _ = Task.Run(async () =>
        {
            OperationCompleted result;
            try
            {
                var produced = await work(cancellation.Token);
                result = new OperationCompleted(operationId, serverId, OperationOutcome.Succeeded, null, null, produced);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                LogOperationCancelled(operationId, serverId);
                result = new OperationCompleted(operationId, serverId, OperationOutcome.Cancelled, "operation.cancelled",
                    _endingOperations.IsCancellationRequested ? "The agent stopped." : "Cancelled.");
            }
            catch (Exception ex)
            {
                // Whatever went wrong, the panel must learn that the operation ended.
                LogOperationFailed(ex, operationId, serverId);
                var code = ex switch
                {
                    GameProcessException process => process.Code,
                    FileManagerException file => file.Code,
                    BackupException backup => backup.Code,
                    _ => "operation.failed",
                };
                result = new OperationCompleted(operationId, serverId, OperationOutcome.Failed, code, Shortened(ex.Message));
            }
            finally
            {
                _cancellations.TryRemove(operationId, out _);
                cancellation.Dispose();
                gate?.EndExclusive();
            }

            // In the outbox before the operation counts as ended: an agent that stops now still reports it.
            KeepResult(result);
            _operations.TryRemove(new KeyValuePair<Guid, RunningOperation>(serverId, running));
            running.Ended.TrySetResult();
            await DeliverResultAsync(result);
        });
        return new CommandAck(envelope.CommandId, AckStatus.Accepted, null, null);
    }

    /// <summary>The agent is stopping: cancels the operations in flight and waits for them to end, at most <paramref name="limit"/>.</summary>
    private async Task EndOperationsAsync(TimeSpan limit)
    {
        await _endingOperations.CancelAsync();
        var ending = _operations.Values.Select(o => o.Ended.Task).ToList();
        try
        {
            await Task.WhenAll(ending).WaitAsync(limit, clock);
        }
        catch (TimeoutException)
        {
            LogOperationsLeft(ending.Count(t => !t.IsCompleted));
        }
    }

    /// <summary>
    /// Puts an operation's result in the outbox. One that cannot be written (a full disk) is logged and kept in memory:
    /// it is still delivered, counts as in flight for the Hello, and its write is retried with the records'
    /// (<see cref="RetryUnsavedResults"/>).
    /// </summary>
    private void KeepResult(OperationCompleted result)
    {
        try
        {
            store.SaveResult(result);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _unsavedResults[result.OperationId] = result;
            LogResultNotSaved(result.OperationId, ex.Message);
        }
    }

    private void RetryUnsavedResults()
    {
        foreach (var (operationId, result) in _unsavedResults)
        {
            try
            {
                store.SaveResult(result);
                if (!_unsavedResults.TryRemove(new KeyValuePair<Guid, OperationCompleted>(operationId, result)))
                {
                    store.DeleteResult(operationId); // delivered meanwhile
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogResultNotSaved(operationId, ex.Message);
            }
        }
    }

    /// <summary>Sends a result kept in the outbox (or in memory), and removes it from there once the panel has it.</summary>
    private async Task DeliverResultAsync(OperationCompleted result)
    {
        if (await panel.DeliverAsync(nameof(IAgentHub.OperationCompleted), result, _stopping.Token))
        {
            Delivered(result.OperationId);
        }
    }

    /// <summary>The longest failure message sent to the panel: a game's or an archive's text can be any length.</summary>
    public const int MaxResultMessage = 2048;

    /// <summary>
    /// <paramref name="message"/> without control characters (line breaks become spaces), cut to <see cref="MaxResultMessage"/>:
    /// an archive's entry names come into it, and a result too large for the panel's hub would be refused at every reconnect.
    /// </summary>
    public static string? Shortened(string? message)
    {
        if (message is null)
        {
            return null;
        }

        var clean = new StringBuilder(Math.Min(message.Length, MaxResultMessage + 1));
        foreach (var c in message)
        {
            if (clean.Length > MaxResultMessage)
            {
                break;
            }

            clean.Append(char.IsControl(c) ? ' ' : c);
        }

        return clean.Length > MaxResultMessage ? clean.ToString(0, MaxResultMessage - 1) + "…" : clean.ToString();
    }

    private async Task DeliverPendingResultsAsync(CancellationToken cancellationToken)
    {
        // A result stored before results were cut (or by an older agent) is cut now, so it can still be delivered.
        foreach (var stored in store.PendingResults().Concat(_unsavedResults.Values).DistinctBy(r => r.OperationId))
        {
            var result = stored.Message is { Length: > MaxResultMessage } ? stored with { Message = Shortened(stored.Message) } : stored;
            if (!await panel.DeliverAsync(nameof(IAgentHub.OperationCompleted), result, cancellationToken))
            {
                return;
            }

            Delivered(result.OperationId);
        }
    }

    private void Delivered(Guid operationId)
    {
        _unsavedResults.TryRemove(operationId, out _);
        store.DeleteResult(operationId);
    }

    /// <summary>
    /// The Hello carries a snapshot of every server, but the channel opens only once the panel accepted it: a server
    /// that changed state in between (one the agent resumed as it started, say) would stay wrong in the panel. Each
    /// server's latest change is delivered again; the panel ignores the ones it already has (same sequence).
    /// </summary>
    private async Task DeliverLatestStatesAsync(CancellationToken cancellationToken)
    {
        foreach (var change in _servers.Values.Select(s => s.Supervisor.LastChange).OfType<ServerStateChanged>())
        {
            if (!await panel.DeliverAsync(nameof(IAgentHub.ServerStateChanged), change, cancellationToken))
            {
                return;
            }
        }
    }

    private async Task SendProgressAsync(Guid operationId, string stage, double? percent) =>
        _ = await panel.SendAsync(nameof(IAgentHub.OperationProgress), new OperationProgress(operationId, stage, percent, null), _stopping.Token);

    /// <summary>
    /// Where a server lives and who it runs as, with the files the file manager keeps from its users: the console log of a
    /// game that writes its RCON password there (GoldSrc), and the logs of one that logs its command line or its password
    /// (Satisfactory, Myth of Empires).
    /// </summary>
    private ProvisionedServer Describe(Server server) =>
        provisioner.Describe(_config!.ServersRootOrDefault(configs.Paths), server.ShortId) with { PrivateFiles = PrivateFiles(server.Manifest) };

    internal static IReadOnlyList<string> PrivateFiles(GameManifest manifest) =>
        [.. manifest.Runtime.Values.Where(r => r.Console.Rcon?.Protocol == RconProtocol.GoldSrc && r.Console.LogFile is not null)
            .SelectMany(r => (r.Console.PrivatePaths ?? []).Prepend(r.Console.LogFile!))
            // Satisfactory's server logs its command line, which claims it with the password (-AutoClaimServer); Myth of
            // Empires' logs its remote console's password (1.1.9).
            .Concat(manifest.Runtime.Values.Where(r => r.Console.Rcon is { Protocol: not RconProtocol.GoldSrc }).SelectMany(r => r.Console.PrivatePaths ?? []))
            .Select(p => p.Replace('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    private ServerSupervisor Add(Guid serverId, ServerRuntimeSpec spec, string? rconPassword, IReadOnlyList<string>? formers = null)
    {
        var definition = Definition(serverId, spec, rconPassword, formers);
        var log = options.ConsoleLog is { } logOptions
            ? new ConsoleLog(ConsoleLogDirectory(spec.ShortId), logOptions, clock, loggerFactory.CreateLogger<ConsoleLog>())
            : null;
        var console = new ServerConsole(new ConsoleBuffer(clock, options.ConsoleBufferCapacity), log);
        // Games run in host processes when the agent has them; installs keep running SteamCMD itself (doc 06).
        var supervisor = new ServerSupervisor(definition, (IGameProcessManager?)Hosts ?? processes, this, clock, supervisorOptions,
            loggerFactory.CreateLogger<ServerSupervisor>(), files, rcon, firewall, console, query, _urls,
            prepare: (current, cancellationToken) => _workshop.PrepareAsync(current, console, cancellationToken));
        _servers[serverId] = new Server(spec.ShortId, Parse(spec), spec, rconPassword, supervisor) { FormerRconPasswords = formers };
        return supervisor;
    }

    /// <summary>The servers and the identities their games run as, for their accounts' outbound blocks.</summary>
    private IReadOnlyCollection<ServerAccount> ServerAccounts()
    {
        var root = _config!.ServersRootOrDefault(configs.Paths);
        return [.. _servers.Values.Select(s => new ServerAccount(s.ShortId, provisioner.Describe(root, s.ShortId).Identity))];
    }

    private string ConsoleLogDirectory(string shortId)
    {
        ServerShortId.Validate(shortId);
        return Path.Combine(configs.Paths.ConsoleLogsDirectory, shortId);
    }

    /// <summary>
    /// A Steam login lent to the server's SteamCMD is taken back when the run ends; should the agent have stopped during
    /// one, it is still in the server's folder. No SteamCMD runs while the agent starts.
    /// </summary>
    private void DeleteLentSteamLogin(Guid serverId, string shortId)
    {
        try
        {
            var directory = provisioner.Describe(_config!.ServersRootOrDefault(configs.Paths), shortId).Directory;
            foreach (var lent in SteamCmdLayout.LentLogins)
            {
                files.Delete(directory, lent);
            }
        }
        catch (Exception ex) when (ex is GameProcessException or IOException or UnauthorizedAccessException)
        {
            LogSteamLoginNotDeleted(serverId, ex.Message);
        }
    }

    private void DeleteConsoleLogs(string shortId)
    {
        try
        {
            var directory = ConsoleLogDirectory(shortId);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogConsoleLogsNotDeleted(shortId, ex.Message);
        }
    }

    /// <summary>
    /// Whether a spec's manifest is still this server's. The panel sends a manifest as this node's platform reads it
    /// (<see cref="ManifestPlatforms.For"/>), which changed in 1.0.49 and 1.0.52: a server keeps the text it was installed
    /// with, which is the same game when this platform reads both alike.
    /// </summary>
    private bool SameGame(string given, string kept) =>
        given == kept || ManifestPlatforms.Canonical(given, options.Platform) == ManifestPlatforms.Canonical(kept, options.Platform);

    private ServerDefinition Definition(Guid serverId, ServerRuntimeSpec spec, string? rconPassword, IReadOnlyList<string>? formers = null)
    {
        var provisioned = provisioner.Describe(_config!.ServersRootOrDefault(configs.Paths), spec.ShortId);
        if (spec.Limits is { IsValid: false })
        {
            throw new LaunchPlanException("The server's limits are out of range.");
        }

        if (spec.SteamBranch is { } branch && !SteamBranch.IsName(branch))
        {
            throw new LaunchPlanException("The server's Steam branch is not a branch name.");
        }

        var plan = LaunchPlanRenderer.Render(Parse(spec), options.Platform,
            Binding(spec, rconPassword) with { Directory = provisioned.Directory, FormerRconPasswords = formers });
        return new ServerDefinition(serverId, spec.ShortId, provisioned.Directory, provisioned.Identity, plan, spec.AutoStart, spec.RestartOnCrash,
            ProcessLimits.From(spec.Limits));
    }

    private static ServerBinding Binding(ServerRuntimeSpec spec, string? rconPassword) => new(spec.ShortId, spec.Variables,
        spec.Ports?.ToDictionary(p => p.Key, p => new PortAssignment(p.Value.IpAddress, p.Value.Port)), spec.ExtraArguments, rconPassword,
        Addons: spec.Addons,
        // The game's database (Pulsar 1.0.37): its user is the database's namesake.
        Database: spec.Database is { } database ? new GameDatabaseBinding(database.Host, database.Port, database.Name, database.Name, database.Password) : null);

    /// <summary>32 random letters and digits (about 190 bits): RCON is exposed on the game's TCP port (docs/architecture/08, T18).</summary>
    private static string NewRconPassword() =>
        System.Security.Cryptography.RandomNumberGenerator.GetString("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789", 32);

    private static GameManifest Parse(ServerRuntimeSpec spec)
    {
        var result = ManifestParser.Parse(Encoding.UTF8.GetBytes(spec.Manifest));
        return result.IsValid
            ? result.Manifest!
            : throw new LaunchPlanException("Invalid manifest: " + string.Join("; ", result.Errors));
    }

    /// <summary>
    /// Changes a server's record; never fails the caller (a state change of the server, the agent's start or stop). A
    /// record that cannot be written (a full disk, a file another program holds) is logged and its change kept: it is
    /// written with the record's next change, or retried with the metrics (<see cref="RetryUnsavedRecords"/>).
    /// </summary>
    private void UpdateRecord(Guid serverId, Func<ServerRecord, ServerRecord> change)
    {
        lock (_recordLock)
        {
            if (_unsavedRecords.TryRemove(serverId, out var earlier))
            {
                var later = change;
                change = r => later(earlier(r));
            }

            try
            {
                if (store.Load(serverId) is { } record)
                {
                    store.Save(change(record));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _unsavedRecords[serverId] = change;
                LogRecordNotSaved(serverId, ex.Message);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Unreadable (set aside at the agent's next start): there is nothing to change.
                LogRecordNotChanged(ex, serverId);
            }
        }
    }

    private void RetryUnsavedRecords()
    {
        foreach (var serverId in _unsavedRecords.Keys)
        {
            UpdateRecord(serverId, r => r);
        }

        RetryUnsavedResults();
    }

    private static CommandAck Rejected(CommandEnvelope envelope, string code, string message) =>
        new(envelope.CommandId, AckStatus.Rejected, code, message);

    private static CommandAck HostNotEnded(CommandEnvelope envelope) =>
        Rejected(envelope, "server.host_not_ended", "The server's game still runs in a host process that could not be ended or checked " +
            "(see the agent's log); try again. It is never started a second time beside it.");

    /// <summary>
    /// A game left running in a host this agent cannot drive: one of another protocol version, or one that could not be
    /// checked (its process cannot be opened). It is also the lock of the commands that end it.
    /// </summary>
    private sealed class StrandedHost(GameHostRecord record, bool unverifiable)
    {
        public GameHostRecord Record { get; } = record;

        public bool Unverifiable { get; } = unverifiable;
    }

    private sealed record RunningOperation(Guid Id, bool Exclusive)
    {
        /// <summary>Completes once the operation's work has ended, whatever its outcome.</summary>
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The most earlier RCON passwords kept for a game that keeps its admin password itself.</summary>
    internal const int MaxFormerRconPasswords = 3;

    /// <summary>
    /// The earlier RCON passwords to keep, newest first: only for a game that keeps its admin password itself (Satisfactory's
    /// API, Pulsar 1.1.9), whose agent logs in with one of them to give it the new one; none for any other game.
    /// </summary>
    internal static IReadOnlyList<string>? Formers(GameManifest manifest, string? previous, IReadOnlyList<string>? kept, string? current)
    {
        if (!manifest.Runtime.Values.Any(r => r.Console.Rcon?.Protocol == RconProtocol.Satisfactory))
        {
            return null;
        }

        var formers = (previous is not null && previous != current ? [previous] : Enumerable.Empty<string>())
            .Concat(kept ?? []).Where(p => p != current).Distinct(StringComparer.Ordinal).Take(MaxFormerRconPasswords).ToList();
        return formers.Count == 0 ? null : formers;
    }

    private sealed record Server(string ShortId, GameManifest Manifest, ServerRuntimeSpec Spec, string? RconPassword, ServerSupervisor Supervisor)
    {
        /// <summary>The earlier RCON passwords kept for a game that keeps its admin password itself (<see cref="Formers"/>).</summary>
        public IReadOnlyList<string>? FormerRconPasswords { get; init; }

        // Holds secrets: never print them.
        public override string ToString() => $"Server {{ ShortId = {ShortId} }}";
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The servers root's rules could not be set again: {Reason}")]
    private partial void LogServersRootNotSecured(string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The machine is going to sleep: stopping its {Count} game servers that run")]
    private partial void LogMachineSleeping(int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "The machine woke up (asleep since {Since}): starting the game servers that were running")]
    private partial void LogMachineResumed(DateTimeOffset? since);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent stopping: {Count} game servers keep running in their host processes")]
    private partial void LogLeftRunning(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server {ServerId}: its host process is gone, and its game with it")]
    private partial void LogHostGone(Guid serverId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server {ServerId} is not on this node anymore: killing its host process {HostProcessId}")]
    private partial void LogOrphanHost(Guid serverId, int hostProcessId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Server {ServerId} is not loaded, but its game still runs in its host process {HostProcessId}: left running, and its host record kept")]
    private partial void LogHostOfUnloadedServer(Guid serverId, int hostProcessId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Server {ServerId}: games run in the agent now (Pulsar:ServerHosts is off); ending the host process {HostProcessId} an earlier run left")]
    private partial void LogLeftHostEnded(Guid serverId, int hostProcessId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server {ServerId}: ending its host process {HostProcessId} of another version of the agent, and its game")]
    private partial void LogStrandedHostEnded(Guid serverId, int hostProcessId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted a request to stop the game servers left by an earlier run of the agent")]
    private partial void LogStaleStopServersMarker();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete an old request to stop the game servers: {Reason}")]
    private partial void LogStopServersMarkerNotDeleted(string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server {ServerId}: where its game runs could not be saved: {Reason}")]
    private partial void LogHostNotSaved(Guid serverId, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Server {ServerId}: its record could not be saved ({Reason}); trying again in a few seconds")]
    private partial void LogRecordNotSaved(Guid serverId, string reason);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "The result of operation {OperationId} could not be saved ({Reason}); it is delivered from memory, and saving it is tried again in a few seconds")]
    private partial void LogResultNotSaved(Guid operationId, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Server {ServerId}: its record could not be read to change it")]
    private partial void LogRecordNotChanged(Exception exception, Guid serverId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Servers loaded: {Count} (servers root {ServersRoot})")]
    private partial void LogLoaded(int count, string serversRoot);

    [LoggerMessage(Level = LogLevel.Error, Message = "Server {ServerId} could not be loaded from its stored spec")]
    private partial void LogServerNotLoaded(Exception exception, Guid serverId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Server {ServerId} provisioned ({ShortId})")]
    private partial void LogProvisioned(Guid serverId, string shortId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Server {ServerId} ({ShortId}) emptied to become another game: its folder and account were deleted")]
    private partial void LogCleaned(Guid serverId, string shortId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Server {ServerId} installed")]
    private partial void LogInstalled(Guid serverId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Server {ServerId}: addon {Addon} installed ({Release})")]
    private partial void LogAddonInstalled(Guid serverId, string addon, string release);

    [LoggerMessage(Level = LogLevel.Information, Message = "Server {ServerId}: {Added} mod file(s) written, {Removed} deleted")]
    private partial void LogModsChanged(Guid serverId, int added, int removed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Server {ServerId}: modpack installed ({Files} files)")]
    private partial void LogModpackInstalled(Guid serverId, int files);

    [LoggerMessage(Level = LogLevel.Information, Message = "Server {ServerId}: addon {Addon} removed ({Replaced} game files to restore)")]
    private partial void LogAddonRemoved(Guid serverId, string addon, int replaced);

    [LoggerMessage(Level = LogLevel.Information, Message = "Server {ServerId} ({ShortId}) deleted from this node")]
    private partial void LogDeleted(Guid serverId, string shortId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Server {ServerId}: new runtime spec applied")]
    private partial void LogSpecApplied(Guid serverId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server {ServerId}: killed {Count} processes its account ran outside the server's job")]
    private partial void LogStraysKilled(Guid serverId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server {ServerId} ({ShortId}): its firewall rules could not be removed ({Reason}); they stay until unenroll removes the agent's rules")]
    private partial void LogFirewallRulesNotRemoved(Guid serverId, string shortId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The console history of deleted server {ShortId} could not be removed: {Reason}")]
    private partial void LogConsoleLogsNotDeleted(string shortId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The backups of deleted server {ShortId} could not be removed: {Reason}")]
    private partial void LogBackupsNotDeleted(string shortId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Unfinished backups could not be cleaned up: {Reason}")]
    private partial void LogBackupsNotCleaned(string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server {ServerId}: a Steam login left in its folder could not be removed: {Reason}")]
    private partial void LogSteamLoginNotDeleted(Guid serverId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operation {OperationId} on server {ServerId} cancelled")]
    private partial void LogOperationCancelled(Guid operationId, Guid serverId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent stopping: {Count} operations had not ended when their time was up; the agent stops without waiting for them")]
    private partial void LogOperationsLeft(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Operation {OperationId} on server {ServerId} failed")]
    private partial void LogOperationFailed(Exception exception, Guid operationId, Guid serverId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server {ServerId}: the update check could not read the server's files")]
    private partial void LogUpdateCheckFailed(Exception exception, Guid serverId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Server {ServerId} was not stopped for the machine's sleep: {Reason}")]
    private partial void LogSleepSkipped(Guid serverId, string reason);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Server {ServerId}: update check found {Installed} installed, {Latest} offered, update available {Available} {ErrorCode}")]
    private partial void LogUpdateChecked(Guid serverId, string? installed, string? latest, bool? available, string? errorCode);
}
