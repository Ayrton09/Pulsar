namespace Pulsar.Manifests.Tests;

/// <summary>
/// A 'colon' file with a section is a YAML file whose keys sit under one top-level map (Pulsar 1.2.0: Empyrion's
/// dedicated.yaml): only that map's lines change, with the indentation they had.
/// </summary>
public sealed class YamlSectionConfigTests
{
    private const string Shipped = """
        # Empyrion's own comment
        ServerConfig:
            Srv_Port: 30000
            Srv_Name: My Server
            # Srv_Password: secret
            Srv_Public: true
            Nested:
                Srv_Name: not this one

        GameConfig:
            GameName: DediGame
            Mode: Survival

        """;

    private static RenderedConfigFile File(string section, params (string Key, string Value)[] entries) =>
        new("dedicated.yaml", ConfigFileFormat.Colon, ConfigFileMode.Patch, [.. entries.Select(e => new ConfigEntry(e.Key, e.Value, Secret: false))])
        { Section = section };

    [Fact]
    public void KeysAreReplacedWithTheirIndentationInTheirMapOnly()
    {
        var written = ConfigFileWriter.Apply(File("ServerConfig", ("Srv_Port", "30100"), ("Srv_Name", "Pulsar")), Shipped);

        Assert.Contains("\n    Srv_Port: 30100\n", written, StringComparison.Ordinal);
        Assert.Contains("\n    Srv_Name: Pulsar\n", written, StringComparison.Ordinal);
        Assert.Contains("        Srv_Name: not this one", written, StringComparison.Ordinal);
        Assert.Contains("# Empyrion's own comment", written, StringComparison.Ordinal);
        Assert.Contains("    GameName: DediGame", written, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingKeyGoesAtTheEndOfItsMapNotOfTheFile()
    {
        var written = ConfigFileWriter.Apply(File("ServerConfig", ("Srv_Password", "joinme")), Shipped);

        var lines = written.Split('\n');
        var at = Array.IndexOf(lines, "    Srv_Password: joinme");
        Assert.True(at > 0 && at < Array.IndexOf(lines, "GameConfig:"));
        // The commented line stays as the game shipped it.
        Assert.Contains("    # Srv_Password: secret", written, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmptyValueRemovesItsLineAndAKeptOneStays()
    {
        var file = File("ServerConfig", ("Srv_Public", ""), ("Srv_Name", ""));
        file = file with { Entries = [new ConfigEntry("Srv_Public", "", false), new ConfigEntry("Srv_Name", "", false) { Former = "Old" }] };

        var written = ConfigFileWriter.Apply(file, Shipped);

        Assert.DoesNotContain("Srv_Public", written, StringComparison.Ordinal);
        // A name the panel never wrote stays.
        Assert.Contains("    Srv_Name: My Server", written, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherMapIsPatchedOnWhatTheFirstWrote()
    {
        var first = ConfigFileWriter.Apply(File("ServerConfig", ("Srv_Port", "30100")), Shipped);
        var written = ConfigFileWriter.Apply(File("GameConfig", ("Mode", "Creative"), ("Seed", "42")), first);

        Assert.Contains("    Mode: Creative", written, StringComparison.Ordinal);
        Assert.Contains("    Seed: 42", written, StringComparison.Ordinal);
        Assert.Contains("    Srv_Port: 30100", written, StringComparison.Ordinal);
        Assert.True(written.IndexOf("    Seed: 42", StringComparison.Ordinal) > written.IndexOf("GameConfig:", StringComparison.Ordinal));
    }

    [Fact]
    public void AMissingMapIsAddedAtTheEnd()
    {
        var written = ConfigFileWriter.Apply(File("ServerConfig", ("Srv_Port", "30100")), "GameConfig:\n  Mode: Survival\n");

        Assert.Equal("GameConfig:\n  Mode: Survival\n\nServerConfig:\n    Srv_Port: 30100\n", written);
        Assert.Equal("ServerConfig:\n    Srv_Port: 30100\n", ConfigFileWriter.Apply(File("ServerConfig", ("Srv_Port", "30100")), null));
    }

    [Fact]
    public void AKeyNamedLikeTheMapInsideAnotherMapIsNotTheMap()
    {
        var written = ConfigFileWriter.Apply(File("ServerConfig", ("Srv_Port", "1")), "Other:\n  ServerConfig:\n    Srv_Port: 2\n");

        Assert.Contains("  ServerConfig:\n    Srv_Port: 2\n", written, StringComparison.Ordinal);
        Assert.EndsWith("\nServerConfig:\n    Srv_Port: 1\n", written, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Bad Section")]
    [InlineData("a:b")]
    [InlineData("1abc")]
    public void TheSectionIsATopLevelKey(string section)
    {
        var json = TestManifests.ChangeWithLinux("scpsl", m =>
        {
            var file = m["configFiles"]!.AsArray().First(f => (string?)f!["format"] == "colon")!;
            file["section"] = section;
        });

        Assert.Contains(TestManifests.Errors(json), e => e.Path.EndsWith(".section", StringComparison.Ordinal));
    }

    [Fact]
    public void AYamlFilesMapsCanBeDeclaredOneByOneButNotTwice()
    {
        static System.Text.Json.Nodes.JsonNode Map(string section) => System.Text.Json.Nodes.JsonNode.Parse(
            "{\"path\": \"pulsar.yaml\", \"format\": \"colon\", \"mode\": \"patch\", \"section\": \"" + section + "\", \"set\": {\"A\": \"1\"}}")!;
        var two = TestManifests.ChangeWithLinux("scpsl", m => { m["configFiles"]!.AsArray().Add(Map("One")); m["configFiles"]!.AsArray().Add(Map("Two")); });
        var twice = TestManifests.ChangeWithLinux("scpsl", m => { m["configFiles"]!.AsArray().Add(Map("One")); m["configFiles"]!.AsArray().Add(Map("One")); });

        Assert.Empty(TestManifests.ErrorsOrNone(two));
        Assert.Contains(TestManifests.Errors(twice), e => e.Path == "configFiles");
        Assert.True(ManifestFeatures.UsesYamlSections(TestManifests.Parse(two)));
    }
}
