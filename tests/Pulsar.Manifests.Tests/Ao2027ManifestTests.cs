using System.Text.Json.Nodes;

namespace Pulsar.Manifests.Tests;

/// <summary>
/// AO2027 (Pulsar 1.0.35): a server installed from its GitHub release whose Server.ini an update keeps, its four ports
/// following the base one, and the web port it takes with Windows' HTTP Server API, reserved by the agent.
/// </summary>
public sealed class Ao2027ManifestTests
{
    [Fact]
    public void TheReleaseKeepsServerIniAndTheWebPortIsReserved()
    {
        var manifest = TestManifests.Load("ao2027");
        var release = manifest.Install!.Steps.OfType<GitHubReleaseStep>().Single();

        Assert.Equal("Ayrton09/AO-2027", release.Repo);
        Assert.Equal(release.Repo, manifest.Update!.Steps.OfType<GitHubReleaseStep>().Single().Repo);
        Assert.Equal(["CoverAO-win-x64/Server.ini"], release.KeepList);
        Assert.Equal(release.KeepList, manifest.Update!.Steps.OfType<GitHubReleaseStep>().Single().KeepList);
        Assert.Equal(["game"], manifest.PortList.Where(p => p.Http).Select(p => p.Name));
        Assert.True(ManifestFeatures.UsesHttpUrls(manifest));
        Assert.True(ManifestFeatures.UsesReleaseKeep(manifest));
        Assert.False(ManifestFeatures.UsesHttpUrls(TestManifests.Load("terraria")));
        Assert.False(ManifestFeatures.UsesReleaseKeep(TestManifests.Load("terraria")));
    }

    [Fact]
    public void ThePortsFollowTheBaseOneAndOnlyTheWebClientsIsOpen()
    {
        var manifest = TestManifests.Load("ao2027");
        var plan = LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, new ServerBinding("abcd1234", new Dictionary<string, string?>(),
            new Dictionary<string, PortAssignment>
            {
                ["base"] = new(PortAssignment.AnyAddress, 7700),
                ["websocket"] = new(PortAssignment.AnyAddress, 7701),
                ["admin"] = new(PortAssignment.AnyAddress, 7702),
                ["game"] = new(PortAssignment.AnyAddress, 7703),
            }, RconPassword: new string('r', 32), Directory: "D:/servers/abcd1234"));

        var open = Assert.Single(plan.Ports);
        Assert.Equal(("game", 7703, true), (open.Name, open.Port, open.Http));
        var ini = Assert.Single(plan.ConfigFiles);
        Assert.Equal(("CoverAO-win-x64/Server.ini", "INIT"), (ini.Path, ini.Section));
        Assert.Contains(ini.Entries, e => e.Key == "StartPort" && e.Value == "7700");
        Assert.DoesNotContain(ini.Entries, e => e.Key == "Nombre"); // left empty: Server.ini keeps its own
        Assert.Equal(new QueryEndpoint(QueryProtocol.CoverAo, PortAssignment.AnyAddress, 7703), plan.Query); // the app's port
    }

    [Theory]
    [InlineData("Tierras del Sur ⚔", null)]
    [InlineData("1234567890123456789012345678901234567890", null)]
    [InlineData("12345678901234567890123456789012345678901", "At most 40 characters.")] // the game cuts at 40
    [InlineData("El \"Sur\"", "Does not match the allowed format.")] // the file's writer takes no quotes
    [InlineData("C:\\Sur", "Does not match the allowed format.")] // nor backslashes
    [InlineData("Sur\nMaxUsers=1", "Control characters are not allowed.")] // never a second line in Server.ini
    public void TheServersNameIsWrittenAsTheGameReadsIt(string name, string? error)
    {
        var manifest = TestManifests.Load("ao2027");
        var variable = manifest.VariableList.Single(v => v.Key == "serverName");

        Assert.Equal(error, VariableValues.Check(variable, name));
        var ini = Assert.Single(manifest.ConfigFileList);
        Assert.Equal("{{var.serverName}}", ini.Set["Nombre"]);
        Assert.Contains("Nombre", ini.KeepIfEmpty!);
    }

    /// <summary>The game's hosting guide asks for these behind a reverse proxy; each is one line of Server.ini's [INIT].</summary>
    [Theory]
    [InlineData("trustedProxy", "ProxyDeConfianza", "127.0.0.1,::1", null)]
    [InlineData("trustedProxy", "ProxyDeConfianza", "192.168.0.49", null)]
    [InlineData("trustedProxy", "ProxyDeConfianza", "127.0.0.1\nPaginaPublica=0", "Control characters are not allowed.")]
    [InlineData("trustedProxy", "ProxyDeConfianza", "127.0.0.1, ::1", "Does not match the allowed format.")]
    [InlineData("allowedOrigins", "OrigenesPermitidos", "ao2027.duckdns.org,https://juego.example.com", null)]
    [InlineData("allowedOrigins", "OrigenesPermitidos", "a;b", "Does not match the allowed format.")]
    [InlineData("publicPage", "PaginaPublica", "0", null)]
    [InlineData("publicPage", "PaginaPublica", "2", "Not one of the options.")]
    public void ItsReverseProxySettingsAreWrittenAsTheGameReadsThem(string key, string iniKey, string value, string? error)
    {
        var manifest = TestManifests.Load("ao2027");
        var variable = manifest.VariableList.Single(v => v.Key == key);

        Assert.Equal(error, VariableValues.Check(variable, value));
        var ini = Assert.Single(manifest.ConfigFileList);
        Assert.Equal($"{{{{var.{key}}}}}", ini.Set[iniKey]);
        Assert.Contains(iniKey, ini.KeepIfEmpty!);
        Assert.Null(variable.Default); // left empty, the file keeps its own
    }

    [Fact]
    public void ItsPlayersAreAskedOverHttpByANewerAgent()
    {
        var manifest = TestManifests.Load("ao2027");

        Assert.Equal(new QueryDefinition(QueryProtocol.CoverAo, "game"), manifest.Query);
        Assert.True(ManifestFeatures.UsesCoverAoQuery(manifest));
        Assert.False(ManifestFeatures.UsesCoverAoQuery(TestManifests.Load("minecraft")));
    }

    [Fact]
    public void AnUpdateGoesThroughTheGamesOwnUpdaterOnAnewerAgent()
    {
        var manifest = TestManifests.Load("ao2027");

        Assert.Null(manifest.Install!.Steps.OfType<GitHubReleaseStep>().Single().Updater); // an install unpacks
        var updater = manifest.Update!.Steps.OfType<GitHubReleaseStep>().Single().Updater!;
        Assert.Equal("CoverAO-win-x64/CoverAO.Server.exe", updater.Executable);
        Assert.Equal(["actualizar", "--desde", ReleaseUpdater.ReleaseFile], updater.Arguments);
        Assert.True(ManifestFeatures.UsesReleaseUpdater(manifest));
        Assert.False(ManifestFeatures.UsesReleaseUpdater(TestManifests.Load("terraria")));
    }

    [Theory]
    [InlineData("""{ "executable": "CoverAO-win-x64/Actualizar.bat", "arguments": ["{{release.file}}"] }""", "update.steps[0].updater.executable")]
    [InlineData("""{ "executable": "../CoverAO.Server.exe", "arguments": ["{{release.file}}"] }""", "update.steps[0].updater.executable")]
    [InlineData("""{ "executable": ".pulsar/x.exe", "arguments": ["{{release.file}}"] }""", "update.steps[0].updater.executable")]
    [InlineData("""{ "executable": "CoverAO-win-x64/CoverAO.Server.exe", "arguments": ["actualizar"] }""", "update.steps[0].updater.arguments")]
    [InlineData("""{ "executable": "CoverAO-win-x64/CoverAO.Server.exe", "arguments": ["{{release.file}}", "{{release.file}}"] }""", "update.steps[0].updater.arguments")]
    [InlineData("""{ "executable": "CoverAO-win-x64/CoverAO.Server.exe", "arguments": ["{{release.file}}", "{{var.x}}"] }""", "update.steps[0].updater.arguments[1]")]
    [InlineData("""{ "executable": "CoverAO-win-x64/CoverAO.Server.exe", "arguments": ["{{release.file}}", "a\"b"] }""", "update.steps[0].updater.arguments[1]")]
    [InlineData("""{ "executable": "CoverAO-win-x64/CoverAO.Server.exe", "arguments": [] }""", "update.steps[0].updater.arguments")]
    public void TheUpdaterIsAProgramOfTheReleaseGivenTheDownloadOnce(string updater, string path)
    {
        var errors = TestManifests.Errors(TestManifests.Change("ao2027", m => m["update"]!["steps"]![0]!["updater"] = JsonNode.Parse(updater)));

        Assert.Contains(errors, e => e.Path == path);
    }

    [Fact]
    public void AnInstallHasNoUpdater()
    {
        var errors = TestManifests.Errors(TestManifests.Change("ao2027", m => m["install"]!["steps"]![0]!["updater"] =
            JsonNode.Parse("""{ "executable": "CoverAO-win-x64/CoverAO.Server.exe", "arguments": ["actualizar", "--desde", "{{release.file}}"] }""")));

        Assert.Contains(errors, e => e.Path == "install.steps[0].updater");
    }

    [Fact]
    public void AnHttpPortListensOverTcp()
    {
        var errors = TestManifests.Errors(TestManifests.Change("ao2027", m => m["ports"]![3]!["protocols"] = new JsonArray("udp")));

        Assert.Contains(errors, e => e.Path == "ports[3].http");
    }

    [Theory]
    [InlineData("""[]""")]
    [InlineData("""["CoverAO-win-x64/Server.ini", "coverao-win-x64/server.ini"]""")]
    [InlineData("""["../Server.ini"]""")]
    [InlineData("""[".pulsar/releases/x.json"]""")]
    public void KeptFilesAreFilesOfTheServersFolderOnce(string keep)
    {
        var errors = TestManifests.Errors(TestManifests.Change("ao2027", m => m["install"]!["steps"]![0]!["keep"] = JsonNode.Parse(keep)));

        Assert.Contains(errors, e => e.Path.StartsWith("install.steps[0].keep", StringComparison.Ordinal));
    }

    [Fact]
    public void AKeptFileIsInsideTheStepsTarget()
    {
        var errors = TestManifests.Errors(TestManifests.Change("ao2027", m => m["install"]!["steps"]![0]!["target"] = "server"));

        Assert.Contains(errors, e => e.Path == "install.steps[0].keep[0]");
    }

    [Fact]
    public void AtMostSixteenFilesAreKept()
    {
        var many = new JsonArray([.. Enumerable.Range(0, GitHubReleaseStep.MaxKeep + 1).Select(i => JsonValue.Create($"CoverAO-win-x64/file{i}.ini"))]);

        var errors = TestManifests.Errors(TestManifests.Change("ao2027", m => m["install"]!["steps"]![0]!["keep"] = many));

        Assert.Contains(errors, e => e.Path == "install.steps[0].keep");
    }

    [Fact]
    public void AGivenDatabaseReachesTheGameThroughItsEnvironmentOnly()
    {
        var manifest = TestManifests.Load("ao2027");
        Assert.Equal("postgres", manifest.Database!.Engine);
        Assert.True(ManifestFeatures.UsesGameDatabase(manifest));
        Assert.False(ManifestFeatures.UsesGameDatabase(TestManifests.Load("terraria")));
        var ports = new Dictionary<string, PortAssignment>
        {
            ["base"] = new(PortAssignment.AnyAddress, 7700),
            ["websocket"] = new(PortAssignment.AnyAddress, 7701),
            ["admin"] = new(PortAssignment.AnyAddress, 7702),
            ["game"] = new(PortAssignment.AnyAddress, 7703),
        };
        var binding = new ServerBinding("abcd1234", new Dictionary<string, string?>(), ports, Directory: "D:/servers/abcd1234");

        // Without one, the game keeps its own files: nothing about a database.
        var own = LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64, binding);
        Assert.DoesNotContain(own.Environment.Keys, k => k.StartsWith("COVERAO_BASEDEDATOS", StringComparison.Ordinal));

        const string Password = "Pw7GameDatabase24chars0";
        var given = LaunchPlanRenderer.Render(manifest, ManifestValidator.WindowsX64,
            binding with { Database = new GameDatabaseBinding("127.0.0.1", 5432, "sabcd1234_game", "sabcd1234_game", Password) });
        Assert.Equal("postgres", given.Environment["COVERAO_BASEDEDATOS_TIPO"]);
        Assert.Equal("127.0.0.1", given.Environment["COVERAO_BASEDEDATOS_SERVIDOR"]);
        Assert.Equal("5432", given.Environment["COVERAO_BASEDEDATOS_PUERTO"]);
        Assert.Equal("sabcd1234_game", given.Environment["COVERAO_BASEDEDATOS_BASE"]);
        Assert.Equal("sabcd1234_game", given.Environment["COVERAO_BASEDEDATOS_USUARIO"]);
        Assert.Equal(Password, given.Environment["COVERAO_BASEDEDATOS_CLAVE"]);
        // Not in its files, its arguments or the console.
        Assert.DoesNotContain(given.ConfigFiles.SelectMany(f => f.Entries), e => e.Value.Contains(Password, StringComparison.Ordinal));
        Assert.DoesNotContain(given.Arguments, a => a.Contains(Password, StringComparison.Ordinal));
        Assert.Contains(Password, given.Secrets);
        Assert.DoesNotContain(Password, given.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Password, new GameDatabaseBinding("h", 1, "n", "u", Password).ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "engine": "oracle", "environment": { "DB": "{{database.name}}" } }""", "database.engine")]
    [InlineData("""{ "engine": "mysql", "environment": { "DB": "{{database.name}}" } }""", "database.engine")]
    [InlineData("""{ "engine": "postgres", "environment": {} }""", "database.environment")]
    [InlineData("""{ "engine": "postgres", "environment": { "DB": "{{var.maxUsers}}" } }""", "database.environment.DB")]
    [InlineData("""{ "engine": "postgres", "environment": { "DB": "{{database.secret}}" } }""", "database.environment.DB")]
    [InlineData("""{ "engine": "postgres", "environment": { "DB": "{{database.name" } }""", "database.environment.DB")]
    [InlineData("""{ "engine": "postgres", "environment": { "PATH": "{{database.name}}" } }""", "database.environment.PATH")]
    [InlineData("""{ "engine": "postgres", "environment": { "DOTNET_STARTUP_HOOKS": "{{database.name}}" } }""", "database.environment.DOTNET_STARTUP_HOOKS")]
    [InlineData("""{ "engine": "postgres", "environment": { "DB": "a", "db": "b" } }""", "database.environment")]
    public void TheDatabaseSectionIsChecked(string database, string path)
    {
        var errors = TestManifests.Errors(TestManifests.Change("ao2027", m => m["database"] = JsonNode.Parse(database)));

        Assert.Contains(errors, e => e.Path == path);
    }

    [Fact]
    public void TheDatabasesPlaceholdersGoNowhereElseAndItsNamesAreItsOwn()
    {
        var inArguments = TestManifests.Errors(TestManifests.Change("ao2027",
            m => m["runtime"]!["windows-x64"]!["arguments"] = new JsonArray("--db={{database.password}}")));
        Assert.Contains(inArguments, e => e.Path.StartsWith("runtime.windows-x64.arguments", StringComparison.Ordinal));

        var clash = TestManifests.Errors(TestManifests.Change("ao2027",
            m => m["runtime"]!["windows-x64"]!["environment"] = new JsonObject { ["COVERAO_BASEDEDATOS_TIPO"] = "sqlite" }));
        Assert.Contains(clash, e => e.Path == "database.environment.COVERAO_BASEDEDATOS_TIPO");
    }

    [Fact]
    public void BotsGoUpTo1000()
    {
        var bots = TestManifests.Load("ao2027").VariableList.Single(v => v.Key == "bots");

        Assert.Equal((0m, 1000m), (bots.Min, bots.Max));
        Assert.Null(VariableValues.Check(bots, "1000"));
        Assert.NotNull(VariableValues.Check(bots, "1001"));
    }
}
