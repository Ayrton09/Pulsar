namespace Pulsar.Manifests.Tests;

/// <summary>
/// Mordhau: its RCON, set in its Game.ini, listens on every address, so nothing a user may add to its command line moves
/// it or overrides that file (Pulsar 1.2.0).
/// </summary>
public sealed class MordhauTests
{
    private static ServerBinding Binding(GameManifest manifest, params string[] extras) =>
        new("abcd1234", new Dictionary<string, string?>(StringComparer.Ordinal),
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)),
            RconPassword: "rcon-secret-1", Directory: "/srv/pulsar/servers/abcd1234")
        { ExtraArguments = extras };

    [Theory]
    [InlineData(ManifestValidator.WindowsX64)]
    [InlineData(ManifestValidator.LinuxX64)]
    public void ItsRconTakesTheAgentsPortAndPasswordFromGameIni(string platform)
    {
        var manifest = TestManifests.Load("mordhau");
        var plan = LaunchPlanRenderer.Render(manifest, platform, Binding(manifest));
        var session = plan.ConfigFiles.Single(f => f.Section == "/Script/Mordhau.MordhauGameSession");

        Assert.EndsWith(platform == ManifestValidator.WindowsX64 ? "WindowsServer/Game.ini" : "LinuxServer/Game.ini", session.Path, StringComparison.Ordinal);
        Assert.Contains(session.Entries, e => e is { Key: "RconPort", Value: "27020" });
        Assert.Contains(session.Entries, e => e is { Key: "RconPassword", Value: "rcon-secret-1", Secret: true });
    }

    [Theory]
    [InlineData("RCONPORT=25565")]
    [InlineData("-RCONPORT=25565")]
    [InlineData("-RconPassword=known")]
    [InlineData("FFA_ThePit?RconPassword=known")]
    [InlineData("-ini:Game:[/Script/Mordhau.MordhauGameSession]:RconPort=25565")]
    [InlineData("-iniFile=other.ini")]
    [InlineData("-Port=7778")]
    public void ExtraArgumentsCannotMoveItsRconNorOverrideItsSettingsFiles(string extra)
    {
        var manifest = TestManifests.Load("mordhau");
        foreach (var platform in (string[])[ManifestValidator.WindowsX64, ManifestValidator.LinuxX64])
        {
            Assert.NotNull(LaunchPlanRenderer.Check(manifest, platform, Binding(manifest, extra)));
        }
    }

    [Fact]
    public void OtherExtraArgumentsStillReachTheGame()
    {
        var manifest = TestManifests.Load("mordhau");

        Assert.Null(LaunchPlanRenderer.Check(manifest, ManifestValidator.LinuxX64, Binding(manifest, "-nosteam", "MaxTickRate=60")));
    }
}
