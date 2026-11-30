using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>
/// Pulsar 1.0.54's lists and first lines in ini sections: Killing Floor 2's Workshop items (one
/// <c>ServerSubscribedWorkshopItems=id</c> line each) and its Workshop download manager before the others.
/// </summary>
public sealed class IniListTests
{
    private const string Engine = """
        [IpDrv.TcpNetDriver]
        ServerTravelPause=4.0
        DownloadManagers=IpDrv.HTTPDownload
        DownloadManagers=Engine.ChannelDownload

        [Engine.Other]
        A=1

        """;

    private static RenderedConfigFile Workshop(params string[] ids) =>
        new("KFGame/Config/PCServer-KFEngine.ini", ConfigFileFormat.UnrealIni, ConfigFileMode.Patch, [])
        {
            Section = "OnlineSubsystemSteamworks.KFWorkshopSteamworks",
            Lists = [new ConfigList("ServerSubscribedWorkshopItems", null, ids)],
        };

    private static readonly RenderedConfigFile s_downloadManager =
        new("KFGame/Config/PCServer-KFEngine.ini", ConfigFileFormat.UnrealIni, ConfigFileMode.Patch, [])
        {
            Section = "IpDrv.TcpNetDriver",
            First = new Dictionary<string, string> { ["DownloadManagers"] = "OnlineSubsystemSteamworks.SteamWorkshopDownload" },
        };

    [Fact]
    public void TheWorkshopDownloadManagerComesFirstAndTheOthersStay()
    {
        var written = ConfigFileWriter.Apply(s_downloadManager, Engine);

        Assert.Equal(Engine.Replace("ServerTravelPause=4.0\n", "ServerTravelPause=4.0\nDownloadManagers=OnlineSubsystemSteamworks.SteamWorkshopDownload\n",
            StringComparison.Ordinal), written);
        Assert.Equal(written, ConfigFileWriter.Apply(s_downloadManager, written));

        // Moved there from elsewhere, once.
        var later = Engine.Replace("DownloadManagers=Engine.ChannelDownload\n", "DownloadManagers=Engine.ChannelDownload\nDownloadManagers=OnlineSubsystemSteamworks.SteamWorkshopDownload\n",
            StringComparison.Ordinal);
        Assert.Equal(written, ConfigFileWriter.Apply(s_downloadManager, later));
    }

    [Fact]
    public void AFirstLineMakesNoSectionTheGameHasNotWritten()
    {
        // The first start, Workshop items set: the items' section is made, the download managers' is left to the game.
        var written = ConfigFileWriter.Apply(Workshop("1559879733"), null);
        written = ConfigFileWriter.Apply(s_downloadManager, written);

        Assert.Equal("[OnlineSubsystemSteamworks.KFWorkshopSteamworks]\nServerSubscribedWorkshopItems=1559879733\n", written);
        Assert.Equal("[Engine.Other]\nA=1\n", ConfigFileWriter.Apply(s_downloadManager, "[Engine.Other]\nA=1\n"));
    }

    [Fact]
    public void ItemsGetALineEachInTheirSectionMadeWhenMissing()
    {
        var written = ConfigFileWriter.Apply(Workshop("1559879733", "0123"), Engine);

        Assert.EndsWith("[OnlineSubsystemSteamworks.KFWorkshopSteamworks]\nServerSubscribedWorkshopItems=1559879733\nServerSubscribedWorkshopItems=123\n",
            written, StringComparison.Ordinal);
        Assert.Equal(written, ConfigFileWriter.Apply(Workshop("1559879733", "0123"), written,
            new Dictionary<string, IReadOnlyList<string>> { ["ServerSubscribedWorkshopItems"] = ["1559879733", "0123"] }));
    }

    [Fact]
    public void ThePanelsFormerItemsGoAndThoseAddedByHandStay()
    {
        const string existing = """
            [OnlineSubsystemSteamworks.KFWorkshopSteamworks]
            ServerSubscribedWorkshopItems=111
            ServerSubscribedWorkshopItems=222
            Other=x
            ServerSubscribedWorkshopItems=333
            ServerSubscribedWorkshopItems=333

            """;

        // 222 was the panel's and is gone from the list; 111 was added by hand; 333 is listed (once); 444 is new, after the key's last line.
        var written = ConfigFileWriter.Apply(Workshop("333", "444"), existing, new Dictionary<string, IReadOnlyList<string>> { ["ServerSubscribedWorkshopItems"] = ["222", "333"] });

        Assert.Equal("""
            [OnlineSubsystemSteamworks.KFWorkshopSteamworks]
            ServerSubscribedWorkshopItems=111
            Other=x
            ServerSubscribedWorkshopItems=333
            ServerSubscribedWorkshopItems=444

            """, written);
    }

    [Fact]
    public void KillingFloor2SubscribesItsWorkshopItemsOnBothPlatforms()
    {
        var manifest = TestManifests.Load("kf2");
        Assert.True(ManifestFeatures.UsesIniLists(manifest));
        foreach (var (platform, prefix) in new[] { (ManifestValidator.WindowsX64, "PCServer"), (ManifestValidator.LinuxX64, "LinuxServer") })
        {
            var files = manifest.ForPlatform(platform).ConfigFileList.Where(f => f.Path == $"KFGame/Config/{prefix}-KFEngine.ini").ToList();
            Assert.Equal(2, files.Count);
            Assert.Equal("workshop", Assert.Single(files.Single(f => f.Section == "OnlineSubsystemSteamworks.KFWorkshopSteamworks").Lists!).Value.Variable);
            Assert.Equal("OnlineSubsystemSteamworks.SteamWorkshopDownload", files.Single(f => f.Section == "IpDrv.TcpNetDriver").First!["DownloadManagers"]);
        }
    }

    [Theory]
    [InlineData("first", """{ "DownloadManagers": "{{var.map}}" }""")]
    [InlineData("first", """{ "DownloadManagers": "a\"b" }""")]
    [InlineData("first", """{ "Bad Key": "x" }""")]
    public void FirstLinesAreLiteralKeysOfTheSection(string property, string value)
    {
        var json = TestManifests.ChangeWithLinux("kf2", m => m["configFiles"]!.AsArray().Last()![property] = JsonNode.Parse(value));

        Assert.Contains(TestManifests.Errors(json), e => e.Path.StartsWith("configFiles[", StringComparison.Ordinal));
    }

    [Fact]
    public void OnlyOneSectionOfAFileHasLists()
    {
        var json = TestManifests.ChangeWithLinux("kf2", m =>
        {
            var tcp = m["configFiles"]!.AsArray().Single(f => (string?)f!["section"] == "IpDrv.TcpNetDriver" && (string?)f["path"] == "KFGame/Config/PCServer-KFEngine.ini")!;
            tcp["lists"] = JsonNode.Parse("""{ "Other": { "variable": "workshop" } }""");
        });

        Assert.Contains(TestManifests.Errors(json), e => e.Path == "configFiles");
    }

    [Fact]
    public void AListInAStructSectionIsRefused()
    {
        var json = TestManifests.ChangeWithLinux("palworld", m =>
            m["configFiles"]![0]!["lists"] = JsonNode.Parse("""{ "Mods": { "variable": "name" } }"""));

        Assert.Contains(TestManifests.Errors(json), e => e.Path.StartsWith("configFiles[0].lists", StringComparison.Ordinal));
    }
}
