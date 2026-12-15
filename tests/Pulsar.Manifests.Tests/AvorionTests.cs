namespace Pulsar.Manifests.Tests;

/// <summary>
/// Avorion: its console reads no piped input, so Pulsar talks to it over RCON, which it keeps on this machine; its own
/// hourly backups stay in the server's folder (Pulsar 1.2.0).
/// </summary>
public sealed class AvorionTests
{
    private static LaunchPlan Render(string platform, Dictionary<string, string?>? values = null)
    {
        var manifest = TestManifests.Load("avorion");
        var all = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in values ?? [])
        {
            all[key] = value;
        }

        var directory = platform == ManifestValidator.WindowsX64 ? @"C:\Pulsar\servers\abcd1234" : "/srv/pulsar/servers/abcd1234";
        var binding = new ServerBinding("abcd1234", all,
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)),
            RconPassword: "rcon-secret-1", Directory: directory);
        return LaunchPlanRenderer.Render(manifest, platform, binding);
    }

    [Theory]
    [InlineData(ManifestValidator.WindowsX64)]
    [InlineData(ManifestValidator.LinuxX64)]
    public void ItsRconListensOnThisMachineOnlyWithTheAgentsPassword(string platform)
    {
        var networking = Render(platform).ConfigFiles.Single(f => f.Section == "Networking");

        Assert.Equal("galaxy/avorion_galaxy/server.ini", networking.Path);
        Assert.Contains(networking.Entries, e => e is { Key: "rconIp", Value: "127.0.0.1" });
        Assert.Contains(networking.Entries, e => e is { Key: "rconPassword", Value: "rcon-secret-1", Secret: true });
        Assert.Contains(networking.Entries, e => e is { Key: "rconPort", Value: "27015" });
    }

    [Theory]
    [InlineData(ManifestValidator.WindowsX64)]
    [InlineData(ManifestValidator.LinuxX64)]
    public void ItsOwnBackupsStayInTheServersFolder(string platform)
    {
        var system = Render(platform).ConfigFiles.Single(f => f.Section == "System");
        var path = system.Entries.Single(e => e.Key == "backupsPath").Value;

        // Left empty, the game writes them to the account's profile, outside the server.
        // Relative to the server's folder, where the game runs: an absolute path would need backslashes on Windows, which no ini value takes.
        Assert.Equal("galaxy-backups", path);
    }

    [Fact]
    public void SettingsLeftUnsetKeepTheGalaxysOwn()
    {
        var existing = "[Game]\nDifficulty=2\nCollisionDamage=0.5\n[System]\nsaveInterval=900\n[Networking]\nisListed=true\n[Administration]\nname=Mine\npassword=old\nmaxPlayers=4\n";
        var plan = Render(ManifestValidator.LinuxX64);

        var written = plan.ConfigFiles.Aggregate(existing, (text, file) => ConfigFileWriter.Apply(file, text));

        foreach (var kept in (string[])["Difficulty=2", "CollisionDamage=0.5", "saveInterval=900", "isListed=true", "name=Mine"])
        {
            Assert.Contains(kept, written, StringComparison.Ordinal);
        }

        // The join password is the panel's, also when it is empty (the line goes and the game's own, none, applies), and so are the slots.
        Assert.DoesNotContain("password=old", written, StringComparison.Ordinal);
        Assert.Contains("maxPlayers=10", written, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--rcon-ip")]
    [InlineData("--rcon-password")]
    [InlineData("--rcon-port")]
    [InlineData("--rcon-ip=0.0.0.0")]
    public void ExtraArgumentsCannotMoveItsRcon(string extra)
    {
        var manifest = TestManifests.Load("avorion");
        var binding = new ServerBinding("abcd1234", new Dictionary<string, string?>(),
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)),
            RconPassword: "rcon-secret-1", Directory: "/srv/pulsar/servers/abcd1234");

        // Its RCON is Pulsar's, kept on this machine: an extra switch would open it to the network under another password.
        Assert.NotNull(LaunchPlanRenderer.Check(manifest, ManifestValidator.LinuxX64, binding with { ExtraArguments = [extra, "x"] }));
        Assert.Null(LaunchPlanRenderer.Check(manifest, ManifestValidator.LinuxX64, binding with { ExtraArguments = ["--max-logs", "5"] }));
    }

    [Fact]
    public void ItHasNoAdminSettingThatWouldOutliveIt()
    {
        // --admin stays in the galaxy's admin.xml after the switch goes, so admins are made with the console's player action.
        var manifest = TestManifests.Load("avorion");
        Assert.DoesNotContain(manifest.VariableList, v => v.Key == "admin");
        Assert.NotNull(manifest.Commands!.Players!.AdminAdd);
    }

    [Fact]
    public void ItStopsAndSavesOverRcon()
    {
        var manifest = TestManifests.Load("avorion");

        Assert.All(manifest.Stop!.Steps, s => Assert.IsType<RconCommandStop>(s));
        Assert.Equal(["/save", "/stop"], manifest.Stop.Steps.Cast<RconCommandStop>().Select(s => s.Command));
    }

    [Fact]
    public void TheSchemaTakesTheBundledManifest()
    {
        Assert.True(SchemaTests.Validate(File.ReadAllText(TestManifests.PathOf("avorion"))).IsValid);
    }
}
