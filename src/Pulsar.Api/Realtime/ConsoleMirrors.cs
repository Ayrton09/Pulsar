using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Pulsar.Application.Nodes;
using Pulsar.Contracts;
using Pulsar.Domain.Common;

namespace Pulsar.Api.Realtime;

/// <summary>
/// The panel's copy of the consoles browsers watch (docs/architecture/03, "Console: flow and volume"). The first browser
/// to watch a server subscribes the panel to its agent; the output then goes to every browser watching it, and a browser
/// that starts watching later, or reconnects, gets what the copy holds after its last sequence. Output is deduplicated
/// by sequence, so subscribing again (after a reconnect of the agent, say) never shows anything twice. Nobody watching
/// for a while: the agent stops sending, and later the copy goes.
/// </summary>
internal sealed partial class ConsoleMirrors(
    IAgentConnections agents,
    IHubContext<PanelHub, IPanelClient> hub,
    TimeProvider clock,
    ILogger<ConsoleMirrors> logger)
{
    /// <summary>Characters kept per watched console (the agent keeps more; xterm shows 5,000 lines).</summary>
    public const int Capacity = 256 * 1024;

    /// <summary>Also bound entry overhead, including empty gap markers.</summary>
    public const int MaximumEntries = 4096;

    /// <summary>
    /// Characters a second of one console the panel passes on to browsers, and how many at once. An agent sends at most
    /// 64 KiB twenty times a second for a server (docs/architecture/03); the hub's own limit counts messages, each of up
    /// to a megabyte. A node that sent that much for a watched console would have the panel serialize it all for every
    /// browser watching: beyond this the output is dropped, and the console shows a gap.
    /// </summary>
    public const int CharactersPerSecond = 2 * 1024 * 1024;
    public const int CharactersAtOnce = 4 * 1024 * 1024;

    public static readonly TimeSpan UnsubscribeAfter = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ForgetAfter = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<ServerId, Mirror> _mirrors = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<ServerId, byte>> _connections = new();

    public static string Group(ServerId server) => $"console:{server.Value}";

    /// <summary>Adds the browser connection to the server's console and returns what it missed after <paramref name="fromSequence"/>.</summary>
    public async Task<ConsoleSnapshot> WatchAsync(string connectionId, ServerId server, NodeId node, long? fromSequence, CancellationToken cancellationToken)
    {
        Mirror mirror;
        bool subscribe;
        List<string> left = [];
        while (true)
        {
            mirror = _mirrors.GetOrAdd(server, _ => new Mirror(server, node));
            lock (mirror.Sync)
            {
                // An idle copy may have been removed (under its lock) since it was looked up: watching it would show a
                // silent console, so take the registered one (or a new one) instead.
                if (!_mirrors.TryGetValue(server, out var registered) || registered != mirror)
                {
                    continue;
                }

                if (mirror.Node != node)
                {
                    // The server moved to another node (a transfer): its old node's copy (that node's sequences, its
                    // subscription) gives way to a new one. Its watchers do not move with it: they were allowed to see the
                    // old node's console, so they watch again (which checks again), as the ones of ServerGroup do.
                    var moved = new Mirror(server, node);
                    left.AddRange(mirror.Watchers);
                    mirror.Watchers.Clear();
                    mirror.Generation++; // the old copy's pending unsubscribe or removal is off: it is no longer there
                    _mirrors.TryUpdate(server, moved, mirror);
                    continue;
                }

                mirror.Watchers.Add(connectionId);
                mirror.Generation++; // a pending unsubscribe or removal is off
                subscribe = !mirror.Subscribed;
                mirror.Subscribed = true;
                break;
            }
        }

        // Before the new copy is subscribed, so nothing of the new node reaches them. Whoever is this very browser is added back.
        foreach (var other in left)
        {
            if (_connections.TryGetValue(other, out var watched))
            {
                watched.TryRemove(server, out _);
            }

            await hub.Groups.RemoveFromGroupAsync(other, Group(server), cancellationToken);
        }

        _connections.GetOrAdd(connectionId, _ => new()).TryAdd(server, 0);
        // First the group, then the copy: output arriving in between reaches the browser twice at most, never zero times.
        await hub.Groups.AddToGroupAsync(connectionId, Group(server), cancellationToken);
        var snapshot = mirror.Since(fromSequence);
        if (subscribe)
        {
            _ = SubscribeAsync(mirror);
        }

        return new ConsoleSnapshot(snapshot, agents.Find(node) is not null);
    }

    public async Task UnwatchAsync(string connectionId, ServerId server)
    {
        if (_connections.TryGetValue(connectionId, out var watched))
        {
            watched.TryRemove(server, out _);
        }

        await hub.Groups.RemoveFromGroupAsync(connectionId, Group(server));
        Leave(connectionId, server);
    }

    /// <summary>
    /// Nobody watches the server's console anymore (it was suspended, 1.0.24): whoever may still see it watches it again
    /// by opening it, which checks again.
    /// </summary>
    public async Task EndWatchesAsync(ServerId server)
    {
        foreach (var (connectionId, watched) in _connections)
        {
            if (watched.TryRemove(server, out _))
            {
                await hub.Groups.RemoveFromGroupAsync(connectionId, Group(server));
                Leave(connectionId, server);
            }
        }
    }

    /// <summary>The browser connection is gone: it watches nothing anymore.</summary>
    public void Disconnected(string connectionId)
    {
        if (_connections.TryRemove(connectionId, out var watched))
        {
            foreach (var server in watched.Keys)
            {
                Leave(connectionId, server);
            }
        }
    }

    /// <summary>Output from an agent; ignored unless it is about one of that node's watched servers.</summary>
    public async Task ReceiveAsync(NodeId node, ServerConsoleOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var server = new ServerId(output.ServerId);
        if (!_mirrors.TryGetValue(server, out var mirror) || mirror.Node != node)
        {
            return;
        }

        // Absent in the JSON of a faulty agent: what is not an entry is no output.
        List<ConsoleEntry> entries = [.. (output.Entries ?? []).Where(e => e is { Text: not null })];
        if (!mirror.Spend(entries.Sum(e => (long)e.Text.Length), clock.GetTimestamp(), clock))
        {
            if (mirror.ShouldLogDropped(clock.GetUtcNow()))
            {
                LogOutputDropped(server, node);
            }

            return;
        }

        var fresh = mirror.Add(entries);
        if (fresh.Count > 0)
        {
            await hub.Clients.Group(Group(server)).ConsoleOutput(new ConsoleOutputView(output.ServerId, fresh));
        }
    }

    /// <summary>The consoles of <paramref name="node"/> browsers watch, for its Hello: they are subscribed again from there.</summary>
    public IReadOnlyList<ConsoleSubscription> SubscriptionsFor(NodeId node)
    {
        var subscriptions = new List<ConsoleSubscription>();
        foreach (var mirror in _mirrors.Values.Where(m => m.Node == node))
        {
            lock (mirror.Sync)
            {
                mirror.Subscribed = mirror.Watchers.Count > 0;
                if (mirror.Subscribed)
                {
                    subscriptions.Add(new ConsoleSubscription(mirror.Server.Value, mirror.Last));
                }
            }
        }

        return subscriptions;
    }

    /// <summary>
    /// The node knows the server now (it was just provisioned): browsers that watched its console before (the create
    /// dialog opens it) were refused then, and are subscribed now, so they see the install as it runs.
    /// </summary>
    public void Provisioned(ServerId server)
    {
        if (!_mirrors.TryGetValue(server, out var mirror))
        {
            return;
        }

        lock (mirror.Sync)
        {
            if (mirror.Subscribed || mirror.Watchers.Count == 0)
            {
                return;
            }

            mirror.Subscribed = true;
        }

        _ = SubscribeAsync(mirror);
    }

    /// <summary>The node's connection ended: its subscriptions ended with it.</summary>
    public void NodeDisconnected(NodeId node)
    {
        foreach (var mirror in _mirrors.Values.Where(m => m.Node == node))
        {
            lock (mirror.Sync)
            {
                mirror.Subscribed = false;
            }
        }
    }

    private async Task SubscribeAsync(Mirror mirror)
    {
        long? from;
        lock (mirror.Sync)
        {
            from = mirror.Last;
        }

        try
        {
            var ack = await agents.SendAsync(mirror.Node, new SubscribeConsoleCommand(mirror.Server.Value, from), null, CancellationToken.None);
            if (ack?.Status is not (AckStatus.Accepted or AckStatus.AlreadyInState))
            {
                // Offline (the next Hello subscribes it) or refused (the agent does not know the server).
                lock (mirror.Sync)
                {
                    mirror.Subscribed = false;
                }

                if (ack is not null)
                {
                    LogSubscribeRefused(mirror.Server, ack.Status, ack.ErrorCode);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (mirror.Sync)
            {
                mirror.Subscribed = false;
            }

            LogSubscribeFailed(ex, mirror.Server);
        }
    }

    private void Leave(string connectionId, ServerId server)
    {
        if (!_mirrors.TryGetValue(server, out var mirror))
        {
            return;
        }

        int generation;
        lock (mirror.Sync)
        {
            if (!mirror.Watchers.Remove(connectionId) || mirror.Watchers.Count > 0)
            {
                return;
            }

            generation = ++mirror.Generation;
        }

        _ = IdleAsync(mirror, generation);
    }

    /// <summary>A reload of the page should not cost a new backlog: the subscription waits a little before it ends.</summary>
    private async Task IdleAsync(Mirror mirror, int generation)
    {
        try
        {
            await Task.Delay(UnsubscribeAfter, clock);
            bool unsubscribe;
            lock (mirror.Sync)
            {
                if (mirror.Generation != generation)
                {
                    return;
                }

                unsubscribe = mirror.Subscribed;
                mirror.Subscribed = false;
            }

            if (unsubscribe)
            {
                await agents.SendAsync(mirror.Node, new UnsubscribeConsoleCommand(mirror.Server.Value), null, CancellationToken.None);
            }

            await Task.Delay(ForgetAfter - UnsubscribeAfter, clock);
            lock (mirror.Sync)
            {
                if (mirror.Generation == generation)
                {
                    _mirrors.TryRemove(new KeyValuePair<ServerId, Mirror>(mirror.Server, mirror));
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogUnsubscribeFailed(ex, mirror.Server);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Console output of server {ServerId} from node {NodeId} was dropped: more than the panel passes on in a second")]
    private partial void LogOutputDropped(ServerId serverId, NodeId nodeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The agent refused the console subscription of server {ServerId}: {Status} {ErrorCode}")]
    private partial void LogSubscribeRefused(ServerId serverId, AckStatus status, string? errorCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not subscribe to the console of server {ServerId}")]
    private partial void LogSubscribeFailed(Exception exception, ServerId serverId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not end the console subscription of server {ServerId}")]
    private partial void LogUnsubscribeFailed(Exception exception, ServerId serverId);

    /// <summary>One server's console copy. Every field is guarded by <see cref="Sync"/>.</summary>
    internal sealed class Mirror(ServerId server, NodeId node)
    {
        private readonly LinkedList<ConsoleEntry> _entries = new();
        private int _length;

        public Lock Sync { get; } = new();

        public ServerId Server { get; } = server;

        public NodeId Node { get; } = node;

        public HashSet<string> Watchers { get; } = [];

        /// <summary>Changes whenever someone starts or stops watching (cancels idle timers).</summary>
        public int Generation { get; set; }

        /// <summary>The agent is (being) asked to send this console's output.</summary>
        public bool Subscribed { get; set; }

        /// <summary>The newest sequence received; null before any output.</summary>
        public long? Last { get; private set; }

        private double _budget = CharactersAtOnce;
        private long _budgetAt;
        private DateTimeOffset _droppedLoggedAt = DateTimeOffset.MinValue;

        /// <summary>Takes <paramref name="characters"/> of the console's budget (<see cref="CharactersPerSecond"/>); false when it has not that many left.</summary>
        public bool Spend(long characters, long now, TimeProvider clock)
        {
            lock (Sync)
            {
                if (_budgetAt != 0)
                {
                    _budget = Math.Min(CharactersAtOnce, _budget + clock.GetElapsedTime(_budgetAt, now).TotalSeconds * CharactersPerSecond);
                }

                _budgetAt = now;
                if (characters > _budget)
                {
                    return false;
                }

                _budget -= characters;
                return true;
            }
        }

        /// <summary>Once a minute for a console: a node that floods it is said so in the log, without flooding the log.</summary>
        public bool ShouldLogDropped(DateTimeOffset now)
        {
            lock (Sync)
            {
                if (now - _droppedLoggedAt < TimeSpan.FromMinutes(1))
                {
                    return false;
                }

                _droppedLoggedAt = now;
                return true;
            }
        }

        /// <summary>Keeps the entries newer than <see cref="Last"/> and returns them.</summary>
        public List<ConsoleEntry> Add(IReadOnlyList<ConsoleEntry> entries)
        {
            lock (Sync)
            {
                // Against the newest kept so far, this batch included: a repeat or an older entry in it is dropped too.
                var fresh = new List<ConsoleEntry>();
                foreach (var entry in entries)
                {
                    if (Last is { } last && entry.Sequence <= last)
                    {
                        continue;
                    }

                    fresh.Add(entry);
                    _entries.AddLast(entry);
                    _length += entry.Text.Length;
                    Last = entry.Sequence;
                }

                while ((_length > Capacity || _entries.Count > MaximumEntries) && _entries.Count > 1)
                {
                    _length -= _entries.First!.Value.Text.Length;
                    _entries.RemoveFirst();
                }

                return fresh;
            }
        }

        /// <summary>The entries after <paramref name="after"/>, with a gap first when the copy no longer reaches back that far.</summary>
        public List<ConsoleEntry> Since(long? after)
        {
            lock (Sync)
            {
                if (_entries.First is not { } first)
                {
                    return [];
                }

                var result = new List<ConsoleEntry>();
                if (after is { } last && last < first.Value.Sequence - 1)
                {
                    result.Add(new ConsoleEntry(first.Value.Sequence - 1, first.Value.At, "", IsGap: true));
                }

                result.AddRange(_entries.Where(e => after is not { } a || e.Sequence > a));
                return result;
            }
        }
    }
}
