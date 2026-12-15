using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pulsar.Application.Abstractions;
using Pulsar.Application.Audit;
using Pulsar.Domain.Audit;
using Pulsar.Domain.Common;
using Pulsar.Domain.Notifications;
using Pulsar.Domain.Servers;

namespace Pulsar.Application.Notifications;

/// <param name="WebhookUrl">
/// Discord, Slack: the webhook address; ntfy: the topic's address; Gotify, Matrix: the server; webhook: the address
/// posted to. On an update, when this, <paramref name="Token"/> and <paramref name="Chat"/> are all left out the
/// current target is kept; otherwise they replace it whole.
/// </param>
/// <param name="Token">Telegram: the bot token; Gotify: the application token; Matrix: the access token; ntfy: an optional access token; webhook: an optional signing secret.</param>
/// <param name="Chat">Telegram: the chat id or @channel; Matrix: the room id.</param>
public sealed record NotificationChannelDefinition(
    string Name,
    NotificationKind Kind,
    bool Enabled,
    IReadOnlyList<NotificationEvent> Events,
    IReadOnlyList<Guid>? ServerIds,
    string Language,
    string? WebhookUrl,
    IReadOnlyList<string>? Recipients,
    string? Token = null,
    string? Chat = null)
{
    // Secrets: they must never reach a log through ToString.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture,
            $"Name = {Name}, Kind = {Kind}, Enabled = {Enabled}, WebhookUrl = {(WebhookUrl is null ? "null" : "***")}, Token = {(Token is null ? "null" : "***")}, Chat = {Chat ?? "null"}");
        return true;
    }
}

/// <param name="Webhook">Discord: the webhook's id, to tell webhooks apart (its token is never shown again).</param>
/// <param name="Target">What the panel shows of any other kind's target: a host, or a chat or room (never a token).</param>
public sealed record NotificationChannelView(
    Guid Id,
    string Name,
    NotificationKind Kind,
    bool Enabled,
    IReadOnlyList<NotificationEvent> Events,
    IReadOnlyList<Guid>? ServerIds,
    string Language,
    IReadOnlyList<string> Recipients,
    string? Webhook,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Target = null);

public sealed record NotificationChannelList(IReadOnlyList<NotificationChannelView> Channels);

public sealed record SmtpSettingsView(string Host, int Port, SmtpSecurity Security, string? UserName, bool HasPassword, string FromAddress, string? FromName);

/// <param name="CpuHighPercent">A server or node using this share of its CPU (or more) for <paramref name="ResourceHighMinutes"/> is told (1.0.18).</param>
public sealed record NotificationSettingsView(string? PanelUrl, int DiskLowPercent, int NodeOfflineMinutes, SmtpSettingsView? Smtp, int CpuHighPercent,
    int MemoryHighPercent, int ResourceHighMinutes);

/// <param name="SmtpHost">Null turns email off.</param>
/// <param name="SmtpPassword">Null keeps the current password (unless <paramref name="ClearSmtpPassword"/>).</param>
public sealed record NotificationSettingsDefinition(
    string? PanelUrl,
    int DiskLowPercent,
    int NodeOfflineMinutes,
    string? SmtpHost,
    int SmtpPort,
    SmtpSecurity SmtpSecurity,
    string? SmtpUserName,
    string? SmtpPassword,
    bool ClearSmtpPassword,
    string? FromAddress,
    string? FromName,
    int? CpuHighPercent = null,
    int? MemoryHighPercent = null,
    int? ResourceHighMinutes = null)
{
    // The SMTP password is a secret: it must never reach a log through ToString.
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture,
            $"PanelUrl = {PanelUrl ?? "null"}, SmtpHost = {SmtpHost ?? "null"}, SmtpPort = {SmtpPort}, SmtpUserName = {SmtpUserName ?? "null"}, SmtpPassword = {(SmtpPassword is null ? "null" : "***")}");
        return true;
    }
}

public sealed record NotificationDeliveryView(
    Guid Id,
    Guid ChannelId,
    string ChannelName,
    NotificationEvent Event,
    string Title,
    DeliveryStatus Status,
    int Attempts,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SentAt,
    DateTimeOffset? NextAttemptAt);

public sealed record NotificationDeliveryList(IReadOnlyList<NotificationDeliveryView> Deliveries);

public sealed record NotificationTestResult(bool Sent, string? Error);

/// <summary>
/// Notification channels and settings (docs/architecture/07, "Notifications"), for holders of <c>settings.manage</c>.
/// Secrets go in encrypted and never come back out: the API shows a Discord webhook's id and whether an SMTP password is set.
/// </summary>
public sealed class NotificationManagement(
    IPulsarDbContext db,
    INotificationSecretProtector secrets,
    IServiceProvider services,
    IAuditLog audit,
    TimeProvider clock)
{
    public const int MaxDeliveriesListed = 100;

    public async Task<NotificationChannelList> ListAsync(CancellationToken cancellationToken)
    {
        var channels = await db.NotificationChannels.AsNoTracking().OrderBy(c => c.Name).ToListAsync(cancellationToken);
        return new NotificationChannelList([.. channels.Select(View)]);
    }

    public async Task<Result<NotificationChannelView>> CreateAsync(NotificationChannelDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (await db.NotificationChannels.CountAsync(cancellationToken) >= NotificationChannel.MaxChannels)
        {
            return NotificationErrors.TooMany;
        }

        var checkedTarget = await CheckAsync(definition, creating: true, kept: null, cancellationToken);
        if (!checkedTarget.IsSuccess)
        {
            return checkedTarget.Error!;
        }

        var created = NotificationChannel.Create(definition.Kind, definition.Name, definition.Events, definition.ServerIds, definition.Language,
            definition.Enabled, checkedTarget.Value, definition.Recipients, clock.GetUtcNow());
        if (!created.IsSuccess)
        {
            return created.Error!;
        }

        var channel = created.Value;
        db.NotificationChannels.Add(channel);
        audit.Record(AuditActions.Notification.ChannelCreated, metadata: new { channel.Name, kind = channel.Kind.ToString(), events = channel.Events })
            .WithTarget("notification_channel", channel.Id.ToString());
        await db.SaveChangesAsync(cancellationToken);
        return View(channel);
    }

    public async Task<Result<NotificationChannelView>> UpdateAsync(Guid id, NotificationChannelDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var channel = await db.NotificationChannels.SingleOrDefaultAsync(c => c.Id == new NotificationChannelId(id), cancellationToken);
        if (channel is null)
        {
            return NotificationErrors.NotFound;
        }

        var checkedTarget = await CheckAsync(definition with { Kind = channel.Kind }, creating: false, channel.ServerIds, cancellationToken);
        if (!checkedTarget.IsSuccess)
        {
            return checkedTarget.Error!;
        }

        // A server the channel had that was deleted since is dropped, rather than blocking every save of the channel.
        var servers = definition.ServerIds is { } wanted ? await ExistingAsync(wanted, cancellationToken) : null;
        var changed = channel.Change(definition.Name, definition.Events, servers, definition.Language, definition.Enabled,
            checkedTarget.Value, definition.Recipients, clock.GetUtcNow());
        if (!changed.IsSuccess)
        {
            return changed.Error!;
        }

        audit.Record(AuditActions.Notification.ChannelUpdated,
                metadata: new { channel.Name, enabled = channel.IsEnabled, events = channel.Events, targetChanged = checkedTarget.Value is not null })
            .WithTarget("notification_channel", channel.Id.ToString());
        await db.SaveChangesAsync(cancellationToken);
        return View(channel);
    }

    public async Task<Result> DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var channel = await db.NotificationChannels.SingleOrDefaultAsync(c => c.Id == new NotificationChannelId(id), cancellationToken);
        if (channel is null)
        {
            return NotificationErrors.NotFound;
        }

        db.NotificationChannels.Remove(channel);
        audit.Record(AuditActions.Notification.ChannelDeleted, metadata: new { channel.Name }).WithTarget("notification_channel", channel.Id.ToString());
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    /// <summary>Sends a test message now, without queueing it, and says what happened.</summary>
    public async Task<Result<NotificationTestResult>> TestAsync(Guid id, CancellationToken cancellationToken)
    {
        var channel = await db.NotificationChannels.AsNoTracking().SingleOrDefaultAsync(c => c.Id == new NotificationChannelId(id), cancellationToken);
        if (channel is null)
        {
            return NotificationErrors.NotFound;
        }

        var settings = await db.NotificationSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken) ?? NotificationSettings.Default(clock.GetUtcNow());
        NotificationTestResult result;
        try
        {
            var transport = services.GetServices<INotificationTransport>().Single(t => t.Kind == channel.Kind);
            await transport.SendAsync(channel, settings, NotificationTexts.Test(channel.Language, settings.PanelUrl), cancellationToken);
            result = new NotificationTestResult(true, null);
        }
        catch (NotificationSendException ex)
        {
            result = new NotificationTestResult(false, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Whatever else went wrong is the test's answer too, never a server error; its text can hold what a receiver
            // sent, so only its kind is told.
            result = new NotificationTestResult(false, $"The message could not be sent ({ex.GetType().Name}).");
        }

        audit.Record(AuditActions.Notification.Tested, result.Sent ? AuditOutcome.Success : AuditOutcome.Failure, metadata: new { channel.Name, result.Error })
            .WithTarget("notification_channel", channel.Id.ToString());
        await db.SaveChangesAsync(cancellationToken);
        return result;
    }

    public async Task<NotificationDeliveryList> DeliveriesAsync(CancellationToken cancellationToken)
    {
        var rows = await db.NotificationDeliveries.AsNoTracking()
            .OrderByDescending(d => d.CreatedAt)
            .Take(MaxDeliveriesListed)
            .Join(db.NotificationChannels.AsNoTracking(), d => d.ChannelId, c => c.Id, (d, c) => new { Delivery = d, ChannelName = c.Name })
            .ToListAsync(cancellationToken);
        return new NotificationDeliveryList([.. rows.Select(r => new NotificationDeliveryView(r.Delivery.Id.Value, r.Delivery.ChannelId.Value, r.ChannelName,
            r.Delivery.Event, r.Delivery.Message.Title, r.Delivery.Status, r.Delivery.Attempts, r.Delivery.LastError, r.Delivery.CreatedAt,
            r.Delivery.SentAt, r.Delivery.Status == DeliveryStatus.Pending ? r.Delivery.NextAttemptAt : null))]);
    }

    public async Task<NotificationSettingsView> GetSettingsAsync(CancellationToken cancellationToken) =>
        View(await db.NotificationSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken) ?? NotificationSettings.Default(clock.GetUtcNow()));

    public async Task<Result<NotificationSettingsView>> UpdateSettingsAsync(NotificationSettingsDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var now = clock.GetUtcNow();
        var settings = await db.NotificationSettings.SingleOrDefaultAsync(cancellationToken);
        if (settings is null)
        {
            settings = NotificationSettings.Default(now);
            db.NotificationSettings.Add(settings);
        }

        var general = settings.ChangeGeneral(definition.PanelUrl, definition.DiskLowPercent, definition.NodeOfflineMinutes, now);
        if (!general.IsSuccess)
        {
            return general.Error!;
        }

        // Each left out keeps what is set (a client from before 1.0.18 sends none).
        var resources = settings.ChangeResourceThresholds(definition.CpuHighPercent ?? settings.CpuHighPercent,
            definition.MemoryHighPercent ?? settings.MemoryHighPercent, definition.ResourceHighMinutes ?? settings.ResourceHighMinutes, now);
        if (!resources.IsSuccess)
        {
            return resources.Error!;
        }

        var password = string.IsNullOrEmpty(definition.SmtpPassword) ? null : secrets.Protect(definition.SmtpPassword);
        var smtp = settings.ChangeSmtp(definition.SmtpHost, definition.SmtpPort, definition.SmtpSecurity, definition.SmtpUserName, password,
            definition.ClearSmtpPassword, definition.FromAddress, definition.FromName, now);
        if (!smtp.IsSuccess)
        {
            return smtp.Error!;
        }

        audit.Record(AuditActions.Notification.SettingsUpdated, metadata: new
        {
            settings.PanelUrl,
            settings.DiskLowPercent,
            settings.NodeOfflineMinutes,
            settings.CpuHighPercent,
            settings.MemoryHighPercent,
            settings.ResourceHighMinutes,
            settings.SmtpHost,
            settings.SmtpPort,
            security = settings.SmtpSecurity.ToString(),
            settings.SmtpUserName,
            passwordChanged = password is not null || definition.ClearSmtpPassword,
            settings.FromAddress,
        });
        await db.SaveChangesAsync(cancellationToken);
        return View(settings);
    }

    /// <summary>Checks what the domain cannot (servers exist, the target) and encrypts a new target.</summary>
    /// <param name="kept">The channel's servers before this change: one of them that no longer exists is not an error.</param>
    private async Task<Result<byte[]?>> CheckAsync(NotificationChannelDefinition definition, bool creating, IReadOnlyList<Guid>? kept,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(definition.Kind))
        {
            return NotificationErrors.WebhookInvalid;
        }

        if (definition.ServerIds is { Count: > 0 and <= NotificationChannel.MaxServers } wanted)
        {
            var existing = await ExistingAsync(wanted, cancellationToken);
            if (wanted.Distinct().Any(id => !existing.Contains(id) && kept?.Contains(id) != true))
            {
                return NotificationErrors.ServerUnknown;
            }
        }

        if (definition.Kind == NotificationKind.Email)
        {
            return NoWebhook;
        }

        var given = !string.IsNullOrWhiteSpace(definition.WebhookUrl) || !string.IsNullOrWhiteSpace(definition.Token)
            || !string.IsNullOrWhiteSpace(definition.Chat);
        if (!given)
        {
            return creating ? (definition.Kind == NotificationKind.Discord ? NotificationErrors.WebhookInvalid : NotificationErrors.TargetInvalid) : NoWebhook;
        }

        if (definition.Kind == NotificationKind.Discord)
        {
            return string.IsNullOrWhiteSpace(definition.Token) && string.IsNullOrWhiteSpace(definition.Chat)
                && NotificationChannel.IsDiscordWebhook(definition.WebhookUrl)
                ? secrets.Protect(definition.WebhookUrl!.Trim())
                : NotificationErrors.WebhookInvalid;
        }

        return NotificationTarget.Checked(definition.Kind, definition.WebhookUrl, definition.Token, definition.Chat) is { } target
            ? secrets.Protect(target.Serialize())
            : NotificationErrors.TargetInvalid;
    }

    /// <summary>The servers of <paramref name="wanted"/> that exist (all of them when there are too many to look up: the domain refuses those).</summary>
    private async Task<List<Guid>> ExistingAsync(IReadOnlyList<Guid> wanted, CancellationToken cancellationToken)
    {
        var distinct = wanted.Distinct().ToList();
        if (distinct.Count is 0 or > NotificationChannel.MaxServers)
        {
            return distinct;
        }

        var ids = distinct.Select(g => new ServerId(g)).ToList();
        var found = await db.Servers.Where(s => ids.Contains(s.Id)).Select(s => s.Id).ToListAsync(cancellationToken);
        return [.. distinct.Where(id => found.Contains(new ServerId(id)))];
    }

    // No new target: none for an email channel, the current one on an update.
    private static Result<byte[]?> NoWebhook => (byte[]?)null;

    private NotificationChannelView View(NotificationChannel channel) => new(channel.Id.Value, channel.Name, channel.Kind, channel.IsEnabled,
        channel.Events, channel.ServerIds, channel.Language, channel.Recipients, WebhookId(channel), channel.CreatedAt, channel.UpdatedAt,
        TargetLabel(channel));

    private string? TargetLabel(NotificationChannel channel)
    {
        if (!NotificationTarget.UsesTarget(channel.Kind) || channel.WebhookUrlProtected is null)
        {
            return null;
        }

        try
        {
            return NotificationTarget.Deserialize(secrets.Unprotect(channel.WebhookUrlProtected))?.Label(channel.Kind);
        }
        catch (CryptographicException)
        {
            return null; // the key ring that encrypted it is gone: the target must be set again
        }
    }

    private string? WebhookId(NotificationChannel channel)
    {
        if (channel.Kind != NotificationKind.Discord || channel.WebhookUrlProtected is null)
        {
            return null;
        }

        try
        {
            // …/webhooks/{id}/{token}: the id only.
            var segments = new Uri(secrets.Unprotect(channel.WebhookUrlProtected)).AbsolutePath.Trim('/').Split('/');
            return segments.Length >= 2 ? segments[^2] : null;
        }
        catch (CryptographicException)
        {
            return null; // the key ring that encrypted it is gone: the webhook must be set again
        }
    }

    private static NotificationSettingsView View(NotificationSettings settings) => new(settings.PanelUrl, settings.DiskLowPercent, settings.NodeOfflineMinutes,
        settings.EmailConfigured
            ? new SmtpSettingsView(settings.SmtpHost!, settings.SmtpPort, settings.SmtpSecurity, settings.SmtpUserName, settings.SmtpPasswordProtected is not null,
                settings.FromAddress!, settings.FromName)
            : null, settings.CpuHighPercent, settings.MemoryHighPercent, settings.ResourceHighMinutes);
}
