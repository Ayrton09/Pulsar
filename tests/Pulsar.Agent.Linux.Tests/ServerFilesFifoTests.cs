using System.Diagnostics;
using Pulsar.Agent.Core.Files;
using Pulsar.Agent.Core.Processes;
using Pulsar.Contracts;

namespace Pulsar.Agent.Linux.Tests;

/// <summary>
/// A named pipe the server's account left where the agent reads one of its files (a steamclient.so, an app manifest, a
/// configuration file): opening it would wait for a writer forever, so it is not opened.
/// </summary>
public sealed class ServerFilesFifoTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pulsar-fifo-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [LinuxFact]
    public async Task ANamedPipeIsNotOpenedAsAFile()
    {
        using (var mkfifo = Process.Start("mkfifo", Path.Combine(_root, "steamclient.so")))
        {
            await mkfifo.WaitForExitAsync(TestContext.Current.CancellationToken);
        }

        var read = Task.Run(() => LinuxServerFiles.OpenRegular(Path.Combine(_root, "steamclient.so")), TestContext.Current.CancellationToken);

        Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)));
        Assert.Throws<IOException>(() => read.GetAwaiter().GetResult());
    }

    [LinuxFact]
    public async Task TheFileManagerRefusesAPipeWithoutWaitingAndStillReadsFiles()
    {
        using (var mkfifo = Process.Start("mkfifo", Path.Combine(_root, "pipe")))
        {
            await mkfifo.WaitForExitAsync(TestContext.Current.CancellationToken);
        }

        File.WriteAllText(Path.Combine(_root, "server.cfg"), "hostname x");
        var files = new DirectServerFileManager(Libc.OpenRegularFile);
        var server = new ProvisionedServer(_root, ProcessIdentity.CurrentUser);

        var read = Task.Run(() => files.OpenRead(server, "pipe", 1024), TestContext.Current.CancellationToken);

        Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)));
        Assert.Equal(FileErrors.Failed, (await Assert.ThrowsAsync<FileManagerException>(() => read)).Code);
        using var opened = files.OpenRead(server, "server.cfg", 1024);
        Assert.Equal("hostname x", await new StreamReader(opened.Content).ReadToEndAsync(TestContext.Current.CancellationToken));
        Assert.True(opened.Mode.HasValue);
    }

    [LinuxFact]
    public void AFileIsOpenedAndAMissingOneIsNull()
    {
        File.WriteAllText(Path.Combine(_root, "server.cfg"), "hostname x");

        using (var file = LinuxServerFiles.OpenRegular(Path.Combine(_root, "server.cfg")))
        {
            Assert.NotNull(file);
        }

        Assert.Null(LinuxServerFiles.OpenRegular(Path.Combine(_root, "missing.cfg")));
        Directory.CreateDirectory(Path.Combine(_root, "folder.cfg"));
        Assert.Null(LinuxServerFiles.OpenRegular(Path.Combine(_root, "folder.cfg")));
    }
}
