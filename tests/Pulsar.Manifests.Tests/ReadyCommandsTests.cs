using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>
/// Pulsar 1.1.1: console commands the agent sends once the game is ready (Minecraft's game rules, which live in the world).
/// Only choices and numbers go in, so a value never ends one command and starts another.
/// </summary>
public sealed class ReadyCommandsTests
{
    private static string WithReady(params JsonNode[] commands) => TestManifests.ChangeWithLinux("minecraft", m =>
        m["ready"] = new JsonObject { ["commands"] = new JsonArray(commands) });

    private static LaunchPlan Render(GameManifest manifest, Dictionary<string, string?> set)
    {
        var values = manifest.VariableList.Where(v => v.Required && v.Default is null)
            .ToDictionary(v => v.Key, v => (string?)BundledGameSettingsTests.Sample(v), StringComparer.Ordinal);
        foreach (var (key, value) in set)
        {
            values[key] = value;
        }

        var binding = new ServerBinding("abcd1234", values,
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)), Directory: @"C:\Servers\abcd1234");
        return LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding);
    }

    [Fact]
    public void CommandsAreRenderedInOrderAndOnlyWhenTheirConditionHolds()
    {
        var json = WithReady(
            "say ready",
            new JsonObject { ["if"] = "var.maxPlayers", ["then"] = new JsonArray("say slots {{var.maxPlayers}}") },
            new JsonObject { ["if"] = "var.hardcore", ["then"] = new JsonArray("say hardcore"), ["else"] = new JsonArray("say soft") });
        Assert.Empty(TestManifests.ErrorsOrNone(json));
        var manifest = TestManifests.Parse(json);
        Assert.True(ManifestFeatures.UsesReadyCommands(manifest));

        Assert.Equal(["say ready", "say slots 12", "say soft"], Render(manifest, new() { ["maxPlayers"] = "12" }).ReadyCommands);
        Assert.Equal(["say ready", "say slots 20", "say hardcore"], Render(manifest, new() { ["hardcore"] = "true" }).ReadyCommands);
    }

    [Fact]
    public void SetHoldsForAnyValueFalseIncludedAndOnlyInReadyCommands()
    {
        var json = WithReady(new JsonObject { ["if"] = "set.hardcore", ["then"] = new JsonArray("gamerule x {{var.hardcore}}") });
        Assert.Empty(TestManifests.ErrorsOrNone(json));
        var manifest = TestManifests.Parse(json);

        Assert.Equal(["gamerule x false"], Render(manifest, new() { ["hardcore"] = "false" }).ReadyCommands);
        Assert.Equal(["gamerule x true"], Render(manifest, new() { ["hardcore"] = "true" }).ReadyCommands);
        Assert.Empty(Render(manifest, []).ReadyCommands);

        var inArguments = TestManifests.ChangeWithLinux("minecraft", m => m["runtime"]!["windows-x64"]!["arguments"]!.AsArray()
            .Add(new JsonObject { ["if"] = "set.hardcore", ["then"] = new JsonArray("-x") }));
        Assert.Contains(TestManifests.Errors(inArguments), e => e.Path.EndsWith(".if", StringComparison.Ordinal));
    }

    [Fact]
    public void AManifestWithoutThemSendsNone()
    {
        var manifest = TestManifests.Parse(TestManifests.ChangeWithLinux("minecraft", m => m.Remove("ready")));

        Assert.False(ManifestFeatures.UsesReadyCommands(manifest));
        Assert.Empty(Render(manifest, []).ReadyCommands);
    }

    [Theory]
    [InlineData("say {{var.motd}}")] // a text value could end the command
    [InlineData("say {{rcon.password}}")]
    [InlineData("say {{server.dir}}")]
    [InlineData(" say")]
    [InlineData("say a\nstop")]
    [InlineData("")]
    public void TextValuesSecretsAndBrokenLinesAreRefused(string command)
    {
        Assert.Contains(TestManifests.Errors(WithReady(command)), e => e.Path.StartsWith("ready.commands", StringComparison.Ordinal));
    }

    [Fact]
    public void AtMostSixtyFourCommands()
    {
        static JsonNode[] Many(int count) => [.. Enumerable.Range(0, count).Select(i => (JsonNode)$"say {i}")];

        Assert.Contains(TestManifests.Errors(WithReady(Many(ReadyDefinition.MaxCommands + 1))), e => e.Path == "ready.commands");
        Assert.Empty(TestManifests.ErrorsOrNone(WithReady(Many(ReadyDefinition.MaxCommands))));
    }
}
