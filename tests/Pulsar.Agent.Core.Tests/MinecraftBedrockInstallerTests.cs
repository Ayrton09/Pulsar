using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Servers;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Tests;

/// <summary>Minecraft: Bedrock Edition's server from Mojang (1.0.8), accepted only signed by Microsoft.</summary>
public sealed class MinecraftBedrockInstallerTests : IDisposable
{
    private const string Links = "https://net-secondary.web.minecraft-services.net/api/v1.0/download/links";
    private const string Latest = "https://www.minecraft.net/bedrockdedicatedserver/bin-win/bedrock-server-1.26.52.3.zip";
    private const string Preview = "https://www.minecraft.net/bedrockdedicatedserver/bin-win-preview/bedrock-server-1.26.70.26.zip";

    private readonly string _root = Directory.CreateTempSubdirectory("pulsar-bedrock-").FullName;
    private readonly FakeHttp _http = new();
    private readonly FakeSignatures _signatures = new();
    private readonly List<string> _stages = [];

    public MinecraftBedrockInstallerTests()
    {
        _http.Routes[Links] = () => Ok(LinksTo(Latest));
        _http.Routes[Latest] = () => Ok(Archive(("bedrock_server.exe", "server 1.26.52.3"), ("server.properties", "server-name=Dedicated Server\n"),
            ("allowlist.json", "[]"), ("behavior_packs/vanilla/manifest.json", "{}"), ("config/default/", null)));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task InstallsTheLatestReleaseOnceItsServerIsSignedByMicrosoft()
    {
        await InstallAsync("latest");

        Assert.Equal("server 1.26.52.3", File.ReadAllText(Path.Combine(_root, "bedrock_server.exe")));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(_root, "behavior_packs", "vanilla", "manifest.json")));
        Assert.Equal("1.26.52.3", File.ReadAllText(Path.Combine(_root, ".pulsar", "bedrock-version.txt")));
        // Checked on the copy that is then put in the server's folder, and as Microsoft's.
        var (path, organization) = Assert.Single(_signatures.Checked);
        Assert.Equal("Microsoft Corporation", organization);
        Assert.False(File.Exists(path)); // the checked copy is gone
        Assert.Equal(["preparing", "downloading", "verifying", "installing"], _stages.Distinct());
    }

    [Fact]
    public async Task AServerNotSignedByMicrosoftIsNotInstalled()
    {
        _signatures.Signed = false;

        var error = await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync("latest"));

        Assert.Equal("bedrock.untrusted", error.Code);
        Assert.False(File.Exists(Path.Combine(_root, "bedrock_server.exe")));
        Assert.False(File.Exists(Path.Combine(_root, "server.properties")));
    }

    [Fact]
    public async Task AnUpdateKeepsTheServersSettingsAndTheSameVersionIsNotDownloadedAgain()
    {
        await InstallAsync("latest");
        File.WriteAllText(Path.Combine(_root, "server.properties"), "server-name=Ours\n");
        File.WriteAllText(Path.Combine(_root, "allowlist.json"), "[{\"name\":\"Steve\"}]");
        _http.Requested.Clear();

        await InstallAsync("latest");
        Assert.DoesNotContain(Latest, _http.Requested); // the same version: nothing downloaded

        const string next = "https://www.minecraft.net/bedrockdedicatedserver/bin-win/bedrock-server-1.26.60.1.zip";
        _http.Routes[Links] = () => Ok(LinksTo(next));
        _http.Routes[next] = () => Ok(Archive(("bedrock_server.exe", "server 1.26.60.1"), ("server.properties", "server-name=Dedicated Server\n"),
            ("allowlist.json", "[]")));
        await InstallAsync("latest");

        Assert.Equal("server 1.26.60.1", File.ReadAllText(Path.Combine(_root, "bedrock_server.exe")));
        Assert.Equal("server-name=Ours\n", File.ReadAllText(Path.Combine(_root, "server.properties")));
        Assert.Equal("[{\"name\":\"Steve\"}]", File.ReadAllText(Path.Combine(_root, "allowlist.json")));
        Assert.Equal("1.26.60.1", File.ReadAllText(Path.Combine(_root, ".pulsar", "bedrock-version.txt")));
    }

    [Fact]
    public async Task PreviewFollowsMojangsLatestPreviewBuild()
    {
        _http.Routes[Preview] = () => Ok(Archive(("bedrock_server.exe", "server 1.26.70.26")));

        await InstallAsync("preview");

        Assert.Equal("server 1.26.70.26", File.ReadAllText(Path.Combine(_root, "bedrock_server.exe")));
        Assert.Equal("1.26.70.26", File.ReadAllText(Path.Combine(_root, ".pulsar", "bedrock-version.txt")));
        Assert.DoesNotContain(Latest, _http.Requested);
    }

    [Fact]
    public async Task AChosenVersionIsTakenFromMojangsAddressForIt()
    {
        const string chosen = "https://www.minecraft.net/bedrockdedicatedserver/bin-win/bedrock-server-1.21.50.07.zip";
        _http.Routes[chosen] = () => Ok(Archive(("bedrock_server.exe", "server 1.21.50.07")));

        await InstallAsync("1.21.50.07");

        Assert.DoesNotContain(Links, _http.Requested);
        Assert.Equal("server 1.21.50.07", File.ReadAllText(Path.Combine(_root, "bedrock_server.exe")));
        Assert.Equal("bedrock.unknown_version", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync("1.21; x"))).Code);
    }

    [Theory]
    [InlineData("https://www.minecraft.net/bedrockdedicatedserver/bin-linux/bedrock-server-1.26.52.3.zip")]
    [InlineData("https://example.com/bedrockdedicatedserver/bin-win/bedrock-server-1.26.52.3.zip")]
    [InlineData("http://www.minecraft.net/bedrockdedicatedserver/bin-win/bedrock-server-1.26.52.3.zip")]
    [InlineData("https://www.minecraft.net/bedrockdedicatedserver/bin-win/bedrock-server-1.26.52.3.zip?x=1")]
    public async Task OnlyMojangsWindowsDownloadsAreTakenFromItsList(string link)
    {
        _http.Routes[Links] = () => Ok(LinksTo(link));

        var error = await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync("latest"));

        Assert.Equal("bedrock.unexpected_link", error.Code);
        Assert.DoesNotContain(link, _http.Requested);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData(".pulsar/bedrock-version.txt")]
    [InlineData("PULSAR~1/steamcmd/steamcmd.exe")]
    [InlineData("Bedrock_Server.exe")] // a second executable Windows would write over the checked one
    [InlineData("C:/Windows/evil.dll")]
    public async Task AnArchiveWithAnEntryOutsideTheServersFilesIsRefusedWhole(string entry)
    {
        _http.Routes[Latest] = () => Ok(Archive(("bedrock_server.exe", "server"), (entry, "planted")));

        var error = await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync("latest"));

        Assert.Equal("bedrock.bad_archive", error.Code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public async Task AnArchiveWithoutTheServerIsRefused()
    {
        _http.Routes[Latest] = () => Ok(Archive(("server.properties", "x")));

        Assert.Equal("bedrock.bad_archive", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync("latest"))).Code);
    }

    [Fact]
    public async Task AnUpdateCheckComparesTheRecordedVersionWithMojangsLatest()
    {
        Assert.Equal(new GameBuild(null, "1.26.52.3", true), await CheckAsync("latest"));

        await InstallAsync("latest");
        _http.Requested.Clear();
        Assert.Equal(new GameBuild("1.26.52.3", "1.26.52.3", false), await CheckAsync("latest"));
        Assert.DoesNotContain(Latest, _http.Requested); // nothing downloaded

        _http.Routes[Links] = () => Ok(LinksTo("https://www.minecraft.net/bedrockdedicatedserver/bin-win/bedrock-server-1.26.60.1.zip"));
        Assert.Equal(new GameBuild("1.26.52.3", "1.26.60.1", true), await CheckAsync("latest"));
        // A chosen version is what an update installs: Mojang is not asked.
        _http.Requested.Clear();
        Assert.Equal(new GameBuild("1.26.52.3", "1.26.52.3", false), await CheckAsync("1.26.52.3"));
        Assert.Empty(_http.Requested);
    }

    [Fact]
    public async Task ACheckThatCannotReachMojangFails()
    {
        _http.Routes.Remove(Links);

        var error = await Assert.ThrowsAsync<GameProcessException>(() => CheckAsync("latest"));

        Assert.StartsWith("bedrock.", error.Code, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALinuxNodeTakesTheLinuxBuildWhichHasNoSignatureToCheck()
    {
        const string Linux = "https://www.minecraft.net/bedrockdedicatedserver/bin-linux/bedrock-server-1.26.52.3.zip";
        _http.Routes[Linux] = () => Ok(Archive(("bedrock_server", "linux server"), ("server.properties", "server-name=Dedicated Server\n")));
        File.WriteAllText(Path.Combine(_root, "server.properties"), "server-name=Mine\n");
        var files = new ExecutableFiles();
        var installer = new MinecraftBedrockInstaller(files, _http, signatures: null, ManifestValidator.LinuxX64) { StallTimeout = TimeSpan.FromSeconds(5) };

        await installer.InstallAsync(_root, "latest", (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        Assert.Equal("linux server", File.ReadAllText(Path.Combine(_root, "bedrock_server")));
        Assert.Equal("server-name=Mine\n", File.ReadAllText(Path.Combine(_root, "server.properties"))); // the server's own settings
        Assert.Equal(["bedrock_server"], files.Executables);
        Assert.DoesNotContain(Latest, _http.Requested);
        Assert.Empty(_signatures.Checked);
        Assert.Equal(new GameBuild("1.26.52.3", "1.26.52.3", false),
            await installer.CheckAsync(_root, "latest", TestContext.Current.CancellationToken));

        _http.Requested.Clear();
        await installer.InstallAsync(_root, "1.26.52.3", (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(Linux, _http.Requested); // installed
    }

    [Fact]
    public async Task ALinuxBuildFromAnotherAddressOrWithoutItsProgramIsRefused()
    {
        _http.Routes[Links] = () => Ok(JsonSerializer.SerializeToUtf8Bytes(new
        {
            result = new { links = new[] { new { downloadType = "serverBedrockLinux", downloadUrl = "https://www.minecraft.net/bedrockdedicatedserver/bin-win/bedrock-server-1.26.52.3.zip" } } },
        }));
        var installer = new MinecraftBedrockInstaller(new DirectServerFiles(), _http, signatures: null, ManifestValidator.LinuxX64);

        Assert.Equal("bedrock.unexpected_link", (await Assert.ThrowsAsync<GameProcessException>(() =>
            installer.InstallAsync(_root, "latest", (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken))).Code);

        const string Linux = "https://www.minecraft.net/bedrockdedicatedserver/bin-linux/bedrock-server-1.26.52.3.zip";
        _http.Routes[Linux] = () => Ok(Archive(("bedrock_server.exe", "windows server")));
        Assert.Equal("bedrock.bad_archive", (await Assert.ThrowsAsync<GameProcessException>(() =>
            installer.InstallAsync(_root, "1.26.52.3", (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken))).Code);
    }

    [Fact]
    public async Task AWindowsNodeThatCannotCheckSignaturesInstallsNothing()
    {
        var error = await Assert.ThrowsAsync<GameProcessException>(() => new MinecraftBedrockInstaller(new DirectServerFiles(), _http, signatures: null)
            .InstallAsync(_root, "latest", (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));

        Assert.Equal("bedrock.untrusted", error.Code);
        Assert.Empty(_http.Requested);
    }

    private Task<GameBuild> CheckAsync(string version) =>
        new MinecraftBedrockInstaller(new DirectServerFiles(), _http, _signatures) { StallTimeout = TimeSpan.FromSeconds(5) }.CheckAsync(_root, version,
            TestContext.Current.CancellationToken);

    private Task InstallAsync(string version) =>
        new MinecraftBedrockInstaller(new DirectServerFiles(), _http, _signatures) { StallTimeout = TimeSpan.FromSeconds(5) }.InstallAsync(_root, version,
            (stage, _) =>
            {
                _stages.Add(stage);
                return Task.CompletedTask;
            }, TestContext.Current.CancellationToken);

    private static byte[] LinksTo(string windows) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        result = new
        {
            links = new[]
            {
                new { downloadType = "serverBedrockLinux", downloadUrl = "https://www.minecraft.net/bedrockdedicatedserver/bin-linux/bedrock-server-1.26.52.3.zip" },
                new { downloadType = "serverBedrockWindows", downloadUrl = windows },
                new { downloadType = "serverBedrockPreviewWindows", downloadUrl = Preview },
            },
        },
    });

    private static byte[] Archive(params (string Path, string? Content)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                var entry = zip.CreateEntry(path);
                if (content is not null)
                {
                    using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                    writer.Write(content);
                }
            }
        }

        return buffer.ToArray();
    }

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private sealed class FakeSignatures : ICodeSignatures
    {
        public bool Signed { get; set; } = true;

        public List<(string Path, string Organization)> Checked { get; } = [];

        public bool IsSignedBy(string path, string organization)
        {
            Checked.Add((path, organization));
            return Signed && File.Exists(path);
        }
    }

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
