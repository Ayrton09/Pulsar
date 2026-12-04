using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Pulsar.Agent.Core.Files;
using Pulsar.Agent.Core.Processes;
using Pulsar.Contracts;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Servers;

/// <summary>What the agent wrote of a package (Pulsar 1.0.14), kept in <c>.pulsar/packages/&lt;package&gt;.json</c>: removed with it.</summary>
public sealed record PackageRecord(string Package, IReadOnlyList<string> Files);

/// <summary>Files a change left behind that it could not put back as they were (<see cref="ModInstaller.LeftPartial"/>): the panel's to replace.</summary>
public sealed record LeftFiles(IReadOnlyList<string> Files);

/// <summary>
/// Puts a mod catalog's files into a server and deletes others (<see cref="ChangeModsCommand"/>, Pulsar 1.0.9;
/// docs/architecture/04, "Mods"). Every file is downloaded first, over HTTPS from the catalog's own hosts, and checked
/// against its SHA-512 or SHA-1; only then are files deleted and written, so a failed download changes nothing, and a
/// write that fails puts back what was deleted or written over and deletes what was new (<see cref="Undo"/>). Files go
/// only into the folders the game's manifest names for its catalogs, ending as it says (<c>.jar</c>; uMod's <c>.cs</c>).
/// A Thunderstore package (Pulsar 1.0.14) is a zip, which Thunderstore publishes no checksum for, taken from its own hosts
/// only and unpacked into BepInEx's folder: its plugins and patchers each in a folder named after it, its configuration
/// only where there is none; what it wrote is recorded, and removed with it.
/// </summary>
public sealed class ModInstaller(IServerFiles files, HttpMessageHandler handler)
{
    public const string PackageRecords = ".pulsar/packages";

    /// <summary>
    /// The files a change left partial (Pulsar 1.0.17): the panel no longer lists them, so installing again may write over
    /// them; each is forgotten once a change writes or deletes it.
    /// </summary>
    public const string LeftFilesRecord = ".pulsar/mods-left.json";

    /// <summary>A write failed and the server's files could not all be put back as they were.</summary>
    public const string LeftPartial = "mods.left_partial";

    /// <summary>A mod or plugin larger than this is not one.</summary>
    public const long MaximumFile = 256L * 1024 * 1024;

    private const long MaximumUnpacked = 1024L * 1024 * 1024;
    private const int MaximumEntries = 5000;

    private const string UmodHost = "umod.org";

    // The catalogs' own CDNs only: Modrinth's, CurseForge's (whose edge redirects to its file host), and uMod's site, which
    // serves its plugins itself (Pulsar 1.0.14).
    private static readonly HashSet<string> s_hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cdn.modrinth.com", "edge.forgecdn.net", "mediafilez.forgecdn.net", UmodHost,
    };

    // Thunderstore's site, whose downloads redirect, and its CDNs.
    private static readonly HashSet<string> s_packageHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "thunderstore.io", "ccdn.thunderstore.io", "gcdn.thunderstore.io",
    };

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromMinutes(1);

    /// <param name="folders">The folders the game's manifest puts catalog files into.</param>
    /// <param name="packageFolders">The BepInEx folders it unpacks packages into (Thunderstore's).</param>
    /// <exception cref="GameProcessException">
    /// With a <c>mods.*</c> code; nothing was changed unless the code is <see cref="LeftPartial"/> (a write failed and what
    /// it changed could not all be put back: the files it removed or replaced may be gone).
    /// </exception>
    public async Task ChangeAsync(string serverDirectory, IReadOnlyDictionary<string, IReadOnlyList<string>> folders, IReadOnlyList<ModDownload> add,
        IReadOnlyList<string> remove, Func<string, double?, Task> progress, CancellationToken cancellationToken,
        IReadOnlySet<string>? packageFolders = null)
    {
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(add);
        ArgumentNullException.ThrowIfNull(remove);
        ArgumentNullException.ThrowIfNull(progress);
        packageFolders ??= new HashSet<string>();
        if (add.Count + remove.Count is 0 || add.Count + remove.Count > ChangeModsCommand.MaxFiles)
        {
            throw Failed("mods.invalid", $"A change adds or removes 1 to {ChangeModsCommand.MaxFiles} files.");
        }

        foreach (var path in add.Select(a => a.Path).Concat(remove))
        {
            if (!ModFiles.IsPath(path, folders) && !ModFiles.IsPackagePath(path, packageFolders))
            {
                throw Failed("mods.invalid_path", $"'{path}' is not a file of the game's mod folders.");
            }
        }

        foreach (var file in add)
        {
            // A package's own folder takes a package, unpacked; a file's path takes a file.
            if ((file.Layout is not null) != ModFiles.IsPackagePath(file.Path, packageFolders)
                || (file.Layout is not (null or ModTargetDefinition.BepInExLayout)))
            {
                throw Failed("mods.invalid", $"'{file.Path}' is not where its {(file.Layout is null ? "file" : "package")} goes.");
            }
        }

        if (add.Select(a => a.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != add.Count)
        {
            throw Failed("mods.invalid", "A file is added twice.");
        }

        // The panel replaces only the files it put there (those it removes in the same change): a file someone else put
        // in the folder under the same name stays theirs.
        var removed = new HashSet<string>(remove, StringComparer.OrdinalIgnoreCase);
        var left = LeftBehind(serverDirectory);
        foreach (var path in add.Where(a => a.Layout is null).Select(a => a.Path).Where(p => !removed.Contains(p) && !left.Contains(p)))
        {
            if (Exists(serverDirectory, path))
            {
                throw Failed("mods.file_exists", $"'{path}' is already on the server, and the panel did not put it there: delete or rename it first.");
            }
        }

        using var http = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        // uMod gives a request that does not name its program one download a minute (Pulsar 1.0.14), others 30.
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Pulsar-Agent", "1"));
        var client = new VerifiedDownloader(http, s_hosts, "mods", "the mod catalog") { StallTimeout = StallTimeout };
        var packageClient = new VerifiedDownloader(http, s_packageHosts, "mods", "the mod catalog") { StallTimeout = StallTimeout };
        var downloaded = new List<(ModDownload File, FileStream Content)>();
        try
        {
            for (var i = 0; i < add.Count; i++)
            {
                var file = add[i];
                var package = file.Layout is not null;
                if (file.Size is < 0 or > MaximumFile || (file.Algorithm is null && !(package && file.Hash.Length == 0)))
                {
                    throw Failed("mods.invalid", $"'{file.Path}' has no SHA-512 or SHA-1, or is larger than a mod.");
                }

                var address = VerifiedDownloader.Https(file.Url, "mods");
                // uMod's site serves a plugin only as /plugins/<its file>: nothing else there is a mod (the panel checks it too).
                if (string.Equals(address.Host, UmodHost, StringComparison.OrdinalIgnoreCase)
                    && address.AbsolutePath != $"/plugins/{file.Path[(file.Path.LastIndexOf('/') + 1)..]}")
                {
                    throw Failed("mods.untrusted_host", $"'{file.Url}' is not a plugin's file on uMod.");
                }

                var index = i;
                downloaded.Add((file, await (package ? packageClient : client).DownloadAsync(address, file.Algorithm, file.Algorithm is null ? null : file.Hash,
                    percent => progress(Steam.InstallStages.Downloading, (index + percent / 100) * 100 / add.Count), cancellationToken, MaximumFile)));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            await DisposeAsync(downloaded);
            throw Failed("mods.download_failed", $"A mod could not be downloaded: {ex.Message}", ex);
        }
        catch
        {
            await DisposeAsync(downloaded);
            throw;
        }

        try
        {
            // Every package is read and checked before anything changes: what it would write, and that it takes nobody's file.
            var unpacking = new List<(ModDownload File, ZipArchive Zip, IReadOnlyList<(ZipArchiveEntry Entry, string Path, bool Config)> Entries)>();
            try
            {
                foreach (var (file, content) in downloaded.Where(d => d.File.Layout is not null))
                {
                    content.Position = 0;
                    await FileArchives.CheckDirectoryAsync(content, cancellationToken);
                    var zip = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
                    unpacking.Add((file, zip, Plan(serverDirectory, file.Path, zip, removed, left)));
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or FileManagerException)
            {
                throw Failed("mods.bad_package", $"A package is not a zip Pulsar unpacks: {ex.Message}", ex);
            }

            await progress(Steam.InstallStages.Installing, null);
            using var undo = new Undo(files, serverDirectory);
            try
            {
                foreach (var path in remove)
                {
                    if (ModFiles.IsPackagePath(path, packageFolders))
                    {
                        RemovePackage(serverDirectory, path, undo);
                    }
                    else
                    {
                        undo.Keep(path);
                        Delete(serverDirectory, path);
                    }
                }

                foreach (var (file, content) in downloaded.Where(d => d.File.Layout is null))
                {
                    content.Position = 0;
                    undo.Keep(file.Path);
                    files.Write(serverDirectory, file.Path, content);
                }

                foreach (var (file, _, entries) in unpacking)
                {
                    WritePackage(serverDirectory, file.Path, entries, undo);
                }

                if (left.Count > 0 && left.Overlaps(undo.Touched))
                {
                    left.ExceptWith(undo.Touched);
                    RecordLeftBehind(serverDirectory, left);
                }
            }
            // The node's own files report theirs as files.* (GameProcessException), a test's or another's as IOException.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or GameProcessException)
            {
                var stuck = undo.PutBack();
                if (stuck.Count > 0)
                {
                    // The panel forgets every mod this change removed or replaced, not only those whose files are stuck: the
                    // files of the others, back as they were (or never touched), are taken as left behind too, so installing
                    // them again writes over them. A new file deleted again is nobody's and not listed.
                    left.UnionWith(stuck);
                    left.UnionWith(Forgotten(serverDirectory, remove, packageFolders));
                    RecordLeftBehind(serverDirectory, left);
                    throw Failed(LeftPartial, $"The mods could not all be written, nor the files they replaced all put back (install again those the server lists no more): {ex.Message}", ex);
                }

                throw Failed("mods.write_failed", $"The mods could not all be written, so the server's files were put back as they were: {ex.Message}", ex);
            }
            finally
            {
                foreach (var (_, zip, _) in unpacking)
                {
                    zip.Dispose();
                }
            }
        }
        finally
        {
            await DisposeAsync(downloaded);
        }
    }

    /// <summary>
    /// Where a package's file goes in BepInEx's folder <paramref name="folder"/>, by Thunderstore's layout (as mod managers
    /// unpack it): <c>plugins/</c> and <c>patchers/</c> into a folder named after the package, <c>config/</c> into BepInEx's
    /// own (<paramref name="config"/>), anything else beside its plugins; a leading <c>BepInEx/</c> is the same folder. Null
    /// for a folder's entry.
    /// </summary>
    public static string? PackageTarget(string folder, string package, string entry, out bool config)
    {
        ArgumentNullException.ThrowIfNull(entry);
        config = false;
        var name = entry.Replace('\\', '/');
        if (name.Length == 0 || name.EndsWith('/'))
        {
            return null;
        }

        if (name.StartsWith("BepInEx/", StringComparison.OrdinalIgnoreCase))
        {
            name = name["BepInEx/".Length..];
        }

        var slash = name.IndexOf('/', StringComparison.Ordinal);
        var rest = slash < 0 ? name : name[(slash + 1)..];
        switch (slash < 0 ? "" : name[..slash].ToUpperInvariant())
        {
            case "PLUGINS":
                return $"{folder}/plugins/{package}/{rest}";
            case "PATCHERS":
                return $"{folder}/patchers/{package}/{rest}";
            case "CONFIG":
                config = true;
                return $"{folder}/config/{rest}";
            default:
                return $"{folder}/plugins/{package}/{name}";
        }
    }

    /// <summary>A package's files and where each goes, checked: plain relative paths, outside Pulsar's folder, within limits, nobody else's.</summary>
    private List<(ZipArchiveEntry Entry, string Path, bool Config)> Plan(string serverDirectory, string packagePath, ZipArchive zip,
        HashSet<string> removed, HashSet<string> left)
    {
        var (folder, package) = ModFiles.SplitPackagePath(packagePath);
        var replacing = removed.Contains(packagePath);
        var record = replacing ? Record(serverDirectory, folder, package) : null;
        var ownedSet = new HashSet<string>(record?.Files ?? [], StringComparer.OrdinalIgnoreCase);
        ownedSet.UnionWith(left);
        var entries = new List<(ZipArchiveEntry Entry, string Path, bool Config)>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            if (PackageTarget(folder, package, entry.FullName, out var config) is not { } path)
            {
                continue;
            }

            if (!ManifestValidator.IsValidRelativePath(path) || FileCommands.IsPulsarFolder(path) || !targets.Add(path))
            {
                throw Failed("mods.bad_package", $"{package} has an entry Pulsar does not unpack: '{entry.FullName}'.");
            }

            total += entry.Length;
            if (total > MaximumUnpacked || entries.Count >= MaximumEntries)
            {
                throw Failed("mods.bad_package", $"{package} is larger than Pulsar unpacks.");
            }

            // Its configuration goes only where there is none; any other file only where nobody else put one (the
            // package being replaced put those it recorded, or, its record lost, those in its own folders).
            if (!config && !ownedSet.Contains(path) && !(replacing && record is null && InOwnFolders(folder, package, path)) && Exists(serverDirectory, path))
            {
                throw Failed("mods.file_exists", $"'{path}' is already on the server, and the panel did not put it there: delete or rename it first.");
            }

            entries.Add((entry, path, config));
        }

        return entries;
    }

    /// <summary>Records what it writes before the first file, so a failure midway leaves a record its removal trusts.</summary>
    private void WritePackage(string serverDirectory, string packagePath, IReadOnlyList<(ZipArchiveEntry Entry, string Path, bool Config)> entries,
        Undo undo)
    {
        var (_, package) = ModFiles.SplitPackagePath(packagePath);
        var written = entries.Where(e => !e.Config || !Exists(serverDirectory, e.Path)).ToList();
        undo.Keep(RecordPath(package));
        WriteRecord(serverDirectory, new PackageRecord(package, [.. written.Where(e => !e.Config).Select(e => e.Path)]));
        foreach (var (entry, path, _) in written)
        {
            using var content = BoundedEntryStream.Open(entry);
            undo.Keep(path);
            files.Write(serverDirectory, path, content);
        }
    }

    /// <summary>
    /// Deletes the files the package's record lists (its configuration stays), then its folders once empty, then the
    /// record. With its record lost, the files right in its own folders go.
    /// </summary>
    private void RemovePackage(string serverDirectory, string packagePath, Undo undo)
    {
        var (folder, package) = ModFiles.SplitPackagePath(packagePath);
        var listed = Record(serverDirectory, folder, package)?.Files ?? Loose(serverDirectory, folder, package);
        foreach (var path in listed)
        {
            undo.Keep(path);
            Delete(serverDirectory, path);
        }

        // Its folders, deepest first, as long as they are empty (a file someone else put there stays, with its folder).
        var directories = listed.SelectMany(Parents).Append($"{folder}/plugins/{package}").Append($"{folder}/patchers/{package}")
            .Where(d => InOwnFolders(folder, package, d + "/"))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(d => d.Count(c => c == '/')).ToList();
        foreach (var directory in directories)
        {
            try
            {
                files.DeleteEmptyDirectory(serverDirectory, directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not empty, or not there: it stays.
            }
        }

        undo.Keep(RecordPath(package));
        Delete(serverDirectory, RecordPath(package));

        static IEnumerable<string> Parents(string path)
        {
            for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
            {
                yield return path[..slash];
            }
        }
    }

    /// <summary>The files of what a change removed or replaced: the panel lists none of them after <see cref="LeftPartial"/>.</summary>
    private List<string> Forgotten(string serverDirectory, IReadOnlyList<string> remove, IReadOnlySet<string> packageFolders)
    {
        var forgotten = new List<string>();
        foreach (var path in remove)
        {
            if (!ModFiles.IsPackagePath(path, packageFolders))
            {
                forgotten.Add(path);
                continue;
            }

            try
            {
                var (folder, package) = ModFiles.SplitPackagePath(path);
                forgotten.AddRange(Record(serverDirectory, folder, package)?.Files ?? Loose(serverDirectory, folder, package));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameProcessException)
            {
                // Its record cannot be read now: only its files that are stuck are listed.
            }
        }

        return forgotten;
    }

    /// <summary>The files right in a package's own folders, for a package whose record is lost.</summary>
    private List<string> Loose(string serverDirectory, string folder, string package)
    {
        var loose = new List<string>();
        foreach (var directory in new[] { $"{folder}/plugins/{package}", $"{folder}/patchers/{package}" })
        {
            try
            {
                loose.AddRange(files.ListFiles(serverDirectory, directory, MaximumEntries).Select(f => $"{directory}/{f.Name}"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not there, or not a folder Pulsar reads: nothing to delete there.
            }
        }

        return loose;
    }

    /// <summary>A path inside the package's own folders of plugins or patchers.</summary>
    private static bool InOwnFolders(string folder, string package, string path) =>
        path.StartsWith($"{folder}/plugins/{package}/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith($"{folder}/patchers/{package}/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Its record, keeping only paths in its own folders: the server's account can write <c>.pulsar</c>, not choose what the agent deletes.</summary>
    private PackageRecord? Record(string serverDirectory, string folder, string package)
    {
        try
        {
            using var stream = files.OpenRead(serverDirectory, RecordPath(package));
            using var bounded = stream is null ? null : BoundedFileContents.Read(stream, 4 * 1024 * 1024);
            if (bounded is null)
            {
                return null;
            }

            var record = JsonSerializer.Deserialize<PackageRecord>(bounded, s_json);
            return record is null ? null : record with
            {
                Files = [.. (record.Files ?? []).Where(p => p is not null && ManifestValidator.IsValidRelativePath(p) && InOwnFolders(folder, package, p))],
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void WriteRecord(string serverDirectory, PackageRecord record)
    {
        using var content = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(record, s_json));
        files.Write(serverDirectory, RecordPath(record.Package), content);
    }

    private static string RecordPath(string package) => $"{PackageRecords}/{package}.json";

    /// <summary>The files changes left partial, plain paths outside Pulsar's folder only (the server's account can write <c>.pulsar</c>).</summary>
    private HashSet<string> LeftBehind(string serverDirectory)
    {
        var left = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = files.OpenRead(serverDirectory, LeftFilesRecord);
            using var bounded = stream is null ? null : BoundedFileContents.Read(stream, 1024 * 1024);
            if (bounded is not null && JsonSerializer.Deserialize<LeftFiles>(bounded, s_json) is { Files: { } listed })
            {
                left.UnionWith(listed.Where(p => p is not null && ManifestValidator.IsValidRelativePath(p) && !FileCommands.IsPulsarFolder(p)).Take(MaximumEntries));
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Unreadable: nothing is taken as left behind.
        }

        return left;
    }

    /// <summary>Records them, as far as it can: a record not written only leaves a file to delete by hand, as before.</summary>
    private void RecordLeftBehind(string serverDirectory, HashSet<string> left)
    {
        try
        {
            if (left.Count == 0)
            {
                files.Delete(serverDirectory, LeftFilesRecord);
                return;
            }

            using var content = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new LeftFiles([.. left.Order(StringComparer.Ordinal)]), s_json));
            files.Write(serverDirectory, LeftFilesRecord, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameProcessException)
        {
            // Left as it was.
        }
    }

    private bool Exists(string serverDirectory, string path)
    {
        try
        {
            using var existing = files.OpenRead(serverDirectory, path);
            return existing is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // something is there, a link or a file in use: not a file to replace
        }
    }

    private void Delete(string serverDirectory, string path)
    {
        try
        {
            files.Delete(serverDirectory, path);
        }
        catch (DirectoryNotFoundException)
        {
            // Its folder is gone already.
        }
    }

    private static async Task DisposeAsync(List<(ModDownload File, FileStream Content)> downloaded)
    {
        foreach (var (_, content) in downloaded)
        {
            await content.DisposeAsync();
        }

        downloaded.Clear();
    }

    private static GameProcessException Failed(string code, string message, Exception? inner = null) => new(code, message, inner);

    /// <summary>
    /// What a change deleted or wrote over, copied first (into temporary files of the agent's, gone once closed), and the
    /// files it created: <see cref="PutBack"/> deletes those and writes the copies back. A path is kept once, as it was
    /// before the change.
    /// </summary>
    private sealed class Undo(IServerFiles files, string serverDirectory) : IDisposable
    {
        private readonly Dictionary<string, FileStream?> _before = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Copies the file at <paramref name="path"/> before it is deleted or written; none there is one to delete again.</summary>
        public void Keep(string path)
        {
            if (_before.ContainsKey(path))
            {
                return;
            }

            using var existing = files.OpenRead(serverDirectory, path);
            FileStream? copy = null;
            if (existing is not null)
            {
                copy = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
                try
                {
                    // The copy goes to the agent's own temporary folder, on the system's drive: no more of the server's
                    // file than a mod may be (its game can put anything under a mod's name, and grow it meanwhile).
                    var buffer = new byte[81920];
                    long copied = 0;
                    int read;
                    while ((read = existing.Read(buffer)) > 0)
                    {
                        copied += read;
                        if (copied > MaximumFile)
                        {
                            throw Failed("mods.file_too_large",
                                $"'{path}' on the server is larger than any mod ({MaximumFile / (1024 * 1024)} MiB): it is not the file the panel put there. Delete or rename it first.");
                        }

                        copy.Write(buffer, 0, read);
                    }
                }
                catch
                {
                    copy.Dispose();
                    throw;
                }
            }

            _before[path] = copy;
        }

        /// <summary>Every path the change deleted or wrote (or was about to).</summary>
        public IReadOnlyCollection<string> Touched => _before.Keys;

        /// <summary>Puts every kept path back as it was; returns those that could not be.</summary>
        public List<string> PutBack()
        {
            var stuck = new List<string>();
            foreach (var (path, copy) in _before)
            {
                try
                {
                    if (copy is null)
                    {
                        files.Delete(serverDirectory, path);
                    }
                    else
                    {
                        copy.Position = 0;
                        files.Write(serverDirectory, path, copy);
                    }
                }
                catch (DirectoryNotFoundException) when (copy is null)
                {
                    // Never created.
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameProcessException)
                {
                    stuck.Add(path);
                }
            }

            return stuck;
        }

        public void Dispose()
        {
            foreach (var copy in _before.Values)
            {
                copy?.Dispose();
            }
        }
    }
}
