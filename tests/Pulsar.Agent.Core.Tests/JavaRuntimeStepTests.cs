using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Servers;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Tests;

/// <summary>The <see cref="JavaRuntimeStep"/> (Pulsar 1.1.9): Adoptium's runtime of a major version, for a Java game that does not ship one.</summary>
public sealed class JavaRuntimeStepTests : IDisposable
{
    private const string Assets = "https://api.adoptium.net/v3/assets/latest/21/hotspot?architecture=x64&image_type=jre&os=windows&vendor=eclipse";
    private const string Release = "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21/jre.zip";
    private const string Asset = "https://release-assets.githubusercontent.com/jre21.zip";

    private readonly string _root = Directory.CreateTempSubdirectory("pulsar-java-").FullName;
    private readonly FakeHttp _http = new();
    private readonly Dictionary<string, string?> _none = [];

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private InstallSteps Steps => new(new InstallOptions { HttpHandler = _http }, new DirectServerFiles());

    [Fact]
    public async Task InstallsTheLatestRuntimeOfItsMajorVersionOnceAndAnUpdateReplacesItsFiles()
    {
        var step = new JavaRuntimeStep(21);
        Serve("jdk-21.0.13+11", Runtime("jdk-21.0.13+11-jre", ("bin/java.exe", "java"), ("lib/server/jvm.dll", "jvm")));

        await Steps.RunAsync(step, _root, _none, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        Assert.Equal("java", File.ReadAllText(Path.Combine(_root, "java", "bin", "java.exe")));
        Assert.Contains(Asset, _http.Requested); // github.com's redirect followed to its asset host
        Assert.True(InstallSteps.IsCheckable(step));
        Assert.Equal("Getting the latest Java 21 runtime from Adoptium, unless it is already installed", InstallSteps.Describe(step, _none));
        Assert.False((await Steps.CheckAsync(step, _root, _none, TestContext.Current.CancellationToken))!.Available);

        _http.Requested.Clear();
        await Steps.RunAsync(step, _root, _none, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(Asset, _http.Requested); // the same release is not downloaded again

        Serve("jdk-21.0.14+7", Runtime("jdk-21.0.14+7-jre", ("bin/java.exe", "java 2")));
        var check = (await Steps.CheckAsync(step, _root, _none, TestContext.Current.CancellationToken))!;
        Assert.True(check.Available);
        Assert.Equal("Java jdk-21.0.13+11", check.Installed);
        Assert.Equal("Java jdk-21.0.14+7", check.Latest);

        await Steps.RunAsync(step, _root, _none, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        Assert.Equal("java 2", File.ReadAllText(Path.Combine(_root, "java", "bin", "java.exe")));
        Assert.False(File.Exists(Path.Combine(_root, "java", "lib", "server", "jvm.dll"))); // the previous runtime's file
    }

    [Fact]
    public async Task ARuntimeWhoseChecksumDiffersIsNotUnpacked()
    {
        var runtime = Runtime("jdk-21.0.13+11-jre", ("bin/java.exe", "java"));
        Serve("jdk-21.0.13+11", runtime, checksum: Hex(SHA256.HashData([1, 2, 3])));

        await Assert.ThrowsAsync<GameProcessException>(() =>
            Steps.RunAsync(new JavaRuntimeStep(21), _root, _none, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));

        Assert.False(File.Exists(Path.Combine(_root, "java", "bin", "java.exe")));
    }

    [Theory]
    [InlineData("jdk-21/../../x")]
    [InlineData("")]
    public async Task AReleaseNameOfAnotherShapeIsRefused(string release)
    {
        Serve(release, Runtime("jre", ("bin/java.exe", "java")));

        var failure = await Assert.ThrowsAsync<GameProcessException>(() =>
            Steps.RunAsync(new JavaRuntimeStep(21), _root, _none, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));

        Assert.Equal("java.no_java", failure.Code);
    }

    [Fact]
    public async Task AnArchiveWithoutTheJavaProgramIsRefused()
    {
        Serve("jdk-21.0.13+11", Runtime("jdk-21.0.13+11-jre", ("lib/server/jvm.dll", "jvm")));

        var failure = await Assert.ThrowsAsync<GameProcessException>(() =>
            Steps.RunAsync(new JavaRuntimeStep(21), _root, _none, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));

        Assert.Equal("java.bad_archive", failure.Code);
    }

    private void Serve(string release, byte[] runtime, string? checksum = null)
    {
        _http.Routes[Assets] = () => Ok(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            new { release_name = release, binary = new { package = new { link = Release, checksum = checksum ?? Hex(SHA256.HashData(runtime)), size = runtime.Length } } },
        }));
        _http.Routes[Release] = () => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(Asset) } };
        _http.Routes[Asset] = () => Ok(runtime);
    }

    private static byte[] Runtime(string top, params (string Path, string Content)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var entry = new StreamWriter(zip.CreateEntry($"{top}/{path}").Open());
                entry.Write(content);
            }
        }

        return buffer.ToArray();
    }

    private static string Hex(byte[] hash) => Convert.ToHexStringLower(hash);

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
