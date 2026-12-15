using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Pulsar.Agent.Core.Processes;

namespace Pulsar.Agent.Linux;

/// <summary>
/// A virtual display (Xvfb) for one start of a game that needs one (<c>runtime.linux-x64.virtualDisplay</c>, Pulsar 1.2.0:
/// Core Keeper makes its worlds on the GPU). Started through <c>game-exec</c> as the server's user, in the game's cgroup,
/// before the game. It listens only on its socket in <c>/tmp/.X11-unix</c> (no TCP, no abstract socket) and lets in only
/// clients with its cookie (<c>-auth</c>: 16 random bytes for each start, in a file only the server's user reads). X's
/// libraries try the display's abstract name before the file socket, and every process of the machine reaches abstract
/// names: the host takes that name first and holds it, never listening, for the game's life, so nobody else can take it to
/// catch the game's connection, or fill the display's client slots through it (a connection there is refused, and the game
/// goes on to the file socket). The host's <c>/tmp</c> is its own (<c>PrivateTmp</c>), so no other server's user reaches
/// that file socket. It ends with the game.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxVirtualDisplay : IAsyncDisposable
{
    /// <summary>Where the packages put Xvfb.</summary>
    internal static readonly IReadOnlyList<string> Candidates = ["/usr/bin/Xvfb"];

    /// <summary>The highest display number: numbers are tried from a random one, each while its abstract name is free.</summary>
    internal const int MaxDisplay = 32767;

    /// <summary>
    /// Xvfb's own arguments: display <paramref name="number"/> (it says the number again once it is ready), one screen of one
    /// pixel (nothing is ever shown), its file socket alone, only clients with the cookie of <paramref name="xauthority"/>.
    /// </summary>
    internal static IReadOnlyList<string> Arguments(int number, string xauthority) =>
        [string.Create(CultureInfo.InvariantCulture, $":{number}"), "-displayfd", "1", "-screen", "0", "1x1x24", "-nolisten", "tcp", "-nolisten", "local",
            "-nocursor", "-auth", xauthority];

    /// <summary>
    /// Takes the abstract name of display <paramref name="number"/> (bound, never listening: a connection to it is refused);
    /// null when another process holds it.
    /// </summary>
    internal static Socket? HoldAbstractName(int number)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Bind(new UnixDomainSocketEndPoint(string.Create(CultureInfo.InvariantCulture, $"\0/tmp/.X11-unix/X{number}")));
            return socket;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            socket.Dispose();
            return null;
        }
    }

    /// <summary>The cookie's file, in the server's temporary folder.</summary>
    internal static string XAuthorityOf(string temporaryFolder) => Path.Combine(temporaryFolder, "Xauthority");

    private static readonly TimeSpan s_startWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan s_stopWait = TimeSpan.FromSeconds(3);

    private readonly Process _process;
    private readonly Task _drained;
    private int _stopped;

    private Socket? _name;

    private LinuxVirtualDisplay(Process process, int number, Task drained, string xauthority)
    {
        _process = process;
        Number = number;
        _drained = drained;
        XAuthority = xauthority;
    }

    /// <summary>The display's number: the game's <c>DISPLAY</c> is <c>:Number</c>.</summary>
    public int Number { get; }

    /// <summary>The cookie's file: the game's <c>XAUTHORITY</c>.</summary>
    public string XAuthority { get; }

    public int ProcessId => _process.Id;

    /// <summary>Xvfb's program, or null when it is not installed.</summary>
    public static string? Find() => SystemPrograms.Find(Candidates);

    /// <summary>
    /// Starts Xvfb for display <paramref name="number"/>, whose abstract name <paramref name="name"/> holds (and goes with
    /// the display), with <paramref name="start"/> (the agent's program running <c>game-exec</c>, its standard output
    /// redirected), and waits for it to be ready.
    /// </summary>
    internal static LinuxVirtualDisplay Start(ProcessStartInfo start, string xauthority, int number, Socket name)
    {
        var display = Start(start, xauthority);
        if (display.Number != number)
        {
            display.Kill();
            display.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw new GameProcessException("process.display_failed", $"The virtual display (Xvfb) took display {display.Number}, not {number}.");
        }

        display._name = name;
        return display;
    }

    private static LinuxVirtualDisplay Start(ProcessStartInfo start, string xauthority)
    {
        ArgumentNullException.ThrowIfNull(start);
        var process = Process.Start(start) ?? throw new GameProcessException("process.display_failed", "The virtual display could not be started.");
        try
        {
            var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
            // What it says goes nowhere (a few lines kept for a failure): left unread, it would block once a pipe fills.
            var errorsRead = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    errors.Enqueue(line);
                    while (errors.Count > 8 && errors.TryDequeue(out _))
                    {
                    }
                }
            });
            // Its number alone: a line longer than that is not Xvfb's.
            var first = ReadNumberLineAsync(process.StandardOutput);
            if (!first.Wait(s_startWait) || first.Result is not { } line
                || !int.TryParse(line.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number > 65535)
            {
                Kill(process);
                errorsRead.Wait(s_stopWait);
                var said = string.Join(" ", errors).Trim();
                throw new GameProcessException("process.display_failed",
                    $"The virtual display (Xvfb) did not start: {(said.Length > 0 ? said : "it said nothing.")}");
            }

            var outputRead = process.StandardOutput.ReadToEndAsync();
            return new LinuxVirtualDisplay(process, number, Task.WhenAll(errorsRead, outputRead), xauthority);
        }
        catch
        {
            Kill(process);
            process.Dispose();
            throw;
        }
    }

    private static async Task<string?> ReadNumberLineAsync(StreamReader output)
    {
        var line = new System.Text.StringBuilder();
        var buffer = new char[1];
        while (line.Length <= 8 && await output.ReadAsync(buffer).ConfigureAwait(false) == 1)
        {
            if (buffer[0] == '\n')
            {
                return line.ToString();
            }

            line.Append(buffer[0]);
        }

        return null;
    }

    /// <summary>Ends it (once the game ended): asked first, so it removes its socket and lock, then killed.</summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1)
        {
            return;
        }

        try
        {
            if (!_process.HasExited)
            {
                _ = Libc.kill(_process.Id, Libc.SigTerm);
                await _process.WaitForExitAsync().WaitAsync(s_stopWait).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            Kill(_process);
        }
    }

    /// <summary>Kills it now (the game's tree is killed).</summary>
    public void Kill()
    {
        Interlocked.Exchange(ref _stopped, 1);
        Kill(_process);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _name?.Dispose();
        await Task.WhenAny(_drained, Task.Delay(s_stopWait)).ConfigureAwait(false);
        _process.Dispose();
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                // Its id is still its own: the process object has not reaped it.
                _ = Libc.kill(process.Id, Libc.SigKill);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Never started, or gone.
        }
    }
}
