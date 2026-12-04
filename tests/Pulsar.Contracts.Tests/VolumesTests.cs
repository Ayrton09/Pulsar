namespace Pulsar.Contracts.Tests;

/// <summary>The volume a folder is on (audit of 1.1.4: Linux was always measured on "/", whatever disk the servers were on).</summary>
public sealed class VolumesTests
{
    private static readonly string[] s_mounts = ["/", "/proc", "/dev/shm", "/mnt/games", "/mnt/games/backups/", "/mnt/game", "/home"];

    [Theory]
    [InlineData("/var/lib/pulsar/servers", "/")]
    [InlineData("/mnt/games", "/mnt/games")]
    [InlineData("/mnt/games/servers/ab12", "/mnt/games")]
    [InlineData("/mnt/games/backups", "/mnt/games/backups")]
    [InlineData("/mnt/games/backups/ab12", "/mnt/games/backups")]
    [InlineData("/mnt/gamesroom/servers", "/")] // a name that only starts like a mount's
    [InlineData("/mnt/game/servers", "/mnt/game")]
    [InlineData("/", "/")]
    public void OnLinuxItIsTheFileSystemMountedNearestAbove(string path, string expected) =>
        Assert.Equal(expected, Volumes.Of(path, windows: false, () => s_mounts));

    [Fact]
    public void OnLinuxWithNoMountsKnownItIsTheRoot() => Assert.Equal("/", Volumes.Of("/srv/servers", windows: false, () => []));

    [Theory]
    [InlineData(@"C:\PulsarServers\ab12", @"C:\")]
    [InlineData(@"\\nas\share\backups", @"\\nas\share")]
    public void OnWindowsItIsTheDriveOrTheShare(string path, string expected)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(expected, Volumes.Of(path, windows: true, () => []));
        }
    }

    [Fact]
    public void TheVolumeOfAFolderThatExistsHasASizeAndFreeSpace()
    {
        var probe = Volumes.Probe(Path.GetTempPath());

        Assert.NotNull(probe);
        Assert.True(probe.Value.Total > 0);
        Assert.InRange(probe.Value.Free, 0, probe.Value.Total);
    }

    [Fact]
    public void AVolumeThatCannotBeAskedHasNoAnswerRatherThanAnError()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Null(Volumes.Probe(@"\\pulsar-no-such-host.invalid\share\backups"));
        }
    }

    /// <summary>On a real Linux: memory-backed /dev/shm is another file system than "/", and is measured as such.</summary>
    [Fact]
    public void OnARealLinuxAFolderOfAnotherFileSystemIsNotMeasuredOnTheRoot()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/shm"))
        {
            return;
        }

        Assert.Equal("/dev/shm", Volumes.Of("/dev/shm/pulsar/servers"));
        Assert.Equal(new DriveInfo("/dev/shm").TotalSize, Volumes.Probe("/dev/shm/pulsar/servers")!.Value.Total);
    }
}
