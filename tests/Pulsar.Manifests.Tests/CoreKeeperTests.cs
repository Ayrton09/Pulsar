using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>
/// Core Keeper: a Unity server with no console, stopped on Windows by closing its hidden window (<c>closeWindow</c>), and on
/// Linux given a virtual display (<c>virtualDisplay</c>), without which it makes no world (Pulsar 1.2.0).
/// </summary>
public sealed class CoreKeeperTests
{
    [Fact]
    public void ItStopsByItsWindowOnWindowsAndWithCtrlCOnLinux()
    {
        var manifest = TestManifests.Load("core-keeper");

        Assert.True(ManifestFeatures.UsesCloseWindow(manifest, ManifestValidator.WindowsX64));
        Assert.False(ManifestFeatures.UsesCloseWindow(manifest, ManifestValidator.LinuxX64));
        Assert.IsType<CtrlCStop>(Assert.Single(manifest.Runtime[ManifestValidator.LinuxX64].Stop!.Steps));
    }

    [Fact]
    public void ItGetsAVirtualDisplayOnLinuxOnly()
    {
        var manifest = TestManifests.Load("core-keeper");
        var binding = new ServerBinding("abcd1234", new Dictionary<string, string?>(),
            manifest.PortList.Where(p => p.Required).ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)),
            Directory: "/srv/pulsar/servers/abcd1234");

        Assert.True(ManifestFeatures.UsesVirtualDisplay(manifest, ManifestValidator.LinuxX64));
        Assert.False(ManifestFeatures.UsesVirtualDisplay(manifest, ManifestValidator.WindowsX64));
        Assert.True(LaunchPlanRenderer.Render(manifest, ManifestValidator.LinuxX64, binding).VirtualDisplay);
        Assert.False(LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding).VirtualDisplay);
    }

    [Fact]
    public void ItsDirectPortIsOptionalAndOpensTheNextOneToo()
    {
        var manifest = TestManifests.Load("core-keeper");
        var binding = new ServerBinding("abcd1234", new Dictionary<string, string?>(), new Dictionary<string, PortAssignment>(),
            Directory: @"D:\Pulsar\servers\abcd1234");

        var plan = LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding);

        // Without it, players join through Steam's relay with the Game ID: no -port, which would turn direct connections on.
        Assert.DoesNotContain("-port", plan.Arguments);
        Assert.Equal(1, manifest.PortList.Single(p => p.Name == "direct_next").Follows!.Offset);
    }

    [Fact]
    public void ClosingAWindowStopsAGameOnWindowsOnly()
    {
        var json = TestManifests.ChangeWithLinux("core-keeper", m => m["runtime"]!["linux-x64"]!.AsObject().Remove("stop"));

        Assert.Contains(TestManifests.Errors(json), e => e.Path == "stop" && e.Message.Contains("closeWindow", StringComparison.Ordinal));
    }

    [Fact]
    public void ALinuxRuntimeCannotCloseAWindowEither()
    {
        var json = TestManifests.ChangeWithLinux("core-keeper",
            m => m["runtime"]!["linux-x64"]!["stop"] = JsonNode.Parse("""{"steps": [{"type": "closeWindow"}], "timeoutSeconds": 30}"""));

        Assert.Contains(TestManifests.Errors(json), e => e.Path == "runtime.linux-x64.stop");
    }

    [Fact]
    public void OnlyANativeLinuxRuntimeGetsAVirtualDisplay()
    {
        var windows = TestManifests.ChangeWithLinux("core-keeper", m => m["runtime"]!["windows-x64"]!["virtualDisplay"] = true);
        var wine = TestManifests.ChangeWithLinux("vrising", m => m["runtime"]!["linux-x64"]!["virtualDisplay"] = true);

        Assert.Contains(TestManifests.Errors(windows), e => e.Path == "runtime.windows-x64.virtualDisplay");
        Assert.False(SchemaTests.Validate(windows).IsValid);
        Assert.Contains(TestManifests.Errors(wine), e => e.Path == "runtime.linux-x64.virtualDisplay");
        Assert.False(SchemaTests.Validate(wine).IsValid);
    }

    [Fact]
    public void TheAgentSetsTheDisplay()
    {
        var json = TestManifests.ChangeWithLinux("core-keeper", m => m["runtime"]!["linux-x64"]!["environment"] = JsonNode.Parse("""{"DISPLAY": ":0"}"""));

        Assert.Contains(TestManifests.Errors(json), e => e.Path == "runtime.linux-x64.environment.DISPLAY");
    }

    [Fact]
    public void TheSchemaTakesTheBundledManifest()
    {
        Assert.True(SchemaTests.Validate(File.ReadAllText(TestManifests.PathOf("core-keeper"))).IsValid);
    }
}
