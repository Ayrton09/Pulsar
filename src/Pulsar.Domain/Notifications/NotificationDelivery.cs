using System.Security.Cryptography;
using System.Text;
using Pulsar.Domain.Common;

namespace Pulsar.Domain.Notifications;

public enum NotificationSeverity
{
    Error,
    Warning,

    /// <summary>Something that went wrong is fine again (a node back online).</summary>
    Recovered,
}

public sealed record NotificationField(string Name, string Value);

/// <summary>A message as the channel will show it, already in the channel's language.</summary>
public sealed record NotificationMessage(string Title, string Text, NotificationSeverity Severity, IReadOnlyList<NotificationField> Fields, string? Link);

public enum DeliveryStatus
{
    Pending,
    Sent,
    Failed,
}

/// <summary>
/// One message for one channel (an outbox row): written with the change that raised it, then sent by the panel's
/// notification sender, which retries with growing delays. Kept for a while as the channel's history.
/// </summary>
public sealed class NotificationDelivery
{
    public const int MaxSubjectLength = 128;
    public const int MaxErrorLength = 512;

    /// <summary>The waits before the second, third… attempts; after the last one the delivery fails.</summary>
    public static IReadOnlyList<TimeSpan> RetryDelays { get; } =
        [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1)];

    /// <summary>The longest wait a receiver's Retry-After gets.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);

    /// <summary>How long a sender holds a delivery it took; another one may take it after that (the first one died).</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    /// <summary>The same event about the same subject is told to a channel at most once in this window.</summary>
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromMinutes(10);

    /// <summary>Sent and failed deliveries are kept this long.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(30);

    private NotificationDelivery()
    {
        // For EF Core materialization.
        Subject = null!;
        Message = null!;
    }

    private NotificationDelivery(NotificationChannelId channelId, int channelRevision, NotificationEvent notificationEvent, string subject, Guid? serverId,
        NotificationMessage message, DateTimeOffset now)
    {
        Id = NotificationDeliveryId.New();
        ChannelId = channelId;
        ChannelRevision = channelRevision;
        ServerId = serverId;
        Event = notificationEvent;
        Subject = subject;
        Message = message;
        Status = DeliveryStatus.Pending;
        NextAttemptAt = now;
        CreatedAt = now;
    }

    public NotificationDeliveryId Id { get; private set; }

    public NotificationChannelId ChannelId { get; private set; }

    public NotificationEvent Event { get; private set; }

    /// <summary>The channel's <see cref="NotificationChannel.TargetRevision"/> when it was queued (1.2.0).</summary>
    public int ChannelRevision { get; private set; }

    /// <summary>The server it is about; null for a node's or the panel's event (1.2.0, and every one queued before).</summary>
    public Guid? ServerId { get; private set; }

    /// <summary>What it is about ("server:{id}", "node:{id}"): repeats about the same subject are dropped.</summary>
    public string Subject { get; private set; }

    public NotificationMessage Message { get; private set; }

    public DeliveryStatus Status { get; private set; }

    public int Attempts { get; private set; }

    /// <summary>When a sender may take it next (pending only).</summary>
    public DateTimeOffset? NextAttemptAt { get; private set; }

    public string? LastError { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? SentAt { get; private set; }

    public static NotificationDelivery Create(NotificationChannel channel, NotificationEvent notificationEvent, string subject,
        NotificationMessage message, DateTimeOffset now, Guid? serverId = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        return new NotificationDelivery(channel.Id, channel.TargetRevision, notificationEvent, SubjectKey(subject), serverId, message, now);
    }

    /// <summary>
    /// Whether <paramref name="channel"/>, as it is now, may still get this message: it posts where it did when the message
    /// was queued, and still wants its event about its server. A message queued for one destination, event or server
    /// never goes to another after the channel was edited; a channel only renamed still gets it.
    /// </summary>
    public bool StillFor(NotificationChannel channel) => NotFor(channel) is null;

    /// <summary>
    /// Why <paramref name="channel"/>, as it is now, may not get this message (null when it may; see <see cref="StillFor"/>).
    /// One queued before 1.2.0 has no server of its own: a server's message ("server:{id}" subjects) is checked against
    /// the channel's servers with the id its subject names, and one whose server cannot be told goes only to a channel
    /// for every server. Node and panel messages are not about a server.
    /// </summary>
    public string? NotFor(NotificationChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (channel.Id != ChannelId || channel.TargetRevision != ChannelRevision)
        {
            return "The channel was given another destination after this message was queued: it was not sent.";
        }

        var server = ServerId ?? SubjectServer(Subject);
        // Without a server of its own, only a node's or the panel's message is known not to be a server's: anything else
        // (a server subject that cannot be read, or one too long, kept as its hash) goes only to channels for every server.
        if (server is null && channel.ServerIds is not null
            && !Subject.StartsWith("node:", StringComparison.Ordinal) && !Subject.StartsWith("panel:", StringComparison.Ordinal))
        {
            return "The channel was limited to some servers, and which server this message (queued before 1.2.0) is about cannot be told: it was not sent.";
        }

        return channel.Wants(Event, server)
            ? null
            : "The channel no longer wants this event, or this server's events, since this message was queued: it was not sent.";
    }

    private const string ServerSubjectPrefix = "server:";

    // "server:{id}" or "server:{id}:{qualifier}", as the panel names a server's subjects.
    private static Guid? SubjectServer(string subject) =>
        subject.StartsWith(ServerSubjectPrefix, StringComparison.Ordinal) && subject.Length >= ServerSubjectPrefix.Length + 36
        && (subject.Length == ServerSubjectPrefix.Length + 36 || subject[ServerSubjectPrefix.Length + 36] == ':')
        && Guid.TryParseExact(subject.AsSpan(ServerSubjectPrefix.Length, 36), "D", out var id)
            ? id
            : null;

    /// <summary>A bounded identity used by both duplicate lookup and storage; long subjects keep their full identity.</summary>
    public static string SubjectKey(string subject)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        return subject.Length <= MaxSubjectLength
            ? subject
            : "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(subject)));
    }

    /// <summary>
    /// A sender takes it for an attempt: nobody else takes it during <see cref="Lease"/>. Like the outcomes below, only
    /// while it is pending (false otherwise): a sender whose lease ran out never changes what another one recorded.
    /// </summary>
    public bool Taken(DateTimeOffset now)
    {
        if (Status != DeliveryStatus.Pending)
        {
            return false;
        }

        Attempts++;
        NextAttemptAt = now + Lease;
        return true;
    }

    public bool Sent(DateTimeOffset now)
    {
        if (Status != DeliveryStatus.Pending)
        {
            return false;
        }

        Status = DeliveryStatus.Sent;
        SentAt = now;
        NextAttemptAt = null;
        LastError = null;
        return true;
    }

    /// <summary>
    /// The attempt failed: tried again after the next delay (or <paramref name="retryAfter"/> when the receiver asked
    /// for longer), or failed for good when <paramref name="retryable"/> is false or the attempts are used up.
    /// </summary>
    public bool AttemptFailed(string error, bool retryable, TimeSpan? retryAfter, DateTimeOffset now)
    {
        if (Status != DeliveryStatus.Pending)
        {
            return false;
        }

        LastError = Truncate(error);
        if (!retryable || Attempts > RetryDelays.Count)
        {
            Status = DeliveryStatus.Failed;
            NextAttemptAt = null;
            return true;
        }

        var delay = RetryDelays[Math.Max(Attempts, 1) - 1];
        // The receiver's Retry-After is followed up to an hour: it cannot park a message for days.
        NextAttemptAt = now + (retryAfter > delay ? (retryAfter.Value > MaxRetryAfter ? MaxRetryAfter : retryAfter.Value) : delay);
        return true;
    }

    private static string Truncate(string error)
    {
        var text = string.IsNullOrWhiteSpace(error) ? "Unknown error." : error.Trim();
        return TextLimits.Truncate(text, MaxErrorLength);
    }
}
