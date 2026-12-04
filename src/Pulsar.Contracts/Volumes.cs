namespace Pulsar.Contracts;

/// <summary>
/// The volume a folder is on, and its size and free space. On Windows it is the folder's drive; on Linux the file system
/// mounted nearest above the folder, which is not always "/": servers or backups kept on a disk of their own are
/// measured on that disk, not on the system's.
/// </summary>
public static class Volumes
{
    /// <summary>The root of the volume <paramref name="directory"/> is on (it need not exist yet); null when it has none to ask.</summary>
    public static string? Of(string directory) => Of(Path.GetFullPath(directory), OperatingSystem.IsWindows(), Mounts);

    /// <summary>As <see cref="Of(string)"/>, for a full path, a platform and the mounted file systems given: what tests call.</summary>
    public static string? Of(string fullPath, bool windows, Func<IEnumerable<string>> mounts)
    {
        ArgumentNullException.ThrowIfNull(fullPath);
        ArgumentNullException.ThrowIfNull(mounts);
        if (windows)
        {
            return Path.GetPathRoot(fullPath) is { Length: > 0 } root ? root : null;
        }

        if (!fullPath.StartsWith('/'))
        {
            return null;
        }

        var best = "/";
        foreach (var mount in mounts())
        {
            if (mount.Length > best.Length && mount.StartsWith('/') && IsUnder(fullPath, mount.TrimEnd('/')))
            {
                best = mount.TrimEnd('/');
            }
        }

        return best;
    }

    /// <summary>The size and the free space of the volume <paramref name="directory"/> is on; null when it cannot be asked (a network share, a drive gone).</summary>
    public static (long Total, long Free)? Probe(string directory)
    {
        try
        {
            if (Of(directory) is not { } root)
            {
                return null;
            }

            var drive = new DriveInfo(root);
            return (drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsUnder(string path, string mount) =>
        path.Length == mount.Length ? string.Equals(path, mount, StringComparison.Ordinal)
        : path.Length > mount.Length && path[mount.Length] == '/' && path.StartsWith(mount, StringComparison.Ordinal);

    private static IEnumerable<string> Mounts()
    {
        try
        {
            return [.. DriveInfo.GetDrives().Select(d => d.Name)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
