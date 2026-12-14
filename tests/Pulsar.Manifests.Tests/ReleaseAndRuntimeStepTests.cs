using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>
/// A game server from a GitHub release, the .NET runtime it runs on in the server's folder, and a log named by a pattern
/// (Pulsar 1.0.12), through Terraria (TShock) and Space Engineers.
/// </summary>
public sealed class ReleaseAndRuntimeStepTests
{
    private static readonly Dictionary<string, PortAssignment> s_ports = new() { ["game"] = new(PortAssignment.AnyAddress, 7777) };

    [Fact]
    public void TerrariaInstallsTShocksReleaseAndItsRuntime()
    {
        var manifest = TestManifests.Load("terraria");
        var release = manifest.Install!.Steps.OfType<GitHubReleaseStep>().Single();
        var runtime = manifest.Install.Steps.OfType<DotnetRuntimeStep>().Single();

        Assert.Equal("Pryaxis/TShock", release.Repo);
        Assert.Equal("pryaxis_tshock", release.RecordKey);
        Assert.Equal("zip", ManifestFeatures.AddonFormat(release.Source));
        Assert.Equal("9.0", runtime.Channel);
        Assert.True(ManifestFeatures.UsesGitHubReleaseInstall(manifest));
        Assert.True(ManifestFeatures.UsesDotnetRuntime(manifest));
        Assert.False(ManifestFeatures.UsesGitHubReleaseInstall(TestManifests.Load("css")));
        Assert.False(ManifestFeatures.UsesDotnetRuntime(TestManifests.Load("css")));
    }

    [Fact]
    public void TheAgentPointsTheGameAtTheRuntimeInItsFolder()
    {
        var plan = Render(TestManifests.Load("terraria"));

        Assert.Equal("D:/servers/abcd1234/dotnet", plan.Environment[LaunchPlan.DotnetRootVariable]);
        Assert.Equal("D:/servers/abcd1234/dotnet", plan.Environment["DOTNET_ROOT_X64"]);
        Assert.DoesNotContain(Render(TestManifests.Load("css")).Environment.Keys, k => k.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AManifestStillCannotNameDotnetVariablesItself()
    {
        var errors = TestManifests.Errors(TestManifests.Change("terraria",
            m => m["runtime"]!["windows-x64"]!["environment"] = new JsonObject { ["DOTNET_ROOT"] = "C:/elsewhere" }));

        Assert.Contains(errors, e => e.Path == "runtime.windows-x64.environment.DOTNET_ROOT");
    }

    [Theory]
    [InlineData("repo", "Pryaxis")]
    [InlineData("repo", "../TShock")]
    [InlineData("asset", "^TShock$")]
    [InlineData("asset", @"^TShock\.rar$")]
    [InlineData("tag", "..")]
    [InlineData("target", ".pulsar/releases")]
    [InlineData("target", "../elsewhere")]
    [InlineData("target", "dotnet")]
    [InlineData("target", "dotnet/shared")]
    public void AReleaseStepIsCheckedAsAnAddonsReleaseIs(string field, string value)
    {
        var errors = TestManifests.Errors(TestManifests.Change("terraria", m => m["install"]!["steps"]![0]![field] = JsonValue.Create(value)));

        Assert.Contains(errors, e => e.Path == $"install.steps[0].{field}");
    }

    [Fact]
    public void ARepositoryIsInstalledByOneStep()
    {
        var errors = TestManifests.Errors(TestManifests.Change("terraria",
            m => m["install"]!["steps"]!.AsArray().Add(JsonNode.Parse("""{ "type": "githubRelease", "repo": "pryaxis/tshock", "asset": "^x\\.zip$" }"""))));

        Assert.Contains(errors, e => e.Path == "install.steps[0].repo");
    }

    [Theory]
    [InlineData("9")]
    [InlineData("9.1")]
    [InlineData("4.0")]
    [InlineData("9.0/../10.0")]
    [InlineData("")]
    public void ARuntimeChannelIsAMajorVersion(string channel)
    {
        var errors = TestManifests.Errors(TestManifests.Change("terraria", m => m["install"]!["steps"]![1]!["channel"] = channel));

        Assert.Contains(errors, e => e.Path == "install.steps[1].channel");
    }

    [Theory]
    [InlineData("8.0")]
    [InlineData("10.0")]
    public void ChannelsOfOtherVersionsAreTaken(string channel)
    {
        var manifest = TestManifests.Parse(TestManifests.Change("terraria", m => m["install"]!["steps"]![1]!["channel"] = channel));

        Assert.Equal(channel, manifest.Install!.Steps.OfType<DotnetRuntimeStep>().Single().Channel);
    }

    [Fact]
    public void OneRuntimeStep()
    {
        var errors = TestManifests.Errors(TestManifests.Change("terraria",
            m => m["install"]!["steps"]!.AsArray().Add(JsonNode.Parse("""{ "type": "dotnetRuntime", "channel": "10.0" }"""))));

        Assert.Contains(errors, e => e.Path == "install.steps[1]");
    }

    [Fact]
    public void MindustryRunsItsJarOnTheJavaRuntimeItsStepInstalls()
    {
        var manifest = TestManifests.Load("mindustry");
        var release = manifest.Install!.Steps.OfType<GitHubReleaseStep>().Single();

        Assert.Equal(21, manifest.Install.Steps.OfType<JavaRuntimeStep>().Single().Major);
        Assert.Equal("server-release.jar", release.SaveAs);
        Assert.True(ManifestFeatures.UsesJavaRuntime(manifest));
        Assert.True(ManifestFeatures.UsesGitHubReleaseFile(manifest));
        Assert.False(ManifestFeatures.UsesJavaRuntime(TestManifests.Load("terraria")));
        Assert.False(ManifestFeatures.UsesGitHubReleaseFile(TestManifests.Load("terraria")));
        Assert.Equal("java/bin/java.exe", manifest.Runtime[ManifestValidator.WindowsX64].Executable);
        Assert.False(manifest.Runtime[ManifestValidator.WindowsX64].AllowExtraArguments); // they would be run as the game's commands
    }

    [Theory]
    [InlineData(7)]
    [InlineData(100)]
    public void AJavaRuntimeIsAMajorVersion(int major)
    {
        var errors = TestManifests.Errors(TestManifests.Change("mindustry", m => m["install"]!["steps"]![0]!["major"] = major));

        Assert.Contains(errors, e => e.Path == "install.steps[0].major");
    }

    [Fact]
    public void OneJavaRuntimeStepAndNeverWithMinecraftsOwn()
    {
        var two = TestManifests.Errors(TestManifests.Change("mindustry",
            m => m["install"]!["steps"]!.AsArray().Add(JsonNode.Parse("""{ "type": "javaRuntime", "major": 17 }"""))));
        var minecraft = TestManifests.Errors(TestManifests.Change("minecraft",
            m => m["install"]!["steps"]!.AsArray().Add(JsonNode.Parse("""{ "type": "javaRuntime", "major": 21 }"""))));

        Assert.Contains(two, e => e.Path == "install.steps[0]");
        Assert.Contains(minecraft, e => e.Message.Contains("Minecraft", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("../server.jar")]
    [InlineData(".pulsar/server.jar")]
    [InlineData("java/bin/java")]
    [InlineData("")]
    public void AReleaseWrittenAsOneFileStaysInTheServersFolder(string saveAs)
    {
        var errors = TestManifests.Errors(TestManifests.Change("mindustry", m => m["install"]!["steps"]![1]!["saveAs"] = saveAs));

        Assert.Contains(errors, e => e.Path.StartsWith("install.steps[1]", StringComparison.Ordinal));
    }

    [Fact]
    public void OnlyAReleaseWrittenAsOneFileNeedsNoArchive()
    {
        var unpacked = TestManifests.Errors(TestManifests.Change("mindustry", m => m["install"]!["steps"]![1]!.AsObject().Remove("saveAs")));
        var kept = TestManifests.Errors(TestManifests.Change("mindustry", m => m["install"]!["steps"]![1]!["keep"] = new JsonArray("server-release.jar")));

        Assert.Contains(unpacked, e => e.Path == "install.steps[1].asset");
        Assert.Contains(kept, e => e.Path == "install.steps[1].saveAs");
    }

    [Fact]
    public void OpenTtdDownloadsItsServerAndGraphicsFromTheGamesSite()
    {
        var manifest = TestManifests.Load("openttd");
        var downloads = manifest.Install!.Steps.OfType<DownloadStep>().ToList();

        Assert.Equal(["openttd", "opengfx"], downloads.Select(d => d.Key));
        Assert.True(ManifestFeatures.UsesDownload(manifest));
        Assert.False(ManifestFeatures.UsesDownload(TestManifests.Load("terraria")));
        Assert.Equal("openttd-15.3-linux-generic-amd64", downloads[0].Within);
        Assert.Equal("baseset", downloads[1].Target);
    }

    [Theory]
    [InlineData("http://cdn.openttd.org/x.tar.xz")]
    [InlineData("https://192.168.1.5/x.tar.xz")]
    [InlineData("https://[::1]/x.tar.xz")]
    [InlineData("https://localhost/x.tar.xz")]
    [InlineData("https://nas.local/x.tar.xz")]
    [InlineData("https://box.home.arpa/x.tar.xz")]
    [InlineData("https://cdn.openttd.org:8443/x.tar.xz")]
    [InlineData("https://user:pw@cdn.openttd.org/x.tar.xz")]
    [InlineData("https://cdn.openttd.org/x.tar.xz?token=1")]
    [InlineData("https://cdn.openttd.org/x.tar.xz#a")]
    [InlineData("https://cdn.openttd.org/")]
    [InlineData("https://cdn.openttd.org/x.rar")]
    [InlineData("ftp://cdn.openttd.org/x.tar.xz")]
    [InlineData("https://127.0.0.1./x.tar.xz")]
    [InlineData("https://cdn.openttd.org./x.tar.xz")]
    [InlineData("https://cdn.0penttd.123/x.tar.xz")]
    [InlineData("https://cdn.οpenttd.org/x.tar.xz")]
    [InlineData("https://cdn\uFF0Fopenttd.org/x.tar.xz")]
    public void ADownloadIsAnHttpsArchiveOnAPublicHost(string url)
    {
        var errors = TestManifests.Errors(TestManifests.Change("openttd", m => m["install"]!["steps"]![0]!["url"] = url));

        Assert.Contains(errors, e => e.Path == "install.steps[0].url");
    }

    [Theory]
    [InlineData("sha256", "abc")]
    [InlineData("key", "Open TTD")]
    [InlineData("within", "../x")]
    [InlineData("target", ".pulsar")]
    public void ADownloadsOtherFieldsAreChecked(string field, string value)
    {
        var errors = TestManifests.Errors(TestManifests.Change("openttd", m => m["install"]!["steps"]![0]![field] = value));

        Assert.Contains(errors, e => e.Path == $"install.steps[0].{field}");
    }

    [Fact]
    public void AKeyIsOneDownloadsAndATarXzIsLinuxsOnly()
    {
        var twice = TestManifests.Errors(TestManifests.Change("openttd", m => m["install"]!["steps"]![1]!["key"] = "openttd"));
        var windows = TestManifests.Errors(TestManifests.Change("openttd", m => m["platforms"] = new JsonArray("windows-x64", "linux-x64")));
        var saved = TestManifests.Errors(TestManifests.Change("openttd", m =>
        {
            m["install"]!["steps"]![1]!["saveAs"] = "PULSAR~1/x.zip";
            m["install"]!["steps"]![1]!.AsObject().Remove("target");
        }));

        Assert.Contains(twice, e => e.Path == "install.steps[1].key");
        Assert.Contains(windows, e => e.Path == "install.steps[0].url");
        Assert.Contains(saved, e => e.Path == "install.steps[1].saveAs");
    }

    [Fact]
    public void MindustrysTextSettingsArePlainAsciiWithoutCommas()
    {
        // A Windows program that narrows its command line to the ANSI code page turns a fullwidth comma into ',' (best fit).
        var name = TestManifests.Load("mindustry").VariableList.Single(v => v.Key == "name");
        var pattern = new System.Text.RegularExpressions.Regex(name.Pattern!);

        Assert.Matches(pattern, "Mi Server #1 (Pulsar)");
        Assert.DoesNotMatch(pattern, "a,config desc x");
        Assert.DoesNotMatch(pattern, "a\uFF0Cconfig desc x");
        Assert.DoesNotMatch(pattern, "a\"b");
        Assert.DoesNotMatch(pattern, "ñandú");
    }

    [Fact]
    public void SpaceEngineersFollowsTheNewestLogItsPatternMatches()
    {
        var manifest = TestManifests.Load("space-engineers");

        Assert.Equal("instance/SpaceEngineersDedicated_*.log", manifest.Runtime[ManifestValidator.WindowsX64].Console.LogFile);
        Assert.True(ManifestValidator.IsLogFilePattern("instance/SpaceEngineersDedicated_*.log"));
        Assert.False(ManifestValidator.IsLogFilePattern("KFGame/Logs/Launch.log"));
        Assert.True(ManifestFeatures.UsesLogFileConsole(manifest));
    }

    [Theory]
    [InlineData("instance/*/server.log")]
    [InlineData("instance/a*b*.log")]
    [InlineData("../logs/*.log")]
    [InlineData(".pulsar/*.log")]
    public void ALogPatternHasOneStarInItsFileName(string logFile)
    {
        var errors = TestManifests.Errors(TestManifests.Change("space-engineers", m => m["runtime"]!["windows-x64"]!["console"]!["logFile"] = logFile));

        Assert.Contains(errors, e => e.Path == "runtime.windows-x64.console.logFile");
    }

    [Fact]
    public void ALogPatternGoesOnlyToAgentsThatFollowOne()
    {
        // A pattern in logfile+rcon mode, which agents before 1.0.12 read only by its name.
        var manifest = TestManifests.Load("rust");
        var console = manifest.Runtime[ManifestValidator.WindowsX64].Console;
        Assert.Equal(ManifestConsoleMode.LogfileRcon, console.Mode);
        var patterned = manifest with
        {
            Runtime = new Dictionary<string, RuntimeDefinition>
            {
                [ManifestValidator.WindowsX64] = manifest.Runtime[ManifestValidator.WindowsX64] with { Console = console with { LogFile = "logs/server_*.log" } },
            },
        };

        Assert.False(ManifestFeatures.UsesLogFileConsole(manifest));
        Assert.True(ManifestFeatures.UsesLogFileConsole(patterned));
    }

    private static LaunchPlan Render(GameManifest manifest) =>
        LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64,
            new ServerBinding("abcd1234", new Dictionary<string, string?>(), manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)),
                RconPassword: new string('r', 32), Directory: "D:/servers/abcd1234"));
}
