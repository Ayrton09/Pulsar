using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Pulsar.Agent.Core.Servers;

namespace Pulsar.Agent.Core.Tests;

/// <summary>
/// The agent's console over Satisfactory's HTTPS API (Pulsar 1.2.0) against a fake of the game's API, as a real server
/// answered on 2026-12-11: errors come with HTTP 200 and an <c>errorCode</c>, and a call that does not need an answer
/// gets 204.
/// </summary>
public sealed class SatisfactoryApiTests : IDisposable
{
    private readonly FakeApi _api = new();

    public void Dispose() => _api.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnUnclaimedServerIsClaimedWithTheRconPassword()
    {
        await using var session = await LogInAsync("pw-1");

        Assert.Equal("pw-1", _api.AdminPassword);
        Assert.Equal(["PasswordLogin", "PasswordlessLogin", "ClaimServer"], _api.Calls);
        await session.ExecuteAsync("status", Ct);
        Assert.Equal("Bearer admin-token", _api.LastAuthorization); // the claim's own token, not the first one
    }

    [Fact]
    public async Task AClaimedServerIsLoggedIntoAndOneClaimedWithAnotherPasswordIsRefused()
    {
        _api.AdminPassword = "pw-1";
        await using (await LogInAsync("pw-1"))
        {
            Assert.Equal(["PasswordLogin"], _api.Calls);
        }

        var refused = await Assert.ThrowsAsync<RconException>(() => LogInAsync("someone-else's"));

        Assert.True(refused.AuthenticationFailed);
        Assert.DoesNotContain("ClaimServer", _api.Calls.Skip(1));
    }

    [Fact]
    public async Task AServerClaimedWithAnEarlierPasswordIsGivenTheNewOne()
    {
        _api.AdminPassword = "old-2";

        await using (await LogInAsync("new", "old-1", "old-2"))
        {
            Assert.Equal("new", _api.AdminPassword);
            Assert.Equal(["PasswordLogin", "PasswordLogin", "PasswordLogin", "SetAdminPassword"], _api.Calls);
        }

        // Taken away: none of the earlier ones gets in any more.
        _api.Calls.Clear();
        await Assert.ThrowsAsync<RconException>(() => LogInAsync("newer", "old-1", "old-2"));
        Assert.DoesNotContain("SetAdminPassword", _api.Calls);
    }

    [Fact]
    public async Task AShutdownWithASaveNameSavesFirstAndAnApiTokenIsNeverMadeNorShown()
    {
        await using var session = await LogInAsync("pw");
        _api.Running = true;

        Assert.Equal("Game saved as pulsar. The server is shutting down.", await session.ExecuteAsync("shutdown pulsar", Ct));
        Assert.Equal(["SaveGame", "Shutdown"], _api.Calls.Where(c => c is "SaveGame" or "Shutdown"));

        Assert.StartsWith("Pulsar does not make API tokens", await session.ExecuteAsync("  Server.GenerateAPIToken ", Ct), StringComparison.Ordinal);
        Assert.DoesNotContain("RunCommand", _api.Calls);

        _api.CommandResult = "New Server API Authentication Token: ewoJInBsIjogIkFQSVRva2VuIgp9.ABCDEF";
        Assert.Equal("New Server API Authentication Token: ********", await session.ExecuteAsync("server.Something", Ct));
    }

    [Fact]
    public async Task ANewGameIsStartedOnlyOnAServerWithNoGameAndNoSave()
    {
        await using var session = await LogInAsync("pw");

        Assert.Equal("New game started in session World.", await session.ExecuteAsync("newgame true World", Ct));
        Assert.Equal(true, _api.NewGame?["bSkipOnboarding"]?.GetValue<bool>());
        Assert.Equal("World", _api.NewGame?["SessionName"]?.GetValue<string>());

        _api.Running = true;
        Assert.StartsWith("The server is running session", await session.ExecuteAsync("newgame false Other", Ct), StringComparison.Ordinal);
        Assert.Single(_api.Calls, "CreateNewGame");
    }

    [Fact]
    public async Task AServerWithSavesButNoGameLoadsItsNewestSave()
    {
        _api.Saves = [("World_autosave_1", "2026.12.11-21.25.19"), ("pulsar", "2026.12.11-21.30.02"), ("World_autosave_0", "2026.12.11-21.20.00")];
        await using var session = await LogInAsync("pw");

        Assert.Equal("The server has saves: loading its newest, pulsar.", await session.ExecuteAsync("newgame false World", Ct));
        Assert.Equal("pulsar", _api.Loaded);
        Assert.DoesNotContain("CreateNewGame", _api.Calls);
    }

    [Theory]
    [InlineData("newgame World")]
    [InlineData("newgame maybe World")]
    [InlineData("newgame true ../World")]
    [InlineData("save ../x")]
    [InlineData("save")]
    [InlineData("option FG.AutosaveInterval")]
    [InlineData("option Engine.Thing 1")]
    [InlineData("option FG.AutosaveInterval 1;2")]
    public async Task AWordWithArgumentsOfAnotherShapeOnlySaysHowToUseIt(string command)
    {
        await using var session = await LogInAsync("pw");
        _api.Running = true;
        var before = _api.Calls.Count;

        Assert.StartsWith("Usage:", await session.ExecuteAsync(command, Ct), StringComparison.Ordinal);
        Assert.Equal(before, _api.Calls.Count);
    }

    [Fact]
    public async Task AShutdownThatCannotSaveFirstIsNotPassedOn()
    {
        await using var session = await LogInAsync("pw");
        _api.Running = true;
        _api.FailSave = true;

        var refused = await Assert.ThrowsAsync<RconException>(() => session.ExecuteAsync("shutdown pulsar", Ct));
        Assert.True(refused.StopRefused);
        Assert.Contains("could not be saved", refused.Message, StringComparison.Ordinal);
        Assert.Contains("save_failed", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Shutdown", _api.Calls);

        // Whether a game runs could not be asked: not shut down either.
        _api.FailSave = false;
        _api.RefuseNext = "internal_error";
        _api.RefuseOnly = "QueryServerState";
        refused = await Assert.ThrowsAsync<RconException>(() => session.ExecuteAsync("shutdown pulsar", Ct));
        Assert.True(refused.StopRefused);
        Assert.DoesNotContain("Shutdown", _api.Calls);

        // No game: nothing to save, so it shuts down; and without a save name it quits as asked.
        _api.Running = false;
        Assert.Equal("No game is running: nothing to save. The server is shutting down.", await session.ExecuteAsync("shutdown pulsar", Ct));
        _api.Running = true;
        _api.FailSave = true;
        Assert.Equal("The server is shutting down.", await session.ExecuteAsync("shutdown", Ct));
        Assert.Equal(2, _api.Calls.Count(c => c == "Shutdown"));
    }

    [Theory]
    [InlineData("""{"data":{"serverGameState":{}}}""")]
    [InlineData("""{"data":{"serverGameState":{"isGameRunning":null}}}""")]
    [InlineData("""{"data":{"serverGameState":{"isGameRunning":"false"}}}""")]
    [InlineData("""{"data":{}}""")]
    [InlineData("{}")]
    [InlineData("""{"data":{"serverGameState":"x"}}""")]
    [InlineData("""{"data":{"serverGameState":[]}}""")]
    [InlineData("""{"data":{"serverGameState":7}}""")]
    public async Task AnAnswerThatDoesNotSayWhetherAGameRunsIsNeverTakenForNoGame(string body)
    {
        await using var session = await LogInAsync("pw");
        _api.Running = true;
        _api.StateBody = body;

        var refused = await Assert.ThrowsAsync<RconException>(() => session.ExecuteAsync("shutdown pulsar", Ct));
        Assert.True(refused.StopRefused);
        Assert.Contains("did not say whether a game is running", refused.Message, StringComparison.Ordinal);
        Assert.StartsWith("The server's answer did not say", await session.ExecuteAsync("save pulsar", Ct), StringComparison.Ordinal);
        Assert.StartsWith("The server's answer did not say", await session.ExecuteAsync("newgame true World", Ct), StringComparison.Ordinal);
        Assert.StartsWith("The server's answer did not say", await session.ExecuteAsync("status", Ct), StringComparison.Ordinal);
        Assert.DoesNotContain(_api.Calls, c => c is "SaveGame" or "Shutdown" or "LoadGame" or "CreateNewGame");

        // Told to quit without a save, it still does.
        Assert.Equal("The server is shutting down.", await session.ExecuteAsync("shutdown", Ct));
    }

    [Fact]
    public async Task AShutdownTheGameWouldNotTakeIsRefusedNotIgnored()
    {
        await using var session = await LogInAsync("pw");
        _api.Running = true;

        var refused = await Assert.ThrowsAsync<RconException>(() => session.ExecuteAsync("shutdown my world", Ct));
        Assert.True(refused.StopRefused);
        Assert.True((await Assert.ThrowsAsync<RconException>(() => session.ExecuteAsync("shutdown\u00a0pulsar", Ct))).StopRefused);
        Assert.DoesNotContain(_api.Calls, c => c is "SaveGame" or "Shutdown");
        Assert.Equal("Game saved as pulsar. The server is shutting down.", await session.ExecuteAsync("  SHUTDOWN pulsar ", Ct));
    }

    [Fact]
    public async Task ASaveNeedsARunningGameAndAnOptionIsApplied()
    {
        await using var session = await LogInAsync("pw");

        Assert.Equal("No game is running: nothing to save.", await session.ExecuteAsync("save pulsar", Ct));
        Assert.DoesNotContain("SaveGame", _api.Calls);

        _api.Running = true;
        Assert.Equal("Game saved as pulsar.", await session.ExecuteAsync("save pulsar", Ct));
        Assert.Equal("FG.AutosaveInterval set to 600.", await session.ExecuteAsync("option FG.AutosaveInterval 600", Ct));
        Assert.Equal("600", _api.Options["FG.AutosaveInterval"]);
        Assert.Equal("Session World: 1/4 players, tier 2.", await session.ExecuteAsync("status", Ct));
        Assert.Equal("The server is shutting down.", await session.ExecuteAsync("shutdown", Ct));
    }

    [Fact]
    public async Task OtherLinesGoToTheGamesConsoleAndItsRefusalsAreShown()
    {
        await using var session = await LogInAsync("pw");

        Assert.Equal("Unknown Console Command", await session.ExecuteAsync("help me", Ct));
        Assert.Equal("help me", _api.Command);

        _api.RefuseNext = "insufficient_scope";
        Assert.Equal("The server refused it: insufficient_scope (Nope).", await session.ExecuteAsync("status", Ct));
    }

    [Fact]
    public async Task AForgottenTokenLogsInAgainOnce()
    {
        await using var session = await LogInAsync("pw");
        _api.Running = true;
        _api.ForgetTokens();

        Assert.StartsWith("Session World", await session.ExecuteAsync("status", Ct), StringComparison.Ordinal);
        Assert.Equal(2, _api.Calls.Count(c => c == "PasswordLogin"));
    }

    [Fact]
    public async Task AnAnswerLargerThanExpectedIsRefused()
    {
        await using var session = await LogInAsync("pw");
        _api.Huge = true;

        await Assert.ThrowsAsync<RconException>(() => session.ExecuteAsync("status", Ct));
    }

    [Fact]
    public async Task EveryRequestCarriesItsLength()
    {
        await using var session = await LogInAsync("pw");

        Assert.All(_api.Lengths, length => Assert.True(length > 0));
    }

    private async Task<SatisfactoryApiSession> LogInAsync(string password, params string[] former)
    {
        var session = new SatisfactoryApiSession(new HttpClient(_api) { BaseAddress = new Uri("https://127.0.0.1/") }, TimeSpan.FromSeconds(5));
        try
        {
            await session.LogInAsync(password, former, Ct);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>The game's API, as a real server answered.</summary>
    private sealed class FakeApi : HttpMessageHandler
    {
        private readonly HashSet<string> _tokens = [];

        public string? AdminPassword { get; set; }

        public bool Running { get; set; }

        public List<(string Name, string At)> Saves { get; set; } = [];

        public List<string> Calls { get; } = [];

        public List<long> Lengths { get; } = [];

        public string? LastAuthorization { get; private set; }

        public JsonObject? NewGame { get; private set; }

        public string? Loaded { get; private set; }

        public string? Command { get; private set; }

        public string CommandResult { get; set; } = "Unknown Console Command";

        public string? RefuseNext { get; set; }


        public string? RefuseOnly { get; set; }


        public bool FailSave { get; set; }



        /// <summary>The whole body QueryServerState answers with (200), instead of the usual one.</summary>


        public string? StateBody { get; set; }

        public bool Huge { get; set; }

        public Dictionary<string, string> Options { get; } = [];

        public void ForgetTokens() => _tokens.Clear();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://127.0.0.1/api/v1", request.RequestUri!.ToString());
            Lengths.Add(request.Content!.Headers.ContentLength ?? -1);
            var body = JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!;
            var function = body["function"]!.GetValue<string>();
            var data = body["data"] as JsonObject ?? [];
            Calls.Add(function);
            LastAuthorization = request.Headers.Authorization?.ToString();
            var token = request.Headers.Authorization?.Parameter;
            if (Huge)
            {
                return Json(new string('x', 2 * 1024 * 1024));
            }

            switch (function)
            {
                case "PasswordLogin":
                    return AdminPassword is not null && data["Password"]!.GetValue<string>() == AdminPassword ? Token("admin-token") : Error("wrong_password");
                case "PasswordlessLogin":
                    return AdminPassword is null ? Token("initial-token") : Error("passwordless_login_not_possible");
                case "SetAdminPassword":
                    Assert.Contains(token!, _tokens);
                    AdminPassword = data["Password"]!.GetValue<string>();
                    _tokens.Clear();
                    return Token("admin-token-2");
                case "ClaimServer":
                    Assert.Equal("initial-token", token);
                    AdminPassword = data[nameof(AdminPassword)]!.GetValue<string>();
                    return Token("admin-token");
            }

            if (token is null || !_tokens.Contains(token))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"errorCode":"invalid_token"}""") };
            }

            if (RefuseNext is { } refused && (RefuseOnly is null || RefuseOnly == function))
            {
                RefuseNext = null;
                RefuseOnly = null;
                return Error(refused, "Nope");
            }

            switch (function)
            {
                case "QueryServerState" when StateBody is { } stateBody:
                    return Json(stateBody);
                case "QueryServerState":
                    return Json(new JsonObject
                    {
                        ["data"] = new JsonObject
                        {
                            ["serverGameState"] = new JsonObject
                            {
                                ["activeSessionName"] = Running ? "World" : "SERVER-SESSION1",
                                ["numConnectedPlayers"] = 1,
                                ["playerLimit"] = 4,
                                ["techTier"] = 2,
                                ["isGameRunning"] = Running,
                                ["isGamePaused"] = false,
                            },
                        },
                    }.ToJsonString());
                case "EnumerateSessions":
                    var headers = new JsonArray([.. Saves.Select(save => (JsonNode)new JsonObject { ["saveName"] = save.Name, ["saveDateTime"] = save.At })]);
                    var sessions = Saves.Count == 0 ? new JsonArray() : new JsonArray(new JsonObject { ["sessionName"] = "World", ["saveHeaders"] = headers });
                    return Json(new JsonObject { ["data"] = new JsonObject { ["sessions"] = sessions, ["currentSessionIndex"] = -1 } }.ToJsonString());
                case "CreateNewGame":
                    NewGame = data["NewGameData"] as JsonObject;
                    return new HttpResponseMessage(HttpStatusCode.Accepted);
                case "LoadGame":
                    Loaded = data["SaveName"]!.GetValue<string>();
                    return new HttpResponseMessage(HttpStatusCode.Accepted);
                case "SaveGame" when FailSave:
                    return Error("save_failed", "Disk full");
                case "SaveGame":
                case "Shutdown":
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case "ApplyServerOptions":
                    foreach (var (key, value) in (JsonObject)data["UpdatedServerOptions"]!)
                    {
                        Options[key] = value!.GetValue<string>();
                    }

                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case "RunCommand":
                    Command = data[nameof(Command)]!.GetValue<string>();
                    return Json(new JsonObject { ["data"] = new JsonObject { ["commandResult"] = CommandResult, ["returnValue"] = false } }.ToJsonString());
                default:
                    return Error("unknown_function");
            }
        }

        private HttpResponseMessage Token(string token)
        {
            _tokens.Add(token);
            return Json(new JsonObject { ["data"] = new JsonObject { ["authenticationToken"] = token } }.ToJsonString());
        }

        private static HttpResponseMessage Error(string code, string message = "") =>
            Json(new JsonObject { ["errorCode"] = code, ["errorMessage"] = message }.ToJsonString());

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
