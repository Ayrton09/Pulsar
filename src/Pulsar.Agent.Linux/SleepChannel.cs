using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Pulsar.Agent.Linux;

/// <summary>
/// How <c>PulsarAgent sleep</c> and <c>PulsarAgent wake</c>, run by <see cref="SystemdUnits.SleepUnit"/>, tell the running
/// agent that the machine goes to sleep or woke up (docs/architecture/06, "Linux"): a Unix socket in the agent's runtime
/// directory, which only root can open, and the agent answers only root (the peer's credentials, from the kernel). One
/// word per connection, <c>sleep</c> or <c>wake</c>, answered with <c>done</c> once handled.
/// </summary>
[SupportedOSPlatform("linux")]
public static partial class SleepChannel
{
    public const string Sleep = "sleep";
    public const string Wake = "wake";
    private const string Done = "done";
    private const int MaxRequest = 16;
    private const int SolSocket = 1;
    private const int SoPeerCred = 17;

    /// <summary>The socket, beside the hosts' pipes.</summary>
    public static string DefaultPath => Path.Combine(LinuxGameHostLauncher.RuntimeDirectory, "sleep.sock");

    /// <summary>
    /// Asks the agent listening on <paramref name="path"/> and waits for its answer. Returns false when no agent listens
    /// (it is not running: nothing to stop) or it did not answer in time; the machine sleeps either way.
    /// </summary>
    public static async Task<bool> AskAsync(string path, string request, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var cancel = new CancellationTokenSource(timeout);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancel.Token);
            await socket.SendAsync(Encoding.ASCII.GetBytes(request + "\n"), SocketFlags.None, cancel.Token);
            return await ReadWordAsync(socket, cancel.Token) == Done;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Listens on <paramref name="path"/> until cancelled: <paramref name="sleeping"/> runs for <c>sleep</c> (answered once
    /// it completes), <paramref name="woke"/> for <c>wake</c>. One request at a time, as systemd sends them.
    /// </summary>
    public static Task ListenAsync(string path, Func<Task> sleeping, Action woke, ILogger logger, CancellationToken cancellationToken) =>
        ListenAsync(path, sleeping, woke, logger, allowedUser: 0, cancellationToken);

    /// <summary>As the agent listens, answering <paramref name="allowedUser"/> rather than root (tests).</summary>
    internal static async Task ListenAsync(string path, Func<Task> sleeping, Action woke, ILogger logger, uint allowedUser,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sleeping);
        ArgumentNullException.ThrowIfNull(woke);
        ArgumentNullException.ThrowIfNull(logger);
        // Nothing here may stop the agent: without its socket the games are only left frozen with the machine, as before.
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            // A socket file left by an agent that died: a new one takes its place (the folder is root's alone).
            File.Delete(path);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(4);
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            LogNotListening(logger, path, ex.Message);
            return;
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await listener.AcceptAsync(cancellationToken);
                }
                catch (SocketException ex)
                {
                    // Out of descriptors, a connection that went away: the next one may do.
                    LogFailed(logger, ex.Message);
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                    continue;
                }

                using (client)
                {
                    await HandleAsync(client, sleeping, woke, logger, allowedUser, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task HandleAsync(Socket client, Func<Task> sleeping, Action woke, ILogger logger, uint allowedUser,
        CancellationToken cancellationToken)
    {
        try
        {
            if (PeerUser(client) != allowedUser)
            {
                LogRefused(logger);
                return;
            }

            using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            read.CancelAfter(TimeSpan.FromSeconds(5));
            switch (await ReadWordAsync(client, read.Token))
            {
                case Sleep:
                    await sleeping();
                    break;
                case Wake:
                    woke();
                    break;
                default:
                    LogUnknown(logger);
                    return;
            }

            await client.SendAsync(Encoding.ASCII.GetBytes(Done + "\n"), SocketFlags.None, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Whatever went wrong with this request, the next one is still listened for.
            LogFailed(logger, ex.Message);
        }
    }

    /// <summary>The user the kernel says holds the other end (SO_PEERCRED: pid, uid, gid), null if it cannot tell.</summary>
    internal static uint? PeerUser(Socket socket)
    {
        Span<byte> credentials = stackalloc byte[12];
        return socket.GetRawSocketOption(SolSocket, SoPeerCred, credentials) == credentials.Length
            ? MemoryMarshal.Read<uint>(credentials[4..8])
            : null;
    }

    /// <summary>One word, up to its line's end; anything longer than a request is refused (null).</summary>
    private static async Task<string?> ReadWordAsync(Socket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequest + 1];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(length), SocketFlags.None, cancellationToken);
            if (read == 0)
            {
                return null;
            }

            length += read;
            if (Array.IndexOf(buffer, (byte)'\n', 0, length) is var end and >= 0)
            {
                return Encoding.ASCII.GetString(buffer, 0, end);
            }
        }

        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A process that is not root's connected to the agent's sleep socket: refused")]
    private static partial void LogRefused(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The agent's sleep socket was sent something it does not know: ignored")]
    private static partial void LogUnknown(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The agent cannot listen on {Path}, so its game servers will not stop before the machine sleeps: {Reason}")]
    private static partial void LogNotListening(ILogger logger, string path, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A request on the agent's sleep socket failed: {Reason}")]
    private static partial void LogFailed(ILogger logger, string reason);
}
