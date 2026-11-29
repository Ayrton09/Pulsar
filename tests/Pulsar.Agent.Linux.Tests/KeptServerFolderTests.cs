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
}
