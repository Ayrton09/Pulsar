using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>The manifest each node is sent: its own platform's, and on Windows nothing an agent before Linux would refuse.</summary>
public sealed class ManifestPlatformsTests
{
    // Members the manifests gained with the Linux agent: an agent released before it refuses a manifest that has one.
    private static readonly string[] s_linuxMembers = ["libraryPath", "linuxAsset", "windowsFirstOnLinux", "preload"];

    public static TheoryData<string> Games() => [.. Directory.GetDirectories(Path.Combine(TestManifests.RepositoryRoot(), "games")).Select(d => Path.GetFileName(d))];

    [Theory]
    [MemberData(nameof(Games))]
    public void AWindowsNodeGetsTheManifestAsBeforeLinux(string game)
    {
        var text = File.ReadAllText(TestManifests.PathOf(game));
        var manifest = TestManifests.Parse(text);
        if (!manifest.RunsOn(ManifestValidator.WindowsX64))
        {
            return;
        }

        var windows = ManifestPlatforms.For(text, ManifestValidator.WindowsX64);
        var node = JsonNode.Parse(windows)!;

        Assert.Equal([ManifestValidator.WindowsX64], TestManifests.Parse(windows).Platforms);
        Assert.DoesNotContain(ManifestValidator.LinuxX64, windows, StringComparison.Ordinal);
        Assert.All(s_linuxMembers, member => Assert.DoesNotContain($"\"{member}\"", windows, StringComparison.Ordinal));
        Assert.All((node["addons"] as JsonArray ?? []).OfType<JsonObject>(), addon => Assert.False(addon.ContainsKey("linux")));
        Assert.All((node["configFiles"] as JsonArray ?? []).OfType<JsonObject>(), file => Assert.False(file.ContainsKey("platforms")));
        Assert.Null(node["runtime"]![ManifestValidator.WindowsX64]!["stop"]);
    }

    [Fact]
    public void ALinuxNodeGetsItsRuntimeAndItsOwnFiles()
    {
        var text = File.ReadAllText(TestManifests.PathOf("palworld"));

        var linux = TestManifests.Parse(ManifestPlatforms.For(text, ManifestValidator.LinuxX64));
        var windows = TestManifests.Parse(ManifestPlatforms.For(text, ManifestValidator.WindowsX64));

        Assert.Equal([ManifestValidator.LinuxX64], linux.Runtime.Keys);
        Assert.Equal("Pal/Saved/Config/LinuxServer/PalWorldSettings.ini", Assert.Single(linux.ConfigFileList).Path);
        Assert.Equal("Pal/Saved/Config/WindowsServer/PalWorldSettings.ini", Assert.Single(windows.ConfigFileList).Path);
    }

    [Fact]
    public void ALinuxNodeKeepsTheLinuxMembers()
    {
        var linux = TestManifests.Parse(ManifestPlatforms.For(File.ReadAllText(TestManifests.PathOf("valheim")), ManifestValidator.LinuxX64));

        Assert.NotNull(Assert.Single(linux.AddonList).Linux);
        Assert.Equal(["linux64"], linux.Runtime[ManifestValidator.LinuxX64].LibraryPath);

        var terraria = TestManifests.Parse(ManifestPlatforms.For(File.ReadAllText(TestManifests.PathOf("terraria")), ManifestValidator.LinuxX64));
        var release = Assert.IsType<GitHubReleaseStep>(terraria.Install!.Steps[0]);
        Assert.Equal("^TShock-.*-linux-x64-Release\\.zip$", release.Source.For(ManifestValidator.LinuxX64).Asset);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    [InlineData("""{"runtime": {"windows-x64": {}}}""")]
    [InlineData("""{"runtime": {"linux-x64": {}}, "configFiles": [{"platforms": [1]}]}""")]
    public void WhatIsNotAManifestForThePlatformIsLeftAsItIs(string text)
    {
        Assert.Equal(text, ManifestPlatforms.For(text, ManifestValidator.LinuxX64));
    }

    [Fact]
    public void ALinuxNodeIsGivenTheStepOfItsOwnAppAndNoNodeReadsTheMember()
    {
        var text = TestManifests.ChangeWithLinux("_test", m =>
            m["install"]!["steps"]!.AsArray().Add(new JsonObject { ["type"] = "steamcmd", ["appId"] = 3017310, ["linuxAppId"] = 3017300 }));
        Assert.Equal(3017300, Assert.Single(TestManifests.Parse(text).Install!.Steps.OfType<SteamCmdStep>()).LinuxAppId);

        var linux = ManifestPlatforms.For(text, ManifestValidator.LinuxX64);
        var windows = ManifestPlatforms.For(text, ManifestValidator.WindowsX64);

        Assert.Equal(3017300, Assert.Single(TestManifests.Parse(linux).Install!.Steps.OfType<SteamCmdStep>()).AppId);
        Assert.Equal(3017310, Assert.Single(TestManifests.Parse(windows).Install!.Steps.OfType<SteamCmdStep>()).AppId);
        Assert.DoesNotContain("linuxAppId", linux, StringComparison.Ordinal);
        Assert.DoesNotContain("linuxAppId", windows, StringComparison.Ordinal);
    }

    [Fact]
    public void ALinuxAppIsOnlyForAManifestThatRunsOnLinux()
    {
        var errors = TestManifests.ErrorsOrNone(TestManifests.ChangeWithLinux("_test", m =>
        {
            m["platforms"] = new JsonArray("windows-x64");
            m["runtime"]!.AsObject().Remove("linux-x64");
            m["install"]!["steps"]!.AsArray().Add(new JsonObject { ["type"] = "steamcmd", ["appId"] = 3017310, ["linuxAppId"] = 3017300 });
        }));

        Assert.Contains(errors, e => e.Path.EndsWith(".linuxAppId", StringComparison.Ordinal));
    }

    [Fact]
    public void BothConfigFilesOfAGameAreItsBackupsToo()
    {
        var palworld = TestManifests.Load("palworld");

        Assert.All(palworld.ConfigFileList, file => Assert.Contains(file.Path, palworld.Backup!.Include!));
    }

    private const string WindowsOnly = """
        {
          "schemaVersion": 1, "key": "pulsar-test", "version": "1.0.0", "name": "Pulsar test server",
          "runtime": { "windows-x64": { "executable": "bin/game.exe", "console": { "mode": "pty" } } },
          "stop": { "steps": [ { "type": "consoleCommand", "command": "quit" } ], "timeoutSeconds": 15 }
        }
        """;

    [Fact]
    public void AManifestWithNothingOfAnotherPlatformGoesByteForByte()
    {
        // As every manifest before 1.0.49: agents 1.0.49 to 1.0.51 compare it with the text the server was installed with.
        var named = WindowsOnly.Replace("\"name\": \"Pulsar test server\",", "\"name\": \"Pulsar test server\", \"platforms\": [\"windows-x64\"],",
            StringComparison.Ordinal);

        Assert.Equal(WindowsOnly, ManifestPlatforms.For(WindowsOnly, ManifestValidator.WindowsX64));
        Assert.Equal(named, ManifestPlatforms.For(named, ManifestValidator.WindowsX64));
        // Without a list a manifest is a Windows one: a Linux node is sent it as it is too (and refuses it, as before).
        Assert.Equal(WindowsOnly, ManifestPlatforms.For(WindowsOnly, ManifestValidator.LinuxX64));
    }

    [Theory]
    [MemberData(nameof(Games))]
    public void WhatANodeIsSentAndWhatItWasSentBeforeAreOneGameForIt(string game)
    {
        var text = File.ReadAllText(TestManifests.PathOf(game));
        foreach (var platform in TestManifests.Parse(text).Platforms)
        {
            var canonical = ManifestPlatforms.Canonical(text, platform);

            Assert.Equal(canonical, ManifestPlatforms.Canonical(ManifestPlatforms.For(text, platform), platform));
            Assert.Equal(canonical, ManifestPlatforms.Canonical(canonical, platform));
        }
    }

    [Fact]
    public void TwoGamesAreNeverOneForANode()
    {
        var cs2 = File.ReadAllText(TestManifests.PathOf("cs2"));
        var tf2 = File.ReadAllText(TestManifests.PathOf("tf2"));

        Assert.NotEqual(ManifestPlatforms.Canonical(cs2, ManifestValidator.WindowsX64), ManifestPlatforms.Canonical(tf2, ManifestValidator.WindowsX64));
    }
}
