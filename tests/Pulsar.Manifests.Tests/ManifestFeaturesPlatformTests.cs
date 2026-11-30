using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>
/// What a manifest asks of an agent is judged on the manifest as the node's platform reads it (<see cref="GameManifest.ForPlatform"/>):
/// a feature only the other platform's runtime or files use is not asked of this node's agent.
/// </summary>
public sealed class ManifestFeaturesPlatformTests
{
    private static GameManifest TwoPlatforms() => TestManifests.Parse(TestManifests.ChangeWithLinux("unturned", m =>
    {
        var linux = m["runtime"]!["linux-x64"]!.AsObject();
        linux["console"]!.AsObject()["mode"] = "pipes";
        linux["stop"] = JsonNode.Parse("""{"steps": [{"type": "ctrlC"}], "timeoutSeconds": 60}""");
        m["configFiles"]!.AsArray().Add(JsonNode.Parse(
            """{ "path": "extra/token.txt", "format": "text", "mode": "patch", "set": { "content": "x" }, "platforms": ["linux-x64"] }"""));
    }));

    [Fact]
    public void AFeatureOnlyTheLinuxRuntimeUsesIsNotAskedOfAWindowsNodeAndIsOfALinuxOne()
    {
        var manifest = TwoPlatforms();

        // The whole manifest uses them: the check that read every runtime refused a Windows node for them.
        Assert.True(ManifestFeatures.UsesPipesCtrlC(manifest));
        Assert.True(ManifestFeatures.UsesTextConfig(manifest));

        var windows = manifest.ForPlatform(ManifestValidator.WindowsX64);
        Assert.False(ManifestFeatures.UsesPipesCtrlC(windows));
        Assert.False(ManifestFeatures.UsesTextConfig(windows));

        var linux = manifest.ForPlatform(ManifestValidator.LinuxX64);
        Assert.True(ManifestFeatures.UsesPipesCtrlC(linux));
        Assert.True(ManifestFeatures.UsesTextConfig(linux));
    }

    [Fact]
    public void TheManifestAsANodeReadsItHasItsOwnRuntimeAndFilesAlone()
    {
        var manifest = TwoPlatforms();

        var windows = manifest.ForPlatform(ManifestValidator.WindowsX64);

        Assert.Equal([ManifestValidator.WindowsX64], windows.Platforms);
        Assert.Equal([ManifestValidator.WindowsX64], windows.Runtime.Keys);
        Assert.Equal(["Servers/pulsar/Server/Commands.dat", "Servers/pulsar/WorkshopDownloadConfig.json"], windows.ConfigFileList.Select(f => f.Path));
        Assert.True(windows.RunsOn(ManifestValidator.WindowsX64));
        Assert.Equal(3, manifest.ForPlatform(ManifestValidator.LinuxX64).ConfigFileList.Count);
        // A game that does not run on the platform is left as it is (the panel refuses it for that reason, not for a feature).
        var windowsOnly = TestManifests.Load("ao2027");
        Assert.Same(windowsOnly, windowsOnly.ForPlatform(ManifestValidator.LinuxX64));
    }
}
