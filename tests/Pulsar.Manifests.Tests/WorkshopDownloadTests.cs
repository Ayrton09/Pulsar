using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>Pulsar 1.1.0: Workshop items the agent downloads itself (Conan Exiles' mods, listed in its modlist.txt).</summary>
public sealed class WorkshopDownloadTests
{
    private static LaunchPlan Render(GameManifest manifest, string mods)
    {
        var values = manifest.VariableList.Where(v => v.Required && v.Default is null)
            .ToDictionary(v => v.Key, v => (string?)BundledGameSettingsTests.Sample(v), StringComparer.Ordinal);
        values["mods"] = mods;
        var binding = new ServerBinding("abcd1234", values,
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)), RconPassword: "rcon-secret", Directory: @"C:\Servers\abcd1234");
        return LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding);
    }

    [Fact]
    public void ConanExilesDownloadsItsModsInTheirOrderAndListsThemInItsModList()
    {
        var manifest = TestManifests.Load("conan-exiles");
        Assert.True(ManifestFeatures.UsesWorkshopDownloads(manifest));

        var download = Assert.Single(Render(manifest, "3720904511,880454836,3720904511").WorkshopDownloads);

        Assert.Equal((440900L, "ConanSandbox/Mods/modlist.txt", ".pak"), (download.AppId, download.ListFile, download.Extension));
        Assert.Equal([3720904511UL, 880454836UL], download.Ids);
        Assert.Empty(Assert.Single(Render(manifest, "").WorkshopDownloads).Ids);
    }

    [Theory]
    [InlineData("12 +quit")]
    [InlineData("-1")]
    [InlineData("0")]
    [InlineData("99999999999999999999999")]
    public void AnIdThatIsNotAPositiveNumberStopsTheStart(string mods)
    {
        // An imported template could loosen the pattern: the ids still go on SteamCMD's command line as numbers only.
        var json = TestManifests.ChangeWithLinux("conan-exiles", m =>
            m["variables"]!.AsArray().Single(v => (string?)v!["key"] == "mods")!["pattern"] = "^([0-9]+(.*))?$");

        Assert.Throws<LaunchPlanException>(() => Render(TestManifests.Parse(json), mods));
    }

    [Theory]
    [InlineData("extension", "pak")]
    [InlineData("extension", ".p k")]
    [InlineData("listFile", "../modlist.txt")]
    [InlineData("listFile", ".pulsar/modlist.txt")]
    public void TheListFileAndExtensionAreChecked(string member, string value)
    {
        var json = TestManifests.ChangeWithLinux("conan-exiles", m =>
            m["variables"]!.AsArray().Single(v => (string?)v!["key"] == "mods")!["workshop"]!["download"]![member] = value);

        Assert.Contains(TestManifests.Errors(json), e => e.Path.EndsWith("." + member, StringComparison.Ordinal));
    }

    [Fact]
    public void AGameRunWithWineDoesNotDownloadItsItemsThroughTheAgent()
    {
        var json = TestManifests.ChangeWithLinux("conan-exiles", m => m["runtime"]!["linux-x64"]!["wine"] = true);

        Assert.Contains(TestManifests.Errors(json), e => e.Path == "variables" && e.Message.Contains("Wine", StringComparison.Ordinal));
    }

    [Fact]
    public void TheIdsAreDigitsOnly()
    {
        var json = TestManifests.ChangeWithLinux("conan-exiles", m =>
            m["variables"]!.AsArray().Single(v => (string?)v!["key"] == "mods")!["pattern"] = "^.*$");

        Assert.Contains(TestManifests.Errors(json), e => e.Path.EndsWith(".pattern", StringComparison.Ordinal));
    }
}
