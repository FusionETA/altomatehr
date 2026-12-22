using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AltomateHR.Api.Migrations
{
    /// <inheritdoc />
    public partial class LeaveEarnedDays : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DaysSource",
                table: "LeaveTypes",
                type: "varchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "YEARLY")  // existing types: the enum default, never ""
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<bool>(
                name: "GrantAdminOnly",
                table: "LeaveTypes",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<double>(
                name: "GrantDays",
                table: "LeaveTypes",
                type: "double",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "GrantExpiryDays",
                table: "LeaveTypes",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GrantLimit",
                table: "LeaveTypes",
                type: "varchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "NONE")  // existing types: the enum default, never ""
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<bool>(
                name: "GrantNeedsAttachment",
                table: "LeaveTypes",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "GrantRule",
                table: "LeaveTypes",
                type: "varchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "NONE")  // existing types: the enum default, never ""
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<int>(
                name: "MaxGrantsPerYear",
                table: "LeaveTypes",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "LeaveCreditRequests",
                columns: table => new
                {
                    Id = table.Column<string>(type: "varchar(255)", nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    OrganizationId = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    EmployeeId = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    LeaveTypeId = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    WorkedDate = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    Days = table.Column<double>(type: "double", nullable: false),
                    GrantedDays = table.Column<double>(type: "double", nullable: true),
                    Reason = table.Column<string>(type: "varchar(1000)", maxLength: 1000, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    XeroFileId = table.Column<string>(type: "varchar(80)", maxLength: 80, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    AttachmentName = table.Column<string>(type: "varchar(260)", maxLength: 260, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    AttachmentUrl = table.Column<string>(type: "varchar(400)", maxLength: 400, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Status = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CurrentStep = table.Column<int>(type: "int", nullable: false),
                    Approvals = table.Column<string>(type: "longtext", nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ReviewNotes = table.Column<string>(type: "varchar(1000)", maxLength: 1000, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    DecidedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LeaveCreditRequests", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "LeaveCredits",
                columns: table => new
                {
                    Id = table.Column<string>(type: "varchar(255)", nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    OrganizationId = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    EmployeeId = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    LeaveTypeId = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Days = table.Column<double>(type: "double", nullable: false),
                    EarnedOn = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    Source = table.Column<string>(type: "varchar(20)", maxLength: 20, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    RequestId = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    GrantedById = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Note = table.Column<string>(type: "varchar(1000)", maxLength: 1000, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    RevokedAt = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    RevokedById = table.Column<string>(type: "varchar(40)", maxLength: 40, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CreatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LeaveCredits", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_LeaveCreditRequests_EmployeeId_WorkedDate",
                table: "LeaveCreditRequests",
                columns: new[] { "EmployeeId", "WorkedDate" });

            migrationBuilder.CreateIndex(
                name: "IX_LeaveCreditRequests_OrganizationId_Status",
                table: "LeaveCreditRequests",
                columns: new[] { "OrganizationId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_LeaveCredits_EmployeeId_LeaveTypeId",
                table: "LeaveCredits",
                columns: new[] { "EmployeeId", "LeaveTypeId" });

            migrationBuilder.CreateIndex(
                name: "IX_LeaveCredits_RequestId",
                table: "LeaveCredits",
                column: "RequestId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "LeaveCreditRequests");

            migrationBuilder.DropTable(
                name: "LeaveCredits");

            migrationBuilder.DropColumn(
                name: "DaysSource",
                table: "LeaveTypes");

            migrationBuilder.DropColumn(
                name: "GrantAdminOnly",
                table: "LeaveTypes");

            migrationBuilder.DropColumn(
                name: "GrantDays",
                table: "LeaveTypes");

            migrationBuilder.DropColumn(
                name: "GrantExpiryDays",
                table: "LeaveTypes");

            migrationBuilder.DropColumn(
                name: "GrantLimit",
                table: "LeaveTypes");

            migrationBuilder.DropColumn(
                name: "GrantNeedsAttachment",
                table: "LeaveTypes");

            migrationBuilder.DropColumn(
                name: "GrantRule",
                table: "LeaveTypes");

            migrationBuilder.DropColumn(
                name: "MaxGrantsPerYear",
                table: "LeaveTypes");
        }
    }
}
