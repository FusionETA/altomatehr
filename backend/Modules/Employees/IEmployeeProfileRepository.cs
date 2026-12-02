using AltomateHR.Api.Modules.Employees.Entities;

namespace AltomateHR.Api.Modules.Employees;

// Data access for the rich per-org employee profile. Tenant-scoped: the query
// filter restricts every read/write to the caller's active org.
public interface IEmployeeProfileRepository
{
    // True when this profile was loaded while its company's Payroll Vault is
    // locked for the caller: its salary, hourly rate, bank account number,
    // fixed allowances and previous-employer figures read as empty, not as
    // what they are. Anything copying or printing those must refuse
    // (VaultLockedException) rather than use the empties. Default keeps test
    // doubles compiling.
    bool IsPayrollLocked(EmployeeProfile profile) => false;

    // The profile for a user IN THE CURRENT ORG (null if none saved yet).
    Task<EmployeeProfile?> GetByUserAsync(string userId);

    // Every profile in the current org. Payroll's generate path needs the
    // whole roster at once rather than one lookup per head.
    Task<List<EmployeeProfile>> GetAllForCurrentOrgAsync();

    // Every profile in a NAMED org, ignoring the tenant filter — for the flows
    // that run with no active org (the master-key access endpoint).
    Task<List<EmployeeProfile>> GetAllForOrgAsync(string organizationId) =>
        Task.FromResult(new List<EmployeeProfile>());

    // Profiles whose leave date has already passed but which are still
    // active. Used by the daily archive sweep, which runs with no request
    // context — so this deliberately IGNORES the tenant filter and covers
    // every org in one pass.
    Task<List<EmployeeProfile>> GetUnarchivedPastLeaversAsync(DateTime before, int max);

    // One user's profile in a NAMED org, ignoring the tenant filter — the
    // employee transfer reads the source and target sides of a move at once.
    // (Defaults keep hand-written test doubles compiling; the real repository overrides.)
    Task<EmployeeProfile?> GetByUserInOrgAsync(string organizationId, string userId) =>
        Task.FromResult<EmployeeProfile?>(null);

    // Every profile this user has, in every org (ignores the tenant filter) —
    // sign-in reads it to tell a current employer from a former one.
    Task<List<EmployeeProfile>> GetByUserAcrossOrgsAsync(string userId) => Task.FromResult(new List<EmployeeProfile>());

    // One profile in the current org by its id (null if none). Default keeps
    // hand-written test doubles compiling; the real repository overrides.
    Task<EmployeeProfile?> GetByIdAsync(string id) => Task.FromResult<EmployeeProfile?>(null);

    // The person's payslip password (EmployeeProfile.PayslipPasswordEncrypted),
    // for PayslipPasswordService only. Sets it unless one is already set and
    // returns the one stored now — two first downloads at once then agree on
    // ONE password. Null when the profile isn't in this org. Stamps
    // PayslipPasswordChangedAt.
    Task<string?> SetPayslipPasswordIfNoneAsync(string profileId, string encrypted) =>
        Task.FromResult<string?>(encrypted);

    // Replacing it (a change or reset) is PayslipPasswordHistoryRepository's
    // ReplacePasswordAsync: it has to file the old one in the same step.

    // Which of these profiles (in the current org) have a payslip password.
    Task<List<string>> GetIdsWithPayslipPasswordAsync(IReadOnlyCollection<string> profileIds) =>
        Task.FromResult(new List<string>());

    Task<EmployeeProfile> AddAsync(EmployeeProfile profile);
    Task UpdateAsync(EmployeeProfile profile);
}
