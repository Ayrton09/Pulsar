using System.Formats.Tar;
using System.IO.Compression;

namespace Pulsar.Agent.Core.Servers;

/// <summary>
/// A downloaded archive the agent unpacks into a server's folder (an addon's, a release's, a runtime's): its files
/// (folders left out), then their contents, by their place in that list. A zip, a .tar.gz, or on a Linux node a zip
/// whose only file is a .tar at its root (TShock's Linux builds, packed so to keep their programs' execute bits), read
/// as that tar.
/// </summary>
internal abstract class ServerArchive : IDisposable
{
    /// <summary>Each file, its length and whether it is a program (an execute bit in a tar, which Linux sets on the copy).</summary>
    public abstract IReadOnlyList<(string Name, long Length, bool Program)> Files();

    public abstract void Extract(Action<int, Stream> write);

    public abstract void Dispose();

    /// <summary>
    /// A plain tar the agent decompressed itself (Pulsar 1.1.9: Factorio's .tar.xz, through the node's xz), read with the
    /// same rules as a .tar.gz's.
    /// </summary>
    /// <param name="tar">The tar (a file: it is read twice), left open.</param>
    /// <param name="siblingLinks">
    /// A symbolic link to a file of its own folder (a Linux build's <c>lib/libpcre.so.1 → libpcre.so.1.2.10</c>) is written
    /// as a copy of that file instead of being refused (Pulsar 1.1.9, a <c>download</c> step's archive). No link is ever
    /// written; one to anything else (another folder, a link, a missing file) still fails the archive.
    /// </param>
    public static ServerArchive OpenTar(Stream tar, string name, long maximumRead, int maximumEntries, Func<string, Exception> refused,
        bool siblingLinks = false) =>
        new TarServerArchive(open: null, tar, name, maximumRead, maximumEntries, refused, siblingLinks: siblingLinks);

    /// <summary>
    /// Only the files of <paramref name="within"/>, named from it (Pulsar 1.1.9: a <c>download</c> step's tar, whose
    /// versioned top folder is left out); the archive itself when it is null or empty. Other files are not written.
    /// </summary>
    public static ServerArchive Within(ServerArchive archive, string? within) =>
        string.IsNullOrEmpty(within) ? archive : new WithinServerArchive(archive, within);

    /// <summary>An archive's name in a message: a tar's names have no length limit.</summary>
    internal static string Short(string text) => text.Length <= 120 ? text : text[..119] + "…";

    public static bool IsTarGz(string name) =>
        name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);

    /// <param name="download">The verified download (a file: a tar is read twice).</param>
    /// <param name="name">The download's file name, which tells a .tar.gz.</param>
    /// <param name="within">Only this folder of a zip, unpacked as its root; all of it when null or empty.</param>
    /// <param name="maximumRead">The most a tar may decompress to, headers and skipped data included.</param>
    /// <param name="maximumEntries">The most entries a tar may have, folders included.</param>
    /// <param name="refused">The error for a tar that is too large or has an entry the agent does not unpack.</param>
    /// <param name="leftOut">
    /// The tar's symbolic links that are left out, never written (a Java runtime's links between its license texts);
    /// any other link is refused, as without it.
    /// </param>
    /// <param name="tarInZip">A zip whose only file is a .tar at its root is that tar (Linux nodes); otherwise a zip as any other.</param>
    /// <param name="siblingLinks">A .tar.gz's links to files of their own folders are written as copies (<see cref="OpenTar"/>).</param>
    public static ServerArchive Open(Stream download, string name, string? within, long maximumRead, int maximumEntries, Func<string, Exception> refused,
        Func<string, bool>? leftOut = null, bool tarInZip = false, bool siblingLinks = false)
    {
        if (IsTarGz(name))
        {
            return new TarServerArchive(() => new GZipStream(download, CompressionMode.Decompress, leaveOpen: true), download, name, maximumRead,
                maximumEntries, refused, leftOut, siblingLinks: siblingLinks);
        }

        var zip = new ZipServerArchive(download, within);
        if (!tarInZip || !string.IsNullOrEmpty(within) || zip.SingleTar() is not { } tar)
        {
            return zip;
        }

        return new TarServerArchive(() => BoundedEntryStream.Open(tar), download, name, maximumRead, maximumEntries, refused, leftOut, zip);
    }
}

/// <summary>The files of one folder of another archive, named from it (<see cref="ServerArchive.Within"/>).</summary>
internal sealed class WithinServerArchive(ServerArchive inner, string within) : ServerArchive
{
    private readonly string _prefix = within.TrimEnd('/') + "/";
    private List<(string Name, long Length, bool Program)>? _files;
    private Dictionary<int, int>? _indices;

    public override IReadOnlyList<(string Name, long Length, bool Program)> Files()
    {
        if (_files is null)
        {
            _files = [];
            _indices = [];
            var all = inner.Files();
            for (var index = 0; index < all.Count; index++)
            {
                var name = all[index].Name.Replace('\\', '/');
                if (name.Length > _prefix.Length && name.StartsWith(_prefix, StringComparison.Ordinal))
                {
                    _indices[index] = _files.Count;
                    _files.Add((name[_prefix.Length..], all[index].Length, all[index].Program));
                }
            }
        }

        return _files;
    }

    public override void Extract(Action<int, Stream> write)
    {
        _ = Files();
        inner.Extract((index, content) =>
        {
            if (_indices!.TryGetValue(index, out var own))
            {
                write(own, content);
            }
        });
    }

    public override void Dispose() => inner.Dispose();
}

/// <param name="within">Only the files of this folder of the zip, named from it; all of them when null or empty.</param>
internal sealed class ZipServerArchive(Stream download, string? within = null) : ServerArchive
{
    private readonly ZipArchive _zip = new(download, ZipArchiveMode.Read, leaveOpen: true);

    private readonly string? _prefix = string.IsNullOrEmpty(within) ? null : within + "/";

    public override IReadOnlyList<(string Name, long Length, bool Program)> Files() =>
        [.. FileEntries().Select(e => (_prefix is null ? e.FullName : e.FullName.Replace('\\', '/')[_prefix.Length..], e.Length, IsProgram(e)))];

    /// <summary>
    /// A program, which Linux gets execute bits for: an execute bit in the entry's Unix mode, or (1.1.0) a file without an
    /// extension that is an ELF program (ReHLDS' hlds_linux, which its zip keeps with no execute bit).
    /// </summary>
    private static bool IsProgram(ZipArchiveEntry entry)
    {
        if (((entry.ExternalAttributes >> 16) & 0b001_001_001) != 0)
        {
            return true;
        }

        if (Path.HasExtension(entry.Name) || entry.Length < 4)
        {
            return false;
        }

        using var content = entry.Open();
        Span<byte> magic = stackalloc byte[4];
        return content.ReadAtLeast(magic, 4, throwOnEndOfStream: false) == 4 && magic is [0x7F, (byte)'E', (byte)'L', (byte)'F'];
    }

    /// <summary>The zip's only file when it is a .tar at its root; null otherwise.</summary>
    public ZipArchiveEntry? SingleTar() =>
        FileEntries().Take(2).ToList() is [var only] && only.FullName.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)
            && only.FullName.IndexOfAny(['/', '\\']) < 0
            ? only
            : null;

    public override void Extract(Action<int, Stream> write)
    {
        var index = 0;
        foreach (var entry in FileEntries())
        {
            using var content = BoundedEntryStream.Open(entry);
            write(index++, content);
        }
    }

    public override void Dispose() => _zip.Dispose();

    private IEnumerable<ZipArchiveEntry> FileEntries() => _zip.Entries.Where(e => e.FullName.Replace('\\', '/') is var name && !name.EndsWith('/')
        && (_prefix is null || (name.StartsWith(_prefix, StringComparison.Ordinal) && name.Length > _prefix.Length)));
}

/// <summary>
/// A tar (a .tar.gz, or a .tar in a zip), read twice from the verified download: once for its files, which are checked
/// before anything is written, once to write them. Only plain files and folders: a link, a device or anything else fails
/// it, and a file's content ends where its header says. What either reading decompresses is counted, headers and
/// skipped data included: past <c>maximumRead</c>, the archive is refused (a small download can hold far more).
/// </summary>
/// <param name="open">Opens the tar's bytes from their start (the gzip's decompression, or the zip's entry); null when the download is the tar.</param>
/// <param name="leftOut">The symbolic links (by their names in the tar) that are skipped instead of refused.</param>
/// <param name="zip">The zip the tar is in, disposed with it.</param>
/// <param name="siblingLinks">Links to files of their own folders are listed after the files, as copies of them (<see cref="ServerArchive.OpenTar"/>).</param>
internal sealed class TarServerArchive(Func<Stream>? open, Stream download, string name, long maximumRead, int maximumEntries,
    Func<string, Exception> refused, Func<string, bool>? leftOut = null, ServerArchive? zip = null, bool siblingLinks = false) : ServerArchive
{
    /// <summary>The most links to one file: each further one is one more reading of the tar.</summary>
    private const int MaxLinksPerFile = 8;

    /// <summary>The links written as copies, by their place after the files: each one's name and its file's.</summary>
    private List<(string Link, string Target)>? _links;

    public override IReadOnlyList<(string Name, long Length, bool Program)> Files()
    {
        var files = new List<(string Name, long Length, bool Program)>();
        var links = new List<(string Link, string Target)>();
        Read(entry => files.Add((Name(entry), entry.Length, (entry.Mode & UnixFileMode.UserExecute) != 0)), (link, target) => links.Add((link, target)));
        _links = [];
        var regular = new Dictionary<string, (string Name, long Length, bool Program)>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            regular[file.Name] = file; // a later entry of one name wins, as a tar's does
        }

        foreach (var (link, target) in links)
        {
            var slash = link.LastIndexOf('/');
            var sibling = slash < 0 ? target : link[..(slash + 1)] + target;
            // Only a plain name of a file beside it: never another folder, a link, or something the archive does not have.
            // A backslash would make the folder another one once names are read with '/' (Unpack, Within).
            if (target.Length == 0 || link.Contains('\\', StringComparison.Ordinal) || target.IndexOfAny(['/', '\\', ':']) >= 0 || target is "." or ".."
                || !regular.TryGetValue(sibling, out var file))
            {
                throw refused($"{name} has a link Pulsar does not unpack: '{Short(link)}' -> '{Short(target)}'.");
            }

            if (_links.Count(l => l.Target == sibling) >= MaxLinksPerFile)
            {
                throw refused($"{name} has more than {MaxLinksPerFile} links to '{Short(sibling)}'.");
            }

            files.Add((link, file.Length, file.Program));
            _links.Add((link, sibling));
        }

        return files;
    }

    public override void Extract(Action<int, Stream> write)
    {
        var index = 0;
        Read(entry => write(index++, entry.DataStream ?? Stream.Null), (_, _) => { });
        if (_links is not { Count: > 0 } links)
        {
            return;
        }

        // More readings write each linked file again under its links' names (their places follow the files'): the k-th
        // reading writes the k-th link of every file, streamed, never held in memory.
        var first = index;
        var byTarget = links.Select((l, i) => (l.Target, Index: first + i)).GroupBy(l => l.Target, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(l => l.Index).ToList(), StringComparer.Ordinal);
        var readings = byTarget.Values.Max(p => p.Count);
        for (var reading = 0; reading < readings; reading++)
        {
            var current = reading;
            var last = new Dictionary<string, int>(StringComparer.Ordinal);
            Read(entry => last[Name(entry)] = last.GetValueOrDefault(Name(entry)) + 1, (_, _) => { });
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            Read(entry =>
            {
                var entryName = Name(entry);
                seen[entryName] = seen.GetValueOrDefault(entryName) + 1;
                // The last entry of a name is the file (as Files took it), and only its links' copy for this reading.
                if (seen[entryName] == last[entryName] && byTarget.TryGetValue(entryName, out var places) && current < places.Count)
                {
                    write(places[current], entry.DataStream ?? Stream.Null);
                }
            }, (_, _) => { });
        }
    }

    public override void Dispose() => zip?.Dispose();

    private void Read(Action<TarEntry> file, Action<string, string>? link = null)
    {
        download.Seek(0, SeekOrigin.Begin);
        using var opened = open?.Invoke();
        using var counted = new BoundedReadStream(opened ?? download, maximumRead, () => refused($"{name} is larger than Pulsar unpacks."));
        using var reader = new TarReader(counted, leaveOpen: true);
        var entries = 0;
        while (reader.GetNextEntry() is { } entry)
        {
            if (++entries > maximumEntries)
            {
                throw refused($"{name} is larger than Pulsar unpacks.");
            }

            switch (entry.EntryType)
            {
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                    file(entry);
                    break;
                case TarEntryType.Directory or TarEntryType.GlobalExtendedAttributes:
                    break;
                case TarEntryType.SymbolicLink when leftOut?.Invoke(Name(entry)) == true:
                    break; // not written: nothing it points at is reached
                case TarEntryType.SymbolicLink when siblingLinks && link is not null:
                    link(Name(entry), entry.LinkName);
                    break; // checked once every file is known (Files), written as a copy of its file
                default:
                    throw refused($"{name} has an entry Pulsar does not unpack: '{Short(entry.Name)}' ({entry.EntryType}).");
            }
        }
    }

    // Tar names often start with ./ (a folder packed from inside it).
    private static string Name(TarEntry entry) => entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;

    /// <summary>Reads another stream up to a number of bytes in all; reading further throws what <c>tooLarge</c> makes.</summary>
    private sealed class BoundedReadStream(Stream inner, long maximum, Func<Exception> tooLarge) : Stream
    {
        private long _read;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            _read += read;
            return _read > maximum ? throw tooLarge() : read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
