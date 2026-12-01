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

    // THE way a person's payslip password is replaced (an employee's change,
    // an admin's reset): sets EmployeeProfile.PayslipPasswordEncrypted (and
    // its PayslipPasswordChangedAt) and files the password it ACTUALLY
    // replaced — not one read earlier, which a concurrent change, reset or
    // first lock may have moved on — then keeps only the `keep` most recent.
    // A conditional write, retried when it lost. False when the profile isn't
    // in this org, or kept changing underneath for every retry.
    Task<bool> ReplacePasswordAsync(string employeeProfileId, string newEncrypted, int keep);
}
