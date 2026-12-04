using System.Formats.Tar;
using System.IO.Compression;
using Pulsar.Agent.Core.Processes;

namespace Pulsar.Agent.Linux.Tests;

/// <summary>Valve's Linux SteamCMD download: only its known files, each with the SHA-256 Pulsar knows.</summary>
public sealed class SteamCmdBootstrapperTests
{
    [LinuxFact]
    public void AFileThatDiffersFromValvesIsRefused()
    {
        var download = Tarball(writer =>
        {
            foreach (var (name, _, _) in LinuxSteamCmdBootstrapper.KnownFiles)
            {
                Add(writer, name, "not Valve's");
            }
        });

        var refused = Assert.Throws<GameProcessException>(() => LinuxSteamCmdBootstrapper.Extract(download));

        Assert.Equal("steamcmd.untrusted", refused.Code);
    }

    [LinuxFact]
    public void ALinkIsNeverReadAsAFile()
    {
        var download = Tarball(writer =>
            writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "linux32/steamcmd") { LinkName = "/etc/shadow" }));

        var refused = Assert.Throws<GameProcessException>(() => LinuxSteamCmdBootstrapper.Extract(download));

        Assert.Equal("steamcmd.untrusted", refused.Code);
        Assert.Contains("has no linux32/steamcmd", refused.Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void AFileTwiceIsRefused()
    {
        var download = Tarball(writer =>
        {
            Add(writer, "steamcmd.sh", "one");
            Add(writer, "./steamcmd.sh", "two");
        });

        Assert.Equal("steamcmd.untrusted", Assert.Throws<GameProcessException>(() => LinuxSteamCmdBootstrapper.Extract(download)).Code);
    }

    [LinuxFact]
    public void WhatIsNotATarballIsADownloadFailure()
    {
        var refused = Assert.Throws<GameProcessException>(() => LinuxSteamCmdBootstrapper.Extract("<html>not found</html>"u8.ToArray()));

        Assert.Equal("steamcmd.download_failed", refused.Code);
    }

    /// <summary>Valve's own download, when the machine has it (PULSAR_STEAMCMD_TARBALL): every file is the one Pulsar knows.</summary>
    [LinuxFact]
    public void ValvesDownloadIsAccepted()
    {
        if (Environment.GetEnvironmentVariable("PULSAR_STEAMCMD_TARBALL") is not { Length: > 0 } path || !File.Exists(path))
        {
            return;
        }

        var files = LinuxSteamCmdBootstrapper.Extract(File.ReadAllBytes(path));

        Assert.Equal(LinuxSteamCmdBootstrapper.KnownFiles.Select(f => f.Name), files.Select(f => f.Name));
    }

    /// <summary>
    /// A kept file cut short by a power cut, or damaged on the disk, is downloaded again (audit of 1.1.4: every install on
    /// the node failed until someone deleted it by hand). With Valve's own download (PULSAR_STEAMCMD_TARBALL).
    /// </summary>
    [LinuxFact]
    public async Task AKeptFileThatIsDamagedIsDownloadedAgainNotRefusedForGood()
    {
        if (Environment.GetEnvironmentVariable("PULSAR_STEAMCMD_TARBALL") is not { Length: > 0 } path || !File.Exists(path))
        {
            return;
        }

        var paths = new Pulsar.Agent.Core.AgentPaths(LinuxOnly.NewFolder());
        var downloads = 0;
        using var bootstrapper = new LinuxSteamCmdBootstrapper(paths, Microsoft.Extensions.Logging.Abstractions.NullLogger<LinuxSteamCmdBootstrapper>.Instance)
        {
            Download = _ =>
            {
                downloads++;
                return Task.FromResult(File.ReadAllBytes(path));
            },
        };
        var files = await bootstrapper.GetFilesAsync(TestContext.Current.CancellationToken);
        await bootstrapper.GetFilesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, downloads); // kept, and checked each time

        File.WriteAllBytes(files[0].Source, []);
        var again = await bootstrapper.GetFilesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, downloads);
        Assert.True(new FileInfo(again[0].Source).Length > 0);
        Assert.Empty(Directory.GetFiles(paths.SteamCmdDirectory, "*.download"));
    }

    private static byte[] Tarball(Action<TarWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            write(writer);
        }

        return buffer.ToArray();
    }

    private static void Add(TarWriter writer, string name, string content) =>
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)) });
}
