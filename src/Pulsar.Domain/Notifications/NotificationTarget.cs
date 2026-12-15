using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Pulsar.Domain.Notifications;

/// <summary>
/// Where a chat or push channel posts (Pulsar 1.1.9): an address, and for some kinds a token and a chat or room. It is
/// one secret for the database (the token, and often the address itself, lets anyone post or read): the application
/// stores it encrypted, as <see cref="Serialize"/> writes it. A Discord channel keeps its webhook address alone, as
/// before 1.1.9.
/// </summary>
/// <param name="Url">Slack: the incoming webhook; ntfy: the topic's address; Gotify, Matrix: the server; webhook: the address posted to.</param>
/// <param name="Token">Telegram: the bot token; Gotify: the application token; Matrix: the access token; ntfy: an optional access token; webhook: an optional signing secret.</param>
/// <param name="Chat">Telegram: the chat id or @channel; Matrix: the room id.</param>
public sealed partial record NotificationTarget(
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("token")] string? Token,
    [property: JsonPropertyName("chat")] string? Chat)
{
    public const int MaxUrlLength = 512;
    public const string TelegramHost = "api.telegram.org";
    public const string SlackHost = "hooks.slack.com";
    public const int MinSigningSecretLength = 16;

    /// <summary>An ntfy topic without an access token is as secret as its name: anyone who guesses it reads and posts.</summary>
    public const int MinOpenTopicLength = 16;

    private static readonly string[] s_localSuffixes = [".local", ".localhost", ".internal", ".lan", ".home.arpa", ".localdomain"];

    /// <summary>The kinds that post over HTTPS to an address an administrator chose (not a fixed service).</summary>
    public static bool ChosenHost(NotificationKind kind) => kind is NotificationKind.Ntfy or NotificationKind.Gotify or NotificationKind.Matrix or NotificationKind.Webhook;

    /// <summary>Kinds whose target is a <see cref="NotificationTarget"/> (not Discord's plain address, not email).</summary>
    public static bool UsesTarget(NotificationKind kind) => kind is not (NotificationKind.Discord or NotificationKind.Email);

    /// <summary>The target trimmed, with empty parts left out, when it is complete and well formed for <paramref name="kind"/>.</summary>
    public static NotificationTarget? Checked(NotificationKind kind, string? url, string? token, string? chat)
    {
        url = Blank(url);
        token = Blank(token);
        chat = Blank(chat);
        var ok = kind switch
        {
            NotificationKind.Slack => token is null && chat is null && IsSlackWebhook(url),
            NotificationKind.Telegram => url is null && token is not null && TelegramToken().IsMatch(token) && chat is not null && TelegramChat().IsMatch(chat),
            NotificationKind.Ntfy => chat is null && IsPublicUrl(url, out var ntfy) && NtfyTopic().IsMatch(ntfy.AbsolutePath) && ntfy.Query.Length == 0
                && (token is null ? ntfy.AbsolutePath.Length - 1 >= MinOpenTopicLength : PlainToken().IsMatch(token)),
            NotificationKind.Gotify => chat is null && IsPublicUrl(url, out var gotify) && IsBasePath(gotify) && token is not null && PlainToken().IsMatch(token),
            NotificationKind.Matrix => IsPublicUrl(url, out var matrix) && IsBasePath(matrix) && token is not null && MatrixToken().IsMatch(token)
                && chat is not null && MatrixRoom().IsMatch(chat),
            NotificationKind.Webhook => chat is null && IsPublicUrl(url, out var hook, allowQuery: true)
                && hook.AbsolutePath.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or '~' or '%')
                && (token is null || (token.Length is >= MinSigningSecretLength and <= 256 && token.All(c => c is > ' ' and < '\x7f'))),
            _ => false,
        };
        return ok ? new NotificationTarget(url, token, chat) : null;
    }

    public string Serialize() => JsonSerializer.Serialize(this);

    /// <summary>The stored target, or null when it is not one.</summary>
    public static NotificationTarget? Deserialize(string stored)
    {
        try
        {
            return JsonSerializer.Deserialize<NotificationTarget>(stored);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>What the panel shows of the target (never a token, nor what in the address lets one post).</summary>
    public string Label(NotificationKind kind) => kind switch
    {
        NotificationKind.Telegram or NotificationKind.Matrix when Chat is not null && Url is not null && Uri.TryCreate(Url, UriKind.Absolute, out var u) =>
            $"{Chat} ({u.IdnHost})",
        NotificationKind.Telegram => Chat ?? "?",
        // A webhook's host may itself be the secret (a function's random address): only its last two labels.
        NotificationKind.Webhook when Url is not null && Uri.TryCreate(Url, UriKind.Absolute, out var hook) =>
            hook.HostNameType == UriHostNameType.Dns && hook.IdnHost.Split('.') is { Length: > 2 } labels ? "*." + string.Join('.', labels[^2..]) : hook.IdnHost,
        _ when Url is not null && Uri.TryCreate(Url, UriKind.Absolute, out var uri) => uri.IdnHost,
        _ => "?",
    };

    /// <summary>
    /// Slack's own incoming webhooks over HTTPS: <c>https://hooks.slack.com/services/T…/B…/…</c>.
    /// </summary>
    public static bool IsSlackWebhook(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort
        && uri.UserInfo.Length == 0
        && uri.Query.Length == 0
        && uri.Fragment.Length == 0
        && string.Equals(uri.Host, SlackHost, StringComparison.OrdinalIgnoreCase)
        && SlackPath().IsMatch(uri.AbsolutePath);

    /// <summary>
    /// An HTTPS address of a public host on the default port (443): a dotted ASCII name that is not a local one
    /// (<c>.local</c>, <c>.lan</c>, …) or a public IPv4 address, no user name, no fragment (and no query unless
    /// <paramref name="allowQuery"/>). The addresses a name resolves to are checked when the panel connects
    /// (<see cref="IsPublicAddress"/>). Only 443, so a channel cannot aim the panel's posts at another service of a host.
    /// </summary>
    public static bool IsPublicUrl(string? url, out Uri uri, bool allowQuery = false)
    {
        uri = null!;
        if (url is null || url.Length > MaxUrlLength || url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c == '\\')
            || !Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        string idn;
        try
        {
            idn = parsed.IdnHost;
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (parsed.Scheme != Uri.UriSchemeHttps || !parsed.IsDefaultPort || parsed.UserInfo.Length > 0 || parsed.Fragment.Length > 0 || (!allowQuery && parsed.Query.Length > 0)
            || !string.Equals(parsed.Host, idn, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (parsed.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
        {
            if (!IPAddress.TryParse(parsed.Host.Trim('[', ']'), out var address) || !IsPublicAddress(address))
            {
                return false;
            }
        }
        else
        {
            var host = parsed.Host.ToLowerInvariant();
            var labels = host.Split('.');
            if (parsed.HostNameType != UriHostNameType.Dns || host.EndsWith('.') || labels.Length < 2 || labels[^1].All(char.IsAsciiDigit)
                || s_localSuffixes.Any(s => host.EndsWith(s, StringComparison.Ordinal)) || host == "localhost")
            {
                return false;
            }
        }

        uri = parsed;
        return true;
    }

    /// <summary>
    /// An address on the internet: not loopback, private, link-local, shared (CGNAT), reserved, documentation,
    /// benchmarking, multicast or broadcast, nor an IPv6 form that carries one (mapped, NAT64, 6to4, Teredo, …).
    /// </summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] is 0 or 10 or 127 or >= 224
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
                || (b[0] == 192 && b[1] == 88 && b[2] == 99)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 198 && b[1] is 18 or 19)
                || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                || (b[0] == 203 && b[1] == 0 && b[2] == 113));
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        var v6 = address.GetAddressBytes();
        // Only global unicast (2000::/3) is on the internet; inside it, the ranges that carry an IPv4 address or are
        // set aside are refused too.
        if ((v6[0] & 0xE0) != 0x20)
        {
            return false;
        }

        return !((v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x00 && v6[3] == 0x00) // Teredo 2001::/32
            || (v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0d && v6[3] == 0xb8) // documentation 2001:db8::/32
            || (v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x00 && (v6[3] & 0xF0) == 0x10) // ORCHID 2001:10::/28
            || (v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x00 && (v6[3] & 0xF0) == 0x20) // ORCHIDv2 2001:20::/28
            || (v6[0] == 0x20 && v6[1] == 0x02) // 6to4 2002::/16
            || (v6[0] == 0x3f && v6[1] == 0xff && (v6[2] & 0xF0) == 0x00)); // documentation 3fff::/20
    }

    // A secret: it must never reach a log through ToString.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"Url = {(Url is null ? "null" : "***")}, Token = {(Token is null ? "null" : "***")}, Chat = {Chat ?? "null"}");
        return true;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Gotify and Matrix take a server's base address: "/" or a path a reverse proxy serves it under.
    private static bool IsBasePath(Uri uri) => uri.Query.Length == 0 && BasePath().IsMatch(uri.AbsolutePath);

    [GeneratedRegex(@"^/services/T[A-Z0-9]{4,20}/B[A-Z0-9]{4,20}/[A-Za-z0-9]{16,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlackPath();

    [GeneratedRegex(@"^[0-9]{3,20}:[A-Za-z0-9_-]{30,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramToken();

    [GeneratedRegex(@"^(-?[0-9]{1,20}|@[A-Za-z][A-Za-z0-9_]{4,31})$", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramChat();

    [GeneratedRegex(@"^/[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex NtfyTopic();

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainToken();

    [GeneratedRegex(@"^[A-Za-z0-9._~+/=-]{1,512}$", RegexOptions.CultureInvariant)]
    private static partial Regex MatrixToken();

    [GeneratedRegex(@"^![A-Za-z0-9._~=+/-]{1,255}:[A-Za-z0-9.-]{1,253}(:[0-9]{1,5})?$", RegexOptions.CultureInvariant)]
    private static partial Regex MatrixRoom();

    [GeneratedRegex(@"^(/[A-Za-z0-9._~-]{1,64}){0,4}/?$", RegexOptions.CultureInvariant)]
    private static partial Regex BasePath();
}
