namespace Pulsar.Manifests.Tests;

/// <summary>
/// Don't Starve Together 1.2.0: a world with caves is two servers on one node, the overworld and the caves, each one
/// process with its own folder, linked by the cluster key and the shard port (checked on 2026-11-30 with the real server).
/// </summary>
public sealed class DstCavesTests
{
    private static LaunchPlan Render(string shard, string caves, string? key)
    {
        var manifest = TestManifests.Load("dst");
        var values = manifest.VariableList.Where(v => v.Required && v.Default is null)
            .ToDictionary(v => v.Key, v => (string?)BundledGameSettingsTests.Sample(v), StringComparer.Ordinal);
        values["shard"] = shard;
        values["caves"] = caves;
        values["clusterKey"] = key;
        values["masterPort"] = "10890";
        var binding = new ServerBinding("abcd1234", values,
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)), Directory: @"C:\Servers\abcd1234");
        return LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding);
    }

    private static Dictionary<string, string> Shard(LaunchPlan plan) =>
        plan.ConfigFiles.Single(f => f.Section == "SHARD").Entries.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);

    [Fact]
    public void TheCavesServerRunsTheCavesShardLinkedToTheOverworldOnThisMachine()
    {
        var caves = Render("Caves", "true", "secret-key");

        Assert.Equal("Caves", caves.Arguments[caves.Arguments.ToList().IndexOf("-shard") + 1]);
        Assert.Equal(new Dictionary<string, string>
        {
            ["shard_enabled"] = "true",
            ["bind_ip"] = "127.0.0.1",
            ["master_ip"] = "127.0.0.1",
            ["master_port"] = "10890",
            ["cluster_key"] = "secret-key",
        }, Shard(caves));
        Assert.Contains("secret-key", caves.Secrets);

        var overworld = Render("Master", "true", "secret-key");
        Assert.Equal("Master", overworld.Arguments[overworld.Arguments.ToList().IndexOf("-shard") + 1]);
        Assert.Equal("true", Shard(overworld)["shard_enabled"]);
    }

    [Fact]
    public void AWorldWithoutCavesStaysOneShardAsBefore()
    {
        var plan = Render("Master", "false", null);

        Assert.Equal("false", Shard(plan)["shard_enabled"]);
        Assert.DoesNotContain("cluster_key", Shard(plan).Keys);
    }

    [Fact]
    public void LinkedCavesNeedTheClusterKey()
    {
        // Without one the overworld would take any shard of this machine (checked: it starts and waits for one).
        var manifest = TestManifests.Load("dst");
        Assert.True(ManifestFeatures.UsesRequiredWhen(manifest));

        var error = Assert.Throws<LaunchPlanException>(() => VariableValues.Resolve(manifest, new Dictionary<string, string?> { ["caves"] = "true" }));

        Assert.StartsWith("clusterKey:", error.Message, StringComparison.Ordinal);
        Assert.Contains("Linked to a caves server", error.Message, StringComparison.Ordinal);
        Assert.Equal("k3y-1", VariableValues.Resolve(manifest, new Dictionary<string, string?> { ["caves"] = "true", ["clusterKey"] = "k3y-1" })["clusterKey"]);
        Assert.Null(VariableValues.Resolve(manifest, new Dictionary<string, string?>())["clusterKey"]);
    }

    [Theory]
    [InlineData("caves", "maybe")]
    [InlineData("maxPlayers", "6")]
    [InlineData("clusterKey", "x")]
    [InlineData("nothing", "true")]
    public void RequiredWhenNamesAnotherEnumOrBooleanAndOneOfItsValues(string variable, string value)
    {
        var json = TestManifests.ChangeWithLinux("dst", m =>
            m["variables"]!.AsArray().Single(v => (string?)v!["key"] == "clusterKey")!["requiredWhen"] =
                new System.Text.Json.Nodes.JsonObject { ["variable"] = variable, ["value"] = value });

        Assert.Contains(TestManifests.Errors(json), e => e.Path.EndsWith(".requiredWhen", StringComparison.Ordinal));
    }

    [Fact]
    public void EachShardsFolderHasItsServerIniAndTheCavesTheirPreset()
    {
        var manifest = TestManifests.Load("dst");
        foreach (var steps in new[] { manifest.Install!.Steps, manifest.Update!.Steps })
        {
            var files = steps.OfType<WriteFileIfMissingStep>().ToDictionary(s => s.Path, s => s.Content, StringComparer.Ordinal);
            Assert.Contains("is_master = true", files["save/Cluster_1/Master/server.ini"], StringComparison.Ordinal);
            Assert.Contains("is_master = false", files["save/Cluster_1/Caves/server.ini"], StringComparison.Ordinal);
            Assert.Contains("\"DST_CAVE\"", files["save/Cluster_1/Caves/worldgenoverride.lua"], StringComparison.Ordinal);
        }
    }
}
