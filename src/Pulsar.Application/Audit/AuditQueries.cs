using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pulsar.Application.Abstractions;
using Pulsar.Application.Access;
using Pulsar.Domain.Access;
using Pulsar.Domain.Audit;
using Pulsar.Domain.Common;

namespace Pulsar.Application.Audit;

public sealed record AuditEntryView(
    Guid Id,
    DateTimeOffset OccurredAt,
    string Action,
    AuditOutcome Outcome,
    AuditActorType ActorType,
    Guid? ActorUserId,
    string? ActorDisplay,
    string? TargetType,
    string? TargetId,
    string? IpAddress,
    JsonElement Metadata);

/// <summary>A page of entries, newest first. Pass <see cref="NextBefore"/> as <c>before</c> to get the next page.</summary>
public sealed record AuditPage(IReadOnlyList<AuditEntryView> Entries, Guid? NextBefore);

public sealed class AuditQueries(IPulsarDbContext db, IRequestContext request, IPermissionEvaluator permissions)
{
    public const int MaxPageSize = 200;

    // Where the panel's own accounts are, of entries about the panel's settings: half of a credential (a Steam account's
    // user name signs in with a node's cached login), or where to aim for the other half. An audit viewer sees that
    // such a thing changed and who changed it; these only whoever may change them.
    private static readonly Dictionary<string, string[]> s_settingsOnly = new(StringComparer.Ordinal)
    {
        ["database_host."] = ["host", "port", "userName", "serverAddress", "serverPort", "userHost"],
        ["steam_account."] = ["userName"],
        ["backup_storage."] = ["endpoint", "region", "bucket", "prefix", "accessKeyId"],
    };

    /// <summary>
    /// Keyset pagination on the UUIDv7 id, which is ordered by time: stable while new entries arrive, and cheap at
    /// any depth (no OFFSET).
    /// </summary>
    public async Task<AuditPage> ListAsync(Guid? before, int limit, string? actionPrefix, Guid? actorUserId, CancellationToken cancellationToken,
        DateTimeOffset? from = null, DateTimeOffset? until = null, string? targetType = null, string? targetId = null)
    {
        limit = Math.Clamp(limit, 1, MaxPageSize);
        var query = db.AuditLog.AsNoTracking();
        if (before is { } cursor)
        {
            query = query.Where(e => e.Id < cursor);
        }

        if (!string.IsNullOrWhiteSpace(actionPrefix))
        {
            query = query.Where(e => e.Action.StartsWith(actionPrefix));
        }

        if (actorUserId is { } actor)
        {
            var actorId = new UserId(actor);
            query = query.Where(e => e.ActorUserId == actorId);
        }

        // Clients can send any offset; PostgreSQL parameters for these instants must be UTC.
        if (from?.ToUniversalTime() is { } start)
        {
            query = query.Where(e => e.OccurredAt >= start);
        }

        if (until?.ToUniversalTime() is { } end)
        {
            query = query.Where(e => e.OccurredAt < end);
        }

        if (!string.IsNullOrWhiteSpace(targetType))
        {
            query = query.Where(e => (e.TargetType ?? (e.ServerId != null ? "server" : e.NodeId != null ? "node" : null)) == targetType);
        }

        if (!string.IsNullOrWhiteSpace(targetId))
        {
            if (Guid.TryParse(targetId, out var resource))
            {
                var server = new ServerId(resource);
                var node = new NodeId(resource);
                query = query.Where(e => e.TargetId == targetId || (e.TargetType == null &&
                    (e.ServerId == server || (e.ServerId == null && e.NodeId == node))));
            }
            else
            {
                query = query.Where(e => e.TargetId == targetId);
            }
        }

        var rows = await query.OrderByDescending(e => e.Id).Take(limit + 1).ToListAsync(cancellationToken);
        var settings = request.UserId is not { } user || (await permissions.GetAsync(user, cancellationToken)).HasGlobal(Permissions.Settings.Manage);
        var page = rows.Take(limit).Select(e => ToView(e, settings)).ToList();
        return new AuditPage(page, rows.Count > limit ? page[^1].Id : null);
    }

    /// <summary>The entry's details, without what only a settings manager reads (<see cref="s_settingsOnly"/>) for anyone else.</summary>
    internal static string Details(string action, string metadata, bool settings)
    {
        if (settings || s_settingsOnly.FirstOrDefault(p => action.StartsWith(p.Key, StringComparison.Ordinal)).Value is not { } hidden)
        {
            return metadata;
        }

        if (System.Text.Json.Nodes.JsonNode.Parse(metadata) is not System.Text.Json.Nodes.JsonObject details)
        {
            return metadata;
        }

        foreach (var name in details.Select(p => p.Key).Where(k => hidden.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
        {
            details.Remove(name);
        }

        return details.ToJsonString();
    }

    private static AuditEntryView ToView(AuditEntry e, bool settings)
    {
        using var metadata = JsonDocument.Parse(Details(e.Action, e.Metadata, settings));
        // Most server/node actions record their resource through WithServer/WithNode, without a separate target.
        var targetType = e.TargetType ?? (e.ServerId is not null ? "server" : e.NodeId is not null ? "node" : null);
        var targetId = e.TargetType is not null ? e.TargetId : e.ServerId?.ToString() ?? e.NodeId?.ToString();
        return new AuditEntryView(e.Id, e.OccurredAt, e.Action, e.Outcome, e.ActorType, e.ActorUserId?.Value, e.ActorDisplay,
            targetType, targetId, e.IpAddress?.ToString(), metadata.RootElement.Clone());
    }
}
