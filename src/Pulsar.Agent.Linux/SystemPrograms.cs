using System.Runtime.Versioning;

namespace Pulsar.Agent.Linux;

/// <summary>Programs the distribution installed that the agent starts for a game (Wine, Xvfb): never one a server's user could change.</summary>
[SupportedOSPlatform("linux")]
internal static class SystemPrograms
{
    /// <summary>The first of <paramref name="candidates"/> that is trusted (<see cref="IsTrusted"/>), or null.</summary>
    public static string? Find(IEnumerable<string> candidates) => candidates.FirstOrDefault(IsTrusted);

    /// <summary>A regular ELF file of root's, which nobody else may change, in folders nobody else may change either.</summary>
    public static bool IsTrusted(string path)
    {
        if (Libc.Lstat(path) is not { IsRegularFile: true } stat || !OnlyRootWrites(stat))
        {
            return false;
        }

        for (var folder = Path.GetDirectoryName(path); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
        {
            if (Libc.Lstat(folder) is not { IsDirectory: true } folderStat || !OnlyRootWrites(folderStat))
            {
                return false;
            }
        }

        return GameExec.CheckProgram(path) is null;
    }

    // Owned by root, not writable by its group or others.
    private static bool OnlyRootWrites(Libc.Stat stat) => stat.Uid == 0 && (stat.Permissions & 0x12) == 0;
}
