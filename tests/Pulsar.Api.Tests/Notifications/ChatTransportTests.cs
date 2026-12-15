using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Pulsar.Application.Notifications;
using Pulsar.Domain.Notifications;
using Pulsar.Infrastructure.Notifications;

namespace Pulsar.Api.Tests.Notifications;

/// <summary>What each chat and push transport sends, how it reads answers, and that it never connects inside (1.2.0).</summary>
public sealed class ChatTransportTests
{
    private static readonly NotificationMessage s_message = new("Server <b>crashed</b>", "It stopped & <!channel> was not told.", NotificationSeverity.Error,
        [new NotificationField("Server", "Rust <main>")], "https://panel.example.com/servers/1");

    private static readonly NotificationSettings s_settings = NotificationSettings.Default(DateTimeOffset.UnixEpoch);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SlackGetsEscapedTextSoNothingMentionsAnyone()
    {
        var (request, body) = await SendAsync(new SlackTransport(Factory(out var handler), Protector.Instance), NotificationKind.Slack,
            new NotificationTarget("https://hooks.slack.com/services/T0123ABCD/" + "B0123ABCD/abcdefghijklmnopqrstuvwx", null, null), handler);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("hooks.slack.com", request.RequestUri!.Host);
        Assert.DoesNotContain("<!channel>", body, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("Server &lt;b&gt;crashed&lt;/b&gt;", json.RootElement.GetProperty("text").GetString());
        Assert.Equal("#E5484D", json.RootElement.GetProperty("attachments")[0].GetProperty("color").GetString());
    }

    [Fact]
    public async Task TelegramPostsEscapedHtmlToTheBotsChat()
    {
        var (request, body) = await SendAsync(new TelegramTransport(Factory(out var handler), Protector.Instance), NotificationKind.Telegram,
            new NotificationTarget(null, "123456789:AAH4fakeTokenFakeTokenFakeToken_-x", "-100123"), handler);
        Assert.Equal("https://api.telegram.org/bot123456789:AAH4fakeTokenFakeTokenFakeToken_-x/sendMessage", request.RequestUri!.ToString());
        using var json = JsonDocument.Parse(body);
        Assert.Equal("-100123", json.RootElement.GetProperty("chat_id").GetString());
        Assert.Equal("HTML", json.RootElement.GetProperty("parse_mode").GetString());
        var text = json.RootElement.GetProperty("text").GetString()!;
        Assert.StartsWith("<b>Server &lt;b&gt;crashed&lt;/b&gt;</b>", text, StringComparison.Ordinal);
        Assert.Contains("Rust &lt;main&gt;", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NtfyPublishesJsonForTheTopicWithItsToken()
    {
        var (request, body) = await SendAsync(new NtfyTransport(Factory(out var handler), Protector.Instance), NotificationKind.Ntfy,
            new NotificationTarget("https://ntfy.sh/pulsar-x9", "tk_abc", null), handler);
        Assert.Equal("https://ntfy.sh/", request.RequestUri!.ToString());
        Assert.Equal("Bearer tk_abc", request.Headers.Authorization!.ToString());
        using var json = JsonDocument.Parse(body);
        Assert.Equal("pulsar-x9", json.RootElement.GetProperty("topic").GetString());
        Assert.Equal(4, json.RootElement.GetProperty("priority").GetInt32());
        Assert.Equal("https://panel.example.com/servers/1", json.RootElement.GetProperty("click").GetString());
    }

    [Fact]
    public async Task GotifyPostsBelowItsBasePathWithTheApplicationKey()
    {
        var (request, _) = await SendAsync(new GotifyTransport(Factory(out var handler), Protector.Instance), NotificationKind.Gotify,
            new NotificationTarget("https://example.com/gotify/", "AbCdEf.123", null), handler);
        Assert.Equal("https://example.com/gotify/message", request.RequestUri!.ToString());
        Assert.Equal("AbCdEf.123", Assert.Single(request.Headers.GetValues("X-Gotify-Key")));
    }

    [Fact]
    public async Task MatrixSendsANoticeToTheRoomWithTheAccessToken()
    {
        var (request, body) = await SendAsync(new MatrixTransport(Factory(out var handler), Protector.Instance), NotificationKind.Matrix,
            new NotificationTarget("https://matrix.example.org", "syt_abc", "!room:example.org"), handler);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.StartsWith("https://matrix.example.org/_matrix/client/v3/rooms/%21room%3Aexample.org/send/m.room.message/pulsar-",
            request.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
        Assert.Equal("Bearer syt_abc", request.Headers.Authorization!.ToString());
        using var json = JsonDocument.Parse(body);
        Assert.Equal("m.notice", json.RootElement.GetProperty("msgtype").GetString());
        Assert.DoesNotContain("<main>", json.RootElement.GetProperty("formatted_body").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWebhookIsSignedOverItsTimestampAndBody()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        var (request, body) = await SendAsync(new WebhookTransport(Factory(out var handler), Protector.Instance, clock), NotificationKind.Webhook,
            new NotificationTarget("https://hooks.example.com/pulsar?key=1", "a-signing-secret-1234", null), handler);
        var timestamp = Assert.Single(request.Headers.GetValues("X-Pulsar-Timestamp"));
        Assert.Equal(clock.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), timestamp);
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(Encoding.UTF8.GetBytes("a-signing-secret-1234"),
            Encoding.UTF8.GetBytes(timestamp + "." + body)));
        Assert.Equal("sha256=" + expected, Assert.Single(request.Headers.GetValues("X-Pulsar-Signature")));
        using var json = JsonDocument.Parse(body);
        Assert.Equal("error", json.RootElement.GetProperty("severity").GetString());

        // Without a secret: not signed.
        var (unsigned, _) = await SendAsync(new WebhookTransport(Factory(out var plain), Protector.Instance, clock), NotificationKind.Webhook,
            new NotificationTarget("https://hooks.example.com/pulsar", null, null), plain);
        Assert.False(unsigned.Headers.Contains("X-Pulsar-Signature"));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, """{"ok":false,"parameters":{"retry_after":7}}""", true, 7.0)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"retry_after_ms":1500}""", true, 1.5)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"retry_after":"7"}""", true, 7.0)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"retry_after_ms":null}""", true, null)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"retry_after":"soon"}""", true, null)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"retry_after":-3}""", true, null)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"retry_after":{"s":1}}""", true, null)]
    [InlineData(HttpStatusCode.TooManyRequests, "[1,2]", true, null)]
    [InlineData(HttpStatusCode.TooManyRequests, "", true, null)]
    [InlineData(HttpStatusCode.Unauthorized, "", false, null)]
    [InlineData(HttpStatusCode.NotFound, "", false, null)]
    [InlineData(HttpStatusCode.BadGateway, "", true, null)]
    [InlineData(HttpStatusCode.Found, "", false, null)]
    [InlineData(HttpStatusCode.BadRequest, "", false, null)]
    public async Task AnswersBecomeRetriesOrFailures(HttpStatusCode status, string body, bool retryable, double? retryAfterSeconds)
    {
        var transport = new TelegramTransport(Factory(out var handler), Protector.Instance);
        handler.Answer = () => new HttpResponseMessage(status) { Content = new StringContent(body) };
        var failed = await Assert.ThrowsAsync<NotificationSendException>(() =>
            transport.SendAsync(Channel(NotificationKind.Telegram, new NotificationTarget(null, "123456789:AAH4fakeTokenFakeTokenFakeToken_-x", "1")), s_settings,
                s_message, Ct));
        Assert.Equal(retryable, failed.Retryable);
        Assert.Equal(retryAfterSeconds is { } s ? TimeSpan.FromSeconds(s) : null, failed.RetryAfter);
        Assert.DoesNotContain("AAH4fake", failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARetryAfterHeaderIsReadAsSecondsOrADate()
    {
        using var seconds = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        seconds.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30), await NotificationHttp.RetryAfterAsync(seconds, Ct));

        using var date = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        date.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(2));
        Assert.InRange((await NotificationHttp.RetryAfterAsync(date, Ct))!.Value, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(121));

        using var past = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("") };
        past.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(-2));
        Assert.Null(await NotificationHttp.RetryAfterAsync(past, Ct));

        using var far = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        far.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromDays(3));
        Assert.Equal(TimeSpan.FromHours(1), await NotificationHttp.RetryAfterAsync(far, Ct));
    }

    [Fact]
    public async Task AReceiverTricklingA429CannotHoldTheSender()
    {
        var transport = new TelegramTransport(Factory(out var handler), Protector.Instance);
        handler.Answer = () => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StreamContent(new EndlessStream()) };
        var started = System.Diagnostics.Stopwatch.StartNew();
        var failed = await Assert.ThrowsAsync<NotificationSendException>(() =>
            transport.SendAsync(Channel(NotificationKind.Telegram, new NotificationTarget(null, "123456789:AAH4fakeTokenFakeTokenFakeToken_-x", "1")), s_settings,
                s_message, Ct));
        Assert.True(failed.Retryable);
        Assert.Null(failed.RetryAfter);
        Assert.True(started.Elapsed < NotificationHttp.ErrorBodyTime + TimeSpan.FromSeconds(10), $"took {started.Elapsed}");
    }

    [Fact]
    public void RequestsDoNotPrintTheirSecrets()
    {
        var request = new Pulsar.Api.Notifications.NotificationChannelRequest("x", NotificationKind.Webhook, true, [NotificationEvent.ServerCrashed], null, "en",
            "https://hooks.example.com/secret-path", null, "signing-secret-value", null);
        Assert.DoesNotContain("secret-path", request.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("signing-secret-value", request.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStoredTargetIsCheckedAgainBeforeEveryPost()
    {
        var transport = new WebhookTransport(Factory(out var handler), Protector.Instance, TimeProvider.System);
        var failed = await Assert.ThrowsAsync<NotificationSendException>(() =>
            transport.SendAsync(Channel(NotificationKind.Webhook, new NotificationTarget("https://10.0.0.5/hook", null, null)), s_settings, s_message, Ct));
        Assert.False(failed.Retryable);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://127.0.0.1:9/")]
    [InlineData("https://localhost:9/")]
    [InlineData("https://[::1]:9/")]
    [InlineData("https://10.0.0.1:9/")]
    public async Task ThePanelNeverConnectsToItselfOrItsNetwork(string url)
    {
        using var client = new HttpClient(NotificationHttp.Handler());
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        var failed = await Assert.ThrowsAsync<NotificationSendException>(() => NotificationHttp.SendAsync(client, request, "Test", Ct));
        Assert.False(failed.Retryable);
        Assert.Contains("private network", failed.Message, StringComparison.Ordinal);
    }

    private static async Task<(HttpRequestMessage Request, string Body)> SendAsync(INotificationTransport transport, NotificationKind kind,
        NotificationTarget target, CapturingHandler handler)
    {
        await transport.SendAsync(Channel(kind, target), s_settings, s_message, Ct);
        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal("Pulsar", request.Headers.UserAgent.ToString());
        return (request, body);
    }

    private static NotificationChannel Channel(NotificationKind kind, NotificationTarget target) =>
        NotificationChannel.Create(kind, "test", [NotificationEvent.ServerCrashed], null, "en", true, Encoding.UTF8.GetBytes(target.Serialize()), null,
            DateTimeOffset.UnixEpoch).Value!;

    private static SingleClientFactory Factory(out CapturingHandler handler)
    {
        handler = new CapturingHandler();
        return new SingleClientFactory(handler);
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

        public Func<HttpResponseMessage> Answer { get; set; } = () => new HttpResponseMessage(HttpStatusCode.OK);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request, body));
            return Answer();
        }
    }

    /// <summary>A body that hands out one byte every second, forever.</summary>
    private sealed class EndlessStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            buffer.Span[0] = (byte)' ';
            return 1;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Protector : INotificationSecretProtector
    {
        public static Protector Instance { get; } = new();

        public byte[] Protect(string value) => Encoding.UTF8.GetBytes(value);

        public string Unprotect(byte[] protectedValue) => Encoding.UTF8.GetString(protectedValue);
    }
}
