using System.IO.Compression;
using Microsoft.Extensions.Logging.Abstractions;
using Pulsar.Agent.Core.Backups;
using Pulsar.Agent.Core.Files;
using Pulsar.Agent.Core.Processes;
using Pulsar.Contracts;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Tests;

/// <summary>
/// A Linux node's files keep the names Windows would read as devices, streams or other names (<c>aux.cfg</c>, <c>a:b</c>,
/// <c>name.</c>): listed, written, renamed, deleted, zipped, unzipped and restored one by one. They need a file system
/// that holds such names, so they run on Linux only.
/// </summary>
public sealed class LinuxFileNamesTests : IDisposable
{
    private static readonly string[] s_names = ["aux.cfg", "nul.txt", "a:b", "name.", "con"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pulsar-linux-names-tests", Guid.NewGuid().ToString("N"));
    private readonly ProvisionedServer _server;
    private readonly DirectServerFileManager _files = new(naming: FileNaming.Linux);

    public LinuxFileNamesTests()
    {
        _server = new ProvisionedServer(Directory.CreateDirectory(Path.Combine(_root, "server")).FullName, ProcessIdentity.CurrentUser);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void TheNamesAreWrittenListedRenamedAndDeleted()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only a Linux file system holds these names.");
        _files.CreateDirectory(_server, "a:b/sub.");
        foreach (var name in s_names)
        {
            using var pending = _files.Create(_server, ServerFilePath.Join("a:b", name), 2, overwrite: false, expectedVersion: null);
            pending.Content.Write("ok"u8);
            pending.Commit();
        }

        Assert.Equal([.. s_names.Append("sub.").Order(StringComparer.Ordinal)], _files.List(_server, "a:b").Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.Equal(s_names.Order(StringComparer.Ordinal), _files.ListPage(_server, "a:b", null).Entries.Where(e => e.Kind == FileEntryKind.File)
            .Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.Equal(5, _files.Walk(_server).Count(e => e.Kind == FileEntryKind.File));
        Assert.Equal(0, _files.Walk(_server).Refused);

        _files.Move(_server, "a:b/aux.cfg", "a:b/prn.");
        _files.Delete(_server, "a:b/nul.txt");
        Assert.True(File.Exists(Path.Combine(_server.Directory, "a:b", "prn.")));
        Assert.False(File.Exists(Path.Combine(_server.Directory, "a:b", "nul.txt")));
        Assert.Equal("ok", _files.Stat(_server, "a:b/con").Entry.Kind == FileEntryKind.File ? File.ReadAllText(Path.Combine(_server.Directory, "a:b", "con")) : "");

        // Still refused on Linux: a parent, a backslash, a control character.
        foreach (var path in new[] { "a:b/..", "a\\b", "a:b/x\ny" })
        {
            Assert.Equal(FileErrors.InvalidPath, Assert.Throws<FileManagerException>(() => _files.Stat(_server, path)).Code);
        }
    }

    [Fact]
    public async Task TheNamesAreZippedUnzippedAndBackedUp()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Only a Linux file system holds these names.");
        Directory.CreateDirectory(Path.Combine(_server.Directory, "a:b"));
        foreach (var name in s_names)
        {
            File.WriteAllText(Path.Combine(_server.Directory, "a:b", name), "ok " + name);
        }

        File.WriteAllText(Path.Combine(_server.Directory, "aux.cfg"), "top");
        var archives = new FileArchives(_files, NullLogger<FileArchives>.Instance);
        Task Progress(string stage, double? percent) => Task.CompletedTask;

        await archives.CompressAsync(_server, "", ["a:b", "aux.cfg"], "all.zip", Progress, Ct);
        using (var zip = ZipFile.OpenRead(Path.Combine(_server.Directory, "all.zip")))
        {
            Assert.Contains(zip.Entries, e => e.FullName == "a:b/nul.txt");
            Assert.Contains(zip.Entries, e => e.FullName == "aux.cfg");
        }

        var written = await archives.ExtractAsync(_server, "all.zip", "copy", overwrite: false, Progress, Ct);
        Assert.Equal(s_names.Length + 1, written.Files);
        Assert.Equal("ok nul.txt", File.ReadAllText(Path.Combine(_server.Directory, "copy", "a:b", "nul.txt")));

        var store = new BackupStore(_files, NullLogger<BackupStore>.Instance);
        var location = new BackupLocation(Path.Combine(_root, "backups"), "abcd1234", Guid.NewGuid());
        var backup = await store.CreateAsync(location, _server, new BackupDefinition(["a:b/**", "aux.cfg"], []), Progress, Ct);
        foreach (var name in s_names)
        {
            File.Delete(Path.Combine(_server.Directory, "a:b", name));
        }

        File.Delete(Path.Combine(_server.Directory, "aux.cfg"));
        await store.RestoreAsync(location, _server, backup.Sha256, null, Progress, Ct, paths: ["a:b/con", "aux.cfg"]);

        Assert.Equal("ok con", File.ReadAllText(Path.Combine(_server.Directory, "a:b", "con")));
        Assert.Equal("top", File.ReadAllText(Path.Combine(_server.Directory, "aux.cfg")));
        Assert.False(File.Exists(Path.Combine(_server.Directory, "a:b", "nul.txt")));
        var listed = await BackupStore.ListAsync(location, "a:b", Ct, FileNaming.Linux);
        Assert.Equal(s_names.Order(StringComparer.Ordinal), listed.Entries.Select(e => e.Name).Order(StringComparer.Ordinal));
    }
}
