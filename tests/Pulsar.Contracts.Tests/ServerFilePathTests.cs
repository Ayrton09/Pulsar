namespace Pulsar.Contracts.Tests;

/// <summary>
/// The first layer of the file manager's defense (docs/architecture/08, "File manager"): a path from the browser names
/// something inside the server directory, by its plain name, or it is refused before anything touches the disk.
/// </summary>
public sealed class ServerFilePathTests
{
    public static TheoryData<string> Malicious =>
    [
        // Roots, drives, UNC and device paths.
        "/", "/etc/passwd", "/server.cfg", "C:", "C:/Windows", "c:server.cfg", "C:\\Windows\\System32", "Z:/",
        "\\\\server\\share", "//server/share", "\\\\?\\C:\\Windows", "//?/C:/Windows", "\\\\.\\PhysicalDrive0", "//./COM1",
        "\\\\?\\UNC\\server\\share", "\\??\\C:\\",
        // Backslashes are separators on Windows: only forward slashes are.
        "\\", "a\\b", "..\\..\\Windows", "game\\csgo\\cfg",
        // Dot segments and empty segments.
        ".", "..", "./server.cfg", "../server.cfg", "a/..", "a/../b", "a/./b", "a/.", "a//b", "a/", "game/../../x", "...", "....",
        // Alternate data streams.
        "server.cfg:hidden", "server.cfg::$DATA", "a/b:c", "game/csgo:$INDEX_ALLOCATION/x",
        // Reserved device names, with or without an extension, in any case, at any depth.
        "CON", "con", "Con.txt", "CON .txt", "PRN", "prn.log", "AUX", "aux.cfg", "NUL", "nul.tar.gz", "game/NUL",
        "COM1", "com9.txt", "COM0", "LPT1", "lpt9.dat", "LPT0", "COM\u00b9", "LPT\u00b3.txt", "CONIN$", "conout$.log",
        // Names Windows silently changes (trailing dots and spaces) or that hide (leading spaces).
        "server.cfg.", "server.cfg ", " server.cfg", "cfg./server.cfg", "cfg /server.cfg",
        // Control characters and characters Windows does not allow in names.
        "a\0b", "a\nb", "a\rb", "a\tb", "a\u001fb", "a\u007fb", "a\u0085b", "a<b", "a>b", "a\"b", "a|b", "a?b", "a*b",
        // Broken UTF-16.
        "\ud800", "a/\udc00b", "x\ud83d",
    ];

    public static TheoryData<string> Plain =>
    [
        "server.cfg", "game/csgo/cfg/server.cfg", ".pulsar", ".pulsar/steamcmd", "a b/c d.txt", "file..txt", "a.b.c",
        "\u00dcn\u00efc\u00f6d\u00e9/\u540d\u524d.cfg", "emoji\ud83d\ude00.txt", "COM10", "LPT10", "CONSOLE", "NULL", "auxiliary.cfg",
        "con_settings.cfg", "nul-sink", "$name", "~tmp", "#x", "[brackets]", "{braces}", "a;b", "a=b", "a,b", "a'b", "a&b",
        "a+b", "a@b", "a!b", "a%b", "a`b", "a^b", "PROGRA~1",
        // Format characters and separators are legitimate in names (Persian and Hindi joiners, emoji sequences, direction
        // marks, soft hyphens); the file manager shows them visibly instead of the agent refusing them.
        "a\U0000200Cb", "a\U0000200Db", "family\U0001F468\U0000200D\U0001F469.png", "a\U0000200Eb", "a\U0000200Fb", "a\U000000ADb",
        "invoice\U0000202Efdp.exe", "a\U0000200Bb", "a\U00002066b", "a\U0000061Cb", "a\U0000FEFFb", "a\U00002028b", "a\U00002029b",
        "a\U000E0041b",
    ];

    [Theory]
    [MemberData(nameof(Malicious))]
    public void MaliciousPathsAreRefused(string path)
    {
        Assert.False(ServerFilePath.IsValid(path, FileNaming.Windows));
        Assert.False(ServerFilePath.IsValid(path, FileNaming.Windows, allowRoot: true));
        Assert.NotNull(ServerFilePath.Error(path, FileNaming.Windows));
    }

    [Theory]
    [MemberData(nameof(Plain))]
    public void PlainNamesAreAccepted(string path) => Assert.Null(ServerFilePath.Error(path, FileNaming.Windows));

    [Fact]
    public void TheServerDirectoryItselfIsOnlyAcceptedWhereAsked()
    {
        Assert.False(ServerFilePath.IsValid("", FileNaming.Windows));
        Assert.True(ServerFilePath.IsValid("", FileNaming.Windows, allowRoot: true));
        Assert.False(ServerFilePath.IsValid(null, FileNaming.Windows));
        Assert.False(ServerFilePath.IsValid(null, FileNaming.Windows, allowRoot: true));
    }

    [Theory]
    [InlineData(FileNaming.Windows)]
    [InlineData(FileNaming.Linux)]
    public void LengthsAreBounded(FileNaming naming)
    {
        Assert.True(ServerFilePath.IsValid(new string('a', ServerFilePath.MaxSegmentLength), naming));
        Assert.False(ServerFilePath.IsValid(new string('a', ServerFilePath.MaxSegmentLength + 1), naming));

        var deep = string.Join('/', Enumerable.Repeat("abcdefghi", ServerFilePath.MaxLength / 10));
        Assert.True(ServerFilePath.IsValid(deep, naming));
        Assert.False(ServerFilePath.IsValid(deep + "/abcdefghijk", naming));
    }

    // What only Windows reads as something else: a drive, a stream, a device, a name it changes.
    public static TheoryData<string> WindowsOnly =>
    [
        "aux.cfg", "nul.txt", "a:b", "name.", "name ", "CON", "game/COM1.log", "lpt9", "server.cfg:hidden", "C:/Windows", "cfg./x", "cfg /x",
        "CONIN$", "COM\u00b9",
    ];

    // What no platform takes: the protocol's separator, a parent, an empty segment, control characters, broken text.
    public static TheoryData<string> Never =>
    [
        "\\", "a\\b", "..", ".", "a/..", "a/./b", "a//b", "a/", "/etc/passwd", "", "a\0b", "a\nb", "a\u001fb", "a\u007fb", "\ud800", "a/\udc00b",
        "a<b", "a>b", "a\"b", "a|b", "a?b", "a*b", " name",
    ];

    [Theory]
    [MemberData(nameof(WindowsOnly))]
    public void LinuxTakesTheNamesOnlyWindowsReadsAsSomethingElse(string path)
    {
        Assert.Null(ServerFilePath.Error(path, FileNaming.Linux));
        Assert.NotNull(ServerFilePath.Error(path, FileNaming.Windows));
    }

    [Theory]
    [MemberData(nameof(Never))]
    public void NoPlatformTakesTheSeparatorsDotSegmentsAndControlCharacters(string path)
    {
        Assert.NotNull(ServerFilePath.Error(path, FileNaming.Linux));
        Assert.NotNull(ServerFilePath.Error(path, FileNaming.Windows));
    }

    [Fact]
    public void LinuxStillBoundsTheNamesAndTheWholePath()
    {
        Assert.False(ServerFilePath.IsValid(new string('a', ServerFilePath.MaxSegmentLength + 1), FileNaming.Linux));
        Assert.False(ServerFilePath.IsValid(string.Join('/', Enumerable.Repeat("abcdefghi", ServerFilePath.MaxLength / 9)), FileNaming.Linux));
        Assert.True(ServerFilePath.IsValid("", FileNaming.Linux, allowRoot: true));
        Assert.False(ServerFilePath.IsValid("", FileNaming.Linux));
    }

    [Theory]
    [MemberData(nameof(Plain))]
    public void PlainNamesAreAcceptedOnLinuxToo(string path) => Assert.Null(ServerFilePath.Error(path, FileNaming.Linux));

    [Theory]
    [InlineData("Game", "game/x", FileNaming.Windows, true)]
    [InlineData("Game", "game/x", FileNaming.Linux, false)]
    [InlineData("game", "game/x", FileNaming.Linux, true)]
    [InlineData("", "game", FileNaming.Linux, true)]
    [InlineData("game", "game", FileNaming.Linux, false)]
    public void LinuxComparesCaseWhereAMatchGrantsSomething(string directory, string path, FileNaming naming, bool inside) =>
        Assert.Equal(inside, ServerFilePath.IsInside(path, directory, naming));

    [Fact]
    public void WithoutANamingAMatchIgnoresCaseWhicheverTheSystem()
    {
        // Guards ("a folder cannot move inside itself") keep the cautious side on every platform.
        Assert.True(ServerFilePath.IsInside("game/x", "Game"));
        Assert.Equal(StringComparison.OrdinalIgnoreCase, ServerFilePath.Comparison(FileNaming.Windows));
        Assert.Equal(StringComparison.Ordinal, ServerFilePath.Comparison(FileNaming.Linux));
    }

    [Theory]
    [InlineData("server.cfg", "", "server.cfg")]
    [InlineData("game/csgo/cfg/server.cfg", "game/csgo/cfg", "server.cfg")]
    [InlineData("game", "", "game")]
    public void SplitsIntoParentAndName(string path, string parent, string name)
    {
        Assert.Equal(parent, ServerFilePath.Parent(path));
        Assert.Equal(name, ServerFilePath.Name(path));
    }

    [Theory]
    [InlineData("", "server.cfg", "server.cfg")]
    [InlineData("game/csgo", "cfg", "game/csgo/cfg")]
    public void JoinsADirectoryAndAName(string directory, string name, string path) => Assert.Equal(path, ServerFilePath.Join(directory, name));

    [Theory]
    [InlineData("game", "game/csgo")]
    [InlineData("game", "game/csgo/cfg/server.cfg")]
    [InlineData("Game", "game/x")]
    public void KnowsWhatLiesInsideADirectory(string directory, string path) => Assert.True(ServerFilePath.IsInside(path, directory));

    [Theory]
    [InlineData("game", "game")]
    [InlineData("game", "gamecfg/x")]
    [InlineData("game/csgo", "game")]
    public void KnowsWhatDoesNot(string directory, string path) => Assert.False(ServerFilePath.IsInside(path, directory));
}
