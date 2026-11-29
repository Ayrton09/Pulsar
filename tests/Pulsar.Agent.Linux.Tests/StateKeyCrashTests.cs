using System.Security.Cryptography;

namespace Pulsar.Agent.Linux.Tests;

/// <summary>
/// A crash (or a full disk) while the state key is made must not shut the agent out of its own state for good: the key is
/// written whole or not at all, and an empty key file left by an older agent is made again, but only while no encrypted
/// record was read (with records, a new key would never open them: the file stays damaged and the agent fails loudly).
/// </summary>
public sealed class StateKeyCrashTests
{
    [LinuxFact]
    public void AnEmptyKeyFileThatNothingWasEncryptedWithIsMadeAgain()
    {
        var folder = LinuxOnly.NewFolder();
        var keyFile = Path.Combine(folder, "state.key");
        File.WriteAllBytes(keyFile, []);
        File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var data = new FileKeyStateProtector(keyFile).Protect([1, 2, 3]);

        Assert.Equal(32, new FileInfo(keyFile).Length);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyFile));
        Assert.Equal([1, 2, 3], new FileKeyStateProtector(keyFile).Unprotect(data));
        // Written to a file of its own and renamed into place: nothing is left beside it.
        Assert.Equal([keyFile], Directory.GetFileSystemEntries(folder));
    }

    [LinuxFact]
    public void AnEmptyKeyFileWithEncryptedRecordsStaysDamagedAndIsNeverReplaced()
    {
        var folder = LinuxOnly.NewFolder();
        var keyFile = Path.Combine(folder, "state.key");
        var data = new FileKeyStateProtector(keyFile).Protect([1, 2, 3]);
        File.WriteAllBytes(keyFile, []);
        var protector = new FileKeyStateProtector(keyFile);

        Assert.Throws<CryptographicException>(() => protector.Unprotect(data));
        // Reading a record failed: this process must not go on to make a key the records were not encrypted with.
        Assert.Throws<CryptographicException>(() => protector.Protect([4]));
        Assert.Throws<CryptographicException>(() => new FileKeyStateProtector(keyFile).Unprotect(data));
        Assert.Equal(0, new FileInfo(keyFile).Length);
    }
}
