using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Pulsar.Agent.Core.Processes;

public sealed class GameHostOptions
{
    /// <summary>Characters of output kept for an agent that is not reading (about 2 MiB).</summary>
    public int OutputCapacity { get; set; } = 1024 * 1024;

    /// <summary>A host nobody connects to in this time after it started ends (the agent died before connecting).</summary>
    public TimeSpan FirstConnectionTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long children may outlive the game's main process while no agent is connected to decide.</summary>
    public TimeSpan TreeGrace { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long console input (or Ctrl+C) may take from when the host received it, its wait behind other input included:
    /// the agent's own wait for it (<c>SupervisorOptions.InputTimeout</c>). Then it is given up, never written later.
    /// </summary>
    public TimeSpan InputTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The protocol this host speaks (tests play a host of another version of the agent).</summary>
    internal int Protocol { get; set; } = GameHostProtocol.Version;
}

/// <summary>
/// The host of one game server (<c>PulsarAgent host</c>, docs/architecture/06, "Server hosts"): a process of its own
/// that starts the game with the agent's process manager and owns its Job and console, so the game keeps running when
/// the agent stops, crashes or is updated. The agent talks to it over a named pipe only it may open; one connection at
/// a time, and the next one when an agent comes back. While no agent reads, output waits in a bounded ring; when the
/// game exits, the host keeps its exit code until an agent collects it and releases the host. If the host itself dies,
/// the Job closes and the game dies with it: nothing is left running unwatched.
/// </summary>
public sealed partial class GameHostService(
    IGameProcessManager processes,
    Guid serverId,
    string pipe,
    GameHostOptions options,
    TimeProvider clock,
    ILogger<GameHostService> logger,
    Func<string, NamedPipeServerStream>? createPipe = null) : IDisposable
{
    // A pipe that keeps breaking (a client connecting and leaving in a loop) must not keep the host busy.
    private static readonly TimeSpan s_brokenPipePause = TimeSpan.FromMilliseconds(100);

    private readonly Lock _lock = new();
    private readonly OutputRing _output = new(options.OutputCapacity);
    private readonly CancellationTokenSource _released = new();
    private IGameProcess? _game;
    private int? _exitCode;
    private bool _reachedMemoryLimit;
    private Session? _session;
    private int _treeGraceStarted;
    private Task _pump = Task.CompletedTask;
    private Task? _ending;

    /// <summary>Serves agents until one releases the host (or none came at all). Returns the process's exit code.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        NamedPipeServerStream server;
        try
        {
            server = (createPipe ?? GameHostPipes.CreateServer)(pipe);
        }
        catch (IOException ex)
        {
            // Another process has the pipe already: never serve beside it.
            LogPipeTaken(serverId, pipe, ex.Message);
            return 3;
        }

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _released.Token);
        await using (server)
        {
            LogListening(serverId, pipe);
            while (!stopping.IsCancellationRequested)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                if (Volatile.Read(ref _game) is null)
                {
                    wait.CancelAfter(options.FirstConnectionTimeout);
                }

                var broken = false;
                try
                {
                    await server.WaitForConnectionAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
                {
                    LogNobodyCame(serverId);
                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException ex)
                {
                    // A client that connected and left before the wait returned: the pipe is broken, not the host.
                    LogBrokenConnection(serverId, ex.Message);
                    broken = true;
                }

                if (broken)
                {
                    GameHostPipes.Reset(server);
                    try
                    {
                        await Task.Delay(s_brokenPipePause, clock, stopping.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    continue;
                }

                await ServeAsync(server, stopping.Token).ConfigureAwait(false);
                // Also when the client already left (the pipe is broken, not connected): until it is disconnected, the
                // next wait for a connection fails, which would end the host and its game.
                GameHostPipes.Reset(server);
            }
        }

        await EndGameAsync().ConfigureAwait(false);
        LogEnded(serverId);
        return 0;
    }

    private async Task ServeAsync(NamedPipeServerStream stream, CancellationToken cancellationToken)
    {
        var session = new Session(this, stream, cancellationToken);
        lock (_lock)
        {
            _session = session;
        }

        LogConnected(serverId);
        try
        {
            await session.RunAsync().ConfigureAwait(false);
        }
        finally
        {
            IGameProcess? exited = null;
            lock (_lock)
            {
                if (_session == session)
                {
                    _session = null;
                    exited = _exitCode is not null ? _game : null;
                }
            }

            await session.DisposeAsync().ConfigureAwait(false);
            LogDisconnected(serverId);
            if (exited is not null)
            {
                // The game ended while this agent was here: what is left of its tree is this host's to end now.
                _ = EndTreeAfterGraceAsync(exited);
            }
        }
    }

    private GameHostStatus Status()
    {
        lock (_lock)
        {
            return new GameHostStatus(serverId, _game?.ProcessId, _game?.StartedAt, _exitCode, _reachedMemoryLimit, _game?.SupportsInterrupt ?? false,
                _output.Start, _output.End);
        }
    }

    private async Task<HostReply> StartAsync(HostStart start)
    {
        if (start.Launch.ServerId != serverId)
        {
            return new HostReply(start.Id, "host.wrong_server", "This host belongs to another server.");
        }

        if (Volatile.Read(ref _game) is not null)
        {
            return new HostReply(start.Id, "host.already_started", "This host already started its game.");
        }

        IGameProcess game;
        try
        {
            game = await processes.StartAsync(start.Launch.ToSpec(), _released.Token).ConfigureAwait(false);
        }
        catch (GameProcessException ex)
        {
            LogStartFailed(serverId, ex.Code, ex.Message);
            return new HostReply(start.Id, ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogStartFailedUnexpectedly(ex, serverId);
            return new HostReply(start.Id, "process.start_failed", ex.Message);
        }

        lock (_lock)
        {
            _game = game;
        }

        LogStarted(serverId, game.ProcessId);
        _pump = PumpAsync(game);
        _ = WatchExitAsync(game);
        return new HostReply(start.Id, Status: Status());
    }

    /// <summary>Drains the game's output into the ring (a game whose output is not read blocks) whether or not anyone reads.</summary>
    private async Task PumpAsync(IGameProcess game)
    {
        try
        {
            await foreach (var chunk in game.Output.ReadAllAsync().ConfigureAwait(false))
            {
                _output.Append(chunk.Text, chunk.At);
            }
        }
        finally
        {
            _output.Complete();
        }
    }

    private async Task WatchExitAsync(IGameProcess game)
    {
        var code = await game.Exited.ConfigureAwait(false);
        int remaining;
        Session? session;
        lock (_lock)
        {
            _exitCode = code;
            _reachedMemoryLimit = game.ReachedMemoryLimit;
            remaining = game.CountProcesses();
            session = _session;
        }

        LogExited(serverId, code, remaining);
        if (session is not null)
        {
            // The agent decides about what is left of the tree (its own grace period). One that leaves meanwhile, before
            // it decides, leaves it to this host again (ServeAsync).
            try
            {
                await session.SendAsync(new HostExited(code, _reachedMemoryLimit, remaining)).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // The agent left as the game ended.
            }
        }

        await EndTreeAfterGraceAsync(game).ConfigureAwait(false);
    }

    /// <summary>
    /// What is left of an exited game's tree when no agent is there to decide (none was connected, or the one that was
    /// left before it decided): children (crash handlers, helpers) get the same grace the agent would give them, then end.
    /// Once per game.
    /// </summary>
    private async Task EndTreeAfterGraceAsync(IGameProcess game)
    {
        if (game.CountProcesses() == 0 || Interlocked.Exchange(ref _treeGraceStarted, 1) != 0)
        {
            return;
        }

        try
        {
            await Task.Delay(options.TreeGrace, clock, _released.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        game.TerminateTree(1);
    }

    /// <summary>
    /// Disposes the game (once): its job is terminated, so whatever is left of the tree ends, and its console closes, so
    /// the last of its output (a pseudo console's final screen comes as it closes) reaches the ring, which completes.
    /// </summary>
    private Task EndGameAsync()
    {
        lock (_lock)
        {
            return _ending ??= _game is { } game ? Task.Run(() => EndAsync(game)) : Task.CompletedTask;
        }

        async Task EndAsync(IGameProcess game)
        {
            await game.DisposeAsync().ConfigureAwait(false);
            await _pump.ConfigureAwait(false);
        }
    }

    /// <summary>One agent's connection.</summary>
    private sealed class Session(GameHostService host, NamedPipeServerStream stream, CancellationToken stopping) : IAsyncDisposable
    {
        // Within the agent's wait for the answer to a release (HostedGameProcess).
        private static readonly TimeSpan s_releaseGameWait = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan s_releaseOutputWait = TimeSpan.FromSeconds(2);

        // Console input waiting in the host, the one being written included (the agent itself keeps as many waiting).
        private const int MaxQueuedInputs = 16;

        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly CancellationTokenSource _closed = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        private Task _forwarding = Task.CompletedTask;
        private Task _inputs = Task.CompletedTask; // console input being written, one request after the other
        private int _queuedInputs;
        private bool _greeted;

        public async Task RunAsync()
        {
            try
            {
                while (!_closed.IsCancellationRequested)
                {
                    var frame = await GameHostProtocol.ReadAsync(stream, _closed.Token).ConfigureAwait(false);
                    if (frame is null)
                    {
                        return;
                    }

                    if (frame is not HostRequest request)
                    {
                        host.LogUnexpectedFrame(host.ServerId, frame.GetType().Name);
                        return;
                    }

                    if (request is HostInput or HostInterrupt)
                    {
                        // Answered when written: a game that stopped reading its input keeps the write waiting, and the
                        // requests after it (a kill, a release) must still be read. In order, one at a time, each within
                        // its time from now; too many waiting are refused at once.
                        if (Interlocked.Increment(ref _queuedInputs) > MaxQueuedInputs)
                        {
                            Interlocked.Decrement(ref _queuedInputs);
                            if (!await SendAsync(new HostReply(request.Id, GameHostErrors.InputBusy,
                                "Console input is piling up behind a command the game does not take.")).ConfigureAwait(false))
                            {
                                return;
                            }

                            continue;
                        }

                        _inputs = AnswerInputAsync(request, host.Clock.GetUtcNow() + host.InputTimeout, _inputs);
                        continue;
                    }

                    var reply = await HandleAsync(request).ConfigureAwait(false);
                    if (!await SendAsync(reply).ConfigureAwait(false))
                    {
                        return;
                    }

                    if (request is HostRelease)
                    {
                        await host._released.CancelAsync().ConfigureAwait(false);
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
            {
                // The agent went away (or spoke nonsense): the game keeps running, and the next agent connects again.
                if (ex is InvalidDataException)
                {
                    host.LogUnexpectedFrame(host.ServerId, ex.Message);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Whatever goes wrong with one connection ends it, never the host: the game would die with it.
                host.LogSessionFailed(ex, host.ServerId);
            }
        }

        /// <summary>
        /// Writes one input after the one before it, by <paramref name="deadline"/>: the agent gave up on it then (the user
        /// was told the game did not take it), so one whose time ran out before its turn is not written at all.
        /// </summary>
        private async Task AnswerInputAsync(HostRequest request, DateTimeOffset deadline, Task previous)
        {
            await previous.ConfigureAwait(false);
            try
            {
                var left = deadline - host.Clock.GetUtcNow();
                if (left <= TimeSpan.Zero)
                {
                    await SendAsync(Expired(request)).ConfigureAwait(false);
                    return;
                }

                using var limit = new CancellationTokenSource(left, host.Clock);
                await SendAsync(await HandleAsync(request, limit.Token).ConfigureAwait(false)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The connection is going away: the write was given up.
            }
            finally
            {
                Interlocked.Decrement(ref _queuedInputs);
            }
        }

        private static HostReply Expired(HostRequest request) =>
            new(request.Id, GameHostErrors.InputExpired, "The game did not take its console input in time.");

        /// <summary>The answer to a request; a request that fails in any way is answered as failed, never left to end the host.</summary>
        /// <param name="inputDeadline">Ends the wait for an input or Ctrl+C to be written.</param>
        private async Task<HostReply> HandleAsync(HostRequest request, CancellationToken inputDeadline = default)
        {
            try
            {
                return await HandleCoreAsync(request, inputDeadline).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_closed.IsCancellationRequested)
            {
                throw; // the connection is going away
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                host.LogRequestFailed(ex, host.ServerId, request.GetType().Name);
                return new HostReply(request.Id, "host.request_failed", ex.Message);
            }
        }

        private async Task<HostReply> HandleCoreAsync(HostRequest request, CancellationToken inputDeadline)
        {
            if (request is HostHello hello)
            {
                if (hello.Protocol != host.Protocol)
                {
                    return new HostReply(hello.Id, "host.protocol", $"This host speaks protocol {host.Protocol}, not {hello.Protocol}.");
                }

                _greeted = true;
                return new HostReply(hello.Id, Status: host.Status());
            }

            if (!_greeted)
            {
                return new HostReply(request.Id, "host.protocol", "Say hello first.");
            }

            if (request is HostStart start)
            {
                return await host.StartAsync(start).ConfigureAwait(false);
            }

            if (request is HostRelease)
            {
                // Answered once the tree is gone, as disposing a local process returns: the agent may delete the
                // server's files right after. The game is disposed first, so its last output (what a pseudo console
                // shows as it closes) is forwarded before the answer, which the agent waits for before it closes the
                // console. Both waits are bounded: the agent's own wait for the answer is longer.
                if (Volatile.Read(ref host._game) is { } running)
                {
                    running.TerminateTree(1);
                    await WithinAsync(host.EndGameAsync(), s_releaseGameWait).ConfigureAwait(false);
                    await WithinAsync(_forwarding, s_releaseOutputWait).ConfigureAwait(false);
                }

                return new HostReply(request.Id);
            }

            if (request is HostSubscribe subscribe)
            {
                await _forwarding.ConfigureAwait(false);
                _forwarding = ForwardAsync(subscribe.From);
                return new HostReply(request.Id);
            }

            if (Volatile.Read(ref host._game) is not { } game)
            {
                return new HostReply(request.Id, "host.not_started", "No game was started.");
            }

            using var writing = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, inputDeadline);
            try
            {
                switch (request)
                {
                    case HostInput input:
                        await game.WriteInputAsync(input.Text, writing.Token).ConfigureAwait(false);
                        return new HostReply(request.Id);
                    case HostInterrupt:
                        await game.SendInterruptAsync(writing.Token).ConfigureAwait(false);
                        return new HostReply(request.Id);
                    case HostCloseWindows:
                        await game.CloseWindowsAsync(writing.Token).ConfigureAwait(false);
                        return new HostReply(request.Id);
                    case HostTerminate terminate:
                        game.TerminateTree(terminate.ExitCode);
                        return new HostReply(request.Id);
                    case HostLimits limits:
                        game.ApplyLimits(limits.Limits);
                        return new HostReply(request.Id);
                    case HostSample:
                        return new HostReply(request.Id, Usage: game.SampleUsage());
                    default:
                        return new HostReply(request.Id, "host.unknown_request", $"{request.GetType().Name} is not a request this host knows.");
                }
            }
            catch (GameProcessException ex)
            {
                return new HostReply(request.Id, ex.Code, ex.Message);
            }
            catch (OperationCanceledException) when (inputDeadline.IsCancellationRequested && !_closed.IsCancellationRequested)
            {
                return Expired(request);
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
            {
                return new HostReply(request.Id, "host.request_failed", ex.Message);
            }
        }

        /// <summary>Output from <paramref name="from"/> on: what the ring still has, then as it comes, until the output ends.</summary>
        private async Task ForwardAsync(long from)
        {
            var cursor = from;
            try
            {
                while (!_closed.IsCancellationRequested)
                {
                    var read = host._output.Read(cursor, GameHostProtocol.MaxOutputCharacters);
                    if (read.Lost is { } lost)
                    {
                        if (!await SendAsync(new HostOutputLost(lost.From, lost.To)).ConfigureAwait(false))
                        {
                            return;
                        }

                        cursor = lost.To;
                    }

                    foreach (var piece in read.Pieces)
                    {
                        if (!await SendAsync(new HostOutput(piece.Offset, piece.At, piece.Text)).ConfigureAwait(false))
                        {
                            return;
                        }

                        cursor = piece.Offset + piece.Text.Length;
                    }

                    if (read.Pieces.Count > 0 || read.Lost is not null)
                    {
                        continue;
                    }

                    if (host._output.Completed && cursor >= host._output.End)
                    {
                        await SendAsync(new HostOutputEnded(cursor)).ConfigureAwait(false);
                        return;
                    }

                    await host._output.WaitAsync(cursor, _closed.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // The connection ended.
            }
        }

        private async Task WithinAsync(Task task, TimeSpan timeout)
        {
            try
            {
                await task.WaitAsync(timeout, host.Clock).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Released anyway: the host ends right after, and the job (with what is left in it) with it.
            }
        }

        /// <summary>False once the connection is gone.</summary>
        public async Task<bool> SendAsync(HostFrame frame)
        {
            try
            {
                await _writeLock.WaitAsync(_closed.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return false;
            }

            try
            {
                if (_closed.IsCancellationRequested)
                {
                    return false; // ended: the pipe may already be the next agent's
                }

                await GameHostProtocol.WriteAsync(stream, frame, _closed.Token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                await _closed.CancelAsync().ConfigureAwait(false);
                return false;
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _closed.CancelAsync().ConfigureAwait(false);
            // A write still going (the game's exit, told from WatchExitAsync as the agent left) ends before the session
            // does: the host then takes the next agent on the same pipe, and the rest of this frame would reach that one,
            // which hangs up on what it did not ask for (seen on Linux, where reattaching then failed and killed the host).
            await _writeLock.WaitAsync().ConfigureAwait(false);
            await _forwarding.ConfigureAwait(false);
            await _inputs.ConfigureAwait(false);
            _closed.Dispose();
            _writeLock.Dispose();
        }
    }

    public void Dispose() => _released.Dispose();

    private Guid ServerId => serverId;

    private TimeProvider Clock => clock;

    private int Protocol => options.Protocol;

    private TimeSpan InputTimeout => options.InputTimeout;

    [LoggerMessage(Level = LogLevel.Information, Message = "Host of server {ServerId} listening on pipe {Pipe}")]
    private partial void LogListening(Guid serverId, string pipe);

    [LoggerMessage(Level = LogLevel.Error, Message = "Host of server {ServerId}: the pipe {Pipe} is taken ({Reason}); ending")]
    private partial void LogPipeTaken(Guid serverId, string pipe, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Host of server {ServerId}: no agent connected in time; ending")]
    private partial void LogNobodyCame(Guid serverId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Host of server {ServerId}: a connection broke before it was served ({Reason}); waiting for the next")]
    private partial void LogBrokenConnection(Guid serverId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Host of server {ServerId}: agent connected")]
    private partial void LogConnected(Guid serverId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Host of server {ServerId}: agent disconnected")]
    private partial void LogDisconnected(Guid serverId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Host of server {ServerId}: started process {ProcessId}")]
    private partial void LogStarted(Guid serverId, int processId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Host of server {ServerId}: the game could not start: {Code} ({Reason})")]
    private partial void LogStartFailed(Guid serverId, string code, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Host of server {ServerId}: the game could not start")]
    private partial void LogStartFailedUnexpectedly(Exception exception, Guid serverId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Host of server {ServerId}: the game exited with code {ExitCode} ({Remaining} processes left)")]
    private partial void LogExited(Guid serverId, int exitCode, int remaining);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Host of server {ServerId}: unexpected frame from the agent ({Frame})")]
    private partial void LogUnexpectedFrame(Guid serverId, string frame);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Host of server {ServerId}: a {Request} from the agent failed")]
    private partial void LogRequestFailed(Exception exception, Guid serverId, string request);

    [LoggerMessage(Level = LogLevel.Error, Message = "Host of server {ServerId}: the agent's connection failed; waiting for the next one")]
    private partial void LogSessionFailed(Exception exception, Guid serverId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Host of server {ServerId}: released; ending")]
    private partial void LogEnded(Guid serverId);
}

/// <summary>The pipes between the agent and its hosts.</summary>
public static class GameHostPipes
{
    /// <summary>
    /// Where the pipes are on Linux, whose pipes are Unix sockets (the Linux agent's <c>/run/pulsar-agent</c>, which
    /// nothing empties while the machine runs); null: .NET's own place, the temporary folder (tests, development).
    /// </summary>
    public static string? SocketDirectory { get; set; }

    /// <summary>The name .NET opens: on Linux a socket's full path in <see cref="SocketDirectory"/> when there is one.</summary>
    internal static string Address(string name) =>
        !OperatingSystem.IsWindows() && SocketDirectory is { } directory ? Path.Combine(directory, name) : name;

    /// <summary>
    /// The host's end: open only to the account the host runs as (SYSTEM for the agent's service, the developer in
    /// development), and refused when the name exists already, so nobody can serve it first.
    /// </summary>
    public static NamedPipeServerStream CreateServer(string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new NamedPipeServerStream(Address(name), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        }

        // Not PipeOptions.CurrentUserOnly: it grants the token's default owner, which for SYSTEM is the Administrators
        // group. The access goes to the account itself; the owner stays the default one, which the agent's end checks.
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.SetOwner(identity.Owner!);
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
    }

    /// <summary>
    /// The agent's end: it connects only to a pipe owned by its account's default owner (for SYSTEM, the Administrators
    /// group); <see cref="IGameHostLauncher.Serves"/> then checks that the process serving it is the host it started.
    /// </summary>
    public static NamedPipeClientStream CreateClient(string name) =>
        new(".", Address(name), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>
    /// Readies the host's end for the next connection, whatever state the last one left it in: also after a client that
    /// connected and left before the host waited for it (the agent looking at the pipe's owner, say), which .NET does not
    /// disconnect as it never saw it connect. Left so, the pipe would fail every wait and no agent could reach the host.
    /// </summary>
    internal static void Reset(NamedPipeServerStream server)
    {
        try
        {
            server.Disconnect();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            // Never connected as .NET saw it, or already disconnected: the pipe itself may still hold a client that left.
            if (OperatingSystem.IsWindows())
            {
                _ = DisconnectNamedPipe(server.SafePipeHandle);
            }
        }
        catch (NullReferenceException) when (!OperatingSystem.IsWindows())
        {
            // .NET's Unix pipe, after a client that left before the wait for it returned: there is no accepted connection
            // to close, and its Disconnect fails on that instead of saying so. Nothing to reset; uncaught, it ended the
            // host and its game (seen on the Linux CI runner).
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DisconnectNamedPipe(SafePipeHandle pipe);
}
