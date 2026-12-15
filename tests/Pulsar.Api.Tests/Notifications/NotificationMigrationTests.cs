using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Pulsar.Api.Tests.Infrastructure;
using Pulsar.Application.Abstractions;
using Pulsar.Domain.Common;
using Pulsar.Domain.Notifications;

namespace Pulsar.Api.Tests.Notifications;

public sealed class NotificationMigrationFactory : PulsarApiFactory;

/// <summary>
/// The 1.2.0 migration on what an earlier panel left: pending messages learn the server their subject names, and
/// channels forget deleted servers (left with none, they get no server's events, never every server's).
/// </summary>
public sealed class NotificationMigrationTests(NotificationMigrationFactory factory) : IClassFixture<NotificationMigrationFactory>
{
    private const string Before = "20261214232818_MoreNotificationChannels";

    private const string Message = """{"title":"t","text":"x","severity":"error","fields":[],"link":null}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [DatabaseFact]
    public async Task PendingMessagesFromBefore120KeepTheirServerAndChannelsForgetDeletedOnes()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var context = (DbContext)scope.ServiceProvider.GetRequiredService<IPulsarDbContext>();
        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync(Before, Ct);

        var (channel, deleted, crash, qualified, node, unreadable) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid());
        var server = Guid.NewGuid();
        var db = context.Database;
        await db.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO notification_channels (id, name, kind, is_enabled, events, server_ids, language, webhook_url_protected, recipients, created_at, updated_at)
            VALUES ({channel}, 'legacy', 'email', true, ARRAY['server_crashed','node_offline'], ARRAY[{deleted}]::uuid[], 'en', NULL, ARRAY['ops@example.com'], now(), now())
            """, Ct);
        foreach (var (id, subject, @event) in new[]
                 {
                     (crash, $"server:{server}", "server_crashed"),
                     (qualified, $"server:{server}:start_failed", "server_crashed"),
                     (node, $"node:{Guid.NewGuid()}:offline", "node_offline"),
                     (unreadable, "server:not-an-id", "server_crashed"),
                 })
        {
            await db.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO notification_deliveries (id, channel_id, event, subject, message, status, attempts, next_attempt_at, last_error, created_at, sent_at)
                VALUES ({id}, {channel}, {@event}, {subject}, {Message}::jsonb, 'pending', 0, now() + interval '1 hour', NULL, now(), NULL)
                """, Ct);
        }

        await migrator.MigrateAsync(cancellationToken: Ct);

        var pulsar = scope.ServiceProvider.GetRequiredService<IPulsarDbContext>();
        var migrated = await pulsar.NotificationChannels.AsNoTracking().SingleAsync(c => c.Id == new NotificationChannelId(channel), Ct);
        Assert.Equal([], migrated.ServerIds);
        var deliveries = await pulsar.NotificationDeliveries.AsNoTracking().Where(d => d.ChannelId == new NotificationChannelId(channel)).ToListAsync(Ct);
        Assert.Equal(server, deliveries.Single(d => d.Id == new NotificationDeliveryId(crash)).ServerId);
        Assert.Equal(server, deliveries.Single(d => d.Id == new NotificationDeliveryId(qualified)).ServerId);
        Assert.Null(deliveries.Single(d => d.Id == new NotificationDeliveryId(node)).ServerId);
        Assert.Null(deliveries.Single(d => d.Id == new NotificationDeliveryId(unreadable)).ServerId);

        // With no server left, the channel takes none of the servers' messages; the node's still goes.
        Assert.All(deliveries.Where(d => d.Event == NotificationEvent.ServerCrashed), d => Assert.False(d.StillFor(migrated)));
        Assert.True(deliveries.Single(d => d.Id == new NotificationDeliveryId(node)).StillFor(migrated));
    }
}
