using System.IO.Compression;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.Abstractions;
using Pulsar.Agent.Core.Backups;
using Pulsar.Agent.Core.Files;
using Pulsar.Agent.Core.Processes;

namespace Pulsar.Agent.Core.Tests;

/// <summary>
/// The execute bit of a game's program on Linux: zips and backups record the Unix mode, a restore or an unzip gives the
/// bit back (the agent's umask makes every new file 0600), and a file that replaces another keeps its mode. Not on Windows,
/// where files have no such bits.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class UnixFileModeTests : IDisposable
{
    private const UnixFileMode Program = (UnixFileMode)0x1ED; // 0755
    private const UnixFileMode Plain = (UnixFileMode)0x1A4; // 0644

    private readonly string _root = Path.Combine(Path.GetTempPath(), "pulsar-mode-tests", Guid.NewGuid().ToString("N"));
    private readonly ProvisionedServer _server;
    private readonly DirectServerFileManager _files = new();
    private readonly FileArchives _archives;
    private readonly BackupStore _store;

    public UnixFileModeTests()
    {
        _server = new ProvisionedServer(Directory.CreateDirectory(Path.Combine(_root, "server")).FullName, ProcessIdentity.CurrentUser);
        _archives = new FileArchives(_files, NullLogger<FileArchives>.Instance);
        _store = new BackupStore(_files, NullLogger<BackupStore>.Instance);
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
    public async Task AProgramKeepsItsExecuteBitThroughAZipAndBack()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Files have no execute bit on Windows.");
        Write("bin/run.sh", "#!/bin/sh", Program);
        Write("data.txt", "data", Plain);

        await _archives.CompressAsync(_server, "", ["bin", "data.txt"], "game.zip", Progress, Ct);

        using (var zip = ZipFile.OpenRead(Full("game.zip")))
        {
            Assert.Equal(0x1ED, (zip.GetEntry("bin/run.sh")!.ExternalAttributes >> 16) & 0xFFF);
            Assert.Equal(0x1A4, (zip.GetEntry("data.txt")!.ExternalAttributes >> 16) & 0xFFF);
        }

        await _archives.ExtractAsync(_server, "game.zip", "copy", overwrite: false, Progress, Ct);

        Assert.True(File.GetUnixFileMode(Full("copy/bin/run.sh")).HasFlag(UnixFileMode.UserExecute));
        Assert.False(File.GetUnixFileMode(Full("copy/data.txt")).HasFlag(UnixFileMode.UserExecute));
    }

    [Fact]
    public async Task AZipWithoutModesIsWrittenOutAsItAlwaysWas()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Files have no execute bit on Windows.");
        using (var stream = File.Create(Full("old.zip")))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("run.sh").Open());
            writer.Write("#!/bin/sh");
        }

        await _archives.ExtractAsync(_server, "old.zip", "", overwrite: false, Progress, Ct);

        Assert.Equal("#!/bin/sh", File.ReadAllText(Full("run.sh")));
        Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(Full("run.sh")) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute));
    }

    [Fact]
    public async Task AnEntryNeverGivesSetuidOrWorldWriteAndOthersGetNoExecute()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Files have no execute bit on Windows.");
        using (var stream = File.Create(Full("hostile.zip")))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("su");
            entry.ExternalAttributes = unchecked((int)((0x8000u | 0x800u | 0x1FFu) << 16)); // -rwsrwxrwx
            using var writer = new StreamWriter(entry.Open());
            writer.Write("x");
        }

        await _archives.ExtractAsync(_server, "hostile.zip", "", overwrite: false, Progress, Ct);

        var mode = File.GetUnixFileMode(Full("su"));
        Assert.True(mode.HasFlag(UnixFileMode.UserExecute));
        Assert.False(mode.HasFlag(UnixFileMode.SetUser) || mode.HasFlag(UnixFileMode.SetGroup) || mode.HasFlag(UnixFileMode.StickyBit));
        Assert.False(mode.HasFlag(UnixFileMode.OtherWrite) || mode.HasFlag(UnixFileMode.OtherExecute));
    }

    [Fact]
    public async Task ABackupRestoredOnAnotherServerStillHasItsPrograms()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Files have no execute bit on Windows.");
        Write("start.sh", "#!/bin/sh", Program);
        Write("server.cfg", "x", Plain);
        var location = new BackupLocation(Path.Combine(_root, "backups"), "abcd1234", Guid.NewGuid());
        var made = await _store.CreateAsync(location, _server, rules: null, Progress, Ct);
        File.Delete(Full("start.sh"));
        File.Delete(Full("server.cfg"));

        await _store.RestoreAsync(location, _server, made.Sha256, clean: null, Progress, Ct);

        Assert.True(File.GetUnixFileMode(Full("start.sh")).HasFlag(UnixFileMode.UserExecute));
        Assert.False(File.GetUnixFileMode(Full("server.cfg")).HasFlag(UnixFileMode.UserExecute));
    }

    [Fact]
    public async Task ARestoreOverAProgramKeepsItsModeEvenFromAnArchiveWithoutModes()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Files have no execute bit on Windows.");
        Write("start.sh", "old", Program);
        using (var stream = File.Create(Full("old.zip")))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("start.sh").Open());
            writer.Write("new");
        }

        await _archives.ExtractAsync(_server, "old.zip", "", overwrite: true, Progress, Ct);

        Assert.Equal("new", File.ReadAllText(Full("start.sh")));
        Assert.Equal(Program, File.GetUnixFileMode(Full("start.sh")));
    }

    [Fact]
    public void AFileThatReplacesAnotherKeepsItsPermissionsButNotItsSpecialBits()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Files have no execute bit on Windows.");
        Write("run.sh", "old", Program | UnixFileMode.SetUser);

        using (var pending = _files.Create(_server, "run.sh", 3, overwrite: true, expectedVersion: null))
        {
            pending.Content.Write("new"u8);
            pending.Commit();
        }

        Assert.Equal("new", File.ReadAllText(Full("run.sh")));
        Assert.Equal(Program, File.GetUnixFileMode(Full("run.sh")));
    }

    [Fact]
    public void AFileMarkedExecutableGetsTheExecuteBitsOfItsOwnerAndGroupOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Files have no execute bit on Windows.");
        using (var pending = _files.Create(_server, "game", 1, overwrite: false, expectedVersion: null))
        {
            pending.Executable = true;
            pending.Content.Write("x"u8);
            pending.Commit();
        }

        var mode = File.GetUnixFileMode(Full("game"));
        Assert.True(mode.HasFlag(UnixFileMode.UserExecute));
        Assert.False(mode.HasFlag(UnixFileMode.OtherExecute));
    }

    private Task Progress(string stage, double? percent) => Task.CompletedTask;

    private string Full(string path) => Path.Combine(_server.Directory, path.Replace('/', Path.DirectorySeparatorChar));

    private void Write(string path, string content, UnixFileMode mode)
    {
        var full = Full(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(full, mode);
        }
    }
}
