using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>The <c>lua</c> configuration format (Pulsar 1.1.0): fields of a Lua table, Project Zomboid's <c>SandboxVars</c>.</summary>
public sealed class LuaConfigTests
{
    // As Project Zomboid (Build 42) writes it, cut short: comments in the system's language, nested tables.
    private const string Sandbox = """
        SandboxVars = {
            VERSION = 6,
            -- Cambiando esto se establece la opción avanzada. Por defecto=Normal
            -- 1 = Zombicidio
            Zombies = 4,
            Distribution = 1,
            LootItemRemovalList = "",
            ZombieVoronoiNoise = true,
            ZombieLore = {
                -- Por defecto=Rápidos
                Speed = 4,
                Strength = 2,
            },
            MultiplierConfig = {
                Global = 1.0,
            },
        }

        """;

    private static ConfigEntry Entry(string key, string value, ConfigValueKind kind = ConfigValueKind.Number) => new(key, value, Secret: false) { Kind = kind };

    private static string Apply(string? existing, params ConfigEntry[] entries) =>
        ConfigFileWriter.Apply(new RenderedConfigFile("zomboid/Server/pulsar_SandboxVars.lua", ConfigFileFormat.Lua, ConfigFileMode.Patch, entries) { Section = "SandboxVars" },
            existing);

    [Fact]
    public void FieldsAreReplacedWhereTheyAreAndTheRestStays()
    {
        var written = Apply(Sandbox, Entry("Zombies", "2"), Entry("ZombieLore.Speed", "1"), Entry("MultiplierConfig.Global", "3.5"),
            Entry("ZombieVoronoiNoise", "false", ConfigValueKind.Boolean));

        Assert.Equal(Sandbox.Replace("    Zombies = 4,", "    Zombies = 2,", StringComparison.Ordinal)
            .Replace("        Speed = 4,", "        Speed = 1,", StringComparison.Ordinal)
            .Replace("        Global = 1.0,", "        Global = 3.5,", StringComparison.Ordinal)
            .Replace("ZombieVoronoiNoise = true,", "ZombieVoronoiNoise = false,", StringComparison.Ordinal), written);
    }

    [Fact]
    public void AFieldOfTheRootIsNotTakenForTheSameNameInATable()
    {
        // ZombieLore.Strength is not the root's Strength, nor is the root's Zombies anyone's in a table.
        var text = Sandbox.Replace("    Distribution = 1,", "    Distribution = 1,\n    Strength = 9,", StringComparison.Ordinal);

        var written = Apply(text, Entry("Strength", "5"));

        Assert.Contains("    Strength = 5,", written, StringComparison.Ordinal);
        Assert.Contains("        Strength = 2,", written, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingFieldsAndTablesAreAddedAtTheEndOfTheirTable()
    {
        var written = Apply(Sandbox, Entry("DayLength", "3"), Entry("ZombieLore.Toughness", "1"), Entry("ZombieConfig.PopulationMultiplier", "2.0"));

        var lines = written.Split('\n');
        var rootClose = Array.LastIndexOf(lines, "}");
        Assert.Equal("    DayLength = 3,", lines[rootClose - 4]);
        Assert.Equal("    ZombieConfig = {", lines[rootClose - 3]);
        Assert.Equal("        PopulationMultiplier = 2.0,", lines[rootClose - 2]);
        Assert.Equal("    },", lines[rootClose - 1]);
        var strength = Array.IndexOf(lines, "        Strength = 2,");
        Assert.Equal("        Toughness = 1,", lines[strength + 1]);
        Assert.Equal("    },", lines[strength + 2]);
    }

    [Fact]
    public void AMissingFileIsMadeWithTheTableAndItsFields()
    {
        var written = Apply(null, Entry("Zombies", "1"), Entry("ZombieLore.Speed", "1"));

        Assert.Equal("SandboxVars = {\n    Zombies = 1,\n    ZombieLore = {\n        Speed = 1,\n    },\n}\n", written);
        Assert.Equal(written, Apply(written, Entry("Zombies", "1"), Entry("ZombieLore.Speed", "1")));
    }

    [Fact]
    public void TextIsQuotedAndNumbersAndBooleansAreNot()
    {
        var written = Apply(Sandbox, Entry("LootItemRemovalList", "Base.Axe;Base.Katana", ConfigValueKind.Text), Entry("Zombies", "3"),
            Entry("ZombieVoronoiNoise", "false", ConfigValueKind.Boolean));

        Assert.Contains("    LootItemRemovalList = \"Base.Axe;Base.Katana\",", written, StringComparison.Ordinal);
        Assert.Contains("    Zombies = 3,", written, StringComparison.Ordinal);
        Assert.Contains("    ZombieVoronoiNoise = false,", written, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmptyValueRemovesTheFieldAndRepeatsGo()
    {
        var text = Sandbox.Replace("    Distribution = 1,", "    Distribution = 1,\n    Zombies = 5,", StringComparison.Ordinal);

        var written = Apply(text, Entry("Distribution", ""), Entry("Zombies", "2"));

        Assert.DoesNotContain("Distribution", written, StringComparison.Ordinal);
        Assert.Single(written.Split('\n'), l => l.Contains("Zombies", StringComparison.Ordinal));
        Assert.Contains("    Zombies = 2,", written, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsLineEndingsStay()
    {
        var written = Apply(Sandbox.ReplaceLineEndings("\r\n"), Entry("Zombies", "2"));

        Assert.Equal(Sandbox.ReplaceLineEndings("\r\n").Replace("Zombies = 4,", "Zombies = 2,", StringComparison.Ordinal), written);
    }

    [Theory]
    [InlineData("SandboxVars = {\n    Zombies = 4,\n")] // never closed
    [InlineData("SandboxVars = {\n    Zombies = 4,\n    Odd = { 1,\n}\n")] // a table opened on a field's line
    [InlineData("Other = {\n}\n")] // another table
    [InlineData("SandboxVars = { Zombies = 4 }\n")] // all on one line
    public void AFileItCannotReadStopsTheStart(string text)
    {
        Assert.Throws<LaunchPlanException>(() => Apply(text, Entry("Zombies", "2")));
    }

    // The file is the game's own (and its mods'): a line of it must not hold the start for minutes (audit of 1.1.4).
    [Theory]
    [InlineData("    Zombies = 3{0}x,")]
    [InlineData("    }}{0}x")]
    [InlineData("    Zombies = 3{0}")]
    [InlineData("{0}x")]
    public void ALineWithALongRunOfSpacesIsReadAtOnce(string line)
    {
        var text = "SandboxVars = {\n" + string.Format(System.Globalization.CultureInfo.InvariantCulture, line, new string(' ', 200_000))
            + "\n    Distribution = 1,\n}\n";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            Apply(text, Entry("Distribution", "2"));
        }
        catch (LaunchPlanException)
        {
            // A line it cannot place stops the start: that is an answer too.
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Fact]
    public void ATableOnOneLineAndCommentsAndOtherLinesAroundTheTableStay()
    {
        var text = "-- written by the game\nSandboxVars = {\n    Map = { AllowMiniMap = false, },\n    Zombies = 4,\n}\nreturn SandboxVars\n";

        var written = Apply(text, Entry("Zombies", "2"));

        Assert.Equal(text.Replace("Zombies = 4,", "Zombies = 2,", StringComparison.Ordinal), written);
    }

    [Fact]
    public void BracesCommasAndDashesInsideStringsAreText()
    {
        var text = "SandboxVars = {\n    LootItemRemovalList = \"Base.A,Base.B {x} -- y\",\n    Zombies = 4,\n    ZombieLore = {\n        Speed = 4,\n    },\n}\n";

        var written = Apply(text, Entry("Zombies", "2"), Entry("ZombieLore.Speed", "1"), Entry("LootItemRemovalList", "Base.Axe,Base.Bat", ConfigValueKind.Text));

        Assert.Equal("SandboxVars = {\n    LootItemRemovalList = \"Base.Axe,Base.Bat\",\n    Zombies = 2,\n    ZombieLore = {\n        Speed = 1,\n    },\n}\n", written);
    }

    [Fact]
    public void ADeeperTableIsKeptAndAMissingFieldGoesAfterIt()
    {
        var text = "SandboxVars = {\n    Map = {\n        Inner = {\n            Speed = 9,\n        },\n        AllowMiniMap = false,\n    },\n}\n";

        var written = Apply(text, Entry("Map.Speed", "1"), Entry("Map.AllowWorldMap", "true", ConfigValueKind.Boolean));

        // Map.Inner.Speed is not Map.Speed: it stays, and Map.Speed is added at the end of Map.
        Assert.Equal("SandboxVars = {\n    Map = {\n        Inner = {\n            Speed = 9,\n        },\n        AllowMiniMap = false,\n"
            + "        Speed = 1,\n        AllowWorldMap = true,\n    },\n}\n", written);
    }

    [Fact]
    public void ALastFieldWithoutItsCommaGetsOneBeforeAFieldIsAdded()
    {
        var text = "SandboxVars = {\n    Zombies = 4 -- edited by hand\n    ZombieLore = {\n        Speed = 4\n    }\n}\n";

        var written = Apply(text, Entry("DayLength", "3"), Entry("ZombieLore.Toughness", "1"));

        Assert.Equal("SandboxVars = {\n    Zombies = 4 -- edited by hand\n    ZombieLore = {\n        Speed = 4,\n        Toughness = 1,\n    },\n    DayLength = 3,\n}\n", written);
    }

    [Fact]
    public void FieldsAreMatchedWithTheirCaseAsLuaReadsThem()
    {
        var text = "SandboxVars = {\n    zombies = 1,\n}\n";

        var written = Apply(text, Entry("Zombies", "2"));

        Assert.Equal("SandboxVars = {\n    zombies = 1,\n    Zombies = 2,\n}\n", written);
    }

    [Theory]
    [InlineData("a\"b")]
    [InlineData("a\\b")]
    [InlineData("a\nb")]
    public void QuotesBackslashesAndLineBreaksAreRefused(string value)
    {
        Assert.NotNull(ConfigFileWriter.ValueError(ConfigFileFormat.Lua, value));
    }

    private static string Manifest(Action<JsonObject> change) => TestManifests.ChangeWithLinux("css", manifest =>
    {
        manifest["configFiles"] = new JsonArray(new JsonObject
        {
            ["path"] = "sandbox.lua",
            ["format"] = "lua",
            ["mode"] = "patch",
            ["section"] = "SandboxVars",
            ["set"] = new JsonObject { ["Zombies"] = "{{var.maxPlayers}}", ["ZombieLore.Speed"] = "2" },
        });
        change(manifest);
    });

    [Fact]
    public void AValidLuaFileIsAccepted()
    {
        Assert.Empty(TestManifests.ErrorsOrNone(Manifest(_ => { })));
        Assert.True(ManifestFeatures.UsesLuaConfig(TestManifests.Parse(Manifest(_ => { }))));
        Assert.False(ManifestFeatures.UsesLuaConfig(TestManifests.Load("css")));
        Assert.True(SchemaTests.Validate(Manifest(_ => { })).IsValid);
    }

    [Theory]
    [InlineData("section", null)]
    [InlineData("section", "Sandbox Vars")]
    [InlineData("mode", "managed")]
    public void TheTableAndPatchModeAreRequired(string property, string? value)
    {
        var json = Manifest(m => m["configFiles"]![0]![property] = value);

        Assert.Contains(TestManifests.Errors(json), e => e.Path.StartsWith("configFiles[0]", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("A.B.C")]
    [InlineData("A-B")]
    [InlineData(".A")]
    public void KeysAreAFieldOrAFieldOfATable(string key)
    {
        var json = Manifest(m => m["configFiles"]![0]!["set"]![key] = "1");

        Assert.Contains(TestManifests.Errors(json), e => e.Path == $"configFiles[0].set.{key}");
    }

    [Fact]
    public void AKeyCannotBeInsideAnotherKeysValue()
    {
        var json = Manifest(m => m["configFiles"]![0]!["set"]!["ZombieLore"] = "1");

        Assert.Contains(TestManifests.Errors(json), e => e.Path == "configFiles[0].set");
    }
}
