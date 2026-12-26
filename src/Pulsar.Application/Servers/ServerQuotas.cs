using Microsoft.EntityFrameworkCore;
using Pulsar.Application.Abstractions;
using Pulsar.Contracts;
using Pulsar.Domain.Access;
using Pulsar.Domain.Common;
using Pulsar.Domain.Servers;

namespace Pulsar.Application.Servers;

/// <summary>A user's quota as they see it: what it allows, what their servers use of it, where and what they may create.</summary>
public sealed record QuotaView(int MaxServers, int MaxMemoryMb, int MaxCpuPercent, QuotaUsage Used, IReadOnlyList<QuotaNodeView> Nodes,
    IReadOnlyList<QuotaGameView> Games);

public sealed record QuotaUsage(int Servers, int MemoryMb, int CpuPercent);

/// <summary>A node of the quota: its name and whether it is there to create a server on now.</summary>
public sealed record QuotaNodeView(Guid Id, string Name, bool Connected, string Platform);

/// <summary>The newest compatible template for a game on the listed nodes, with the values it requires.</summary>
public sealed record QuotaGameView(Guid TemplateId, string Key, string Name, string Version, int? MinMemoryMb,
    IReadOnlyList<TemplateVariable> Variables, IReadOnlyList<string> Platforms, IReadOnlyList<Guid> NodeIds);

/// <summary>A server a user asks for within their quota.</summary>
public sealed record OwnedServerRequest(Guid NodeId, Guid TemplateId, string Name, int MemoryMb, int CpuPercent,
    IReadOnlyDictionary<string, string?>? Variables);

/// <summary>
/// Servers users create for themselves within their quota (Pulsar 1.0.24, docs/architecture/02 "Quotas"): on the nodes
/// it lists, with caps it counts; they own them (<see cref="PermissionCatalog.OwnerKeys"/>) and their ports are free
/// allocations of the node.
/// </summary>
public sealed class ServerQuotas(IPulsarDbContext db, TemplateCatalog templates, ServerManagement servers)
{
    public async Task<Result<QuotaView>> GetAsync(UserId user, CancellationToken cancellationToken)
    {
        var quota = await db.UserQuotas.AsNoTracking().SingleOrDefaultAsync(q => q.UserId == user, cancellationToken);
        if (quota is null)
        {
            return AccessErrors.QuotaNotFound;
        }

        var nodeIds = quota.NodeIds.ToList();
        var nodes = await db.Nodes.AsNoTracking().Where(n => nodeIds.Contains(n.Id)).OrderBy(n => n.Name)
            .Select(n => new { n.Id, n.Name, n.Platform }).ToListAsync(cancellationToken);
        var targets = nodes.Select(n => (Node: n, Agent: servers.Connection(n.Id))).ToList();
        var capable = targets.Where(t => t.Agent?.Capabilities.Contains(AgentCapabilities.Limits, StringComparer.Ordinal) == true).ToList();
        var catalog = capable.Count > 0 ? await templates.OfferedGamesAsync(cancellationToken) : [];
        var offered = capable
            .SelectMany(t => ServerManagement.CompatibleGames(catalog, t.Agent!, t.Node.Platform, canEditProtected: false)
                .Select(game => (t.Node, Game: game)))
            .GroupBy(entry => entry.Game.Id)
            .Select(group =>
            {
                var game = group.First().Game;
                return new QuotaGameView(game.Id, game.Key, game.Name, game.Version, game.MinMemoryMb, game.Variables,
                    [.. group.Select(entry => entry.Node.Platform).Distinct(StringComparer.Ordinal)], [.. group.Select(entry => entry.Node.Id.Value)]);
            })
            .OrderBy(game => game.Name, StringComparer.CurrentCultureIgnoreCase);
        return new QuotaView(quota.MaxServers, quota.MaxMemoryMb, quota.MaxCpuPercent, await UsageAsync(user, cancellationToken),
            [.. targets.Select(t => new QuotaNodeView(t.Node.Id.Value, t.Node.Name, t.Agent is not null, t.Node.Platform))], [.. offered]);
    }

    /// <summary>
    /// Creates <paramref name="input"/> as <paramref name="user"/>'s server, when their quota holds it (counted again with
    /// their row locked) and the node is one of its own.
    /// </summary>
    public async Task<Result<ServerDetails>> CreateAsync(UserId user, OwnedServerRequest input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var node = new NodeId(input.NodeId);
        var quota = await db.UserQuotas.AsNoTracking().SingleOrDefaultAsync(q => q.UserId == user, cancellationToken);
        if (quota is null)
        {
            return AccessErrors.QuotaNotFound;
        }

        if (!quota.NodeIds.Contains(node))
        {
            return AccessErrors.QuotaNodeNotAllowed;
        }

        // Only the values a user may set: protected ones keep their template's default.
        var details = await templates.GetAsync(input.TemplateId, cancellationToken);
        if (!details.IsSuccess)
        {
            return details.Error!;
        }

        var editable = details.Value.Variables.Where(v => v.UserEditable).Select(v => v.Key).ToHashSet(StringComparer.Ordinal);
        if (input.Variables?.Keys.FirstOrDefault(k => !editable.Contains(k)) is { } locked)
        {
            return ServerErrors.VariableProtected(locked);
        }

        var owned = new OwnedServer(user, input.CpuPercent, input.MemoryMb, async ct =>
        {
            // Read again now that the user's row is locked: an administrator may have just changed it.
            var current = await db.UserQuotas.AsNoTracking().SingleOrDefaultAsync(q => q.UserId == user, ct);
            if (current is null)
            {
                return AccessErrors.QuotaNotFound;
            }

            var used = await UsageAsync(user, ct);
            return current.Fits(node, used.Servers, used.MemoryMb, used.CpuPercent, input.MemoryMb, input.CpuPercent);
        });
        return await servers.CreateAsync(node, input.TemplateId, input.Name, null, input.Variables, null, cancellationToken, owned: owned);
    }

    /// <summary>What the user's servers take of a quota: how many, and their caps added up.</summary>
    public async Task<QuotaUsage> UsageAsync(UserId user, CancellationToken cancellationToken)
    {
        var owned = await db.Servers.AsNoTracking().Where(s => s.OwnerId == user)
            .Select(s => new { s.MemoryLimitMb, s.CpuLimitPercent }).ToListAsync(cancellationToken);
        return new QuotaUsage(owned.Count, owned.Sum(s => s.MemoryLimitMb ?? 0), owned.Sum(s => s.CpuLimitPercent ?? 0));
    }
}
