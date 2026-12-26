using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pulsar.Api.Servers;
using Pulsar.Api.Tests.Infrastructure;
using Pulsar.Application.Abstractions;
using Pulsar.Application.Servers;
using Pulsar.Contracts;
using Pulsar.Domain.Access;
using Pulsar.Domain.Common;
using Pulsar.Domain.Servers;

namespace Pulsar.Api.Tests.Servers;

/// <summary>Importing a manifest is installing software on every node (docs/architecture/04): reviewed first, privileged.</summary>
public sealed class TemplateImportTests(PulsarApiFactory factory) : IClassFixture<PulsarApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [DatabaseFact]
    public async Task AManifestIsPreviewedImportedAndNeverReplaced()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var manifest = Manifest(m => m["key"] = "css-community");

        var preview = await PreviewAsync(admin, manifest);
        Assert.True(preview.Valid);
        Assert.False(preview.AlreadyImported);
        Assert.Null(preview.PreviousVersion);
        Assert.Equal("srcds.exe", preview.Details!.Capabilities.Executable);
        Assert.Equal([232330], preview.Details.Capabilities.SteamAppIds);
        Assert.Equal(["cstrike/cfg/server.cfg"], preview.Details.Capabilities.ConfigFiles);

        using (var imported = await admin.PostAsync("/api/v1/templates", new TemplateContentRequest(manifest)))
        {
            Assert.Equal(HttpStatusCode.Created, imported.StatusCode);
            var details = (await imported.Content.ReadFromJsonAsync<TemplateDetails>(AccessScenario.Json, Ct))!;
            Assert.Equal(Pulsar.Domain.Servers.TemplateSource.Imported, details.Template.Source);
        }

        using (var again = await admin.PostAsync("/api/v1/templates", new TemplateContentRequest(manifest.Replace("de_dust2", "de_inferno", StringComparison.Ordinal))))
        {
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode); // same key and version: templates never change
        }

        var bundled = (string)JsonNode.Parse(File.ReadAllText(GamePath("css")))!["version"]!;
        var next = Manifest(m =>
        {
            m["key"] = "css-community";
            m["version"] = GameServerTests.NextVersion(bundled);
            m["runtime"]!["windows-x64"]!["executable"] = "bin/srcds_x64.exe";
        });
        var nextPreview = await PreviewAsync(admin, next);
        Assert.Equal(bundled, nextPreview.PreviousVersion);
        Assert.True(nextPreview.BecomesOffered);
        Assert.Equal(["runtime"], nextPreview.ChangedSections);
        Assert.Equal([new TemplatePlatformOffer("windows-x64", bundled, true), new TemplatePlatformOffer("linux-x64", bundled, true)], nextPreview.Platforms);

        var templates = await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct);
        Assert.Contains(templates!, t => t.Key == "css-community" && t.Version == bundled);
    }

    /// <summary>
    /// Versions of one game can run on different platforms (2.0.0 on Windows, 1.5.0 on Linux): the preview answers per platform,
    /// as the picker does, and compares an import for Linux with what Linux nodes get.
    /// </summary>
    [DatabaseFact]
    public async Task ThePreviewAnswersPerPlatformWhenVersionsRunOnDifferentOnes()
    {
        using var admin = await factory.CreateAdminClientAsync();
        string OneVersion(string version, string platform) => Manifest(m =>
        {
            m["key"] = "css-split";
            m["version"] = version;
            m["platforms"] = new JsonArray(platform);
            m["runtime"]!.AsObject().Remove(platform == "linux-x64" ? "windows-x64" : "linux-x64");
        });
        foreach (var (version, platform) in new[] { ("2.0.0", "windows-x64"), ("1.5.0", "linux-x64") })
        {
            using var imported = await admin.PostAsync("/api/v1/templates", new TemplateContentRequest(OneVersion(version, platform)));
            Assert.Equal(HttpStatusCode.Created, imported.StatusCode);
        }

        var linux = await PreviewAsync(admin, OneVersion("1.6.0", "linux-x64"));
        Assert.True(linux.Valid, string.Join("; ", linux.Errors.Select(e => e.Message)));
        Assert.Equal([new TemplatePlatformOffer("linux-x64", "1.5.0", true)], linux.Platforms);
        Assert.Equal("1.5.0", linux.PreviousVersion);
        Assert.True(linux.BecomesOffered);

        var windows = await PreviewAsync(admin, OneVersion("1.6.0", "windows-x64"));
        Assert.Equal([new TemplatePlatformOffer("windows-x64", "2.0.0", false)], windows.Platforms);
        Assert.Equal("2.0.0", windows.PreviousVersion);
        Assert.False(windows.BecomesOffered);
    }

    /// <summary>
    /// Previewing a version that is already registered (the import is refused) announces nothing: no platform is offered or
    /// replaced, even for a draft that adds a platform; it only shows what differs from the registered copy.
    /// </summary>
    [DatabaseFact]
    public async Task APreviewOfARegisteredVersionAnnouncesNoNewAvailability()
    {
        using var admin = await factory.CreateAdminClientAsync();
        string Split(string version, string platform) => Manifest(m =>
        {
            m["key"] = "css-duplicate";
            m["version"] = version;
            m["platforms"] = new JsonArray(platform);
            m["runtime"]!.AsObject().Remove(platform == "linux-x64" ? "windows-x64" : "linux-x64");
        });
        using (var imported = await admin.PostAsync("/api/v1/templates", new TemplateContentRequest(Split("1.5.0", "linux-x64"))))
        {
            Assert.Equal(HttpStatusCode.Created, imported.StatusCode);
        }

        var same = await PreviewAsync(admin, Split("1.5.0", "linux-x64"));
        Assert.True(same.Valid);
        Assert.True(same.AlreadyImported);
        Assert.Empty(same.Platforms);
        Assert.False(same.BecomesOffered);
        Assert.Equal("1.5.0", same.PreviousVersion);
        Assert.Empty(same.ChangedSections);

        // The same version with another platform and another executable: still nothing offered, only the differences shown.
        var draft = Manifest(m =>
        {
            m["key"] = "css-duplicate";
            m["version"] = "1.5.0";
            m["runtime"]!["windows-x64"]!["executable"] = "bin/srcds_x64.exe";
        });
        var different = await PreviewAsync(admin, draft);
        Assert.True(different.AlreadyImported);
        Assert.Empty(different.Platforms);
        Assert.False(different.BecomesOffered);
        Assert.Equal("1.5.0", different.PreviousVersion);
        Assert.NotEmpty(different.ChangedSections);
    }

    [DatabaseFact]
    public async Task InvalidOrReservedManifestsAreRefused()
    {
        using var admin = await factory.CreateAdminClientAsync();

        var invalid = await PreviewAsync(admin, Manifest(m => m["install"] = JsonNode.Parse("""{"steps": [{"type": "run", "command": "cmd"}]}""")));
        Assert.False(invalid.Valid);
        Assert.NotEmpty(invalid.Errors);

        using var reserved = await admin.PostAsync("/api/v1/templates", new TemplateContentRequest(File.ReadAllText(GamePath("_test"))));
        Assert.Equal(HttpStatusCode.BadRequest, reserved.StatusCode);
        Assert.Contains("template.invalid", await reserved.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [DatabaseFact]
    public async Task ATemplateThisPanelNoLongerAcceptsIsRefusedNotAFailure()
    {
        using var admin = await factory.CreateAdminClientAsync();
        Guid template;
        using (var imported = await admin.PostAsync("/api/v1/templates", new TemplateContentRequest(Manifest(m => m["key"] = "css-stricter"))))
        {
            Assert.Equal(HttpStatusCode.Created, imported.StatusCode);
            template = (await imported.Content.ReadFromJsonAsync<TemplateDetails>(AccessScenario.Json, Ct))!.Template.Id;
        }

        var node = await NodeApi.CreateAsync(admin, "stricter-checks");
        Guid server;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IPulsarDbContext>();
            // Valid when imported; this panel's checks refuse it now (as a later, stricter validator would).
            var refused = Manifest(m =>
            {
                m["key"] = "css-stricter";
                m["install"] = JsonNode.Parse("""{"steps": [{"type": "run", "command": "cmd"}]}""");
            });
            await db.GameTemplates.Where(t => t.Id == new TemplateId(template)).ExecuteUpdateAsync(s => s.SetProperty(t => t.Content, refused), Ct);
            var row = Server.Create(new NodeId(node.Node.Id), new TemplateId(template), "Stricter", null, Server.NewShortId(), DateTimeOffset.UtcNow).Value;
            db.Servers.Add(row);
            await db.SaveChangesAsync(Ct);
            server = row.Id.Value;
        }

        foreach (var path in new[] { $"/api/v1/templates/{template}", $"/api/v1/servers/{server}/settings" })
        {
            using var response = await admin.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{path}: {(int)response.StatusCode} {body}");
            Assert.Contains("server.template_invalid", body, StringComparison.Ordinal);
        }

        await using var agent = await TemplateUpdateTests.ConnectedAgentAsync(factory, admin, "other-games");
        var other = await ServerApi.CreateAsync(admin, agent.Config!.NodeId, "Unaffected");
        var choices = (await admin.Http.GetFromJsonAsync<GameOption[]>(new Uri($"/api/v1/servers/{other.Server.Id}/game-options", UriKind.Relative),
            AccessScenario.Json, Ct))!;
        Assert.Contains(choices, g => g.Key == "css");
        Assert.DoesNotContain(choices, g => g.Id == template);
    }

    [DatabaseFact]
    public async Task OnlyTemplateManagersCanImport()
    {
        var access = await AccessScenario.CreateAsync(factory);
        using var creator = await access.SignedInWithAsync("creator", Permissions.Server.Create);

        using var preview = await creator.PostAsync("/api/v1/templates/preview", new TemplateContentRequest(Manifest(_ => { })));
        using var import = await creator.PostAsync("/api/v1/templates", new TemplateContentRequest(Manifest(_ => { })));

        Assert.Equal(HttpStatusCode.Forbidden, preview.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, import.StatusCode);
        using var convert = await creator.PostAsync("/api/v1/templates/convert-egg", new TemplateContentRequest(Egg));
        Assert.Equal(HttpStatusCode.Forbidden, convert.StatusCode);
    }

    private const string Egg = """
        {
          "meta": { "version": "PTDL_v2" }, "name": "Egg Game", "startup": "./server -port {{SERVER_PORT}}",
          "config": { "files": "{}", "startup": "{\"done\": \"Ready\"}", "stop": "^C" },
          "variables": [ { "name": "App", "env_variable": "SRCDS_APPID", "default_value": "232250", "rules": "required|numeric" } ]
        }
        """;

    [DatabaseFact]
    public async Task AnEggIsConvertedToADraftThatThePreviewThenChecksAndNothingIsStored()
    {
        using var admin = await factory.CreateAdminClientAsync();

        using var response = await admin.PostAsync("/api/v1/templates/convert-egg", new TemplateContentRequest(Egg));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var conversion = (await response.Content.ReadFromJsonAsync<EggConversionView>(AccessScenario.Json, Ct))!;
        Assert.Null(conversion.Error);
        Assert.Contains(conversion.Notes, n => n.Code == "script_not_run");

        var preview = await PreviewAsync(admin, conversion.Content!);
        Assert.True(preview.Valid);
        Assert.Equal([232250], preview.Details!.Capabilities.SteamAppIds);
        using var scope = factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<IPulsarDbContext>().GameTemplates.AnyAsync(t => t.Key == "egg-game-egg", Ct));

        using var refused = await admin.PostAsync("/api/v1/templates/convert-egg", new TemplateContentRequest("{\"not\": \"an egg\"}"));
        Assert.Equal("not_an_egg", (await refused.Content.ReadFromJsonAsync<EggConversionView>(AccessScenario.Json, Ct))!.Error);
    }

    [DatabaseFact]
    public async Task AGameWithJsonSettingsGoesOnlyToAgentsThatWriteThem()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var manifest = Manifest(m =>
        {
            m["key"] = "css-json";
            m.Remove("commands"); // only the JSON files tell the agents apart here
            m["configFiles"] = JsonNode.Parse("""
                [{ "path": "cstrike/cfg/pulsar.json", "format": "json", "mode": "patch", "set": { "/server/name": "{{var.hostname}}", "/server/slots": "{{var.maxPlayers}}" } }]
                """);
        });
        using (var imported = await admin.PostAsync("/api/v1/templates", new TemplateContentRequest(manifest)))
        {
            Assert.Equal(HttpStatusCode.Created, imported.StatusCode);
        }

        var template = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!
            .Single(t => t.Key == "css-json");

        // An agent of 1.0.5 or 1.0.6 reads the game settings but not JSON files: it would refuse the manifest at the start.
        foreach (var (name, capabilities, refused) in new[]
        {
            ("json-old", new[] { AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings }, true),
            ("json-new", new[] { AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats }, false),
        })
        {
            var node = await NodeApi.CreateAsync(admin, name);
            await using var agent = new TestAgent(factory);
            await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
            await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, capabilities);

            using var response = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(node.Node.Id, template.Id, "Json", null));

            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Equal(refused, body.Contains("server.template_unsupported", StringComparison.Ordinal));
        }
    }

    [DatabaseFact]
    public async Task MinecraftBedrockGoesOnlyToAgentsThatInstallIt()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var template = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!
            .Single(t => t.Key == "minecraft-bedrock");

        // An agent before 1.0.8, or one that cannot check Microsoft's signature, would fail its install.
        foreach (var (name, capabilities, refused) in new[]
        {
            ("bedrock-old", new[] { AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats,
                AgentCapabilities.ManifestCommands }, true),
            ("bedrock-no-rules", new[] { AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats,
                AgentCapabilities.MinecraftBedrock, AgentCapabilities.ManifestCommands, AgentCapabilities.PlayerCommands }, true), // 1.1.1: game rules
            // 1.2.0: its backups ask save query until the files are ready; an older agent would wait for an answer never given.
            ("bedrock-no-poll", new[] { AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats,
                AgentCapabilities.MinecraftBedrock, AgentCapabilities.ManifestCommands, AgentCapabilities.PlayerCommands, AgentCapabilities.ReadyCommands }, true),
            ("bedrock-new", new[] { AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats,
                AgentCapabilities.MinecraftBedrock, AgentCapabilities.ManifestCommands, AgentCapabilities.PlayerCommands, AgentCapabilities.ReadyCommands,
                AgentCapabilities.SavePoll }, false),
        })
        {
            var node = await NodeApi.CreateAsync(admin, name);
            await using var agent = new TestAgent(factory);
            await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
            await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, capabilities);

            using var response = await admin.PostAsync("/api/v1/servers",
                new CreateServerRequest(node.Node.Id, template.Id, "Bedrock", null, new Dictionary<string, string?> { ["eula"] = "accepted" }));

            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Equal(refused, body.Contains("server.template_unsupported", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// 1.2.0: Space Engineers' administrators are a variable that lists plain values, Vintage Story and Factorio come from
    /// the games' own sites, Satisfactory is run through its API, Barotrauma's settings are XML attributes and Core Keeper
    /// is stopped by closing its window: older agents refuse them.
    /// </summary>
    [DatabaseTheory]
    [InlineData("space-engineers", AgentCapabilities.ListVariables)]
    [InlineData("vintage-story", AgentCapabilities.VintageStory)]
    [InlineData("factorio", AgentCapabilities.Factorio)]
    [InlineData("satisfactory", AgentCapabilities.SatisfactoryApi)]
    [InlineData("barotrauma", AgentCapabilities.XmlAttributes)]
    [InlineData("core-keeper", AgentCapabilities.CloseWindow)]
    [InlineData("empyrion", AgentCapabilities.YamlSections)]
    [InlineData("myth-of-empires", AgentCapabilities.PrivatePaths)]
    [InlineData("mindustry", AgentCapabilities.JavaRuntime)]
    [InlineData("mindustry", AgentCapabilities.GitHubReleaseFile)]
    [InlineData("openttd", AgentCapabilities.Download)]
    public async Task ANewerTemplateGoesOnlyToAgentsThatReadIt(string key, string capability)
    {
        // One game can need two capabilities (Mindustry): each case has its own nodes.
        static string Node(string capability) => capability.Replace('.', '-').Replace('_', '-');

        using var admin = await factory.CreateAdminClientAsync();
        var template = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!
            .Single(t => t.Key == key && t.Source == TemplateSource.Bundled);
        string[] all = [.. typeof(AgentCapabilities).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!)];

        foreach (var (name, capabilities, refused) in new[]
        {
            ($"{key}-{Node(capability)}-old", all.Where(c => c != capability).ToArray(), true),
            ($"{key}-{Node(capability)}-new", all, false),
        })
        {
            var node = await NodeApi.CreateAsync(admin, name);
            // A Linux-only game (Factorio's server) on a Linux node, so only the capability can refuse it.
            await using var agent = new TestAgent(factory)
            {
                HelloInventory = template.Platforms.Contains("windows-x64") ? TestAgent.Inventory : TestAgent.Inventory with { Platform = "linux-x64" },
            };
            await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
            await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, capabilities);

            using var response = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(node.Node.Id, template.Id, "Space", null, null));

            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Equal(refused, body.Contains("server.template_unsupported", StringComparison.Ordinal));
        }
    }

    [DatabaseFact]
    public async Task AGameWithCommandsForItsPlayersGoesOnlyToAgentsThatReadThem()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var template = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!
            .Single(t => t.Key == "css");

        // An agent before 1.0.9 refuses a manifest with a "commands" section at the start, one before 1.0.11 its commands for one player.
        foreach (var (name, capabilities, refused) in new[]
        {
            ("commands-old", new[] { AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats }, true),
            ("commands-no-players", new[] { AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats,
                AgentCapabilities.ManifestCommands }, true),
            // The bundled template's SourceMod keeps its settings (1.1.0): an agent of today announces that too.
            ("commands-new", new[] { AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats,
                AgentCapabilities.ManifestCommands, AgentCapabilities.PlayerCommands, AgentCapabilities.AddonKeep }, false),
        })
        {
            var node = await NodeApi.CreateAsync(admin, name);
            await using var agent = new TestAgent(factory);
            await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
            await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, capabilities);

            using var response = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(node.Node.Id, template.Id, "Commands", null));

            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Equal(refused, body.Contains("server.template_unsupported", StringComparison.Ordinal));
        }
    }

    [DatabaseFact]
    public async Task AGameStoppedWithCtrlCThroughPipesGoesOnlyToAgentsThatSendIt()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var template = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!
            .Single(t => t.Key == "abiotic-factor");

        // An agent before 1.0.12 refuses Ctrl+C for a game run with pipes (its Unreal Engine server opens a console of its own).
        string[] older = [AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats];
        foreach (var (name, capabilities, refused) in new[]
        {
            ("pipes-ctrl-c-old", older, true),
            ("pipes-ctrl-c-new", [.. older, AgentCapabilities.PipesCtrlC], false),
        })
        {
            var node = await NodeApi.CreateAsync(admin, name);
            await using var agent = new TestAgent(factory);
            await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
            await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, capabilities);

            using var response = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(node.Node.Id, template.Id, "Abiotic", null));

            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Equal(refused, body.Contains("server.template_unsupported", StringComparison.Ordinal));
        }
    }

    [DatabaseFact]
    public async Task ScpslWithItsPluginsInItsFolderGoesOnlyToAgentsThatKeepThemThere()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var template = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!
            .Where(t => t.Key == "scpsl").OrderByDescending(t => Version.Parse(t.Version)).First();

        // Before 1.0.12 an agent would start it with its account's AppData (where LabAPI looks) and could not unpack EXILED.
        string[] older = [AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats];
        foreach (var (name, capabilities, refused) in new[]
        {
            ("scpsl-old", older, true),
            ("scpsl-no-tar", [.. older, AgentCapabilities.UserProfile], true),
            ("scpsl-new", [.. older, AgentCapabilities.UserProfile, AgentCapabilities.TarAddons], false),
        })
        {
            var node = await NodeApi.CreateAsync(admin, name);
            await using var agent = new TestAgent(factory);
            await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
            await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, capabilities);

            using var response = await admin.PostAsync("/api/v1/servers",
                new CreateServerRequest(node.Node.Id, template.Id, "Scpsl", null, new Dictionary<string, string?> { ["eula"] = "accepted" }));

            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Equal(refused, body.Contains("server.template_unsupported", StringComparison.Ordinal));
        }
    }

    [DatabaseFact]
    public async Task TerrariaFromAReleaseWithItsRuntimeGoesOnlyToAgentsThatInstallBoth()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var template = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!
            .Where(t => t.Key == "terraria").OrderByDescending(t => Version.Parse(t.Version)).First();

        // Before 1.0.12 an agent knows neither install step, and would start TShock on whatever .NET the node has.
        string[] older = [AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats, AgentCapabilities.ManifestCommands,
            AgentCapabilities.PlayerCommands];
        foreach (var (name, capabilities, refused) in new[]
        {
            ("terraria-old", older, true),
            ("terraria-no-runtime", [.. older, AgentCapabilities.GitHubReleaseInstall], true),
            ("terraria-no-release", [.. older, AgentCapabilities.DotnetRuntime], true),
            ("terraria-new", [.. older, AgentCapabilities.GitHubReleaseInstall, AgentCapabilities.DotnetRuntime], false),
        })
        {
            var node = await NodeApi.CreateAsync(admin, name);
            await using var agent = new TestAgent(factory);
            await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
            await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, capabilities);

            using var response = await admin.PostAsync("/api/v1/servers",
                new CreateServerRequest(node.Node.Id, template.Id, "Terraria", null, new Dictionary<string, string?>()));

            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Equal(refused, body.Contains("server.template_unsupported", StringComparison.Ordinal));
        }
    }

    [DatabaseFact]
    public async Task Ao2027GoesOnlyToAgentsThatReserveItsWebPortAndKeepItsSettings()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var template = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!
            .Single(t => t.Key == "ao2027" && t.Source == TemplateSource.Bundled);

        // Before 1.0.35 an agent would run the game answering on the node only, and an update would put back Server.ini's defaults;
        // before 1.0.37 it would refuse the manifest's database section (template 1.0.1); before 1.0.42 its players' query (template 1.0.4); before 1.0.43 the game's own updater (template 1.0.5).
        string[] older = [AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats, AgentCapabilities.ManifestCommands,
            AgentCapabilities.PlayerCommands, AgentCapabilities.GitHubReleaseInstall];
        foreach (var (name, capabilities, refused) in new[]
        {
            ("ao2027-old", older, true),
            ("ao2027-no-keep", [.. older, AgentCapabilities.HttpUrls, AgentCapabilities.GameDatabase, AgentCapabilities.CoverAoQuery, AgentCapabilities.ReleaseUpdater], true),
            ("ao2027-no-urls", [.. older, AgentCapabilities.ReleaseKeep, AgentCapabilities.GameDatabase, AgentCapabilities.CoverAoQuery, AgentCapabilities.ReleaseUpdater], true),
            ("ao2027-no-database", [.. older, AgentCapabilities.HttpUrls, AgentCapabilities.ReleaseKeep, AgentCapabilities.CoverAoQuery, AgentCapabilities.ReleaseUpdater], true),
            ("ao2027-no-query", [.. older, AgentCapabilities.HttpUrls, AgentCapabilities.ReleaseKeep, AgentCapabilities.GameDatabase, AgentCapabilities.ReleaseUpdater], true),
            ("ao2027-no-updater", [.. older, AgentCapabilities.HttpUrls, AgentCapabilities.ReleaseKeep, AgentCapabilities.GameDatabase, AgentCapabilities.CoverAoQuery], true),
            ("ao2027-new", [.. older, AgentCapabilities.HttpUrls, AgentCapabilities.ReleaseKeep, AgentCapabilities.GameDatabase, AgentCapabilities.CoverAoQuery, AgentCapabilities.ReleaseUpdater], false),
        })
        {
            var node = await NodeApi.CreateAsync(admin, name);
            await using var agent = new TestAgent(factory);
            await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
            await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, capabilities);

            using var response = await admin.PostAsync("/api/v1/servers",
                new CreateServerRequest(node.Node.Id, template.Id, "AO2027", null, new Dictionary<string, string?>()));

            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Equal(refused, body.Contains("server.template_unsupported", StringComparison.Ordinal));
        }
    }

    [DatabaseFact]
    public async Task AWebPortIsNeverOnANumberAnotherServerHasOnAnyAddress()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var template = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!
            .Single(t => t.Key == "ao2027" && t.Source == TemplateSource.Bundled);
        var node = await NodeApi.CreateAsync(admin, "ao2027-two-addresses");
        await using var agent = new TestAgent(factory);
        await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
        await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, [AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings,
            AgentCapabilities.MoreConfigFormats, AgentCapabilities.ManifestCommands, AgentCapabilities.PlayerCommands, AgentCapabilities.GitHubReleaseInstall,
            AgentCapabilities.HttpUrls, AgentCapabilities.ReleaseKeep, AgentCapabilities.GameDatabase, AgentCapabilities.CoverAoQuery, AgentCapabilities.ReleaseUpdater]);
        await GameServerTests.AllocateAsync(admin, node.Node.Id, "192.168.1.5", "7666-7669");
        await GameServerTests.AllocateAsync(admin, node.Node.Id, "192.168.1.6", "7666-7669");

        using (var first = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(node.Node.Id, template.Id, "AO2027 one", null)))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        // The other address has the same numbers free, but its web port would be 7669, which the first game takes on every
        // address (http://+:7669/).
        using (var second = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(node.Node.Id, template.Id, "AO2027 two", null)))
        {
            await Auth.SetupTests.AssertProblemAsync(second, HttpStatusCode.Conflict, ServerErrors.NoFreeAllocation.Code);
        }

        await GameServerTests.AllocateAsync(admin, node.Node.Id, "192.168.1.6", "7676-7679");
        using (var other = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(node.Node.Id, template.Id, "AO2027 two", null)))
        {
            Assert.Equal(HttpStatusCode.Created, other.StatusCode);
            var created = await other.Content.ReadFromJsonAsync<ServerDetails>(AccessScenario.Json, Ct);
            Assert.Equal(7679, created!.Ports.Single(p => p.Name == "game").Port);
        }
    }

    [DatabaseFact]
    public async Task MinecraftWithServerTypesGoesOnlyToAgentsThatInstallThem()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var template = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!
            .Single(t => t.Key == "minecraft" && t.Source == TemplateSource.Bundled);

        // An agent before 1.0.9 would install Mojang's server whatever the type, and start it with an empty jar name.
        string[] older = [AgentCapabilities.ProvisionServer, AgentCapabilities.GameSettings, AgentCapabilities.MoreConfigFormats, AgentCapabilities.ManifestCommands,
            AgentCapabilities.PlayerCommands];
        // Its mod catalog and its modpacks (also 1.0.9) are what an agent that does not install them would not read.
        foreach (var (name, capabilities, refused) in new[]
        {
            ("types-old", older, true),
            ("types-no-mods", [.. older, AgentCapabilities.MinecraftTypes], true),
            ("types-no-packs", [.. older, AgentCapabilities.MinecraftTypes, AgentCapabilities.ChangeMods], true),
            ("types-no-rules", [.. older, AgentCapabilities.MinecraftTypes, AgentCapabilities.ChangeMods, AgentCapabilities.InstallModpack], true),
            // 1.1.1: game rules sent once the game is ready, and Folia among the types.
            ("types-no-folia", [.. older, AgentCapabilities.MinecraftTypes, AgentCapabilities.ChangeMods, AgentCapabilities.InstallModpack,
                AgentCapabilities.ReadyCommands], true),
            ("types-new", [.. older, AgentCapabilities.MinecraftTypes, AgentCapabilities.ChangeMods, AgentCapabilities.InstallModpack,
                AgentCapabilities.ReadyCommands, AgentCapabilities.MinecraftFolia], false),
        })
        {
            var node = await NodeApi.CreateAsync(admin, name);
            await using var agent = new TestAgent(factory);
            await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
            await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, capabilities);

            using var response = await admin.PostAsync("/api/v1/servers",
                new CreateServerRequest(node.Node.Id, template.Id, "Paper", null, new Dictionary<string, string?> { ["eula"] = "accepted", ["serverType"] = "paper" }));

            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.Equal(refused, body.Contains("server.template_unsupported", StringComparison.Ordinal));
        }
    }

    [DatabaseFact]
    public async Task ModsFromUmodThunderstoreCatalogListsAndGoldSrcRconGoOnlyToAgentsThatReadThem()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var templates = (await admin.Http.GetFromJsonAsync<List<TemplateView>>(new Uri("/api/v1/templates", UriKind.Relative), AccessScenario.Json, Ct))!
            .Where(t => t.Source == TemplateSource.Bundled).ToList();

        // Everything the current agent announces; an agent before 1.0.14 lacks the one its game's mods need, one before 1.0.15
        // GoldSrc's RCON, one before 1.0.25 (or one that cannot check Valve's signature) the copy of Steam's client libraries,
        // one before 1.0.42 AO 2027's players' query, one before 1.0.43 its own updater, one before 1.0.44 CS2's console written where Metamod puts it.
        string[] all = [.. typeof(AgentCapabilities).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!)];
        foreach (var (game, capability, values) in new[]
        {
            ("rust", AgentCapabilities.UmodPlugins, new Dictionary<string, string?>()),
            ("valheim", AgentCapabilities.ThunderstorePackages, new Dictionary<string, string?> { ["password"] = "secret1" }),
            ("ark-sa", AgentCapabilities.CatalogLists, new Dictionary<string, string?>()),
            ("arma-reforger", AgentCapabilities.CatalogLists, new Dictionary<string, string?>()),
            ("cs16", AgentCapabilities.GoldSrcRcon, new Dictionary<string, string?>()),
            ("hldm", AgentCapabilities.GoldSrcRcon, new Dictionary<string, string?>()),
            ("cs2", AgentCapabilities.SteamClient, new Dictionary<string, string?>()),
            ("cs2", AgentCapabilities.OtherLogFiles, new Dictionary<string, string?>()),
            ("ao2027", AgentCapabilities.CoverAoQuery, new Dictionary<string, string?>()),
            ("ao2027", AgentCapabilities.ReleaseUpdater, new Dictionary<string, string?>()),
        })
        {
            var template = templates.Single(t => t.Key == game);
            foreach (var refused in new[] { true, false })
            {
                var node = await NodeApi.CreateAsync(admin, $"{game}-{capability.Replace('.', '-').Replace('_', '-')}-{(refused ? "without" : "with")}");
                await using var agent = new TestAgent(factory);
                await agent.EnrollAsync(node.Enrollment.Token, node.Enrollment.PanelKeyFingerprint);
                await agent.ConnectAsync((await agent.AuthenticateAsync()).AccessToken, [.. all.Where(c => !refused || c != capability)]);

                using var response = await admin.PostAsync("/api/v1/servers", new CreateServerRequest(node.Node.Id, template.Id, game, null, values));

                var body = await response.Content.ReadAsStringAsync(Ct);
                Assert.True(refused == body.Contains("server.template_unsupported", StringComparison.Ordinal), $"{game}, refused {refused}: {body}");
            }
        }
    }

    [DatabaseFact]
    public async Task ATemplateWhoseLinuxServerIsAnotherAppListsBothApps()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var soulmask = JsonNode.Parse(File.ReadAllText(GamePath("soulmask")))!.AsObject();
        soulmask["key"] = "soulmask-community";

        var preview = await PreviewAsync(admin, soulmask.ToJsonString());

        Assert.True(preview.Valid);
        Assert.Equal([3017310, 3017300], preview.Details!.Capabilities.SteamAppIds);
    }

    /// <summary>
    /// What an administrator reads before trusting someone's template (docs/architecture/04, "Trust model"): every program
    /// it starts, everywhere it downloads from and every command it sends by itself, not only its first platform's program
    /// and its Steam apps (audit of 1.1.4).
    /// </summary>
    [DatabaseFact]
    public async Task ThePreviewNamesEveryProgramDownloadAndCommandOfTheTemplate()
    {
        using var admin = await factory.CreateAdminClientAsync();
        var terraria = JsonNode.Parse(File.ReadAllText(GamePath("terraria")))!.AsObject();
        terraria["key"] = "terraria-community";
        terraria["install"]!["steps"]![0]!["repo"] = "someone/their-fork";
        terraria["update"]!["steps"]![0]!["updater"] = JsonNode.Parse("""{"executable": "Updater.exe", "arguments": ["{{release.file}}"]}""");
        terraria["ports"]![0]!["http"] = true;

        var preview = await PreviewAsync(admin, terraria.ToJsonString());
        Assert.True(preview.Valid, string.Join("; ", preview.Errors.Select(e => e.ToString())));
        var capabilities = preview.Details!.Capabilities;

        Assert.Equal(["windows-x64: TShock.Server.exe", "linux-x64: TShock.Server", "Updater.exe"], capabilities.Programs);
        Assert.Equal(["github.com/someone/their-fork", ".NET runtime 9.0 (Microsoft)", "github.com/Pryaxis/TShock"], capabilities.Downloads);
        Assert.Equal(["exit", "save", "say {{message}}", "/kick \"{{player}}\"", "/ban add \"{{player}}\""], capabilities.Commands);
        Assert.Equal([terraria["ports"]![0]!["name"]!.GetValue<string>()], capabilities.HttpPorts);

        var minecraft = JsonNode.Parse(File.ReadAllText(GamePath("minecraft")))!.AsObject();
        minecraft["key"] = "minecraft-community";
        capabilities = (await PreviewAsync(admin, minecraft.ToJsonString())).Details!.Capabilities;

        Assert.Contains(capabilities.Downloads!, d => d.StartsWith("Minecraft: Java Edition", StringComparison.Ordinal));
        Assert.Contains("gamerule pvp {{var.pvp}}", capabilities.Commands!);
        Assert.Contains("save-all flush", capabilities.Commands!);

        var cs16 = JsonNode.Parse(File.ReadAllText(GamePath("cs16")))!.AsObject();
        cs16["key"] = "cs16-community";
        Assert.Equal(["cstrike/logs"], (await PreviewAsync(admin, cs16.ToJsonString())).Details!.Capabilities.PrivatePaths);
    }

    private static async Task<TemplateImportPreview> PreviewAsync(PanelClient client, string content)
    {
        using var response = await client.PostAsync("/api/v1/templates/preview", new TemplateContentRequest(content));
        await AccessScenario.EnsureSuccessAsync(response);
        return (await response.Content.ReadFromJsonAsync<TemplateImportPreview>(AccessScenario.Json, Ct))!;
    }

    private static string Manifest(Action<JsonObject> change)
    {
        var manifest = JsonNode.Parse(File.ReadAllText(GamePath("css")))!.AsObject();
        // Its addons (Metamod:Source and SourceMod, 1.1.0) ask agents for features of their own: what a test compares
        // agents for is what it adds.
        manifest.Remove("addons");
        change(manifest);
        return manifest.ToJsonString();
    }

    private static string GamePath(string game)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Pulsar.slnx")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory!.FullName, "games", game, "manifest.json");
    }
}
