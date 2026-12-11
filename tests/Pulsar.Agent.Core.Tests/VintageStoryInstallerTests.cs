using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Servers;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Tests;

// The game lists only an MD5 for its archives, which the tests compute as its list would.
#pragma warning disable CA5351

/// <summary>Vintage Story's server (Pulsar 1.1.9) against a fake of the game's version list and download host.</summary>
public sealed class VintageStoryInstallerTests : IDisposable
{
    private const string Versions = "https://api.vintagestory.at/stable.json";

    private readonly string _root = Directory.CreateTempSubdirectory("pulsar-vintagestory-").FullName;
    private readonly FakeHttp _http = new();
    private readonly Dictionary<string, object> _listed = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task TheHighestStableVersionIsUnpackedIntoTheServersFolder()
    {
        Publish("1.21.6", Server("1.21.6"));
        Publish("1.22.7", Server("1.22.7"));

        var version = await InstallAsync(null);

        Assert.Equal("1.22.7", version);
        Assert.Equal("server 1.22.7", File.ReadAllText(Path.Combine(_root, "VintagestoryServer.exe")));
        Assert.True(File.Exists(Path.Combine(_root, "assets", "game", "blocks.json")));
        Assert.StartsWith("1.22.7\n", File.ReadAllText(Path.Combine(_root, ".pulsar", "vintagestory.txt")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSameVersionIsNotDownloadedAgainAndAnUpdateLeavesTheGamesDataAlone()
    {
        Publish("1.22.6", Server("1.22.6", ("Lib/old.dll", "old")));
        await InstallAsync("latest");
        Directory.CreateDirectory(Path.Combine(_root, "data", "Saves"));
        File.WriteAllText(Path.Combine(_root, "data", "Saves", "default.vcdbs"), "the world");
        File.WriteAllText(Path.Combine(_root, "data", "serverconfig.json"), "{}");
        _http.Requested.Clear();

        await InstallAsync("latest");
        Assert.DoesNotContain(_http.Requested, r => r.EndsWith(".zip", StringComparison.Ordinal));

        Publish("1.22.7", Server("1.22.7"));
        Assert.Equal("1.22.7", await InstallAsync("latest"));
        Assert.Equal("server 1.22.7", File.ReadAllText(Path.Combine(_root, "VintagestoryServer.exe")));
        Assert.False(File.Exists(Path.Combine(_root, "Lib", "old.dll"))); // the previous version's own file
        Assert.Equal("the world", File.ReadAllText(Path.Combine(_root, "data", "Saves", "default.vcdbs")));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(_root, "data", "serverconfig.json")));
    }

    [Fact]
    public async Task AChosenVersionIsInstalledAndAnUnlistedOneIsRefused()
    {
        Publish("1.21.6", Server("1.21.6"));
        Publish("1.22.7", Server("1.22.7"));

        Assert.Equal("1.21.6", await InstallAsync("1.21.6"));
        Assert.Equal("server 1.21.6", File.ReadAllText(Path.Combine(_root, "VintagestoryServer.exe")));

        Assert.Equal("vintagestory.no_version", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync("1.20.0"))).Code);
        Assert.Equal("vintagestory.no_version", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync("1.22.7; rm"))).Code);
    }

    [Fact]
    public async Task AnUpdateCheckComparesTheInstalledVersionWithTheLatest()
    {
        Publish("1.22.6", Server("1.22.6"));
        Assert.Equal(new GameBuild(null, "1.22.6", true), await Installer().CheckAsync(_root, "latest", CancellationToken.None));

        await InstallAsync("latest");
        Assert.Equal(new GameBuild("1.22.6", "1.22.6", false), await Installer().CheckAsync(_root, "latest", CancellationToken.None));

        Publish("1.22.7", Server("1.22.7"));
        Assert.Equal(new GameBuild("1.22.6", "1.22.7", true), await Installer().CheckAsync(_root, "latest", CancellationToken.None));
    }

    [Fact]
    public async Task ADownloadThatIsNotWhatTheGameListsIsRefused()
    {
        Publish("1.22.7", Server("1.22.7"), md5: Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes("something else"))));

        var failure = await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(null));

        Assert.Equal("vintagestory.checksum_mismatch", failure.Code);
        Assert.False(File.Exists(Path.Combine(_root, "VintagestoryServer.exe")));
    }

    [Theory]
    [InlineData("https://example.com/gamefiles/stable/vs_server_win-x64_1.22.7.zip")]
    [InlineData("http://cdn.vintagestory.at/gamefiles/stable/vs_server_win-x64_1.22.7.zip")]
    [InlineData("https://cdn.vintagestory.at/gamefiles/unstable/vs_server_win-x64_1.22.7.zip")]
    [InlineData("https://cdn.vintagestory.at/gamefiles/stable/vs_client_win-x64_1.22.7.zip")]
    public async Task AnArchiveFromAnotherAddressIsNotDownloaded(string url)
    {
        Publish("1.22.7", Server("1.22.7"), url: url);

        var failure = await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(null));

        Assert.Equal("vintagestory.no_version", failure.Code);
        Assert.DoesNotContain(url, _http.Requested);
    }

    [Theory]
    [InlineData("../outside.dll")]
    [InlineData("data/serverconfig.json")]
    [InlineData("Data/Saves/default.vcdbs")]
    [InlineData(".pulsar/vintagestory.txt")]
    [InlineData(".PULSAR/steamcmd/steamcmd.exe")]
    [InlineData("PULSAR~1/x.dll")]
    [InlineData("C:/outside.dll")]
    public async Task AnArchiveThatReachesOutsideTheServersOwnFilesIsRefused(string entry)
    {
        Publish("1.22.7", Zip(("VintagestoryServer.exe", "server"), (entry, "x")));

        var failure = await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(null));

        Assert.Equal("vintagestory.bad_archive", failure.Code);
        Assert.False(File.Exists(Path.Combine(_root, "VintagestoryServer.exe")));
    }

    [Fact]
    public async Task ALinuxNodeTakesTheLinuxTarballAndItsProgramIsExecutable()
    {
        var tarball = TestTars.TarGz(TestTars.File("./VintagestoryServer", "linux server", TestTars.Program), TestTars.Folder("./Lib"),
            TestTars.File("./Lib/lib.so", "lib"), TestTars.File("./server.sh", "#!/bin/sh", TestTars.Program));
        Publish("1.22.7", Server("1.22.7"), linux: tarball);
        var files = new ExecutableFiles();
        var installer = new VintageStoryInstaller(files, _http, ManifestValidator.LinuxX64);

        Assert.Equal("1.22.7", await installer.InstallAsync(_root, null, (_, _) => Task.CompletedTask, CancellationToken.None));

        Assert.Equal("linux server", File.ReadAllText(Path.Combine(_root, "VintagestoryServer")));
        Assert.Equal(["VintagestoryServer", "server.sh"], files.Executables);
        Assert.Contains("https://cdn.vintagestory.at/gamefiles/stable/vs_server_linux-x64_1.22.7.tar.gz", _http.Requested);
        Assert.DoesNotContain(_http.Requested, r => r.EndsWith(".zip", StringComparison.Ordinal));
    }

    private VintageStoryInstaller Installer() => new(new DirectServerFiles(), _http);

    private Task<string> InstallAsync(string? version) => Installer().InstallAsync(_root, version, (_, _) => Task.CompletedTask, CancellationToken.None);

    /// <summary>The game's list with <paramref name="version"/> in it (the list is written newest first).</summary>
    private void Publish(string version, byte[] zip, string? md5 = null, string? url = null, byte[]? linux = null)
    {
        var windowsName = $"vs_server_win-x64_{version}.zip";
        var linuxName = $"vs_server_linux-x64_{version}.tar.gz";
        var windowsUrl = url ?? $"https://cdn.vintagestory.at/gamefiles/stable/{windowsName}";
        var linuxUrl = $"https://cdn.vintagestory.at/gamefiles/stable/{linuxName}";
        _listed[version] = new Dictionary<string, object>
        {
            ["windowsserver"] = new { filename = windowsName, filesize = "51.4 MB", md5 = md5 ?? Convert.ToHexStringLower(MD5.HashData(zip)), urls = new { cdn = windowsUrl } },
            ["linuxserver"] = new { filename = linuxName, filesize = "51.4 MB", md5 = Convert.ToHexStringLower(MD5.HashData(linux ?? [])), urls = new { cdn = linuxUrl } },
        };
        var list = _listed.OrderByDescending(v => Version.Parse(v.Key)).ToDictionary(v => v.Key, v => v.Value);
        _http.Routes[Versions] = () => Ok(JsonSerializer.SerializeToUtf8Bytes(list));
        _http.Routes[windowsUrl] = () => Ok(zip);
        if (linux is not null)
        {
            _http.Routes[linuxUrl] = () => Ok(linux);
        }
    }

    private static byte[] Server(string version, params (string Path, string Content)[] more) =>
        Zip([("VintagestoryServer.exe", $"server {version}"), ("VintagestoryServer.dll", "dll"), ("assets/game/blocks.json", "{}"), ("Mods/VSEssentials.dll", "mod"),
            .. more]);

    private static byte[] Zip(params (string Path, string Content)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var entry = new StreamWriter(zip.CreateEntry(path).Open());
                entry.Write(content);
            }
        }

        return buffer.ToArray();
    }

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private sealed class FakeHttp : HttpMessageHandler
    {
        public Dictionary<string, Func<HttpResponseMessage>> Routes { get; } = [];

        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.OriginalString;
            Requested.Add(url);
            return Task.FromResult(Routes.TryGetValue(url, out var route) ? route() : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
