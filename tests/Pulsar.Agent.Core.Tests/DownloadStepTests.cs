using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Servers;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Tests;

/// <summary>The <see cref="DownloadStep"/> (Pulsar 1.1.9): one file from a fixed address, checked against the pinned SHA-256 (OpenTTD).</summary>
public sealed class DownloadStepTests : IDisposable
{
    private const string Url = "https://cdn.example.org/releases/game-1.0-windows.zip";
    private const string Url2 = "https://cdn.example.org/releases/game-1.1-windows.zip";

    private readonly string _root = Directory.CreateTempSubdirectory("pulsar-download-").FullName;
    private readonly FakeHttp _http = new();
    private readonly Dictionary<string, string?> _none = [];
    private IPAddress[] _addresses = [IPAddress.Parse("203.0.113.7")];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private InstallSteps Steps => new(new InstallOptions { HttpHandler = _http, ResolveHost = (_, _) => Task.FromResult(_addresses) }, new DirectServerFiles());

    private Task<string?> RunAsync(InstallStep step) => Steps.RunAsync(step, _root, _none, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AnArchiveIsUnpackedFromItsFolderOnceAndANewPinnedFileReplacesItsFiles()
    {
        var first = Zip(("game-1.0/game.exe", "1.0"), ("game-1.0/data/old.dat", "old"), ("README", "outside the folder"));
        _http.Routes[Url] = () => Ok(first);
        var step = new DownloadStep("game", Url, Sha256(first), Within: "game-1.0");

        Assert.Equal("game-1.0-windows.zip", await RunAsync(step));
        Assert.Equal("1.0", File.ReadAllText(Path.Combine(_root, "game.exe")));
        Assert.True(File.Exists(Path.Combine(_root, "data", "old.dat")));
        Assert.False(File.Exists(Path.Combine(_root, "README"))); // outside 'within': not written
        Assert.True(File.Exists(Path.Combine(_root, ".pulsar", "downloads", "game.json")));
        Assert.False(InstallSteps.IsCheckable(step)); // the version is the manifest's
        Assert.Equal("Getting game-1.0-windows.zip from cdn.example.org, unless it is already installed", InstallSteps.Describe(step, _none));

        _http.Requested.Clear();
        await RunAsync(step);
        Assert.Empty(_http.Requested); // the same file is not downloaded again

        var second = Zip(("game-1.1/game.exe", "1.1"));
        _http.Routes[Url2] = () => Ok(second);
        await RunAsync(new DownloadStep("game", Url2, Sha256(second), Within: "game-1.1"));
        Assert.Equal("1.1", File.ReadAllText(Path.Combine(_root, "game.exe")));
        Assert.False(File.Exists(Path.Combine(_root, "data", "old.dat"))); // the previous file's, gone
    }

    [Fact]
    public async Task AFileWhoseHashDiffersWritesNothing()
    {
        var zip = Zip(("game.exe", "x"));
        _http.Routes[Url] = () => Ok(zip);

        var failure = await Assert.ThrowsAsync<GameProcessException>(() => RunAsync(new DownloadStep("game", Url, new string('0', 64))));

        Assert.StartsWith("download.", failure.Code, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "game.exe")));
    }

    [Fact]
    public async Task AFileThatIsNotAnArchiveIsWrittenAsItsSaveAs()
    {
        const string Jar = "https://cdn.example.org/server.jar";
        var jar = "the jar"u8.ToArray();
        _http.Routes[Jar] = () => Ok(jar);

        await RunAsync(new DownloadStep("server", Jar, Sha256(jar), SaveAs: "server.jar"));

        Assert.Equal("the jar", File.ReadAllText(Path.Combine(_root, "server.jar")));
    }

    [Theory]
    [InlineData("192.168.1.5")]
    [InlineData("10.0.0.2")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:192.168.0.1")]
    public async Task AHostThatResolvesIntoALocalNetworkIsNotAsked(string address)
    {
        _addresses = [IPAddress.Parse("203.0.113.7"), IPAddress.Parse(address)];
        var zip = Zip(("game.exe", "x"));
        _http.Routes[Url] = () => Ok(zip);

        var failure = await Assert.ThrowsAsync<GameProcessException>(() => RunAsync(new DownloadStep("game", Url, Sha256(zip))));

        Assert.Equal("download.bad_address", failure.Code);
        Assert.Empty(_http.Requested);
    }

    [Fact]
    public async Task ARedirectToAnotherHostIsRefused()
    {
        var zip = Zip(("game.exe", "x"));
        _http.Routes[Url] = () => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://elsewhere.example.net/game.zip") } };
        _http.Routes["https://elsewhere.example.net/game.zip"] = () => Ok(zip);

        await Assert.ThrowsAsync<GameProcessException>(() => RunAsync(new DownloadStep("game", Url, Sha256(zip))));

        Assert.DoesNotContain("https://elsewhere.example.net/game.zip", _http.Requested);
        Assert.False(File.Exists(Path.Combine(_root, "game.exe")));
    }

    [Fact]
    public async Task ALinkToAFileOfItsOwnFolderIsWrittenAsACopyAndNoLinkIsWritten()
    {
        const string Tgz = "https://cdn.example.org/game-linux.tar.gz";
        var tar = TarGz(File_("game/lib/libz.so.1.2.13", "zlib"), Link("game/lib/libz.so.1", "libz.so.1.2.13"), File_("game/game", "program"));
        _http.Routes[Tgz] = () => Ok(tar);

        await RunAsync(new DownloadStep("game", Tgz, Sha256(tar), Within: "game"));

        var copy = new FileInfo(Path.Combine(_root, "lib", "libz.so.1"));
        Assert.Equal("zlib", File.ReadAllText(copy.FullName));
        Assert.Null(copy.LinkTarget);
    }

    [Fact]
    public async Task SeveralLinksToOneFileAreEachACopyAndAHugeNameIsCutInTheMessage()
    {
        const string Tgz = "https://cdn.example.org/game-linux.tar.gz";
        var tar = TarGz(File_("game/lib/libz.so.1.2.13", "zlib"), Link("game/lib/libz.so.1", "libz.so.1.2.13"), Link("game/lib/libz.so", "libz.so.1.2.13"));
        _http.Routes[Tgz] = () => Ok(tar);

        await RunAsync(new DownloadStep("game", Tgz, Sha256(tar), Within: "game"));

        Assert.Equal("zlib", File.ReadAllText(Path.Combine(_root, "lib", "libz.so.1")));
        Assert.Equal("zlib", File.ReadAllText(Path.Combine(_root, "lib", "libz.so")));

        const string Huge = "https://cdn.example.org/huge.tar.gz";
        var huge = TarGz(Link("game/" + new string('a', 200_000), "missing"));
        _http.Routes[Huge] = () => Ok(huge);
        var failure = await Assert.ThrowsAsync<GameProcessException>(() => RunAsync(new DownloadStep("huge", Huge, Sha256(huge))));
        Assert.True(failure.Message.Length < 1000);
        Assert.Equal(ServerHost.MaxResultMessage, ServerHost.Shortened(new string('x', 1_000_000) + "\n")!.Length);
        Assert.Equal("a b", ServerHost.Shortened("a\nb"));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("/etc/passwd")]
    [InlineData("missing.so")]
    [InlineData("sub/libz.so")]
    [InlineData("sub\\libz.so")]
    [InlineData("c:libz.so.1.2.13")]
    public async Task AnyOtherLinkFailsTheArchive(string target)
    {
        const string Tgz = "https://cdn.example.org/game-linux.tar.gz";
        var tar = TarGz(File_("game/lib/libz.so.1.2.13", "zlib"), File_("game/lib/sub/libz.so", "x"), Link("game/lib/libz.so.1", target));
        _http.Routes[Tgz] = () => Ok(tar);

        await Assert.ThrowsAsync<GameProcessException>(() => RunAsync(new DownloadStep("game", Tgz, Sha256(tar), Within: "game")));

        Assert.False(File.Exists(Path.Combine(_root, "lib", "libz.so.1")));
    }

    [Fact]
    public async Task ALinuxNodeTakesItsTarXzThroughTheDecompressorAndItsOwnFolder()
    {
        const string Xz = "https://cdn.example.org/game-1.0-linux.tar.xz";
        var tar = Tar(File_("game-1.0-linux/game", "linux program"));
        var installer = new AddonInstaller(new DirectServerFiles(), _http, DownloadStep.RecordDirectory, ManifestValidator.LinuxX64)
        {
            ResolveHost = (_, _) => Task.FromResult(_addresses),
        };
        _http.Routes[Xz] = () => Ok(tar);
        var step = new DownloadStep("game", Url, new string('a', 64), LinuxUrl: Xz, LinuxSha256: Sha256(tar), LinuxWithin: "game-1.0-linux");

        // The fake "decompresses" by copying: the download already is the tar.
        await installer.InstallDownloadAsync(_root, step, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken,
            (archive, output, token) => archive.CopyToAsync(output, token));

        Assert.Equal("linux program", File.ReadAllText(Path.Combine(_root, "game")));
        Assert.DoesNotContain(Url, _http.Requested);
    }

    private static PaxTarEntry File_(string name, string content) =>
        new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) };

    [Fact]
    public async Task ALinkWhoseNameHasABackslashFailsTheArchive()
    {
        const string Tgz = "https://cdn.example.org/game-linux.tar.gz";
        var tar = TarGz(File_("game/lib/c", "one"), File_("game/a/c", "two"), Link("game/lib\\x\\c2", "c"));
        _http.Routes[Tgz] = () => Ok(tar);

        await Assert.ThrowsAsync<GameProcessException>(() => RunAsync(new DownloadStep("game", Tgz, Sha256(tar), Within: "game")));
    }

    private static PaxTarEntry Link(string name, string target) => new(TarEntryType.SymbolicLink, name) { LinkName = target };

    private static byte[] Tar(params TarEntry[] entries)
    {
        using var buffer = new MemoryStream();
        using (var tar = new TarWriter(buffer, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                tar.WriteEntry(entry);
            }
        }

        return buffer.ToArray();
    }

    private static byte[] TarGz(params TarEntry[] entries)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(Tar(entries));
        }

        return buffer.ToArray();
    }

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

    private static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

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
