using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Steam;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Servers;

/// <summary>Runs the server's game program with these arguments, as the server's account, in its folder.</summary>
public delegate Task GameRunner(IReadOnlyList<string> arguments, CancellationToken cancellationToken);

/// <summary>
/// Installs Factorio's headless server (<see cref="FactorioServerStep"/>, Pulsar 1.1.9, Linux only) from the game's own
/// site: the latest stable version comes from <see cref="ReleasesUrl"/>, its SHA-256 from <see cref="ChecksumsUrl"/>, and
/// the .tar.xz from the site's download address, which sends it from <c>dl.factorio.com</c> (every redirect checked). The
/// node's <c>xz</c> only decompresses the checked archive into a temporary tar, which the agent reads itself: only files
/// of the game's <c>bin</c> and <c>data</c> folders and its <c>config-path.cfg</c>, below the archive's top
/// <c>factorio</c> folder, are written, through the agent's link-safe file access. <see cref="Marker"/> records the version
/// and its files, so an update removes the files the new version no longer has and the same version is not downloaded
/// again. Then, while the server has no save, it writes <see cref="FactorioServerStep.ModList"/> (if missing) and has the
/// game make <see cref="FactorioServerStep.FirstSave"/>.
/// </summary>
/// <param name="run">Runs the game as the server's account; without it, a server with no save cannot be given one.</param>
public sealed partial class FactorioInstaller(IServerFiles files, HttpMessageHandler handler, GameRunner? run)
{
    /// <summary>The game's latest versions of each build.</summary>
    public static readonly Uri ReleasesUrl = new("https://factorio.com/api/latest-releases");

    /// <summary>The SHA-256 of every file the site publishes, one per line.</summary>
    public static readonly Uri ChecksumsUrl = new("https://factorio.com/download/sha256sums/");

    /// <summary>The installed version, then its files.</summary>
    public const string Marker = ".pulsar/factorio.txt";

    /// <summary>The game's program, whose presence says it is installed.</summary>
    public const string Program = "bin/x64/factorio";

    private const string Top = "factorio/";
    private const long MaximumDownload = 512L * 1024 * 1024;
    private const long MaximumExtracted = 2L * 1024 * 1024 * 1024;
    private const long MaximumTarOverhead = 64L * 1024 * 1024;
    private const int MaximumEntries = 50_000;
    private const int MaximumMarkerSize = 4 * 1024 * 1024; // a version lists about 4,000 files

    private static readonly HashSet<string> s_hosts = new(StringComparer.OrdinalIgnoreCase) { "factorio.com", "dl.factorio.com" };

    /// <summary>A download that stops sending for this long is abandoned.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Decompresses the checked .tar.xz (the first stream) into the tar (the second): the node's <c>xz</c>, which reads and
    /// writes only its standard streams. Tests give another.
    /// </summary>
    public Func<Stream, Stream, CancellationToken, Task> Decompress { get; init; } = DecompressWithXzAsync;

    /// <summary>Installs <paramref name="version"/> (or the latest), unless it is the one installed, then a first world; returns its version.</summary>
    /// <param name="version">A version ("2.1.25"), or null or <see cref="FactorioServerStep.Latest"/> for the latest stable one.</param>
    /// <param name="spaceAge">Whether a first world uses the Space Age expansion.</param>
    /// <exception cref="GameProcessException">With a <c>factorio.*</c> code.</exception>
    public async Task<string> InstallAsync(string serverDirectory, string? version, bool spaceAge, Func<string, double?, Task> progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        string chosen;
        using (var http = Client())
        {
            var client = Downloader(http);
            try
            {
                await progress(InstallStages.Preparing, null);
                var (name, fileName, sha256) = await ChooseAsync(client, version, cancellationToken);
                chosen = name;
                var installed = ReadMarker(serverDirectory);
                // A world still to be made runs the game's program: then always the one this install just checked, never
                // one the server's account may have put in its place (the marker is that account's to write too).
                if (installed?.Version != name || !HasSave(serverDirectory) || files.OpenRead(serverDirectory, Program) is not { } existing)
                {
                    await InstallFilesAsync(client, serverDirectory, name, fileName, sha256, installed?.Files ?? [], progress, cancellationToken);
                }
                else
                {
                    existing.Dispose();
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidDataException
                                           || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                throw Failed("factorio.download_failed", $"The Factorio server could not be installed: {ex.Message}", ex);
            }
        }

        await FirstWorldAsync(serverDirectory, spaceAge, cancellationToken);
        return chosen;
    }

    /// <summary>Whether the version the step would install is another than the installed one (an update check).</summary>
    /// <exception cref="GameProcessException">With a <c>factorio.*</c> code.</exception>
    public async Task<GameBuild> CheckAsync(string serverDirectory, string? version, CancellationToken cancellationToken)
    {
        using var http = Client();
        try
        {
            var latest = string.IsNullOrEmpty(version) || version == FactorioServerStep.Latest;
            // A pinned version is checked against the list of checksums when it is installed; a check only compares names.
            var chosen = latest ? await LatestAsync(Downloader(http), cancellationToken) : Pinned(version!);
            var installed = ReadMarker(serverDirectory)?.Version;
            return new GameBuild(installed, chosen, installed != chosen);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw Failed("factorio.download_failed", $"Factorio's versions could not be read: {ex.Message}", ex);
        }
    }

    private async Task InstallFilesAsync(VerifiedDownloader client, string serverDirectory, string version, string fileName, string sha256,
        IReadOnlyList<string> previous, Func<string, double?, Task> progress, CancellationToken cancellationToken)
    {
        await using var download = await client.DownloadAsync(DownloadUrl(version), HashAlgorithmName.SHA256, sha256,
            percent => progress(InstallStages.Downloading, percent), cancellationToken, MaximumDownload);
        await progress(InstallStages.Installing, null);
        await using var tar = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        await using (var bounded = new BoundedWriteStream(tar, MaximumExtracted + MaximumTarOverhead,
                         () => Failed("factorio.bad_archive", "The Factorio server archive is larger than expected.")))
        {
            await Decompress(download, bounded, cancellationToken);
        }

        using var archive = ServerArchive.OpenTar(tar, fileName, MaximumExtracted + MaximumTarOverhead, MaximumEntries + 5_000,
            message => Failed("factorio.bad_archive", $"The Factorio server archive is not one Pulsar unpacks: {message}"));
        var entries = Entries(archive);

        // The marker goes first: a removal or an unpacking that fails midway leaves no version a retry takes as installed.
        Delete(serverDirectory, Marker);
        var current = entries.Select(e => e.Relative).ToHashSet(StringComparer.Ordinal);
        foreach (var old in previous.Where(f => !current.Contains(f)))
        {
            Delete(serverDirectory, old);
        }

        archive.Extract((index, content) =>
        {
            var (relative, program) = entries[index];
            files.Write(serverDirectory, relative, content);
            if (program)
            {
                files.SetExecutable(serverDirectory, relative);
            }
        });

        var marker = new StringBuilder().Append(version).Append('\n');
        foreach (var (relative, _) in entries)
        {
            marker.Append(relative).Append('\n');
        }

        using var markerContent = new MemoryStream(Encoding.UTF8.GetBytes(marker.ToString()));
        files.Write(serverDirectory, Marker, markerContent);
    }

    /// <summary>
    /// While the server has no save: the mods list with the expansion on or off (unless the server has one), then a world
    /// made by the game. A server with saves is left as it is.
    /// </summary>
    private async Task FirstWorldAsync(string serverDirectory, bool spaceAge, CancellationToken cancellationToken)
    {
        if (HasSave(serverDirectory))
        {
            return;
        }

        if (files.OpenRead(serverDirectory, FactorioServerStep.ModList) is { } existing)
        {
            existing.Dispose();
        }
        else
        {
            using var content = new MemoryStream(Encoding.UTF8.GetBytes(ModList(spaceAge)));
            files.Write(serverDirectory, FactorioServerStep.ModList, content);
        }

        if (run is null)
        {
            throw Failed("factorio.unavailable", "This agent cannot run Factorio here to make the server's first world.");
        }

        await run(["--create", FactorioServerStep.FirstSave], cancellationToken);
    }

    /// <summary>Whether the server's saves folder holds a save (a .zip).</summary>
    private bool HasSave(string serverDirectory)
    {
        try
        {
            return files.ListFiles(serverDirectory, FactorioServerStep.SaveFolder, 10_000)
                .Any(s => s.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
        }
        catch (IOException ex)
        {
            throw Failed("factorio.saves_unreadable", $"The server's {FactorioServerStep.SaveFolder} folder could not be read: {ex.Message}", ex);
        }
    }

    /// <summary>The game's mods list: its base game, and the expansion's mods on or off.</summary>
    public static string ModList(bool spaceAge)
    {
        var mods = new[] { new ModEntry("base", true) }.Concat(FactorioServerStep.ExpansionMods.Select(m => new ModEntry(m, spaceAge)));
        return JsonSerializer.Serialize(new ModListFile([.. mods]), s_indented) + "\n";
    }

    /// <summary>The version asked for (the latest stable one for "latest"), its file's name and its SHA-256.</summary>
    private static async Task<(string Version, string FileName, string Sha256)> ChooseAsync(VerifiedDownloader client, string? version,
        CancellationToken cancellationToken)
    {
        var latest = string.IsNullOrEmpty(version) || version == FactorioServerStep.Latest;
        var name = latest ? await LatestAsync(client, cancellationToken) : Pinned(version!);
        await using var sums = await client.DownloadAsync(ChecksumsUrl, null, null, _ => Task.CompletedTask, cancellationToken, VerifiedDownloader.MaximumMetadata);
        using var reader = new StreamReader(sums, Encoding.UTF8);
        // The headless server's archive: factorio-headless_linux_<version> since 2.0, factorio_headless_x64_<version> before.
        string[] names = [$"factorio-headless_linux_{name}.tar.xz", $"factorio_headless_x64_{name}.tar.xz"];
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (ChecksumLine().Match(line) is { Success: true } match && names.Contains(match.Groups[2].Value, StringComparer.Ordinal))
            {
                return (name, match.Groups[2].Value, match.Groups[1].Value);
            }
        }

        throw Failed("factorio.no_version", $"Factorio lists no headless server with a checksum for {name}.");
    }

    private static async Task<string> LatestAsync(VerifiedDownloader client, CancellationToken cancellationToken)
    {
        var releases = await client.GetJsonAsync<Releases>(ReleasesUrl, sha1: null, cancellationToken);
        // The version goes into the address, the marker and the console: only one of its shape.
        return releases.Stable?.Headless is { } headless && VersionPattern().IsMatch(headless)
            ? headless
            : throw Failed("factorio.no_version", "Factorio lists no stable headless server.");
    }

    private static string Pinned(string version) => VersionPattern().IsMatch(version)
        ? version
        : throw Failed("factorio.no_version", $"'{version}' is not a Factorio version (2.1.25).");

    /// <summary>The site's address for the version's headless server, which redirects to its download host.</summary>
    public static Uri DownloadUrl(string version) => new($"https://factorio.com/get-download/{version}/headless/linux64");

    /// <summary>
    /// The archive's files, without its top folder, and whether each is a program: only the game's <c>bin</c> and
    /// <c>data</c> folders and its <c>config-path.cfg</c>, nothing of the server's own (saves, mods, settings).
    /// </summary>
    private static List<(string Relative, bool Program)> Entries(ServerArchive archive)
    {
        var entries = new List<(string, bool)>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var (name, length, program) in archive.Files())
        {
            var relative = name.StartsWith(Top, StringComparison.Ordinal) ? name[Top.Length..] : null;
            if (relative is null || !ManifestValidator.IsValidRelativePath(relative) || !IsTheGamesOwn(relative) || !names.Add(relative))
            {
                throw Failed("factorio.bad_archive", $"The Factorio server archive has an unexpected entry '{name}'.");
            }

            total += length;
            if (total > MaximumExtracted || entries.Count >= MaximumEntries)
            {
                throw Failed("factorio.bad_archive", "The Factorio server archive is larger than expected.");
            }

            entries.Add((relative, program));
        }

        return entries.Any(e => e.Item1 == Program)
            ? entries
            : throw Failed("factorio.bad_archive", $"The Factorio server archive does not contain {Program}.");
    }

    /// <summary>A path of the game's own files: its programs, its data and the file that says where it writes.</summary>
    private static bool IsTheGamesOwn(string relative) =>
        relative == "config-path.cfg" || relative.StartsWith("bin/", StringComparison.Ordinal) || relative.StartsWith("data/", StringComparison.Ordinal);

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
        // A listed file is removed by an update: never one outside the game's own (its saves, mods, settings, Pulsar's).
        return lines.Length == 0
            ? null
            : (lines[0], [.. lines.Skip(1).Where(l => ManifestValidator.IsValidRelativePath(l) && IsTheGamesOwn(l))]);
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

    /// <summary>Where the node's xz may be: the system's own folders only, never one found through a search path.</summary>
    private static readonly string[] s_xzPaths = ["/usr/bin/xz", "/bin/xz"];

    /// <summary>The longest a decompression may take.</summary>
    private static readonly TimeSpan s_xzTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The node's xz (by its full path in the system's folders, with none of the agent's environment, for at most
    /// <see cref="s_xzTimeout"/>): reads the archive on its standard input, writes the tar on its standard output.
    /// </summary>
    private static async Task DecompressWithXzAsync(Stream archive, Stream tar, CancellationToken cancellationToken)
    {
        var xz = s_xzPaths.FirstOrDefault(File.Exists)
            ?? throw Failed("factorio.no_xz", "Factorio's server comes as a .tar.xz, and this node has no xz to decompress it: install xz-utils.");
        var start = new ProcessStartInfo(xz)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = "/",
        };
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";
        start.Environment["LC_ALL"] = "C";
        foreach (var argument in new[] { "--decompress", "--stdout", "--quiet", "--memlimit-decompress=1GiB" })
        {
            start.ArgumentList.Add(argument);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(s_xzTimeout);
        try
        {
            await RunXzAsync(start, archive, tar, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Failed("factorio.bad_archive", "xz took too long to decompress the Factorio server archive.");
        }
    }

    private static async Task RunXzAsync(ProcessStartInfo start, Stream archive, Stream tar, CancellationToken cancellationToken)
    {

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("xz did not start.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw Failed("factorio.no_xz", "Factorio's server comes as a .tar.xz, and this node has no xz to decompress it: install xz-utils.", ex);
        }

        using (process)
        {
            Task? feed = null;
            try
            {
                feed = Task.Run(async () =>
                {
                    try
                    {
                        await archive.CopyToAsync(process.StandardInput.BaseStream, cancellationToken);
                    }
                    finally
                    {
                        process.StandardInput.Close();
                    }
                }, cancellationToken);
                var errors = process.StandardError.ReadToEndAsync(cancellationToken);
                await process.StandardOutput.BaseStream.CopyToAsync(tar, cancellationToken);
                IOException? fed = null;
                try
                {
                    await feed;
                }
                catch (IOException ex)
                {
                    fed = ex; // xz stopped reading: what it says, or its exit code, tells why
                }

                await process.WaitForExitAsync(cancellationToken);
                if (process.ExitCode != 0 || fed is not null)
                {
                    var message = (await errors).Trim();
                    throw Failed("factorio.bad_archive",
                        $"xz could not decompress the Factorio server archive{(message.Length > 0 ? $": {message[..Math.Min(message.Length, 200)]}" : ".")}");
                }
            }
            catch
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }

                if (feed is not null)
                {
                    try
                    {
                        await feed; // observed, so it never fails on a disposed process later
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or ObjectDisposedException)
                    {
                        // the decompression failed already
                    }
                }

                throw;
            }
        }
    }

    private HttpClient Client()
    {
        var http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Pulsar-Agent", "1"));
        return http;
    }

    private VerifiedDownloader Downloader(HttpClient http) => new(http, s_hosts, "factorio", "Factorio") { StallTimeout = StallTimeout };

    private static GameProcessException Failed(string code, string message, Exception? inner = null) => new(code, message, inner);

    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

    [GeneratedRegex(@"^[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,4}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^([0-9a-f]{64})  ([A-Za-z0-9._-]{1,128})\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChecksumLine();

    private sealed record Releases([property: JsonPropertyName("stable")] Builds? Stable);

    private sealed record Builds([property: JsonPropertyName("headless")] string? Headless);

    private sealed record ModListFile([property: JsonPropertyName("mods")] IReadOnlyList<ModEntry> Mods);

    private sealed record ModEntry([property: JsonPropertyName("name")] string Name, [property: JsonPropertyName("enabled")] bool Enabled);

    /// <summary>Writes to another stream up to a number of bytes in all; writing further throws what <c>tooLarge</c> makes.</summary>
    private sealed class BoundedWriteStream(Stream inner, long maximum, Func<Exception> tooLarge) : Stream
    {
        private long _written;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _written;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Count(buffer.Length);
            inner.Write(buffer);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Count(buffer.Length);
            await inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        private void Count(int length)
        {
            _written += length;
            if (_written > maximum)
            {
                throw tooLarge();
            }
        }
    }
}
