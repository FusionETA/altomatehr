using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AltomateHR.Api.Migrations
{
    /// <inheritdoc />
    public partial class PayrollVaultEmployeeCopies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CopiesPublicKey",
                table: "VaultUserKeys",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "VaultEmployeeCopy",
                table: "Payslips",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "VaultEmployeeCopy",
                table: "PayslipLineItems",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "VaultEmployeeCopy",
                table: "EmployeeProfiles",
                type: "longtext",
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CopiesPublicKey",
                table: "VaultUserKeys");

            migrationBuilder.DropColumn(
                name: "VaultEmployeeCopy",
                table: "Payslips");

            migrationBuilder.DropColumn(
                name: "VaultEmployeeCopy",
                table: "PayslipLineItems");

            migrationBuilder.DropColumn(
                name: "VaultEmployeeCopy",
                table: "EmployeeProfiles");
        }
    }
}
