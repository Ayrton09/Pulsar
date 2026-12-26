using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Nodes;
using Pulsar.Api.Access;
using Pulsar.Api.Servers;
using Pulsar.Api.Tests.Infrastructure;
using Pulsar.Application.Servers;
using Pulsar.Contracts;

namespace Pulsar.Api.Tests.Servers;

/// <summary>
/// Nodes of the Linux agent beside Windows ones: each says its platform, and a server goes only where its game runs,
/// and moves or is copied only to a node of the same platform (its files are made for it).
/// </summary>
public sealed class NodePlatformTests(PulsarApiFactory factory) : IClassFixture<PulsarApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [DatabaseFact]
    public async Task AQuotaOffersOnlyTheNewestCompatibleVersionOnEachOfItsNodes()
    {
        var scenario = await AccessScenario.CreateAsync(factory);
        using var admin = scenario.Admin;
        var (node, agent) = await ConnectedAsync(admin, "quota-linux-only", "linux-x64");
        await using var _ = agent;
        await GameServerTests.AllocateAsync(admin, node, "0.0.0.0", "7666-7672");
        var player = await scenario.CreateUserAsync("quota-linux");
        using var client = await scenario.SignInAsync("quota-linux");
        var both = await ImportAsync(admin, "1.0.0", linux: true, key: "quota-platform");
        var windowsOnly = await ImportAsync(admin, "1.1.0", linux: false, key: "quota-platform");
        using var set = await admin.PutAsync($"/api/v1/users/{player.Id}/quota", new SetUserQuotaRequest(2, 8192, 100, [node]));
        await AccessScenario.EnsureSuccessAsync(set);
        var quota = (await client.Http.GetFromJsonAsync<QuotaView>(new Uri("/api/v1/account/quota", UriKind.Relative), AccessScenario.Json, Ct))!;
        Assert.Equal(node, Assert.Single(quota.Nodes).Id);
        Assert.Equal("linux-x64", Assert.Single(quota.Nodes).Platform);
        var ao = await TemplateAsync(admin, "ao2027");
        Assert.Equal(["windows-x64"], ao.Platforms);
        using var response = await client.PostAsync("/api/v1/account/servers", new CreateOwnedServerRequest(node, ao.Id, "Not on Linux", 2048, 50));
        await Auth.SetupTests.AssertProblemAsync(response, HttpStatusCode.Conflict, "server.platform_unsupported");
        Assert.DoesNotContain(quota.Games, g => g.TemplateId == ao.Id);
        Assert.Equal(both, Assert.Single(quota.Games, g => g.Key == "quota-platform").TemplateId);

        var (windows, windowsAgent) = await ConnectedAsync(admin, "quota-windows", "windows-x64");
        await using var second = windowsAgent;
        using var update = await admin.PutAsync($"/api/v1/users/{player.Id}/quota", new SetUserQuotaRequest(2, 8192, 100, [node, windows]));
        await AccessScenario.EnsureSuccessAsync(update);
        var mixed = (await client.Http.GetFromJsonAsync<QuotaView>(new Uri("/api/v1/account/quota", UriKind.Relative), AccessScenario.Json, Ct))!;
        Assert.Equal(["linux-x64"], Assert.Single(mixed.Games, g => g.TemplateId == both).Platforms);
        Assert.Equal(["windows-x64"], Assert.Single(mixed.Games, g => g.TemplateId == windowsOnly).Platforms);
        Assert.Equal(["windows-x64"], Assert.Single(mixed.Games, g => g.TemplateId == ao.Id).Platforms);
    }

    [DatabaseFact]
    public async Task AQuotaOffersGamesByAgentCapabilitiesEvenOnTheSamePlatform()
    {
        var scenario = await AccessScenario.CreateAsync(factory);
        using var admin = scenario.Admin;
        var (bare, bareAgent) = await ConnectedAsync(admin, "quota-wine-bare", "linux-x64", without: AgentCapabilities.Wine);
        await using var _ = bareAgent;
        var (wine, wineAgent) = await ConnectedAsync(admin, "quota-with-wine", "linux-x64");
        await using var __ = wineAgent;
        var (uncapped, uncappedAgent) = await ConnectedAsync(admin, "quota-no-limits", "linux-x64", without: AgentCapabilities.Limits);
        await using var ___ = uncappedAgent;
        foreach (var node in (Guid[])[bare, wine])
        {
            await GameServerTests.AllocateAsync(admin, node, "0.0.0.0", "9876-9878");
            await GameServerTests.AllocateAsync(admin, node, "127.0.0.1", "25575");
        }
        var user = await scenario.CreateUserAsync("quota-wine");
        using var client = await scenario.SignInAsync("quota-wine");
        var game = await TemplateAsync(admin, "vrising");
        using var set = await admin.PutAsync($"/api/v1/users/{user.Id}/quota", new SetUserQuotaRequest(2, 16384, 100, [bare]));
        await AccessScenario.EnsureSuccessAsync(set);
        var quota = (await client.Http.GetFromJsonAsync<QuotaView>(new Uri("/api/v1/account/quota", UriKind.Relative), AccessScenario.Json, Ct))!;
        Assert.True(Assert.Single(quota.Nodes).Connected);
        Assert.DoesNotContain(quota.Games, g => g.TemplateId == game.Id);
        using var refused = await client.PostAsync("/api/v1/account/servers", new CreateOwnedServerRequest(bare, game.Id, "V Rising", 8192, 50));
        await Auth.SetupTests.AssertProblemAsync(refused, HttpStatusCode.Conflict, "server.template_unsupported");
        using var change = await admin.PutAsync($"/api/v1/users/{user.Id}/quota", new SetUserQuotaRequest(2, 16384, 100, [bare, wine, uncapped]));
        await AccessScenario.EnsureSuccessAsync(change);
        var mixed = (await client.Http.GetFromJsonAsync<QuotaView>(new Uri("/api/v1/account/quota", UriKind.Relative), AccessScenario.Json, Ct))!;
        Assert.Equal([wine], Assert.Single(mixed.Games, g => g.TemplateId == game.Id).NodeIds);
        Assert.DoesNotContain(mixed.Games, g => g.NodeIds.Contains(uncapped));
        using var ok = await client.PostAsync("/api/v1/account/servers", new CreateOwnedServerRequest(wine, game.Id, "V Rising", 8192, 50));
        await AccessScenario.EnsureSuccessAsync(ok);
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        var created = (await ok.Content.ReadFromJsonAsync<ServerDetails>(AccessScenario.Json, Ct))!;

        // The owner needs neither the global catalog nor the node list to choose a game.
        using var nodes = await client.GetAsync("/api/v1/nodes");
        using var templates = await client.GetAsync("/api/v1/templates");
        Assert.Equal(HttpStatusCode.Forbidden, nodes.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, templates.StatusCode);
        var choices = (await client.Http.GetFromJsonAsync<GameOption[]>(new Uri($"/api/v1/servers/{created.Server.Id}/game-options", UriKind.Relative),
            AccessScenario.Json, Ct))!;
        Assert.Contains(choices, g => g.Id == game.Id);
        Assert.All(choices.SelectMany(g => g.Variables), v => Assert.True(v.UserEditable && v.Required && v.Default is null));
    }

    [DatabaseFact]
    public async Task ANodeSaysItsPlatformAndAnAgentThatSaysNoneIsAWindowsOne()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var (linuxNode, linux) = await ConnectedAsync(admin, "platform-linux", "linux-x64");
        await using var _ = linux;
        var (windowsNode, windows) = await ConnectedAsync(admin, "platform-before-linux", platform: null);
        await using var __ = windows;

        Assert.Equal("linux-x64", (await NodeApi.GetAsync(admin, linuxNode)).Node.Platform);
        Assert.Equal("windows-x64", (await NodeApi.GetAsync(admin, windowsNode)).Node.Platform);
    }

    [DatabaseFact]
    public async Task TemplatesSayWhereTheyRun()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var templates = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!;

        Assert.Equal(["windows-x64", "linux-x64"], templates.Single(t => t.IsTestGame).Platforms);
        Assert.Equal(["windows-x64", "linux-x64"], templates.Last(t => t.Key == "css").Platforms);
        Assert.Equal(["windows-x64"], templates.Last(t => t.Key == "ao2027").Platforms);
    }

    [DatabaseFact]
    public async Task AWindowsOnlyGameIsNotCreatedOnALinuxNode()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var (node, agent) = await ConnectedAsync(admin, "platform-no-ao", "linux-x64");
        await using var _ = agent;
        await GameServerTests.AllocateAsync(admin, node, "0.0.0.0", "7666-7672");
        var ao = await TemplateAsync(admin, "ao2027");

        using var response = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(node, ao.Id, "Not on Linux", null));

        await Auth.SetupTests.AssertProblemAsync(response, HttpStatusCode.Conflict, "server.platform_unsupported");
    }

    [DatabaseFact]
    public async Task AGameForLinuxIsCreatedOnALinuxNode()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var (node, agent) = await ConnectedAsync(admin, "platform-test-game", "linux-x64");
        await using var _ = agent;

        var created = await ServerApi.CreateAsync(admin, node, "On Linux");

        Assert.Equal(node, created.Server.NodeId);
        await InProcessAgent.EventuallyAsync(() =>
        {
            lock (agent.ReceivedCommands)
            {
                return Task.FromResult(agent.ReceivedCommands.Any(c => c.Command is ProvisionServerCommand));
            }
        }, "provision sent");
    }

    [DatabaseFact]
    public async Task AGameRunWithWineIsCreatedOnlyOnALinuxNodeWithWine()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var (bare, bareAgent) = await ConnectedAsync(admin, "platform-no-wine", "linux-x64", without: AgentCapabilities.Wine);
        await using var _ = bareAgent;
        var (wine, wineAgent) = await ConnectedAsync(admin, "platform-wine", "linux-x64");
        await using var __ = wineAgent;
        var (windows, windowsAgent) = await ConnectedAsync(admin, "platform-wine-windows", "windows-x64", without: AgentCapabilities.Wine);
        await using var ___ = windowsAgent;
        foreach (var node in (Guid[])[bare, wine, windows])
        {
            await GameServerTests.AllocateAsync(admin, node, "0.0.0.0", "9876-9878");
            await GameServerTests.AllocateAsync(admin, node, "127.0.0.1", "25575");
        }

        var vrising = await TemplateAsync(admin, "vrising");

        using var refused = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(bare, vrising.Id, "No Wine here", null));
        await Auth.SetupTests.AssertProblemAsync(refused, HttpStatusCode.Conflict, "server.template_unsupported");
        using var created = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(wine, vrising.Id, "With Wine", null));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        // A Windows node runs the game itself: it needs no Wine.
        using var onWindows = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(windows, vrising.Id, "On Windows", null));
        Assert.Equal(HttpStatusCode.Created, onWindows.StatusCode);

        // Its BepInEx and mods are Windows nodes' alone (1.1.0): Wine takes no addons.
        var onWine = (await created.Content.ReadFromJsonAsync<ServerDetails>(AccessScenario.Json, Ct))!;
        var onWin = (await onWindows.Content.ReadFromJsonAsync<ServerDetails>(AccessScenario.Json, Ct))!;
        Assert.Equal((false, false), (onWine.HasAddons, onWine.HasMods));
        Assert.Equal((true, true), (onWin.HasAddons, onWin.HasMods));
        Assert.Empty((await admin.Http.GetFromJsonAsync<List<AddonView>>(new Uri($"/api/v1/servers/{onWine.Server.Id}/addons", UriKind.Relative),
            AccessScenario.Json, Ct))!);
        Assert.Equal(["bepinex"], (await admin.Http.GetFromJsonAsync<List<AddonView>>(new Uri($"/api/v1/servers/{onWin.Server.Id}/addons", UriKind.Relative),
            AccessScenario.Json, Ct))!.Select(a => a.Key));
    }

    [DatabaseFact]
    public async Task AFeatureOnlyAnotherPlatformsRuntimeUsesIsNotAskedOfThisNodesAgent()
    {
        // A game whose Linux runtime stops with Ctrl+C over pipes: only a Linux agent has to read that.
        using var admin = await factory.CreateAdminClientAsync();
        var (windowsNode, windows) = await ConnectedAsync(admin, "platform-feature-windows", "windows-x64", without: AgentCapabilities.PipesCtrlC);
        await using var _ = windows;
        var (linuxNode, linux) = await ConnectedAsync(admin, "platform-feature-linux", "linux-x64", without: AgentCapabilities.PipesCtrlC);
        await using var __ = linux;
        foreach (var node in (Guid[])[windowsNode, linuxNode])
        {
            await GameServerTests.AllocateAsync(admin, node, "0.0.0.0", "27015-27020");
        }

        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(TestManifestsRoot(), "games", "unturned", "manifest.json"), Ct))!.AsObject();
        manifest["key"] = $"pipes-{Guid.NewGuid():N}"[..14];
        var runtime = manifest["runtime"]!["linux-x64"]!.AsObject();
        runtime["console"]!.AsObject()["mode"] = "pipes";
        runtime["stop"] = JsonNode.Parse("""{"steps": [{"type": "ctrlC"}], "timeoutSeconds": 60}""");
        using var imported = await admin.PostAsync("/api/v1/templates", new TemplateContentRequest(manifest.ToJsonString()));
        Assert.Equal(HttpStatusCode.Created, imported.StatusCode);
        var template = (await imported.Content.ReadFromJsonAsync<TemplateDetails>(AccessScenario.Json, Ct))!.Template;

        using var onWindows = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(windowsNode, template.Id, "Windows reads its runtime", null));
        Assert.Equal(HttpStatusCode.Created, onWindows.StatusCode);
        using var onLinux = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(linuxNode, template.Id, "Linux needs Ctrl+C", null));
        await Auth.SetupTests.AssertProblemAsync(onLinux, HttpStatusCode.Conflict, "server.template_unsupported");
    }

    private static string TestManifestsRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Pulsar.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not find Pulsar.slnx.");
    }

    [DatabaseFact]
    public async Task EachNodeIsSentItsOwnPlatformsManifest()
    {
        // An agent released before the Linux agent refuses a manifest with members it does not know: a Windows node is
        // sent the Windows runtime alone.
        using var admin = await factory.CreateAdminClientAsync();
        var (windowsNode, windows) = await ConnectedAsync(admin, "platform-sent-windows", "windows-x64");
        await using var _ = windows;
        var (linuxNode, linux) = await ConnectedAsync(admin, "platform-sent-linux", "linux-x64");
        await using var __ = linux;

        await ServerApi.CreateAsync(admin, windowsNode, "Sent to Windows");
        await ServerApi.CreateAsync(admin, linuxNode, "Sent to Linux");

        var toWindows = await ProvisionedManifestAsync(windows);
        var toLinux = await ProvisionedManifestAsync(linux);
        Assert.Contains("\"windows-x64\"", toWindows, StringComparison.Ordinal);
        Assert.DoesNotContain("linux-x64", toWindows, StringComparison.Ordinal);
        Assert.Contains("\"linux-x64\"", toLinux, StringComparison.Ordinal);
        Assert.DoesNotContain("windows-x64", toLinux, StringComparison.Ordinal);
    }

    private static async Task<string> ProvisionedManifestAsync(TestAgent agent)
    {
        string? manifest = null;
        await InProcessAgent.EventuallyAsync(() =>
        {
            lock (agent.ReceivedCommands)
            {
                manifest = agent.ReceivedCommands.Select(c => c.Command).OfType<ProvisionServerCommand>().FirstOrDefault()?.Spec.Manifest;
            }

            return Task.FromResult(manifest is not null);
        }, "provision sent");
        return manifest!;
    }

    [DatabaseFact]
    public async Task AServerDoesNotMoveOrCopyToANodeOfAnotherPlatform()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var (windowsNode, windows) = await ConnectedAsync(admin, "platform-from", "windows-x64");
        await using var _ = windows;
        var (linuxNode, linux) = await ConnectedAsync(admin, "platform-to", "linux-x64");
        await using var __ = linux;
        var server = await ServerApi.CreateAsync(admin, windowsNode, "Stays on Windows");

        using (var moving = await admin.PostAsync($"/api/v1/servers/{server.Server.Id}/transfer", new TransferServerRequest(linuxNode)))
        {
            await Auth.SetupTests.AssertProblemAsync(moving, HttpStatusCode.Conflict, "server.other_platform");
        }

        using (var copying = await admin.PostAsync($"/api/v1/servers/{server.Server.Id}/clone", new CloneServerRequest(linuxNode, "Copy on Linux")))
        {
            await Auth.SetupTests.AssertProblemAsync(copying, HttpStatusCode.Conflict, "server.other_platform");
        }
    }

    [DatabaseFact]
    public async Task AServerDoesNotTakeAVersionOfItsGameThatNoLongerRunsOnItsNode()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var (node, agent) = await ConnectedAsync(admin, "platform-upgrade", "linux-x64");
        await using var _ = agent;
        var both = await ImportAsync(admin, "1.0.0", linux: true);
        var windowsOnly = await ImportAsync(admin, "1.1.0", linux: false);
        Guid server;
        using (var created = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(node, both, "Linux check", null)))
        {
            await AccessScenario.EnsureSuccessAsync(created);
            server = (await created.Content.ReadFromJsonAsync<ServerDetails>(AccessScenario.Json, Ct))!.Server.Id;
        }

        var choices = (await admin.Http.GetFromJsonAsync<GameOption[]>(new Uri($"/api/v1/servers/{server}/game-options", UriKind.Relative),
            AccessScenario.Json, Ct))!;
        Assert.Equal(both, Assert.Single(choices, g => g.Key == "platform-check").Id);
        using var change = await admin.PostAsync($"/api/v1/servers/{server}/game", new ChangeGameRequest(windowsOnly));
        await Auth.SetupTests.AssertProblemAsync(change, HttpStatusCode.Conflict, "server.platform_unsupported");
        using var upgrade = await admin.PutAsync($"/api/v1/servers/{server}/template", new UpgradeTemplateRequest(windowsOnly));

        await Auth.SetupTests.AssertProblemAsync(upgrade, HttpStatusCode.Conflict, "server.platform_unsupported");
    }

    /// <summary>A game like the test one, under a key of its own (the test game's cannot be imported).</summary>
    private static async Task<Guid> ImportAsync(PanelClient admin, string version, bool linux, string key = "platform-check")
    {
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "games", "_test", "manifest.json"), Ct))!.AsObject();
        manifest["key"] = key;
        manifest["version"] = version;
        manifest["install"]!["steps"] = new JsonArray(new JsonObject { ["type"] = "ensureDirectory", ["path"] = "data" });
        if (!linux)
        {
            manifest["platforms"] = new JsonArray("windows-x64");
            manifest["runtime"]!.AsObject().Remove("linux-x64");
        }

        using var imported = await admin.PostAsync("/api/v1/templates", new TemplateContentRequest(manifest.ToJsonString()));
        await AccessScenario.EnsureSuccessAsync(imported);
        return (await imported.Content.ReadFromJsonAsync<TemplateDetails>(AccessScenario.Json, Ct))!.Template.Id;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Pulsar.slnx")))
        {
            directory = directory.Parent;
        }

        return directory!.FullName;
    }

    private async Task<(Guid Node, TestAgent Agent)> ConnectedAsync(PanelClient admin, string name, string? platform, string? without = null)
    {
        var node = await NodeApi.CreateAsync(admin, name);
        var agent = new TestAgent(factory) { HelloInventory = TestAgent.Inventory with { Platform = platform } };
        await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
        // Everything an agent of this version can do: only the platform tells the nodes apart.
        string[] capabilities = [.. typeof(AgentCapabilities).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!).Where(c => c != without)];
        await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, capabilities);
        await InProcessAgent.EventuallyAsync(async () => (await NodeApi.GetAsync(admin, node.Node.Id)).Node.Connected, "agent connected");
        return (node.Node.Id, agent);
    }

    private static async Task<TemplateView> TemplateAsync(PanelClient admin, string key)
    {
        var templates = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!;
        return templates.Last(t => t.Key == key);
    }
}
