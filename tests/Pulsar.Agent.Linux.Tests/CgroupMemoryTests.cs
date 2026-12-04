namespace Pulsar.Agent.Linux.Tests;

/// <summary>
/// What a capped server's memory is (audit of 1.1.4): the kernel's cache of its files counted as its memory, so a server
/// that saved its world read as full, and reaching the cap counted as being ended for it.
/// </summary>
public sealed class CgroupMemoryTests
{
    [Fact]
    public void TheCacheOfItsFilesIsNotTheGamesMemory()
    {
        string[] stat = ["anon 1500000000", "file 2400000000", "kernel 90000000", "shmem 0", "inactive_file 2000000000"];

        Assert.Equal(1_600_000_000, GameCgroup.MemoryInUse(4_000_000_000, stat));
    }

    [Fact]
    public void MemoryBackedFilesStayCounted()
    {
        string[] stat = ["anon 1000", "file 5000", "shmem 3000"];

        Assert.Equal(8000, GameCgroup.MemoryInUse(10_000, stat));
    }

    [Fact]
    public void AStatThatCannotBeReadLeavesWhatTheGroupSays()
    {
        Assert.Equal(4096, GameCgroup.MemoryInUse(4096, []));
        Assert.Equal(4096, GameCgroup.MemoryInUse(4096, ["file many", "nonsense"]));
        Assert.Equal(0, GameCgroup.MemoryInUse(100, ["file 5000"])); // read a moment apart: never below nothing
    }

    [Fact]
    public void OnlyAGameEndedForItsMemoryReachedItsLimit()
    {
        Assert.False(GameCgroup.OomKilled(["low 0", "high 0", "max 312", "oom 0", "oom_kill 0", "oom_group_kill 0"]));
        Assert.True(GameCgroup.OomKilled(["low 0", "high 0", "max 312", "oom 1", "oom_kill 1"]));
        Assert.False(GameCgroup.OomKilled([]));
    }
}

/// <summary>What a deleted account left in shared memory goes with it (audit of 1.1.4): a later account may get its user id.</summary>
public sealed class SharedLeftoversTests
{
    [Fact]
    public void TheSystemVObjectsOfAUserAreFoundInTheKernelsTable()
    {
        string[] table =
        [
            "       key      shmid perms                  size  cpid  lpid nattch   uid   gid  cuid  cgid      atime      dtime      ctime                   rss                  swap",
            "         0          3  1600               524288  2011  2100      2   997   997   997   997 1700000000 1700000000 1700000000                 4096                     0",
            "  12345678          7   600                 4096  2012  2012      0  1000  1000  1000  1000 1700000000 1700000000 1700000000                 4096                     0",
            "         0         11  1600                 8192  2013  2013      1   997   997   997   997 1700000000 1700000000 1700000000                 4096                     0",
        ];

        Assert.Equal(["3", "11"], LinuxServerProvisioner.SystemVOf(997, table));
        Assert.Empty(LinuxServerProvisioner.SystemVOf(42, table));
        Assert.Empty(LinuxServerProvisioner.SystemVOf(997, []));
        Assert.Empty(LinuxServerProvisioner.SystemVOf(997, ["no such column here"]));
    }
}
