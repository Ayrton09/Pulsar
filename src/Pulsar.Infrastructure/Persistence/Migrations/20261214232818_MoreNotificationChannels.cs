using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulsar.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MoreNotificationChannels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_channels_kind",
                table: "notification_channels");

            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_channels_target",
                table: "notification_channels");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_channels_kind",
                table: "notification_channels",
                sql: "kind IN ('discord', 'email', 'gotify', 'matrix', 'ntfy', 'slack', 'telegram', 'webhook')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_channels_target",
                table: "notification_channels",
                sql: "(kind = 'email' AND cardinality(recipients) > 0) OR (kind <> 'email' AND webhook_url_protected IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_channels_kind",
                table: "notification_channels");

            migrationBuilder.DropCheckConstraint(
                name: "ck_notification_channels_target",
                table: "notification_channels");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_channels_kind",
                table: "notification_channels",
                sql: "kind IN ('discord', 'email')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notification_channels_target",
                table: "notification_channels",
                sql: "(kind = 'discord' AND webhook_url_protected IS NOT NULL) OR (kind = 'email' AND cardinality(recipients) > 0)");
        }
    }
}
