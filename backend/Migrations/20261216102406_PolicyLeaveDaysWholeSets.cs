using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AltomateHR.Api.Migrations
{
    /// <inheritdoc />
    public partial class PolicyLeaveDaysWholeSets : Migration
    {
        // A policy's dated rows used to be per leave type: "Annual from 2027"
        // left Medical on its earlier figure. They are now whole per-year sets,
        // where a type missing from a set uses the leave type's own days. So
        // that no figure moves, fill every existing set with each of the
        // policy's types it lacks, at the figure that type had in force then
        // (its latest row before that year, the base counting as earliest).
        // A type whose rows all start later stays out, as before. Re-running
        // adds nothing.
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                INSERT INTO `PolicyLeaveEntitlements`
                    (`Id`, `OrganizationId`, `PolicyId`, `LeaveTypeId`, `EffectiveFromYear`, `DefaultDays`, `AccrualMethod`, `CreatedAt`, `UpdatedAt`)
                SELECT UUID(), t.`OrganizationId`, t.`PolicyId`, t.`LeaveTypeId`, y.`Y`, t.`DefaultDays`, NULL, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
                FROM (SELECT DISTINCT `PolicyId`, `EffectiveFromYear` AS `Y`
                      FROM `PolicyLeaveEntitlements` WHERE `EffectiveFromYear` IS NOT NULL) AS y
                JOIN `PolicyLeaveEntitlements` AS t
                  ON t.`PolicyId` = y.`PolicyId` AND (t.`EffectiveFromYear` IS NULL OR t.`EffectiveFromYear` < y.`Y`)
                WHERE NOT EXISTS (
                        SELECT 1 FROM (SELECT `PolicyId`, `LeaveTypeId`, `EffectiveFromYear` FROM `PolicyLeaveEntitlements`) AS x
                        WHERE x.`PolicyId` = t.`PolicyId` AND x.`LeaveTypeId` = t.`LeaveTypeId` AND x.`EffectiveFromYear` = y.`Y`)
                  AND NOT EXISTS (
                        SELECT 1 FROM (SELECT `PolicyId`, `LeaveTypeId`, `EffectiveFromYear` FROM `PolicyLeaveEntitlements`) AS z
                        WHERE z.`PolicyId` = t.`PolicyId` AND z.`LeaveTypeId` = t.`LeaveTypeId`
                          AND z.`EffectiveFromYear` < y.`Y`
                          AND COALESCE(z.`EffectiveFromYear`, -1) > COALESCE(t.`EffectiveFromYear`, -1));
                """);
        }

        // The filled rows say the same as before under the per-type reading,
        // so there is nothing to undo.
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
