using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Pulsar.Agent.Linux;

/// <summary>
/// <c>PulsarAgent game-exec</c>: the last step of a game's start on Linux, run by the agent (or the game's host) as root
/// with the game's environment and pipes. In this one process, before any of the game's code runs, it leads a process
/// group of its own (the game's tree, which stopping kills), joins the game's cgroup when there is one (its limits and
/// usage), becomes the server's user (its groups, then its group, then its user, and checks it cannot go back), takes
/// <c>no_new_privs</c> (nothing it runs gains privileges through setuid or file capabilities), checks the executable is an
/// ELF program and replaces itself with it. Not meant to be run by hand: the help does not list it.
/// </summary>
[SupportedOSPlatform("linux")]
public static partial class GameExec
{
    public const string Command = "game-exec";

    /// <summary>Where X keeps its sockets (<c>/tmp/.X11-unix/X0</c> for display 0): the only path <c>--x11-folder</c> takes.</summary>
    public const string X11Folder = "/tmp/.X11-unix";

    /// <summary>The variable of the environment file that brings a virtual display's cookie (hexadecimal) for <c>--xauthority</c>.</summary>
    public const string XCookieVariable = "PULSAR_X_COOKIE";

    /// <summary>Exit codes as a shell has them: the program could not be run (126), or was not found (127).</summary>
    public const int CannotRun = 126;
    public const int NotFound = 127;

    private const int PrSetNoNewPrivs = 38;
    private const int SigPipe = 13;
    private const int SigSetMask = 2;

    /// <summary>
    /// The arguments the agent passes:
    /// <c>game-exec --uid U --gid G --env-file FILE [--cgroup DIR] [--tty /dev/pts/N] [--mkdir DIR]... [--wine-prefix DIR] [--x11-folder /tmp/.X11-unix] [--xauthority FILE] --cwd DIR -- EXECUTABLE [ARG...]</c>.
    /// </summary>
    /// <param name="environmentFile">The game's environment (<see cref="WriteEnvironment"/>): never this process's own.</param>
    /// <param name="directories">Folders of the server made (when missing) as its user, before the game starts: its temporary folder, say.</param>
    /// <param name="terminal">A pseudo terminal's slave (<see cref="PseudoTerminal"/>): the game's controlling terminal and standard streams.</param>
    /// <param name="winePrefix">
    /// A game run with Wine: its prefix, made as the server's user when it has no registry yet, with the one a new prefix
    /// starts with (<see cref="LinuxWine.UserRegistry"/>).
    /// </param>
    /// <param name="x11Folder">
    /// A virtual display (<see cref="LinuxVirtualDisplay"/>): the folder of X's sockets in <c>/tmp</c>, made by root (as X
    /// expects it) when missing, before Xvfb starts as the server's user.
    /// </param>
    /// <param name="xauthority">
    /// A virtual display's: the file of its cookie, written as the server's user (0600) before the program starts, with the
    /// cookie the environment file brings (<see cref="XCookieVariable"/>, never passed on to the program).
    /// </param>
    public static IReadOnlyList<string> Arguments(uint uid, uint gid, string environmentFile, string? cgroup, string workingDirectory, string executable,
        IEnumerable<string> arguments, IEnumerable<string>? directories = null, string? terminal = null, string? winePrefix = null, bool x11Folder = false,
        string? xauthority = null)
    {
        List<string> list =
            [Command, "--uid", uid.ToString(CultureInfo.InvariantCulture), "--gid", gid.ToString(CultureInfo.InvariantCulture), "--env-file", environmentFile];
        if (cgroup is not null)
        {
            list.AddRange(["--cgroup", cgroup]);
        }

        if (terminal is not null)
        {
            list.AddRange(["--tty", terminal]);
        }

        foreach (var directory in directories ?? [])
        {
            list.AddRange(["--mkdir", directory]);
        }

        if (winePrefix is not null)
        {
            list.AddRange(["--wine-prefix", winePrefix]);
        }

        if (x11Folder)
        {
            list.AddRange(["--x11-folder", X11Folder]);
        }

        if (xauthority is not null)
        {
            list.AddRange(["--xauthority", xauthority]);
        }

        list.AddRange(["--cwd", workingDirectory, "--", executable]);
        list.AddRange(arguments);
        return list;
    }

    /// <summary>
    /// Writes the game's environment where only this user (root, for the service) can read it, for <c>--env-file</c>:
    /// <c>game-exec</c> runs as root before it becomes the server's user, and a variable the server controls (its
    /// <c>DOTNET_ROOT</c>, its temporary folder) must never reach root's own runtime. Its values (passwords among them) are
    /// never on a command line, which every user can read. The file goes as it is read.
    /// </summary>
    public static string WriteEnvironment(IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var path = Path.Combine(Path.GetTempPath(), $"pulsar-game-environment-{Guid.NewGuid():N}");
        using var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        foreach (var (name, value) in environment)
        {
            if (name.Contains('\0', StringComparison.Ordinal) || value.Contains('\0', StringComparison.Ordinal))
            {
                throw new IOException("An environment variable holds a NUL character.");
            }

            file.Write(System.Text.Encoding.UTF8.GetBytes($"{name}={value}\0"));
        }

        return path;
    }

    /// <summary>Reads (and deletes) an environment file: one this user wrote, that nobody else could read or replace.</summary>
    internal static IReadOnlyList<string> ReadEnvironment(string path)
    {
        try
        {
            if (Libc.Lstat(path) is not { IsRegularFile: true } stat || stat.Uid != Libc.geteuid() || (stat.Permissions & 0x3F) != 0)
            {
                throw new IOException($"{path} is not the agent's own environment file.");
            }

            var text = File.ReadAllText(path, System.Text.Encoding.UTF8);
            return [.. text.Split('\0', StringSplitOptions.RemoveEmptyEntries)];
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Runs the command; returns only when the game could not be started (its exit code), writing why to standard error.</summary>
    public static int Run(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!TryParse(args, out var request, out var usage))
        {
            Console.Error.WriteLine($"PulsarAgent {Command}: {usage}");
            return CannotRun;
        }

        // What saying a failure needs is loaded while the process is still root's: the server's user may not read the
        // agent's folder (a development agent's), and the runtime would fail loading it later.
        var errors = Console.Error;
        errors.Flush();
        _ = Describe(2);
        _ = CheckProgram("/");

        IReadOnlyList<string> environment;
        try
        {
            environment = ReadEnvironment(request.EnvironmentFile);
            // The cookie goes to its file, never to the program's environment (which its own children would read).
            var cookie = environment.FirstOrDefault(v => v.StartsWith(XCookieVariable + "=", StringComparison.Ordinal));
            environment = [.. environment.Where(v => !v.StartsWith(XCookieVariable + "=", StringComparison.Ordinal))];
            Prepare(request);
            if (request.XAuthority is { } file)
            {
                WriteXAuthority(file, Convert.FromHexString(cookie?[(XCookieVariable.Length + 1)..] ?? throw new IOException("no cookie for the display.")));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            Console.Error.WriteLine($"Pulsar could not start the game: {ex.Message}");
            return CannotRun;
        }

        // From here on the process is the server's user's: what fails is said in the game's console.
        if (CheckProgram(request.Executable) is { } refusal)
        {
            Console.Error.WriteLine($"Pulsar did not start the game: {refusal.Message}");
            return refusal.Code;
        }

        int error;
        try
        {
            error = Execute(request.Executable, [request.Executable, .. request.Arguments], environment);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Pulsar could not start the game {request.Executable}: {ex.Message}");
            return CannotRun;
        }

        Console.Error.WriteLine($"Pulsar could not start the game {request.Executable}: {Describe(error)}");
        return error == 2 ? NotFound : CannotRun;
    }

    internal sealed record Request(uint Uid, uint Gid, string? Cgroup, string WorkingDirectory, string Executable, IReadOnlyList<string> Arguments)
    {
        public IReadOnlyList<string> Directories { get; init; } = [];

        public string EnvironmentFile { get; init; } = "";

        public string? Terminal { get; init; }

        public string? WinePrefix { get; init; }

        public bool X11Folder { get; init; }

        public string? XAuthority { get; init; }
    }

    internal static bool TryParse(IReadOnlyList<string> args, out Request request, out string usage)
    {
        request = null!;
        usage = "usage: game-exec --uid U --gid G --env-file FILE [--cgroup DIR] [--tty /dev/pts/N] [--mkdir DIR]... [--wine-prefix DIR] [--x11-folder /tmp/.X11-unix] [--xauthority FILE] --cwd DIR -- EXECUTABLE [ARG...]";
        uint? uid = null, gid = null;
        string? cgroup = null, cwd = null, environmentFile = null, terminal = null, winePrefix = null, xauthority = null;
        var x11Folder = false;
        var directories = new List<string>();
        var i = args.Count > 0 && args[0] == Command ? 1 : 0;
        for (; i < args.Count && args[i] != "--"; i += 2)
        {
            if (i + 1 >= args.Count)
            {
                return false;
            }

            var value = args[i + 1];
            switch (args[i])
            {
                case "--uid" when uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var u):
                    uid = u;
                    break;
                case "--gid" when uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var g):
                    gid = g;
                    break;
                case "--cgroup" when Path.IsPathFullyQualified(value):
                    cgroup = value;
                    break;
                case "--cwd" when Path.IsPathFullyQualified(value):
                    cwd = value;
                    break;
                case "--mkdir" when Path.IsPathFullyQualified(value):
                    directories.Add(value);
                    break;
                case "--env-file" when Path.IsPathFullyQualified(value):
                    environmentFile = value;
                    break;
                case "--tty" when TerminalPattern().IsMatch(value):
                    terminal = value;
                    break;
                case "--wine-prefix" when Path.IsPathFullyQualified(value) && winePrefix is null:
                    winePrefix = value;
                    break;
                case "--x11-folder" when value == X11Folder && !x11Folder:
                    x11Folder = true;
                    break;
                case "--xauthority" when Path.IsPathFullyQualified(value) && xauthority is null:
                    xauthority = value;
                    break;
                default:
                    return false;
            }
        }

        if (uid is not { } user || gid is not { } group || cwd is null || environmentFile is null || i + 1 >= args.Count
            || !Path.IsPathFullyQualified(args[i + 1]))
        {
            return false;
        }

        // Never root: a server always has a user of its own.
        if (user == 0 || group == 0)
        {
            usage = "a game never runs as root.";
            return false;
        }

        request = new Request(user, group, cgroup, cwd, args[i + 1], [.. args.Skip(i + 2)]) { Directories = directories, EnvironmentFile = environmentFile, Terminal = terminal, WinePrefix = winePrefix, X11Folder = x11Folder, XAuthority = xauthority };
        return true;
    }

    private static void Prepare(Request request)
    {
        // A development agent (--dev, never root) runs games as its own user: there is no user to change to.
        var root = geteuid() == 0;
        if (!root && (request.Uid != getuid() || request.Gid != getgid()))
        {
            throw new IOException("only root runs a game as another user.");
        }

        // The game's tree: a group of processes the agent kills at once (setsid fails only for a group leader, which a
        // process the agent just started is not).
        _ = setsid();
        if (request.Terminal is { } terminal)
        {
            // Opened while still root (the device is root's), as the session's controlling terminal, and made the game's
            // standard streams: what fails from here on is said there.
            var descriptor = open(terminal, 2 /* O_RDWR */);
            if (descriptor < 0)
            {
                throw new IOException($"{terminal} could not be opened: {Describe(Marshal.GetLastPInvokeError())}");
            }

            Check(ioctl(descriptor, 0x540E /* TIOCSCTTY */, 0), "ioctl(TIOCSCTTY)");
            for (var stream = 0; stream <= 2; stream++)
            {
                if (dup2(descriptor, stream) < 0)
                {
                    throw new IOException($"dup2 failed: {Describe(Marshal.GetLastPInvokeError())}");
                }
            }

            if (descriptor > 2)
            {
                _ = close(descriptor);
            }
        }

        if (request.WinePrefix is not null && root)
        {
            // Still root: the folder in the shared /tmp where Wine's server keeps its socket, which another server's user
            // could otherwise make first (Wine refuses a folder its user does not own, and the game would never start).
            PrepareWineServerFolder(LinuxServerProvisioner.WineServerFolder(request.Uid), request.Uid, request.Gid);
        }

        if (request.X11Folder && root)
        {
            // Still root: X wants its sockets' folder root's (the server's user cannot make it, Xvfb would refuse).
            PrepareX11Folder();
        }

        if (request.Cgroup is { } cgroup)
        {
            // Into the game's cgroup before anything of the game runs: everything it starts is born there.
            File.WriteAllText(Path.Combine(cgroup, "cgroup.procs"), "0\n");
        }

        if (root)
        {
            Check(setgroups(0, IntPtr.Zero), "setgroups");
            Check(setresgid(request.Gid, request.Gid, request.Gid), "setresgid");
            Check(setresuid(request.Uid, request.Uid, request.Uid), "setresuid");
        }

        // Root's way back must be gone: a failed or partial change never runs the game with root's rights.
        if (getuid() != request.Uid || geteuid() != request.Uid || getgid() != request.Gid || setresuid(0, 0, 0) == 0)
        {
            throw new IOException("the server's user could not be taken for good.");
        }

        Check(prctl(PrSetNoNewPrivs, 1, 0, 0, 0), "prctl(PR_SET_NO_NEW_PRIVS)");
        // As the server's user: a link it put there leads only where it may go anyway.
        foreach (var directory in request.Directories)
        {
            Directory.CreateDirectory(directory);
        }

        if (request.WinePrefix is { } prefix)
        {
            PrepareWinePrefix(prefix);
        }

        Check(chdir(request.WorkingDirectory), $"chdir {request.WorkingDirectory}");
        // .NET ignores SIGPIPE and may block signals; the game starts with the defaults a program expects.
        _ = signal(SigPipe, IntPtr.Zero);
        var empty = new byte[128];
        unsafe
        {
            fixed (byte* set = empty)
            {
                _ = sigprocmask(SigSetMask, (IntPtr)set, IntPtr.Zero);
            }
        }
    }

    /// <summary>
    /// Run as root: <paramref name="folder"/> (<c>/tmp/.wine-UID</c>) is a folder of the user's alone (0700), never a link.
    /// Anything else there (another user's folder, a link, a file) is moved aside and deleted, never followed, and the
    /// folder is made anew with <c>mkdir</c>, which fails rather than reuse what someone put there in between.
    /// </summary>
    internal static void PrepareWineServerFolder(string folder, uint uid, uint gid)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (Libc.Lstat(folder) is { } stat)
            {
                if (stat.IsDirectory && stat.Uid == uid && (stat.Permissions & 0x3F) == 0)
                {
                    return;
                }

                var aside = $"{folder}.removed-{Guid.NewGuid():N}";
                if (rename(folder, aside) == 0)
                {
                    RemoveAside(aside);
                }
                else if (Marshal.GetLastPInvokeError() is var error and not 2)
                {
                    throw new IOException($"rename {folder} failed: {Describe(error)}");
                }

                // ENOENT: gone in between (Wine's server of an earlier run let go of it); made below.
            }

            if (mkdir(folder, 0x1C0) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 17)
                {
                    continue; // EEXIST: made again in between; looked at once more
                }

                throw new IOException($"mkdir {folder} failed: {Describe(error)}");
            }

            Libc.Lchown(folder, uid, gid);
            Libc.ChmodNoFollow(folder, 0x1C0);
            return;
        }

        throw new IOException($"{folder} keeps being made by someone else.");
    }

    /// <summary>
    /// As the server's user: an Xauthority file holding one entry for any display of this machine (family "wild", no
    /// address, no number: Xvfb picks its number after reading it), <c>MIT-MAGIC-COOKIE-1</c> with <paramref name="cookie"/>.
    /// Made anew, 0600; a link the user put there is deleted, never followed.
    /// </summary>
    internal static void WriteXAuthority(string path, byte[] cookie)
    {
        using var data = new MemoryStream();
        void Field(ReadOnlySpan<byte> value)
        {
            data.WriteByte((byte)(value.Length >> 8));
            data.WriteByte((byte)value.Length);
            data.Write(value);
        }

        data.WriteByte(0xFF);
        data.WriteByte(0xFF); // FamilyWild
        Field([]);
        Field([]);
        Field("MIT-MAGIC-COOKIE-1"u8);
        Field(cookie);
        File.Delete(path);
        using var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        file.Write(data.ToArray());
    }

    /// <summary>
    /// Run as root: <see cref="X11Folder"/> as X makes it: root's, everyone may add a socket, the sticky bit keeping each
    /// user's own (mode 1777). Anything else there (a folder another user made first, which would let that user replace a
    /// display's socket, a file, a link only root did not make) is moved aside and deleted, never followed, and the folder
    /// made anew with <c>mkdir</c>. Root's own link to a folder of root's (WSLg's, whatever its mode: the machine's own
    /// displays use it) is X's as it is.
    /// </summary>
    internal static void PrepareX11Folder()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (Libc.Lstat(X11Folder) is { } stat)
            {
                if (stat.Uid == 0 && ((stat.IsDirectory && stat.Permissions == 0x3FF)
                    || (stat.IsSymbolicLink && Libc.StatFollowing(X11Folder) is { IsDirectory: true, Uid: 0 })))
                {
                    return;
                }

                var aside = $"{X11Folder}.removed-{Guid.NewGuid():N}";
                if (rename(X11Folder, aside) == 0)
                {
                    RemoveAside(aside);
                }
                else if (Marshal.GetLastPInvokeError() is var error and not 2)
                {
                    throw new IOException($"rename {X11Folder} failed: {Describe(error)}");
                }
            }

            if (mkdir(X11Folder, 0x3FF) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 17)
                {
                    continue; // EEXIST: made in between; looked at once more
                }

                throw new IOException($"mkdir {X11Folder} failed: {Describe(error)}");
            }

            // Made by root just now (the umask took bits away): root's alone, mode 1777, never through a link.
            Libc.ChmodNoFollow(X11Folder, 0x3FF);
            if (Libc.Lstat(X11Folder) is not { IsDirectory: true, Uid: 0 })
            {
                throw new IOException($"{X11Folder} was replaced by someone else.");
            }

            return;
        }

        throw new IOException($"{X11Folder} keeps being made by someone else.");
    }

    /// <summary>What was moved aside: GNU <c>rm</c> deletes it without following a link, on this file system only.</summary>
    private static void RemoveAside(string path)
    {
        using var rm = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/usr/bin/rm")
        {
            ArgumentList = { "-r", "-f", "--one-file-system", "--preserve-root=all", "--", path },
            UseShellExecute = false,
        });
        rm?.WaitForExit();
        if (rm is not { ExitCode: 0 })
        {
            // The start goes on: the folder Wine uses is made anew all the same.
            Console.Error.WriteLine($"Pulsar could not delete {path}, which another user had put in Wine's place: delete it by hand.");
        }
    }

    /// <summary>
    /// A new prefix (one without the registry Wine writes as it makes it) gets the registry it starts with, so Wine makes
    /// the rest around it; a prefix Wine already made is the game's, as it left it. Run as the server's user.
    /// </summary>
    internal static void PrepareWinePrefix(string prefix)
    {
        Directory.CreateDirectory(prefix, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var registry = Path.Combine(prefix, "user.reg");
        if (File.Exists(registry) || Directory.Exists(registry))
        {
            return;
        }

        using var file = new FileStream(registry, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        file.Write(System.Text.Encoding.UTF8.GetBytes(LinuxWine.UserRegistry));
    }

    /// <summary>The executable is an ELF program the server's user may run; null when it is.</summary>
    internal static (string Message, int Code)? CheckProgram(string executable)
    {
        Span<byte> magic = stackalloc byte[4];
        try
        {
            using var file = File.OpenHandle(executable, FileMode.Open, FileAccess.Read);
            if (RandomAccess.Read(file, magic, 0) != 4 || magic[0] != 0x7F || magic[1] != (byte)'E' || magic[2] != (byte)'L' || magic[3] != (byte)'F')
            {
                return ($"{executable} is not a program (scripts are not started: the manifest names the game's own program).", CannotRun);
            }
        }
        catch (FileNotFoundException)
        {
            return ($"{executable} was not found (is the server installed?).", NotFound);
        }
        catch (DirectoryNotFoundException)
        {
            return ($"{executable} was not found (is the server installed?).", NotFound);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ($"{executable} cannot be read by the server's user: {ex.Message}", CannotRun);
        }

        return null;
    }

    /// <summary>Replaces the process with the program and the game's environment; returns the error when it could not.</summary>
    private static unsafe int Execute(string executable, IReadOnlyList<string> argv, IReadOnlyList<string> environment)
    {
        var allocated = new List<IntPtr>();
        try
        {
            var argvPointers = new IntPtr[argv.Count + 1];
            for (var i = 0; i < argv.Count; i++)
            {
                argvPointers[i] = Utf8(argv[i], allocated);
            }

            var envPointers = new IntPtr[environment.Count + 1];
            for (var i = 0; i < environment.Count; i++)
            {
                envPointers[i] = Utf8(environment[i], allocated);
            }

            fixed (IntPtr* argvBlock = argvPointers)
            fixed (IntPtr* envBlock = envPointers)
            {
                _ = execve(Utf8(executable, allocated), (IntPtr)argvBlock, (IntPtr)envBlock);
                return Marshal.GetLastPInvokeError();
            }
        }
        finally
        {
            foreach (var pointer in allocated)
            {
                Marshal.FreeCoTaskMem(pointer);
            }
        }
    }

    private static IntPtr Utf8(string text, List<IntPtr> allocated)
    {
        if (text.Contains('\0', StringComparison.Ordinal))
        {
            throw new IOException("an argument or environment value holds a NUL character.");
        }

        var pointer = Marshal.StringToCoTaskMemUTF8(text);
        allocated.Add(pointer);
        return pointer;
    }

    private static void Check(int result, string call)
    {
        if (result != 0)
        {
            throw new IOException($"{call} failed: {Describe(Marshal.GetLastPInvokeError())}");
        }
    }

    private static string Describe(int error) => $"{new System.ComponentModel.Win32Exception(error).Message} (errno {error})";

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setsid();

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setgroups(nuint size, IntPtr list);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setresgid(uint real, uint effective, uint saved);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int setresuid(uint real, uint effective, uint saved);

    [LibraryImport("libc")]
    private static partial uint getuid();

    [LibraryImport("libc")]
    private static partial uint geteuid();

    [LibraryImport("libc")]
    private static partial uint getgid();

    [LibraryImport("libc", SetLastError = true)]
    private static partial int prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int chdir(string path);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int mkdir(string path, uint mode);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int rename(string from, string to);

    [LibraryImport("libc")]
    private static partial IntPtr signal(int signal, IntPtr handler);

    [LibraryImport("libc")]
    private static partial int sigprocmask(int how, IntPtr set, IntPtr old);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int execve(IntPtr path, IntPtr argv, IntPtr envp);

    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int open(string path, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int ioctl(int descriptor, ulong request, int argument);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int dup2(int descriptor, int target);

    [LibraryImport("libc")]
    private static partial int close(int descriptor);

    /// <summary>A pseudo terminal's slave device, and nothing else.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\A/dev/pts/[0-9]{1,9}\z")]
    private static partial System.Text.RegularExpressions.Regex TerminalPattern();
}
