namespace Pulsar.Manifests.Tests;

/// <summary>
/// Eco: online with a server token, offline without one; its RCON kept on this machine and UPnP off, since the game would
/// otherwise open the router's ports by itself (Pulsar 1.2.0).
/// </summary>
public sealed class EcoTests
{
    private static LaunchPlan Render(Dictionary<string, string?>? values = null)
    {
        var manifest = TestManifests.Load("eco");
        var binding = new ServerBinding("abcd1234", values ?? new Dictionary<string, string?>(),
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)),
            RconPassword: "rcon-secret-1", Directory: @"C:\Pulsar\servers\abcd1234");
        return LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding);
    }

    [Fact]
    public void WithoutATokenItStartsOffline()
    {
        Assert.Equal(["-nogui", "-offline"], Render().Arguments);
    }

    [Fact]
    public void ATokenIsOneArgumentAndASecret()
    {
        var plan = Render(new() { ["token"] = "abc.DEF-123_xyz" });

        Assert.Equal(["-nogui", "-userToken=abc.DEF-123_xyz"], plan.Arguments);
        Assert.Contains("abc.DEF-123_xyz", plan.Secrets);
    }

    [Fact]
    public void ItsRconListensOnThisMachineAndUpnpIsOff()
    {
        var network = Render().ConfigFiles.Single(f => f.Path == "Configs/Network.eco");

        Assert.Contains(network.Entries, e => e is { Key: "/RconIPAddress", Value: "127.0.0.1" });
        Assert.Contains(network.Entries, e => e is { Key: "/RconPassword", Value: "rcon-secret-1", Secret: true });
        Assert.Contains(network.Entries, e => e is { Key: "/UPnPEnabled", Value: "false", Kind: ConfigValueKind.Boolean });
        Assert.Contains(network.Entries, e => e is { Key: "/GameServerPort", Value: "3000", Kind: ConfigValueKind.Number });
    }

    [Fact]
    public void SettingsLeftUnsetKeepTheFilesOwn()
    {
        var existing = """{ "Name": "Mine", "PublicServer": true, "DefaultSlots": 12, "Password": "old", "UPnPEnabled": true }""";

        var written = ConfigFileWriter.Apply(Render().ConfigFiles.Single(), existing);

        Assert.Contains("\"Name\": \"Mine\"", written, StringComparison.Ordinal);
        Assert.Contains("\"PublicServer\": true", written, StringComparison.Ordinal);
        Assert.Contains("\"DefaultSlots\": 12", written, StringComparison.Ordinal);
        Assert.DoesNotContain("old", written, StringComparison.Ordinal);
        Assert.Contains("\"UPnPEnabled\": false", written, StringComparison.Ordinal);
    }

    [Fact]
    public void ACopyOfASettingInOtherLettersCannotUndoThePanels()
    {
        var existing = """{ "RconIPAddress": "Any", "rconipaddress": "Any", "UPnPEnabled": true, "upnpenabled": true, "Rate": 20 }""";

        var written = ConfigFileWriter.Apply(Render().ConfigFiles.Single(), existing);

        // The game reads names without case, the last one winning: only the panel's stays.
        Assert.DoesNotContain("rconipaddress", written, StringComparison.Ordinal);
        Assert.DoesNotContain("upnpenabled", written, StringComparison.Ordinal);
        Assert.Contains("\"RconIPAddress\": \"127.0.0.1\"", written, StringComparison.Ordinal);
        Assert.Contains("\"Rate\": 20", written, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSchemaTakesTheBundledManifest()
    {
        Assert.True(SchemaTests.Validate(File.ReadAllText(TestManifests.PathOf("eco"))).IsValid);
    }
}
