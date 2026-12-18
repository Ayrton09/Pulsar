using System.IO.Compression;
using System.Net;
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

/// <summary>What the agent installed of an addon, kept in <c>.pulsar/addons/&lt;key&gt;.json</c>.</summary>
/// <param name="Added">Files the addon brought, removed with it.</param>
/// <param name="Replaced">Game files it overwrote: removing it restores them with a validating update.</param>
public sealed record AddonRecord(string Key, string Release, string Asset, string Sha256, IReadOnlyList<string> Added, IReadOnlyList<string> Replaced);

/// <summary>
/// Installs and removes a manifest's addons (docs/architecture/04, "Addons"). The archive is a zip or a .tar.gz asset
/// (Pulsar 1.0.12) of a GitHub release, found through GitHub's API and checked against the SHA-256 GitHub publishes for
/// it, or (Pulsar 1.0.14) a Thunderstore package's newest zip, which Thunderstore publishes no checksum for, taken over
/// HTTPS from its own hosts only, one folder of it unpacked; it is unpacked into the
/// addon's folder of the server with the archive rules of restores (relative paths only, nothing under <c>.pulsar</c>,
/// size and entry limits), through the agent's link-safe file access. A game server published so (TShock) is installed
/// the same way by its install step (<see cref="GitHubReleaseStep"/>), recorded in another folder.
/// </summary>
/// <param name="recordDirectory">Where what was installed is recorded: <see cref="RecordDirectory"/> for addons.</param>
/// <param name="platform">The node's platform: a release's asset for it is downloaded (<see cref="GitHubReleaseSource.For"/>).</param>
public sealed partial class AddonInstaller(IServerFiles files, HttpMessageHandler handler, string recordDirectory = AddonInstaller.RecordDirectory,
    string platform = ManifestValidator.WindowsX64)
{
    public const string RecordDirectory = ".pulsar/addons";

    private const long MaximumExtracted = 2L * 1024 * 1024 * 1024;
    private const int MaximumEntries = 50_000;

    /// <summary>
    /// The largest asset downloaded against a SHA-256 (a GitHub release's, a pinned download): what Pulsar unpacks, since a
    /// game's own release (AO 2027's server, 850 MB in 1.2.0) is past the downloader's default.
    /// </summary>
    private const long MaximumVerifiedDownload = MaximumExtracted;

    /// <summary>The most entries the records' folder may hold when the other addons' files are looked up (a manifest has few addons).</summary>
    private const int MaximumRecords = 256;

    // A .tar.gz's headers and padding, beside its files: 512 bytes each, extended headers, the end of the archive.
    private const long MaximumTarOverhead = 64L * 1024 * 1024;

    // The API, and the hosts GitHub's release downloads redirect to.
    private static readonly HashSet<string> s_hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com", "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com",
    };

    // Thunderstore's API, and the CDNs its downloads redirect to.
    private static readonly HashSet<string> s_thunderstoreHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "thunderstore.io", "ccdn.thunderstore.io", "gcdn.thunderstore.io",
    };

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Thunderstore's address (tests point it elsewhere through the handler, never through this).</summary>
    public static readonly Uri ThunderstoreApi = new("https://thunderstore.io/");

    /// <summary>The GitHub API's address (tests point it elsewhere through the handler, never through this).</summary>
    public static readonly Uri GitHubApi = new("https://api.github.com/");

    /// <summary>
    /// Installs <paramref name="addon"/>'s release, or brings it to the latest one; nothing is downloaded when the same
    /// asset is installed and <paramref name="force"/> is off (a game update overwrote it: force).
    /// </summary>
    /// <param name="keep">
    /// Files of the release written only while they are missing (a <see cref="GitHubReleaseStep"/>'s <c>keep</c>): once they
    /// exist, a new release neither replaces nor removes them.
    /// </param>
    /// <param name="saveAs">
    /// A file of the target the asset is written as, not unpacked (a <see cref="GitHubReleaseStep"/>'s <c>saveAs</c>, Pulsar 1.2.0).
    /// </param>
    /// <exception cref="GameProcessException">With an <c>addon.*</c> code.</exception>
    public async Task<AddonRecord> InstallAsync(string serverDirectory, AddonDefinition addon, bool force, Func<string, double?, Task> progress,
        CancellationToken cancellationToken, IReadOnlyCollection<string>? keep = null, string? saveAs = null)
    {
        ArgumentNullException.ThrowIfNull(addon);
        ArgumentNullException.ThrowIfNull(progress);
        if (addon.Source is ThunderstoreSource package)
        {
            return await InstallPackageAsync(serverDirectory, addon, package, force, progress, cancellationToken);
        }

        if (addon.Source is not GitHubReleaseSource github)
        {
            throw Failed("addon.unsupported_source", $"This agent cannot install {addon.Name} from its source.");
        }

        // The addon's own kept files (its settings), unless the caller names others (a GitHub release install step's).
        keep ??= [.. addon.KeepList.Select(k => addon.Target.Length == 0 ? k : $"{addon.Target}/{k}")];
        var source = github.For(platform);
        using var http = GitHubClient();
        var client = new VerifiedDownloader(http, s_hosts, "addon", "addons");
        try
        {
            await progress(InstallStages.Preparing, null);
            var (release, name, url, sha256) = await AssetAsync(client, addon.Name, source, cancellationToken);
            var previous = Read(serverDirectory, addon.Key);
            if (!force && previous is { } same && same.Asset == name && same.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                return same;
            }

            await using var download = await client.DownloadAsync(VerifiedDownloader.Https(url, "addon"), HashAlgorithmName.SHA256, sha256,
                percent => progress(InstallStages.Downloading, percent), cancellationToken, MaximumVerifiedDownload);
            if (saveAs is not null)
            {
                await progress(InstallStages.Installing, null);
                var written = WriteFile(serverDirectory, addon, release, name, sha256, download, previous, saveAs);
                Write(serverDirectory, written);
                return written;
            }

            if (!IsTarGz(name))
            {
                await FileArchives.CheckDirectoryAsync(download, cancellationToken);
            }

            await progress(InstallStages.Installing, null);
            var record = Unpack(serverDirectory, addon, release, name, sha256, download, previous, within: source.Within, keep: keep);
            Write(serverDirectory, record);
            return record;
        }
        catch (FileManagerException ex)
        {
            throw Failed("addon.bad_archive", $"{addon.Name}'s zip is not one Pulsar unpacks: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidDataException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Failed("addon.download_failed", $"{addon.Name} could not be installed: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Installs a <see cref="DownloadStep"/>'s file (Pulsar 1.2.0): from its address's own host only, checked against the
    /// pinned SHA-256, unpacked with the archive rules of releases (a .tar.xz through the node's xz) or written as
    /// <c>saveAs</c>; nothing is downloaded when that file is the one installed. The record is the step's, in this
    /// installer's record folder (<see cref="DownloadStep.RecordDirectory"/>).
    /// </summary>
    /// <param name="decompressXz">Decompresses a .tar.xz into a tar (the node's xz; tests give another).</param>
    /// <returns>The file's name, recorded as the installed "release".</returns>
    /// <exception cref="GameProcessException">With a <c>download.*</c> code.</exception>
    public async Task<AddonRecord> InstallDownloadAsync(string serverDirectory, DownloadStep step, Func<string, double?, Task> progress,
        CancellationToken cancellationToken, Func<Stream, Stream, CancellationToken, Task>? decompressXz = null)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(progress);
        var (url, sha256, within) = step.For(platform);
        var uri = ManifestValidator.IsDownloadUrl(url) ? new Uri(url) : throw Failed("download.bad_address", $"'{url}' is not an address Pulsar downloads from.");
        var name = DownloadStep.FileName(url);
        var addon = new AddonDefinition(step.Key, name, "", url, new GitHubReleaseSource("download/" + step.Key, "x"), Target: step.Target);
        var previous = Read(serverDirectory, step.Key);
        if (previous is { } same && same.Asset == name && same.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase))
        {
            return same;
        }

        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Pulsar-Agent", "1"));
        var client = new VerifiedDownloader(http, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { uri.IdnHost }, "download", "downloads");
        try
        {
            await progress(InstallStages.Preparing, null);
            // A public name that resolves into the node's own network is not asked (the name is checked before, the answer here).
            if (ResolveHost is { } resolve && (await resolve(uri.IdnHost, cancellationToken)).FirstOrDefault(IsLocalAddress) is { } local)
            {
                throw Failed("download.bad_address", $"{uri.IdnHost} resolves to {local}, an address of a local network: Pulsar does not download from it.");
            }

            await using var download = await client.DownloadAsync(uri, HashAlgorithmName.SHA256, sha256,
                percent => progress(InstallStages.Downloading, percent), cancellationToken, MaximumVerifiedDownload);
            await progress(InstallStages.Installing, null);
            AddonRecord record;
            if (step.SaveAs is { } saveAs)
            {
                record = WriteFile(serverDirectory, addon, name, name, sha256, download, previous, saveAs);
            }
            else if (name.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase))
            {
                await using var tar = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920,
                    FileOptions.DeleteOnClose | FileOptions.Asynchronous);
                await using (var bounded = new BoundedWriteStream(tar, MaximumExtracted + MaximumTarOverhead,
                                 () => Failed("download.bad_archive", $"{name} is larger than Pulsar unpacks.")))
                {
                    await (decompressXz ?? ((archive, output, token) => XzDecompressor.DecompressAsync(archive, output, "download", name, name, token)))(
                        download, bounded, cancellationToken);
                }

                using var archive = ServerArchive.Within(ServerArchive.OpenTar(tar, name, MaximumExtracted + MaximumTarOverhead, MaximumEntries,
                    message => Failed("download.bad_archive", message), siblingLinks: true), within);
                record = Unpack(serverDirectory, addon, name, name, sha256, archive, previous);
            }
            else
            {
                if (!IsTarGz(name))
                {
                    await FileArchives.CheckDirectoryAsync(download, cancellationToken);
                }

                using var archive = ServerArchive.Within(ServerArchive.Open(download, name, within: null, MaximumExtracted + MaximumTarOverhead,
                    MaximumEntries, message => Failed("download.bad_archive", message), tarInZip: platform == ManifestValidator.LinuxX64, siblingLinks: true), within);
                record = Unpack(serverDirectory, addon, name, name, sha256, archive, previous);
            }

            Write(serverDirectory, record);
            return record;
        }
        catch (FileManagerException ex)
        {
            throw Failed("download.bad_archive", $"{name} is not an archive Pulsar unpacks: {ex.Message}", ex);
        }
        catch (GameProcessException ex) when (ex.Code.StartsWith("addon.", StringComparison.Ordinal))
        {
            throw Failed("download." + ex.Code["addon.".Length..], ex.Message, ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Failed("download.download_failed", $"{name} could not be installed: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Resolves a <see cref="DownloadStep"/>'s host before it is asked (the system's resolver; tests give none, their
    /// handler answering instead).
    /// </summary>
    public Func<string, CancellationToken, Task<IPAddress[]>>? ResolveHost { get; init; } = (host, token) => Dns.GetHostAddressesAsync(host, token);

    /// <summary>
    /// An address of the machine itself or of a local network (loopback, private, shared, link-local, unique-local,
    /// unspecified, and IPv4 addresses inside IPv6).
    /// </summary>
    public static bool IsLocalAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] is 0 or 10 or 127 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127) || b[0] >= 224;
        }

        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal || address.IsIPv6Multicast;
    }

    /// <summary>Where a new release waits, in Pulsar's folder of the server, while the game's own updater installs it.</summary>
    public const string UpdaterDownload = ".pulsar/release-update";

    /// <summary>
    /// Brings an installed release to the latest one through the game's own updater (<see cref="GitHubReleaseStep.Updater"/>,
    /// Pulsar 1.0.43): found and checked against GitHub's SHA-256 as <see cref="InstallAsync"/> does, written to
    /// <see cref="UpdaterDownload"/> (the server's account reads it there), handed to <paramref name="update"/> with its path
    /// relative to the server's folder, and deleted after. Nothing is downloaded when the same asset is installed; the
    /// record keeps the files the release installed first, which the updater manages from then on.
    /// </summary>
    /// <exception cref="GameProcessException">With an <c>addon.*</c> code, or the updater's own.</exception>
    public async Task<AddonRecord> UpdateThroughAsync(string serverDirectory, AddonDefinition addon, AddonRecord previous,
        Func<string, CancellationToken, Task> update, Func<string, double?, Task> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addon);
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(progress);
        if (addon.Source is not GitHubReleaseSource github)
        {
            throw Failed("addon.unsupported_source", $"This agent cannot install {addon.Name} from its source.");
        }

        var source = github.For(platform);
        using var http = GitHubClient();
        var client = new VerifiedDownloader(http, s_hosts, "addon", "addons");
        string file;
        try
        {
            await progress(InstallStages.Preparing, null);
            var (release, name, url, sha256) = await AssetAsync(client, addon.Name, source, cancellationToken);
            if (previous.Asset == name && previous.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                return previous;
            }

            file = UpdaterDownload + (IsTarGz(name) ? ".tar.gz" : ".zip");
            try
            {
                await using (var download = await client.DownloadAsync(VerifiedDownloader.Https(url, "addon"), HashAlgorithmName.SHA256, sha256,
                    percent => progress(InstallStages.Downloading, percent), cancellationToken, MaximumVerifiedDownload))
                {
                    files.Delete(serverDirectory, file);
                    files.Write(serverDirectory, file, download);
                }

                await progress(InstallStages.Installing, null);
                await update(file, cancellationToken);
            }
            finally
            {
                // Best effort: a file the updater still holds must not hide its result or keep the new release unrecorded
                // (the next update deletes it first).
                try
                {
                    files.Delete(serverDirectory, file);
                }
                catch (Exception ex) when (ex is GameProcessException or IOException or UnauthorizedAccessException)
                {
                }
            }

            var record = previous with { Release = release, Asset = name, Sha256 = sha256 };
            Write(serverDirectory, record);
            return record;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Failed("addon.download_failed", $"{addon.Name} could not be downloaded: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Whether <paramref name="source"/>'s release has another asset than the one recorded as <paramref name="key"/> (an
    /// update check of a <see cref="GitHubReleaseStep"/>): the releases' tags, the installed one null when nothing is.
    /// </summary>
    /// <exception cref="GameProcessException">With an <c>addon.*</c> code.</exception>
    public async Task<GameBuild> CheckAsync(string serverDirectory, string key, GitHubReleaseSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        source = source.For(platform);
        using var http = GitHubClient();
        var client = new VerifiedDownloader(http, s_hosts, "addon", "addons");
        try
        {
            var (release, name, _, sha256) = await AssetAsync(client, source.Repo, source, cancellationToken);
            var installed = Read(serverDirectory, key) is { Asset.Length: > 0 } record ? record : null;
            var same = installed is not null && installed.Asset == name && installed.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase);
            return new GameBuild(installed?.Release, release, !same);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Failed("addon.download_failed", $"{source.Repo}'s releases could not be read: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Removes the files <paramref name="addon"/> added and its lines; returns the game files it had replaced (a
    /// validating update brings them back). Removing an addon that is not installed changes nothing.
    /// </summary>
    /// <exception cref="GameProcessException"><c>config.invalid</c>: a file it edits is not UTF-8 text (nothing was removed).</exception>
    public IReadOnlyList<string> Remove(string serverDirectory, AddonDefinition addon)
    {
        ArgumentNullException.ThrowIfNull(addon);
        // The files its lines are taken out of are read first, as the start reads them: one that is not UTF-8 is refused
        // before anything is removed, and never rewritten.
        var edited = new List<(string Path, string Text)>();
        foreach (var edits in addon.LineEditList.GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (ReadText(serverDirectory, edits.Key, strict: true) is { } text && edits.Aggregate(text, LineEditor.Remove) is var without && without != text)
            {
                edited.Add((edits.Key, without));
            }
        }

        var record = Read(serverDirectory, addon.Key);
        // Its kept files are the admin's settings (SourceMod's admins): they stay, for the addon installed again or its
        // other build.
        var kept = new HashSet<string>(addon.KeepList.Select(k => addon.Target.Length == 0 ? k : $"{addon.Target}/{k}"), StringComparer.OrdinalIgnoreCase);
        foreach (var path in (record?.Added ?? []).Where(p => !kept.Contains(p)))
        {
            Delete(serverDirectory, path);
        }

        // Folders the addon's files leave empty, deepest first, down to its target folder (which stays).
        var target = addon.Target.Trim('/');
        var folders = (record?.Added ?? []).SelectMany(Parents).Where(f => target.Length == 0 || f.StartsWith(target + "/", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(f => f.Length);
        foreach (var folder in folders)
        {
            files.DeleteEmptyDirectory(serverDirectory, folder);
        }

        foreach (var (path, text) in edited)
        {
            using var content = new MemoryStream(new UTF8Encoding(false).GetBytes(text));
            files.Write(serverDirectory, path, content);
        }

        Delete(serverDirectory, RecordPath(addon.Key));
        return record?.Replaced ?? [];
    }

    /// <summary>The record of an installed addon; null when it is not installed (or its record cannot be read).</summary>
    public AddonRecord? Read(string serverDirectory, string key)
    {
        if (ReadText(serverDirectory, RecordPath(key)) is not { } text)
        {
            return null;
        }

        try
        {
            var record = JsonSerializer.Deserialize<AddonRecord>(text, s_json);
            // The server's account can write this folder: only paths an addon may own are ever touched (never SteamCMD
            // or another addon's record under .pulsar), and a record may lack anything (one without its key is none).
            return record?.Key is null ? null : record with
            {
                Release = record.Release ?? "",
                Asset = record.Asset ?? "",
                Sha256 = record.Sha256 ?? "",
                Added = [.. (record.Added ?? []).Where(p => p is not null && IsAddonPath(p))],
                Replaced = [.. (record.Replaced ?? []).Where(p => p is not null && IsAddonPath(p))],
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A Thunderstore package's newest version (Pulsar 1.0.14): its version and download address from Thunderstore's API,
    /// the zip from its hosts, its <see cref="ThunderstoreSource.Folder"/> unpacked. Thunderstore publishes no checksum: the
    /// SHA-256 recorded is the agent's own, of what it got.
    /// </summary>
    private async Task<AddonRecord> InstallPackageAsync(string serverDirectory, AddonDefinition addon, ThunderstoreSource source, bool force,
        Func<string, double?, Task> progress, CancellationToken cancellationToken)
    {
        if (!ManifestValidator.ThunderstorePackagePattern().IsMatch(source.Package))
        {
            throw Failed("addon.unsupported_source", $"'{source.Package}' is not a Thunderstore package.");
        }

        var dash = source.Package.IndexOf('-', StringComparison.Ordinal);
        var (space, name) = (source.Package[..dash], source.Package[(dash + 1)..]);
        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Pulsar-Agent", "1"));
        var client = new VerifiedDownloader(http, s_thunderstoreHosts, "addon", "addons");
        try
        {
            await progress(InstallStages.Preparing, null);
            var package = await client.GetJsonAsync<ThunderstorePackage>(new Uri(ThunderstoreApi, $"api/experimental/package/{space}/{name}/"), null,
                cancellationToken);
            var version = package.Latest?.VersionNumber;
            var download = $"https://thunderstore.io/package/download/{space}/{name}/{version}/";
            if (version is null || !ThunderstoreVersionPattern().IsMatch(version) || package.Latest!.DownloadUrl != download)
            {
                throw Failed("addon.no_release", $"Thunderstore has no version of {source.Package} Pulsar takes.");
            }

            var asset = $"{source.Package}-{version}.zip";
            var previous = Read(serverDirectory, addon.Key);
            if (!force && previous is { } same && same.Asset == asset)
            {
                return same;
            }

            await using var zip = await client.DownloadAsync(VerifiedDownloader.Https(download, "addon"), null, null,
                percent => progress(InstallStages.Downloading, percent), cancellationToken);
            var sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(zip, cancellationToken));
            await FileArchives.CheckDirectoryAsync(zip, cancellationToken); // its list of entries bounded before .NET reads it
            await progress(InstallStages.Installing, null);
            var record = Unpack(serverDirectory, addon, version, asset, sha256, zip, previous, source.Folder);
            Write(serverDirectory, record);
            return record;
        }
        catch (FileManagerException ex)
        {
            throw Failed("addon.bad_archive", $"{addon.Name}'s zip is not one Pulsar unpacks: {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidDataException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Failed("addon.download_failed", $"{addon.Name} could not be installed: {ex.Message}", ex);
        }
    }

    private HttpClient GitHubClient()
    {
        var http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Pulsar-Agent", "1"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    /// <summary>The release's one asset that matches, with the SHA-256 GitHub publishes for it (one without is refused).</summary>
    private static async Task<(string Release, string Name, string Url, string Sha256)> AssetAsync(VerifiedDownloader client, string what,
        GitHubReleaseSource source, CancellationToken cancellationToken)
    {
        var pattern = new Regex(source.Asset, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var release = await ReleaseAsync(client, source, pattern, cancellationToken);
        var matching = Matching(release, pattern);
        if (matching is not [{ Name: { } name, BrowserDownloadUrl: { } url } asset])
        {
            throw Failed("addon.no_asset", $"{what} {release.TagName}: {matching.Count} assets match '{source.Asset}', not one.");
        }

        var published = asset.Digest is { } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && digest.Length == 71 ? digest[7..] : null;
        // A fixed release older than GitHub's digests: the manifest gives its SHA-256 (both must agree when GitHub has one).
        if (source.Sha256 is { } pinned && published is not null && !pinned.Equals(published, StringComparison.OrdinalIgnoreCase))
        {
            throw Failed("addon.checksum_mismatch", $"{name}'s SHA-256 on GitHub is not the one the template gives: Pulsar does not install it.");
        }

        if ((published ?? source.Sha256) is not { } sha256)
        {
            throw Failed("addon.no_checksum", $"GitHub publishes no SHA-256 for {name}: Pulsar does not install it.");
        }

        return (release.TagName ?? name, name, url, sha256);
    }

    private static List<GitHubAsset> Matching(GitHubRelease release, Regex pattern) =>
        (release.Assets ?? []).Where(a => a.Name is not null && pattern.IsMatch(a.Name)).ToList();

    private static async Task<GitHubRelease> ReleaseAsync(VerifiedDownloader client, GitHubReleaseSource source, Regex pattern,
        CancellationToken cancellationToken)
    {
        if (source.Tag is { } tag)
        {
            return await client.GetJsonAsync<GitHubRelease>(new Uri(GitHubApi, $"repos/{source.Repo}/releases/tags/{Uri.EscapeDataString(tag)}"), null,
                cancellationToken);
        }

        if (!source.Prerelease)
        {
            return await client.GetJsonAsync<GitHubRelease>(new Uri(GitHubApi, $"repos/{source.Repo}/releases/latest"), null, cancellationToken);
        }

        var releases = await client.GetJsonAsync<GitHubRelease[]>(new Uri(GitHubApi, $"repos/{source.Repo}/releases?per_page=10"), null, cancellationToken);
        // The newest one with the asset: a project may publish another line's releases among them (Metamod:Source's
        // stable 1.12 between its 2.0 builds for Counter-Strike 2).
        var published = releases.Where(r => !r.Draft).ToList();
        return published.Find(r => Matching(r, pattern).Count > 0) ?? published.FirstOrDefault()
            ?? throw Failed("addon.no_release", $"{source.Repo} has no release.");
    }

    /// <param name="within">Only this folder of the archive, unpacked as its root (a Thunderstore package's); all of it when null or empty.</param>
    /// <param name="keep">Files written only while they are missing, and never removed (<see cref="InstallAsync"/>).</param>
    private AddonRecord Unpack(string serverDirectory, AddonDefinition addon, string release, string asset, string sha256, Stream download,
        AddonRecord? previous, string? within = null, IReadOnlyCollection<string>? keep = null)
    {
        using var archive = Open(download, asset, within);
        return Unpack(serverDirectory, addon, release, asset, sha256, archive, previous, keep);
    }

    private AddonRecord Unpack(string serverDirectory, AddonDefinition addon, string release, string asset, string sha256, ServerArchive archive,
        AddonRecord? previous, IReadOnlyCollection<string>? keep = null)
    {
        var kept = new HashSet<string>(keep ?? [], StringComparer.OrdinalIgnoreCase);
        var entries = new List<string>();
        var programs = new HashSet<int>();
        long total = 0;
        foreach (var (entryName, length, program) in archive.Files())
        {
            var name = entryName.Replace('\\', '/');
            var path = addon.Target.Length == 0 ? name : $"{addon.Target}/{name}";
            if (!IsAddonPath(path) || (kept.Count > 0 && HasShortNameSegment(path)))
            {
                throw Failed("addon.bad_archive", $"{asset} has an entry Pulsar does not unpack: '{ServerArchive.Short(entryName)}'.");
            }

            total += length;
            if (total > MaximumExtracted || entries.Count >= MaximumEntries)
            {
                throw Failed("addon.bad_archive", $"{asset} is larger than Pulsar unpacks.");
            }

            if (program && platform == ManifestValidator.LinuxX64)
            {
                programs.Add(entries.Count);
            }

            entries.Add(path);
        }

        // A file counts as the game's (replaced, not removed with the addon) when it was there before the addon was.
        var ownedBefore = new HashSet<string>(previous?.Added ?? [], StringComparer.OrdinalIgnoreCase);
        HashSet<string>? others = null;
        HashSet<string> OtherAddonsFiles() => others ??= new HashSet<string>(files.ListFiles(serverDirectory, recordDirectory, MaximumRecords)
            .Select(f => f.Name).Where(n => n.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !n.Equals($"{addon.Key}.json", StringComparison.OrdinalIgnoreCase))
            .SelectMany(n => Read(serverDirectory, n[..^5])?.Added ?? []), StringComparer.OrdinalIgnoreCase);
        var replacedBefore = new HashSet<string>(previous?.Replaced ?? [], StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        var replaced = new List<string>();
        var skipped = new HashSet<int>();
        for (var index = 0; index < entries.Count; index++)
        {
            var path = entries[index];
            bool existed;
            using (var existing = files.OpenRead(serverDirectory, path))
            {
                existed = existing is not null;
            }

            if (existed && kept.Contains(path))
            {
                skipped.Add(index);
            }

            // Another installed addon's file it writes over (AMX Mod X's cstrike settings over its base's): written, but neither
            // its own (a removal leaves it to the other) nor the game's (no update restores it).
            if (existed && !ownedBefore.Contains(path) && !replacedBefore.Contains(path) && !kept.Contains(path) && OtherAddonsFiles().Contains(path))
            {
                continue;
            }

            // A kept file found there is the addon's settings left by an earlier install (or its other build), not the game's:
            // a removal must not take it for a game file to restore.
            if (replacedBefore.Contains(path) || (existed && !ownedBefore.Contains(path) && !kept.Contains(path)))
            {
                replaced.Add(path);
            }
            else
            {
                added.Add(path);
            }
        }

        // Game files an older release replaced stay replaced when this one no longer ships them: they still hold its copy.
        var replacing = replaced.Union(previous?.Replaced ?? [], StringComparer.OrdinalIgnoreCase).ToList();

        // Recorded before the first file is written, so an unpacking that fails midway leaves a record a retry or a removal
        // trusts: what this attempt adds stays the addon's. No asset: a retry never takes it as installed.
        Write(serverDirectory, new AddonRecord(addon.Key, previous?.Release ?? "", "", "",
            [.. ownedBefore.Union(added, StringComparer.OrdinalIgnoreCase).Except(replacing, StringComparer.OrdinalIgnoreCase)], replacing));
        archive.Extract((index, content) =>
        {
            if (!skipped.Contains(index))
            {
                files.Write(serverDirectory, entries[index], content);
                if (programs.Contains(index))
                {
                    files.SetExecutable(serverDirectory, entries[index]);
                }
            }
        });

        // Files of the previous release the new one does not have (the kept ones stay, and where files are kept nothing is
        // removed by a short name, which could be a kept file's).
        var current = entries.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var old in ownedBefore.Where(p => !current.Contains(p) && !kept.Contains(p) && (kept.Count == 0 || !HasShortNameSegment(p))))
        {
            Delete(serverDirectory, old);
        }

        return new AddonRecord(addon.Key, release, asset, sha256.ToLowerInvariant(), added, replacing);
    }

    /// <summary>
    /// The asset written as <paramref name="saveAs"/> in the target (<see cref="InstallAsync"/>): the release's one file.
    /// A file the previous release wrote elsewhere is removed; one the game had there before is the game's (replaced).
    /// </summary>
    private AddonRecord WriteFile(string serverDirectory, AddonDefinition addon, string release, string asset, string sha256, Stream download,
        AddonRecord? previous, string saveAs)
    {
        var path = addon.Target.Length == 0 ? saveAs : $"{addon.Target}/{saveAs}";
        if (!IsAddonPath(path))
        {
            throw Failed("addon.bad_archive", $"{asset} cannot be written as '{saveAs}'.");
        }

        var ownedBefore = new HashSet<string>(previous?.Added ?? [], StringComparer.OrdinalIgnoreCase);
        bool existed;
        using (var existing = files.OpenRead(serverDirectory, path))
        {
            existed = existing is not null;
        }

        var replaced = (previous?.Replaced ?? []).Contains(path, StringComparer.OrdinalIgnoreCase) || (existed && !ownedBefore.Contains(path));
        IReadOnlyList<string> added = replaced ? [] : [path];
        IReadOnlyList<string> replacing = replaced ? [path] : [];

        // Recorded first, without the asset, as Unpack does: a write that fails midway leaves a record a retry trusts.
        Write(serverDirectory, new AddonRecord(addon.Key, previous?.Release ?? "", "", "", [.. ownedBefore.Union(added, StringComparer.OrdinalIgnoreCase)
            .Except(replacing, StringComparer.OrdinalIgnoreCase)], replacing));
        files.Write(serverDirectory, path, download);
        foreach (var old in ownedBefore.Where(p => !p.Equals(path, StringComparison.OrdinalIgnoreCase)))
        {
            Delete(serverDirectory, old);
        }

        return new AddonRecord(addon.Key, release, asset, sha256.ToLowerInvariant(), added, replacing);
    }

    private void Write(string serverDirectory, AddonRecord record)
    {
        using var content = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(record, s_json));
        files.Write(serverDirectory, RecordPath(record.Key), content);
    }

    /// <param name="strict">A game file the addon edits: refused when it is not UTF-8 (<see cref="Utf8Text"/>).</param>
    private string? ReadText(string serverDirectory, string path, bool strict = false)
    {
        using var stream = files.OpenRead(serverDirectory, path);
        if (stream is null)
        {
            return null;
        }

        if (stream.Length > ConfigFileWriter.MaximumSize * 8)
        {
            throw Failed("addon.file_too_large", $"{path} is larger than Pulsar reads.");
        }

        using var bounded = BoundedFileContents.Read(stream, ConfigFileWriter.MaximumSize * 8);
        if (bounded is null)
        {
            throw Failed("addon.file_too_large", $"{path} is larger than Pulsar reads.");
        }

        if (strict)
        {
            return Utf8Text.Read(bounded, path);
        }

        using var reader = new StreamReader(bounded, Encoding.UTF8);
        return reader.ReadToEnd();
    }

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

    private string RecordPath(string key) => $"{recordDirectory}/{key}.json";

    /// <summary>
    /// A path an addon may own: inside the server directory, outside Pulsar's own files (<c>.pulsar</c>, by any case or
    /// by a first segment shaped like its 8.3 short name: addon files are written as SYSTEM).
    /// </summary>
    private static bool IsAddonPath(string path) => ManifestValidator.IsValidRelativePath(path) && !FileCommands.IsPulsarFolder(path);

    /// <summary>
    /// Whether a segment of <paramref name="path"/> is shaped like an 8.3 short name (COVERA~1, SERVER~1.INI): on a volume
    /// that keeps them it names another file than it reads as, so where files are kept it could reach one by that name.
    /// Elsewhere such names are ordinary files (foo~1.dll).
    /// </summary>
    private static bool HasShortNameSegment(string path) => path.Split('/').Any(s => ShortNameSegment().IsMatch(s));

    [GeneratedRegex(@"^[^.~]{1,6}~[0-9]+(\.[^.]{1,3})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ShortNameSegment();

    private static IEnumerable<string> Parents(string path)
    {
        for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
        {
            yield return path[..slash];
        }
    }

    private static GameProcessException Failed(string code, string message, Exception? inner = null) => new(code, message, inner);

    private static bool IsTarGz(string asset) => ServerArchive.IsTarGz(asset);

    private ServerArchive Open(Stream download, string asset, string? within) =>
        ServerArchive.Open(download, asset, within, MaximumExtracted + MaximumTarOverhead, MaximumEntries, message => Failed("addon.bad_archive", message),
            tarInZip: platform == ManifestValidator.LinuxX64);

    private sealed record ThunderstorePackage(ThunderstoreVersion? Latest);

    private sealed record ThunderstoreVersion(
        [property: JsonPropertyName("version_number")] string? VersionNumber,
        [property: JsonPropertyName("download_url")] string? DownloadUrl);

    [GeneratedRegex(@"^[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ThunderstoreVersionPattern();

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string? TagName,
        bool Draft,
        IReadOnlyList<GitHubAsset>? Assets);

    private sealed record GitHubAsset(
        string? Name,
        [property: JsonPropertyName("browser_download_url")] string? BrowserDownloadUrl,
        string? Digest);
}
