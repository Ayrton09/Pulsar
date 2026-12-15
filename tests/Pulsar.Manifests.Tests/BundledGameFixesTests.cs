namespace Pulsar.Manifests.Tests;

/// <summary>What the bundled templates fixed after the 2026-11-30 game audit say, as each platform renders it.</summary>
public sealed class BundledGameFixesTests
{
    private static LaunchPlan Render(string game, string platform, Dictionary<string, string?>? values = null)
    {
        var manifest = TestManifests.Load(game);
        var all = manifest.VariableList.Where(v => v.Required && v.Default is null)
            .ToDictionary(v => v.Key, v => (string?)BundledGameSettingsTests.Sample(v), StringComparer.Ordinal);
        foreach (var (key, value) in values ?? [])
        {
            all[key] = value;
        }

        var binding = new ServerBinding("abcd1234", all,
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)), RconPassword: "rcon-secret-1");
        return LaunchPlanRenderer.Render(manifest, platform, binding);
    }

    [Fact]
    public void ConanExilesRunsItsOwnLinuxServerWithItsLinuxSettings()
    {
        var manifest = TestManifests.Load("conan-exiles");
        Assert.False(manifest.RunsWithWine(ManifestValidator.LinuxX64));
        Assert.False(ManifestFeatures.UsesWine(manifest, ManifestValidator.LinuxX64));

        var linux = Render("conan-exiles", ManifestValidator.LinuxX64);
        var windows = Render("conan-exiles", ManifestValidator.WindowsX64);

        Assert.False(linux.Wine);
        Assert.Equal("ConanSandbox/Binaries/Linux/ConanSandboxServer-Linux-Shipping", linux.Executable);
        Assert.Equal(windows.Arguments, linux.Arguments);
        Assert.All(linux.ConfigFiles, f => Assert.StartsWith("ConanSandbox/Saved/Config/LinuxServer/", f.Path, StringComparison.Ordinal));
        Assert.All(windows.ConfigFiles, f => Assert.StartsWith("ConanSandbox/Saved/Config/WindowsServer/", f.Path, StringComparison.Ordinal));
        Assert.Equal(windows.ConfigFiles.Select(f => f.Path.Replace("WindowsServer", "LinuxServer", StringComparison.Ordinal)), linux.ConfigFiles.Select(f => f.Path));
    }

    [Fact]
    public void ConanExilesCopiesTheSettingsItKeptForWineToItsLinuxFolder()
    {
        var steps = TestManifests.Load("conan-exiles").Install!.Steps;
        foreach (var name in (string[])["Engine", "Game", "ServerSettings"])
        {
            var from = $"ConanSandbox/Saved/Config/WindowsServer/{name}.ini";
            var write = steps.OfType<WriteFileIfMissingStep>().Single(s => s.Path == from);
            var copy = steps.OfType<CopyFileIfMissingStep>().Single(s => s.From == from);
            Assert.Equal($"ConanSandbox/Saved/Config/LinuxServer/{name}.ini", copy.To);
            Assert.True(steps.ToList().IndexOf(write) < steps.ToList().IndexOf(copy), "the file the copy reads is made first");
        }
    }

    [Fact]
    public void ConanExilesDeclaresItsServerListPingNextToTheGamePort()
    {
        var pinger = TestManifests.Load("conan-exiles").PortList.Single(p => p.Name == "pinger");

        Assert.Equal(new PortFollow("game", 1), pinger.Follows);
        Assert.Equal([PortProtocol.Udp], pinger.Protocols);
        Assert.Equal(7778, pinger.Default);
    }

    [Theory]
    [InlineData(ManifestValidator.WindowsX64)]
    [InlineData(ManifestValidator.LinuxX64)]
    public void BedrockTakesItsGameTrafficOnTheGamePortsNumber(string platform)
    {
        var manifest = TestManifests.Load("minecraft-bedrock");
        var game = manifest.PortList.Single(p => p.Name == "game");
        Assert.Equal([PortProtocol.Tcp, PortProtocol.Udp], game.Protocols);
        Assert.DoesNotContain(manifest.VariableList, v => v.Key == "udpPorts");

        var properties = Render("minecraft-bedrock", platform).ConfigFiles.Single(f => f.Path == "server.properties");

        Assert.Equal("19132", properties.Entries.Single(e => e.Key == "server-udp-ports").Value);
        Assert.Equal("19132", properties.Entries.Single(e => e.Key == "server-port").Value);
    }

    [Fact]
    public void BedrocksBackupWaitsForTheSaveAndResumesIt()
    {
        var save = TestManifests.Load("minecraft-bedrock").Backup!.Save!;

        // Checked on server 1.26.70.3: save hold answers "Saving...", and only save query says the files are ready.
        Assert.Equal(["save hold"], save.Commands);
        Assert.Equal("save query", save.Poll);
        Assert.Matches(save.Confirmation!, "[2026-12-11 17:37:19:548 INFO] Data saved. Files are now ready to be copied.");
        Assert.DoesNotMatch(save.Confirmation!, "[2026-12-11 17:37:18:663 INFO] Saving...");
        Assert.Equal(["save resume"], save.Resume);
    }

    [Theory]
    [InlineData(ManifestValidator.WindowsX64)]
    [InlineData(ManifestValidator.LinuxX64)]
    public void TeamFortress2PassesItsTokenOnlyWhenOneIsSetAndHidesIt(string platform)
    {
        const string token = "0123456789ABCDEF0123456789ABCDEF";
        var manifest = TestManifests.Load("tf2");
        Assert.True(manifest.VariableList.Single(v => v.Key == "gslt").Secret);
        Assert.Contains("sv_setsteamaccount", manifest.Runtime[platform].Console.SensitiveCommandPrefixes!);

        var without = Render("tf2", platform);
        var with = Render("tf2", platform, new() { ["gslt"] = token });

        Assert.DoesNotContain("+sv_setsteamaccount", without.Arguments);
        var at = with.Arguments.ToList().IndexOf("+sv_setsteamaccount");
        Assert.True(at >= 0);
        Assert.Equal(token, with.Arguments[at + 1]);
    }

    [Theory]
    [InlineData(ManifestValidator.WindowsX64)]
    [InlineData(ManifestValidator.LinuxX64)]
    public void TerrariaListensOnItsGamePortsAddress(string platform)
    {
        var manifest = TestManifests.Load("terraria");
        var values = manifest.VariableList.Where(v => v.Required && v.Default is null)
            .ToDictionary(v => v.Key, v => (string?)BundledGameSettingsTests.Sample(v), StringComparer.Ordinal);
        var binding = new ServerBinding("abcd1234", values,
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment("192.168.0.20", p.Default)), RconPassword: "rcon-secret-1",
            Directory: platform == ManifestValidator.LinuxX64 ? "/srv/abcd1234" : @"C:\Servers\abcd1234");

        var arguments = LaunchPlanRenderer.Render(manifest, platform, binding).Arguments.ToList();

        Assert.Equal("192.168.0.20", arguments[arguments.IndexOf("-ip") + 1]);
        Assert.Equal("7777", arguments[arguments.IndexOf("-port") + 1]);
    }

    [Theory]
    [InlineData("7dtd", "UserData/Saves/serveradmin.xml")]
    [InlineData("rust", "ownerid")]
    [InlineData("squad", "SquadGame/ServerConfig/Admins.cfg")]
    [InlineData("scpsl", "config/config/config_remoteadmin.txt")]
    [InlineData("valheim", "saves/adminlist.txt")]
    [InlineData("vrising", "save-data/Settings/adminlist.txt")]
    [InlineData("sotf", "userdata/ownerswhitelist.txt")]
    [InlineData("dst", "save/Cluster_1/adminlist.txt")]
    [InlineData("space-engineers", "instance/SpaceEngineers-Dedicated.cfg")]
    [InlineData("terraria", "/setup")]
    [InlineData("ark-sa", "RCON password")]
    public void TheTemplateSaysHowToBecomeAnAdmin(string game, string where)
    {
        Assert.Contains(where, TestManifests.Load(game).Description, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ManifestValidator.WindowsX64, "Pal/Saved/Config/WindowsServer/PalWorldSettings.ini")]
    [InlineData(ManifestValidator.LinuxX64, "Pal/Saved/Config/LinuxServer/PalWorldSettings.ini")]
    public void PalworldWritesItsNewSettingsIntoOptionSettings(string platform, string path)
    {
        var plan = Render("palworld", platform, new()
        {
            ["joinLeaveMessages"] = "True",
            ["chatLimit"] = "20",
            ["sleepAfterLogout"] = "False",
            ["buildAreaLimit"] = "True",
            ["chooseStart"] = "True",
            ["resourceRespawn"] = "0.5",
            ["playerRegen"] = "2",
            ["palRegen"] = "1.5",
            ["resetInactiveGuilds"] = "True",
            ["inactiveGuildHours"] = "72",
        });
        var existing = "[/Script/Pal.PalGameWorldSettings]\nOptionSettings=(Difficulty=None,ChatPostLimitPerMinute=10,ServerName=\"Mine\")\n";

        var written = ConfigFileWriter.Apply(plan.ConfigFiles.Single(f => f.Path == path), existing);

        foreach (var member in (string[])["bIsShowJoinLeftMessage=True", "ChatPostLimitPerMinute=20", "bExistPlayerAfterLogout=False",
            "bBuildAreaLimit=True", "bIsStartLocationSelectByMap=True", "CollectionObjectRespawnSpeedRate=0.5", "PlayerAutoHPRegeneRate=2",
            "PalAutoHPRegeneRate=1.5", "bAutoResetGuildNoOnlinePlayers=True", "AutoResetGuildTimeNoOnlinePlayers=72", "Difficulty=None"])
        {
            Assert.Contains(member, written, StringComparison.Ordinal);
        }

        Assert.Single(written.Split('\n'), l => l.StartsWith("OptionSettings=(", StringComparison.Ordinal));

        // Left unset, the file's own values stay.
        var unset = ConfigFileWriter.Apply(Render("palworld", platform).ConfigFiles.Single(f => f.Path == path), existing);
        Assert.Contains("ChatPostLimitPerMinute=10", unset, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ManifestValidator.WindowsX64)]
    [InlineData(ManifestValidator.LinuxX64)]
    public void KillingFloor2StartsOnACustomMapWhenOneIsSet(string platform)
    {
        Assert.StartsWith("KF-BurningParis?Game=", Render("kf2", platform).Arguments[0], StringComparison.Ordinal);
        Assert.StartsWith("KF-MyMap?Game=", Render("kf2", platform, new() { ["customMap"] = "KF-MyMap" }).Arguments[0], StringComparison.Ordinal);
        // A map name cannot add options of its own to the URL.
        Assert.NotNull(VariableValues.Check(TestManifests.Load("kf2").VariableList.Single(v => v.Key == "customMap"), "KF-MyMap?Game=x"));
    }

    [Theory]
    [InlineData("tf2", "tf")]
    [InlineData("css", "cstrike")]
    [InlineData("l4d2", "left4dead2")]
    [InlineData("hl2dm", "hl2mp")]
    [InlineData("pvkii", "pvkii")]
    public void SourceGamesOfferMetamodAndSourceModStableOrDevelopment(string game, string folder)
    {
        var manifest = TestManifests.Load(game);
        var addons = manifest.AddonList.ToDictionary(a => a.Key);

        Assert.Equal(["metamod", "metamod-dev", "sourcemod", "sourcemod-dev"], addons.Keys.Order(StringComparer.Ordinal));
        Assert.All(addons.Values, a => Assert.Equal(folder, a.Target));
        Assert.All(addons.Values, a => Assert.NotNull(((GitHubReleaseSource)a.Source).LinuxAsset));
        // Stable: GitHub's latest release; development: the newest build of its line.
        Assert.False(((GitHubReleaseSource)addons["metamod"].Source).Prerelease);
        Assert.True(((GitHubReleaseSource)addons["metamod-dev"].Source).Prerelease);
        Assert.Contains("2\\.0\\.0", ((GitHubReleaseSource)addons["metamod-dev"].Source).Asset, StringComparison.Ordinal);
        Assert.Contains("1\\.13\\.0", ((GitHubReleaseSource)addons["sourcemod-dev"].Source).Asset, StringComparison.Ordinal);
        Assert.Equal(["metamod-dev"], addons["metamod"].ConflictsList);
        Assert.Equal(["sourcemod-dev"], addons["sourcemod"].ConflictsList);
        // SourceMod does not load on Metamod:Source 2.0: both builds need the stable one.
        Assert.Equal(["metamod"], addons["sourcemod"].RequiresList);
        Assert.Equal(["metamod"], addons["sourcemod-dev"].RequiresList);
        Assert.Contains("addons/sourcemod/configs/admins_simple.ini", addons["sourcemod"].KeepList);
        Assert.Equal(addons["sourcemod"].KeepList, addons["sourcemod-dev"].KeepList);
        Assert.True(ManifestFeatures.UsesAddonKeep(manifest));
    }

    /// <summary>1.2.0: Factorio's save is confirmed by the game's own log line, never by a player writing it in the chat.</summary>
    [Fact]
    public void FactoriosSaveIsConfirmedByTheGameNotByAChatLine()
    {
        var pattern = new System.Text.RegularExpressions.Regex(TestManifests.Load("factorio").Backup!.Save!.Confirmation!,
            System.Text.RegularExpressions.RegexOptions.NonBacktracking | System.Text.RegularExpressions.RegexOptions.Multiline);

        Assert.Matches(pattern, "  10.065 Info AppManagerStates.cpp:2131: Saving finished");
        Assert.Matches(pattern, "1234.500 Info AppManagerStates.cpp:2131: Saving finished\r");
        Assert.DoesNotMatch(pattern, "2026-12-11 21:10:02 [CHAT] someone: Saving finished");
        Assert.DoesNotMatch(pattern, "2026-12-11 21:10:02 [CHAT] someone: 10.065 Info AppManagerStates.cpp:1: Saving finished");
    }

    /// <summary>
    /// 1.2.0: the validator reads Satisfactory's stop as the agent does: a shutdown the game would not take (two words for
    /// a save) is refused; spaces and case are as the game's client reads them.
    /// </summary>
    [Theory]
    [InlineData("shutdown pulsar", true)]
    [InlineData(" shutdown pulsar", true)]
    [InlineData("SHUTDOWN pulsar ", true)]
    [InlineData("shutdown", true)]
    [InlineData("shutdown my world", false)]
    [InlineData("shutdown pul$ar", false)]
    [InlineData("shutdown\u00a0pulsar", false)] // no-break space
    [InlineData("shutdown\u3000pulsar", false)] // ideographic space
    [InlineData("shutdown\u2003my world", false)] // em space
    public void SatisfactorysStopShutdownIsOneTheGameTakes(string command, bool valid)
    {
        var manifest = TestManifests.Change("satisfactory", m => m["stop"]!["steps"]![0]!["command"] = command);
        Assert.Equal(valid, !TestManifests.Errors(manifest).Any(e => e.Path.StartsWith("stop.steps", StringComparison.Ordinal)));
        Assert.True(SatisfactoryShutdown.IsShutdown(command, out var parsed, out var save));
        Assert.Equal(valid, parsed);
        Assert.Equal(valid && command.Trim().Contains(' ', StringComparison.Ordinal) ? "pulsar" : null, save);
    }

    /// <summary>
    /// 1.2.0: Satisfactory's API is claimed with the RCON password by the agent, so the game is not given it; players'
    /// games reach the same API over TCP, so its port must declare TCP.
    /// </summary>
    [Fact]
    public void SatisfactorysApiNeedsNoPasswordForTheGameButATcpPort()
    {
        Assert.Empty(TestManifests.ErrorsOrNone(System.IO.File.ReadAllText(TestManifests.PathOf("satisfactory"))));
        // The template also claims it at the start (-AutoClaimServer), which the protocol does not need.
        var unclaimed = TestManifests.ChangeWithLinux("satisfactory", m =>
        {
            ((System.Text.Json.Nodes.JsonArray)m["runtime"]!["windows-x64"]!["arguments"]!).RemoveAt(4);
            ((System.Text.Json.Nodes.JsonArray)m["runtime"]!["linux-x64"]!["arguments"]!).RemoveAt(4);
        });
        Assert.DoesNotContain("{{rcon.password}}", unclaimed, StringComparison.Ordinal);
        Assert.Empty(TestManifests.ErrorsOrNone(unclaimed));

        var udpOnly = TestManifests.Change("satisfactory", m => m["ports"]![0]!["protocols"] = new System.Text.Json.Nodes.JsonArray("udp"));
        Assert.Contains(TestManifests.Errors(udpOnly), e => e.Path.EndsWith("console.rcon.port", StringComparison.Ordinal));

        // Another protocol still needs the password given to the game.
        var source = TestManifests.Change("satisfactory", m =>
        {
            ((System.Text.Json.Nodes.JsonArray)m["runtime"]!["windows-x64"]!["arguments"]!).RemoveAt(4);
            m["runtime"]!["windows-x64"]!["console"]!["rcon"]!["protocol"] = "source";
        });
        Assert.Contains(TestManifests.Errors(source), e => e.Path == "runtime");
    }
}
