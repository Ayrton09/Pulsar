using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Channels;
using Pulsar.Agent.Core.Processes;

namespace Pulsar.Agent.Linux;

/// <summary>
/// A running game on Linux: its process (which leads the session and process group of its whole tree, see
/// <see cref="GameExec"/>), its pipes and, when the node has them, its cgroup: its usage, caps and tree are read and
/// killed there; without one, through the session's processes.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxGameProcess : IGameProcess
{
    // Bounded: a consumer that stops reading eventually blocks the game's writes instead of growing memory.
    private const int OutputCapacity = 1024;
    private static readonly TimeSpan s_closeTimeout = TimeSpan.FromSeconds(5);
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Process _process;
    private readonly GameCgroup? _cgroup;
    private readonly Stream _input;
    private readonly TimeProvider _clock;
    private readonly Channel<ConsoleChunk> _output = Channel.CreateBounded<ConsoleChunk>(
        new BoundedChannelOptions(OutputCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly TaskCompletionSource _readersDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _inputLock = new(1, 1);
    private readonly Task<int> _exited;
    private readonly string? _environmentFile;
    private readonly PseudoTerminal? _terminal;
    private readonly LinuxVirtualDisplay? _display;
    private int _readersRunning;
    private int _disposed;

    /// <param name="terminal">
    /// The game's pseudo terminal (its console is 'pty'): its input goes there and its output comes from there, and from
    /// its pipes what <c>game-exec</c> said before the game had its terminal.
    /// </param>
    /// <param name="display">The game's virtual display (<see cref="LinuxVirtualDisplay"/>), ended once the game ends.</param>
    internal LinuxGameProcess(Process process, GameCgroup? cgroup, TimeProvider clock, string? environmentFile = null, PseudoTerminal? terminal = null,
        bool answersCursorQueries = false, LinuxVirtualDisplay? display = null)
    {
        _display = display;
        _environmentFile = environmentFile;
        _terminal = terminal;
        _process = process;
        _cgroup = cgroup;
        _clock = clock;
        ProcessId = process.Id;
        StartedAt = clock.GetUtcNow();
        _input = terminal?.OpenWriter() ?? process.StandardInput.BaseStream;
        StartReader(process.StandardOutput.BaseStream, "out");
        StartReader(process.StandardError.BaseStream, "err");
        if (terminal is not null)
        {
            StartReader(terminal.OpenReader(), "tty", answersCursorQueries);
        }

        _exited = WaitForExitAsync();
    }

    public int ProcessId { get; }

    public DateTimeOffset StartedAt { get; }

    public Task<int> Exited => _exited;

    public ChannelReader<ConsoleChunk> Output => _output.Reader;

    /// <summary>Ctrl+C is SIGINT to the game's process group, as a terminal sends it.</summary>
    public bool SupportsInterrupt => true;

    public ValueTask WriteInputAsync(string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new ValueTask(WriteAsync(s_utf8.GetBytes(text), cancellationToken));
    }

    public ValueTask SendInterruptAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
        if (_exited.IsCompleted)
        {
            throw new InvalidOperationException("The process has exited.");
        }

        // The group the game leads (its main process is running, so the group's id is still its own).
        _ = Libc.kill(-ProcessId, Libc.SigInt);
        return ValueTask.CompletedTask;
    }

    public int CountProcesses()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return 0;
        }

        return _cgroup is { } cgroup ? cgroup.Processes().Count : ProcFs.InSession(ProcessId).Count;
    }

    public ProcessUsage SampleUsage()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return new ProcessUsage(TimeSpan.Zero, 0, 0);
        }

        if (_cgroup is { } cgroup)
        {
            return cgroup.Usage();
        }

        // Without a cgroup: the session's live processes, and what the main one's ended children used.
        long ticks = 0, pages = 0;
        var members = ProcFs.InSession(ProcessId);
        foreach (var (pid, stat) in members)
        {
            ticks += stat.UserTicks + stat.SystemTicks + (pid == ProcessId ? stat.ChildrenUserTicks + stat.ChildrenSystemTicks : 0);
            pages += stat.ResidentPages;
        }

        var memory = pages * ProcFs.PageSize;
        return new ProcessUsage(TimeSpan.FromSeconds((double)ticks / ProcFs.TicksPerSecond), memory, members.Count, memory);
    }

    public void TerminateTree(int exitCode)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            KillTree();
        }
    }

    private void KillTree()
    {
        // In its own session (and in the cgroup, when there is one): never left behind.
        _display?.Kill();
        if (_cgroup is { } cgroup)
        {
            // Its cgroup holds the whole tree, and nothing else: it is killed whole. The main process too while it runs:
            // until game-exec joins the cgroup (its runtime starting) it is not in it yet.
            cgroup.Kill();
            if (!_exited.IsCompleted)
            {
                _ = Libc.kill(ProcessId, Libc.SigKill);
            }

            return;
        }

        // Without one (a development agent): the group, then each process of the session (one that made a group of its
        // own), then the main one (before it made its group). Only while the main process runs: once it is gone (and
        // reaped) its ids may be another process's, and what it left of its tree is left (no cgroup to tell it apart).
        if (_exited.IsCompleted)
        {
            return;
        }

        _ = Libc.kill(-ProcessId, Libc.SigKill);
        foreach (var (pid, _) in ProcFs.InSession(ProcessId))
        {
            _ = Libc.kill(pid, Libc.SigKill);
        }

        _ = Libc.kill(ProcessId, Libc.SigKill);
    }

    public void ApplyLimits(ProcessLimits? limits)
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        if (_cgroup is not { } cgroup)
        {
            if (limits is not null)
            {
                throw new GameProcessException("process.limits_failed", "This node cannot cap a server's CPU or memory: it has no cgroups for its games.");
            }

            return;
        }

        try
        {
            cgroup.ApplyLimits(limits);
        }
        catch (IOException ex)
        {
            throw new GameProcessException("process.limits_failed", $"The server's limits could not be applied: {ex.Message}", ex);
        }
    }

    public bool ReachedMemoryLimit => _cgroup?.ReachedMemoryLimit ?? false;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        // Nothing outlives the object that represents it.
        KillTree();
        try
        {
            await _exited.WaitAsync(s_closeTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }

        if (await _inputLock.WaitAsync(s_closeTimeout).ConfigureAwait(false))
        {
            _inputLock.Release();
        }

        try
        {
            _input.Dispose();
        }
        catch (IOException)
        {
            // The game was gone with data unread.
        }

        if (await Task.WhenAny(_readersDone.Task, Task.Delay(s_closeTimeout)).ConfigureAwait(false) != _readersDone.Task)
        {
            _output.Writer.TryComplete();
        }

        DeleteEnvironmentFile();
        if (_display is not null)
        {
            await _display.DisposeAsync().ConfigureAwait(false);
        }

        _terminal?.Dispose();
        _cgroup?.Dispose();
        _process.Dispose();
    }

    private async Task<int> WaitForExitAsync()
    {
        await _process.WaitForExitAsync().ConfigureAwait(false);
        // game-exec deletes the game's environment as it reads it; one that ended before (or was killed) leaves it.
        DeleteEnvironmentFile();
        // Reading the terminal ends once nothing of the game holds its slave any more (EIO), this side's copy included.
        _terminal?.CloseSlave();
        if (_display is not null)
        {
            // Ended before the exit is told: nothing of the game's start outlives it (its cgroup would look still busy).
            await _display.StopAsync().ConfigureAwait(false);
        }

        return _process.ExitCode;
    }

    private void DeleteEnvironmentFile()
    {
        if (_environmentFile is null)
        {
            return;
        }

        try
        {
            File.Delete(_environmentFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Gone already, or the temporary folder is unreachable: nothing more to do for it.
        }
    }

    private async Task WriteAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        ThrowIfExited();
        await _inputLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfExited();
            await _input.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await _input.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new InvalidOperationException("The process no longer reads its input.", ex);
        }
        finally
        {
            _inputLock.Release();
        }
    }

    private void ThrowIfExited()
    {
        if (Volatile.Read(ref _disposed) == 1 || _exited.IsCompleted)
        {
            throw new InvalidOperationException("The process has exited.");
        }
    }

    private void StartReader(Stream stream, string name, bool answersCursorQueries = false)
    {
        Interlocked.Increment(ref _readersRunning);
        new Thread(() => Read(stream, answersCursorQueries)) { IsBackground = true, Name = $"pulsar-output-{ProcessId}-{name}" }.Start();
    }

    /// <summary>A terminal's question where its cursor is (<c>ESC [ 6 n</c>, "device status report").</summary>
    private static readonly byte[] s_cursorQuery = "\u001b[6n"u8.ToArray();

    /// <summary>
    /// The answer a terminal gives (<c>ESC [ row ; column R</c>): the last row of <see cref="PseudoTerminal"/>'s size, the
    /// first column, where a console that writes line after line is.
    /// </summary>
    private static readonly byte[] s_cursorAnswer = "\u001b[50;1R"u8.ToArray();

    /// <summary>
    /// How many cursor queries the bytes hold, the end of the previous read (<paramref name="carry"/>, its last bytes that
    /// could start one) counted with them: a query split across two reads is counted once.
    /// </summary>
    /// <summary>Whether the bytes end with a cursor query (its last bytes, at least: the rest may be in the read before).</summary>
    internal static bool EndsWithCursorQuery(ReadOnlySpan<byte> bytes) =>
        bytes.EndsWith(s_cursorQuery) || (bytes.Length < s_cursorQuery.Length && s_cursorQuery.AsSpan().EndsWith(bytes));

    internal static int CursorQueries(ReadOnlySpan<byte> bytes, ref int carry)
    {
        var count = 0;
        var matched = carry;
        foreach (var b in bytes)
        {
            matched = b == s_cursorQuery[matched] ? matched + 1 : b == s_cursorQuery[0] ? 1 : 0;
            if (matched == s_cursorQuery.Length)
            {
                count++;
                matched = 0;
            }
        }

        carry = matched;
        return count;
    }

    /// <summary>
    /// Answers a game's cursor query as a terminal would. A .NET console line editor (Barotrauma's server) asks where the
    /// cursor is before it reads a line, and without an answer reads garbage into it: commands typed in the panel never
    /// run. The answer goes to the game's input like typed text, which a game takes as the terminal's.
    /// </summary>
    private async Task AnswerCursorQueryAsync()
    {
        // One answer at a time, and never for long: a game that floods its output with queries gets one answer per
        // question it waits on, never a queue the agent pays for, nor one that keeps the panel's commands from its input.
        if (Interlocked.CompareExchange(ref _answering, 1, 0) != 0)
        {
            return;
        }

        try
        {
            using var deadline = new CancellationTokenSource(s_answerTimeout);
            await WriteAsync(s_cursorAnswer, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
        {
            // The game exited meanwhile, or does not read its input: no answer.
        }
        finally
        {
            Volatile.Write(ref _answering, 0);
        }
    }

    private static readonly TimeSpan s_answerTimeout = TimeSpan.FromSeconds(1);

    private int _answering;

    private void Read(Stream stream, bool answersCursorQueries)
    {
        var decoder = s_utf8.GetDecoder();
        var bytes = new byte[16 * 1024];
        var chars = new char[s_utf8.GetMaxCharCount(bytes.Length)];
        var carry = 0;
        try
        {
            int read;
            while ((read = stream.Read(bytes)) > 0)
            {
                // Only a question that ends what the game wrote: a game waiting for the answer has gone quiet, while one
                // inside other text (a player's chat line printed raw) is not asked of the terminal at all.
                if (answersCursorQueries && CursorQueries(bytes.AsSpan(0, read), ref carry) > 0 && EndsWithCursorQuery(bytes.AsSpan(0, read)))
                {
                    _ = AnswerCursorQueryAsync();
                }

                // Stateful: a UTF-8 sequence split across two reads is decoded once both halves arrived.
                var count = decoder.GetChars(bytes, 0, read, chars, 0, flush: false);
                if (count > 0 && !Publish(new string(chars, 0, count)))
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The pipe closed.
        }
        finally
        {
            stream.Dispose();
            if (Interlocked.Decrement(ref _readersRunning) == 0)
            {
                _output.Writer.TryComplete();
                _readersDone.TrySetResult();
            }
        }
    }

    /// <summary>False when the output was completed meanwhile (disposed with nobody reading).</summary>
    private bool Publish(string text)
    {
        try
        {
            _output.Writer.WriteAsync(new ConsoleChunk(_clock.GetUtcNow(), text)).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch (ChannelClosedException)
        {
            return false;
        }
    }
}
