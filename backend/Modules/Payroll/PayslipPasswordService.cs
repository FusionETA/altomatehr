using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Payroll.Dtos;
using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll;

public class PayslipPasswordService : IPayslipPasswordService
{
    private readonly IEmployeeProfileRepository _profiles;
    private readonly IPayslipRepository _payslips;
    private readonly IUserRepository _users;
    private readonly IPayrollSettingsService _settings;
    private readonly ISecretBox _secrets;
    private readonly IAuditService _audit;
    private readonly ICurrentUser _currentUser;
    private readonly IPayslipPasswordHistoryRepository _history;

    // How many previous passwords each person keeps.
    public const int HistoryKept = 5;

    public PayslipPasswordService(
        IEmployeeProfileRepository profiles,
        IPayslipRepository payslips,
        IUserRepository users,
        IPayrollSettingsService settings,
        ISecretBox secrets,
        IAuditService audit,
        ICurrentUser currentUser,
        IPayslipPasswordHistoryRepository history)
    {
        _history = history;
        _profiles = profiles;
        _payslips = payslips;
        _users = users;
        _settings = settings;
        _secrets = secrets;
        _audit = audit;
        _currentUser = currentUser;
    }

    // Can't be made or read here: no secrets key, or a password saved under a
    // key this server no longer has.
    // Changed again and again underneath every retry (or the profile went).
    public const string ChangedMeanwhile =
        "This payslip password was being changed at the same moment. Try again.";

    public const string Unreadable =
        "This payslip password can't be read on this server, so payslips can't be locked. Contact support.";

    public async Task<string?> ForLockingAsync(string employeeProfileId)
    {
        var profile = await _profiles.GetByIdAsync(employeeProfileId);
        return profile is null ? null : await StoredOrNewAsync(profile);
    }

    public async Task<PayslipPasswordResult> GetMineAsync()
    {
        var profile = await MyProfileAsync();
        if (profile is null) return PayslipPasswordResult.NotFound;
        return await ShowAsync(profile);
    }

    public async Task<PayslipPasswordResult> ChangeMineAsync(string newPassword)
    {
        var profile = await MyProfileAsync();
        if (profile is null) return PayslipPasswordResult.NotFound;

        if (PayslipLock.Problem(newPassword) is { } problem) return new(false, null, problem);

        // The payslip password travels with every file they forward; their
        // sign-in password must never be the one that does.
        var user = await _users.GetByIdAsync(profile.UserId);
        if (user is not null && PasswordHasher.Verify(newPassword, user.PasswordHash))
        {
            return new(false, null,
                "Choose a different password from the one you sign in with — this one goes with every payslip you send on.");
        }

        if (_secrets.Encrypt(newPassword) is not { } encrypted) return new(false, null, Unreadable);
        // Keeps the password it replaces, for PDFs downloaded while it was current.
        if (!await _history.ReplacePasswordAsync(profile.Id, encrypted, HistoryKept))
            return new(false, null, ChangedMeanwhile);

        await _audit.WriteAsync(new AuditEvent(
            AuditActions.PayslipPasswordChange,
            "Changed their payslip password",
            TargetType: "EmployeeProfile",
            TargetId: profile.Id));

        return new(true, null, null);
    }

    public async Task<PayslipPasswordResult> RevealAsync(string runId, string employeeProfileId)
    {
        var profile = await OnRunAsync(runId, employeeProfileId);
        if (profile is null) return PayslipPasswordResult.NotFound;

        var result = await ShowAsync(profile);
        if (result.Ok)
        {
            var name = await NameOfAsync(profile);
            await _audit.WriteAsync(new AuditEvent(
                AuditActions.PayrollPayslipPasswordReveal,
                $"Showed {name}'s payslip password",
                TargetType: "EmployeeProfile",
                TargetId: profile.Id,
                Metadata: new { EmployeeName = name, PayrollRunId = runId }));
        }
        return result;
    }

    public async Task<IReadOnlyList<string>> HoldersOnRunAsync(string runId)
    {
        var onRun = (await _payslips.GetForRunAsync(runId))
            .Select(p => p.EmployeeProfileId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return onRun.Count == 0 ? [] : await _profiles.GetIdsWithPayslipPasswordAsync(onRun);
    }

    public async Task<PayslipPasswordResult> ResetAsync(string runId, string employeeProfileId)
    {
        var profile = await OnRunAsync(runId, employeeProfileId);
        if (profile is null) return PayslipPasswordResult.NotFound;

        var password = PayslipLock.NewRandomPassword();
        if (_secrets.Encrypt(password) is not { } encrypted) return new(false, null, Unreadable);
        if (!await _history.ReplacePasswordAsync(profile.Id, encrypted, HistoryKept))
            return new(false, null, ChangedMeanwhile);

        var name = await NameOfAsync(profile);
        await _audit.WriteAsync(new AuditEvent(
            AuditActions.PayrollPayslipPasswordReset,
            $"Reset {name}'s payslip password to a new random one",
            TargetType: "EmployeeProfile",
            TargetId: profile.Id,
            Metadata: new { EmployeeName = name, PayrollRunId = runId }));

        return new(true, password, null);
    }

    // ─── Previous passwords ─────────────────────────────────────────────

    public async Task<IReadOnlyList<PayslipPasswordHistoryEntryDto>?> GetMyHistoryAsync()
    {
        var profile = await MyProfileAsync();
        return profile is null ? null : await HistoryOfAsync(profile.Id);
    }

    // Their own, so not audited — no more than the PDFs they can download.
    public async Task<PayslipPasswordResult> GetMyPreviousAsync(string entryId)
    {
        var profile = await MyProfileAsync();
        if (profile is null) return PayslipPasswordResult.NotFound;
        var (result, _) = await PreviousAsync(profile.Id, entryId);
        return result;
    }

    public async Task<IReadOnlyList<PayslipPasswordHistoryEntryDto>?> HistoryOnRunAsync(
        string runId, string employeeProfileId)
    {
        var profile = await OnRunAsync(runId, employeeProfileId);
        return profile is null ? null : await HistoryOfAsync(profile.Id);
    }

    public async Task<PayslipPasswordResult> RevealPreviousAsync(
        string runId, string employeeProfileId, string entryId)
    {
        var profile = await OnRunAsync(runId, employeeProfileId);
        if (profile is null) return PayslipPasswordResult.NotFound;

        var (result, entry) = await PreviousAsync(profile.Id, entryId);
        if (result.Ok && entry is not null)
        {
            var name = await NameOfAsync(profile);
            await _audit.WriteAsync(new AuditEvent(
                AuditActions.PayrollPayslipPasswordHistoryReveal,
                $"Showed {name}'s previous payslip password (in use until {InMalaysia(entry.UsedUntil):d MMM yyyy})",
                TargetType: "EmployeeProfile",
                TargetId: profile.Id,
                Metadata: new { EmployeeName = name, PayrollRunId = runId, HistoryEntryId = entry.Id }));
        }
        return result;
    }

    // The day as the admin's screen shows it: stored UTC, read in Malaysia.
    private static readonly TimeZoneInfo Myt = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kuala_Lumpur");
    private static DateTime InMalaysia(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Myt);

    private async Task<IReadOnlyList<PayslipPasswordHistoryEntryDto>> HistoryOfAsync(string profileId) =>
        [.. (await _history.GetForProfileAsync(profileId)).Select(h => new PayslipPasswordHistoryEntryDto
        {
            Id = h.Id,
            // Stored as UTC; MySQL hands them back unspecified.
            UsedFrom = h.UsedFrom is { } from ? DateTime.SpecifyKind(from, DateTimeKind.Utc) : null,
            UsedUntil = DateTime.SpecifyKind(h.UsedUntil, DateTimeKind.Utc),
        })];

    private async Task<(PayslipPasswordResult Result, PayslipPasswordHistory? Entry)> PreviousAsync(
        string profileId, string entryId)
    {
        var entry = await _history.GetAsync(profileId, entryId);
        if (entry is null) return (PayslipPasswordResult.NotFound, null);
        return _secrets.Decrypt(entry.PasswordEncrypted) is { } password
            ? (new(true, password, null), entry)
            : (new(false, null, Unreadable), entry);
    }

    // Theirs if they have one. Otherwise made now — but only while payslips
    // are locked: with locking off there is nothing to open, and the page
    // then shows no password at all.
    private async Task<PayslipPasswordResult> ShowAsync(EmployeeProfile profile)
    {
        if (profile.PayslipPasswordEncrypted is null && !(await _settings.GetEffectiveAsync()).LockPayslips)
            return PayslipPasswordResult.NotFound;

        var password = await StoredOrNewAsync(profile);
        return password is null ? new(false, null, Unreadable) : new(true, password, null);
    }

    private async Task<string?> StoredOrNewAsync(EmployeeProfile profile)
    {
        if (profile.PayslipPasswordEncrypted is { } stored) return _secrets.Decrypt(stored);

        if (_secrets.Encrypt(PayslipLock.NewRandomPassword()) is not { } made) return null;
        // Whoever stores first wins; everyone reads back the one that's kept.
        // The repository keeps any tracked copy of the profile in step.
        var kept = await _profiles.SetPayslipPasswordIfNoneAsync(profile.Id, made) ?? made;
        return _secrets.Decrypt(kept);
    }

    // Only someone on that run: the run's page is where an admin reaches this
    // from, and a profile id from elsewhere answers not found.
    private async Task<EmployeeProfile?> OnRunAsync(string runId, string employeeProfileId)
    {
        var onRun = (await _payslips.GetForRunAsync(runId))
            .Any(p => string.Equals(p.EmployeeProfileId, employeeProfileId, StringComparison.Ordinal));
        return onRun ? await _profiles.GetByIdAsync(employeeProfileId) : null;
    }

    private async Task<EmployeeProfile?> MyProfileAsync() =>
        _currentUser.UserId is { } userId ? await _profiles.GetByUserAsync(userId) : null;

    private async Task<string> NameOfAsync(EmployeeProfile profile)
    {
        var user = await _users.GetByIdAsync(profile.UserId);
        return PersonName.Display(user?.Name, user?.Email, "an employee");
    }
}
