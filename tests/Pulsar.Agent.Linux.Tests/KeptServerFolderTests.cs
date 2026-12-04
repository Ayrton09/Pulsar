using Microsoft.Extensions.Logging.Abstractions;
using Pulsar.Agent.Core.Processes;

namespace Pulsar.Agent.Linux.Tests;

/// <summary>
/// A server's folder kept when its account was deleted (the node was unenrolled) is root's down to its last file; a server
/// provisioned again under that name must get all of it, links never followed out of the folder.
/// </summary>
[Collection(RootTests.Name)]
public sealed class KeptServerFolderTests : IDisposable
{
    private readonly string _servers = Path.Combine(LinuxOnly.NewFolder(), "servers");
    private readonly LinuxServerAccounts _accounts = new(NullLogger<LinuxServerAccounts>.Instance);
    private readonly string _shortId = "kf" + Guid.NewGuid().ToString("N")[..8];

    private LinuxServerProvisioner Provisioner => new(_accounts, development: false, NullLogger<LinuxServerProvisioner>.Instance);

    public void Dispose() => Provisioner.Deprovision(_servers, _shortId);

    [LinuxRootFact]
    public void AServerProvisionedAgainOwnsEverythingItsFolderKeptAndNothingOutsideIt()
    {
        var first = Provisioner.Provision(_servers, _shortId);
        Directory.CreateDirectory(Path.Combine(first.Directory, "world", "region"));
        File.WriteAllText(Path.Combine(first.Directory, "world", "region", "r.0.0.mca"), "region");
        File.WriteAllText(Path.Combine(first.Directory, "server.cfg"), "cfg");
        // A link the old account put there, to a file of root's elsewhere.
        var outside = Path.Combine(LinuxOnly.NewFolder(), "root-secret");
        File.WriteAllText(outside, "root's");
        File.CreateSymbolicLink(Path.Combine(first.Directory, "link"), outside);
        var secret = Libc.Lstat(outside)!.Value;

        // What unenrolling does: the account goes, the folder stays (root's).
        Assert.True(_accounts.Delete(LinuxServerAccounts.AccountName(_shortId)));
        Assert.Equal(0u, Libc.Lstat(Path.Combine(first.Directory, "server.cfg"))!.Value.Uid);

        Provisioner.Provision(_servers, _shortId);

        var account = _accounts.Lookup(LinuxServerAccounts.AccountName(_shortId))!;
        foreach (var path in (string[])["", "world", "world/region", "world/region/r.0.0.mca", "server.cfg", "link"])
        {
            var stat = Libc.Lstat(Path.Combine(first.Directory, path))!.Value;
            Assert.Equal((account.Uid, account.Gid), (stat.Uid, stat.Gid));
        }

        var after = Libc.Lstat(outside)!.Value;
        Assert.Equal((secret.Uid, secret.Gid), (after.Uid, after.Gid));
    }

    /// <summary>
    /// A hard link is another name of the file itself: changing its owner changes the file's, wherever its other names
    /// are. One in a server's folder to a file elsewhere (which a machine with fs.protected_hardlinks off lets any user
    /// make) is never given to the next account (audit of 1.1.4).
    /// </summary>
    [LinuxRootFact]
    public void AHardLinkToAFileElsewhereIsNotGivenToTheNextAccount()
    {
        var first = Provisioner.Provision(_servers, _shortId);
        File.WriteAllText(Path.Combine(first.Directory, "server.cfg"), "cfg");
        // On the servers' own file system (a hard link cannot cross one), outside the server's folder: root's, and another user's.
        var elsewhere = Directory.CreateDirectory(Path.Combine(_servers, "..", "elsewhere")).FullName;
        var rootFile = Path.Combine(elsewhere, "root-secret");
        var otherFile = Path.Combine(elsewhere, "other-users");
        File.WriteAllText(rootFile, "root's");
        File.WriteAllText(otherFile, "someone's");
        Libc.Lchown(otherFile, 54321, 54321);
        SystemdUnits.Run("ln", [rootFile, Path.Combine(first.Directory, "passwd")]);
        SystemdUnits.Run("ln", [otherFile, Path.Combine(first.Directory, "theirs")]);
        // Two names of one file of the server's own, both in its folder: its to keep.
        var old = _accounts.Lookup(LinuxServerAccounts.AccountName(_shortId))!;
        File.WriteAllText(Path.Combine(first.Directory, "twice-a"), "own");
        Libc.Lchown(Path.Combine(first.Directory, "twice-a"), old.Uid, old.Gid);
        SystemdUnits.Run("ln", [Path.Combine(first.Directory, "twice-a"), Path.Combine(first.Directory, "twice-b")]);

        Assert.True(_accounts.Delete(LinuxServerAccounts.AccountName(_shortId)));

        // The account is gone: nothing of the folder is left to its user id, which a later account may be given.
        Assert.Equal(0u, Libc.Lstat(Path.Combine(first.Directory, "server.cfg"))!.Value.Uid);
        Assert.Equal(0u, Libc.Lstat(Path.Combine(first.Directory, "twice-a"))!.Value.Uid);
        Assert.Equal(54321u, Libc.Lstat(otherFile)!.Value.Uid);

        Provisioner.Provision(_servers, _shortId);

        var account = _accounts.Lookup(LinuxServerAccounts.AccountName(_shortId))!;
        Assert.Equal(account.Uid, Libc.Lstat(Path.Combine(first.Directory, "server.cfg"))!.Value.Uid);
        Assert.Equal(0u, Libc.Lstat(rootFile)!.Value.Uid);
        Assert.Equal(54321u, Libc.Lstat(otherFile)!.Value.Uid);
    }
}

/// <summary>What a deleted server's user left in memory-backed files goes with its account (audit of 1.1.4).</summary>
[Collection(RootTests.Name)]
public sealed class SharedMemoryLeftoversTests
{
    [LinuxRootFact]
    public void FilesInSharedMemoryOfADeletedServersUserGoWithIt()
    {
        var servers = Path.Combine(LinuxOnly.NewFolder(), "servers");
        var accounts = new LinuxServerAccounts(NullLogger<LinuxServerAccounts>.Instance);
        var shortId = "sm" + Guid.NewGuid().ToString("N")[..8];
        var provisioner = new LinuxServerProvisioner(accounts, development: false, NullLogger<LinuxServerProvisioner>.Instance);
        provisioner.Provision(servers, shortId);
        var account = accounts.Lookup(LinuxServerAccounts.AccountName(shortId))!;
        var mine = Path.Combine("/dev/shm", "pulsar-test-" + shortId);
        var folder = Directory.CreateDirectory(mine + "-dir").FullName;
        var roots = Path.Combine("/dev/shm", "pulsar-test-root-" + shortId);
        try
        {
            File.WriteAllText(mine, "shared");
            File.WriteAllText(Path.Combine(folder, "inside"), "shared");
            File.WriteAllText(roots, "root's");
            Libc.Lchown(mine, account.Uid, account.Gid);
            Libc.Lchown(Path.Combine(folder, "inside"), account.Uid, account.Gid);
            Libc.Lchown(folder, account.Uid, account.Gid);

            provisioner.Deprovision(servers, shortId);

            Assert.False(File.Exists(mine));
            Assert.False(Directory.Exists(folder));
            Assert.True(File.Exists(roots));
        }
        finally
        {
            File.Delete(roots);
            File.Delete(mine);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }
}

/// <summary>How a folder is given to an owner: never a file that has another name (a hard link), never through a link.</summary>
public sealed class OwnerArgumentsTests
{
    [Fact]
    public void OnlyFoldersAndFilesOfOneNameChangeOwner()
    {
        Assert.Equal(
            ["/srv/servers/ab12", "-xdev", "(", "-type", "d", "-o", "-links", "1", ")", "-exec", "chown", "-h", "1001:1001", "--", "{}", "+"],
            LinuxServerAccounts.OwnerArguments("/srv/servers/ab12", "1001:1001", alsoOwnedBy: null));
        Assert.Equal(
            ["/srv/servers/ab12", "-xdev", "(", "-type", "d", "-o", "-links", "1", "-o", "-uid", "1001", ")", "-exec", "chown", "-h", "root:root", "--", "{}", "+"],
            LinuxServerAccounts.OwnerArguments("/srv/servers/ab12", "root:root", alsoOwnedBy: 1001));
    }
}
