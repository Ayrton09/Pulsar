using System.Net;
using Pulsar.Domain.Notifications;

namespace Pulsar.Domain.Tests.Notifications;

public sealed class NotificationTargetTests
{
    private const string TelegramToken = "123456789:AAH4fakeTokenFakeTokenFakeToken_-x";

    [Theory]
    [InlineData("https://hooks.slack.com/services/T0123ABCD/" + "B0123ABCD/abcdefghijklmnopqrstuvwx", true)]
    [InlineData("http://hooks.slack.com/services/T0123ABCD/" + "B0123ABCD/abcdefghijklmnopqrstuvwx", false)]
    [InlineData("https://hooks.slack.com:8443/services/T0123ABCD/" + "B0123ABCD/abcdefghijklmnopqrstuvwx", false)]
    [InlineData("https://hooks.slack.com.evil.example/services/T0123ABCD/" + "B0123ABCD/abcdefghijklmnopqrstuvwx", false)]
    [InlineData("https://hooks.slack.com/services/T0123ABCD/" + "B0123ABCD/abcdefghijklmnopqrstuvwx?x=1", false)]
    [InlineData("https://hooks.slack.com/services/T0123ABCD/" + "B0123ABCD/abc", false)]
    [InlineData("https://hooks.slack.com/workflows/T0123ABCD/" + "B0123ABCD/abcdefghijklmnopqrstuvwx", false)]
    public void SlackTakesOnlyItsIncomingWebhooks(string url, bool expected) =>
        Assert.Equal(expected, NotificationTarget.Checked(NotificationKind.Slack, url, null, null) is not null);

    [Theory]
    [InlineData(TelegramToken, "-1001234567890", true)]
    [InlineData(TelegramToken, "123456", true)]
    [InlineData(TelegramToken, "@pulsar_alerts", true)]
    [InlineData(TelegramToken, "@ab", false)]
    [InlineData(TelegramToken, "chat", false)]
    [InlineData("123:short", "123456", false)]
    [InlineData("123456789:AAH4fakeTokenFakeTokenFakeToken/../x", "123456", false)]
    [InlineData(null, "123456", false)]
    [InlineData(TelegramToken, null, false)]
    public void TelegramNeedsABotTokenAndAChat(string? token, string? chat, bool expected) =>
        Assert.Equal(expected, NotificationTarget.Checked(NotificationKind.Telegram, null, token, chat) is not null);

    [Fact]
    public void TelegramTakesNoAddress() =>
        Assert.Null(NotificationTarget.Checked(NotificationKind.Telegram, "https://evil.example", TelegramToken, "123"));

    [Theory]
    [InlineData("https://ntfy.sh/pulsar-alerts-x9", null, true)]
    [InlineData("https://ntfy.example.com/alerts", "tk_abcdefghijklmnopqrstuvwxyz123", true)]
    [InlineData("https://ntfy.sh/alerts", null, false)] // a short topic without a token: guessable
    [InlineData("https://ntfy.sh/alerts", "tk_abc", true)]
    [InlineData("https://ntfy.sh:8443/pulsar-alerts-x9", null, false)]
    [InlineData("https://ntfy.sh/a/b", null, false)] // one topic, at the root
    [InlineData("https://ntfy.sh/", null, false)]
    [InlineData("https://ntfy.sh/alerts?auth=x", null, false)]
    [InlineData("http://ntfy.sh/alerts", null, false)]
    [InlineData("https://ntfy.lan/alerts", null, false)]
    [InlineData("https://192.168.1.10/alerts", null, false)]
    [InlineData("https://ntfy.sh/alerts", "bad token!", false)]
    public void NtfyIsATopicOnAPublicServer(string url, string? token, bool expected) =>
        Assert.Equal(expected, NotificationTarget.Checked(NotificationKind.Ntfy, url, token, null) is not null);

    [Theory]
    [InlineData("https://push.example.com", "AbCdEf.123", true)]
    [InlineData("https://example.com/gotify/", "AbCdEf.123", true)]
    [InlineData("https://push.example.com", null, false)]
    [InlineData("https://push.example.com/?x=1", "AbCdEf.123", false)]
    [InlineData("https://localhost", "AbCdEf.123", false)]
    [InlineData("https://gotify", "AbCdEf.123", false)] // one label: a LAN name
    public void GotifyIsAPublicServerAndAnApplicationToken(string url, string? token, bool expected) =>
        Assert.Equal(expected, NotificationTarget.Checked(NotificationKind.Gotify, url, token, null) is not null);

    [Theory]
    [InlineData("https://matrix.example.org", "syt_abc_def", "!AbCdEf:example.org", true)]
    [InlineData("https://matrix.example.org", "syt_abc_def", "#alerts:example.org", false)] // a room id, not an alias
    [InlineData("https://matrix.example.org", null, "!AbCdEf:example.org", false)]
    [InlineData("https://matrix.example.org", "syt abc", "!AbCdEf:example.org", false)]
    [InlineData("https://10.0.0.5", "syt_abc_def", "!AbCdEf:example.org", false)]
    public void MatrixIsAServerATokenAndARoom(string url, string? token, string? room, bool expected) =>
        Assert.Equal(expected, NotificationTarget.Checked(NotificationKind.Matrix, url, token, room) is not null);

    [Theory]
    [InlineData("https://hooks.example.com/pulsar", null, true)]
    [InlineData("https://hooks.example.com/pulsar?key=abc", null, true)]
    [InlineData("https://hooks.example.com/pulsar", "a-signing-secret-1234", true)]
    [InlineData("https://hooks.example.com/pulsar", "short", false)]
    [InlineData("https://hooks.example.com/pulsar#x", null, false)]
    [InlineData("https://hooks.example.com:443/pulsar", null, true)]
    [InlineData("https://hooks.example.com:8443/pulsar", null, false)] // only 443
    [InlineData("https://[2606:4700:4700::1111]/x", null, false)] // IPv4 literals only
    [InlineData("https://user:pw@hooks.example.com/pulsar", null, false)]
    [InlineData("https://hooks.example.com./pulsar", null, false)]
    [InlineData("https://printer.local/x", null, false)]
    [InlineData("https://box.internal/x", null, false)]
    [InlineData("https://1.2.3.4.5/x", null, false)]
    [InlineData("https://169.254.169.254/latest", null, false)]
    [InlineData("https://[::1]/x", null, false)]
    [InlineData("https://[fd00::1]/x", null, false)]
    [InlineData("https://8.8.8.8/x", null, true)]
    [InlineData("https://exämple.com/x", null, false)] // an internationalized name
    [InlineData("https://hooks.example.com/a b", null, false)]
    [InlineData("https://hooks.example.com\\@evil.example/x", null, false)]
    public void AWebhookIsAnHttpsAddressOfAPublicHost(string url, string? secret, bool expected) =>
        Assert.Equal(expected, NotificationTarget.Checked(NotificationKind.Webhook, url, secret, null) is not null);

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("1.1.1.1", true)]
    [InlineData("0.1.2.3", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.0.0.8", false)]
    [InlineData("192.0.2.1", false)]
    [InlineData("192.88.99.1", false)]
    [InlineData("192.168.0.49", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("198.51.100.1", false)]
    [InlineData("203.0.113.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("64:ff9b::7f00:1", false)] // NAT64 of 127.0.0.1
    [InlineData("2002:7f00:1::", false)] // 6to4 of 127.0.0.1
    [InlineData("2001:0:4136:e378::1", false)] // Teredo
    [InlineData("2001:db8::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("2606:4700:4700::1111", true)]
    public void OnlyInternetAddressesArePublic(string address, bool expected) =>
        Assert.Equal(expected, NotificationTarget.IsPublicAddress(IPAddress.Parse(address)));

    [Fact]
    public void ATargetRoundTripsAndItsLabelHidesTheToken()
    {
        var target = NotificationTarget.Checked(NotificationKind.Matrix, " https://matrix.example.org ", "syt_secret", "!room:example.org")!;
        var read = NotificationTarget.Deserialize(target.Serialize());
        Assert.Equal(target, read);
        Assert.Equal("https://matrix.example.org", read!.Url);
        Assert.Equal("!room:example.org (matrix.example.org)", read.Label(NotificationKind.Matrix));
        Assert.DoesNotContain("syt_secret", read.Label(NotificationKind.Matrix), StringComparison.Ordinal);

        var ntfy = NotificationTarget.Checked(NotificationKind.Ntfy, "https://ntfy.sh/a-long-secret-topic-name", null, null)!;
        Assert.Equal("ntfy.sh", ntfy.Label(NotificationKind.Ntfy));
        Assert.Null(NotificationTarget.Deserialize("not json"));

        // A webhook's host may be its secret: only its last two labels are shown.
        Assert.Equal("*.on.aws", NotificationTarget.Checked(NotificationKind.Webhook, "https://abc123secret.lambda-url.us-east-1.on.aws/", null, null)!
            .Label(NotificationKind.Webhook));
        Assert.Equal("example.com", NotificationTarget.Checked(NotificationKind.Webhook, "https://example.com/x", null, null)!.Label(NotificationKind.Webhook));

        Assert.DoesNotContain("syt_secret", target.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("matrix.example.org", target.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryKindButEmailNeedsItsTarget()
    {
        var now = DateTimeOffset.UnixEpoch;
        foreach (var kind in Enum.GetValues<NotificationKind>().Where(k => k != NotificationKind.Email))
        {
            Assert.Equal(NotificationErrors.WebhookInvalid,
                NotificationChannel.Create(kind, "x", [NotificationEvent.ServerCrashed], null, "en", true, null, null, now).Error);
            Assert.True(NotificationChannel.Create(kind, "x", [NotificationEvent.ServerCrashed], null, "en", true, [1], null, now).IsSuccess);
        }
    }
}
