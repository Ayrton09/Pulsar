using System.Text.Json.Nodes;
using Pulsar.Manifests.Eggs;

namespace Pulsar.Manifests.Tests;

/// <summary>
/// A Pterodactyl or Pelican egg becomes a draft manifest (Pulsar 1.2.0): its command line as words, its variables typed,
/// its SteamCMD app as the install; nothing of it runs, and what Pulsar cannot express is noted, never guessed.
/// </summary>
public sealed class EggConverterTests
{
    private static string Egg(string startup, string variables = "[]", string? files = null, string stop = "quit", string done = "Server started",
        string? script = null, string version = "PTDL_v2") =>
        $$"""
        {
          "meta": { "version": "{{version}}" },
          "name": "Example Game",
          "author": "someone@example.com",
          "description": "An example\nserver.",
          "startup": {{JsonValue.Create(startup).ToJsonString()}},
          "config": {
            "files": {{JsonValue.Create(files ?? "{}").ToJsonString()}},
            "startup": {{JsonValue.Create($$"""{"done": "{{done}}"}""").ToJsonString()}},
            "logs": "{}",
            "stop": "{{stop}}"
          },
          "scripts": { "installation": { "script": {{JsonValue.Create(script ?? "#!/bin/bash\necho hi").ToJsonString()}} } },
          "variables": {{variables}}
        }
        """;

    private const string AppId = """{ "name": "App", "env_variable": "SRCDS_APPID", "default_value": "232250", "user_viewable": false, "user_editable": false, "rules": "required|numeric" }""";

    private static (GameManifest Manifest, EggConversion Conversion) Convert(string egg)
    {
        var conversion = EggConverter.Convert(egg);
        Assert.True(conversion.IsSuccess, conversion.Error);
        var parsed = ManifestParser.Parse(System.Text.Encoding.UTF8.GetBytes(conversion.Manifest!));
        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors));
        return (parsed.Manifest!, conversion);
    }

    [Fact]
    public void ASteamCmdEggBecomesAValidDraftWithItsVariablesTypedAndItsPortsNamed()
    {
        var variables = $$"""
        [
          {{AppId}},
          { "name": "Server Name", "env_variable": "SERVER_NAME", "default_value": "My Server", "user_viewable": true, "user_editable": true, "rules": "required|string|max:40" },
          { "name": "Max Players", "env_variable": "MAX_PLAYERS", "default_value": "24", "user_viewable": true, "user_editable": true, "rules": "required|numeric|between:1,64" },
          { "name": "Difficulty", "env_variable": "DIFFICULTY", "default_value": "normal", "user_viewable": true, "user_editable": true, "rules": "required|string|in:easy,normal,hard" },
          { "name": "Public", "env_variable": "PUBLIC", "default_value": "1", "user_viewable": true, "user_editable": true, "rules": "required|boolean" },
          { "name": "Query Port", "env_variable": "QUERY_PORT", "default_value": "27016", "user_viewable": true, "user_editable": false, "rules": "required|numeric" },
          { "name": "Admin Password", "env_variable": "ADMIN_PASSWORD", "default_value": "changeme", "user_viewable": true, "user_editable": true, "rules": "required|string" }
        ]
        """;
        var (manifest, conversion) = Convert(Egg("./server_x64 -port {{SERVER_PORT}} -query ${QUERY_PORT} -name \"{{SERVER_NAME}}\" -max {{MAX_PLAYERS}} -diff {{DIFFICULTY}} -public {{PUBLIC}} -admin {{ADMIN_PASSWORD}}", variables));

        Assert.Equal(["linux-x64"], manifest.Platforms);
        Assert.Equal("example-game-egg", manifest.Key);
        Assert.Equal(232250, Assert.IsType<SteamCmdStep>(Assert.Single(manifest.Install!.Steps)).AppId);
        Assert.Equal(["game", "query"], manifest.PortList.Select(p => p.Name));
        Assert.Equal(27016, manifest.PortList[1].Default);

        var runtime = manifest.Runtime["linux-x64"];
        Assert.Equal("server_x64", runtime.Executable);
        Assert.Equal(ManifestConsoleMode.Pty, runtime.Console.Mode); // eggs run on a terminal: srcds reads its console only from one
        var words = runtime.ArgumentList.OfType<ArgumentText>().Select(a => a.Text).ToList();
        Assert.Equal(["-port", "{{port.game}}", "-query", "{{port.query}}", "-name", "{{var.serverName}}", "-max", "{{var.maxPlayers}}",
            "-diff", "{{var.difficulty}}", "-public", "{{var.public}}", "-admin", "{{var.adminPassword}}"], words);

        var byKey = manifest.VariableList.ToDictionary(v => v.Key);
        Assert.Equal(VariableType.String, byKey["serverName"].Type);
        Assert.Equal(40, byKey["serverName"].MaxLength);
        Assert.Equal(VariableType.Number, byKey["maxPlayers"].Type); // `numeric` allows decimals; the egg's `integer` rule would make it whole
        Assert.Equal((1m, 64m), (byKey["maxPlayers"].Min, byKey["maxPlayers"].Max));
        Assert.Equal(["easy", "normal", "hard"], byKey["difficulty"].Options!.Select(o => o.Value));
        Assert.Equal(["1", "0"], byKey["public"].Options!.Select(o => o.Value));
        Assert.True(byKey["adminPassword"].Secret);
        Assert.Null(byKey["adminPassword"].Default); // a secret has no default: every server sets its own
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.DefaultDropped, Subject: "adminPassword" });
        Assert.Contains(conversion.Notes, n => n.Code == EggNotes.ScriptNotRun);

        Assert.Equal("Server started", Assert.IsType<LogPatternReadiness>(manifest.Readiness).Pattern);
        Assert.Equal("quit", Assert.IsType<ConsoleCommandStop>(Assert.Single(manifest.Stop.Steps)).Command);
        Assert.Equal("An example server.", manifest.Description);
        Assert.DoesNotContain("example.com", conversion.Manifest, StringComparison.Ordinal); // the egg author's email is not copied
    }

    [Theory]
    [InlineData("./server; rm -rf /")]
    [InlineData("./server && ./other")]
    [InlineData("./server | sed s/x/y/")]
    [InlineData("./server $(cat secret)")]
    [InlineData("./server `id`")]
    [InlineData("./server > out.log")]
    [InlineData("bash -c ./server")]
    [InlineData("/usr/bin/server")]
    [InlineData("../server")]
    [InlineData("java -jar server.jar")]
    [InlineData("./server -mem {{SERVER_MEMORY}}")]
    public void AStartupThatNeedsAShellIsNotConverted(string startup)
    {
        var conversion = EggConverter.Convert(Egg(startup, $"[{AppId}]"));

        Assert.False(conversion.IsSuccess);
        Assert.Equal(EggNotes.UnsupportedStartup, conversion.Error);
    }

    [Fact]
    public void AnEggWithoutASteamAppIsNotConverted()
    {
        var conversion = EggConverter.Convert(Egg("./server", "[]", script: "curl -o x https://example.com/x && ./x"));

        Assert.Equal(EggNotes.NoSteamApp, conversion.Error);
    }

    [Fact]
    public void TheSteamAppIsReadFromAScriptThatNamesItButTheScriptNeverRuns()
    {
        var (manifest, _) = Convert(Egg("./server", "[]", script: "./steamcmd.sh +login anonymous +app_update 896660 validate +quit"));

        Assert.Equal(896660, Assert.IsType<SteamCmdStep>(Assert.Single(manifest.Install!.Steps)).AppId);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"meta":{"version":"other"},"startup":"./x"}""")]
    [InlineData("not json")]
    [InlineData("[]")]
    public void SomethingElseIsNotAnEgg(string json) =>
        Assert.Equal(EggNotes.NotAnEgg, EggConverter.Convert(json).Error);

    [Fact]
    public void AWindowsEggRunInWineBecomesAWindowsDraft()
    {
        var variables = $$"""[{{AppId}}, { "name": "Windows", "env_variable": "WINDOWS_INSTALL", "default_value": "1", "rules": "required|boolean" }]""";
        var (manifest, conversion) = Convert(Egg("xvfb-run --auto-servernum wine Game/Binaries/Win64/GameServer.exe -log -Port={{SERVER_PORT}}", variables, stop: "^C"));

        Assert.Equal(["windows-x64"], manifest.Platforms);
        Assert.Equal("Game/Binaries/Win64/GameServer.exe", manifest.Runtime["windows-x64"].Executable);
        Assert.IsType<CtrlCStop>(Assert.Single(manifest.Stop.Steps));
        Assert.Contains(conversion.Notes, n => n.Code == EggNotes.WindowsBuild);
        Assert.DoesNotContain(manifest.VariableList, v => v.Key == "windowsInstall");
    }

    [Fact]
    public void SettingsFilesArePatchedOnlyWhereTheEggPatchesThem()
    {
        var variables = $$"""[{{AppId}}, { "name": "Name", "env_variable": "SERVER_NAME", "default_value": "x", "rules": "required|string" }]""";
        var files = """
        {
          "server.properties": { "parser": "properties", "find": { "server-port": "{{server.build.default.port}}", "motd": "{{server.build.env.SERVER_NAME}}" } },
          "Saved/Game.ini": { "parser": "ini", "find": { "ServerSettings.ServerName": "{{env.SERVER_NAME}}" } },
          "config.json": { "parser": "json", "find": { "network.port": "{{server.build.default.port}}" } },
          "Game.cfg": { "parser": "file", "find": { "ServerName": "ServerName={{server.build.env.SERVER_NAME}}" } },
          "memory.cfg": { "parser": "properties", "find": { "ram": "{{server.build.memory}}" } },
          "../outside.cfg": { "parser": "properties", "find": { "a": "b" } },
          "notes.xml": { "parser": "xml", "find": { "a": "b" } }
        }
        """;
        var (manifest, conversion) = Convert(Egg("./server", variables, files));

        var byPath = manifest.ConfigFileList.ToDictionary(f => f.Path);
        Assert.Equal(["server.properties", "Saved/Game.ini", "config.json", "Game.cfg"], byPath.Keys);
        Assert.Equal("{{port.game}}", byPath["server.properties"].Set["server-port"]);
        Assert.Equal(("ServerSettings", "{{var.serverName}}"), (byPath["Saved/Game.ini"].Section, byPath["Saved/Game.ini"].Set["ServerName"]));
        Assert.Equal("{{port.game}}", byPath["config.json"].Set["/network/port"]);
        Assert.Equal((ConfigFileFormat.KeyValue, "{{var.serverName}}"), (byPath["Game.cfg"].Format, byPath["Game.cfg"].Set["ServerName"]));
        Assert.All(byPath.Values, f => Assert.Equal(ConfigFileMode.Patch, f.Mode));
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.UnknownPlaceholder, Subject: "server.build.memory" });
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.FileSkipped, Subject: "../outside.cfg" });
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.FileSkipped, Subject: "notes.xml" });
    }

    [Fact]
    public void AFreeFormArgumentsVariableBecomesPulsarsExtraArguments()
    {
        var variables = $$"""[{{AppId}}, { "name": "Additional", "env_variable": "ADDITIONAL_ARGS", "default_value": "", "rules": "nullable|string" }]""";
        var (manifest, conversion) = Convert(Egg("./server -port {{SERVER_PORT}} {{ADDITIONAL_ARGS}}", variables));

        Assert.True(manifest.Runtime["linux-x64"].AllowExtraArguments);
        Assert.Empty(manifest.VariableList);
        Assert.Contains(conversion.Notes, n => n.Code == EggNotes.ExtraArguments);
    }

    [Fact]
    public void APelicanEggWithRuleArraysAndListOfReadyLinesConvertsToo()
    {
        var egg = JsonNode.Parse(Egg("./server -players {{MAX_PLAYERS}}", $$"""[{{AppId}}, { "name": "Max", "env_variable": "MAX_PLAYERS", "default_value": "8", "rules": ["required", "integer", "max:32"] }]""", version: "PLCN_v1"))!.AsObject();
        egg["config"]!["startup"] = new JsonObject { ["done"] = new JsonArray("Ready to play", "Other") };
        egg["config"]!["files"] = new JsonObject();

        var (manifest, _) = Convert(egg.ToJsonString());

        Assert.Equal((0m, 32m), (manifest.VariableList[0].Min, manifest.VariableList[0].Max));
        Assert.Equal("Ready to play", Assert.IsType<LogPatternReadiness>(manifest.Readiness).Pattern);
    }

    [Fact]
    public void ADefaultTheConvertedVariableWouldRefuseIsDroppedAndNoted()
    {
        var variables = $$"""[{{AppId}}, { "name": "Map", "env_variable": "MAP", "default_value": "/Game/Maps/A \"quoted\" map", "rules": "required|string" }]""";
        var (manifest, conversion) = Convert(Egg("./server {{MAP}}", variables));

        Assert.Null(manifest.VariableList[0].Default);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.DefaultDropped, Subject: "map" });
    }

    [Fact]
    public void AHostilePlaceholderIsHandledInLinearTime()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var conversion = EggConverter.Convert(Egg("./srv \"{{" + new string(' ', 200_000) + "\"", $"[{AppId}]"));

        Assert.False(conversion.IsSuccess);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Fact]
    public void FreeTextCannotAddOptionsToAnUnrealStyleWord()
    {
        var variables = $$"""[{{AppId}}, { "name": "Name", "env_variable": "SRV_NAME", "default_value": "x", "rules": "required|string" }]""";
        var (manifest, _) = Convert(Egg("./server SessionName={{SRV_NAME}}?MaxPlayers=10", variables));
        var name = manifest.VariableList.Single();

        foreach (var c in "?=&\"\\;$")
        {
            Assert.DoesNotContain(c, name.Pattern!.Split(']')[0]);
        }
    }

    [Theory]
    [InlineData("ADMIN_PW", "Admin")]
    [InlineData("SRV_PWD", "Server")]
    [InlineData("RCON", "Remote console")]
    [InlineData("STEAM_GSLT", "Token")]
    [InlineData("APIKEY", "Key")]
    [InlineData("WEBHOOK_URL", "Discord")]
    [InlineData("SECRET_THING", "Thing")]
    [InlineData("SERVER_VALUE", "Server password")]
    public void CredentialsBecomeSecretsWithoutTheEggsDefault(string env, string label)
    {
        var variables = $$"""[{{AppId}}, { "name": "{{label}}", "env_variable": "{{env}}", "default_value": "known1234", "rules": "required|string" }]""";
        var (manifest, _) = Convert(Egg("./server", variables));

        Assert.True(manifest.VariableList.Single().Secret);
        Assert.Null(manifest.VariableList.Single().Default);
    }

    [Fact]
    public void APasswordWrittenInTheCommandLineIsNoted()
    {
        var conversion = EggConverter.Convert(Egg("./server +rcon_password hunter2", $"[{AppId}]"));

        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.LiteralCredential, Subject: "+rcon_password" });
    }

    [Theory]
    [InlineData("""{"meta":"x","startup":"./s"}""")]
    [InlineData("""{"meta":[],"startup":"./s"}""")]
    [InlineData("""{"meta":{"version":"PTDL_v2"},"startup":"./s","scripts":"x","variables":[]}""")]
    [InlineData("""{"meta":{"version":"PTDL_v2"},"meta":{"version":"PTDL_v2"},"startup":"./s"}""")]
    [InlineData("""{"meta":{"version":"PTDL_v2"},"startup":"./s","config":[],"variables":[{"env_variable":"SRCDS_APPID","default_value":"1"}]}""")]
    public void ADocumentShapedLikeNoEggIsRefusedNotAFailure(string json) =>
        Assert.False(EggConverter.Convert(json).IsSuccess);

    [Fact]
    public void LongStringsAndHugeNumbersStillConvert()
    {
        var variables = $$"""
        [{{AppId}},
         { "name": "Motd", "env_variable": "MOTD", "default_value": "hello", "rules": "nullable|string|max:4096" },
         { "name": "Seed", "env_variable": "SEED", "default_value": "5", "rules": "required|numeric|max:99999999999999999999" },
         { "name": "Args", "env_variable": "EXTRA_ARGS", "default_value": "", "user_editable": false, "rules": "nullable|string" }]
        """;
        var (manifest, conversion) = Convert(Egg("./server {{MOTD}} {{SEED}} {{EXTRA_ARGS}} {{EXTRA_ARGS}}", variables));

        Assert.Equal("hello", manifest.VariableList.Single(v => v.Key == "motd").Default?.GetString());
        Assert.True(manifest.VariableList.Single(v => v.Key == "seed").Max <= 9_007_199_254_740_991m);
        Assert.Contains(conversion.Notes, n => n.Code == EggNotes.ExtraArgumentsLocked);
        Assert.False(manifest.Runtime["linux-x64"].AllowExtraArguments); // locked in the egg: not handed to whoever edits the startup
        Assert.DoesNotContain(manifest.VariableList, v => v.Key == "extraArgs");
    }

    [Fact]
    public void ControlAndDirectionCharactersOfTheEggAreNotCopied()
    {
        var egg = JsonNode.Parse(Egg("./server", $"[{AppId}]"))!.AsObject();
        egg["name"] = "Good\u202Egame\u200B\u001B[31m";
        var (manifest, _) = Convert(egg.ToJsonString());

        Assert.Equal("Goodgame[31m", manifest.Name);
    }

    [Fact]
    public void AVariableTheEggHidFromUsersStaysWriteOnly()
    {
        var variables = $$"""[{{AppId}}, { "name": "Value", "env_variable": "INTERNAL_VALUE", "default_value": "s3cret-hidden", "user_viewable": false, "user_editable": false, "rules": "required|string" }]""";
        var (manifest, conversion) = Convert(Egg("./server {{INTERNAL_VALUE}}", variables));

        Assert.True(manifest.VariableList.Single().Secret);
        Assert.Null(manifest.VariableList.Single().Default);
        Assert.DoesNotContain("s3cret-hidden", conversion.Manifest, StringComparison.Ordinal);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.HiddenVariable, Subject: "internalValue" });
    }

    [Fact]
    public void AValuePlacedAmongUnrealOptionsCannotAddOptions()
    {
        var variables = $$"""[{{AppId}}, { "name": "Name", "env_variable": "SRV_NAME", "default_value": "x", "rules": "required|string" }]""";
        var (manifest, _) = Convert(Egg("./server SessionName={{SRV_NAME}}?MaxPlayers=10", variables));
        ServerBinding Binding(string name) => new("abcd1234", new Dictionary<string, string?>(StringComparer.Ordinal) { ["srvName"] = name },
            manifest.PortList.ToDictionary(p => p.Name, p => new PortAssignment(PortAssignment.AnyAddress, p.Default)), Directory: "/srv/x");

        Assert.Null(LaunchPlanRenderer.Check(manifest, "linux-x64", Binding("My server")));
        // Even if an administrator widened the draft's pattern, the renderer keeps '?' and '&' out of such a word.
        var widened = manifest with { Variables = [manifest.VariableList.Single() with { Pattern = "^.+$" }] };
        Assert.NotNull(LaunchPlanRenderer.Check(widened, "linux-x64", Binding("x?MaxPlayers=99")));
        Assert.NotNull(LaunchPlanRenderer.Check(widened, "linux-x64", Binding("x&Password=y")));
        Assert.Null(LaunchPlanRenderer.Check(widened, "linux-x64", Binding("x=y")));
    }

    /// <summary>A `numeric` rule allows decimals, an `integer` one does not; the egg's default keeps its value, as a JSON number or as text.</summary>
    [Theory]
    [InlineData("1.5", "required|numeric|between:0,2", "number", 1.5)] // a JSON number
    [InlineData("\"1.5\"", "required|numeric|between:0,2", "number", 1.5)]
    [InlineData("\"1\"", "required|numeric|between:0,2", "number", 1)] // text: numeric still allows decimals
    [InlineData("1", "required|numeric|between:0,2", "number", 1)]
    [InlineData("\"1\"", "required|integer|between:0,2", "integer", 1)]
    [InlineData("2", "required|integer|between:0,2", "integer", 2)]
    [InlineData("-0.25", "required|numeric|between:-1,1", "number", -0.25)]
    public void ANumericVariableKeepsItsDecimalsAndItsDefault(string defaultJson, string rules, string type, double expected)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": {{defaultJson}}, "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(type == "integer" ? VariableType.Integer : VariableType.Number, rate.Type);
        Assert.Equal((decimal)expected, rate.Default!.Value.GetDecimal());
        Assert.DoesNotContain(conversion.Notes, n => n.Code == EggNotes.DefaultDropped);
    }

    [Fact]
    public void ADefaultAnIntegerVariableCannotHoldIsDroppedAndNoted()
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": 1.5, "rules": "required|integer|between:0,2" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        Assert.Null(manifest.VariableList.Single().Default);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.DefaultDropped, Subject: "rate" });
    }

    [Theory]
    [InlineData("[1, 2]")]
    [InlineData("{ \"a\": 1 }")]
    public void ADefaultOfAnotherShapeIsNotLostSilently(string defaultJson)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": {{defaultJson}}, "rules": "required|numeric|between:0,2" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        Assert.Null(manifest.VariableList.Single().Default);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.DefaultDropped, Subject: "rate" });
    }

    /// <summary>Pulsar's number needs a range (at most 6 decimals): when the egg gave none or one Pulsar cannot hold, the administrator is told.</summary>
    [Theory]
    [InlineData("required|numeric", true)] // no range at all
    [InlineData("required|numeric|min:0", true)] // half of one
    [InlineData("required|numeric|between:0,2", false)]
    [InlineData("required|numeric|between:0,0.1234567", true)] // more decimals than Pulsar keeps
    [InlineData("required|numeric|max:99999999999999999999", true)] // larger than a JSON number holds exactly
    public void ARangeTheEggDidNotGiveOrPulsarCannotKeepIsNoted(string rules, bool noted)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "0.05", "rules": "{{rules}}" }]""";
        var (_, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        Assert.Equal(noted, conversion.Notes.Any(n => n is { Code: EggNotes.NumberRange, Subject: "rate" }));
    }

    /// <summary>
    /// A digit-count rule (`digits:4`, `digits_between:2,4`) keeps its text form: "0042" is not 42, and the length is a pattern the
    /// real validator accepts and the values users type are checked against.
    /// </summary>
    [Theory]
    [InlineData("required|digits:4", "\"0042\"", "^[0-9]{4}$", 4, "0042", "42")]
    [InlineData("required|integer|digits:4", "\"0042\"", "^[0-9]{4}$", 4, "9999", "99999")]
    [InlineData("required|digits_between:2,4", "\"007\"", "^[0-9]{2,4}$", 4, "12", "1")]
    [InlineData("required|digits_between:2,4", "\"00007\"", "^[0-9]{2,4}$", 4, "1234", "12345")] // the default is longer than allowed: dropped
    [InlineData("required|digits:1", "\"0\"", "^[0-9]{1}$", 1, "7", "12")]
    public void ADigitCountRuleKeepsTheTextAndTheLength(string rules, string defaultJson, string pattern, int maxLength, string accepted, string refused)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": {{defaultJson}}, "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(VariableType.String, rate.Type);
        Assert.Equal(pattern, rate.Pattern);
        Assert.Equal(maxLength, rate.MaxLength);
        Assert.True(rate.Required);
        Assert.Null(VariableValues.Check(rate, accepted));
        Assert.NotNull(VariableValues.Check(rate, refused));
        var defaultFits = defaultJson.Trim('"').Length <= maxLength;
        Assert.Equal(defaultFits ? defaultJson.Trim('"') : null, rate.Default?.GetString());
        Assert.Equal(!defaultFits, conversion.Notes.Any(n => n is { Code: EggNotes.DefaultDropped, Subject: "rate" }));
        Assert.DoesNotContain(conversion.Notes, n => n.Code is EggNotes.NumberRange or EggNotes.PatternDefault);
    }

    [Fact]
    public void ADigitCountRuleWithNumericBoundsKeepsTheLengthAndSaysTheBoundsAreNotKept()
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "0042", "rules": "required|integer|digits:4|between:10,5000" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        Assert.Equal("^[0-9]{4}$", manifest.VariableList.Single().Pattern);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.DigitsRangeIgnored, Subject: "rate" });
    }

    [Theory]
    [InlineData("RCON_PASSWORD", "RCON password", "true")]
    [InlineData("SERVER_PIN", "Server PIN", "false")]
    public void ACredentialOfDigitsStaysASecretWithoutTheEggsDefault(string env, string name, string viewable)
    {
        // Named as a credential, or hidden from users in the egg: write-only in Pulsar, whatever its rule.
        var variables = $$"""[{{AppId}}, { "name": "{{name}}", "env_variable": "{{env}}", "default_value": "123456", "user_viewable": {{viewable}}, "rules": "required|digits:6" }]""";
        var (manifest, _) = Convert(Egg($"./server -p {{{{{env}}}}}", variables));

        var variable = manifest.VariableList.Single();
        Assert.True(variable.Secret);
        Assert.Null(variable.Default);
        Assert.Equal("^[0-9]{6}$", variable.Pattern);
    }

    [Theory]
    [InlineData("required|digits:x")]
    [InlineData("required|digits:0")]
    [InlineData("required|digits:9999")]
    [InlineData("required|digits_between:5,2")]
    [InlineData("required|digits_between:2")]
    public void ADigitCountRuleWithAnUnusableArgumentFallsBackToAWholeNumberAndSaysSo(string rules)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "42", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        Assert.Equal(VariableType.Integer, manifest.VariableList.Single().Type);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.DigitsRuleIgnored, Subject: "rate" });
    }

    /// <summary>
    /// Rules that combine all apply: an `in:` list keeps exactly the values that meet the digit count, the whole-number or number
    /// type and the bounds, whatever the order of the rules, and the real validator refuses every other value.
    /// </summary>
    [Theory]
    [InlineData("required|digits:4|in:0042,42", "0042", "42")]
    [InlineData("required|in:0042,42|digits:4", "0042", "42")]
    [InlineData("required|integer|between:2,9|in:1,2", "2", "1")]
    [InlineData("required|in:1,2|between:2,9|integer", "2", "1")]
    [InlineData("required|integer|in:1,x,1.5", "1", "x")]
    [InlineData("required|numeric|between:0,5|in:1.5,7,abc", "1.5", "7")]
    [InlineData("required|string|max:3|in:ab,abcd", "ab", "abcd")]
    [InlineData("required|alpha_num|in:ab,a-b", "ab", "a-b")]
    [InlineData("required|in:a,b|in:b,c", "b", "a")] // two lists: only what both allow
    [InlineData("required|in:b,c|in:a,b", "b", "c")]
    public void AnInListKeepsExactlyTheValuesThatMeetTheOtherRules(string rules, string accepted, string refused)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "{{accepted}}", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(VariableType.Enum, rate.Type);
        Assert.Equal([accepted], rate.Options!.Select(o => o.Value));
        Assert.Null(VariableValues.Check(rate, accepted));
        Assert.NotNull(VariableValues.Check(rate, refused));
        Assert.Equal(accepted, rate.Default?.GetString());
        Assert.DoesNotContain(conversion.Notes, n => n.Code is EggNotes.NoAllowedValue or EggNotes.ListRuleIgnored or EggNotes.DefaultDropped);
    }

    [Fact]
    public void AnInListKeepsEveryValueThatMeetsTheRulesInTheEggsOrder()
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "5", "rules": "required|integer|between:2,9|in:9,1,5,5,12,3" }]""";
        var (manifest, _) = Convert(Egg("./server -rate {{RATE}}", variables));

        Assert.Equal(["9", "5", "3"], manifest.VariableList.Single().Options!.Select(o => o.Value));
    }

    /// <summary>Two digit-count rules both apply: the lengths they share, whatever their order (no `digits:4` replaced by a wider one).</summary>
    [Theory]
    [InlineData("required|digits:4|digits_between:2,5", "^[0-9]{4}$", "0042", "42")]
    [InlineData("required|digits_between:2,5|digits:4", "^[0-9]{4}$", "0042", "42")]
    [InlineData("required|digits_between:2,6|digits_between:4,9", "^[0-9]{4,6}$", "000042", "42")]
    [InlineData("required|digits_between:2,5|digits_between:4,9|integer", "^[0-9]{4,5}$", "00042", "000042")]
    public void SeveralDigitCountRulesKeepTheLengthsAllOfThemAllow(string rules, string pattern, string accepted, string refused)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "{{accepted}}", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(pattern, rate.Pattern);
        Assert.Null(VariableValues.Check(rate, accepted));
        Assert.NotNull(VariableValues.Check(rate, refused));
        Assert.DoesNotContain(conversion.Notes, n => n.Code is EggNotes.EmptyRange or EggNotes.DigitsRuleIgnored);
    }

    [Theory]
    [InlineData("required|integer|between:2,9|between:5,12", 5, 9)] // the stricter of each bound
    [InlineData("required|integer|min:2|min:5|max:20|max:9", 5, 9)]
    public void SeveralBoundsOfANumberKeepTheStricterOnes(string rules, int min, int max)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "6", "rules": "{{rules}}" }]""";
        var (manifest, _) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(((decimal)min, (decimal)max), (rate.Min, rate.Max));
    }

    /// <summary>Rules no value can meet together leave the variable out with a note, like an empty range, and fail a startup that uses it.</summary>
    [Theory]
    [InlineData("required|digits:4|in:42,7", EggNotes.NoAllowedValue)]
    [InlineData("required|integer|between:5,9|in:1,2", EggNotes.NoAllowedValue)]
    [InlineData("required|integer|in:1.5,x", EggNotes.NoAllowedValue)]
    [InlineData("required|digits:4|digits:5", EggNotes.EmptyRange)]
    [InlineData("required|digits_between:2,3|digits_between:4,6", EggNotes.EmptyRange)]
    public void RulesNoValueMeetsTogetherLeaveTheVariableOutWithANote(string rules, string code)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "42", "rules": "{{rules}}" }]""";
        var conversion = EggConverter.Convert(Egg("./server", variables));

        Assert.True(conversion.IsSuccess, conversion.Error);
        var parsed = ManifestParser.Parse(System.Text.Encoding.UTF8.GetBytes(conversion.Manifest!));
        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors));
        Assert.Empty(parsed.Manifest!.VariableList);
        Assert.Contains(conversion.Notes, n => n.Code == code && n.Subject == "rate");

        Assert.False(EggConverter.Convert(Egg("./server -rate {{RATE}}", variables)).IsSuccess);
    }

    /// <summary>Two lists with no value in common allow nothing: the variable is left out, never an open text field.</summary>
    [Theory]
    [InlineData("required|in:a,b|in:c,d")]
    [InlineData("required|in:c,d|in:a,b")]
    [InlineData("required|string|in:a,b|in:c,d|in:a")]
    public void TwoInListsWithNoValueInCommonLeaveTheVariableOutAndFailAStartupThatUsesIt(string rules)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "a", "rules": "{{rules}}" }]""";
        var conversion = EggConverter.Convert(Egg("./server", variables));

        Assert.True(conversion.IsSuccess, conversion.Error);
        var parsed = ManifestParser.Parse(System.Text.Encoding.UTF8.GetBytes(conversion.Manifest!));
        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors));
        Assert.Empty(parsed.Manifest!.VariableList);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.NoAllowedValue, Subject: "rate" });

        Assert.False(EggConverter.Convert(Egg("./server -rate {{RATE}}", variables)).IsSuccess);
    }

    /// <summary>
    /// A digit count is a text length: a list of long values keeps them whole (no decimal to overflow), with or without leading
    /// zeros, and explicit numeric bounds compare the values as numbers however long they are.
    /// </summary>
    [Theory]
    [InlineData("required|digits:32|in:12345678901234567890123456789012,42", "12345678901234567890123456789012", "42")]
    [InlineData("required|digits:32|in:00000000000000000000000000000042,42", "00000000000000000000000000000042", "42")]
    [InlineData("required|digits:32|in:00000000000000000000000000000042,12345678901234567890123456789012|min:100", "12345678901234567890123456789012", "00000000000000000000000000000042")]
    [InlineData("required|digits:32|in:00000000000000000000000000000042,12345678901234567890123456789012|max:100", "00000000000000000000000000000042", "12345678901234567890123456789012")]
    [InlineData("required|digits:32|in:00000000000000000000000000000042,12345678901234567890123456789012|between:10,100", "00000000000000000000000000000042", "12345678901234567890123456789012")]
    [InlineData("required|integer|min:100|in:12345678901234567890123456789012,42", "12345678901234567890123456789012", "42")]
    [InlineData("required|integer|min:-1000|in:-12345678901234567890123456789012,42", "42", "-12345678901234567890123456789012")]
    public void ALongDigitStringInAListKeepsItsTextAndItsBounds(string rules, string accepted, string refused)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "{{accepted}}", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(VariableType.Enum, rate.Type);
        Assert.Equal([accepted], rate.Options!.Select(o => o.Value));
        Assert.Null(VariableValues.Check(rate, accepted));
        Assert.NotNull(VariableValues.Check(rate, refused));
        Assert.Equal(accepted, rate.Default?.GetString());
        Assert.DoesNotContain(conversion.Notes, n => n.Code is EggNotes.NoAllowedValue or EggNotes.ListRuleIgnored or EggNotes.DefaultDropped);
    }

    /// <summary>A text with a length range keeps both ends (the minimum as a pattern, the maximum as maxLength), with or without a list.</summary>
    [Theory]
    [InlineData("required|string|min:4|max:8")]
    [InlineData("required|string|min:4|max:8|alpha_num")]
    [InlineData("required|string|min:4|max:8|alpha_dash")]
    [InlineData("required|string|min:3.5|max:8")]
    [InlineData("required|string|between:4,8")]
    public void AStringKeepsItsMinimumLengthAsWellAsItsMaximum(string rules)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "abcd", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(VariableType.String, rate.Type);
        Assert.Equal("abcd", rate.Default?.GetString());
        Assert.DoesNotContain(conversion.Notes, n => n.Code == EggNotes.DefaultDropped);
        Assert.NotNull(VariableValues.Check(rate, "abc"));
        Assert.Null(VariableValues.Check(rate, "abcd"));
        Assert.Null(VariableValues.Check(rate, "abcdefgh"));
        Assert.NotNull(VariableValues.Check(rate, "abcdefghi"));
    }

    [Fact]
    public void AStringWithAMinimumLengthAndAListKeepsTheOptionsThatFitBothEnds()
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "abcd", "rules": "required|string|min:4|max:8|in:abc,abcd,abcdefgh,abcdefghi" }]""";
        var (manifest, _) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(["abcd", "abcdefgh"], rate.Options!.Select(o => o.Value));
        Assert.NotNull(VariableValues.Check(rate, "abc"));
        Assert.Null(VariableValues.Check(rate, "abcd"));
        Assert.Null(VariableValues.Check(rate, "abcdefgh"));
        Assert.NotNull(VariableValues.Check(rate, "abcdefghi"));
    }

    [Theory]
    [InlineData("required|string|min:1001", true)]
    [InlineData("required|string|min:1999", true)]
    [InlineData("required|string|min:3000", false)]
    [InlineData("required|string|min:1000", true)]
    public void AMinimumLengthBeyondWhatPulsarKeepsLeavesTheVariableOutNotTheEgg(string rules, bool withDefault)
    {
        var defaultValue = withDefault ? new string('a', 1000) : "";
        var variables = $$"""[{{AppId}}, { "name": "Motd", "env_variable": "MOTD", "default_value": "{{defaultValue}}", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server", variables));

        if (rules.EndsWith(":1000", StringComparison.Ordinal))
        {
            Assert.Equal("^[A-Za-z0-9 _.,:/@#()+!'%*-]{1000,}$", Assert.Single(manifest.VariableList).Pattern);
            return;
        }

        Assert.Empty(manifest.VariableList);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.LengthTooLong, Subject: "motd" });
    }

    /// <summary>
    /// A text's length range is the egg's (1.2.0 audit): a minimum alone imposes no exact length, a maximum beyond 4,096 is
    /// cut to it with a note, an impossible one leaves the variable out, and a fractional maximum rounds down.
    /// </summary>
    [Theory]
    [InlineData("required|string|min:200", 201, 199, 4096, null)]
    [InlineData("required|string|max:5000", 256, 4097, 4096, EggNotes.LengthCapped)]
    [InlineData("required|string|between:2,4.5", 4, 5, 4, null)]
    [InlineData("required|string|min:4|max:8", 8, 9, 8, null)]
    public void ATextKeepsTheEggsLengthRange(string rules, int accepted, int refused, int maxLength, string? note)
    {
        var defaultValue = new string('a', accepted);
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "{{defaultValue}}", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(maxLength, rate.MaxLength);
        Assert.Equal(defaultValue, rate.Default?.GetString());
        Assert.Null(VariableValues.Check(rate, defaultValue));
        Assert.NotNull(VariableValues.Check(rate, new string('a', refused)));
        Assert.Equal(note is not null, conversion.Notes.Any(n => n.Code == note && n.Subject == "rate"));
    }

    [Theory]
    [InlineData("required|string|max:0")]
    [InlineData("required|string|max:0.5")]
    [InlineData("required|string|min:5|max:4.9")]
    public void ATextWithNoPossibleLengthIsLeftOut(string rules)
    {
        var variables = $$"""[{{AppId}}, { "name": "Motd", "env_variable": "MOTD", "default_value": "x", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server", variables));
        Assert.Empty(manifest.VariableList);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.EmptyRange, Subject: "motd" });
    }

    [Theory]
    [InlineData("required|numeric|min:1.00000000000000000000000000001|in:1,2", "2", "1")]
    [InlineData("required|numeric|max:0.99999999999999999999999999999|in:0,1", "0", "1")]
    [InlineData("required|numeric|in:1,2|min:1.00000000000000000000000000001", "2", "1")]
    [InlineData("required|numeric|max:1|in:1.00000000000000000000000000001,0", "0", "1.00000000000000000000000000001")]
    [InlineData("required|numeric|in:0,1.00000000000000000000000000001|max:1", "0", "1.00000000000000000000000000001")]
    [InlineData("required|numeric|min:1|in:0.99999999999999999999999999999,2", "2", "0.99999999999999999999999999999")]
    [InlineData("required|numeric|min:-1|in:-1.00000000000000000000000000001,-0.5", "-0.5", "-1.00000000000000000000000000001")]
    [InlineData("required|numeric|max:-1|in:-0.99999999999999999999999999999,-2", "-2", "-0.99999999999999999999999999999")]
    [InlineData("required|numeric|max:0.1|in:0.1,.1000000000000000000000000000001", "0.1", ".1000000000000000000000000000001")]
    [InlineData("required|numeric|min:-0.1|in:-0.1,-.1000000000000000000000000000001", "-0.1", "-.1000000000000000000000000000001")]
    public void ABoundWithMoreDigitsThanADecimalNeverWidensTheValuesAllowed(string rules, string kept, string refused)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "{{kept}}", "rules": "{{rules}}" }]""";
        var (manifest, _) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal([kept], rate.Options!.Select(o => o.Value));
        Assert.NotNull(VariableValues.Check(rate, refused));
    }

    /// <summary>An option equal to a bound stays; one just beyond it, by a digit a decimal cannot hold, goes (1.2.0 audit).</summary>
    [Theory]
    [InlineData("required|numeric|max:1|in:1,1.00000000000000000000000000001,0.99999999999999999999999999999", "1,0.99999999999999999999999999999")]
    [InlineData("required|numeric|min:1|in:1,1.00000000000000000000000000001,0.99999999999999999999999999999", "1,1.00000000000000000000000000001")]
    public void AnOptionOnABoundStaysAndOneJustBeyondItGoes(string rules, string kept)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "1", "rules": "{{rules}}" }]""";
        var (manifest, _) = Convert(Egg("./server -rate {{RATE}}", variables));
        Assert.Equal(kept.Split(','), Assert.Single(manifest.VariableList).Options!.Select(o => o.Value));
    }

    /// <summary>
    /// A listed value exactly on a bound with more digits than a decimal keeps stays, so the egg still imports with it as its
    /// default; one just beyond that bound still goes (1.2.0 audit).
    /// </summary>
    [Theory]
    [InlineData("required|numeric|min:1.00000000000000000000000000001|in:1.00000000000000000000000000001,2", "1.00000000000000000000000000001", "1.00000000000000000000000000001,2", "1")]
    [InlineData("required|numeric|min:1.00000000000000000000000000001|in:1.00000000000000000000000000001", "1.00000000000000000000000000001", "1.00000000000000000000000000001", "1")]
    [InlineData("required|numeric|in:2,1.00000000000000000000000000001|min:1.00000000000000000000000000001", "1.00000000000000000000000000001", "2,1.00000000000000000000000000001", "1")]
    [InlineData("required|numeric|max:0.99999999999999999999999999999|in:0.99999999999999999999999999999,0", "0.99999999999999999999999999999", "0.99999999999999999999999999999,0", "1")]
    [InlineData("required|numeric|max:0.99999999999999999999999999999|in:0.99999999999999999999999999999", "0.99999999999999999999999999999", "0.99999999999999999999999999999", "1")]
    [InlineData("required|numeric|min:1.00000000000000000000000000001|in:1.00000000000000000000000000001,1.00000000000000000000000000000,1.00000000000000000000000000002", "1.00000000000000000000000000001", "1.00000000000000000000000000001,1.00000000000000000000000000002", "1.00000000000000000000000000000")]
    [InlineData("required|numeric|max:-1.00000000000000000000000000001|in:-1.00000000000000000000000000001,-1", "-1.00000000000000000000000000001", "-1.00000000000000000000000000001", "-1")]
    [InlineData("required|numeric|min:1.00000000000000000000000000001|max:1.00000000000000000000000000003|in:1.00000000000000000000000000003,1.00000000000000000000000000004", "1.00000000000000000000000000003", "1.00000000000000000000000000003", "1.00000000000000000000000000004")]
    [InlineData("required|numeric|min:1.00000000000000000000000000002|min:1.00000000000000000000000000001|in:1.00000000000000000000000000001,1.00000000000000000000000000002", "1.00000000000000000000000000002", "1.00000000000000000000000000002", "1.00000000000000000000000000001")]
    [InlineData("required|numeric|max:0.99999999999999999999999999998|max:0.99999999999999999999999999999|in:0.99999999999999999999999999999,0.99999999999999999999999999998", "0.99999999999999999999999999998", "0.99999999999999999999999999998", "0.99999999999999999999999999999")]
    public void AListedValueOnALongBoundStays(string rules, string initial, string kept, string refused)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "{{initial}}", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        Assert.DoesNotContain(conversion.Notes, n => n.Code is EggNotes.NoAllowedValue or EggNotes.UnknownPlaceholder);
        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(kept.Split(','), rate.Options!.Select(o => o.Value));
        Assert.Equal(initial, rate.Default?.ToString());
        Assert.Null(VariableValues.Check(rate, initial));
        Assert.NotNull(VariableValues.Check(rate, refused));
    }

    /// <summary>
    /// A bound too long for a decimal that rounds back into a decimal's range (max:79228162514264337593543950335.9) is kept as
    /// written too, so a list under it converts instead of failing (1.2.0 audit), and a value beyond it still goes.
    /// </summary>
    [Theory]
    [InlineData("required|numeric|max:79228162514264337593543950335.9|in:1,2", "1,2", "79228162514264337593543950336")]
    [InlineData("required|numeric|min:-79228162514264337593543950335.9|in:1,2", "1,2", "-79228162514264337593543950336")]
    [InlineData("required|numeric|max:79228162514264337593543950335.1|in:1,2", "1,2", "79228162514264337593543950336")]
    [InlineData("required|numeric|min:-79228162514264337593543950335.1|in:1,2", "1,2", "-79228162514264337593543950336")]
    [InlineData("required|numeric|between:-79228162514264337593543950335.9,79228162514264337593543950335.9|in:2,1", "2,1", "79228162514264337593543950336")]
    [InlineData("required|numeric|max:79228162514264337593543950335.9|in:1,79228162514264337593543950335,79228162514264337593543950336", "1,79228162514264337593543950335", "79228162514264337593543950336")]
    public void AListUnderABoundRoundedBackIntoADecimalConverts(string rules, string kept, string refused)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "1", "rules": "{{rules}}" }]""";
        var (manifest, _) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(kept.Split(','), rate.Options!.Select(o => o.Value));
        Assert.Equal("1", rate.Default?.ToString());
        Assert.NotNull(VariableValues.Check(rate, refused));
    }

    /// <summary>
    /// Bounds beyond a decimal's range keep the strictest whatever their order, and a listed value beyond that range with a
    /// fraction is compared as written too (1.2.0 audit).
    /// </summary>
    [Theory]
    [InlineData("required|numeric|min:90000000000000000000000000000|min:79228162514264337593543950335.1|in:80000000000000000000000000000,90000000000000000000000000000", "90000000000000000000000000000", "90000000000000000000000000000", "80000000000000000000000000000")]
    [InlineData("required|numeric|min:79228162514264337593543950335.1|min:90000000000000000000000000000|in:80000000000000000000000000000,90000000000000000000000000000", "90000000000000000000000000000", "90000000000000000000000000000", "80000000000000000000000000000")]
    [InlineData("required|numeric|max:-90000000000000000000000000000|max:-79228162514264337593543950335.1|in:-80000000000000000000000000000,-90000000000000000000000000000", "-90000000000000000000000000000", "-90000000000000000000000000000", "-80000000000000000000000000000")]
    [InlineData("required|numeric|max:-79228162514264337593543950335.1|max:-90000000000000000000000000000|in:-80000000000000000000000000000,-90000000000000000000000000000", "-90000000000000000000000000000", "-90000000000000000000000000000", "-80000000000000000000000000000")]
    [InlineData("required|numeric|max:79228162514264337593543950335.9|in:79228162514264337593543950335.9,1", "1", "79228162514264337593543950335.9,1", "79228162514264337593543950336")]
    [InlineData("required|numeric|min:-79228162514264337593543950335.9|in:-79228162514264337593543950335.8,1", "1", "-79228162514264337593543950335.8,1", "-79228162514264337593543950336")]
    [InlineData("required|numeric|max:79228162514264337593543950335.9|in:79228162514264337593543950335.91,1", "1", "1", "79228162514264337593543950335.91")]
    [InlineData("required|numeric|min:90000000000000000000000000000.5|in:90000000000000000000000000000.5,90000000000000000000000000000.4,1", "90000000000000000000000000000.5", "90000000000000000000000000000.5", "90000000000000000000000000000.4")]
    public void HugeBoundsKeepTheStrictestAndCompareListedFractionsAsWritten(string rules, string initial, string kept, string refused)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "{{initial}}", "rules": "{{rules}}" }]""";
        var (manifest, _) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(kept.Split(','), rate.Options!.Select(o => o.Value));
        Assert.Equal(initial, rate.Default?.ToString());
        Assert.NotNull(VariableValues.Check(rate, refused));
    }

    /// <summary>
    /// A hidden (so secret) text whose minimum is above the short cap a secret gets is still configurable (1.2.0 audit):
    /// the cap rises to the minimum, with a note; an explicit maximum is the egg's.
    /// </summary>
    [Theory]
    [InlineData("required|string|min:256", 256, 256, null)]
    [InlineData("required|string|min:257", 257, 257, EggNotes.SecretLengthMinimum)]
    [InlineData("required|string|min:300", 300, 300, EggNotes.SecretLengthMinimum)]
    [InlineData("required|string|min:257|max:300", 257, 300, null)]
    [InlineData("required|string|min:300|max:300", 300, 300, null)]
    public void AHiddenTextLongerThanASecretsCapStaysConfigurable(string rules, int shortest, int maxLength, string? note)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "", "user_viewable": false, "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.True(rate.Secret);
        Assert.Null(rate.Default);
        Assert.Equal(maxLength, rate.MaxLength);
        Assert.Null(VariableValues.Check(rate, new string('a', shortest)));
        Assert.Null(VariableValues.Check(rate, new string('a', maxLength)));
        Assert.NotNull(VariableValues.Check(rate, new string('a', shortest - 1)));
        Assert.NotNull(VariableValues.Check(rate, new string('a', maxLength + 1)));
        Assert.Equal(note is not null, conversion.Notes.Any(n => n.Code == note && n.Subject == "rate"));
    }

    [Theory]
    [InlineData("required|string|max:10|max:99999999999999999999999999999999", 10)]
    [InlineData("required|string|max:99999999999999999999999999999999|max:10", 10)]
    [InlineData("required|string|between:2,99999999999999999999999999999999|max:10", 10)]
    public void AHugeMaximumNeverHidesAStricterOne(string rules, int maxLength)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "abcd", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));
        Assert.Equal(maxLength, Assert.Single(manifest.VariableList).MaxLength);
        Assert.DoesNotContain(conversion.Notes, n => n.Code == EggNotes.LengthCapped);
    }

    [Theory]
    [InlineData("required|string|max:-5|max:99999999999999999999999999999999", EggNotes.EmptyRange)]
    [InlineData("required|string|max:-9223372036854775809", EggNotes.EmptyRange)]
    [InlineData("required|string|max:-79228162514264337593543950335", EggNotes.EmptyRange)]
    [InlineData("required|string|min:79228162514264337593543950335.4", EggNotes.LengthTooLong)]
    [InlineData("required|numeric|min:1|max:-79228162514264337593543950335.4", EggNotes.EmptyRange)]
    [InlineData("required|numeric|min:79228162514264337593543950335", EggNotes.EmptyRange)]
    [InlineData("required|integer|max:-79228162514264337593543950335", EggNotes.EmptyRange)]
    public void ABoundAtADecimalsEndLeavesTheVariableOutNotTheEgg(string rules, string code)
    {
        var variables = $$"""[{{AppId}}, { "name": "Motd", "env_variable": "MOTD", "default_value": "", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server", variables));
        Assert.Empty(manifest.VariableList);
        Assert.Contains(conversion.Notes, n => n.Code == code && n.Subject == "motd");
    }

    [Theory]
    [InlineData("required|numeric|min:1.00000000000000000000000000001\\u0000")]
    [InlineData("required|string|min:5.00000000000000000000000000001\\u0000")]
    [InlineData("required|numeric|min:+-1")]
    public void ABoundWithAnythingButAPlainNumberIsNotedNotRead(string rules)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "", "rules": "{{rules}}" }]""";
        var conversion = EggConverter.Convert(Egg("./server", variables));
        Assert.True(conversion.IsSuccess, conversion.Error);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.BoundIgnored, Subject: "rate" });
    }

    [Theory]
    [InlineData("RCON_PASSWORD", "required|string", 256)]
    [InlineData("RCON_PASSWORD", "required|string|max:1000", 1000)]
    [InlineData("SERVER_NAME", "required|string", 4096)]
    public void AnUnboundedSecretStaysShort(string env, string rules, int maxLength)
    {
        var variables = $$"""[{{AppId}}, { "name": "{{env}}", "env_variable": "{{env}}", "default_value": "x", "rules": "{{rules}}" }]""";
        var (manifest, _) = Convert(Egg($"./server -p {{{{{env}}}}}", variables));
        Assert.Equal(maxLength, Assert.Single(manifest.VariableList).MaxLength);
    }

    [Fact]
    public void ManyAndLongInListsAreIntersectedQuickly()
    {
        // About 130,000 entries in an egg of under 256 KiB: linear, not one list against the other.
        var many = string.Join(',', Enumerable.Repeat("a", 42_000));
        var other = string.Join(',', Enumerable.Repeat("b", 41_999).Append("a"));
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "a", "rules": "required|in:{{many}}|in:{{other}}|in:{{other}}" }]""";
        var started = System.Diagnostics.Stopwatch.StartNew();
        var (manifest, _) = Convert(Egg("./server -rate {{RATE}}", variables));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(2), $"took {started.Elapsed}");
        Assert.Equal(["a"], Assert.Single(manifest.VariableList).Options!.Select(o => o.Value));
    }

    [Fact]
    public void AStringWhoseMinimumExceedsItsMaximumLeavesTheVariableOutWithANote()
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "abcd", "rules": "required|string|min:9|max:8" }]""";
        var conversion = EggConverter.Convert(Egg("./server", variables));

        Assert.True(conversion.IsSuccess, conversion.Error);
        var parsed = ManifestParser.Parse(System.Text.Encoding.UTF8.GetBytes(conversion.Manifest!));
        Assert.Empty(parsed.Manifest!.VariableList);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.EmptyRange, Subject: "rate" });
    }

    [Fact]
    public void AStringWithAMinimumLengthAboveTheDefaultMaximumStillHoldsIt()
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "x", "rules": "required|string|min:200" }]""";
        var (manifest, _) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Null(VariableValues.Check(rate, new string('a', 200)));
        Assert.NotNull(VariableValues.Check(rate, new string('a', 199)));
    }

    private const string Huge = "99999999999999999999999999999999"; // 32 digits: beyond what a decimal holds

    /// <summary>A bound that cannot be read as a number is never dropped silently (it would widen the range): the panel says so.</summary>
    [Theory]
    [InlineData("required|integer|min:abc|max:10", "5")]
    [InlineData("required|integer|max:10|min:abc", "5")]
    [InlineData("required|integer|between:1|max:10", "5")]
    [InlineData("required|integer|between:a,b", "5")]
    [InlineData("required|numeric|min:1,5|max:10", "5")]
    [InlineData("required|string|max:8|min:x", "abcd")]
    [InlineData("required|string|min:x|max:8", "abcd")]
    [InlineData("required|in:1,2|min:x", "1")]
    [InlineData("required|min:x|in:1,2", "1")]
    [InlineData("required|digits:4|min:x", "0042")]
    public void AnUnreadableBoundIsNotedNeverDroppedSilently(string rules, string value)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "{{value}}", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        Assert.Single(manifest.VariableList);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.BoundIgnored, Subject: "rate" });
    }

    [Theory]
    [InlineData("required|integer|min:1|max:10")]
    [InlineData("required|string|min:1|max:10")]
    [InlineData("required|integer|min:|max:10")] // an empty argument says nothing
    public void ReadableBoundsAreNotNotedAsIgnored(string rules)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "5", "rules": "{{rules}}" }]""";
        var (_, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        Assert.DoesNotContain(conversion.Notes, n => n.Code == EggNotes.BoundIgnored);
    }

    /// <summary>A bound beyond a decimal's range keeps its sign's meaning: a huge minimum or a hugely negative maximum fits nothing.</summary>
    [Theory]
    [InlineData($"required|integer|min:{Huge}", EggNotes.EmptyRange)]
    [InlineData($"required|min:{Huge}|integer", EggNotes.EmptyRange)]
    [InlineData($"required|integer|between:{Huge},{Huge}", EggNotes.EmptyRange)]
    [InlineData($"required|numeric|max:-{Huge}", EggNotes.EmptyRange)]
    [InlineData($"required|max:-{Huge}|numeric", EggNotes.EmptyRange)]
    [InlineData($"required|digits:4|min:{Huge}", EggNotes.EmptyRange)]
    [InlineData($"required|min:{Huge}|digits:4", EggNotes.EmptyRange)]
    [InlineData($"required|string|min:{Huge}", EggNotes.LengthTooLong)] // texts that long exist; Pulsar keeps none
    [InlineData($"required|min:{Huge}|string", EggNotes.LengthTooLong)]
    [InlineData($"required|string|max:-{Huge}", EggNotes.EmptyRange)]
    [InlineData($"required|integer|in:5,12345678901234567890123456789012|min:{Huge}", EggNotes.NoAllowedValue)]
    [InlineData($"required|min:{Huge}|in:5,12345678901234567890123456789012|integer", EggNotes.NoAllowedValue)]
    [InlineData($"required|string|in:ab,cd|min:{Huge}", EggNotes.NoAllowedValue)]
    [InlineData($"required|integer|in:5,-12345678901234567890123456789012|max:-{Huge}", EggNotes.NoAllowedValue)]
    public void ABoundBeyondDecimalThatNothingMeetsLeavesTheVariableOutWithANote(string rules, string code)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "5", "rules": "{{rules}}" }]""";
        var conversion = EggConverter.Convert(Egg("./server", variables));

        Assert.True(conversion.IsSuccess, conversion.Error);
        var parsed = ManifestParser.Parse(System.Text.Encoding.UTF8.GetBytes(conversion.Manifest!));
        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors));
        Assert.Empty(parsed.Manifest!.VariableList);
        Assert.Contains(conversion.Notes, n => n.Code == code && n.Subject == "rate");
        Assert.False(EggConverter.Convert(Egg("./server -rate {{RATE}}", variables)).IsSuccess);
    }

    /// <summary>A huge bound on the open side of a range changes nothing the value could meet (Pulsar's own limit applies, and is noted).</summary>
    [Theory]
    [InlineData($"required|integer|min:1|max:{Huge}")]
    [InlineData($"required|max:{Huge}|integer|min:1")]
    [InlineData($"required|integer|min:-{Huge}|max:10")]
    [InlineData($"required|integer|between:-{Huge},{Huge}")]
    public void AHugeBoundOnTheOpenSideKeepsTheVariableWithTheOtherBound(string rules)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "5", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(VariableType.Integer, rate.Type);
        Assert.Null(VariableValues.Check(rate, "5"));
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.NumberRange, Subject: "rate" });
        Assert.DoesNotContain(conversion.Notes, n => n.Code == EggNotes.BoundIgnored);
        if (rules.Contains("min:1|", StringComparison.Ordinal) || rules.EndsWith("|min:1", StringComparison.Ordinal))
        {
            Assert.NotNull(VariableValues.Check(rate, "0"));
        }

        if (rules.Contains("max:10", StringComparison.Ordinal))
        {
            Assert.NotNull(VariableValues.Check(rate, "11"));
        }
    }

    /// <summary>In a list, a long value is compared with a long bound exactly (as digits, without overflow), in either order of the rules.</summary>
    [Theory]
    [InlineData("required|integer|in:5,12345678901234567890123456789012|min:12345678901234567890123456789012", "12345678901234567890123456789012", "5")]
    [InlineData("required|min:12345678901234567890123456789012|in:5,12345678901234567890123456789012|integer", "12345678901234567890123456789012", "5")]
    [InlineData("required|integer|in:5,12345678901234567890123456789012|max:12345678901234567890123456789011", "5", "12345678901234567890123456789012")]
    [InlineData("required|max:12345678901234567890123456789011|in:5,12345678901234567890123456789012|integer", "5", "12345678901234567890123456789012")]
    [InlineData("required|digits:32|in:00000000000000000000000000000042,12345678901234567890123456789012|min:12345678901234567890123456789013", "", "")]
    [InlineData("required|digits:32|in:00000000000000000000000000000042,12345678901234567890123456789012|max:12345678901234567890123456789011", "00000000000000000000000000000042", "12345678901234567890123456789012")]
    [InlineData("required|digits:32|in:00000000000000000000000000000042,12345678901234567890123456789012|min:12345678901234567890123456789012", "12345678901234567890123456789012", "00000000000000000000000000000042")]
    public void ALongBoundIsComparedExactlyWithLongListValues(string rules, string kept, string refused)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "5", "rules": "{{rules}}" }]""";
        var conversion = EggConverter.Convert(Egg("./server", variables));
        Assert.True(conversion.IsSuccess, conversion.Error);
        var parsed = ManifestParser.Parse(System.Text.Encoding.UTF8.GetBytes(conversion.Manifest!));
        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors));

        if (kept == "")
        {
            Assert.Empty(parsed.Manifest!.VariableList);
            Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.NoAllowedValue, Subject: "rate" });
            return;
        }

        var rate = Assert.Single(parsed.Manifest!.VariableList);
        Assert.Contains(kept, rate.Options!.Select(o => o.Value));
        Assert.Null(VariableValues.Check(rate, kept));
        if (refused != "")
        {
            Assert.NotNull(VariableValues.Check(rate, refused));
        }
    }

    [Fact]
    public void AnInListPulsarCannotKeepAsOptionsSaysSoAndKeepsTheOtherRules()
    {
        var values = string.Join(',', Enumerable.Range(1000, 70));
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "1000", "rules": "required|digits:4|in:{{values}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal("^[0-9]{4}$", rate.Pattern);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.ListRuleIgnored, Subject: "rate" });
    }

    /// <summary>
    /// A range no value of the variable's type satisfies (no whole number in 0.1 to 0.9, no 6-decimal number in 0.0000001 to
    /// 0.0000009, an inverted one) never becomes a range that admits values the egg forbade: the variable is left out, and the
    /// administrator is told which one and why.
    /// </summary>
    [Theory]
    [InlineData("required|integer|between:0.1,0.9")]
    [InlineData("required|numeric|between:0.0000001,0.0000009")]
    [InlineData("required|integer|between:-0.9,-0.1")]
    [InlineData("required|integer|between:10,1")] // inverted
    [InlineData("required|integer|min:5|max:4")]
    [InlineData("required|integer|min:99999999999999999999")] // above what a JSON number holds exactly
    public void ARangeWithNoRepresentableValueLeavesTheVariableOutWithANote(string rules)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "1", "rules": "{{rules}}" }]""";
        var conversion = EggConverter.Convert(Egg("./server", variables));

        Assert.True(conversion.IsSuccess, conversion.Error);
        var parsed = ManifestParser.Parse(System.Text.Encoding.UTF8.GetBytes(conversion.Manifest!));
        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors));
        Assert.Empty(parsed.Manifest!.VariableList);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.EmptyRange, Subject: "rate" });
    }

    [Fact]
    public void ARangeWithNoRepresentableValueThatTheStartupUsesFailsWithoutAdmittingForbiddenValues()
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "1", "rules": "required|integer|between:0.1,0.9" }]""";
        var conversion = EggConverter.Convert(Egg("./server -rate {{RATE}}", variables));

        Assert.False(conversion.IsSuccess);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.EmptyRange, Subject: "rate" });
    }

    /// <summary>Ranges with values stay: one possible value, bounds between whole numbers, negative bounds and a plain interval.</summary>
    [Theory]
    [InlineData("required|integer|between:5,5", 5, 5)]
    [InlineData("required|integer|between:4.5,5.5", 5, 5)]
    [InlineData("required|integer|between:-5.5,-0.5", -5, -1)]
    [InlineData("required|integer|between:-3,3", -3, 3)]
    [InlineData("required|integer|min:5", 5, 1_000_000_000)]
    [InlineData("required|integer|max:-5", -1_000_000_005, -5)] // no lower bound given: the default one never admits 0
    [InlineData("required|numeric|between:0.0000005,0.0000015", 0.000001, 0.000001)]
    public void ARangeWithValuesKeepsExactlyThem(string rules, double min, double max)
    {
        var variables = $$"""[{{AppId}}, { "name": "Rate", "env_variable": "RATE", "default_value": "1", "rules": "{{rules}}" }]""";
        var (manifest, conversion) = Convert(Egg("./server -rate {{RATE}}", variables));

        var rate = Assert.Single(manifest.VariableList);
        Assert.Equal(((decimal)min, (decimal)max), (rate.Min, rate.Max));
        Assert.DoesNotContain(conversion.Notes, n => n.Code == EggNotes.EmptyRange);
    }

    /// <summary>
    /// Two ports at the top of the range: the draft moves one to a free port (down, as there is nothing above) and says so,
    /// and the manifest the real validator accepts has distinct ports.
    /// </summary>
    [Fact]
    public void TwoPortsCollidingAt65535GetDistinctDefaultsAndANote()
    {
        var variables = $$"""
        [{{AppId}},
         { "name": "Query Port", "env_variable": "QUERY_PORT", "default_value": "65535", "rules": "required|numeric" },
         { "name": "Remote Port", "env_variable": "REMOTE_PORT", "default_value": "65535", "rules": "required|numeric" }]
        """;
        var (manifest, conversion) = Convert(Egg("./server -port {{SERVER_PORT}} -q {{QUERY_PORT}} -r {{REMOTE_PORT}}", variables));

        var defaults = manifest.PortList.Select(p => p.Default).ToList();
        Assert.Equal(defaults.Count, defaults.Distinct().Count());
        Assert.All(defaults, port => Assert.InRange(port, 1, 65535));
        Assert.Equal(65535, manifest.PortList.Single(p => p.Name == "query").Default);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.PortMoved, Subject: "remote" });
    }

    [Fact]
    public void AnEggsPortsThatTookTheFollowingNumberAreNotedToo()
    {
        var variables = $$"""
        [{{AppId}},
         { "name": "Query Port", "env_variable": "QUERY_PORT", "default_value": "27016", "rules": "required|numeric" },
         { "name": "Remote Port", "env_variable": "REMOTE_PORT", "default_value": "27016", "rules": "required|numeric" }]
        """;
        var (manifest, conversion) = Convert(Egg("./server -port {{SERVER_PORT}} -q {{QUERY_PORT}} -r {{REMOTE_PORT}}", variables));

        Assert.Equal(27017, manifest.PortList.Single(p => p.Name == "remote").Default);
        Assert.Contains(conversion.Notes, n => n is { Code: EggNotes.PortMoved, Subject: "remote" });
    }
}
