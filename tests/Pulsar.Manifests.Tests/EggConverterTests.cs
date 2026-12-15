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
