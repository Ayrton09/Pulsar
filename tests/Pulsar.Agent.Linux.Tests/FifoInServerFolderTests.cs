using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Pulsar.Agent.Core.Backups;
using Pulsar.Agent.Core.Files;
using Pulsar.Agent.Core.Processes;
using Pulsar.Contracts;

namespace Pulsar.Agent.Linux.Tests;

/// <summary>
/// A named pipe a server's account left in its folder (it may make one) must not hold the agent's backups, zips and
/// downloads for ever: opening one for reading waits for a writer. The pipe is skipped by a backup or a zip, as a file the
/// game holds open is, and a download of it is refused.
/// </summary>
[Collection(RootTests.Name)]
public sealed class FifoInServerFolderTests : IDisposable
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(10);

    private readonly string _servers = Path.Combine(LinuxOnly.NewFolder(), "servers");
    private readonly LinuxServerAccounts _accounts = new(NullLogger<LinuxServerAccounts>.Instance);
    private readonly string _shortId = "ff" + Guid.NewGuid().ToString("N")[..8];
    private ProvisionedServer? _server;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private LinuxServerProvisioner Provisioner => new(_accounts, development: false, NullLogger<LinuxServerProvisioner>.Instance);

    private ProvisionedServer Server => _server ??= Provisioner.Provision(_servers, _shortId);

    private LinuxServerFileManager Files => new(new ServerFileIdentity(_accounts, development: false, TimeProvider.System));

    public void Dispose()
    {
        if (_server is not null)
        {
            Provisioner.Deprovision(_servers, _shortId);
        }
    }

    [LinuxRootFact]
    public async Task ADownloadOfAPipeIsRefusedWithoutWaiting()
    {
        MakePipe("pipe");

        var open = Task.Run(() => Files.OpenRead(Server, "pipe", 1024), Ct);

        Assert.Same(open, await Task.WhenAny(open, Task.Delay(s_wait, Ct)));
        var refused = await Assert.ThrowsAsync<FileManagerException>(() => open);
        Assert.Equal(FileErrors.Failed, refused.Code);
    }

    [LinuxRootFact]
    public async Task AZipSkipsAPipeAndCountsIt()
    {
        File.WriteAllText(Path.Combine(Server.Directory, "a.txt"), "a");
        MakePipe("pipe");
        var archives = new FileArchives(Files, NullLogger<FileArchives>.Instance);

        var made = Task.Run(() => archives.CompressAsync(Server, "", ["a.txt", "pipe"], "z.zip", (_, _) => Task.CompletedTask, Ct), Ct);

        Assert.Same(made, await Task.WhenAny(made, Task.Delay(s_wait, Ct)));
        var result = await made;
        Assert.Equal((1, 1), (result.Files, result.Skipped));
    }

    [LinuxRootFact]
    public async Task ABackupSkipsAPipeAndCountsIt()
    {
        File.WriteAllText(Path.Combine(Server.Directory, "a.txt"), "a");
        MakePipe("pipe");
        var store = new BackupStore(Files, NullLogger<BackupStore>.Instance);
        var location = new BackupLocation(Path.Combine(_servers, "backups"), "abcd1234", Guid.NewGuid());

        var made = Task.Run(() => store.CreateAsync(location, Server, rules: null, (_, _) => Task.CompletedTask, Ct), Ct);

        Assert.Same(made, await Task.WhenAny(made, Task.Delay(s_wait, Ct)));
        var result = await made;
        Assert.Equal((1, 1), (result.FileCount, result.SkippedFiles));
    }

    private void MakePipe(string name)
    {
        var path = Path.Combine(Server.Directory, name);
        using (var mkfifo = Process.Start("mkfifo", path))
        {
            mkfifo.WaitForExit();
        }

        // The server's own, as one its game made.
        var account = _accounts.Lookup(LinuxServerAccounts.AccountName(_shortId))!;
        SystemdUnits.Run("chown", [$"{account.Uid}:{account.Gid}", path]);
    }
}
