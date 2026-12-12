namespace Pulsar.Agent.Linux.Tests;

/// <summary>
/// A virtual display for a game that needs one (<c>runtime.linux-x64.virtualDisplay</c>, Core Keeper): Xvfb as the server's
/// user, letting in only clients with its cookie, ended with the game.
/// </summary>
public sealed class VirtualDisplayTests
{
    [LinuxFact]
    public void TheDisplayAndItsCookieAreTheAgentsWhateverTheManifestSays()
    {
        var account = new LinuxAccount("pulsar_abcd2345", 990, 990, "/srv/a");

        var environment = LinuxGameProcessManager.BuildEnvironment(new Dictionary<string, string> { ["DISPLAY"] = ":0", ["XAUTHORITY"] = "/tmp/x" },
            account, "/srv/a", null, display: 7, xauthority: "/srv/a/.pulsar/temp/Xauthority");

        Assert.Equal(":7", environment["DISPLAY"]);
        Assert.Equal("/srv/a/.pulsar/temp/Xauthority", environment["XAUTHORITY"]);
        Assert.False(LinuxGameProcessManager.BuildEnvironment(new Dictionary<string, string>(), account, "/srv/a", null).ContainsKey("DISPLAY"));
    }

    [LinuxFact]
    public void GameExecTakesOnlyXsOwnFolderAndAFullPathForTheCookie()
    {
        var arguments = LinuxVirtualDisplay.Arguments(3, "/srv/.pulsar/temp/Xauthority");
        var args = GameExec.Arguments(1000, 1001, "/run/env", null, "/srv", "/usr/bin/Xvfb", arguments, x11Folder: true, xauthority: "/srv/.pulsar/temp/Xauthority");

        Assert.True(GameExec.TryParse(args, out var request, out _));
        Assert.True(request.X11Folder);
        Assert.Equal("/srv/.pulsar/temp/Xauthority", request.XAuthority);
        Assert.Equal(arguments, request.Arguments);
        Assert.False(GameExec.TryParse(["game-exec", "--uid", "1000", "--gid", "1001", "--env-file", "/run/env", "--x11-folder", "/tmp/elsewhere", "--cwd", "/srv",
            "--", "/bin/true"], out _, out _));
        Assert.False(GameExec.TryParse(["game-exec", "--uid", "1000", "--gid", "1001", "--env-file", "/run/env", "--xauthority", "relative", "--cwd", "/srv",
            "--", "/bin/true"], out _, out _));
        // Never over the network or an abstract socket (the host holds that name), never without the cookie.
        Assert.Equal(":3", arguments[0]);
        Assert.Contains("tcp", arguments);
        Assert.Contains("local", arguments);
        Assert.Contains("-auth", arguments);
    }

    [LinuxFact]
    public void TheAbstractNameOfADisplayIsHeldWithoutListening()
    {
        // A number nobody uses: the name taken here refuses connections, and nobody else can take it.
        var number = Enumerable.Range(40, 20).First(n => LinuxVirtualDisplay.HoldAbstractName(n) is { } probe && Release(probe));
        using var held = LinuxVirtualDisplay.HoldAbstractName(number)!;

        Assert.Null(LinuxVirtualDisplay.HoldAbstractName(number));
        using var client = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        var refused = Assert.Throws<System.Net.Sockets.SocketException>(() => client.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint($"\0/tmp/.X11-unix/X{number}")));
        Assert.Equal(System.Net.Sockets.SocketError.ConnectionRefused, refused.SocketErrorCode);
    }

    private static bool Release(System.Net.Sockets.Socket socket)
    {
        socket.Dispose();
        return true;
    }

    [LinuxFact]
    public void TheCookieFileLetsInAnyDisplayOfThisMachineWithTheCookie()
    {
        var path = Path.Combine(LinuxOnly.NewFolder(), "Xauthority");
        byte[] cookie = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];
        File.CreateSymbolicLink(path, "/etc/passwd"); // a link there is replaced, never followed

        GameExec.WriteXAuthority(path, cookie);

        var data = File.ReadAllBytes(path);
        byte[] expected = [0xFF, 0xFF, 0, 0, 0, 0, 0, 18, .. "MIT-MAGIC-COOKIE-1"u8.ToArray(), 0, 16, .. cookie];
        Assert.Equal(expected, data);
        Assert.Equal(0x180u, Libc.Lstat(path)!.Value.Permissions);
        Assert.True(Libc.Lstat(path)!.Value.IsRegularFile);
    }
}
