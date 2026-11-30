using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>
/// Pulsar 1.0.54's lists of the ids themselves in JSON files (Unturned's Workshop items in <c>File_IDs</c>): numbers when
/// they are all digits, merged as the lists of objects are.
/// </summary>
public sealed class PlainListTests
{
    private static RenderedConfigFile Listing(params string[] ids) =>
        new("Servers/pulsar/WorkshopDownloadConfig.json", ConfigFileFormat.Json, ConfigFileMode.Patch, [])
        {
            Lists = [new ConfigList("/File_IDs", null, ids)],
        };

    [Fact]
    public void UnturnedListsItsWorkshopItemsAsNumbers()
    {
        var manifest = TestManifests.Load("unturned");
        Assert.True(ManifestFeatures.UsesPlainLists(manifest));
        Assert.Equal(new WorkshopList(304930, ","), manifest.VariableList.Single(v => v.Key == "workshop").Workshop);

        var values = manifest.VariableList.Where(v => v.Required && v.Default is null)
            .ToDictionary(v => v.Key, v => (string?)BundledGameSettingsTests.Sample(v), StringComparer.Ordinal);
        values["workshop"] = "2564798742,2848130773,2564798742";
        var plan = LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, new ServerBinding("abcd1234", values,
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default))));

        var file = plan.ConfigFiles.Single(f => f.Path == "Servers/pulsar/WorkshopDownloadConfig.json");
        Assert.Empty(file.Entries);
        var list = Assert.Single(file.Lists);
        Assert.Equal(("/File_IDs", (string?)null), (list.ArrayPath, list.Member));
        Assert.Equal(["2564798742", "2848130773"], list.Ids);
    }

    [Fact]
    public void IdsAreAddedAsNumbersAndTheGamesOtherMembersStay()
    {
        const string existing = """
            {
              "File_IDs": [],
              "Use_Cached_Downloads": true
            }
            """;

        var written = JsonNode.Parse(ConfigFileWriter.Apply(Listing("2564798742", "2848130773"), existing))!;

        Assert.Equal("[2564798742,2848130773]", written["File_IDs"]!.ToJsonString());
        Assert.True(written["Use_Cached_Downloads"]!.GetValue<bool>());
    }

    [Fact]
    public void ThePanelsFormerIdsGoAndWhatUsersAddedStays()
    {
        const string existing = """{ "File_IDs": [111, 222, "333", 444, 444] }""";

        // 222 was the panel's and is no longer listed; 111 and "333" were added by hand; 444 is listed (once).
        var written = ConfigFileWriter.Apply(Listing("444", "555"), existing, new Dictionary<string, IReadOnlyList<string>> { ["/File_IDs"] = ["222", "444"] });

        Assert.Equal("[111,\"333\",444,555]", JsonNode.Parse(written)!["File_IDs"]!.ToJsonString());
    }

    [Fact]
    public void IdsAreComparedByValueSoAStartAddsNoCopies()
    {
        // 0123 is the number 123, listed twice it is one id; a number written as 456.0 or 4.56e2 by hand is 456.
        var first = ConfigFileWriter.Apply(Listing("0123", "123", "456"), """{ "File_IDs": [456.0, 4.56e2] }""");
        Assert.Equal("[456.0,123]", JsonNode.Parse(first)!["File_IDs"]!.ToJsonString());

        var second = ConfigFileWriter.Apply(Listing("0123", "123", "456"), first, new Dictionary<string, IReadOnlyList<string>> { ["/File_IDs"] = ["0123", "456"] });
        Assert.Equal(first, second);

        // Taken out in the panel, written as 0123 there: the 123 in the file goes.
        var third = ConfigFileWriter.Apply(Listing("456"), second, new Dictionary<string, IReadOnlyList<string>> { ["/File_IDs"] = ["0123", "456"] });
        Assert.Equal("[456.0]", JsonNode.Parse(third)!["File_IDs"]!.ToJsonString());
    }

    [Fact]
    public void AnIdTooLargeForANumberIsAString()
    {
        var written = ConfigFileWriter.Apply(Listing("99999999999999999999999"), "{}");

        Assert.Equal("""["99999999999999999999999"]""", JsonNode.Parse(written)!["File_IDs"]!.ToJsonString());
        Assert.Equal(written, ConfigFileWriter.Apply(Listing("99999999999999999999999"), written,
            new Dictionary<string, IReadOnlyList<string>> { ["/File_IDs"] = ["99999999999999999999999"] }));
    }

    [Fact]
    public void AMissingFileIsMadeWithTheList()
    {
        Assert.Equal("""{"File_IDs":[2564798742]}""", JsonNode.Parse(ConfigFileWriter.Apply(Listing("2564798742"), null))!.ToJsonString());
    }

    [Fact]
    public void IdsThatAreNotAllDigitsAreStrings()
    {
        Assert.Equal("""["5965550F24A0C152"]""", JsonNode.Parse(ConfigFileWriter.Apply(Listing("5965550F24A0C152"), "{}"))!["File_IDs"]!.ToJsonString());
    }

    [Fact]
    public void AJsonFileMayWriteItsListsAlone()
    {
        Assert.Empty(TestManifests.ErrorsOrNone(File.ReadAllText(TestManifests.PathOf("unturned"))));
        Assert.True(SchemaTests.Validate(File.ReadAllText(TestManifests.PathOf("unturned"))).IsValid);

        // Without lists, a file still sets something.
        var json = TestManifests.ChangeWithLinux("unturned", m => m["configFiles"]![1]!.AsObject().Remove("lists"));
        Assert.Contains(TestManifests.Errors(json), e => e.Path == "configFiles[1].set");
    }

    [Fact]
    public void ListsOfObjectsAreNoPlainLists()
    {
        Assert.False(ManifestFeatures.UsesPlainLists(TestManifests.Load("arma-reforger")));
        Assert.True(ManifestFeatures.UsesCatalogLists(TestManifests.Load("unturned")));
    }
}
