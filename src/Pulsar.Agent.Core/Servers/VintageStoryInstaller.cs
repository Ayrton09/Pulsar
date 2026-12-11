using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Pulsar.Agent.Core.Files;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Steam;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Servers;

/// <summary>
/// Installs Vintage Story's dedicated server (<see cref="VintageStoryServerStep"/>, Pulsar 1.1.9) from the game's own
/// site: the version list at <see cref="VersionsUrl"/> names each version's server archive for Windows (a zip) and Linux
/// (a .tar.gz) and its MD5, and the archive comes from the game's download host only, checked against that MD5 (over the
/// same TLS: the only checksum the publisher lists). The archive's files go into the server's folder; its
/// <see cref="VintageStoryServerStep.DataFolder"/>, where the game keeps its settings, worlds and mods, is never written.
/// <see cref="Marker"/> records the version and its files, so an update removes the files the new version no longer has
/// and the same version is not downloaded again. Every write goes through the agent's link-safe file access.
/// </summary>
/// <param name="platform">The node's platform, whose build is installed.</param>
public sealed partial class VintageStoryInstaller(IServerFiles files, HttpMessageHandler handler, string platform = ManifestValidator.WindowsX64)
{
    /// <summary>The game's list of stable versions, newest first.</summary>
    public static readonly Uri VersionsUrl = new("https://api.vintagestory.at/stable.json");

    /// <summary>The installed version, then its files.</summary>
    public const string Marker = ".pulsar/vintagestory.txt";

    private const string Cdn = "cdn.vintagestory.at";
    private const long MaximumDownload = 512L * 1024 * 1024;
    private const long MaximumExtracted = 2L * 1024 * 1024 * 1024;
    private const long MaximumTarOverhead = 64L * 1024 * 1024;
    private const int MaximumEntries = 50_000;
    private const int MaximumMarkerSize = 8 * 1024 * 1024; // a version lists about 11,000 files

    private static readonly HashSet<string> s_hosts = new(StringComparer.OrdinalIgnoreCase) { "api.vintagestory.at", Cdn };

    /// <summary>A download that stops sending for this long is abandoned.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Installs <paramref name="version"/> (or the latest), unless it is the one installed; returns its version.</summary>
    /// <param name="version">A version ("1.22.7"), or null or <see cref="VintageStoryServerStep.Latest"/> for the latest stable one.</param>
    /// <exception cref="GameProcessException">With a <c>vintagestory.*</c> code.</exception>
    public async Task<string> InstallAsync(string serverDirectory, string? version, Func<string, double?, Task> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        using var http = Client();
        var client = Downloader(http);
        try
        {
            await progress(InstallStages.Preparing, null);
            var chosen = await ChooseAsync(client, version, cancellationToken);
            var installed = ReadMarker(serverDirectory);
            if (installed?.Version == chosen.Version && files.OpenRead(serverDirectory, Program) is { } existing)
            {
                existing.Dispose();
                return chosen.Version;
            }

            await using var download = await client.DownloadAsync(VerifiedDownloader.Https(chosen.Url, "vintagestory"), HashAlgorithmName.MD5, chosen.Md5,
                percent => progress(InstallStages.Downloading, percent), cancellationToken, MaximumDownload);
            await progress(InstallStages.Installing, null);
            using var archive = ServerArchive.Open(download, chosen.FileName, within: null, MaximumExtracted + MaximumTarOverhead, MaximumEntries + 1_000,
                message => Failed("vintagestory.bad_archive", $"The Vintage Story server archive is not one Pulsar unpacks: {message}"));
            var entries = Entries(archive);

            // The marker goes first: a removal or an unpacking that fails midway leaves no version a retry takes as installed.
            Delete(serverDirectory, Marker);
            var current = entries.Select(e => e.Relative).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var old in (installed?.Files ?? []).Where(f => !current.Contains(f)))
            {
                Delete(serverDirectory, old);
            }

            archive.Extract((index, content) =>
            {
                var (relative, program) = entries[index];
                files.Write(serverDirectory, relative, content);
                if (program && Linux)
                {
                    files.SetExecutable(serverDirectory, relative);
                }
            });

            var marker = new StringBuilder().Append(chosen.Version).Append('\n');
            foreach (var (relative, _) in entries)
            {
                marker.Append(relative).Append('\n');
            }

            using var markerContent = new MemoryStream(Encoding.UTF8.GetBytes(marker.ToString()));
            files.Write(serverDirectory, Marker, markerContent);
            return chosen.Version;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidDataException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Failed("vintagestory.download_failed", $"The Vintage Story server could not be installed: {ex.Message}", ex);
        }
    }

    /// <summary>Whether the version the step would install is another than the installed one (an update check).</summary>
    /// <exception cref="GameProcessException">With a <c>vintagestory.*</c> code.</exception>
    public async Task<GameBuild> CheckAsync(string serverDirectory, string? version, CancellationToken cancellationToken)
    {
        using var http = Client();
        try
        {
            var chosen = await ChooseAsync(Downloader(http), version, cancellationToken);
            var installed = ReadMarker(serverDirectory)?.Version;
            return new GameBuild(installed, chosen.Version, installed != chosen.Version);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Failed("vintagestory.download_failed", $"Vintage Story's versions could not be read: {ex.Message}", ex);
        }
    }

    private bool Linux => platform == ManifestValidator.LinuxX64;

    /// <summary>The server's program: a file of every version's archive, whose presence says it is installed.</summary>
    private string Program => Linux ? "VintagestoryServer" : "VintagestoryServer.exe";

    /// <summary>The version asked for (the newest listed for "latest"), and its server archive for the platform.</summary>
    private async Task<(string Version, string Url, string FileName, string Md5)> ChooseAsync(VerifiedDownloader client, string? version,
        CancellationToken cancellationToken)
    {
        var latest = string.IsNullOrEmpty(version) || version == VintageStoryServerStep.Latest;
        if (!latest && !VersionPattern().IsMatch(version!))
        {
            throw Failed("vintagestory.no_version", $"'{version}' is not a Vintage Story version (1.22.7).");
        }

        var versions = await client.GetJsonAsync<Dictionary<string, Downloads>>(VersionsUrl, sha1: null, cancellationToken);
        // The highest version listed (the list's own order is not relied on); the version goes into the marker and the
        // console, so only one of its shape.
        var name = latest ? versions.Keys.Where(k => VersionPattern().IsMatch(k)).MaxBy(Version.Parse) : version;
        if (name is null || !versions.TryGetValue(name, out var downloads))
        {
            throw Failed("vintagestory.no_version", latest ? "Vintage Story lists no stable version." : $"Vintage Story lists no stable version {version}.");
        }

        var file = Linux ? downloads.LinuxServer : downloads.WindowsServer;
        var expectedName = $"vs_server_{(Linux ? "linux-x64" : "win-x64")}_{name}.{(Linux ? "tar.gz" : "zip")}";
        if (file is not { FileName: { } fileName, Md5: { } md5, Urls.Cdn: { } url } || fileName != expectedName || !Md5Pattern().IsMatch(md5)
            || url != $"https://{Cdn}/gamefiles/stable/{expectedName}")
        {
            throw Failed("vintagestory.no_version", $"Vintage Story lists no {(Linux ? "Linux" : "Windows")} server with a checksum for {name}.");
        }

        return (name, url, fileName, md5);
    }

    /// <summary>
    /// The archive's files, which are the server's (its program, <c>Lib</c>, <c>assets</c>), and whether each is a
    /// program. None may be outside the server's folder, Pulsar's own folder or the game's data folder.
    /// </summary>
    private List<(string Relative, bool Program)> Entries(ServerArchive archive)
    {
        var entries = new List<(string, bool)>();
        // One file once, by any case: Windows takes two names that differ only in case for the same file.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var (name, length, program) in archive.Files())
        {
            var relative = name.Replace('\\', '/');
            if (!ManifestValidator.IsValidRelativePath(relative) || !names.Add(relative) || !IsTheGamesOwn(relative))
            {
                throw Failed("vintagestory.bad_archive", $"The Vintage Story server archive has an unexpected entry '{name}'.");
            }

            total += length;
            if (total > MaximumExtracted || entries.Count >= MaximumEntries)
            {
                throw Failed("vintagestory.bad_archive", "The Vintage Story server archive is larger than expected.");
            }

            entries.Add((relative, program));
        }

        return entries.Any(e => e.Item1 == Program)
            ? entries
            : throw Failed("vintagestory.bad_archive", $"The Vintage Story server archive does not contain {Program}.");
    }

    private (string Version, IReadOnlyList<string> Files)? ReadMarker(string serverDirectory)
    {
        using var stream = files.OpenRead(serverDirectory, Marker);
        // The server's account can write it: one larger than a version's list of files is not read, and counts as none.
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
        // A listed file is removed by an update: never one outside the archive's own (the data folder, Pulsar's).
        return lines.Length == 0
            ? null
            : (lines[0], [.. lines.Skip(1).Where(l => ManifestValidator.IsValidRelativePath(l) && IsTheGamesOwn(l))]);
    }

    /// <summary>A path the game's archive may hold: not in Pulsar's own folder (by any case or short name) nor in the game's data.</summary>
    private static bool IsTheGamesOwn(string relative) =>
        !FileCommands.IsPulsarFolder(relative) && !relative.Split('/')[0].Equals(VintageStoryServerStep.DataFolder, StringComparison.OrdinalIgnoreCase);

    private void Delete(string serverDirectory, string path)
    {
        try
        {
            files.Delete(serverDirectory, path);
        }
        catch (DirectoryNotFoundException)
        {
            // already gone with its folder
        }
    }

    private HttpClient Client()
    {
        var http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Pulsar-Agent", "1"));
        return http;
    }

    private VerifiedDownloader Downloader(HttpClient http) => new(http, s_hosts, "vintagestory", "Vintage Story") { StallTimeout = StallTimeout };

    private static GameProcessException Failed(string code, string message, Exception? inner = null) => new(code, message, inner);

    [GeneratedRegex(@"^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,4}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[0-9A-Fa-f]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Md5Pattern();

    private sealed record Downloads(
        [property: JsonPropertyName("linuxserver")] Download? LinuxServer,
        [property: JsonPropertyName("windowsserver")] Download? WindowsServer);

    private sealed record Download(
        [property: JsonPropertyName("filename")] string? FileName,
        [property: JsonPropertyName("md5")] string? Md5,
        [property: JsonPropertyName("urls")] DownloadUrls? Urls);

    private sealed record DownloadUrls([property: JsonPropertyName("cdn")] string? Cdn);
}
