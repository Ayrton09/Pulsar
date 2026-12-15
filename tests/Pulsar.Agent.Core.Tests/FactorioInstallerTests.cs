using System.Diagnostics;
using System.Formats.Tar;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Servers;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Tests;

/// <summary>
/// Factorio's headless server (Pulsar 1.2.0) against a fake of the game's site: its latest versions, its list of
/// checksums and its download address, which redirects to its download host. The archives are plain tars the tests
/// "decompress" by copying, except the one that uses the node's real xz.
/// </summary>
public sealed class FactorioInstallerTests : IDisposable
{
    private const string Releases = "https://factorio.com/api/latest-releases";
    private const string Sums = "https://factorio.com/download/sha256sums/";

    private readonly string _root = Directory.CreateTempSubdirectory("pulsar-factorio-").FullName;
    private readonly FakeHttp _http = new();
    private readonly List<string> _sums = [];
    private readonly List<IReadOnlyList<string>> _runs = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task TheLatestStableVersionIsUnpackedWithoutItsTopFolderAndItsProgramIsExecutable()
    {
        Publish("2.1.25", Server("2.1.25"));
        Latest("2.1.25", experimental: "2.1.27");
        var files = new ExecutableFiles();

        var version = await Installer(files).InstallAsync(_root, null, spaceAge: false, (_, _) => Task.CompletedTask, CancellationToken.None);

        Assert.Equal("2.1.25", version);
        Assert.Equal("server 2.1.25", File.ReadAllText(Path.Combine(_root, "bin", "x64", "factorio")));
        Assert.True(File.Exists(Path.Combine(_root, "data", "server-settings.example.json")));
        Assert.True(File.Exists(Path.Combine(_root, "config-path.cfg")));
        Assert.False(Directory.Exists(Path.Combine(_root, "factorio")));
        Assert.Equal(["bin/x64/factorio"], files.Executables);
        Assert.StartsWith("2.1.25\n", File.ReadAllText(Path.Combine(_root, ".pulsar", "factorio.txt")), StringComparison.Ordinal);
        // Taken from the download host the site's address sends to.
        Assert.Contains("https://factorio.com/get-download/2.1.25/headless/linux64", _http.Requested);
        Assert.Contains(_http.Requested, r => r.StartsWith("https://dl.factorio.com/releases/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AServerWithNoSaveGetsTheModsListAsChosenThenAFirstWorld()
    {
        Publish("2.1.25", Server("2.1.25"));
        Latest("2.1.25");

        await InstallAsync(null, spaceAge: false);

        Assert.Equal([["--create", "saves/world.zip"]], _runs);
        using var list = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "mods", "mod-list.json")));
        var mods = list.RootElement.GetProperty("mods").EnumerateArray().ToDictionary(m => m.GetProperty("name").GetString()!, m => m.GetProperty("enabled").GetBoolean());
        Assert.Equal(new Dictionary<string, bool>
        {
            ["base"] = true,
            ["elevated-rails"] = false,
            ["quality"] = false,
            ["recycler"] = false,
            ["space-age"] = false,
        }, mods);

        var expansion = JsonDocument.Parse(FactorioInstaller.ModList(spaceAge: true));
        Assert.All(expansion.RootElement.GetProperty("mods").EnumerateArray(), m => Assert.True(m.GetProperty("enabled").GetBoolean()));
    }

    [Fact]
    public async Task AServerWithASaveOrItsOwnModsListKeepsThem()
    {
        Publish("2.1.25", Server("2.1.25"));
        Latest("2.1.25");
        Directory.CreateDirectory(Path.Combine(_root, "mods"));
        File.WriteAllText(Path.Combine(_root, "mods", "mod-list.json"), "the admin's");

        await InstallAsync(null, spaceAge: true);
        Assert.Equal("the admin's", File.ReadAllText(Path.Combine(_root, "mods", "mod-list.json")));
        Assert.Single(_runs); // still no save: one is made

        Directory.CreateDirectory(Path.Combine(_root, "saves"));
        File.WriteAllText(Path.Combine(_root, "saves", "uploaded.zip"), "a save");
        _runs.Clear();
        await InstallAsync(null, spaceAge: true);
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task WithoutAWayToRunTheGameAServerWithNoSaveFails()
    {
        Publish("2.1.25", Server("2.1.25"));
        Latest("2.1.25");
        var installer = new FactorioInstaller(new DirectServerFiles(), _http, run: null) { Decompress = Copy };

        var failure = await Assert.ThrowsAsync<GameProcessException>(() =>
            installer.InstallAsync(_root, null, spaceAge: false, (_, _) => Task.CompletedTask, CancellationToken.None));

        Assert.Equal("factorio.unavailable", failure.Code);
        Assert.True(File.Exists(Path.Combine(_root, "bin", "x64", "factorio"))); // installed; only the world is missing
    }

    [Fact]
    public async Task AWorldStillToBeMadeRunsTheProgramThisInstallChecked()
    {
        Publish("2.1.25", Server("2.1.25"));
        Latest("2.1.25");
        var installer = new FactorioInstaller(new DirectServerFiles(), _http, run: null) { Decompress = Copy };
        await Assert.ThrowsAsync<GameProcessException>(() =>
            installer.InstallAsync(_root, null, spaceAge: false, (_, _) => Task.CompletedTask, CancellationToken.None));
        // The server's account replaces the program, keeping the marker that says the version is installed.
        File.WriteAllText(Path.Combine(_root, "bin", "x64", "factorio"), "someone else's");
        _http.Requested.Clear();

        await InstallAsync(null);

        Assert.Equal("server 2.1.25", File.ReadAllText(Path.Combine(_root, "bin", "x64", "factorio")));
        Assert.Contains("https://factorio.com/get-download/2.1.25/headless/linux64", _http.Requested);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task AMarkerThatListsTheServersOwnFilesRemovesNoneOfThem()
    {
        Publish("2.1.24", Server("2.1.24"));
        Latest("2.1.24");
        Directory.CreateDirectory(Path.Combine(_root, "saves"));
        File.WriteAllText(Path.Combine(_root, "saves", "world.zip"), "the world");
        File.WriteAllText(Path.Combine(_root, "server-settings.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_root, ".pulsar"));
        File.WriteAllText(Path.Combine(_root, ".pulsar", "factorio.txt"),
            "2.1.23\nsaves/world.zip\nserver-settings.json\n../outside\n/etc/passwd\nbin/../saves/world.zip\n");

        await InstallAsync(null);

        Assert.Equal("the world", File.ReadAllText(Path.Combine(_root, "saves", "world.zip")));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(_root, "server-settings.json")));
    }

    [Fact]
    public async Task TheSameVersionIsNotDownloadedAgainAndAnUpdateLeavesTheServersOwnFilesAlone()
    {
        Publish("2.1.24", Server("2.1.24", ("factorio/data/old.lua", "old")));
        Latest("2.1.24");
        await InstallAsync("latest");
        File.WriteAllText(Path.Combine(_root, "server-settings.json"), "{}");
        File.WriteAllText(Path.Combine(_root, "server-adminlist.json"), "[]");
        Directory.CreateDirectory(Path.Combine(_root, "saves"));
        File.WriteAllText(Path.Combine(_root, "saves", "world.zip"), "the world");
        _http.Requested.Clear();

        await InstallAsync("latest");
        Assert.DoesNotContain(_http.Requested, r => r.Contains("get-download", StringComparison.Ordinal));

        Publish("2.1.25", Server("2.1.25"));
        Latest("2.1.25");
        Assert.Equal("2.1.25", await InstallAsync("latest"));
        Assert.Equal("server 2.1.25", File.ReadAllText(Path.Combine(_root, "bin", "x64", "factorio")));
        Assert.False(File.Exists(Path.Combine(_root, "data", "old.lua"))); // the previous version's own file
        Assert.Equal("the world", File.ReadAllText(Path.Combine(_root, "saves", "world.zip")));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(_root, "server-settings.json")));
        Assert.Equal("[]", File.ReadAllText(Path.Combine(_root, "server-adminlist.json")));
    }

    [Fact]
    public async Task AChosenVersionIsInstalledAndAnUnlistedOrMalformedOneIsRefused()
    {
        Publish("2.1.24", Server("2.1.24"));
        Publish("2.1.25", Server("2.1.25"));
        Latest("2.1.25");

        Assert.Equal("2.1.24", await InstallAsync("2.1.24"));
        Assert.Equal("server 2.1.24", File.ReadAllText(Path.Combine(_root, "bin", "x64", "factorio")));

        Assert.Equal("factorio.no_version", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync("2.0.1"))).Code);
        Assert.Equal("factorio.no_version", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync("2.1.25/../x"))).Code);
    }

    [Fact]
    public async Task AnUpdateCheckComparesTheInstalledVersionWithTheLatestStableOne()
    {
        Publish("2.1.24", Server("2.1.24"));
        Latest("2.1.24");
        Assert.Equal(new GameBuild(null, "2.1.24", true), await Installer().CheckAsync(_root, "latest", CancellationToken.None));

        await InstallAsync("latest");
        Assert.Equal(new GameBuild("2.1.24", "2.1.24", false), await Installer().CheckAsync(_root, "latest", CancellationToken.None));

        Latest("2.1.25", experimental: "2.1.27");
        Assert.Equal(new GameBuild("2.1.24", "2.1.25", true), await Installer().CheckAsync(_root, "latest", CancellationToken.None));
        Assert.Equal(new GameBuild("2.1.24", "2.1.24", false), await Installer().CheckAsync(_root, "2.1.24", CancellationToken.None));
    }

    [Fact]
    public async Task ADownloadThatIsNotWhatTheSiteListsIsRefused()
    {
        Publish("2.1.25", Server("2.1.25"), sha256: Convert.ToHexStringLower(SHA256.HashData("something else"u8)));
        Latest("2.1.25");

        var failure = await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(null));

        Assert.Equal("factorio.checksum_mismatch", failure.Code);
        Assert.False(File.Exists(Path.Combine(_root, "bin", "x64", "factorio")));
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task ARedirectToAnotherHostIsNotFollowed()
    {
        Publish("2.1.25", Server("2.1.25"), redirect: "https://example.com/factorio-headless_linux_2.1.25.tar.xz");
        Latest("2.1.25");

        var failure = await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(null));

        Assert.Equal("factorio.untrusted_host", failure.Code);
        Assert.DoesNotContain("https://example.com/factorio-headless_linux_2.1.25.tar.xz", _http.Requested);
    }

    [Fact]
    public async Task AStableVersionOfAnotherShapeIsRefused()
    {
        Latest("2.1.25\nrm");

        Assert.Equal("factorio.no_version", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(null))).Code);
    }

    [Theory]
    [InlineData("factorio/../outside")]
    [InlineData("factorio/saves/world.zip")]
    [InlineData("factorio/mods/mod-list.json")]
    [InlineData("factorio/server-settings.json")]
    [InlineData("factorio/config/config.ini")]
    [InlineData("factorio/.pulsar/factorio.txt")]
    [InlineData("other/bin/x64/factorio")]
    [InlineData("data/base/info.json")]
    public async Task AnArchiveThatReachesOutsideTheGamesOwnFilesIsRefused(string entry)
    {
        Publish("2.1.25", TestTars.Tar(TestTars.File("factorio/bin/x64/factorio", "server", TestTars.Program), TestTars.File(entry, "x")));
        Latest("2.1.25");

        var failure = await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(null));

        Assert.Equal("factorio.bad_archive", failure.Code);
        Assert.False(File.Exists(Path.Combine(_root, "bin", "x64", "factorio")));
    }

    [Fact]
    public async Task AnArchiveWithALinkIsRefused()
    {
        Publish("2.1.25", TestTars.Tar(TestTars.File("factorio/bin/x64/factorio", "server", TestTars.Program),
            new PaxTarEntry(TarEntryType.SymbolicLink, "factorio/data/link") { LinkName = "/etc" }));
        Latest("2.1.25");

        Assert.Equal("factorio.bad_archive", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(null))).Code);
    }

    [Fact]
    public async Task TheNodesXzDecompressesTheArchive()
    {
        Assert.SkipUnless(XzPath() is not null, "This machine has no xz in its system folders.");
        var tar = Server("2.1.25");
        Publish("2.1.25", Xz(tar));
        Latest("2.1.25");
        var installer = new FactorioInstaller(new DirectServerFiles(), _http, Run);

        Assert.Equal("2.1.25", await installer.InstallAsync(_root, null, spaceAge: false, (_, _) => Task.CompletedTask, CancellationToken.None));
        Assert.Equal("server 2.1.25", File.ReadAllText(Path.Combine(_root, "bin", "x64", "factorio")));

        // Something that is not xz fails as a bad archive.
        Publish("2.1.26", tar);
        Latest("2.1.26");
        Assert.Equal("factorio.bad_archive", (await Assert.ThrowsAsync<GameProcessException>(() =>
            installer.InstallAsync(_root, null, spaceAge: false, (_, _) => Task.CompletedTask, CancellationToken.None))).Code);
    }

    private FactorioInstaller Installer(IServerFiles? files = null) => new(files ?? new DirectServerFiles(), _http, Run) { Decompress = Copy };

    private Task<string> InstallAsync(string? version, bool spaceAge = false) =>
        Installer().InstallAsync(_root, version, spaceAge, (_, _) => Task.CompletedTask, CancellationToken.None);

    private Task Run(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        _runs.Add(arguments);
        return Task.CompletedTask;
    }

    private static Task Copy(Stream archive, Stream tar, CancellationToken cancellationToken) => archive.CopyToAsync(tar, cancellationToken);

    private void Latest(string stable, string? experimental = null) =>
        _http.Routes[Releases] = () => Ok(JsonSerializer.SerializeToUtf8Bytes(new
        {
            experimental = new { alpha = experimental ?? stable, headless = experimental ?? stable },
            stable = new { alpha = stable, headless = stable },
        }));

    /// <summary>The version's archive, listed with its checksum, behind the site's address and its download host.</summary>
    private void Publish(string version, byte[] archive, string? sha256 = null, string? redirect = null)
    {
        var name = $"factorio-headless_linux_{version}.tar.xz";
        var host = $"https://dl.factorio.com/releases/{version}_abc/{name}?secure=x,1";
        _sums.Add($"{sha256 ?? Convert.ToHexStringLower(SHA256.HashData(archive))}  {name}");
        _sums.Add($"{Convert.ToHexStringLower(SHA256.HashData("arm"u8))}  factorio-headless_linux-arm64_{version}.tar.xz");
        var sums = string.Join("\n", _sums) + "\n";
        _http.Routes[Sums] = () => Ok(Encoding.UTF8.GetBytes(sums));
        _http.Routes[$"https://factorio.com/get-download/{version}/headless/linux64"] = () =>
            new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(redirect ?? host) } };
        _http.Routes[host] = () => Ok(archive);
    }

    private static byte[] Server(string version, params (string Path, string Content)[] more) =>
        TestTars.Tar([
            TestTars.Folder("factorio/"), TestTars.Folder("factorio/bin/"), TestTars.Folder("factorio/bin/x64/"),
            TestTars.File("factorio/bin/x64/factorio", $"server {version}", TestTars.Program),
            TestTars.File("factorio/config-path.cfg", "config-path=__PATH__executable__/../../config"),
            TestTars.Folder("factorio/data/"), TestTars.File("factorio/data/server-settings.example.json", "{}"),
            TestTars.File("factorio/data/base/info.json", "{}"),
            .. more.Select(m => TestTars.File(m.Path, m.Content)),
        ]);

    private static readonly string[] s_xzPaths = ["/usr/bin/xz", "/bin/xz"];

    private static string? XzPath() => s_xzPaths.FirstOrDefault(File.Exists);

    private static byte[] Xz(byte[] tar)
    {
        using var process = Process.Start(new ProcessStartInfo(XzPath()!, "--compress --stdout")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        var output = new MemoryStream();
        var read = process.StandardOutput.BaseStream.CopyToAsync(output);
        process.StandardInput.BaseStream.Write(tar);
        process.StandardInput.Close();
        read.Wait();
        process.WaitForExit();
        return output.ToArray();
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
