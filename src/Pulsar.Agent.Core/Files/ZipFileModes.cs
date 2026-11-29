using System.IO.Compression;

namespace Pulsar.Agent.Core.Files;

/// <summary>
/// The Unix mode of a file in a zip, kept where zip tools keep it: the high 16 bits of the entry's external attributes
/// (<c>st_mode</c>). Backups and the file manager's zips record it on Linux and read it back there, so a restored or
/// unzipped game still has its execute bit (the agent's files are made 0600 by its umask). Zips made on Windows or by
/// an older Pulsar have none: they are written as they always were.
/// </summary>
internal static class ZipFileModes
{
    private const uint TypeMask = 0xF000;
    private const uint RegularFile = 0x8000;
    private const uint OwnerExecute = 0x40;
    private const uint Permissions = 0x1FF; // rwxrwxrwx: never setuid, setgid or sticky

    /// <summary>Records <paramref name="mode"/>'s permission bits in <paramref name="entry"/>; nothing when there is no mode.</summary>
    public static void Record(ZipArchiveEntry entry, UnixFileMode? mode)
    {
        if (mode is { } bits)
        {
            entry.ExternalAttributes = unchecked((int)((RegularFile | ((uint)bits & Permissions)) << 16));
        }
    }

    /// <summary>Whether the entry says its file is a program: a regular file (or one with no type) the owner may execute.</summary>
    public static bool IsExecutable(ZipArchiveEntry entry)
    {
        var mode = unchecked((uint)entry.ExternalAttributes) >> 16;
        return (mode & TypeMask) is 0 or RegularFile && (mode & OwnerExecute) != 0;
    }
}
