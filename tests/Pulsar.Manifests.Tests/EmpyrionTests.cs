namespace Pulsar.Manifests.Tests;

/// <summary>
/// Empyrion: its settings sit under two maps of a YAML file (ServerConfig, GameConfig), patched in place in a copy of the
/// game's dedicated.yaml, and its only console is telnet, stopped with saveandexit (Pulsar 1.1.9).
/// </summary>
public sealed class EmpyrionTests
{
    // The start of the game's shipped dedicated.yaml (build 5232), CRLF and all.
    private const string Shipped =
        "### Dedicated server settings \r\n\r\nServerConfig:\r\n    Srv_Port: 30000\r\n    Srv_Name: My Server\r\n" +
        "    # Srv_Password: Abc # Only use with public servers (not for Local Coop)\r\n    # Srv_MaxPlayers: 8\r\n\r\n" +
        "    Srv_Public: true\r\n    # Tel_Enabled: true    \r\n    # Tel_Port: 30004\r\n    # Tel_Pwd: Abc\r\n    EACActive: true\r\n\r\n" +
        "GameConfig:\r\n    GameName: DediGame                       # Determines name of the save game \r\n    Mode: Survival\r\n";

    private static string Written(Dictionary<string, string?>? values = null)
    {
        var manifest = TestManifests.Load("empyrion");
        var binding = new ServerBinding("abcd1234", values ?? new Dictionary<string, string?>(),
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)),
            RconPassword: "rcon-secret-1", Directory: @"C:\Pulsar\servers\abcd1234");
        var plan = LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding);
        return plan.ConfigFiles.Aggregate(Shipped, (text, file) => ConfigFileWriter.Apply(file, text));
    }

    [Fact]
    public void TelnetIsTurnedOnWithTheAgentsPasswordInsideServerConfig()
    {
        var lines = Written().Split("\r\n");
        var game = Array.IndexOf(lines, "GameConfig:");

        foreach (var line in (string[])["    Tel_Enabled: true", "    Tel_Port: 30004", "    Tel_Pwd: rcon-secret-1"])
        {
            var at = Array.IndexOf(lines, line);
            Assert.True(at > 0 && at < game, line);
        }
    }

    [Fact]
    public void SettingsLeftUnsetKeepTheFilesOwnAndSetOnesGoInPlace()
    {
        var unset = Written();
        Assert.Contains("    Srv_Name: My Server\r\n", unset, StringComparison.Ordinal);
        Assert.Contains("    Srv_Public: true\r\n", unset, StringComparison.Ordinal);
        Assert.Contains("    # Srv_Password: Abc", unset, StringComparison.Ordinal);

        var set = Written(new() { ["name"] = "Pulsar", ["listed"] = "false", ["mode"] = "Creative", ["password"] = "joinme" });
        Assert.Contains("    Srv_Name: Pulsar\r\n", set, StringComparison.Ordinal);
        Assert.Contains("    Srv_Public: false\r\n", set, StringComparison.Ordinal);
        Assert.Contains("    Mode: Creative\r\n", set, StringComparison.Ordinal);
        Assert.True(set.IndexOf("    Srv_Password: joinme", StringComparison.Ordinal) < set.IndexOf("GameConfig:", StringComparison.Ordinal));
    }

    [Fact]
    public void ItStopsWithSaveAndExitOverTelnet()
    {
        var manifest = TestManifests.Load("empyrion");

        Assert.Equal("saveandexit 0", Assert.IsType<RconCommandStop>(Assert.Single(manifest.Stop!.Steps)).Command);
        Assert.Equal(RconProtocol.Telnet, manifest.Runtime[ManifestValidator.WindowsX64].Console.Rcon!.Protocol);
        Assert.True(ManifestFeatures.UsesYamlSections(manifest));
    }

    [Fact]
    public void TheSchemaTakesTheBundledManifest()
    {
        Assert.True(SchemaTests.Validate(File.ReadAllText(TestManifests.PathOf("empyrion"))).IsValid);
    }
}
