using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AltomateHR.Api.Migrations
{
    /// <inheritdoc />
    public partial class PayrollVaultSealedColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "VaultSealed",
                table: "SalaryChanges",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "VaultSealed",
                table: "Payslips",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "VaultSealed",
                table: "PayslipLineItems",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "VaultSealed",
                table: "PayrollRuns",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "VaultSealed",
                table: "PayrollRunAdjustments",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "VaultSealed",
                table: "EmployeeProfiles",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "VaultSealed",
                table: "SalaryChanges");

            migrationBuilder.DropColumn(
                name: "VaultSealed",
                table: "Payslips");

            migrationBuilder.DropColumn(
                name: "VaultSealed",
                table: "PayslipLineItems");

            migrationBuilder.DropColumn(
                name: "VaultSealed",
                table: "PayrollRuns");

            migrationBuilder.DropColumn(
                name: "VaultSealed",
                table: "PayrollRunAdjustments");

            migrationBuilder.DropColumn(
                name: "VaultSealed",
                table: "EmployeeProfiles");
        }
    }
}
