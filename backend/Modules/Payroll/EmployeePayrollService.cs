using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Payroll.Dtos;
using AltomateHR.Api.Modules.Payroll.Entities;
using VaultLocked = AltomateHR.Api.Modules.PayrollVault.VaultLockedException;

namespace AltomateHR.Api.Modules.Payroll;

public class EmployeePayrollService : IEmployeePayrollService
{
    private readonly IPayslipRepository _payslips;
    private readonly IEmployeeProfileRepository _profiles;
    private readonly IPayrollAnnualReportService _annual;
    private readonly IStatutoryFileService _statutory;
    private readonly ICurrentUser _currentUser;
    private readonly IPayrollRunRepository _runs;
    private readonly ITp1FormService? _tp1;
    private readonly IPayrollSettingsService? _settings;
    private readonly IEmployeeLoanService? _loans;

    public EmployeePayrollService(
        IPayslipRepository payslips,
        IEmployeeProfileRepository profiles,
        IPayrollAnnualReportService annual,
        IStatutoryFileService statutory,
        ICurrentUser currentUser,
        IPayrollRunRepository runs,
        ITp1FormService? tp1 = null,
        IPayrollSettingsService? settings = null,
        IEmployeeLoanService? loans = null)
    {
        _loans = loans;
        _tp1 = tp1;
        _settings = settings;
        _payslips = payslips;
        _profiles = profiles;
        _annual = annual;
        _statutory = statutory;
        _currentUser = currentUser;
        _runs = runs;
    }

    public async Task<IReadOnlyList<EmployeePayslipSummaryDto>> GetMyPayslipsAsync()
    {
        var profile = await MyProfileAsync();
        if (profile is null) return [];

        // Approved isn't enough: the admin releases a run once they've checked it.
        var rows = (await _payslips.GetForEmployeeAsync(profile.Id))
            .Where(row => PayslipRelease.IsReleased(row.Run))
            .ToList();
        RefuseIfSealedForMe(rows.Select(r => (object)r.Payslip));

        // Locked now, or locked before (they have a password, so copies they
        // already have need it): say how to open them. One password, so the
        // same for every row.
        var settings = _settings is null ? null : await _settings.GetEffectiveAsync();
        var hint = settings is { LockPayslips: true } || profile.PayslipPasswordEncrypted is not null
            ? PayslipLock.Hint
            : null;
        // Stored as UTC; MySQL hands it back unspecified.
        var passwordChangedAt = hint is not null && profile.PayslipPasswordChangedAt is { } at
            ? DateTime.SpecifyKind(at, DateTimeKind.Utc)
            : (DateTime?)null;

        return [.. rows.Select(row => new EmployeePayslipSummaryDto
        {
            Id = row.Payslip.Id,
            PeriodYear = row.Run.PeriodYear,
            PeriodMonth = row.Run.PeriodMonth,
            PeriodLabel = PayrollPeriodLabel.For(row.Run.PeriodYear, row.Run.PeriodMonth),
            GrossPay = row.Payslip.GrossPay,
            NetPay = row.Payslip.NetPay,
            EpfEmployee = row.Payslip.EpfEmployee,
            SocsoEmployee = row.Payslip.SocsoEmployee,
            EisEmployee = row.Payslip.EisEmployee,
            // Tax taken from their pay, so Additional PCB is included and PCB
            // the company pays for them is not — matches the detail view.
            Pcb = row.Payslip.Pcb - row.Payslip.PcbBorneByEmployer + row.Payslip.VoluntaryPcb,
            SubmittedAt = row.Run.SubmittedAt,
            HasLoanStatement = row.Payslip.LoanStatementJson is not null,
            PdfPasswordHint = hint,
            PdfPasswordChangedAt = passwordChangedAt,
        })];
    }

    public async Task<PayslipDto?> GetMyPayslipAsync(string payslipId)
    {
        var payslip = await MineAsync(payslipId);
        if (payslip is null) return null;

        var byType = _settings is not null && (await _settings.GetEffectiveAsync()).PayslipEarningsByType;
        var lineItems = await _payslips.GetLineItemsAsync(payslip.Id);
        RefuseIfSealedForMe(lineItems);
        return PayslipMapper.ToDto(payslip, lineItems, byType);
    }

    public async Task<StatutoryFileResult> RenderMyPayslipPdfAsync(string payslipId, bool loanStatement = true)
    {
        var payslip = await MineAsync(payslipId);

        // Same not-found answer as the JSON read, for the same reason.
        if (payslip is null) return new StatutoryFileResult(false, null, null, null, null);

        // The PDF shows this month only: MineAsync checked the payslip, so
        // its line items are all that's left to open.
        RefuseIfSealedForMe(await _payslips.GetLineItemsAsync(payslip.Id));
        return await AsEmployee(() => _statutory.RenderPayslipPdfAsync(
            payslip.PayrollRunId, payslip.EmployeeProfileId, loanStatement));
    }

    public async Task<IReadOnlyList<MyLoanDto>> GetMyLoansAsync()
    {
        var profile = await MyProfileAsync();
        if (profile is null || _loans is null) return [];

        // Only months they can see count as paid, and a company with the
        // Payroll Vault opens these with the payslips, not before them.
        var rows = (await _payslips.GetForEmployeeAsync(profile.Id))
            .Where(row => PayslipRelease.IsReleased(row.Run))
            .ToList();
        RefuseIfSealedForMe(rows.Select(r => (object)r.Payslip));

        return await _loans.GetForBorrowerAsync(
            profile.Id,
            [.. rows.Select(r => new PayrollLoans.Period(r.Run.PeriodYear, r.Run.PeriodMonth))]);
    }

    public async Task<StatutoryFileResult> RenderMyTp1FormAsync(string payslipId)
    {
        var payslip = await MineAsync(payslipId);
        if (payslip is null || _tp1 is null) return new StatutoryFileResult(false, null, null, null, null);

        await RefuseIfMyYearSealedAsync(payslip.EmployeeProfileId, payslip.PeriodYear);
        return await AsEmployee(() => _tp1.RenderFormAsync(payslip.PayrollRunId, payslip.EmployeeProfileId));
    }

    // ─── Form EA ────────────────────────────────────────────────────────

    // The rule and the rendering are payroll's (shared with the admin's
    // per-employee EA); this only pins them to the caller's own profile.
    public async Task<IReadOnlyList<EmployeeEaFormDto>> GetMyEaFormsAsync()
    {
        var profile = await MyProfileAsync();
        if (profile is null) return [];

        await RefuseIfMyYearSealedAsync(profile.Id, year: null);
        var years = await AsEmployee(() => _annual.GetEmployeeEaYearsAsync(profile.Id));

        // The EA adds up every approved month, so a month approved but not yet
        // released would show through it: the year waits for its release, and
        // a year with nothing released yet isn't listed.
        var unreleased = await YearsWithUnreleasedRunsAsync();
        var releasedYears = (await _payslips.GetForEmployeeAsync(profile.Id))
            .Where(row => PayslipRelease.IsReleased(row.Run))
            .Select(row => row.Run.PeriodYear)
            .ToHashSet();

        return [.. years
            .Where(ea => releasedYears.Contains(ea.Year))
            .Select(ea =>
            {
                if (!unreleased.Contains(ea.Year)) return ea;
                ea.Available = false;
                ea.NotReadyReason = NotReleasedReason(ea.Year);
                return ea;
            })];
    }

    private async Task<HashSet<int>> YearsWithUnreleasedRunsAsync() =>
        (await _runs.GetAllAsync())
            .Where(r => r.Status == PayrollRunStatus.SUBMITTED && !PayslipRelease.IsReleased(r))
            .Select(r => r.PeriodYear)
            .ToHashSet();

    private static string NotReleasedReason(int year) =>
        $"Your {year} Form EA will be ready once all of {year}'s payslips are released to you.";

    public async Task<StatutoryFileResult> RenderMyEaFormAsync(int year)
    {
        var profileId = await MyProfileIdAsync();
        if (profileId is null) return new StatutoryFileResult(false, null, null, null, null);

        await RefuseIfMyYearSealedAsync(profileId, year);
        if ((await YearsWithUnreleasedRunsAsync()).Contains(year))
            return StatutoryFileResult.Refused(NotReleasedReason(year));
        return await AsEmployee(() => _annual.RenderEmployeeEaAsync(profileId, year));
    }

    // ─── Scoping ────────────────────────────────────────────────────────

    // The three ways this can fail — no such payslip, not the caller's, run
    // not approved and released — all return null on purpose. Distinguishing them would
    // tell someone probing ids that a payslip exists, which is already more
    // than they should learn.
    private async Task<Payslip?> MineAsync(string payslipId)
    {
        var profileId = await MyProfileIdAsync();
        if (profileId is null) return null;

        var pair = await _payslips.GetWithRunAsync(payslipId);
        if (pair is null) return null;

        var (payslip, run) = pair.Value;

        if (!string.Equals(payslip.EmployeeProfileId, profileId, StringComparison.Ordinal))
        {
            return null;
        }

        if (!PayslipRelease.IsReleased(run)) return null;

        // Theirs, and filed — but sealed by the Payroll Vault without a copy
        // they can open right now: say how to open it, never show its 0s.
        RefuseIfSealedForMe([payslip]);
        return payslip;
    }

    // ─── Payroll Vault ──────────────────────────────────────────────────

    // An employee of a vault company sees their own figures through their
    // employee copies, opened with their own key. A row that didn't open
    // (their key isn't open this session, or the copy isn't made yet) would
    // read as 0s — refused instead, with what to do.
    private void RefuseIfSealedForMe(IEnumerable<object> rows)
    {
        if (rows.Any(_payslips.IsVaultLocked)) throw VaultLocked.ForEmployee();
    }

    // Documents built from a year of payslips (EA, TP1) read the employee's
    // rows through the run, where one that didn't open is just 0s — nothing
    // throws. So every one of their own payslips and line items for the year
    // (every year when null) is checked first. A company without the vault
    // has no sealed row (turning it off ends only once none is left), so the
    // check — a query per payslip — is skipped for it.
    private async Task RefuseIfMyYearSealedAsync(string profileId, int? year)
    {
        if (_settings is not null && !(await _settings.GetEffectiveAsync()).PayrollVaultEnabled) return;

        foreach (var row in await _payslips.GetForEmployeeAsync(profileId))
        {
            if (year is { } y && row.Run.PeriodYear != y) continue;
            RefuseIfSealedForMe([row.Payslip]);
            RefuseIfSealedForMe(await _payslips.GetLineItemsAsync(row.Payslip.Id));
        }
    }

    // The same for documents built from several months (EA, TP1) and the
    // payslip PDF: a refusal deep inside them is about the caller's own
    // payslips, so it is said in the employee's words.
    private static async Task<T> AsEmployee<T>(Func<Task<T>> build)
    {
        try
        {
            return await build();
        }
        catch (VaultLocked ex) when (ex.ErrorCode == VaultLocked.Code)
        {
            throw VaultLocked.ForEmployee();
        }
    }

    // The caller's OWN profile in the current org, from the token. Never an id
    // off the request — that is the whole boundary this service exists to hold.
    private async Task<EmployeeProfile?> MyProfileAsync()
    {
        var userId = _currentUser.UserId;
        if (string.IsNullOrWhiteSpace(userId)) return null;

        return await _profiles.GetByUserAsync(userId);
    }

    private async Task<string?> MyProfileIdAsync() => (await MyProfileAsync())?.Id;
}
