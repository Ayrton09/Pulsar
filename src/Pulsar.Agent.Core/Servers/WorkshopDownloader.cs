using System.Globalization;
using System.Text;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Steam;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Servers;

/// <summary>
/// Downloads a server's Workshop items before every start and lists them in the game's file (Pulsar 1.1.0,
/// <see cref="WorkshopDownload"/>: Conan Exiles' mods in <c>ConanSandbox/Mods/modlist.txt</c>). SteamCMD runs as the
/// server's account, anonymously, into the server's own <c>steamapps/workshop/content</c>; it updates the items it has.
/// </summary>
/// <param name="download">Runs SteamCMD (<see cref="SteamCmdRunner.RunAsync(SteamCmdJob, Func{string, double?, Task}, ServerConsole?, CancellationToken)"/>).</param>
public sealed class WorkshopDownloader(Func<SteamCmdJob, ServerConsole, CancellationToken, Task> download, IServerFiles files, TimeProvider clock)
{
    /// <summary>The record of the lines the panel wrote, beside a config file's lists (<see cref="ConfigListRecords"/>).</summary>
    public const string RecordKey = "workshop";

    /// <summary>The most entries an item's folder may hold (files and folders): more and it is not listed.</summary>
    private const int MaxFilesPerItem = 1024;

    public async Task PrepareAsync(ServerDefinition definition, ServerConsole console, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(console);
        foreach (var workshop in definition.Plan.WorkshopDownloads)
        {
            if (workshop.Ids.Count > 0)
            {
                var job = new SteamCmdJob(definition.ServerId, definition.Directory, definition.Identity, checked((int)workshop.AppId), null, null, Validate: false)
                {
                    WorkshopItems = workshop.Ids,
                };
                try
                {
                    await download(job, console, cancellationToken);
                    foreach (var id in workshop.Ids.Where(id => Files(definition.Directory, workshop, id).Count == 0))
                    {
                        // A mod of another game, or one whose files are in a folder of its own: the game would not load it.
                        console.Note(string.Create(CultureInfo.InvariantCulture,
                            $"Workshop item {id} has no {workshop.Extension} file the game can load; it is not listed"), clock.GetUtcNow());
                    }
                }
                catch (GameProcessException ex)
                {
                    // Steam down or an item gone: the server still starts with what it has, unless an item is missing.
                    if (workshop.Ids.Any(id => Files(definition.Directory, workshop, id).Count == 0))
                    {
                        throw new GameProcessException("workshop.download_failed",
                            $"Its Workshop items could not be downloaded ({ex.Message}). Check their ids, or try again later.", ex);
                    }

                    console.Note($"The Workshop items could not be updated ({ex.Message}); starting with the ones already downloaded", clock.GetUtcNow());
                }
            }

            try
            {
                WriteList(definition.Directory, workshop, console);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new GameProcessException("workshop.list_failed", $"{workshop.ListFile} could not be written: {ex.Message}", ex);
            }
        }
    }

    /// <summary>The item's files that are listed, by name, as SteamCMD left them.</summary>
    private List<string> Files(string serverRoot, RenderedWorkshopDownload workshop, ulong id)
    {
        IReadOnlyList<(string Name, DateTimeOffset LastWrite)> found;
        try
        {
            found = files.ListFiles(serverRoot, Folder(workshop, id), MaxFilesPerItem);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameProcessException)
        {
            return [];
        }

        // A name with a line break or other control character would add lines of its own to the list.
        return [.. found.Select(f => f.Name)
            .Where(name => name.EndsWith(workshop.Extension, StringComparison.OrdinalIgnoreCase) && !name.Any(char.IsControl))
            .Order(StringComparer.Ordinal)];
    }

    private static string Folder(RenderedWorkshopDownload workshop, ulong id) =>
        string.Create(CultureInfo.InvariantCulture, $"steamapps/workshop/content/{workshop.AppId}/{id}");

    private void WriteList(string serverRoot, RenderedWorkshopDownload workshop, ServerConsole console)
    {
        var lines = workshop.Ids
            .SelectMany(id => Files(serverRoot, workshop, id).Select(name => Path.GetFullPath(Path.Combine(serverRoot, Folder(workshop, id), name))))
            .ToList();
        string? existing = null;
        using (var stream = files.OpenRead(serverRoot, workshop.ListFile))
        {
            if (stream is not null)
            {
                if (stream.Length > ConfigFileWriter.MaximumSize)
                {
                    throw new GameProcessException("workshop.list_too_large", $"{workshop.ListFile} is larger than {ConfigFileWriter.MaximumSize / 1024} KiB.");
                }

                existing = Utf8Text.Read(stream, workshop.ListFile);
            }
        }

        var previous = ConfigListRecords.Read(files, serverRoot, workshop.ListFile)?.GetValueOrDefault(RecordKey) ?? [];
        if (existing is null && lines.Count == 0)
        {
            return;
        }

        var text = Merge(existing, previous, lines);
        if (text != existing)
        {
            // Recorded first, old and new: lines written without a record would stay as if users had added them.
            if (!Record(serverRoot, workshop, [.. previous.Union(lines, StringComparer.Ordinal)]))
            {
                console.Note($"Pulsar could not keep which lines of {workshop.ListFile} are its own; those of mods taken out may stay", clock.GetUtcNow());
            }

            using var content = new MemoryStream(new UTF8Encoding(false).GetBytes(text));
            files.Write(serverRoot, workshop.ListFile, content);
        }

        Record(serverRoot, workshop, lines);
    }

    private bool Record(string serverRoot, RenderedWorkshopDownload workshop, IReadOnlyList<string> lines) =>
        ConfigListRecords.Write(files, serverRoot, workshop.ListFile, new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [RecordKey] = lines });

    /// <summary>
    /// The panel's lines first, in its order (the game's load order), then the lines users added; those the panel wrote
    /// last time and no longer lists go. Blank lines go.
    /// </summary>
    public static string Merge(string? existing, IReadOnlyList<string> previous, IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(lines);
        var newline = (existing?.Contains("\r\n", StringComparison.Ordinal) ?? OperatingSystem.IsWindows()) ? "\r\n" : "\n";
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var ours = new HashSet<string>(previous.Concat(lines), comparer);
        var kept = (existing ?? "").Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0 && !ours.Contains(l.Trim()));
        var all = lines.Concat(kept).ToList();
        return all.Count == 0 ? "" : string.Join(newline, all) + newline;
    }
}
