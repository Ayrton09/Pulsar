using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

public sealed class AddonTests
{
    private const string Metamod = """
        { "key": "metamod", "name": "Metamod:Source", "license": "zlib", "url": "https://www.metamodsource.net/",
          "source": { "type": "githubRelease", "repo": "alliedmodders/metamod-source", "asset": "^mmsource-.*-windows\\.zip$", "prerelease": true },
          "target": "game/csgo",
          "lineEdits": [ { "path": "game/csgo/gameinfo.gi", "after": "Game_LowViolence csgo_lv", "line": "Game\tcsgo/addons/metamod" } ] }
        """;

    private const string Sharp = """
        { "key": "counterstrikesharp", "name": "CounterStrikeSharp", "license": "GPL-3.0", "url": "https://docs.cssharp.dev/",
          "source": { "type": "githubRelease", "repo": "roflmuffin/CounterStrikeSharp", "asset": "^counterstrikesharp-with-runtime-windows-.*\\.zip$" },
          "target": "game/csgo", "requires": ["metamod"] }
        """;

    [Fact]
    public void AddonsAreReadAndTheirLinesFollowWhatIsInstalled()
    {
        var manifest = TestManifests.Parse(WithAddons(Metamod, Sharp));

        Assert.Equal(["metamod", "counterstrikesharp"], manifest.AddonList.Select(a => a.Key));
        Assert.Equal(["metamod"], manifest.AddonList[1].RequiresList);
        var binding = new ServerBinding("abcd1234", new Dictionary<string, string?>(),
            new Dictionary<string, PortAssignment> { ["game"] = new("0.0.0.0", 27015) }, RconPassword: "secret");
        Assert.Empty(LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding).LineEdits);
        Assert.Equal("Game\tcsgo/addons/metamod",
            Assert.Single(LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding with { Addons = ["metamod"] }).LineEdits).Line);
    }

    [Theory]
    [InlineData("requires", """["nothing"]""", "addons[1]")]
    [InlineData("conflicts", """["counterstrikesharp"]""", "addons[1]")]
    [InlineData("url", "\"http://insecure.example\"", "addons[1].url")]
    [InlineData("target", "\"../outside\"", "addons[1].target")]
    [InlineData("key", "\"Bad Key\"", "addons[1].key")]
    [InlineData("key", "\"counterstrikesharp\\n\"", "addons[1].key")]
    public void BadAddonsAreRefused(string property, string value, string path)
    {
        var errors = TestManifests.Errors(TestManifests.Change("cs2", m =>
        {
            var sharp = JsonNode.Parse(Sharp)!.AsObject();
            sharp[property] = JsonNode.Parse(value);
            m["addons"] = new JsonArray(JsonNode.Parse(Metamod), sharp);
        }));

        Assert.Contains(errors, e => e.Path == path);
    }

    [Fact]
    public void AddonsThatRequireEachOtherInACycleAreRefused()
    {
        // metamod requires counterstrikesharp, which requires metamod: neither could ever be installed.
        var errors = TestManifests.Errors(TestManifests.Change("cs2", m =>
        {
            var metamod = JsonNode.Parse(Metamod)!.AsObject();
            metamod["requires"] = new JsonArray("counterstrikesharp");
            m["addons"] = new JsonArray(metamod, JsonNode.Parse(Sharp));
        }));

        var cycle = Assert.Single(errors, e => e.Message.Contains("cycle", StringComparison.Ordinal));
        Assert.Equal("addons[0]", cycle.Path);
        Assert.Contains("metamod -> counterstrikesharp -> metamod", cycle.Message, StringComparison.Ordinal);

        // A chain is fine.
        var chain = TestManifests.Parse(WithAddons(Metamod, Sharp));
        Assert.Equal(2, chain.AddonList.Count);
    }

    [Theory]
    [InlineData("""{ "type": "githubRelease", "repo": "not a repo", "asset": "x" }""", "addons[0].source.repo")]
    [InlineData("""{ "type": "githubRelease", "repo": "a/b\n", "asset": "x" }""", "addons[0].source.repo")]
    [InlineData("""{ "type": "githubRelease", "repo": "../..", "asset": "x" }""", "addons[0].source.repo")]
    [InlineData("""{ "type": "githubRelease", "repo": "a/.", "asset": "x" }""", "addons[0].source.repo")]
    [InlineData("""{ "type": "githubRelease", "repo": "./b", "asset": "x" }""", "addons[0].source.repo")]
    [InlineData("""{ "type": "githubRelease", "repo": "a/b", "asset": "x", "tag": ".." }""", "addons[0].source.tag")]
    [InlineData("""{ "type": "githubRelease", "repo": "a/b", "asset": "(a+)+$\\1" }""", "addons[0].source.asset")]
    [InlineData("""{ "type": "githubRelease", "repo": "a/b", "asset": "x", "tag": "v1", "prerelease": true }""", "addons[0].source.tag")]
    public void BadSourcesAreRefused(string source, string path)
    {
        var errors = TestManifests.Errors(TestManifests.Change("cs2", m =>
        {
            var addon = JsonNode.Parse(Metamod)!.AsObject();
            addon["source"] = JsonNode.Parse(source);
            m["addons"] = new JsonArray(addon);
        }));

        Assert.Contains(errors, e => e.Path == path);
    }

    [Fact]
    public void ALineGoesAfterItsAnchorOnceWithItsIndentationAndComesOutAgain()
    {
        var edit = new LineEdit("game/csgo/gameinfo.gi", "Game\tcsgo/addons/metamod", After: "Game_LowViolence csgo_lv");
        const string gameinfo = "\t\tSearchPaths\r\n\t\t{\r\n\t\t\tGame_LowViolence\tcsgo_lv // Perfect World content override\r\n\t\t\tGame\tcsgo\r\n";

        var edited = LineEditor.Apply(gameinfo, edit);

        Assert.Equal("\t\tSearchPaths\r\n\t\t{\r\n\t\t\tGame_LowViolence\tcsgo_lv // Perfect World content override\r\n\t\t\tGame\tcsgo/addons/metamod\r\n\t\t\tGame\tcsgo\r\n",
            edited);
        Assert.Equal(edited, LineEditor.Apply(edited, edit with { Line = "Game  csgo/addons/metamod" })); // the same line, spaced differently
        Assert.Equal(gameinfo, LineEditor.Remove(edited, edit));
        Assert.Equal(gameinfo, LineEditor.Remove(gameinfo, edit));
        Assert.Throws<LaunchPlanException>(() => LineEditor.Apply("Game csgo\n", edit));
    }

    [Fact]
    public void AReplacedLineIsPutBackWhenTheAddonGoes()
    {
        // Metamod-R in Counter-Strike 1.6's liblist.gam (1.1.0).
        var edit = new LineEdit("cstrike/liblist.gam", "gamedll \"addons\\metamod\\metamod.dll\"", Replace: "gamedll \"dlls\\mp.dll\"");
        const string liblist = "game \"Counter-Strike\"\r\ngamedll \"dlls\\mp.dll\"\r\ngamedll_linux \"dlls/cs.so\"\r\n";

        var edited = LineEditor.Apply(liblist, edit);

        Assert.Equal("game \"Counter-Strike\"\r\ngamedll \"addons\\metamod\\metamod.dll\"\r\ngamedll_linux \"dlls/cs.so\"\r\n", edited);
        Assert.Equal(edited, LineEditor.Apply(edited, edit));
        Assert.Equal(liblist, LineEditor.Remove(edited, edit));
        Assert.Equal(liblist, LineEditor.Remove(liblist, edit));
        Assert.Throws<LaunchPlanException>(() => LineEditor.Apply("game \"Counter-Strike\"\n", edit));
    }

    [Fact]
    public void AnAppendedLineGoesAtTheEndOnceAndComesOutAgain()
    {
        // AMX Mod X in Metamod's plugins.ini (1.1.0), which may not exist yet.
        var edit = new LineEdit("cstrike/addons/metamod/plugins.ini", "win32 addons/amxmodx/dlls/amxmodx_mm.dll");
        Assert.True(edit.Appends);

        Assert.Equal("win32 addons/amxmodx/dlls/amxmodx_mm.dll\n", LineEditor.Apply("", edit));
        var edited = LineEditor.Apply("; plugins\nlinux addons/other.so\n", edit);
        Assert.Equal("; plugins\nlinux addons/other.so\nwin32 addons/amxmodx/dlls/amxmodx_mm.dll\n", edited);
        Assert.Equal(edited, LineEditor.Apply(edited, edit));
        Assert.Equal("; plugins\nlinux addons/other.so\n", LineEditor.Remove(edited, edit));
    }

    [Theory]
    [InlineData("""{ "path": "a.txt", "line": "x", "after": "y", "replace": "z" }""")]
    [InlineData("""{ "path": "a.txt", "line": "", "replace": "z" }""")]
    public void ALineEditTakesAfterOrReplaceNotBoth(string lineEdit)
    {
        var json = WithAddons($$"""{ "key": "x", "name": "X", "license": "MIT", "url": "https://example.com", "source": { "type": "githubRelease", "repo": "a/b", "asset": "^x\\.zip$" }, "lineEdits": [{{lineEdit}}] }""");

        Assert.Contains(TestManifests.Errors(json), e => e.Path.StartsWith("addons[0].lineEdits[0]", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(""" "within": "../x" """, "addons[0].source.within")]
    [InlineData(""" "sha256": "ab" , "tag": "1.0" """, "addons[0].source.sha256")]
    [InlineData(""" "sha256": "ede7f59c4e0220afe8c02aa348a130cce527f87d36ffdb674e37a501ce57be94" """, "addons[0].source.sha256")]
    public void AFolderOfTheArchiveAndAPinnedHashAreChecked(string extra, string path)
    {
        var json = WithAddons($$"""{ "key": "x", "name": "X", "license": "MIT", "url": "https://example.com", "source": { "type": "githubRelease", "repo": "a/b", "asset": "^x\\.zip$", {{extra}} } }""");

        Assert.Contains(TestManifests.Errors(json), e => e.Path == path);
    }

    [Fact]
    public void CounterStrike16OffersTheReHldsStack()
    {
        var manifest = TestManifests.Load("cs16");
        var addons = manifest.AddonList.ToDictionary(a => a.Key);

        Assert.Equal(["amxmodx", "amxmodx-cstrike", "metamod-r", "reapi", "regamedll", "rehlds"], addons.Keys.Order(StringComparer.Ordinal));
        Assert.True(ManifestFeatures.UsesAddonLayouts(manifest));
        var rehlds = (GitHubReleaseSource)addons["rehlds"].Source;
        Assert.Equal(("bin/win32", "bin/linux32"), (rehlds.Within, rehlds.LinuxWithin));
        Assert.Equal("bin/linux32", rehlds.For(ManifestValidator.LinuxX64).Within);
        Assert.Equal("steam_legacy", addons["rehlds"].SteamBranch);
        Assert.True(addons["rehlds"].ReinstallAfterUpdate && addons["regamedll"].ReinstallAfterUpdate);
        var metamod = (GitHubReleaseSource)addons["metamod-r"].Source;
        Assert.Equal("1.3.0.149", metamod.Tag);
        Assert.Equal(64, metamod.Sha256!.Length);
        Assert.Equal(2, addons["metamod-r"].LineEditList.Count(e => e.Replace is not null && e.Path == "cstrike/liblist.gam"));
        Assert.All(addons["amxmodx"].LineEditList, e => Assert.True(e.Appends));
        Assert.Equal(["metamod-r"], addons["amxmodx"].RequiresList);
        Assert.Equal(["amxmodx", "rehlds"], addons["reapi"].RequiresList);
    }

    private static string WithAddons(params string[] addons) =>
        TestManifests.Change("cs2", m => m["addons"] = new JsonArray([.. addons.Select(a => JsonNode.Parse(a))]));
}
