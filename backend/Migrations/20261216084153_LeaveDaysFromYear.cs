using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AltomateHR.Api.Migrations
{
    /// <inheritdoc />
    public partial class LeaveDaysFromYear : Migration
    {
        /// <inheritdoc />
        // Existing policy rows get EffectiveFromYear NULL — the base figure —
        // and no type has dated changes yet, so nothing resolves differently.
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PolicyLeaveEntitlements_PolicyId_LeaveTypeId",
                table: "PolicyLeaveEntitlements");

            migrationBuilder.AddColumn<int>(
                name: "EffectiveFromYear",
                table: "PolicyLeaveEntitlements",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "LeaveTypeDaysChanges",
                columns: table => new
                {
                    Id = table.Column<string>(type: "varchar(255)", nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    OrganizationId = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    LeaveTypeId = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    FromYear = table.Column<int>(type: "int", nullable: false),
                    Days = table.Column<double>(type: "double", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LeaveTypeDaysChanges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LeaveTypeDaysChanges_LeaveTypes_LeaveTypeId",
                        column: x => x.LeaveTypeId,
                        principalTable: "LeaveTypes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_PolicyLeaveEntitlements_PolicyId_LeaveTypeId_EffectiveFromYe~",
                table: "PolicyLeaveEntitlements",
                columns: new[] { "PolicyId", "LeaveTypeId", "EffectiveFromYear" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LeaveTypeDaysChanges_LeaveTypeId_FromYear",
                table: "LeaveTypeDaysChanges",
                columns: new[] { "LeaveTypeId", "FromYear" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LeaveTypeDaysChanges");

            // Dated rows can't survive the old one-row-per-type index.
            migrationBuilder.Sql("DELETE FROM `PolicyLeaveEntitlements` WHERE `EffectiveFromYear` IS NOT NULL;");

            migrationBuilder.DropIndex(
                name: "IX_PolicyLeaveEntitlements_PolicyId_LeaveTypeId_EffectiveFromYe~",
                table: "PolicyLeaveEntitlements");

            migrationBuilder.DropColumn(
                name: "EffectiveFromYear",
                table: "PolicyLeaveEntitlements");

            migrationBuilder.CreateIndex(
                name: "IX_PolicyLeaveEntitlements_PolicyId_LeaveTypeId",
                table: "PolicyLeaveEntitlements",
                columns: new[] { "PolicyId", "LeaveTypeId" },
                unique: true);
        }
    }
}
