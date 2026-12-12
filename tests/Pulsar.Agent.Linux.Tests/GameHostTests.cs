using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Pulsar.Agent.Core.Processes;

namespace Pulsar.Agent.Linux.Tests;

/// <summary>
/// Games in host processes on Linux (docs/architecture/06, "Server hosts"), for real: each host in a systemd unit of its
/// own, its game in a cgroup under it, and an agent that lets go of it and finds it again. Needs root and systemd.
/// </summary>
[Collection(RootTests.Name)]
public sealed class GameHostTests : IAsyncLifetime
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(30);

    private readonly string _data = LinuxOnly.NewServersFolder(); // the hosts write their logs there, out of their own /tmp
    private readonly string _servers = Path.Combine(LinuxOnly.NewServersFolder(), "servers");
    private readonly LinuxServerAccounts _accounts = new(NullLogger<LinuxServerAccounts>.Instance);
    private readonly List<string> _shortIds = [];
    private readonly List<GameHostReference> _hosts = [];

    private LinuxServerProvisioner Provisioner => new(_accounts, development: false, NullLogger<LinuxServerProvisioner>.Instance);

    public ValueTask InitializeAsync()
    {
        GameHostPipes.SocketDirectory = LinuxGameHostLauncher.RuntimeDirectory;
        Directory.CreateDirectory(LinuxGameHostLauncher.RuntimeDirectory);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            Launcher().Kill(host);
        }

        foreach (var shortId in _shortIds)
        {
            Provisioner.Deprovision(_servers, shortId);
        }

        GameHostPipes.SocketDirectory = null;
        foreach (var folder in (string[])[Path.GetDirectoryName(_servers)!, _data])
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }

        return ValueTask.CompletedTask;
    }

    [LinuxRootFact]
    public async Task AGameRunsInAHostOfItsOwnUnitAndOutlivesTheAgent()
    {
        var server = Provision();
        var spec = Spec(server, ["--ready-after", "0"]);

        var game = (IHostedGameProcess)await Manager().StartAsync(spec, TestContext.Current.CancellationToken);
        _hosts.Add(game.Host);
        await WaitForAsync(game, "Test server ready");

        // A unit of its own, outside the tests' (as outside the agent's service).
        Assert.Equal("active", SystemdUnits.Systemctl("show", LinuxGameHostLauncher.UnitOf(spec.ServerId), "-p", "ActiveState", "--value").Trim());
        Assert.Contains($"pulsar-host-{spec.ServerId:N}.service", File.ReadAllText($"/proc/{game.Host.ProcessId}/cgroup"), StringComparison.Ordinal);
        // Its game in a cgroup under it.
        Assert.Contains($"game-{spec.ServerId:N}", File.ReadAllText($"/proc/{game.ProcessId}/cgroup"), StringComparison.Ordinal);

        // Other users' processes are hidden from it (their command lines hold other servers' passwords): root's first one too.
        await game.WriteInputAsync("read /proc/1/cmdline\n", TestContext.Current.CancellationToken);
        await WaitForAsync(game, "DENIED");

        // The agent goes; the game runs on, and the next agent finds it with what it printed meanwhile.
        await game.DetachAsync();
        await Task.Delay(500, TestContext.Current.CancellationToken);
        var again = await Manager().ReattachAsync(game.Host, 0, TestContext.Current.CancellationToken);
        Assert.NotNull(again);
        await again.WriteInputAsync("say still here\n", TestContext.Current.CancellationToken);
        await WaitForAsync(again, "still here");

        await again.WriteInputAsync("quit\n", TestContext.Current.CancellationToken);
        Assert.Equal(0, await again.Exited.WaitAsync(s_wait, TestContext.Current.CancellationToken));
        await again.DisposeAsync();
    }

    [LinuxRootFact]
    public async Task AGameThatNeedsADisplayGetsOneOfItsOwnInItsHostsTmpThatEndsWithIt()
    {
        // Core Keeper makes its worlds on the GPU: without a display it makes none.
        Assert.SkipWhen(LinuxVirtualDisplay.Find() is null, "Xvfb is not installed (apt-get install xvfb).");
        var server = Provision();
        var account = _accounts.Lookup(LinuxServerAccounts.AccountName(_shortIds[^1]))!;
        await using var game = (IHostedGameProcess)await Manager().StartAsync(Spec(server, ["--ready-after", "0"]) with { VirtualDisplay = true },
            TestContext.Current.CancellationToken);
        _hosts.Add(game.Host);
        await WaitForAsync(game, "Test server ready");

        await game.WriteInputAsync("env DISPLAY\n", TestContext.Current.CancellationToken);
        var text = await WaitForAsync(game, "DISPLAY=:");
        var line = text[(text.LastIndexOf("DISPLAY=:", StringComparison.Ordinal) + 9)..];
        var number = int.Parse(line[..line.IndexOf('\n', StringComparison.Ordinal)].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        // Its socket is in the host's own /tmp (the machine's has none of it), and it takes only clients with its cookie,
        // in a file of the server's user alone.
        await game.WriteInputAsync($"unix /tmp/.X11-unix/X{number}\n", TestContext.Current.CancellationToken);
        await WaitForAsync(game, "unix OK");
        await game.WriteInputAsync("env XAUTHORITY\n", TestContext.Current.CancellationToken);
        var cookie = Path.Combine(server.Directory, ".pulsar", "temp", "Xauthority");
        await WaitForAsync(game, $"XAUTHORITY={cookie}");
        Assert.Equal(account.Uid, Libc.Lstat(cookie)!.Value.Uid);
        Assert.Equal(0x180u, Libc.Lstat(cookie)!.Value.Permissions);
        Assert.Equal(44, File.ReadAllBytes(cookie).Length); // one wildcard entry: MIT-MAGIC-COOKIE-1 and 16 random bytes
        // Its file socket (in the host's /tmp, reached here through the host's root) lets in only the cookie; its abstract
        // name is the host's, which refuses every connection, so nothing can catch the game's or fill the display's slots.
        var socket = $"/proc/{game.Host.ProcessId}/root/tmp/.X11-unix/X{number}";
        Assert.Equal(0, XConnectionSetup(socket, null));
        Assert.Equal(1, XConnectionSetup(socket, File.ReadAllBytes(cookie)[^16..]));
        Assert.Equal(-2, XConnectionSetup($"\0/tmp/.X11-unix/X{number}", null));
        // Xvfb runs as the server's user, in the game's cgroup.
        var xvfb = Assert.Single(ProcFs.ProcessesOf(account.Uid), pid => File.ReadAllText($"/proc/{pid}/cmdline").Split('\0')[0].EndsWith("/Xvfb", StringComparison.Ordinal));
        Assert.Equal(GameCgroup(game.ProcessId), GameCgroup(xvfb));

        await game.WriteInputAsync("quit\n", TestContext.Current.CancellationToken);
        Assert.Equal(0, await game.Exited.WaitAsync(s_wait, TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists($"/proc/{xvfb}"), "Xvfb outlived the game");
    }

    [LinuxRootFact]
    public async Task AGamesCapsAreItsCgroups()
    {
        var server = Provision();
        var spec = Spec(server, ["--ready-after", "0"]) with { Limits = new ProcessLimits(50, 512L * 1024 * 1024) };

        await using var game = (IHostedGameProcess)await Manager().StartAsync(spec, TestContext.Current.CancellationToken);
        _hosts.Add(game.Host);
        await WaitForAsync(game, "Test server ready");

        var cgroup = GameCgroup(game.ProcessId);
        Assert.Equal((512L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture), File.ReadAllText(Path.Combine(cgroup, "memory.max")).Trim());
        Assert.Equal($"{GameCgroups.CpuPeriodMicroseconds * Environment.ProcessorCount / 2} {GameCgroups.CpuPeriodMicroseconds}",
            File.ReadAllText(Path.Combine(cgroup, "cpu.max")).Trim());

        await game.ApplyLimitsAsync(null, TestContext.Current.CancellationToken);
        Assert.Equal("max", File.ReadAllText(Path.Combine(cgroup, "memory.max")).Trim());

        var usage = await game.SampleUsageAsync(TestContext.Current.CancellationToken);
        Assert.True(usage.MemoryBytes > 0);
        Assert.Equal(1, usage.ProcessCount);
    }

    [LinuxRootFact]
    public async Task KillingTheHostKillsItsGame()
    {
        var server = Provision();
        var spec = Spec(server, ["--ready-after", "0"]);
        var game = (IHostedGameProcess)await Manager().StartAsync(spec, TestContext.Current.CancellationToken);
        await WaitForAsync(game, "Test server ready");
        var gameProcess = game.ProcessId;

        Assert.True(Launcher().Kill(game.Host));

        Assert.False(Launcher().IsAlive(game.Host));
        var deadline = DateTime.UtcNow + s_wait;
        while (ProcFs.Stat(gameProcess) is { State: not 'Z' })
        {
            Assert.True(DateTime.UtcNow < deadline, "the game outlived its host");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        await game.DisposeAsync();
    }

    [LinuxRootFact]
    public void AHostIsKnownByItsStartTooNotItsIdAlone()
    {
        var self = Environment.ProcessId;
        var started = ProcFs.StartTime(self)!.Value;

        Assert.True(Launcher().IsAlive(new GameHostReference("pulsar-host-x", self, started)));
        Assert.False(Launcher().IsAlive(new GameHostReference("pulsar-host-x", self, started.AddTicks(-1))));
    }

    private LinuxGameHostLauncher Launcher() => new(() => TestGame.Agent, _data, null, NullLogger<LinuxGameHostLauncher>.Instance)
    {
        // The tests' agent build is framework-dependent: its hosts find the .NET the tests run on.
        Environment = new Dictionary<string, string> { ["DOTNET_ROOT"] = TestGame.DotnetRoot },
    };

    private GameHostManager Manager() =>
        new(new LinuxGameProcessManager(_accounts, TestGame.Agent, TimeProvider.System, NullLogger<LinuxGameProcessManager>.Instance), Launcher(),
            NullLogger<GameHostManager>.Instance);

    private ProvisionedServer Provision()
    {
        var shortId = "lh" + Guid.NewGuid().ToString("N")[..8];
        _shortIds.Add(shortId);
        var server = Provisioner.Provision(_servers, shortId);
        var account = _accounts.Lookup(LinuxServerAccounts.AccountName(shortId))!;
        var bin = Path.Combine(server.Directory, "bin");
        Directory.CreateDirectory(bin);
        foreach (var file in Directory.EnumerateFiles(TestGame.Directory))
        {
            File.Copy(file, Path.Combine(bin, Path.GetFileName(file)));
        }

        File.SetUnixFileMode(Path.Combine(bin, "Pulsar.TestGameServer"), (UnixFileMode)0x1ED);
        SystemdUnits.Run("chown", ["-R", $"{account.Uid}:{account.Gid}", bin]);
        return server;
    }

    private static ProcessLaunchSpec Spec(ProvisionedServer server, IReadOnlyList<string> arguments) =>
        new(Guid.NewGuid(), server.Directory, "bin/Pulsar.TestGameServer", arguments, "",
            new Dictionary<string, string> { ["DOTNET_ROOT"] = TestGame.DotnetRoot }, ConsoleMode.Pipes, ConsoleEncoding.Utf8, server.Identity);

    /// <summary>The first byte of an X server's answer to a connection setup (0 refused, 1 accepted; -2 nobody listens there).</summary>
    private static int XConnectionSetup(string path, byte[]? cookie)
    {
        using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        try
        {
            socket.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        }
        catch (System.Net.Sockets.SocketException ex) when (ex.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused)
        {
            return -2;
        }

        var name = cookie is null ? [] : "MIT-MAGIC-COOKIE-1"u8.ToArray();
        var data = cookie ?? [];
        var setup = new List<byte> { (byte)'l', 0, 11, 0, 0, 0, (byte)name.Length, 0, (byte)data.Length, 0, 0, 0 };
        setup.AddRange(name);
        setup.AddRange(new byte[(4 - (name.Length % 4)) % 4]);
        setup.AddRange(data);
        setup.AddRange(new byte[(4 - (data.Length % 4)) % 4]);
        socket.Send(setup.ToArray());
        var answer = new byte[1];
        return socket.Receive(answer) == 1 ? answer[0] : -1;
    }

    private static string GameCgroup(int pid) =>
        "/sys/fs/cgroup" + File.ReadLines($"/proc/{pid}/cgroup").First(l => l.StartsWith("0::", StringComparison.Ordinal))[3..].Trim();

    private static async Task<string> WaitForAsync(IGameProcess game, string text)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(s_wait);
        var seen = new StringBuilder();
        while (!seen.ToString().Contains(text, StringComparison.Ordinal))
        {
            try
            {
                seen.Append((await game.Output.ReadAsync(timeout.Token)).Text);
            }
            catch (Exception ex) when (ex is OperationCanceledException or System.Threading.Channels.ChannelClosedException)
            {
                Assert.Fail($"'{text}' did not show; the game printed: {seen}");
            }
        }

        return seen.ToString();
    }
}
