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
