using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Servers;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Tests;

/// <summary>Addons from GitHub releases against a fake GitHub: its API, its redirect to the asset host and the asset.</summary>
public sealed class AddonInstallerTests : IDisposable
{
    private const string Latest = "https://api.github.com/repos/OxideMod/Oxide.Rust/releases/latest";
    private const string Download = "https://github.com/OxideMod/Oxide.Rust/releases/download/2.0.7801/Oxide.Rust.zip";
    private const string AssetHost = "https://release-assets.githubusercontent.com/oxide.zip";

    private static readonly AddonDefinition s_oxide = new("oxide", "Oxide", "MIT", "https://umod.org/",
        new GitHubReleaseSource("OxideMod/Oxide.Rust", "^Oxide\\.Rust\\.zip$"), ReinstallAfterUpdate: true);

    private static readonly AddonDefinition s_metamod = new("metamod", "Metamod:Source", "zlib", "https://www.metamodsource.net/",
        new GitHubReleaseSource("alliedmodders/metamod-source", "^mmsource-2\\.0\\.0-git[0-9]+-windows\\.zip$", Prerelease: true),
        Target: "game/csgo", LineEdits: [new LineEdit("game/csgo/gameinfo.gi", "Game\tcsgo/addons/metamod", After: "Game_LowViolence csgo_lv")]);

    private readonly string _root = Directory.CreateTempSubdirectory("pulsar-addons-").FullName;
    private readonly FakeHttp _http = new();
    private readonly List<string> _stages = [];

    public AddonInstallerTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "RustDedicated_Data", "Managed"));
        File.WriteAllText(Path.Combine(_root, "RustDedicated_Data", "Managed", "Assembly-CSharp.dll"), "the game's");
        Release("2.0.7801", Zip(("RustDedicated_Data/Managed/Assembly-CSharp.dll", "patched by oxide"), ("RustDedicated_Data/Managed/Oxide.Core.dll", "oxide core"),
            ("oxide/config.json", "{}")));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task AnAddonIsUnpackedAndItsFilesAreTold()
    {
        var record = await InstallAsync(s_oxide);

        Assert.Equal("2.0.7801", record.Release);
        Assert.Equal("patched by oxide", File.ReadAllText(Path.Combine(_root, "RustDedicated_Data", "Managed", "Assembly-CSharp.dll")));
        Assert.Equal(["RustDedicated_Data/Managed/Oxide.Core.dll", "oxide/config.json"], record.Added);
        Assert.Equal(["RustDedicated_Data/Managed/Assembly-CSharp.dll"], record.Replaced); // the game's own file
        Assert.Contains(AssetHost, _http.Requested); // followed github.com's redirect to its asset host
        Assert.Contains("downloading", _stages);
        var stored = new AddonInstaller(new DirectServerFiles(), _http).Read(_root, "oxide")!;
        Assert.Equal((record.Release, record.Sha256), (stored.Release, stored.Sha256));
        Assert.Equal(record.Added, stored.Added);
        Assert.Equal(record.Replaced, stored.Replaced);
    }

    [Fact]
    public async Task TheSameReleaseIsNotDownloadedAgainUnlessForcedAndANewOneDropsTheOldFiles()
    {
        await InstallAsync(s_oxide);
        _http.Requested.Clear();

        await InstallAsync(s_oxide);
        Assert.DoesNotContain(Download, _http.Requested);

        // A game update put the game's file back: forced, the addon goes in again and still knows the file is the game's.
        File.WriteAllText(Path.Combine(_root, "RustDedicated_Data", "Managed", "Assembly-CSharp.dll"), "the game's, updated");
        var forced = await InstallAsync(s_oxide, force: true);
        Assert.Equal(["RustDedicated_Data/Managed/Assembly-CSharp.dll"], forced.Replaced);

        Release("2.0.7900", Zip(("RustDedicated_Data/Managed/Assembly-CSharp.dll", "patched again"), ("RustDedicated_Data/Managed/Oxide.Core.dll", "core 2")));
        var next = await InstallAsync(s_oxide);
        Assert.Equal("2.0.7900", next.Release);
        Assert.False(File.Exists(Path.Combine(_root, "oxide", "config.json"))); // not in the new release
    }

    [Fact]
    public async Task KeptFilesAreWrittenOnceAndStayWhenTheAddonIsUpdatedOrRemoved()
    {
        // SourceMod's admins (1.1.0): an update must not put the release's own file back, nor a removal take the admins away.
        var kept = s_oxide with { Keep = ["oxide/config.json"] };
        await InstallAsync(kept);
        var config = Path.Combine(_root, "oxide", "config.json");
        Assert.Equal("{}", File.ReadAllText(config));

        File.WriteAllText(config, """{ "admins": ["me"] }""");
        await InstallAsync(kept, force: true);
        Assert.Equal("""{ "admins": ["me"] }""", File.ReadAllText(config));

        new AddonInstaller(new DirectServerFiles(), _http).Remove(_root, kept);
        Assert.False(File.Exists(Path.Combine(_root, "RustDedicated_Data", "Managed", "Oxide.Core.dll")));
        Assert.Equal("""{ "admins": ["me"] }""", File.ReadAllText(config));

        // Installed again (or its other build): the kept file it finds is its own, not a game file a removal would restore.
        var again = await InstallAsync(kept);
        Assert.Contains("oxide/config.json", again.Added);
        Assert.DoesNotContain("oxide/config.json", again.Replaced);
        Assert.Equal("""{ "admins": ["me"] }""", File.ReadAllText(config));
        Assert.DoesNotContain("oxide/config.json", new AddonInstaller(new DirectServerFiles(), _http).Remove(_root, kept));
    }

    [Fact]
    public async Task RemovingAnAddonDeletesWhatItAddedAndReturnsWhatItReplaced()
    {
        await InstallAsync(s_oxide);

        var replaced = new AddonInstaller(new DirectServerFiles(), _http).Remove(_root, s_oxide);

        Assert.Equal(["RustDedicated_Data/Managed/Assembly-CSharp.dll"], replaced);
        Assert.False(File.Exists(Path.Combine(_root, "RustDedicated_Data", "Managed", "Oxide.Core.dll")));
        Assert.False(Directory.Exists(Path.Combine(_root, "oxide"))); // emptied, so gone too
        Assert.True(Directory.Exists(Path.Combine(_root, "RustDedicated_Data", "Managed"))); // still holds the game's files
        Assert.True(File.Exists(Path.Combine(_root, "RustDedicated_Data", "Managed", "Assembly-CSharp.dll")));
        Assert.Null(new AddonInstaller(new DirectServerFiles(), _http).Read(_root, "oxide"));
    }

    [Fact]
    public async Task ARecordTheServerChangedCannotMakeRemovingTouchPulsarsOwnFiles()
    {
        // The server's account can write .pulsar/addons: its record may name SteamCMD or another addon's record.
        await InstallAsync(s_oxide);
        var recordFile = Path.Combine(_root, ".pulsar", "addons", "oxide.json");
        var record = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(recordFile))!;
        var added = record["added"]!.AsArray();
        added.Add(".pulsar/steamcmd/steamcmd.exe");
        added.Add(".PULSAR/addons/metamod.json");
        File.WriteAllText(recordFile, record.ToJsonString());
        Directory.CreateDirectory(Path.Combine(_root, ".pulsar", "steamcmd"));
        File.WriteAllText(Path.Combine(_root, ".pulsar", "steamcmd", "steamcmd.exe"), "valve's");
        File.WriteAllText(Path.Combine(_root, ".pulsar", "addons", "metamod.json"), "{}");

        var installer = new AddonInstaller(new DirectServerFiles(), _http);
        Assert.DoesNotContain(installer.Read(_root, "oxide")!.Added, p => p.StartsWith(".pulsar", StringComparison.OrdinalIgnoreCase));
        installer.Remove(_root, s_oxide);

        Assert.True(File.Exists(Path.Combine(_root, ".pulsar", "steamcmd", "steamcmd.exe")));
        Assert.True(File.Exists(Path.Combine(_root, ".pulsar", "addons", "metamod.json")));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "key": "oxide" }""")]
    [InlineData("""{ "key": "oxide", "added": null, "replaced": null }""")]
    public async Task ARecordWithoutItsListsIsReadAsEmptyAndOneWithoutItsKeyAsNoRecord(string json)
    {
        // The server's account can write .pulsar/addons: a record may lack anything.
        await InstallAsync(s_oxide);
        File.WriteAllText(Path.Combine(_root, ".pulsar", "addons", "oxide.json"), json);
        var installer = new AddonInstaller(new DirectServerFiles(), _http);

        var record = installer.Read(_root, "oxide");

        if (json == "{}")
        {
            Assert.Null(record);
        }
        else
        {
            Assert.NotNull(record);
            Assert.Empty(record.Added);
            Assert.Empty(record.Replaced);
        }

        Assert.Empty(installer.Remove(_root, s_oxide));
    }

    [Fact]
    public async Task RemovingAnAddonWhoseEditedFileIsNotUtf8FailsAndChangesNothing()
    {
        var zip = Zip(("addons/metamod/bin/win64/server.dll", "mm"));
        _http.Routes["https://api.github.com/repos/alliedmodders/metamod-source/releases?per_page=10"] = () => Json(new object[]
        {
            new
            {
                tag_name = "2.0.0.1473", draft = false,
                assets = new[] { new { name = "mmsource-2.0.0-git1473-windows.zip", browser_download_url = "https://github.com/x/mm.zip", digest = "sha256:" + Sha256(zip) } },
            },
        });
        _http.Routes["https://github.com/x/mm.zip"] = () => Ok(zip);
        Directory.CreateDirectory(Path.Combine(_root, "game", "csgo"));
        await InstallAsync(s_metamod);
        // Saved by hand as Windows-1252 ("é" is 0xE9), after the start added the addon's line.
        var gameinfo = Path.Combine(_root, "game", "csgo", "gameinfo.gi");
        byte[] ansi = [.. Encoding.ASCII.GetBytes("// caf"), 0xE9, .. Encoding.ASCII.GetBytes("\n\t\t\tGame_LowViolence\tcsgo_lv\n\t\t\tGame\tcsgo/addons/metamod\n")];
        File.WriteAllBytes(gameinfo, ansi);

        var failed = Assert.Throws<GameProcessException>(() => new AddonInstaller(new DirectServerFiles(), _http).Remove(_root, s_metamod));

        Assert.Equal("config.invalid", failed.Code);
        Assert.Equal(ansi, File.ReadAllBytes(gameinfo));
        Assert.True(File.Exists(Path.Combine(_root, "game", "csgo", "addons", "metamod", "bin", "win64", "server.dll")));
        Assert.NotNull(new AddonInstaller(new DirectServerFiles(), _http).Read(_root, "metamod"));
    }

    [Fact]
    public async Task AGameFileAnOlderReleaseReplacedStaysReplacedWhenANewerOneNoLongerShipsIt()
    {
        await InstallAsync(s_oxide);

        // The game's file still holds the older release's copy: only a validating update brings the game's back.
        Release("2.0.7900", Zip(("RustDedicated_Data/Managed/Oxide.Core.dll", "core 2")));
        var next = await InstallAsync(s_oxide);
        Assert.Equal(["RustDedicated_Data/Managed/Assembly-CSharp.dll"], next.Replaced);
        Assert.Equal(["RustDedicated_Data/Managed/Oxide.Core.dll"], next.Added);

        Assert.Equal(["RustDedicated_Data/Managed/Assembly-CSharp.dll"], new AddonInstaller(new DirectServerFiles(), _http).Remove(_root, s_oxide));
        Assert.True(File.Exists(Path.Combine(_root, "RustDedicated_Data", "Managed", "Assembly-CSharp.dll"))); // the game's, never deleted
    }

    [Fact]
    public async Task AFirstInstallThatFailsMidwayStillKnowsTheFilesItAdded()
    {
        // The last entry cannot be written the first time (a locked file, a full disk): two files are already in place.
        var files = new FailingServerFiles("oxide/config.json");
        var installer = new AddonInstaller(files, _http);
        var failed = await Assert.ThrowsAsync<GameProcessException>(() => installer.InstallAsync(_root, s_oxide, force: false, (_, _) => Task.CompletedTask,
            TestContext.Current.CancellationToken));
        Assert.Equal("addon.download_failed", failed.Code);
        Assert.True(File.Exists(Path.Combine(_root, "RustDedicated_Data", "Managed", "Oxide.Core.dll")));

        var record = await installer.InstallAsync(_root, s_oxide, force: false, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        Assert.Equal(["RustDedicated_Data/Managed/Oxide.Core.dll", "oxide/config.json"], record.Added);
        Assert.Equal(["RustDedicated_Data/Managed/Assembly-CSharp.dll"], record.Replaced);

        Assert.Equal(["RustDedicated_Data/Managed/Assembly-CSharp.dll"], installer.Remove(_root, s_oxide));
        Assert.False(File.Exists(Path.Combine(_root, "RustDedicated_Data", "Managed", "Oxide.Core.dll")));
        Assert.False(Directory.Exists(Path.Combine(_root, "oxide")));
    }

    [Fact]
    public async Task APreReleaseSourceSkipsANewerReleaseOfAnotherLineWithoutItsAsset()
    {
        // Metamod:Source publishes its stable 1.12 between the 2.0 builds Counter-Strike 2 needs.
        var zip = Zip(("addons/metamod/bin/win64/server.dll", "mm"));
        _http.Routes["https://api.github.com/repos/alliedmodders/metamod-source/releases?per_page=10"] = () => Json(new object[]
        {
            new
            {
                tag_name = "1.12.0.1229", draft = false,
                assets = new[] { new { name = "mmsource-1.12.0-git1229-windows.zip", browser_download_url = "https://github.com/x/old.zip", digest = "sha256:" + new string('0', 64) } },
            },
            new
            {
                tag_name = "2.0.0.1483", draft = false,
                assets = new[] { new { name = "mmsource-2.0.0-git1483-windows.zip", browser_download_url = "https://github.com/x/mm.zip", digest = "sha256:" + Sha256(zip) } },
            },
        });
        _http.Routes["https://github.com/x/mm.zip"] = () => Ok(zip);
        Directory.CreateDirectory(Path.Combine(_root, "game", "csgo"));

        var record = await InstallAsync(s_metamod);

        Assert.Equal("2.0.0.1483", record.Release);
        Assert.Equal("mm", File.ReadAllText(Path.Combine(_root, "game", "csgo", "addons", "metamod", "bin", "win64", "server.dll")));
    }

    [Fact]
    public async Task APreReleaseSourceTakesTheNewestReleaseIntoItsFolderAndItsLineGoesAwayWithIt()
    {
        var zip = Zip(("addons/metamod/bin/win64/server.dll", "mm"), ("addons/metamod.vdf", "\"Plugin\" {}"));
        _http.Routes["https://api.github.com/repos/alliedmodders/metamod-source/releases?per_page=10"] = () => Json(new object[]
        {
            new { tag_name = "draft", draft = true, assets = Array.Empty<object>() },
            new
            {
                tag_name = "2.0.0.1473", draft = false,
                assets = new[]
                {
                    new { name = "mmsource-2.0.0-git1473-linux.tar.gz", browser_download_url = "https://github.com/x/linux.tar.gz", digest = "sha256:" + new string('0', 64) },
                    new { name = "mmsource-2.0.0-git1473-windows.zip", browser_download_url = "https://github.com/x/mm.zip", digest = "sha256:" + Sha256(zip) },
                },
            },
        });
        _http.Routes["https://github.com/x/mm.zip"] = () => Ok(zip);
        Directory.CreateDirectory(Path.Combine(_root, "game", "csgo"));
        File.WriteAllText(Path.Combine(_root, "game", "csgo", "gameinfo.gi"), "\t\t\tGame_LowViolence\tcsgo_lv // Perfect World content override\n\t\t\tGame\tcsgo\n");

        var record = await InstallAsync(s_metamod);
        Assert.Equal("2.0.0.1473", record.Release);
        Assert.Equal("mm", File.ReadAllText(Path.Combine(_root, "game", "csgo", "addons", "metamod", "bin", "win64", "server.dll")));

        // The start adds the line (ServerSupervisor); removing the addon takes it out.
        var gameinfo = Path.Combine(_root, "game", "csgo", "gameinfo.gi");
        File.WriteAllText(gameinfo, LineEditor.Apply(File.ReadAllText(gameinfo), s_metamod.LineEditList[0]));
        Assert.Contains("\t\t\tGame\tcsgo/addons/metamod\n", File.ReadAllText(gameinfo), StringComparison.Ordinal);
        new AddonInstaller(new DirectServerFiles(), _http).Remove(_root, s_metamod);
        Assert.False(Directory.Exists(Path.Combine(_root, "game", "csgo", "addons")));
        Assert.True(Directory.Exists(Path.Combine(_root, "game", "csgo"))); // its target folder stays
        Assert.Equal("\t\t\tGame_LowViolence\tcsgo_lv // Perfect World content override\n\t\t\tGame\tcsgo\n", File.ReadAllText(gameinfo));
    }

    [Fact]
    public async Task AnAssetWithoutAChecksumOrNotMatchingItIsRefused()
    {
        Release("2.0.7801", Zip(("a.dll", "a")), digest: null);
        Assert.Equal("addon.no_checksum", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(s_oxide))).Code);

        Release("2.0.7801", Zip(("a.dll", "a")), digest: "sha256:" + new string('a', 64));
        Assert.Equal("addon.checksum_mismatch", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(s_oxide))).Code);
        Assert.False(File.Exists(Path.Combine(_root, "a.dll")));
    }

    [Fact]
    public async Task OnlyGitHubsHostsOverHttpsAreFollowed()
    {
        _http.Routes[Download] = () => Redirect("https://evil.example/oxide.zip");

        Assert.Equal("addon.untrusted_host", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(s_oxide))).Code);
    }

    [Theory]
    [InlineData("../outside.dll")]
    [InlineData(".pulsar/addons/oxide.json")]
    [InlineData("PULSAR~1/addons/metamod.json")] // .pulsar's 8.3 short name, on volumes that keep them
    [InlineData("C:/Windows/evil.dll")]
    public async Task AnArchiveCannotWriteOutsideItsPlace(string entry)
    {
        Release("2.0.7801", Zip((entry, "x")));

        Assert.Equal("addon.bad_archive", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(s_oxide))).Code);
    }

    [Theory]
    [InlineData("COVERA~1/Server.ini")] // another folder's short name, around the kept file
    [InlineData("CoverAO-win-x64/SERVER~1.INI")]
    public async Task WhereFilesAreKeptNoEntryIsNamedLikeAShortName(string entry)
    {
        var step = new GitHubReleaseStep("OxideMod/Oxide.Rust", @"^Oxide\.Rust\.zip$", Keep: ["CoverAO-win-x64/Server.ini"]);
        var steps = new InstallSteps(new InstallOptions { HttpHandler = _http }, new DirectServerFiles());
        Release("v1.0.6", Zip(("CoverAO-win-x64/CoverAO.Server.exe", "1.0.6"), (entry, "x")));

        var failure = await Assert.ThrowsAsync<GameProcessException>(() =>
            steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));

        Assert.Equal("addon.bad_archive", failure.Code);
    }

    [Fact]
    public async Task ElsewhereANameWithATildeIsAnOrdinaryFile()
    {
        Release("2.0.7801", Zip(("RustDedicated_Data/Managed/Oxide~1.dll", "x")));

        await InstallAsync(s_oxide);

        Assert.True(File.Exists(Path.Combine(_root, "RustDedicated_Data", "Managed", "Oxide~1.dll")));
    }

    [Theory]
    [InlineData(900L * 1024 * 1024, null)] // AO 2027's server in its 1.2.0: past the downloader's default of 512 MiB
    [InlineData(3L * 1024 * 1024 * 1024, "addon.download_failed")] // past what Pulsar unpacks
    public async Task AReleaseAssetIsDownloadedUpToWhatPulsarUnpacks(long declared, string? code)
    {
        var zip = Zip(("RustDedicated_Data/Managed/Oxide.Core.dll", "core"));
        Release("2.0.7900", zip);
        _http.Routes[AssetHost] = () =>
        {
            var response = Ok(zip);
            response.Content.Headers.ContentLength = declared;
            return response;
        };

        if (code is null)
        {
            Assert.Equal(["RustDedicated_Data/Managed/Oxide.Core.dll"], (await InstallAsync(s_oxide)).Added);
        }
        else
        {
            Assert.Equal(code, (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(s_oxide))).Code);
        }
    }

    [Fact]
    public async Task AHostThatNeverAnswersIsGivenUpOn()
    {
        // The callers' clients have no timeout (a download takes as long as it keeps coming): the answer's headers do.
        using var http = new HttpClient(new SilentHttp()) { Timeout = Timeout.InfiniteTimeSpan };
        var downloader = new VerifiedDownloader(http, new HashSet<string> { "github.com" }, "addon", "addons") { HeadersTimeout = TimeSpan.FromMilliseconds(200) };

        var failed = await Assert.ThrowsAsync<GameProcessException>(() => downloader.SendAsync(new Uri(Download), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Equal("addon.download_failed", failed.Code);
    }

    private sealed class SilentHttp : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Never answered.");
        }
    }

    [Fact]
    public async Task OneAssetMustMatch()
    {
        _http.Routes[Latest] = () => Json(new { tag_name = "x", draft = false, assets = Array.Empty<object>() });

        Assert.Equal("addon.no_asset", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(s_oxide))).Code);
    }

    [Fact]
    public async Task AGameServerFromAReleaseIsInstalledByItsStepAndRecordedApartFromTheAddons()
    {
        var step = new GitHubReleaseStep("OxideMod/Oxide.Rust", @"^Oxide\.Rust\.zip$");
        var steps = new InstallSteps(new InstallOptions { HttpHandler = _http }, new DirectServerFiles());

        var version = await steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        Assert.Equal("2.0.7801", version); // the release's tag, as the game's version
        Assert.Equal("oxide core", File.ReadAllText(Path.Combine(_root, "RustDedicated_Data", "Managed", "Oxide.Core.dll")));
        Assert.True(File.Exists(Path.Combine(_root, ".pulsar", "releases", "oxidemod_oxide.rust.json")));
        Assert.False(Directory.Exists(Path.Combine(_root, ".pulsar", "addons")));
        Assert.True(InstallSteps.IsCheckable(step));
        Assert.Equal("Getting OxideMod/Oxide.Rust's latest release from GitHub, unless it is already installed",
            InstallSteps.Describe(step, new Dictionary<string, string?>()));

        // An update to the same release downloads nothing.
        _http.Requested.Clear();
        await steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(Download, _http.Requested);
    }

    [Fact]
    public async Task AReleaseWrittenAsOneFileIsNotUnpackedAndAnUpdateReplacesIt()
    {
        // Mindustry's server-release.jar (Pulsar 1.2.0): any asset name, written as the step's file.
        var step = new GitHubReleaseStep("OxideMod/Oxide.Rust", @"^Oxide\.Rust\.zip$", SaveAs: "server-release.jar");
        var steps = new InstallSteps(new InstallOptions { HttpHandler = _http }, new DirectServerFiles());
        var jar = Path.Combine(_root, "server-release.jar");
        Release("v160.8", "the jar"u8.ToArray());

        Assert.Equal("v160.8", await steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));
        Assert.Equal("the jar", File.ReadAllText(jar));
        Assert.True(File.Exists(Path.Combine(_root, ".pulsar", "releases", "oxidemod_oxide.rust.json")));

        _http.Requested.Clear();
        await steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(Download, _http.Requested); // the same asset is not downloaded again

        Release("v161", "the new jar"u8.ToArray());
        await steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        Assert.Equal("the new jar", File.ReadAllText(jar));

        // A file whose checksum differs is not written.
        Release("v162", "tampered"u8.ToArray(), digest: "sha256:" + new string('0', 64));
        await Assert.ThrowsAsync<GameProcessException>(() =>
            steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));
        Assert.Equal("the new jar", File.ReadAllText(jar));
    }

    [Fact]
    public async Task AReleaseStepsKeptFilesAreWrittenOnceAndNeverReplacedOrRemoved()
    {
        // AO2027's layout: one folder, with the settings the release ships a default of (Pulsar 1.0.35).
        var step = new GitHubReleaseStep("OxideMod/Oxide.Rust", @"^Oxide\.Rust\.zip$", Keep: ["CoverAO-win-x64/Server.ini"]);
        var steps = new InstallSteps(new InstallOptions { HttpHandler = _http }, new DirectServerFiles());
        var ini = Path.Combine(_root, "CoverAO-win-x64", "Server.ini");
        var program = Path.Combine(_root, "CoverAO-win-x64", "CoverAO.Server.exe");
        Release("v1.0.5", Zip(("CoverAO-win-x64/CoverAO.Server.exe", "1.0.5"), ("CoverAO-win-x64/Server.ini", "[INIT]\r\nStartPort=7666\r\n")));
        await steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        Assert.Equal("[INIT]\r\nStartPort=7666\r\n", File.ReadAllText(ini)); // missing: written

        // The administrator's settings (a game master named) survive a new release with another default...
        File.WriteAllText(ini, "[INIT]\r\nStartPort=7666\r\n[Dioses]\r\nDios1=Rugura\r\n");
        Release("v1.0.6", Zip(("CoverAO-win-x64/CoverAO.Server.exe", "1.0.6"), ("CoverAO-win-x64/Server.ini", "[INIT]\r\nStartPort=7666\r\nNuevo=1\r\n")));
        await steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        Assert.Equal("1.0.6", File.ReadAllText(program));
        Assert.Contains("Dios1=Rugura", File.ReadAllText(ini), StringComparison.Ordinal);

        // ...and one that no longer ships the file.
        Release("v1.0.7", Zip(("CoverAO-win-x64/CoverAO.Server.exe", "1.0.7")));
        await steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        Assert.Equal("1.0.7", File.ReadAllText(program));
        Assert.Contains("Dios1=Rugura", File.ReadAllText(ini), StringComparison.Ordinal);

        // Without keep, the release's own file is put back, as before.
        Release("v1.0.8", Zip(("CoverAO-win-x64/CoverAO.Server.exe", "1.0.8"), ("CoverAO-win-x64/Server.ini", "[INIT]\r\nStartPort=7666\r\n")));
        await steps.RunAsync(step with { Keep = null }, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask,
            TestContext.Current.CancellationToken);
        Assert.DoesNotContain("Dios1", File.ReadAllText(ini), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnceInstalledANewReleaseGoesToTheGamesOwnUpdaterInsteadOfBeingUnpacked()
    {
        // AO 2027's updater (Pulsar 1.0.43): the install unpacks, an update hands the checked zip to the game.
        var updater = new ReleaseUpdater("CoverAO-win-x64/CoverAO.Server.exe", ["actualizar", "--desde", ReleaseUpdater.ReleaseFile]);
        var step = new GitHubReleaseStep("OxideMod/Oxide.Rust", @"^Oxide\.Rust\.zip$", Keep: ["CoverAO-win-x64/Server.ini"], Updater: updater);
        var processes = new FakeProcessManager();
        string? handed = null;
        processes.OnStarted = (process, spec) =>
        {
            var path = spec.Arguments[2];
            handed = File.Exists(path) ? File.ReadAllText(Path.Combine(_root, "CoverAO-win-x64", "CoverAO.Server.exe")) + " got " + new FileInfo(path).Length : "missing";
            process.Print("Server.ini: al día con tus valores.\r\n");
            process.Exit(0);
        };
        var output = new List<string>();
        var context = new InstallContext(Guid.NewGuid(), ProcessIdentity.Account("pulsar_abcd1234"), output.Add);
        var steps = new InstallSteps(new InstallOptions { HttpHandler = _http }, new DirectServerFiles(), processes);
        var program = Path.Combine(_root, "CoverAO-win-x64", "CoverAO.Server.exe");
        Release("v1.0.18", Zip(("CoverAO-win-x64/CoverAO.Server.exe", "1.0.18"), ("CoverAO-win-x64/Server.ini", "[INIT]\r\n")));

        Assert.Equal("v1.0.18", await steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, context,
            TestContext.Current.CancellationToken));
        Assert.Empty(processes.Specs); // the first install unpacks
        Assert.Equal("1.0.18", File.ReadAllText(program));

        var zip = Zip(("CoverAO-win-x64/CoverAO.Server.exe", "1.0.19"));
        Release("v1.0.19", zip);
        Assert.Equal("v1.0.19", await steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, context,
            TestContext.Current.CancellationToken));

        var spec = Assert.Single(processes.Specs);
        Assert.Equal(("CoverAO-win-x64/CoverAO.Server.exe", "CoverAO-win-x64", ConsoleMode.Pty), (spec.Executable, spec.WorkingDirectory, spec.ConsoleMode));
        Assert.Equal(context.Identity, spec.Identity);
        Assert.Equal(["actualizar", "--desde", Path.Combine(_root, ".pulsar", "release-update.zip")], spec.Arguments);
        Assert.Equal($"1.0.18 got {zip.Length}", handed); // the checked zip, not unpacked: the updater does the rest
        Assert.Equal("1.0.18", File.ReadAllText(program));
        Assert.False(File.Exists(Path.Combine(_root, ".pulsar", "release-update.zip"))); // deleted after
        Assert.Contains(output, o => o.Contains("al día con tus valores", StringComparison.Ordinal));
        Assert.Equal("v1.0.19", new AddonInstaller(new DirectServerFiles(), _http, GitHubReleaseStep.RecordDirectory).Read(_root, step.RecordKey)!.Release);

        // The same release again: nothing downloaded, nothing run.
        Assert.Equal("v1.0.19", await steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, context,
            TestContext.Current.CancellationToken));
        Assert.Single(processes.Specs);
    }

    [Fact]
    public async Task AnUpdaterThatFailsFailsTheUpdateAndKeepsTheRecordedRelease()
    {
        var updater = new ReleaseUpdater("CoverAO-win-x64/CoverAO.Server.exe", ["actualizar", "--desde", ReleaseUpdater.ReleaseFile]);
        var step = new GitHubReleaseStep("OxideMod/Oxide.Rust", @"^Oxide\.Rust\.zip$", Updater: updater);
        var processes = new FakeProcessManager { OnStarted = (process, _) => { process.Print("El paquete NO está firmado.\r\n"); process.Exit(1); } };
        var context = new InstallContext(Guid.NewGuid(), ProcessIdentity.CurrentUser, null);
        var steps = new InstallSteps(new InstallOptions { HttpHandler = _http }, new DirectServerFiles(), processes);
        Release("v1.0.18", Zip(("CoverAO-win-x64/CoverAO.Server.exe", "1.0.18")));
        await steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, context, TestContext.Current.CancellationToken);
        Release("v1.0.19", Zip(("CoverAO-win-x64/CoverAO.Server.exe", "1.0.19")));

        var failure = await Assert.ThrowsAsync<GameProcessException>(() =>
            steps.RunAsync(step, _root, new Dictionary<string, string?>(), (_, _) => Task.CompletedTask, context, TestContext.Current.CancellationToken));

        Assert.Equal("release.updater_failed", failure.Code);
        Assert.False(File.Exists(Path.Combine(_root, ".pulsar", "release-update.zip")));
        Assert.Equal("v1.0.18", new AddonInstaller(new DirectServerFiles(), _http, GitHubReleaseStep.RecordDirectory).Read(_root, step.RecordKey)!.Release);

        // An agent that cannot run it as the server's account says so, and changes nothing.
        var unavailable = await Assert.ThrowsAsync<GameProcessException>(() =>
            new InstallSteps(new InstallOptions { HttpHandler = _http }, new DirectServerFiles()).RunAsync(step, _root, new Dictionary<string, string?>(),
                (_, _) => Task.CompletedTask, context, TestContext.Current.CancellationToken));
        Assert.Equal("release.updater_unavailable", unavailable.Code);
    }

    [Fact]
    public async Task AnUpdateCheckOfAReleaseComparesItsAssetWithTheInstalledOne()
    {
        var source = (GitHubReleaseSource)s_oxide.Source;
        var installer = new AddonInstaller(new DirectServerFiles(), _http);
        var cancellation = TestContext.Current.CancellationToken;
        Assert.Equal(new GameBuild(null, "2.0.7801", true), await installer.CheckAsync(_root, "oxide", source, cancellation));

        await InstallAsync(s_oxide);
        _http.Requested.Clear();
        Assert.Equal(new GameBuild("2.0.7801", "2.0.7801", false), await installer.CheckAsync(_root, "oxide", source, cancellation));

        Release("2.0.7900", Zip(("RustDedicated_Data/Managed/Oxide.Core.dll", "core 2")));
        Assert.Equal(new GameBuild("2.0.7801", "2.0.7900", true), await installer.CheckAsync(_root, "oxide", source, cancellation));
        Assert.DoesNotContain(AssetHost, _http.Requested); // a check downloads nothing
    }

    // Valheim's BepInEx (Pulsar 1.0.14): Thunderstore's newest package, its own folder of the zip unpacked into the server.
    private static readonly AddonDefinition s_bepinex = new("bepinex", "BepInEx", "LGPL-2.1", "https://thunderstore.io/c/valheim/p/denikson/BepInExPack_Valheim/",
        new ThunderstoreSource("denikson-BepInExPack_Valheim", "BepInExPack_Valheim"));

    private const string PackageApi = "https://thunderstore.io/api/experimental/package/denikson/BepInExPack_Valheim/";
    private const string PackageDownload = "https://thunderstore.io/package/download/denikson/BepInExPack_Valheim/5.4.2351/";
    private const string PackageCdn = "https://ccdn.thunderstore.io/live/repository/packages/denikson-BepInExPack_Valheim-5.4.2351.zip";

    [Fact]
    public async Task AThunderstorePackagesFolderIsUnpackedIntoTheServerFromThunderstoresHostsOnly()
    {
        var zip = Zip(("manifest.json", "{}"), ("icon.png", "png"), ("BepInExPack_Valheim/winhttp.dll", "doorstop"),
            ("BepInExPack_Valheim/BepInEx/core/BepInEx.dll", "core"));
        _http.Routes[PackageApi] = () => Json(new { latest = new { version_number = "5.4.2351", download_url = PackageDownload } });
        _http.Routes[PackageDownload] = () => Redirect(PackageCdn);
        _http.Routes[PackageCdn] = () => Ok(zip);

        var record = await InstallAsync(s_bepinex);

        Assert.Equal(("5.4.2351", "denikson-BepInExPack_Valheim-5.4.2351.zip", Sha256(zip)), (record.Release, record.Asset, record.Sha256));
        Assert.Equal(["winhttp.dll", "BepInEx/core/BepInEx.dll"], record.Added);
        Assert.Equal("core", File.ReadAllText(Path.Combine(_root, "BepInEx", "core", "BepInEx.dll")));
        Assert.False(File.Exists(Path.Combine(_root, "manifest.json"))); // Thunderstore's own files about it stay out
        Assert.All(_http.Requested.Where(r => r != PackageApi), r => Assert.Contains("thunderstore.io", r, StringComparison.Ordinal));

        // Thunderstore's answer naming another download is not followed.
        _http.Routes[PackageApi] = () => Json(new { latest = new { version_number = "5.4.2352", download_url = "https://evil.example/x.zip" } });
        Assert.Equal("addon.no_release", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(s_bepinex, force: true))).Code);
        _http.Routes[PackageApi] = () => Json(new { latest = new { version_number = "5.4.2351", download_url = PackageDownload } });
        _http.Routes[PackageDownload] = () => Redirect("https://evil.example/pack.zip");
        Assert.Equal("addon.untrusted_host", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(s_bepinex, force: true))).Code);
    }

    private Task<AddonRecord> InstallAsync(AddonDefinition addon, bool force = false) =>
        new AddonInstaller(new DirectServerFiles(), _http).InstallAsync(_root, addon, force, (stage, _) =>
        {
            _stages.Add(stage);
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

    private void Release(string tag, byte[] zip, string? digest = "", string asset = "Oxide.Rust.zip")
    {
        var published = digest == "" ? "sha256:" + Sha256(zip) : digest;
        _http.Routes[Latest] = () => Json(new
        {
            tag_name = tag,
            draft = false,
            assets = new[] { new { name = asset, browser_download_url = Download, digest = published } },
        });
        _http.Routes[Download] = () => Redirect(AssetHost);
        _http.Routes[AssetHost] = () => Ok(zip);
    }

    [Fact]
    public async Task AFolderOfTheArchiveIsUnpackedAsItsRootAndCheckedAgainstThePinnedHash()
    {
        // ReHLDS (1.1.0): bin/win32 goes into the server's folder; Metamod-R's release has no digest on GitHub, the template pins it.
        var zip = Zip(("bin/win32/swds.dll", "rehlds engine"), ("bin/linux32/engine_i486.so", "linux engine"), ("hlsdk/x.h", "sdk"));
        Release("3.15.0", zip, digest: null, asset: "rehlds-bin-3.15.0.zip");
        var rehlds = new AddonDefinition("rehlds", "ReHLDS", "GPL-3.0", "https://github.com/rehlds/ReHLDS",
            new GitHubReleaseSource("OxideMod/Oxide.Rust", "^rehlds-bin-[0-9.]+\\.zip$", Within: "bin/win32", Sha256: Sha256(zip)));

        var record = await InstallAsync(rehlds);

        Assert.Equal(["swds.dll"], record.Added);
        Assert.Equal("rehlds engine", File.ReadAllText(Path.Combine(_root, "swds.dll")));
        Assert.False(Directory.Exists(Path.Combine(_root, "hlsdk")));

        // A pin that is not the asset's is refused before anything is written.
        var wrong = rehlds with { Key = "other", Source = ((GitHubReleaseSource)rehlds.Source) with { Sha256 = new string('0', 64) } };
        await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(wrong));
    }

    [Fact]
    public async Task AnotherAddonsFileItWritesOverIsNeitherItsOwnNorTheGames()
    {
        // AMX Mod X's cstrike package over its base (1.1.0): the settings both ship stay the base's to remove.
        Release("1.10", Zip(("addons/amxmodx/configs/plugins.ini", "base plugins"), ("addons/amxmodx/dlls/amxmodx_mm.dll", "core")),
            asset: "amxmodx-base.zip");
        var base_ = new AddonDefinition("amxmodx", "AMX Mod X", "GPL-2.0", "https://www.amxmodx.org/", new GitHubReleaseSource("OxideMod/Oxide.Rust", "^amxmodx-base\\.zip$"));
        await InstallAsync(base_);
        Release("1.10", Zip(("addons/amxmodx/configs/plugins.ini", "cstrike plugins"), ("addons/amxmodx/modules/cstrike_amxx.dll", "cs")),
            asset: "amxmodx-cstrike.zip");
        var cstrike = new AddonDefinition("amxmodx-cstrike", "AMX Mod X for CS", "GPL-2.0", "https://www.amxmodx.org/",
            new GitHubReleaseSource("OxideMod/Oxide.Rust", "^amxmodx-cstrike\\.zip$"));

        var record = await InstallAsync(cstrike);

        Assert.Equal("cstrike plugins", File.ReadAllText(Path.Combine(_root, "addons", "amxmodx", "configs", "plugins.ini")));
        Assert.Equal(["addons/amxmodx/modules/cstrike_amxx.dll"], record.Added);
        Assert.Empty(record.Replaced);
        Assert.Empty(new AddonInstaller(new DirectServerFiles(), _http).Remove(_root, cstrike));
        Assert.True(File.Exists(Path.Combine(_root, "addons", "amxmodx", "configs", "plugins.ini")));
    }

    // EXILED's layout: a .tar.gz of folders and files, put into the game's AppData (Pulsar 1.0.12).
    private static readonly AddonDefinition s_exiled = new("exiled", "EXILED", "CC-BY-SA-3.0", "https://github.com/ExMod-Team/EXILED",
        new GitHubReleaseSource("OxideMod/Oxide.Rust", "^Exiled\\.tar\\.gz$"), Target: "profile/AppData/Roaming");

    [Fact]
    public async Task ATarGzAddonIsUnpackedIntoItsFolder()
    {
        Release("v9.15.2", TarGz(
            Folder("EXILED"), Folder("EXILED/Plugins"), File_("EXILED/Plugins/Exiled.Events.dll", "events"),
            Folder("SCP Secret Laboratory/LabAPI/plugins/global"), File_("./SCP Secret Laboratory/LabAPI/plugins/global/Exiled.Loader.dll", "loader")),
            asset: "Exiled.tar.gz");

        var record = await InstallAsync(s_exiled);

        Assert.Equal("v9.15.2", record.Release);
        Assert.Equal("Exiled.tar.gz", record.Asset);
        Assert.Equal(["profile/AppData/Roaming/EXILED/Plugins/Exiled.Events.dll",
            "profile/AppData/Roaming/SCP Secret Laboratory/LabAPI/plugins/global/Exiled.Loader.dll"], record.Added);
        Assert.Equal("loader", File.ReadAllText(Path.Combine(_root, "profile", "AppData", "Roaming", "SCP Secret Laboratory", "LabAPI", "plugins", "global", "Exiled.Loader.dll")));
    }

    [Theory]
    [InlineData(TarEntryType.SymbolicLink)]
    [InlineData(TarEntryType.HardLink)]
    [InlineData(TarEntryType.CharacterDevice)]
    [InlineData(TarEntryType.Fifo)]
    public async Task ATarGzWithALinkOrADeviceIsRefusedBeforeAnythingIsWritten(TarEntryType type)
    {
        var odd = new PaxTarEntry(type, "EXILED/Plugins/odd");
        if (type is TarEntryType.SymbolicLink or TarEntryType.HardLink)
        {
            odd.LinkName = "C:/Windows";
        }

        Release("v9.15.2", TarGz(File_("EXILED/Plugins/first.dll", "first"), odd), asset: "Exiled.tar.gz");

        Assert.Equal("addon.bad_archive", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(s_exiled))).Code);
        Assert.False(File.Exists(Path.Combine(_root, "profile", "AppData", "Roaming", "EXILED", "Plugins", "first.dll")));
    }

    [Theory]
    [InlineData("../../../outside.dll")]
    [InlineData("/C:/Windows/evil.dll")]
    public async Task ATarGzCannotWriteOutsideItsPlace(string entry)
    {
        Release("v9.15.2", TarGz(File_(entry, "x")), asset: "Exiled.tar.gz");

        Assert.Equal("addon.bad_archive", (await Assert.ThrowsAsync<GameProcessException>(() => InstallAsync(s_exiled))).Code);
    }

    // TShock's Linux build: a zip whose only file is a tar, which keeps its programs' execute bits.
    private static readonly AddonDefinition s_tshock = new("tshock", "TShock", "GPL-3.0", "https://github.com/Pryaxis/TShock",
        new GitHubReleaseSource("OxideMod/Oxide.Rust", "^TShock-win\\.zip$", LinuxAsset: "^TShock-linux\\.zip$"));

    private static byte[] TShockLinux() => TestTars.Zip(("TShock-Beta-linux-x64-Release.tar", TestTars.Tar(
        TestTars.File("TShock.Server", "server", TestTars.Program), TestTars.Folder("bin"), TestTars.File("bin/OTAPI.dll", "otapi"),
        TestTars.File("./ServerPlugins/TShockAPI.dll", "api"))));

    [Fact]
    public async Task AZipHoldingOnlyATarIsThatTarAndLinuxMakesItsProgramsExecutable()
    {
        Release("v6.2.1", TShockLinux(), asset: "TShock-linux.zip");
        var files = new ExecutableFiles();

        var record = await new AddonInstaller(files, _http, platform: ManifestValidator.LinuxX64)
            .InstallAsync(_root, s_tshock, force: false, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        Assert.Equal("TShock-linux.zip", record.Asset);
        Assert.Equal(["TShock.Server", "bin/OTAPI.dll", "ServerPlugins/TShockAPI.dll"], record.Added);
        Assert.Equal("server", File.ReadAllText(Path.Combine(_root, "TShock.Server")));
        Assert.Equal("api", File.ReadAllText(Path.Combine(_root, "ServerPlugins", "TShockAPI.dll")));
        Assert.False(File.Exists(Path.Combine(_root, "TShock-Beta-linux-x64-Release.tar")));
        Assert.Equal(["TShock.Server"], files.Executables);
    }

    [Fact]
    public async Task LinuxMakesAZipsElfProgramsWithoutAnExtensionExecutable()
    {
        // ReHLDS' zip keeps bin/linux32/hlds_linux with no execute bit (1.1.0): it would replace SteamCMD's program with one
        // Linux cannot start.
        var elf = "\u007fELF program";
        Release("3.15.0", Zip(("bin/linux32/hlds_linux", elf), ("bin/linux32/engine_i486.so", "\u007fELF library"), ("bin/linux32/readme", "text")),
            asset: "rehlds-bin-3.15.0.zip");
        var rehlds = new AddonDefinition("rehlds", "ReHLDS", "GPL-3.0", "https://github.com/rehlds/ReHLDS",
            new GitHubReleaseSource("OxideMod/Oxide.Rust", "^rehlds-bin-[0-9.]+\\.zip$", LinuxAsset: "^rehlds-bin-[0-9.]+\\.zip$", Within: "bin/win32",
                LinuxWithin: "bin/linux32"));
        var files = new ExecutableFiles();

        await new AddonInstaller(files, _http, platform: ManifestValidator.LinuxX64)
            .InstallAsync(_root, rehlds, force: false, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        Assert.Equal(elf, File.ReadAllText(Path.Combine(_root, "hlds_linux")));
        Assert.Equal(["hlds_linux"], files.Executables);
    }

    [Fact]
    public async Task OnWindowsAZipHoldingOnlyATarIsAZipAsBefore()
    {
        Release("v6.2.1", TShockLinux(), asset: "TShock-win.zip");
        var files = new ExecutableFiles();

        var record = await new AddonInstaller(files, _http)
            .InstallAsync(_root, s_tshock, force: false, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        Assert.Equal(["TShock-Beta-linux-x64-Release.tar"], record.Added);
        Assert.False(File.Exists(Path.Combine(_root, "TShock.Server")));
        Assert.Empty(files.Executables);
    }

    [Fact]
    public async Task WindowsSetsNoExecuteBitsAndAZipWithMoreThanATarIsAZip()
    {
        Release("v6.2.1", TestTars.Zip(("TShock.tar", TestTars.Tar(TestTars.File("TShock.Server", "server", TestTars.Program))),
            ("README.txt", Encoding.UTF8.GetBytes("read me"))), asset: "TShock-win.zip");
        var files = new ExecutableFiles();

        var record = await new AddonInstaller(files, _http)
            .InstallAsync(_root, s_tshock, force: false, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        Assert.Equal(["README.txt", "TShock.tar"], record.Added.Order(StringComparer.Ordinal));
        Assert.True(File.Exists(Path.Combine(_root, "TShock.tar")));
        Assert.Empty(files.Executables);
    }

    [Fact]
    public async Task ATarInAZipIsCheckedAsATarGzIs()
    {
        var odd = new PaxTarEntry(TarEntryType.SymbolicLink, "TShock.Server") { LinkName = "/etc/passwd" };
        Release("v6.2.1", TestTars.Zip(("TShock.tar", TestTars.Tar(TestTars.File("bin/OTAPI.dll", "otapi"), odd))), asset: "TShock-linux.zip");

        var failure = await Assert.ThrowsAsync<GameProcessException>(() => new AddonInstaller(new DirectServerFiles(), _http, platform: ManifestValidator.LinuxX64)
            .InstallAsync(_root, s_tshock, force: false, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));

        Assert.Equal("addon.bad_archive", failure.Code);
        Assert.False(File.Exists(Path.Combine(_root, "bin", "OTAPI.dll")));
    }

    private static PaxTarEntry Folder(string name) => new(TarEntryType.Directory, name);

    private static PaxTarEntry File_(string name, string content) =>
        new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) };

    private static byte[] TarGz(params TarEntry[] entries)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                tar.WriteEntry(entry);
            }
        }

        return buffer.ToArray();
    }

    private static byte[] Zip(params (string Path, string Content)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var entry = new StreamWriter(zip.CreateEntry(path).Open());
                entry.Write(content);
            }
        }

        return buffer.ToArray();
    }

    private static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static HttpResponseMessage Json(object body) => Ok(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body)));

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static HttpResponseMessage Redirect(string location) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(location) } };

    /// <summary>Plain file access whose first write of one path fails.</summary>
    private sealed class FailingServerFiles(string failing) : IServerFiles
    {
        private readonly DirectServerFiles _inner = new();
        private bool _failed;

        public Stream? OpenRead(string serverRoot, string relativePath) => _inner.OpenRead(serverRoot, relativePath);

        public void Write(string serverRoot, string relativePath, Stream content)
        {
            if (!_failed && relativePath == failing)
            {
                _failed = true;
                throw new IOException("The disk is full.");
            }

            _inner.Write(serverRoot, relativePath, content);
        }

        public void Delete(string serverRoot, string relativePath) => _inner.Delete(serverRoot, relativePath);

        public void CreateDirectory(string serverRoot, string relativePath) => _inner.CreateDirectory(serverRoot, relativePath);

        public bool DeleteEmptyDirectory(string serverRoot, string relativePath) => _inner.DeleteEmptyDirectory(serverRoot, relativePath);

        public IReadOnlyList<(string Name, DateTimeOffset LastWrite)> ListFiles(string serverRoot, string relativeDirectory, int limit) =>
            _inner.ListFiles(serverRoot, relativeDirectory, limit);
    }

    private sealed class FakeHttp : HttpMessageHandler
    {
        public Dictionary<string, Func<HttpResponseMessage>> Routes { get; } = [];

        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.OriginalString;
            Requested.Add(url);
            return Task.FromResult(Routes.TryGetValue(url, out var route) ? route() : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
