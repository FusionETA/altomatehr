using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AltomateHR.Api.Migrations
{
    /// <inheritdoc />
    public partial class PayslipRelease : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "PayslipsReleasedAt",
                table: "PayrollRuns",
                type: "datetime(6)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PayslipsReleasedById",
                table: "PayrollRuns",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            // Runs approved before release existed were visible to their staff
            // the moment they were approved; keep it that way. Only runs from
            // now on wait for the Release button.
            migrationBuilder.Sql(
                "UPDATE `PayrollRuns` SET `PayslipsReleasedAt` = COALESCE(`SubmittedAt`, UTC_TIMESTAMP(6)), "
                + "`PayslipsReleasedById` = `SubmittedById` WHERE `Status` = 'SUBMITTED';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PayslipsReleasedAt",
                table: "PayrollRuns");

            migrationBuilder.DropColumn(
                name: "PayslipsReleasedById",
                table: "PayrollRuns");
        }
    }
}
