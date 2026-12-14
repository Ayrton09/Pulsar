using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Steam;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Servers;

/// <summary>
/// The Eclipse Temurin runtime (a JRE) of a Java major version, in the server's <c>java/</c> folder: Minecraft's step
/// installs the one its version asks for, a <see cref="JavaRuntimeStep"/> (Pulsar 1.1.9) the one its manifest names.
/// The latest release of that major version from Adoptium's API, over HTTPS from Adoptium's and GitHub's own hosts only
/// (redirects included), checked against the SHA-256 the API lists over that same TLS. A marker records the release and
/// its files, so an update replaces exactly those and the same release is never downloaded twice.
/// </summary>
/// <param name="platform">The node's platform, whose runtime is installed (Windows' x64 zip, Linux' x64 .tar.gz).</param>
/// <param name="code">The prefix of the errors' codes: <c>minecraft</c> for Minecraft's step, <c>java</c> for the runtime step.</param>
public sealed class JavaRuntimeInstaller(IServerFiles files, string platform = ManifestValidator.WindowsX64, string code = "java")
{
    public const string Directory = "java";

    /// <summary>The runtime's release and the files it installed.</summary>
    public const string Marker = Directory + "/pulsar-java.txt";

    /// <summary>Adoptium's API and the hosts GitHub serves its binaries from (github.com redirects to its asset hosts).</summary>
    public static readonly IReadOnlyCollection<string> Hosts =
        ["api.adoptium.net", "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"];

    private const long MaximumExtracted = 2L * 1024 * 1024 * 1024;
    private const long MaximumTarOverhead = 64L * 1024 * 1024;
    private const int MaximumEntries = 20_000;
    private const int MaximumMarkerSize = 1024 * 1024; // a runtime lists about 300 files of a few dozen characters

    /// <summary>The Java program of the runtime, in <see cref="Directory"/>, on <paramref name="platform"/>.</summary>
    public static string Program(string platform) => platform == ManifestValidator.LinuxX64 ? "bin/java" : "bin/java.exe";

    private bool Linux => platform == ManifestValidator.LinuxX64;

    /// <summary>A downloader for the runtime alone (the runtime step's): Adoptium's and GitHub's hosts.</summary>
    public static VerifiedDownloader Downloader(HttpClient http, TimeSpan stallTimeout) =>
        new(http, new HashSet<string>(Hosts, StringComparer.OrdinalIgnoreCase), "java", "Java") { StallTimeout = stallTimeout };

    /// <summary>
    /// Installs the latest runtime of <paramref name="major"/>, unless that release is already there.
    /// </summary>
    /// <param name="client">A downloader that allows <see cref="Hosts"/>.</param>
    /// <returns>The release installed (<c>jdk-21.0.13+11</c>).</returns>
    /// <exception cref="GameProcessException">With a <c>{code}.*</c> code.</exception>
    public async Task<string> InstallAsync(VerifiedDownloader client, string serverDirectory, int major, Func<double, Task> progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(progress);
        var (release, link, checksum) = await LatestAsync(client, major, cancellationToken);
        var program = Program(platform);
        var installed = ReadMarker(serverDirectory);
        if (installed?.Release == release && files.OpenRead(serverDirectory, $"{Directory}/{program}") is { } existing)
        {
            existing.Dispose();
            return release; // already there: nothing is downloaded
        }

        await using var download = await client.DownloadAsync(VerifiedDownloader.Https(link, code), HashAlgorithmName.SHA256, checksum, progress,
            cancellationToken);
        using var archive = ServerArchive.Open(download, link, within: null, MaximumExtracted + MaximumTarOverhead, MaximumEntries + 2_000,
            message => Failed("bad_archive", $"The Java runtime archive is not one Pulsar unpacks: {message}"), LicenseLink);
        var entries = Entries(archive, program);

        await progress(100);
        foreach (var old in (installed?.Files ?? []).Append("pulsar-java.txt"))
        {
            try
            {
                files.Delete(serverDirectory, $"{Directory}/{old}");
            }
            catch (DirectoryNotFoundException)
            {
                // already gone with its folder
            }
        }

        archive.Extract((index, content) =>
        {
            var (relative, executable) = entries[index];
            files.Write(serverDirectory, $"{Directory}/{relative}", content);
            if (executable && Linux)
            {
                files.SetExecutable(serverDirectory, $"{Directory}/{relative}");
            }
        });

        var marker = new StringBuilder().Append(release).Append('\n');
        foreach (var (relative, _) in entries)
        {
            marker.Append(relative).Append('\n');
        }

        using var markerContent = new MemoryStream(Encoding.UTF8.GetBytes(marker.ToString()));
        files.Write(serverDirectory, Marker, markerContent);
        return release;
    }

    /// <summary>Whether Adoptium has a newer runtime of <paramref name="major"/> than the one installed (an update check).</summary>
    /// <exception cref="GameProcessException">Adoptium could not be asked.</exception>
    public async Task<GameBuild> CheckAsync(VerifiedDownloader client, string serverDirectory, int major, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        var (release, _, _) = await LatestAsync(client, major, cancellationToken);
        var installed = ReadMarker(serverDirectory)?.Release;
        return new GameBuild(installed is null ? null : $"Java {installed}", $"Java {release}", installed != release);
    }

    /// <summary>The newest release of <paramref name="major"/> for the node, with its archive's link and SHA-256.</summary>
    private async Task<(string Release, string Link, string Checksum)> LatestAsync(VerifiedDownloader client, int major, CancellationToken cancellationToken)
    {
        var assets = await client.GetJsonAsync<AdoptiumAsset[]>(
            new Uri($"https://api.adoptium.net/v3/assets/latest/{major}/hotspot?architecture=x64&image_type=jre&os={(Linux ? "linux" : "windows")}&vendor=eclipse"),
            null, cancellationToken);
        var found = assets.Select(a => (a.ReleaseName, a.Binary?.Package))
            .FirstOrDefault(a => a is { ReleaseName: not null, Package: { Link: not null, Checksum: not null } }
                && a.Package.Link.EndsWith(Linux ? ".tar.gz" : ".zip", StringComparison.OrdinalIgnoreCase));
        // The release goes into the marker and the console: only one shaped as Adoptium names them.
        return found is { ReleaseName: { } release, Package: { } package } && IsRelease(release)
            && package.Checksum!.Length == 64 && package.Checksum.All(char.IsAsciiHexDigit)
            ? (release, package.Link!, package.Checksum)
            : throw Failed("no_java", $"Adoptium has no Java {major} runtime for {(Linux ? "Linux" : "Windows")} x64.");
    }

    private static bool IsRelease(string text) => text.Length is > 0 and <= 64 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+');

    /// <summary>
    /// The archive's files without its top folder (<c>jdk-25.0.4.1+1-jre/bin/java.exe</c> → <c>bin/java.exe</c>), and
    /// whether each is a program; it must hold <paramref name="program"/>.
    /// </summary>
    private List<(string Relative, bool Program)> Entries(ServerArchive archive, string program)
    {
        var entries = new List<(string, bool)>();
        long total = 0;
        foreach (var (entryName, length, executable) in archive.Files())
        {
            var name = entryName.Replace('\\', '/');
            var slash = name.IndexOf('/', StringComparison.Ordinal);
            var relative = slash < 0 ? null : name[(slash + 1)..];
            if (relative is null || !ManifestValidator.IsValidRelativePath($"{Directory}/{relative}") || relative == "pulsar-java.txt")
            {
                throw Failed("bad_archive", $"The Java runtime archive has an unexpected entry '{entryName}'.");
            }

            total += length;
            if (total > MaximumExtracted || entries.Count >= MaximumEntries)
            {
                throw Failed("bad_archive", "The Java runtime archive is larger than expected.");
            }

            entries.Add((relative, executable));
        }

        return entries.Any(e => e.Item1 == program)
            ? entries
            : throw Failed("bad_archive", $"The Java runtime archive does not contain {program}.");
    }

    private (string Release, IReadOnlyList<string> Files)? ReadMarker(string serverDirectory)
    {
        using var stream = files.OpenRead(serverDirectory, Marker);
        // The server's account can write it: one larger than a runtime's list of files is not read, and counts as none.
        if (stream is null || stream.Length > MaximumMarkerSize)
        {
            return null;
        }

        using var bounded = BoundedFileContents.Read(stream, MaximumMarkerSize);
        if (bounded is null)
        {
            return null;
        }

        using var reader = new StreamReader(bounded, Encoding.UTF8);
        var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // The server's account can write it: a release of another shape counts as none (it goes to the console and logs).
        return lines.Length == 0 || !IsRelease(lines[0])
            ? null
            : (lines[0], [.. lines.Skip(1).Where(l => ManifestValidator.IsValidRelativePath($"{Directory}/{l}"))]);
    }

    /// <summary>
    /// A link Adoptium's Linux runtimes have between their license texts (<c>jdk-25.0.5.1+2-jre/legal/java.sql/LICENSE</c>
    /// → <c>../java.base/LICENSE</c>): left out, not written. Any other link fails the archive.
    /// </summary>
    private static bool LicenseLink(string name) => name.Split('/') is [_, "legal", _, _];

    private GameProcessException Failed(string reason, string message) => new($"{code}.{reason}", message);

    private sealed record AdoptiumAsset([property: JsonPropertyName("release_name")] string? ReleaseName, AdoptiumBinary? Binary);

    private sealed record AdoptiumBinary(AdoptiumPackage? Package);

    private sealed record AdoptiumPackage(string? Link, string? Checksum, long? Size);
}
