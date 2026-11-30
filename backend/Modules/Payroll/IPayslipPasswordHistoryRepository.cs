using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll;

// Someone's previous payslip passwords. Tenant-filtered (and employee-scoped
// for a policy-limited admin), like the payslips they open.
public interface IPayslipPasswordHistoryRepository
{
    // Newest first.
    Task<List<PayslipPasswordHistory>> GetForProfileAsync(string employeeProfileId);

    // One entry of theirs; null when it isn't theirs (or isn't in this org).
    Task<PayslipPasswordHistory?> GetAsync(string employeeProfileId, string entryId);

    // Records a retired password, then keeps only the `keep` most recent of
    // that person's.
    Task AddAndTrimAsync(PayslipPasswordHistory entry, int keep);
}
