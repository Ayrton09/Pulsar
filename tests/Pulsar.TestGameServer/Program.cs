// A fake game server for the agent's tests and the `pulsar-test` manifest (docs/architecture/06, "Tests"). It behaves
// like the real ones where it matters to the agent: console output (stdout, stderr and the console API), commands on
// its input, a readiness line, child and grandchild processes, crashes, and refusals to stop.
//
// Arguments:
//   --ready-after <ms>        print "Test server ready" after a delay (default 0)
//   --ignore-quit             answer "quit" without exiting (exercises the stop timeout)
//   --ignore-interrupt        survive Ctrl+C
//   --exit-after <ms> <code>  exit by itself with <code> after a delay (a crash when <code> is not 0)
//   --print-args              print every argument between brackets (argv round trip)
//   --window                  Windows: a hidden top-level window (a Unity server's); closing it (WM_CLOSE) quits with 0
// Commands (one per line): quit, crash <code>, say <text>, color <text>, conout <text>, spam <count> <length>, spawn, whoami, env <name>, read <path>, unix <socket>,
//   write <path>, handle <value>, privileges, allocate <MB>, burn <seconds>, save-off, save, save-on (a world saved to
//   world.dat, like Minecraft's), lock <path> (a file held open with no sharing, like a game's world).
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;

if (args is ["--sleep"])
{
    Thread.Sleep(Timeout.Infinite);
    return 0;
}

if (args is ["--child"])
{
    // A child that starts a grandchild: killing the tree must take both.
    using var grandchild = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--sleep") { UseShellExecute = false });
    Console.WriteLine($"Test server: grandchild {grandchild?.Id}");
    Thread.Sleep(Timeout.Infinite);
    return 0;
}

var readyAfter = 0;
var ignoreQuit = false;
var ignoreInterrupt = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--ready-after":
            readyAfter = int.Parse(args[++i], CultureInfo.InvariantCulture);
            break;
        case "--ignore-quit":
            ignoreQuit = true;
            break;
        case "--ignore-interrupt":
            ignoreInterrupt = true;
            break;
        case "--exit-after":
            var delay = int.Parse(args[++i], CultureInfo.InvariantCulture);
            var code = int.Parse(args[++i], CultureInfo.InvariantCulture);
            _ = Task.Delay(delay).ContinueWith(_ =>
            {
                Console.WriteLine($"Test server: exiting by itself with {code}");
                Environment.Exit(code);
            }, TaskScheduler.Default);
            break;
        case "--window" when OperatingSystem.IsWindows():
            HiddenWindow.Start();
            break;
        case "--print-args":
            foreach (var argument in args)
            {
                Console.WriteLine($"arg[{argument}]");
            }

            break;
    }
}

var kept = new List<nint>(); // memory taken by "allocate"
var held = new List<FileStream>(); // files taken by "lock"
var saves = 0;
using var interrupted = new ManualResetEventSlim();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    if (ignoreInterrupt)
    {
        Console.WriteLine("Test server: ignoring Ctrl+C");
        return;
    }

    Console.WriteLine("Test server: interrupted");
    interrupted.Set();
    if (Console.IsInputRedirected)
    {
        // A read from a pipe does not end on Ctrl+C as a console's does.
        _ = Task.Run(() => Environment.Exit(130));
    }
};

Console.WriteLine($"Test server starting (pid {Environment.ProcessId})");
Console.Error.WriteLine("Test server: hello from stderr");
_ = Task.Delay(readyAfter).ContinueWith(_ => Console.WriteLine("Test server ready"), TaskScheduler.Default);

string? line;
while ((line = Console.ReadLine()) is not null)
{
    var command = line.Trim();
    var space = command.IndexOf(' ', StringComparison.Ordinal);
    var name = space < 0 ? command : command[..space];
    var argument = space < 0 ? "" : command[(space + 1)..];
    switch (name)
    {
        case "quit" when ignoreQuit:
            Console.WriteLine("Test server: ignoring quit");
            break;
        case "quit":
            Console.WriteLine("Test server: quitting");
            return 0;
        case "crash":
            Console.WriteLine($"Test server: crashing with {argument}");
            return int.Parse(argument, CultureInfo.InvariantCulture);
        case "say":
            Console.WriteLine($"Test server: {argument}");
            break;
        case "color":
            // Coloured through the console API, as LocalAdmin (SCP: Secret Laboratory) writes.
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.Write("Test server: ");
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine(argument);
            Console.ResetColor();
            break;
        case "conout":
            WriteToConsoleBuffer(argument);
            break;
        case "spam":
            // <count> lines of <length> characters as fast as it can, as a game engine logs while it starts.
            var spam = argument.Split(' ');
            var length = int.Parse(spam[1], CultureInfo.InvariantCulture);
            for (var n = 0; n < int.Parse(spam[0], CultureInfo.InvariantCulture); n++)
            {
                var head = $"Test server: spam {n} ";
                Console.WriteLine(head + string.Concat(Enumerable.Range(0, Math.Max(0, length - head.Length - 4)).Select(i => (char)('a' + (i % 26)))) + " end");
            }

            break;
        case "spawn":
            using (var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--child") { UseShellExecute = false }))
            {
                Console.WriteLine($"Test server: child {child?.Id}");
            }

            break;
        case "allocate":
            // Commits (and touches) the given MB of native memory, as a game engine does, and keeps it; past a memory
            // limit the allocation fails and the OutOfMemoryException, unhandled, ends the process. (Not managed
            // memory: .NET's garbage collector reads a job's limit and stays under it.)
            for (var mb = 0; mb < int.Parse(argument, CultureInfo.InvariantCulture); mb += 16)
            {
                var block = Marshal.AllocHGlobal(16 * 1024 * 1024);
                unsafe
                {
                    new Span<byte>((void*)block, 16 * 1024 * 1024).Fill(1);
                }

                kept.Add(block);
            }

            Console.WriteLine($"Test server: allocated {argument} MB");
            break;
        case "burn":
            // Every processor of the machine busy for the given seconds. (Not Environment.ProcessorCount: .NET counts
            // the share of the machine a CPU cap allowed when the process started.)
            var until = Stopwatch.StartNew();
            var seconds = double.Parse(argument, CultureInfo.InvariantCulture);
            var processors = int.Parse(Environment.GetEnvironmentVariable("NUMBER_OF_PROCESSORS") ?? "1", CultureInfo.InvariantCulture);
            var burners = Enumerable.Range(0, processors).Select(_ => new Thread(() =>
            {
                while (until.Elapsed.TotalSeconds < seconds)
                {
                    Thread.SpinWait(1000);
                }
            })).ToList();
            burners.ForEach(t => t.Start());
            burners.ForEach(t => t.Join());
            Console.WriteLine("Test server: burned");
            break;
        case "save-off":
            Console.WriteLine("Test server: autosave off");
            break;
        case "save":
            Try(() =>
            {
                File.WriteAllText("world.dat", $"save {++saves}"); // in its working directory (the pulsar-test manifest's data)
                Console.WriteLine($"Test server: saved ({saves})");
            });
            break;
        case "save-on":
            Console.WriteLine("Test server: autosave on");
            break;
        case "lock":
            Try(() =>
            {
                var file = new FileStream(argument, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                file.Write("held by the game"u8);
                file.Flush(flushToDisk: true);
                held.Add(file);
                Console.WriteLine($"Test server: locked {argument}");
            });
            break;
        case "cursor":
            // .NET asks the terminal where its cursor is (ESC [ 6 n), as Barotrauma's console does before reading a line.
            var (left, top) = Console.GetCursorPosition();
            Console.WriteLine($"Test server: cursor {left.ToString(CultureInfo.InvariantCulture)},{top.ToString(CultureInfo.InvariantCulture)}");
            break;
        case "whoami":
            Console.WriteLine($"Test server: user={(OperatingSystem.IsWindows() ? WindowsIdentity.GetCurrent().Name : Environment.UserName)}");
            break;
        case "env":
            Console.WriteLine($"Test server: {argument}={Environment.GetEnvironmentVariable(argument)}");
            break;
        case "read":
            Try(() => Console.WriteLine($"Test server: read OK {File.ReadAllText(argument).Trim()}"));
            break;
        case "realpath":
            // What Java's toRealPath does on Windows (Minecraft calls it on its folder): each folder of the path is looked up
            // by name in the one above (FindFirstFile), so every parent must let this account list it. "realpath <path>"
            // walks up to the drive; "realpath <path>|<folder>" only as far as that folder (a test's servers root, whose own
            // parents may be a temporary folder only SYSTEM lists).
            Try(() =>
            {
                var parts = argument.Split('|');
                var full = Path.GetFullPath(parts[0]);
                var top = parts.Length > 1 ? Path.GetFullPath(parts[1]) : null;
                for (var current = full; Path.GetDirectoryName(current) is { } parent; current = parent)
                {
                    if (top is not null && current.Equals(top, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    if (!new DirectoryInfo(parent).EnumerateFileSystemInfos(Path.GetFileName(current)).Any())
                    {
                        throw new IOException($"{current} was not found in {parent}");
                    }
                }

                Console.WriteLine("Test server: realpath OK");
            });
            break;
        case "list":
            Try(() => Console.WriteLine($"Test server: list OK {Directory.EnumerateFileSystemEntries(argument).Count()}"));
            break;
        case "unix":
            // Connects to a Unix socket (an X display's): a game that opens its display does this first.
            try
            {
                using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream,
                    System.Net.Sockets.ProtocolType.Unspecified);
                socket.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint(argument));
                Console.WriteLine("Test server: unix OK");
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                Console.WriteLine($"Test server: unix FAILED {ex.SocketErrorCode}");
            }

            break;
        case "write":
            Try(() =>
            {
                File.WriteAllText(argument, "written by the test server");
                Console.WriteLine("Test server: write OK");
            });
            break;
        case "handle":
            // A handle value that was valid in the agent is only valid here if it was inherited.
            var valid = OperatingSystem.IsWindows() && Native.GetHandleInformation(nint.Parse(argument, CultureInfo.InvariantCulture), out _);
            Console.WriteLine($"Test server: handle {argument} {(valid ? "valid" : "invalid")}");
            break;
        case "privileges":
            using (var whoami = Process.Start(new ProcessStartInfo("whoami.exe", "/priv /fo csv /nh") { UseShellExecute = false, RedirectStandardOutput = true }))
            {
                var names = whoami!.StandardOutput.ReadToEnd()
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(row => row.Split(',')[0].Trim('"'));
                whoami.WaitForExit();
                Console.WriteLine($"Test server: privileges={string.Join(';', names)}");
            }

            break;
        default:
            Console.WriteLine($"Test server: unknown command '{command}'");
            break;
    }
}

// Ctrl+C also ends the pending read; the handler runs on another thread and may not have run yet.
if (interrupted.Wait(TimeSpan.FromMilliseconds(500)))
{
    return 130;
}

Console.WriteLine("Test server: input closed");
return 0;

static void WriteToConsoleBuffer(string text)
{
    try
    {
        // Straight to the console buffer, bypassing redirected handles, as srcds and many games do.
        using var conout = new FileStream("CONOUT$", FileMode.Open, FileAccess.Write);
        using var writer = new StreamWriter(conout) { AutoFlush = true };
        writer.WriteLine($"Test server (console): {text}");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine($"Test server: no console ({ex.GetType().Name})");
    }
}

static void Try(Action action)
{
    try
    {
        action();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine($"Test server: DENIED {ex.GetType().Name}");
    }
}

/// <summary>A hidden top-level window with its own message loop: WM_CLOSE ends the server, as it ends a Unity server.</summary>
internal static unsafe class HiddenWindow
{
    private const uint WmClose = 0x0010;

    public static void Start()
    {
        using var created = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            var name = "PulsarTestServerWindow";
            fixed (char* className = name)
            {
                var windowClass = new Native.WndClass
                {
                    WindowProcedure = (delegate* unmanaged<nint, uint, nint, nint, nint>)&Procedure,
                    Instance = Native.GetModuleHandleW(null),
                    ClassName = className,
                };
                _ = Native.RegisterClassW(&windowClass);
                // Never shown (no WS_VISIBLE, never ShowWindow): listed among the desktop's windows all the same.
                _ = Native.CreateWindowExW(0, className, className, 0, 0, 0, 1, 1, 0, 0, windowClass.Instance, 0);
            }

            created.Set();
            Native.Msg message;
            while (Native.GetMessageW(&message, 0, 0, 0) > 0)
            {
                _ = Native.DispatchMessageW(&message);
            }
        })
        { IsBackground = true };
        thread.Start();
        created.Wait();
        Console.WriteLine("Test server: window made");
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    private static nint Procedure(nint window, uint message, nint wParam, nint lParam)
    {
        if (message == WmClose)
        {
            Console.WriteLine("Test server: window closed");
            Console.Out.Flush();
            Environment.Exit(0);
        }

        return Native.DefWindowProcW(window, message, wParam, lParam);
    }
}

internal static unsafe partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct WndClass
    {
        public uint Style;
        public delegate* unmanaged<nint, uint, nint, nint, nint> WindowProcedure;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public char* MenuName;
        public char* ClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Msg
    {
        public nint Window;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint GetModuleHandleW(string? name);

    [LibraryImport("user32.dll")]
    public static partial ushort RegisterClassW(WndClass* windowClass);

    [LibraryImport("user32.dll")]
    public static partial nint CreateWindowExW(uint exStyle, char* className, char* windowName, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint parameter);

    [LibraryImport("user32.dll")]
    public static partial int GetMessageW(Msg* message, nint window, uint min, uint max);

    [LibraryImport("user32.dll")]
    public static partial nint DispatchMessageW(Msg* message);

    [LibraryImport("user32.dll")]
    public static partial nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetHandleInformation(nint handle, out uint flags);
}
