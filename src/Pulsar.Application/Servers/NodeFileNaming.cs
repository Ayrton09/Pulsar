using Microsoft.EntityFrameworkCore;
using Pulsar.Application.Abstractions;
using Pulsar.Contracts;
using Pulsar.Domain.Common;
using Pulsar.Domain.Nodes;
using Pulsar.Domain.Servers;

namespace Pulsar.Application.Servers;

/// <summary>Which file names a server's files may have: its node's platform's (<see cref="FileNaming"/>).</summary>
public static class NodeFileNaming
{
    /// <summary>A Linux node's; Windows for any other platform, or none (the stricter).</summary>
    public static FileNaming Of(string? platform) => platform == NodePlatforms.Linux ? FileNaming.Linux : FileNaming.Windows;

    /// <summary>
    /// The naming of the node <paramref name="id"/> runs on. A server that does not exist gets the Windows one: whoever
    /// asked is refused for the missing server right after, and a path is checked against the stricter rules until then.
    /// </summary>
    public static async Task<FileNaming> OfServerAsync(IPulsarDbContext db, ServerId id, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var nodeId = await db.Servers.AsNoTracking().Where(s => s.Id == id).Select(s => (NodeId?)s.NodeId).SingleOrDefaultAsync(cancellationToken);
        return nodeId is { } node ? await OfNodeAsync(db, node, cancellationToken) : FileNaming.Windows;
    }

    /// <summary>The naming of the node <paramref name="nodeId"/>: the Windows one for a node that is not there.</summary>
    public static async Task<FileNaming> OfNodeAsync(IPulsarDbContext db, NodeId nodeId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var node = await db.Nodes.AsNoTracking().SingleOrDefaultAsync(n => n.Id == nodeId, cancellationToken);
        return Of(node?.Platform);
    }
}
