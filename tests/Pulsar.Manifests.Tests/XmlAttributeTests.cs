using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>
/// Attributes of an XML configuration file (Pulsar 1.2.0), as Barotrauma keeps its settings: every one an attribute of
/// the root element of its <c>serversettings.xml</c>.
/// </summary>
public sealed class XmlAttributeTests
{
    private const string Settings = """
        <?xml version="1.0" encoding="utf-8"?>
        <serversettings
          port="27015"
          ServerName="Server"
          password=""
          MaxPlayers="10">
          <campaignsettings
            PresetName="Normal" />
        </serversettings>
        """;

    private static RenderedConfigFile File(params (string Key, string Value)[] entries) =>
        new("serversettings.xml", ConfigFileFormat.Xml, ConfigFileMode.Patch, [.. entries.Select(e => new ConfigEntry(e.Key, e.Value, Secret: false))]);

    [Fact]
    public void AnAttributeIsReplacedWhereItIsAndAMissingOneIsAdded()
    {
        var written = ConfigFileWriter.Apply(File(("/serversettings/@ServerName", "Pulsar & \"friends\""), ("/serversettings/@IsPublic", "True"),
            ("/serversettings/campaignsettings/@PresetName", "Hard")), Settings);

        Assert.Contains("ServerName=\"Pulsar &amp; &quot;friends&quot;\"", written, StringComparison.Ordinal);
        Assert.Contains("IsPublic=\"True\"", written, StringComparison.Ordinal);
        Assert.Contains("PresetName=\"Hard\"", written, StringComparison.Ordinal);
        Assert.Contains("MaxPlayers=\"10\"", written, StringComparison.Ordinal); // the game's other settings stay
        Assert.True(written.IndexOf("port=", StringComparison.Ordinal) < written.IndexOf("ServerName=", StringComparison.Ordinal));
    }

    [Fact]
    public void AnEmptyValueRemovesTheAttributeAndAMissingFileStartsAsItsRoot()
    {
        var written = ConfigFileWriter.Apply(File(("/serversettings/@password", "")), Settings);
        Assert.DoesNotContain("password=", written, StringComparison.Ordinal);

        Assert.Contains("<serversettings port=\"27016\"", ConfigFileWriter.Apply(File(("/serversettings/@port", "27016")), null), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/serversettings/@ServerName", true)]
    [InlineData("/serversettings/campaignsettings/@PresetName", true)]
    [InlineData("/serversettings/@Server Name", false)]
    [InlineData("/serversettings/@", false)]
    [InlineData("/@ServerName", false)]
    [InlineData("/serversettings/@a/@b", false)]
    [InlineData("/serversettings/@xmlns:x", false)]
    public void AnAttributeKeyIsAnElementsPathThenItsName(string key, bool valid)
    {
        Assert.Equal(valid, ManifestValidator.XmlAttributePattern().IsMatch(key));
    }

    [Fact]
    public void AnElementsAttributeIsNotInsideItButAnotherElementIs()
    {
        static string Manifest(params string[] keys) => TestManifests.Change("space-engineers", m =>
        {
            var set = new JsonObject();
            foreach (var key in keys)
            {
                set[key] = "x";
            }

            m["configFiles"]![0]!["set"] = set;
            m["configFiles"]![0]!.AsObject().Remove("lists");
            m["configFiles"]![0]!.AsObject().Remove("keepIfEmpty");
        });

        Assert.DoesNotContain(TestManifests.ErrorsOrNone(Manifest("/MyConfigDedicated/ServerName", "/MyConfigDedicated/ServerName/@lang")),
            e => e.Path.EndsWith(".set", StringComparison.Ordinal));
        Assert.Contains(TestManifests.ErrorsOrNone(Manifest("/MyConfigDedicated/SessionSettings", "/MyConfigDedicated/SessionSettings/MaxPlayers")),
            e => e.Path.EndsWith(".set", StringComparison.Ordinal));
        Assert.Contains(TestManifests.ErrorsOrNone(Manifest("/MyConfigDedicated/SessionSettings", "/MyConfigDedicated/SessionSettings/Limits/@max")),
            e => e.Path.EndsWith(".set", StringComparison.Ordinal));
        // A key and the same key with a trailing slash: refused, never an error of the validator itself.
        Assert.NotEmpty(TestManifests.ErrorsOrNone(Manifest("/MyConfigDedicated/ServerName", "/MyConfigDedicated/ServerName/")));
    }
}
