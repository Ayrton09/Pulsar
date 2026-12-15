using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Pulsar.Agent.Core.Processes;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Servers;

/// <summary>
/// Satisfactory's HTTPS API as the agent's remote console (<see cref="RconProtocol.Satisfactory"/>, Pulsar 1.2.0):
/// <c>POST https://&lt;game&gt;:&lt;port&gt;/api/v1</c> with <c>{ "function", "data" }</c>, on the game's own port over TCP,
/// with the certificate the server makes for itself (not checked: every connection's other end must be the server's own
/// game, as for every RCON, before anything is sent: docs/architecture/08, T18). The session logs in as administrator
/// with the RCON password; a server nobody has claimed yet is claimed with it first, so the same password is the one
/// players use in the game's Server Manager. Console commands are the API's functions the panel needs, each by a word
/// (<see cref="SatisfactoryApiSession"/>); anything else goes to the game's console (<c>RunCommand</c>).
/// </summary>
public sealed class SatisfactoryApiConnector : IRconConnector
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long one call may take: a save of a large factory takes a while.</summary>
    public TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Who listens where; null checks nothing (tests).</summary>
    public ILocalPeers? Peers { get; init; }

    public async Task<IRconSession> ConnectAsync(RconEndpoint endpoint, ProcessIdentity owner, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(owner);
        var peers = Peers;
        var connectTimeout = ConnectTimeout;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            // Always the game's own address and port, whatever the request names, and only to the server's own game.
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(connectTimeout);
                    try
                    {
                        await socket.ConnectAsync(endpoint.Address, endpoint.Port, timeout.Token);
                    }
                    catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !token.IsCancellationRequested))
                    {
                        throw new RconException($"Cannot connect to the Satisfactory API at {endpoint.Address}:{endpoint.Port}.", ex);
                    }

                    RconPeers.Verify(peers, socket, endpoint, owner);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            SslOptions =
            {
                // The game's own certificate, made by the server for itself and signed by no one: the check above, that
                // the connection's other end is the server's own game process on this machine, stands for it.
#pragma warning disable CA5359
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
#pragma warning restore CA5359
            },
        };
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, BaseAddress = new Uri("https://127.0.0.1/") };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Pulsar-Agent", "1"));
        var session = new SatisfactoryApiSession(http, AnswerTimeout);
        try
        {
            await session.LogInAsync(endpoint.Password, endpoint.Former ?? [], cancellationToken);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }
}

/// <summary>
/// One login to Satisfactory's API. The console's words:
/// <list type="bullet">
/// <item><c>status</c>: the session, its players and whether the game runs (<c>QueryServerState</c>).</item>
/// <item><c>save &lt;name&gt;</c>: saves the running game under that name (<c>SaveGame</c>); the server loads its newest save when it starts.</item>
/// <item><c>shutdown [save name]</c>: saves the running game under that name, if given, then stops the server
/// (<c>Shutdown</c>, which does not save by itself).</item>
/// <item><c>newgame &lt;true|false&gt; &lt;session&gt;</c>: while no game runs, loads the newest save (<c>LoadGame</c>), or
/// without saves starts a new game in that session, skipping the tutorial or not (<c>CreateNewGame</c>).</item>
/// <item><c>option &lt;FG.Name&gt; &lt;value&gt;</c>: one of the server's options (<c>ApplyServerOptions</c>).</item>
/// </list>
/// Anything else is a command of the game's console (<c>RunCommand</c>), except <c>server.GenerateAPIToken</c>, and API tokens
/// in its answers are hidden.
/// </summary>
internal sealed partial class SatisfactoryApiSession(HttpClient http, TimeSpan answerTimeout) : IRconSession
{
    private const int MaxAnswerLength = 1024 * 1024;
    private static readonly Uri s_api = new("api/v1", UriKind.Relative);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _token;
    private string _password = "";
    private IReadOnlyList<string> _former = [];

    /// <summary>
    /// Logs in as administrator. A server still claimed with one of the server's earlier RCON passwords (the game keeps
    /// its admin password, and a reinstall or a password taken away gives the server a new one) is logged into with it and
    /// given the new one; a server nobody has claimed (one started without <c>-AutoClaimServer</c>) is claimed with it.
    /// </summary>
    public async Task LogInAsync(string password, IReadOnlyList<string> former, CancellationToken cancellationToken)
    {
        _password = password;
        _former = former;
        var login = await PasswordLoginAsync(password, cancellationToken);
        if (login.Error is null)
        {
            _token = Token(login);
            return;
        }

        if (login.Error != "wrong_password")
        {
            throw new RconException($"The Satisfactory API refused the login: {login.Error}.");
        }

        foreach (var earlier in former)
        {
            var old = await PasswordLoginAsync(earlier, cancellationToken);
            if (old.Error is not null)
            {
                continue;
            }

            _token = Token(old);
            var changed = await CallAsync("SetAdminPassword", new JsonObject { ["Password"] = password }, cancellationToken);
            _token = changed.Error is null
                ? Token(changed)
                : throw new RconException($"The Satisfactory server's admin password could not be changed: {changed.Error}.");
            return;
        }

        // Unclaimed: whoever reaches the API first may claim it, so the agent does it at once.
        var initial = await CallAsync("PasswordlessLogin", new JsonObject { ["MinimumPrivilegeLevel"] = "InitialAdmin" }, cancellationToken);
        if (initial.Error is not null)
        {
            throw new RconException("The Satisfactory server is claimed with another admin password: set the server's RCON password to it, or reset the server's settings.")
            {
                AuthenticationFailed = true,
            };
        }

        _token = Token(initial);
        var claimed = await CallAsync("ClaimServer", new JsonObject { ["ServerName"] = "Pulsar", ["AdminPassword"] = password }, cancellationToken);
        _token = claimed.Error is null
            ? Token(claimed)
            : throw new RconException($"The Satisfactory server could not be claimed: {claimed.Error}.");
    }

    private Task<Answer> PasswordLoginAsync(string password, CancellationToken cancellationToken) =>
        CallAsync("PasswordLogin", new JsonObject { ["MinimumPrivilegeLevel"] = "Administrator", ["Password"] = password }, cancellationToken);

    public async Task<string> ExecuteAsync(string command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var parts = command.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var word = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
        var rest = parts.Length > 1 ? parts[1] : "";
        // Read as the validator and the supervisor read it (Pulsar.Manifests.SatisfactoryShutdown).
        if (SatisfactoryShutdown.IsShutdown(command, out var shutdownValid, out _) && !shutdownValid)
        {
            throw new RconException("Not shut down: usage is shutdown [save name] (letters, digits, - and _).") { StopRefused = true };
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            return word switch
            {
                "status" => Status(await AuthorizedAsync("QueryServerState", [], cancellationToken)),
                "save" => await SaveAsync(rest, cancellationToken),
                "shutdown" => await ShutdownAsync(rest, cancellationToken),
                "newgame" => await NewGameAsync(rest, cancellationToken),
                "option" => await OptionAsync(rest, cancellationToken),
                "" => "",
                // A long-lived API token printed to every console viewer would outlive their access (docs/architecture/08, T64).
                "server.generateapitoken" => "Pulsar does not make API tokens: they would outlive the access of whoever reads the console.",
                _ => Masked(Ran(await AuthorizedAsync("RunCommand", new JsonObject { ["Command"] = command.Trim() }, cancellationToken))),
            };
        }
        finally
        {
            _lock.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        http.Dispose();
        _lock.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<string> NewGameAsync(string session, CancellationToken cancellationToken)
    {
        var parts = session.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !bool.TryParse(parts[0], out var skipTutorial) || !SessionName().IsMatch(parts[1]))
        {
            return "Usage: newgame <skip the tutorial: true or false> <session> (letters, digits, spaces, - and _).";
        }

        session = parts[1];

        var state = await AuthorizedAsync("QueryServerState", [], cancellationToken);
        if (Fail(state) is { } stateError)
        {
            return stateError;
        }

        if (GameRunning(state) is not { } running)
        {
            return Unknown;
        }

        if (running)
        {
            return $"The server is running session {state.Data?["serverGameState"]?["activeSessionName"]}: no new game.";
        }

        // Saves but none loaded (the game keeps which session it loads per port: a server moved to another port has
        // none): its newest save, never a new game over them.
        var sessions = await AuthorizedAsync("EnumerateSessions", [], cancellationToken);
        if (Fail(sessions) is { } sessionsError)
        {
            return sessionsError;
        }

        var newest = (sessions.Data?["sessions"] as JsonArray ?? [])
            .SelectMany(session => session?["saveHeaders"] as JsonArray ?? [])
            .Select(header => (Name: header?["saveName"]?.GetValue<string>(), At: header?["saveDateTime"]?.GetValue<string>() ?? ""))
            .Where(save => save.Name is not null && SaveName().IsMatch(save.Name))
            .OrderByDescending(save => save.At, StringComparer.Ordinal)
            .Select(save => save.Name)
            .FirstOrDefault();
        if (newest is { } saveName)
        {
            var loaded = await AuthorizedAsync("LoadGame", new JsonObject { ["SaveName"] = saveName, ["EnableAdvancedGameSettings"] = false }, cancellationToken);
            return Done(loaded, $"The server has saves: loading its newest, {saveName}.");
        }

        var created = await AuthorizedAsync("CreateNewGame", new JsonObject
        {
            ["NewGameData"] = new JsonObject
            {
                ["SessionName"] = session,
                ["MapName"] = "",
                ["StartingLocation"] = "",
                ["bSkipOnboarding"] = skipTutorial,
            },
        }, cancellationToken);
        return Done(created, $"New game started in session {session}.");
    }

    private async Task<string> SaveAsync(string name, CancellationToken cancellationToken)
    {
        if (!SaveName().IsMatch(name))
        {
            return "Usage: save <name> (letters, digits, - and _).";
        }

        // Without a game the server never answers a save.
        var state = await AuthorizedAsync("QueryServerState", [], cancellationToken);
        return Fail(state)
            ?? (GameRunning(state) switch
            {
                true => Done(await AuthorizedAsync("SaveGame", new JsonObject { ["SaveName"] = name }, cancellationToken), $"Game saved as {name}."),
                false => "No game is running: nothing to save.",
                null => Unknown,
            });
    }

    /// <summary>
    /// Stops the server, saving the running game first under the name given (one stop step: they never race). The game
    /// does not save as it quits, so when that save, or the question whether a game runs, fails it is not told to quit:
    /// a <see cref="RconException"/> with <see cref="RconException.StopRefused"/> says why. Without a name it quits
    /// without saving, as asked.
    /// </summary>
    private async Task<string> ShutdownAsync(string save, CancellationToken cancellationToken)
    {
        if (save.Length > 0 && !SaveName().IsMatch(save))
        {
            // Not passed on: a stop sending it would otherwise leave the game to its timeout, unsaved.
            throw new RconException("Not shut down: usage is shutdown [save name] (letters, digits, - and _).") { StopRefused = true };
        }

        var saved = "";
        if (save.Length > 0)
        {
            Answer state;
            try
            {
                state = await AuthorizedAsync("QueryServerState", [], cancellationToken);
            }
            catch (RconException ex)
            {
                throw new RconException($"Not shut down: whether a game is running could not be asked ({ex.Message}).", ex) { StopRefused = true };
            }

            if (Fail(state) is { } refused)
            {
                throw new RconException($"Not shut down: whether a game is running could not be asked ({refused})") { StopRefused = true };
            }

            if (GameRunning(state) is not { } running)
            {
                throw new RconException($"Not shut down: {Unknown}") { StopRefused = true };
            }

            if (running)
            {
                Answer result;
                try
                {
                    result = await AuthorizedAsync("SaveGame", new JsonObject { ["SaveName"] = save }, cancellationToken);
                }
                catch (RconException ex)
                {
                    throw new RconException($"Not shut down: the game could not be saved ({ex.Message}).", ex) { StopRefused = true };
                }

                if (Fail(result) is { } failed)
                {
                    throw new RconException($"Not shut down: the game could not be saved ({failed})") { StopRefused = true };
                }

                saved = $"Game saved as {save}. ";
            }
            else
            {
                saved = "No game is running: nothing to save. ";
            }
        }

        return saved + Done(await AuthorizedAsync("Shutdown", [], cancellationToken), "The server is shutting down.");
    }

    /// <summary>An API token in the game's answer, hidden.</summary>
    private static string Masked(string answer) => TokenLine().Replace(answer, "$1********");

    /// <summary>
    /// Whether a game runs, as the game said it: true or false only when its answer says so; null for an answer without it
    /// (or of another shape), which never counts as "no game" (that would skip a save, or load over a running game).
    /// </summary>
    private static bool? GameRunning(Answer state) =>
        state.Data?["serverGameState"] is JsonObject game && game.TryGetPropertyValue("isGameRunning", out var running)
            ? running?.GetValueKind() switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    private const string Unknown = "The server's answer did not say whether a game is running: nothing was done.";

    private async Task<string> OptionAsync(string text, CancellationToken cancellationToken)
    {
        var parts = text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !OptionName().IsMatch(parts[0]) || !OptionValue().IsMatch(parts[1]))
        {
            return "Usage: option <FG.Name> <value>.";
        }

        var applied = await AuthorizedAsync("ApplyServerOptions", new JsonObject { ["UpdatedServerOptions"] = new JsonObject { [parts[0]] = parts[1] } },
            cancellationToken);
        return Done(applied, $"{parts[0]} set to {parts[1]}.");
    }

    /// <summary>A call with the session's token, logging in again once if the server forgot it (a restarted game's API).</summary>
    private async Task<Answer> AuthorizedAsync(string function, JsonObject data, CancellationToken cancellationToken)
    {
        var answer = await CallAsync(function, data, cancellationToken);
        if (answer.Status is 401 || answer.Error is "invalid_token" or "token_expired")
        {
            await LogInAsync(_password, _former, cancellationToken);
            answer = await CallAsync(function, (JsonObject)data.DeepClone(), cancellationToken);
        }

        return answer;
    }

    private async Task<Answer> CallAsync(string function, JsonObject data, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, s_api)
        {
            // With its length: the game's HTTP server refuses a body sent in chunks (missing_content_length_header).
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(new JsonObject { ["function"] = function, ["data"] = data }.ToJsonString()))
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") },
            },
        };
        if (_token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(answerTimeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var body = await ReadAsync(response, timeout.Token);
            var json = body.Length == 0 ? null : JsonNode.Parse(body) as JsonObject;
            return new Answer((int)response.StatusCode, json?["errorCode"]?.GetValue<string>(), json?["data"] as JsonObject,
                json?["errorMessage"]?.GetValue<string>());
        }
        catch (RconException)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.InnerException is RconException inner)
        {
            throw inner;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new RconException($"The Satisfactory API did not answer {function}.", ex) { ConnectionLost = ex is not JsonException };
        }
    }

    private static async Task<string> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > MaxAnswerLength)
        {
            throw new RconException("The Satisfactory API's answer is larger than expected.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxAnswerLength)
            {
                throw new RconException("The Satisfactory API's answer is larger than expected.");
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static string Token(Answer answer) =>
        answer.Data?["authenticationToken"]?.GetValue<string>() is { Length: > 0 and <= 4096 } token
            ? token
            : throw new RconException("The Satisfactory API gave no token.");

    private static string? Fail(Answer answer) =>
        answer.Error is { } error ? $"The server refused it: {Short(error)}{(answer.Message is { Length: > 0 } m ? $" ({Short(m)})" : "")}."
        : answer.Status >= 400 ? $"The server answered {answer.Status.ToString(CultureInfo.InvariantCulture)}." : null;

    private static string Done(Answer answer, string success) => Fail(answer) ?? success;

    private static string Ran(Answer answer) => Fail(answer) ?? (answer.Data?["commandResult"]?.GetValue<string>() ?? "").TrimEnd();

    private static string Status(Answer answer)
    {
        if (Fail(answer) is { } error)
        {
            return error;
        }

        var state = answer.Data?["serverGameState"];
        if (GameRunning(answer) is not { } running)
        {
            return Unknown;
        }

        return running
            ? $"Session {state?["activeSessionName"]}: {state?["numConnectedPlayers"]}/{state?["playerLimit"]} players, tier {state?["techTier"]}"
              + (state?["isGamePaused"]?.GetValueKind() == JsonValueKind.True ? ", paused." : ".")
            : "No game is running: start one with newgame <skip the tutorial: true or false> <session>.";
    }

    private static string Short(string text)
    {
        var line = new string([.. text.Select(c => char.IsControl(c) ? ' ' : c)]);
        return line.Length <= 200 ? line : line[..200] + "…";
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SaveName();

    [GeneratedRegex(@"^[A-Za-z0-9_-][A-Za-z0-9 _-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SessionName();

    [GeneratedRegex(@"^FG\.[A-Za-z]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex OptionName();

    [GeneratedRegex(@"^[A-Za-z0-9.]{1,32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex OptionValue();

    [GeneratedRegex(@"(Token:\s*)\S+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex TokenLine();

    private sealed record Answer(int Status, string? Error, JsonObject? Data, string? Message);
}
