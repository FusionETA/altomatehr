using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll;

// Whether a run's payslips are visible to its employees: approved AND released.
// One rule for the Payslips page, a payslip's PDF and TP1, and emailing them.
// An imported month is history from the previous system that staff could
// always see, so it counts as released without a date.
public static class PayslipRelease
{
    public static bool IsReleased(PayrollRun run) =>
        run.Status == PayrollRunStatus.SUBMITTED
        && (run.Source == PayrollRunSource.IMPORTED || run.PayslipsReleasedAt is not null);
}
