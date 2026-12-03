using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AltomateHR.Api.Migrations
{
    /// <inheritdoc />
    public partial class WhatsAppNotificationGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "WhatsAppGroupId",
                table: "Organizations",
                type: "varchar(40)",
                maxLength: 40,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "WhatsAppNotificationGroups",
                columns: table => new
                {
                    Id = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Name = table.Column<string>(type: "varchar(120)", maxLength: 120, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ApiKeyEncrypted = table.Column<string>(type: "varchar(512)", maxLength: 512, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ApiKeyHint = table.Column<string>(type: "varchar(8)", maxLength: 8, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ChannelId = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    GroupChatId = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Notifications = table.Column<string>(type: "varchar(400)", maxLength: 400, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WhatsAppNotificationGroups", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_Organizations_WhatsAppGroupId",
                table: "Organizations",
                column: "WhatsAppGroupId");

            // Each company that had its own channel + group chat becomes a group
            // of one, named after it, with the id of the company (unique, and
            // under 40 chars). No key is stored yet: it keeps sending with the
            // server's Wazzup:ApiKey until support pastes one. It gets what it
            // got before — the five notifications that existed.
            migrationBuilder.Sql(@"
                INSERT INTO WhatsAppNotificationGroups
                    (Id, Name, ApiKeyEncrypted, ApiKeyHint, ChannelId, GroupChatId, Notifications, CreatedAt, UpdatedAt)
                SELECT Id, LEFT(Name, 120), NULL, NULL, WhatsAppChannelId, WhatsAppGroupChatId,
                       'payroll-approved,leave-decided,claim-decided,attendance-rejected,daily-summary',
                       UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
                FROM Organizations
                WHERE WhatsAppChannelId IS NOT NULL AND WhatsAppGroupChatId IS NOT NULL;");
            migrationBuilder.Sql(@"
                UPDATE Organizations SET WhatsAppGroupId = Id
                WHERE WhatsAppChannelId IS NOT NULL AND WhatsAppGroupChatId IS NOT NULL;");

            migrationBuilder.DropColumn(
                name: "WhatsAppChannelId",
                table: "Organizations");

            migrationBuilder.DropColumn(
                name: "WhatsAppGroupChatId",
                table: "Organizations");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "WhatsAppChannelId",
                table: "Organizations",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "WhatsAppGroupChatId",
                table: "Organizations",
                type: "varchar(100)",
                maxLength: 100,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            // Back to one channel + chat per company (stored keys are lost).
            migrationBuilder.Sql(@"
                UPDATE Organizations o
                JOIN WhatsAppNotificationGroups g ON g.Id = o.WhatsAppGroupId
                SET o.WhatsAppChannelId = g.ChannelId, o.WhatsAppGroupChatId = g.GroupChatId;");

            migrationBuilder.DropTable(
                name: "WhatsAppNotificationGroups");

            migrationBuilder.DropIndex(
                name: "IX_Organizations_WhatsAppGroupId",
                table: "Organizations");

            migrationBuilder.DropColumn(
                name: "WhatsAppGroupId",
                table: "Organizations");
        }
    }
}
