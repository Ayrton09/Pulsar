namespace Pulsar.Manifests.Tests;

/// <summary>
/// Myth of Empires: its remote console speaks Source RCON on this machine, and the game writes that console's password to
/// its log, so the logs are private (Pulsar 1.2.0).
/// </summary>
public sealed class MythOfEmpiresTests
{
    private static LaunchPlan Render(Dictionary<string, string?>? values = null, IReadOnlyList<string>? extra = null)
    {
        var manifest = TestManifests.Load("myth-of-empires");
        var binding = new ServerBinding("abcd1234", values ?? new Dictionary<string, string?>(),
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)),
            RconPassword: "rcon-secret-1", Directory: @"C:\Pulsar\servers\abcd1234")
        { ExtraArguments = extra };
        return LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding);
    }

    [Fact]
    public void ItsRemoteConsoleListensOnThisMachineWithTheAgentsPassword()
    {
        var arguments = Render().Arguments;

        Assert.Contains("-ShutDownServiceIP=127.0.0.1", arguments);
        Assert.Contains("-ShutDownServiceKey=rcon-secret-1", arguments);
        Assert.Contains("-ShutDownServicePort=13888", arguments);
        Assert.Contains("rcon-secret-1", Render().Secrets);
    }

    [Fact]
    public void ItsLogsArePrivateAndNeedTheCapability()
    {
        var manifest = TestManifests.Load("myth-of-empires");

        Assert.Equal(["MOE/Saved/Logs", "MOE/Saved/Crashes"], manifest.Runtime[ManifestValidator.WindowsX64].Console.PrivatePaths);
        Assert.True(ManifestFeatures.UsesPrivatePaths(manifest));
        Assert.False(ManifestFeatures.UsesPrivatePaths(TestManifests.Load("cs16"))); // GoldSrc's own capability covers it
    }

    [Theory]
    [InlineData("-ShutDownServiceIP=0.0.0.0")]
    [InlineData("-ShutDownServiceKey=mine")]
    [InlineData("-bStartShutDownServiceInPrivateServer=false")]
    [InlineData("-ABSLOG=C:/elsewhere/leak.log")]
    public void ExtraArgumentsCannotMoveItsConsole(string extra)
    {
        var manifest = TestManifests.Load("myth-of-empires");
        var binding = new ServerBinding("abcd1234", new Dictionary<string, string?>(),
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)),
            RconPassword: "rcon-secret-1", Directory: @"C:\Pulsar\servers\abcd1234")
        { ExtraArguments = [extra] };

        Assert.NotNull(LaunchPlanRenderer.Check(manifest, ManifestValidator.WindowsX64, binding));
    }

    [Fact]
    public void TheNameAndAdminsArePassedOnlyWhenSet()
    {
        Assert.DoesNotContain(Render().Arguments, a => a.StartsWith("-SessionName=", StringComparison.Ordinal) || a.StartsWith("-ServerAdminAccounts=", StringComparison.Ordinal));

        var set = Render(new() { ["name"] = "Mi servidor", ["admin"] = "76561198000000001" }).Arguments;
        Assert.Contains("-SessionName=Mi servidor", set);
        Assert.Contains("-ServerAdminAccounts=76561198000000001", set);
    }

    [Fact]
    public void ItStopsWithShutdownServerWhichSaves()
    {
        var manifest = TestManifests.Load("myth-of-empires");

        Assert.Equal("ShutdownServer", Assert.IsType<RconCommandStop>(Assert.Single(manifest.Stop!.Steps)).Command);
        Assert.Equal("OnSaveLevelData, save succeed", manifest.Backup!.Save!.Confirmation);
    }

    [Fact]
    public void TheSchemaTakesTheBundledManifest()
    {
        Assert.True(SchemaTests.Validate(File.ReadAllText(TestManifests.PathOf("myth-of-empires"))).IsValid);
    }
}
