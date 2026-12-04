using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Pulsar.Api.Security;

namespace Pulsar.Api.Realtime;

/// <summary>
/// How fast one browser connection may call the hub (docs/architecture/08): each call looks a server up and evaluates
/// permissions, and watching a console answers with all the panel holds of it. A page watches what it shows, once, and
/// again after a reconnect; nothing a browser does needs more than this, and a signed-in user who called in a loop
/// would have the panel and its database work for them alone. Agents have their own limits (<c>AgentHubLimits</c>).
/// </summary>
internal sealed partial class PanelHubLimits(TimeProvider clock, ILogger<PanelHubLimits> logger) : IHubFilter
{
    /// <summary>Calls a second on one connection, and how many at once (a list of a few hundred servers watched as its page opens).</summary>
    public const double CallsPerSecond = 50;
    public const double CallsAtOnce = 600;

    /// <summary>Connections one user may have open at the same time (a tab each, and a few devices).</summary>
    public const int MaxConnectionsPerUser = 32;

    private static readonly TimeSpan s_logInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, Bucket> _connections = new(StringComparer.Ordinal);

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        ArgumentNullException.ThrowIfNull(invocationContext);
        ArgumentNullException.ThrowIfNull(next);
        var context = invocationContext.Context;
        var bucket = _connections.GetOrAdd(context.ConnectionId, _ => new Bucket());
        if (!bucket.Take(clock, out var logNow))
        {
            if (logNow)
            {
                LogRefused(context.User?.GetUserId()?.Value, invocationContext.HubMethodName);
            }

            throw new HubException("Too many calls on this connection; try again in a moment.");
        }

        return await next(invocationContext);
    }

    public async Task OnDisconnectedAsync(HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        _connections.TryRemove(context.Context.ConnectionId, out _);
        await next(context, exception);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "User {UserId} calls the live channel ({Method}) faster than any page does: the calls past the limit are refused")]
    private partial void LogRefused(Guid? userId, string method);

    internal sealed class Bucket
    {
        private readonly Lock _lock = new();
        private double _tokens = CallsAtOnce;
        private long _at;
        private long? _loggedAt;

        /// <summary>Whether the call is within the connection's budget; <paramref name="logNow"/> when a refusal is to be logged.</summary>
        public bool Take(TimeProvider clock, out bool logNow)
        {
            logNow = false;
            lock (_lock)
            {
                var now = clock.GetTimestamp();
                if (_at != 0)
                {
                    _tokens = Math.Min(CallsAtOnce, _tokens + (clock.GetElapsedTime(_at, now).TotalSeconds * CallsPerSecond));
                }

                _at = now;
                if (_tokens >= 1)
                {
                    _tokens--;
                    return true;
                }

                if (_loggedAt is not { } at || clock.GetElapsedTime(at, now) >= s_logInterval)
                {
                    _loggedAt = now;
                    logNow = true;
                }

                return false;
            }
        }
    }
}
