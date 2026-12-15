using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pulsar.Application.Notifications;
using Pulsar.Domain.Notifications;

namespace Pulsar.Infrastructure.Notifications;

/// <summary>
/// The HTTP client every chat and push transport posts through (docs/architecture/08, T68): no redirects, no proxy, no
/// request logging (addresses and headers hold tokens), and a connect step that resolves the host itself, refuses it
/// when any address it resolves to is not on the internet, and connects to the addresses it checked, so a name cannot
/// point the panel at itself or its network, not even by answering differently the second time (DNS rebinding).
/// </summary>
internal static class NotificationHttp
{
    public const string ClientName = "Pulsar.Notifications";
    public const int MaxErrorBody = 16 * 1024;

    /// <summary>How long a 429's body may take to read for its delay: a receiver trickling it cannot hold the sender.</summary>
    public static readonly TimeSpan ErrorBodyTime = TimeSpan.FromSeconds(5);

    public static SocketsHttpHandler Handler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = ConnectAsync,
    };

    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var host = context.DnsEndPoint.Host.Trim('[', ']');
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, cancellationToken);
        if (addresses.Length == 0 || !addresses.All(NotificationTarget.IsPublicAddress))
        {
            throw new LocalAddressException();
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Sends <paramref name="request"/> and turns anything but success into a <see cref="NotificationSendException"/>.</summary>
    public static async Task SendAsync(HttpClient client, HttpRequestMessage request, string service, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.InnerException is LocalAddressException || ex.GetBaseException() is LocalAddressException)
        {
            throw new NotificationSendException($"{service}: the address resolves to this machine or a private network, which the panel does not post to.",
                retryable: false, innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new NotificationSendException($"{service} could not be reached: {ex.HttpRequestError}.", retryable: true, innerException: ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new NotificationSendException($"{service} did not answer in time.", retryable: true, innerException: ex);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                return;
            }

            var status = (int)response.StatusCode;
            throw response.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => new NotificationSendException($"{service} is limiting the messages ({status}).", retryable: true,
                    await RetryAfterAsync(response, cancellationToken)),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    new NotificationSendException($"{service} refused the token or address ({status}): set the channel again.", retryable: false),
                HttpStatusCode.NotFound or HttpStatusCode.Gone =>
                    new NotificationSendException($"{service} does not know the address, topic, chat or room ({status}).", retryable: false),
                HttpStatusCode.RequestTimeout => new NotificationSendException($"{service} did not answer in time ({status}).", retryable: true),
                _ when status >= 500 => new NotificationSendException($"{service} failed ({status}).", retryable: true),
                _ when status is >= 300 and < 400 => new NotificationSendException($"{service} answered with a redirect ({status}), which the panel does not follow.",
                    retryable: false),
                _ => new NotificationSendException($"{service} refused the message ({status}).", retryable: false),
            };
        }
    }

    /// <summary>
    /// Retry-After (seconds or a date), or a JSON body's retry_after (seconds, also Telegram's parameters.retry_after) or
    /// retry_after_ms, as a number or a numeric string; null when none is usable (the usual retry delays apply). Never
    /// throws for what a receiver sends.
    /// </summary>
    public static async Task<TimeSpan?> RetryAfterAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.Headers.RetryAfter is { } header)
        {
            var wait = header.Delta ?? (header.Date is { } date ? date - DateTimeOffset.UtcNow : null);
            if (wait is { } usable)
            {
                return Bounded(usable);
            }
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ErrorBodyTime);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[MaxErrorBody];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), deadline.Token)) > 0)
            {
                read += n;
            }

            using var body = JsonDocument.Parse(buffer.AsMemory(0, read));
            var root = body.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object)
            {
                root = parameters;
            }

            if (Number(root, "retry_after") is { } seconds)
            {
                return Bounded(TimeSpan.FromSeconds(Math.Min(seconds, 3600)));
            }

            return Number(root, "retry_after_ms") is { } ms ? Bounded(TimeSpan.FromMilliseconds(Math.Min(ms, 3_600_000))) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null; // no hint: the usual retry delays apply
        }
    }

    // A finite, non-negative number, given as a JSON number or a numeric string.
    private static double? Number(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return null;
        }

        var number = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetDouble(out var n) => n,
            JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) => n,
            _ => double.NaN,
        };
        return double.IsFinite(number) && number >= 0 ? number : null;
    }

    private static TimeSpan? Bounded(TimeSpan wait) =>
        wait <= TimeSpan.Zero ? null : wait < TimeSpan.FromHours(1) ? wait : TimeSpan.FromHours(1);

    public static string Clip(string? text, int length) =>
        string.IsNullOrEmpty(text) ? "-" : text.Length <= length ? text : string.Concat(text.AsSpan(0, length - 1), "…");

    public static string Html(string text) => WebUtility.HtmlEncode(text);

    /// <summary>The message as plain text: title, text, one line per field, and the link.</summary>
    public static string Plain(NotificationMessage message, bool withTitle)
    {
        var text = new StringBuilder();
        if (withTitle)
        {
            text.Append(Clip(message.Title, 256)).Append('\n');
        }

        text.Append(Clip(message.Text, 2000));
        foreach (var field in message.Fields.Take(20))
        {
            text.Append('\n').Append(Clip(field.Name, 100)).Append(": ").Append(Clip(field.Value, 300));
        }

        if (IsLink(message.Link))
        {
            text.Append('\n').Append(message.Link);
        }

        return text.ToString();
    }

    /// <summary>The message as simple HTML (Telegram, Matrix): everything escaped, the title bold.</summary>
    public static string HtmlText(NotificationMessage message)
    {
        var text = new StringBuilder();
        text.Append("<b>").Append(Html(Clip(message.Title, 256))).Append("</b>\n").Append(Html(Clip(message.Text, 2000)));
        foreach (var field in message.Fields.Take(20))
        {
            text.Append("\n<b>").Append(Html(Clip(field.Name, 100))).Append(":</b> ").Append(Html(Clip(field.Value, 300)));
        }

        if (IsLink(message.Link))
        {
            text.Append("\n<a href=\"").Append(Html(message.Link!)).Append("\">Pulsar</a>");
        }

        return text.ToString();
    }

    public static bool IsLink(string? link) =>
        link is { Length: > 0 and <= 2048 } && Uri.TryCreate(link, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static ByteArrayContent JsonContent(object payload)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload, Json));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }
}

/// <summary>A notification address resolved to an address the panel does not post to.</summary>
internal sealed class LocalAddressException : IOException
{
    public LocalAddressException()
        : base("The address resolves to a loopback, private or reserved address.")
    {
    }

    public LocalAddressException(string message)
        : base(message)
    {
    }

    public LocalAddressException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The common part of the chat and push transports: reading and re-checking the channel's target.</summary>
internal abstract class TargetTransport(IHttpClientFactory clients, INotificationSecretProtector secrets) : INotificationTransport
{
    public abstract NotificationKind Kind { get; }

    protected abstract string Service { get; }

    public async Task SendAsync(NotificationChannel channel, NotificationSettings settings, NotificationMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(message);
        string stored;
        try
        {
            stored = channel.WebhookUrlProtected is { } bytes ? secrets.Unprotect(bytes) : throw new NotificationSendException("The channel has no target.", false);
        }
        catch (CryptographicException ex)
        {
            throw new NotificationSendException("The channel's target cannot be read with this panel's keys: set it again.", retryable: false,
                innerException: ex);
        }

        // Checked again before every post, as when it was set.
        var target = NotificationTarget.Deserialize(stored) is { } read ? NotificationTarget.Checked(Kind, read.Url, read.Token, read.Chat) : null;
        if (target is null)
        {
            throw new NotificationSendException("The channel's target is not valid any more: set it again.", retryable: false);
        }

        using var request = Request(target, message);
        request.Headers.UserAgent.ParseAdd("Pulsar");
        await NotificationHttp.SendAsync(clients.CreateClient(NotificationHttp.ClientName), request, Service, cancellationToken);
    }

    protected abstract HttpRequestMessage Request(NotificationTarget target, NotificationMessage message);

    protected static string Color(NotificationSeverity severity) => severity switch
    {
        NotificationSeverity.Error => "#E5484D",
        NotificationSeverity.Warning => "#F5A524",
        _ => "#30A46C",
    };

    // The server's base address and a path below it (Gotify and Matrix may sit under a reverse proxy's path).
    protected static Uri Below(string baseUrl, string path)
    {
        var root = new Uri(baseUrl);
        return new Uri(root, root.AbsolutePath.TrimEnd('/') + path);
    }
}

/// <summary>Slack incoming webhook: one attachment, colored by severity; everything escaped, so nothing mentions anyone.</summary>
internal sealed class SlackTransport(IHttpClientFactory clients, INotificationSecretProtector secrets) : TargetTransport(clients, secrets)
{
    public override NotificationKind Kind => NotificationKind.Slack;

    protected override string Service => "Slack";

    protected override HttpRequestMessage Request(NotificationTarget target, NotificationMessage message) => new(HttpMethod.Post, target.Url)
    {
        Content = NotificationHttp.JsonContent(new
        {
            text = Escape(NotificationHttp.Clip(message.Title, 256)),
            attachments = new[]
            {
                new
                {
                    color = Color(message.Severity),
                    text = Escape(NotificationHttp.Clip(message.Text, 3000)),
                    fields = message.Fields.Take(10).Select(f => new { title = Escape(NotificationHttp.Clip(f.Name, 100)), value = Escape(NotificationHttp.Clip(f.Value, 300)), @short = true })
                        .ToArray(),
                    footer = NotificationHttp.IsLink(message.Link) ? Escape(message.Link!) : "Pulsar",
                },
            },
        }),
    };

    // Slack's mrkdwn: & < > are the only characters to escape; <!here>, <@user> and links need a literal '<'.
    private static string Escape(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal);
}

/// <summary>Telegram bot: sendMessage with HTML (escaped), no link preview.</summary>
internal sealed class TelegramTransport(IHttpClientFactory clients, INotificationSecretProtector secrets) : TargetTransport(clients, secrets)
{
    private const int MaxLength = 4096;

    public override NotificationKind Kind => NotificationKind.Telegram;

    protected override string Service => "Telegram";

    protected override HttpRequestMessage Request(NotificationTarget target, NotificationMessage message)
    {
        var html = NotificationHttp.HtmlText(message);
        var plain = html.Length > MaxLength;
        var text = plain ? NotificationHttp.Clip(NotificationHttp.Plain(message, withTitle: true), MaxLength) : html;
        return new HttpRequestMessage(HttpMethod.Post, $"https://{NotificationTarget.TelegramHost}/bot{target.Token}/sendMessage")
        {
            Content = NotificationHttp.JsonContent(new
            {
                chat_id = target.Chat,
                text,
                parse_mode = plain ? null : "HTML",
                link_preview_options = new { is_disabled = true },
            }),
        };
    }
}

/// <summary>ntfy: a JSON message published to the server's root, for the target's topic.</summary>
internal sealed class NtfyTransport(IHttpClientFactory clients, INotificationSecretProtector secrets) : TargetTransport(clients, secrets)
{
    public override NotificationKind Kind => NotificationKind.Ntfy;

    protected override string Service => "ntfy";

    protected override HttpRequestMessage Request(NotificationTarget target, NotificationMessage message)
    {
        var topic = new Uri(target.Url!);
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(topic, "/"))
        {
            Content = NotificationHttp.JsonContent(new
            {
                topic = topic.AbsolutePath.Trim('/'),
                title = NotificationHttp.Clip(message.Title, 256),
                message = NotificationHttp.Clip(NotificationHttp.Plain(message, withTitle: false), 3500),
                priority = message.Severity == NotificationSeverity.Error ? 4 : 3,
                tags = new[] { message.Severity switch { NotificationSeverity.Error => "rotating_light", NotificationSeverity.Warning => "warning", _ => "white_check_mark" } },
                click = NotificationHttp.IsLink(message.Link) ? message.Link : null,
            }),
        };
        if (target.Token is { } token)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }
}

/// <summary>Gotify: POST /message with the application token in a header.</summary>
internal sealed class GotifyTransport(IHttpClientFactory clients, INotificationSecretProtector secrets) : TargetTransport(clients, secrets)
{
    public override NotificationKind Kind => NotificationKind.Gotify;

    protected override string Service => "Gotify";

    protected override HttpRequestMessage Request(NotificationTarget target, NotificationMessage message)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Below(target.Url!, "/message"))
        {
            Content = NotificationHttp.JsonContent(new
            {
                title = NotificationHttp.Clip(message.Title, 256),
                message = NotificationHttp.Clip(NotificationHttp.Plain(message, withTitle: false), 3500),
                priority = message.Severity switch { NotificationSeverity.Error => 8, NotificationSeverity.Warning => 5, _ => 3 },
                extras = NotificationHttp.IsLink(message.Link)
                    ? new Dictionary<string, object> { ["client::notification"] = new { click = new { url = message.Link } } }
                    : null,
            }),
        };
        request.Headers.Add("X-Gotify-Key", target.Token);
        return request;
    }
}

/// <summary>Matrix: an m.notice (plain text and escaped HTML) sent to the room with the bot's access token.</summary>
internal sealed class MatrixTransport(IHttpClientFactory clients, INotificationSecretProtector secrets) : TargetTransport(clients, secrets)
{
    public override NotificationKind Kind => NotificationKind.Matrix;

    protected override string Service => "Matrix";

    protected override HttpRequestMessage Request(NotificationTarget target, NotificationMessage message)
    {
        var transaction = "pulsar-" + Guid.NewGuid().ToString("N");
        var path = $"/_matrix/client/v3/rooms/{Uri.EscapeDataString(target.Chat!)}/send/m.room.message/{transaction}";
        var request = new HttpRequestMessage(HttpMethod.Put, Below(target.Url!, path))
        {
            Content = NotificationHttp.JsonContent(new
            {
                msgtype = "m.notice",
                body = NotificationHttp.Plain(message, withTitle: true),
                format = "org.matrix.custom.html",
                formatted_body = NotificationHttp.HtmlText(message).Replace("\n", "<br>", StringComparison.Ordinal),
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Token);
        return request;
    }
}

/// <summary>
/// A generic webhook: the message as JSON. With a signing secret, <c>X-Pulsar-Signature: sha256=…</c> is the HMAC-SHA256
/// of <c>{timestamp}.{body}</c> (the timestamp is <c>X-Pulsar-Timestamp</c>, Unix seconds), so the receiver can tell the
/// panel sent it and refuse old copies.
/// </summary>
internal sealed class WebhookTransport(IHttpClientFactory clients, INotificationSecretProtector secrets, TimeProvider clock) : TargetTransport(clients, secrets)
{
    public override NotificationKind Kind => NotificationKind.Webhook;

    protected override string Service => "The webhook";

    protected override HttpRequestMessage Request(NotificationTarget target, NotificationMessage message)
    {
        var timestamp = clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            source = "pulsar",
            title = message.Title,
            text = message.Text,
            severity = message.Severity switch { NotificationSeverity.Error => "error", NotificationSeverity.Warning => "warning", _ => "recovered" },
            fields = message.Fields.Select(f => new { name = f.Name, value = f.Value }).ToArray(),
            link = NotificationHttp.IsLink(message.Link) ? message.Link : null,
            sentAt = timestamp,
        }, NotificationHttp.Json);
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        var request = new HttpRequestMessage(HttpMethod.Post, target.Url) { Content = content };
        request.Headers.Add("X-Pulsar-Timestamp", timestamp);
        if (target.Token is { } secret)
        {
            request.Headers.Add("X-Pulsar-Signature", "sha256=" + Signature(secret, timestamp, body));
        }

        return request;
    }

    public static string Signature(string secret, string timestamp, byte[] body)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(body);
        var signed = Encoding.UTF8.GetBytes(timestamp + ".").Concat(body).ToArray();
        return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signed));
    }
}
