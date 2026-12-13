using System.Text;
using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>What the audit of 1.1.4 found in how manifests are read and checked, kept fixed.</summary>
public sealed class AuditFixesTests
{
    private static JsonObject Game(string game) => JsonNode.Parse(File.ReadAllText(TestManifests.PathOf(game)))!.AsObject();

    /// <summary>
    /// The password must reach the game on every platform that has RCON: one only a file of another platform takes left
    /// the Linux server waiting for an RCON that never answered.
    /// </summary>
    [Fact]
    public void TheRconPasswordMustReachTheGameOnEachPlatformItRunsOn()
    {
        var ark = Game("ark-sa");
        foreach (var file in ark["configFiles"]!.AsArray())
        {
            if (file!["set"]!.ToJsonString().Contains("{{rcon.password}}", StringComparison.Ordinal))
            {
                file["platforms"] = new JsonArray("windows-x64");
            }
        }

        var errors = TestManifests.ErrorsOrNone(ark.ToJsonString());

        Assert.Contains(errors, e => e.Path == "runtime" && e.Message.Contains("linux-x64", StringComparison.Ordinal));
        Assert.DoesNotContain(errors, e => e.Message.Contains("on windows-x64", StringComparison.Ordinal));
    }

    /// <summary>A mod source's folder is the schema's: never Pulsar's own, nor a short name that could be its.</summary>
    [Theory]
    [InlineData("PULSAR~1/x")]
    [InlineData("mods~1")]
    [InlineData("my mods")]
    [InlineData(".pulsar/mods")]
    public void AModFolderIsAPlainFolderOfTheServers(string folder)
    {
        var minecraft = Game("minecraft");
        minecraft["mods"]![0]!["types"]!["fabric"]!["folder"] = folder;

        Assert.Contains(TestManifests.ErrorsOrNone(minecraft.ToJsonString()), e => e.Path.EndsWith(".folder", StringComparison.Ordinal));
    }

    /// <summary>The older spelling of the .NET runtime's settings, and its host's own, load code as DOTNET_ does.</summary>
    [Theory]
    [InlineData("COMPlus_ReadyToRun")]
    [InlineData("COREHOST_TRACE")]
    [InlineData("DOTNET_STARTUP_HOOKS")]
    public void TheRuntimesOwnSettingsAreNotAManifestsToSet(string name)
    {
        var terraria = Game("terraria");
        terraria["runtime"]!["windows-x64"]!["environment"] = new JsonObject { [name] = "1" };

        Assert.Contains(TestManifests.ErrorsOrNone(terraria.ToJsonString()), e => e.Path.Contains("environment", StringComparison.Ordinal));
    }

    /// <summary>
    /// A manifest being taken in says each thing once, with the schema's own names: read the lenient way, the last of
    /// "name" and "NAME" won, which is not what whoever reviews the text reads first.
    /// </summary>
    [Fact]
    public void AManifestTakenInHasEachNameOnceAndAsTheSchemaWritesIt()
    {
        var text = File.ReadAllText(TestManifests.PathOf("css"));
        Assert.True(ManifestParser.Parse(Encoding.UTF8.GetBytes(text), asWritten: true).IsValid);

        var twice = text.Replace("\"name\": \"Counter-Strike: Source\"", "\"name\": \"Counter-Strike: Source\", \"name\": \"Something else\"", StringComparison.Ordinal);
        Assert.NotEqual(text, twice);
        Assert.False(ManifestParser.Parse(Encoding.UTF8.GetBytes(twice), asWritten: true).IsValid);

        var otherCase = text.Replace("\"platforms\":", "\"Platforms\":", StringComparison.Ordinal);
        Assert.NotEqual(text, otherCase);
        Assert.False(ManifestParser.Parse(Encoding.UTF8.GetBytes(otherCase), asWritten: true).IsValid);
        // One stored before this rule is still read as it was.
        Assert.True(ManifestParser.Parse(Encoding.UTF8.GetBytes(otherCase)).IsValid);
    }

    /// <summary>Every manifest the panel ships passes the stricter reading.</summary>
    [Fact]
    public void EveryBundledManifestIsWrittenAsTheSchemaSays()
    {
        var games = Path.GetDirectoryName(Path.GetDirectoryName(TestManifests.PathOf("css")))!;
        foreach (var file in Directory.EnumerateFiles(games, "manifest.json", SearchOption.AllDirectories))
        {
            var result = ManifestParser.Parse(File.ReadAllBytes(file), asWritten: true);

            Assert.True(result.IsValid, $"{file}: {string.Join("; ", result.Errors)}");
        }
    }

    /// <summary>An update downloads the game it installed: another app's files would land in the server's folder.</summary>
    [Fact]
    public void EveryBundledManifestUpdatesTheSteamAppsItInstalls()
    {
        var games = Path.GetDirectoryName(Path.GetDirectoryName(TestManifests.PathOf("css")))!;
        foreach (var file in Directory.EnumerateFiles(games, "manifest.json", SearchOption.AllDirectories))
        {
            var manifest = JsonNode.Parse(File.ReadAllText(file))!;
            if (manifest["update"]?["steps"] is not JsonArray updates)
            {
                continue;
            }

            var installed = AppIds(manifest["install"]?["steps"] as JsonArray);
            foreach (var appId in AppIds(updates))
            {
                Assert.True(installed.Contains(appId), $"{file}: the update downloads Steam app {appId}, which the install never did.");
            }
        }

        static HashSet<long> AppIds(JsonArray? steps) =>
            [.. (steps ?? []).Where(s => (string?)s?["type"] == "steamcmd").Select(s => (long)s!["appId"]!)];
    }
}
