using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulsar.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PendingNotificationsKeepTheirDestination : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "channel_revision",
                table: "notification_deliveries",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<Guid>(
                name: "server_id",
                table: "notification_deliveries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "target_revision",
                table: "notification_channels",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Servers deleted before 1.2.0 stayed in channels' lists, and blocked saving them: they leave now. A channel
            // left with none gets no server's events, as one whose last server is deleted from now on.
            migrationBuilder.Sql("""
                UPDATE notification_channels
                SET server_ids = ARRAY(SELECT id FROM unnest(server_ids) AS id WHERE id IN (SELECT s.id FROM servers s))
                WHERE server_ids IS NOT NULL;
                """);

            // Messages queued before 1.2.0 name their server only in their subject ("server:{id}[:...]"): it is kept
            // beside them, so the channel's servers are checked when they are sent (the sender also reads the subject).
            migrationBuilder.Sql("""
                UPDATE notification_deliveries
                SET server_id = substring(subject from 8 for 36)::uuid
                WHERE server_id IS NULL
                  AND subject ~ '^server:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}(:|$)';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "channel_revision",
                table: "notification_deliveries");

            migrationBuilder.DropColumn(
                name: "server_id",
                table: "notification_deliveries");

            migrationBuilder.DropColumn(
                name: "target_revision",
                table: "notification_channels");
        }
    }
}
