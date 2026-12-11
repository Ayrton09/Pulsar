using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>
/// Pulsar 1.1.0's lists in xml files and paths with a variable: Space Engineers' world mods, one
/// <c>&lt;ModItem&gt;&lt;PublishedFileId&gt;</c> each in <c>Saves/&lt;world&gt;/Sandbox_config.sbc</c>.
/// </summary>
public sealed class XmlListTests
{
    private const string World = """
        <?xml version="1.0"?>
        <MyObjectBuilder_WorldConfiguration xmlns:xsd="http://www.w3.org/2001/XMLSchema">
          <Settings>
            <GameMode>Survival</GameMode>
          </Settings>
          <Mods>
            <ModItem FriendlyName="By hand">
              <Name>111.sbm</Name>
              <PublishedFileId>111</PublishedFileId>
            </ModItem>
            <ModItem>
              <PublishedFileId>222</PublishedFileId>
            </ModItem>
          </Mods>
        </MyObjectBuilder_WorldConfiguration>
        """;

    private static RenderedConfigFile Mods(params string[] ids) =>
        new("instance/Saves/World/Sandbox_config.sbc", ConfigFileFormat.Xml, ConfigFileMode.Patch, [])
        {
            Lists = [new ConfigList("/MyObjectBuilder_WorldConfiguration/Mods", "ModItem/PublishedFileId", ids)],
        };

    [Fact]
    public void ThePanelsModsAreMergedIntoTheWorldsAndWhatUsersAddedStays()
    {
        // 222 was the panel's and is no longer listed; 111 was added by hand (its name kept); 333 is new.
        var written = ConfigFileWriter.Apply(Mods("111", "333"), World,
            new Dictionary<string, IReadOnlyList<string>> { ["/MyObjectBuilder_WorldConfiguration/Mods"] = ["222"] });

        Assert.Contains("<ModItem FriendlyName=\"By hand\">", written, StringComparison.Ordinal);
        Assert.Contains("<PublishedFileId>111</PublishedFileId>", written, StringComparison.Ordinal);
        Assert.DoesNotContain("<PublishedFileId>222</PublishedFileId>", written, StringComparison.Ordinal);
        Assert.Contains("<ModItem><PublishedFileId>333</PublishedFileId></ModItem>", written, StringComparison.Ordinal);
        Assert.Contains("<GameMode>Survival</GameMode>", written, StringComparison.Ordinal);
        Assert.Equal(written, ConfigFileWriter.Apply(Mods("111", "333"), written,
            new Dictionary<string, IReadOnlyList<string>> { ["/MyObjectBuilder_WorldConfiguration/Mods"] = ["333"] }));
    }

    [Fact]
    public void AnEmptyListElementGetsItsItemsAndTextItemsWork()
    {
        var written = ConfigFileWriter.Apply(Mods("0444"), "<MyObjectBuilder_WorldConfiguration><Mods /></MyObjectBuilder_WorldConfiguration>");
        Assert.Contains("<Mods><ModItem><PublishedFileId>444</PublishedFileId></ModItem></Mods>", written, StringComparison.Ordinal);

        var text = new RenderedConfigFile("a.xml", ConfigFileFormat.Xml, ConfigFileMode.Patch, [])
        {
            Lists = [new ConfigList("/Root/Banned", "unsignedLong", ["5", "6"])],
        };
        Assert.Contains("<Banned><unsignedLong>5</unsignedLong><unsignedLong>6</unsignedLong></Banned>",
            ConfigFileWriter.Apply(text, "<Root><Banned><unsignedLong>5</unsignedLong></Banned></Root>"), StringComparison.Ordinal);
    }

    [Fact]
    public void ARootsDefaultNamespaceIsTheItemsAndAListElementWithTextGetsItsItems()
    {
        var file = new RenderedConfigFile("a.xml", ConfigFileFormat.Xml, ConfigFileMode.Patch, [])
        {
            Lists = [new ConfigList("/Root/Mods", "ModItem/PublishedFileId", ["7"])],
        };

        var spaced = ConfigFileWriter.Apply(file, "<Root xmlns=\"urn:x\"><Mods><ModItem><PublishedFileId>6</PublishedFileId></ModItem></Mods></Root>");
        Assert.Contains("<Mods><ModItem><PublishedFileId>6</PublishedFileId></ModItem><ModItem><PublishedFileId>7</PublishedFileId></ModItem></Mods>",
            spaced, StringComparison.Ordinal);
        Assert.DoesNotContain("xmlns=\"\"", spaced, StringComparison.Ordinal);

        var text = ConfigFileWriter.Apply(file, "<Root><Mods>none</Mods></Root>");
        Assert.Contains("<ModItem><PublishedFileId>7</PublishedFileId></ModItem>", text, StringComparison.Ordinal);
    }

    [Fact]
    public void SpaceEngineersListsItsModsInTheWorldNamedByItsVariable()
    {
        var manifest = TestManifests.Load("space-engineers");
        Assert.True(ManifestFeatures.UsesXmlLists(manifest));
        var values = manifest.VariableList.Where(v => v.Required && v.Default is null)
            .ToDictionary(v => v.Key, v => (string?)BundledGameSettingsTests.Sample(v), StringComparer.Ordinal);
        values["mods"] = "3842780236";
        values["world"] = "My World";
        var binding = new ServerBinding("abcd1234", values,
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)), Directory: @"C:\Servers\abcd1234");

        var file = LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding).ConfigFiles.Single(f => f.Path.EndsWith(".sbc", StringComparison.Ordinal));

        Assert.Equal("instance/Saves/My World/Sandbox_config.sbc", file.Path);
        Assert.Equal(("/MyObjectBuilder_WorldConfiguration/Mods", "ModItem/PublishedFileId"), (file.Lists[0].ArrayPath, file.Lists[0].Member));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData(" lead")]
    [InlineData("CON")]
    [InlineData("trail.")]
    [InlineData("a*b")]
    public void APathVariableIsOneName(string world)
    {
        var json = TestManifests.ChangeWithLinux("space-engineers", m =>
            m["variables"]!.AsArray().Single(v => (string?)v!["key"] == "world")!["pattern"] = "^.{1,64}$");
        var manifest = TestManifests.Parse(json);
        var values = manifest.VariableList.Where(v => v.Required && v.Default is null)
            .ToDictionary(v => v.Key, v => (string?)BundledGameSettingsTests.Sample(v), StringComparer.Ordinal);
        values["world"] = world;
        var binding = new ServerBinding("abcd1234", values,
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)), Directory: @"C:\Servers\abcd1234");

        Assert.Throws<LaunchPlanException>(() => LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding));
    }

    [Theory]
    [InlineData("instance/{{port.game}}/x.sbc")]
    [InlineData("instance/{{var.maxPlayers}}/x.sbc")]
    [InlineData("instance/{{var.description}}/x.sbc")]
    [InlineData("{{var.world}}/x.sbc")]
    [InlineData("{{var.world}}x/x.sbc")]
    public void OnlyAStringVariableThatAlwaysHasAValueGoesInAPath(string path)
    {
        var json = TestManifests.ChangeWithLinux("space-engineers", m => m["configFiles"]!.AsArray().Last()!["path"] = path);

        Assert.Contains(TestManifests.Errors(json), e => e.Path.EndsWith(".path", StringComparison.Ordinal));
    }

    /// <summary>
    /// Checked with the Windows server (2026-12-11): it keeps <c>unsignedLong</c> items in its cfg's administrators and
    /// drops <c>string</c> ones at its start.
    /// </summary>
    [Fact]
    public void SpaceEngineersAdministratorsAreSteamIdsWrittenAsTheServerKeepsThem()
    {
        var manifest = TestManifests.Load("space-engineers");
        Assert.True(ManifestFeatures.UsesListVariables(manifest));
        var admins = manifest.VariableList.Single(v => v.Key == "admins");
        Assert.Null(VariableValues.Check(admins, "76561197960287930,76561198000000001"));
        Assert.NotNull(VariableValues.Check(admins, "76561197960287930;76561198000000001"));
        Assert.NotNull(VariableValues.Check(admins, "7656119796028793")); // 16 digits: not a SteamID64
        var values = manifest.VariableList.Where(v => v.Required && v.Default is null)
            .ToDictionary(v => v.Key, v => (string?)BundledGameSettingsTests.Sample(v), StringComparer.Ordinal);
        values["admins"] = "76561197960287930,76561198000000001";
        values["world"] = "My World";
        var binding = new ServerBinding("abcd1234", values,
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)), Directory: @"C:\Servers\abcd1234");

        var file = LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding).ConfigFiles.Single(f => f.Path == "instance/SpaceEngineers-Dedicated.cfg");
        var written = ConfigFileWriter.Apply(file, "<MyConfigDedicated><Administrators><unsignedLong>76561198099999999</unsignedLong></Administrators></MyConfigDedicated>");

        Assert.Contains("<unsignedLong>76561198099999999</unsignedLong>", written, StringComparison.Ordinal); // added by hand: stays
        Assert.Contains("<unsignedLong>76561197960287930</unsignedLong>", written, StringComparison.Ordinal);
        Assert.Contains("<unsignedLong>76561198000000001</unsignedLong>", written, StringComparison.Ordinal);
        Assert.False(ManifestFeatures.UsesListVariables(TestManifests.Load("valheim")));
    }

    [Theory]
    [InlineData("""{ "key": "x", "label": "X", "type": "string", "pattern": "^[0-9]+(,[0-9]+)*$", "list": { "separator": "|" } }""", "variables[0].list.separator")]
    [InlineData("""{ "key": "x", "label": "X", "type": "string", "list": { "separator": "," } }""", "variables[0].pattern")]
    [InlineData("""{ "key": "x", "label": "X", "type": "integer", "list": { "separator": "," } }""", "variables[0].list")]
    [InlineData("""{ "key": "x", "label": "X", "type": "string", "secret": true, "pattern": "^[0-9]+$", "list": { "separator": "," } }""", "variables[0].list")]
    public void AListOfValuesIsAPatternedStringVariable(string variable, string path)
    {
        var errors = TestManifests.Errors(TestManifests.Change("_test", m => m["variables"] = new JsonArray(JsonNode.Parse(variable))));

        Assert.Contains(errors, e => e.Path == path);
    }

    [Fact]
    public void AnXmlListNamesItsItemElement()
    {
        var json = TestManifests.ChangeWithLinux("space-engineers", m =>
            m["configFiles"]!.AsArray().Last()!["lists"]!["/MyObjectBuilder_WorldConfiguration/Mods"]!["key"] = "Mod Item");

        Assert.Contains(TestManifests.Errors(json), e => e.Path.EndsWith(".key", StringComparison.Ordinal));
    }
}
