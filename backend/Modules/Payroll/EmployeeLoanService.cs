using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Payroll.Dtos;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.Policies.Entities;

namespace AltomateHR.Api.Modules.Payroll;

public class EmployeeLoanService : IEmployeeLoanService
{
    private readonly IEmployeeLoanRepository _loans;
    private readonly IPayrollRunRepository _runs;
    private readonly IDirectoryService _directory;
    private readonly IAuditService _audit;
    // Optional so hand-built instances in tests need not supply it; the app
    // always does. See PayrollDraftStaleness for why saves here mark drafts.
    private readonly IPayrollDraftStaleness? _drafts;
    // Optional so hand-built instances in tests need not supply it; the app
    // always does. See RunPeriodsAsync for the fallback.
    private readonly IPayslipRepository? _payslips;

    // A loan is money to the borrower: an Employee & admin can't record or
    // change their own from the admin portal.
    private readonly IOwnRecordRule? _ownRecord;

    // Loan amounts are not vault-sealed, so support viewing a locked vault
    // company gets them blanked here. Optional for hand-built test instances.
    private readonly PayrollVault.IPayrollSupportView? _supportView;

    private async Task RequireNotOwnAsync(string employeeProfileId)
    {
        if (_ownRecord is not null && await _ownRecord.IsCallersOwnAsync(null, employeeProfileId))
            throw new PayrollLoanException(OwnRecordRule.Refusal);
    }

    public EmployeeLoanService(
        IEmployeeLoanRepository loans,
        IPayrollRunRepository runs,
        IDirectoryService directory,
        IAuditService audit,
        IPayrollDraftStaleness? drafts = null,
        IPayslipRepository? payslips = null,
        IOwnRecordRule? ownRecord = null,
        PayrollVault.IPayrollSupportView? supportView = null)
    {
        _supportView = supportView;
        _ownRecord = ownRecord;
        _drafts = drafts;
        _payslips = payslips;
        _loans = loans;
        _runs = runs;
        _directory = directory;
        _audit = audit;
    }

    public async Task<IReadOnlyList<EmployeeLoanDto>> GetAllAsync(string? employeeProfileId = null)
    {
        var loans = await _loans.GetAllAsync(employeeProfileId);
        if (loans.Count == 0) return [];

        var context = await LoadContextAsync();
        var hide = await HideFiguresAsync();
        return [.. loans.Select(l => ToScreenDto(ToDto(l, context), hide))];
    }

    private async Task<bool> HideFiguresAsync() =>
        _supportView is not null && await _supportView.IsActiveAsync();

    // Support view: every amount 0 (shown as dots) and the warnings — which
    // quote amounts — dropped. Months, status and who borrowed stay.
    private static EmployeeLoanDto ToScreenDto(EmployeeLoanDto dto, bool hide)
    {
        if (!hide) return dto;
        dto.PrincipalAmount = 0;
        dto.InstallmentAmount = 0;
        dto.PaidAmount = 0;
        dto.RepaidOutsideAmount = 0;
        dto.RemainingAmount = 0;
        dto.RemainingToPlan = 0;
        dto.Warnings = [];
        foreach (var i in dto.Schedule) i.Amount = 0;
        foreach (var r in dto.OutsideRepayments) r.Amount = 0;
        return dto;
    }

    public async Task<EmployeeLoanDto?> GetAsync(string id)
    {
        var loan = await _loans.GetByIdAsync(id);
        if (loan is null) return null;

        return ToScreenDto(ToDto(loan, await LoadContextAsync()), await HideFiguresAsync());
    }

    public async Task<EmployeeLoanDto> CreateAsync(SaveEmployeeLoanDto dto)
    {
        await RequireProfileAsync(dto.EmployeeProfileId);
        await RequireNotOwnAsync(dto.EmployeeProfileId);

        var now = DateTime.UtcNow;
        var loan = new EmployeeLoan
        {
            EmployeeProfileId = dto.EmployeeProfileId,
            Type = dto.Type ?? EmployeeLoanType.LOAN,
            PaidOutOn = dto.PaidOutOn,
            StartYear = dto.StartYear,
            StartMonth = dto.StartMonth,
            Notes = dto.Notes,
            CreatedAt = now,
            UpdatedAt = now,
        };

        ApplyTerms(loan, dto);
        await _loans.AddAsync(loan);

        await _audit.WriteAsync(new AuditEvent(
            AuditActions.PayrollLoanCreate,
            $"Recorded a {loan.PrincipalAmount:0.00} {Noun(loan)} over {loan.InstallmentCount} month(s)",
            TargetType: "EmployeeLoan",
            TargetId: loan.Id,
            Metadata: new
            {
                loan.EmployeeProfileId,
                Type = loan.Type.ToString(),
                loan.PaidOutOn,
                loan.PrincipalAmount,
                loan.InstallmentCount,
                loan.StartYear,
                loan.StartMonth,
            }));

        // A draft built before this deducts the old instalment (or none).
        if (_drafts is not null) await _drafts.MarkAllDraftsAsync();
        return ToDto(loan, await LoadContextAsync());
    }

    public async Task<EmployeeLoanDto?> UpdateAsync(string id, SaveEmployeeLoanDto dto)
    {
        var loan = await _loans.GetByIdAsync(id);
        if (loan is null) return null;
        await RequireNotOwnAsync(loan.EmployeeProfileId);

        if (loan.Status == LoanStatus.PAUSED)
        {
            throw new PayrollLoanException("This loan is paused. Resume it before changing its terms.");
        }

        if (loan.Status == LoanStatus.CANCELLED)
        {
            throw new PayrollLoanException("This loan is cancelled. Reactivate it before changing its terms.");
        }

        // Once any month of the loan is filed or awaiting approval, its
        // earlier installments are inside payslips. Re-terming the whole loan
        // would leave those months deducting an amount this schedule no longer
        // contains. Only what is still owed can change, through Re-plan.
        if (PayrollLoans.FirstEditableIndex(loan, (await PeriodsAsync(loan.EmployeeProfileId)).Locked) > 0)
        {
            throw new PayrollLoanException(
                "This loan has already started repaying, so the amount lent and the months already "
                + "deducted are fixed. Use Re-plan to change what is still owed.");
        }

        if (dto.EmployeeProfileId != loan.EmployeeProfileId)
        {
            throw new PayrollLoanException("A loan cannot be moved to a different person. Record a new one instead.");
        }

        // Changing only the notes, the type or a date must not re-split a plan
        // that has skipped months or a cash repayment in it.
        var sameTerms = SameTerms(loan, dto);
        var moved = PayrollLoans.PeriodIndex(loan, dto.StartYear, dto.StartMonth);

        loan.Type = dto.Type ?? loan.Type;
        loan.PaidOutOn = dto.PaidOutOn;
        loan.StartYear = dto.StartYear;
        loan.StartMonth = dto.StartMonth;
        loan.Notes = dto.Notes;
        loan.UpdatedAt = DateTime.UtcNow;

        if (!sameTerms) ApplyTerms(loan, dto);
        else if (moved != 0) SetSchedule(loan, PayrollLoans.MoveStart(PayrollLoans.ResolveSchedule(loan), moved));

        // A plan saved with a repayment is counted from the old start month.
        if (moved != 0)
        {
            foreach (var repayment in loan.OutsideRepayments)
            {
                repayment.ScheduleBeforeJson = null;
                repayment.ScheduleAfterJson = null;
            }
        }
        await _loans.UpdateAsync(loan);

        await _audit.WriteAsync(new AuditEvent(
            AuditActions.PayrollLoanUpdate,
            $"Updated a {Noun(loan)}",
            TargetType: "EmployeeLoan",
            TargetId: loan.Id,
            Metadata: new { Type = loan.Type.ToString(), loan.PrincipalAmount, loan.InstallmentCount }));

        if (_drafts is not null) await _drafts.MarkAllDraftsAsync();
        return ToDto(loan, await LoadContextAsync());
    }

    // ─── Changing a loan that has started ───────────────────────────────

    public async Task<EmployeeLoanDto?> ReplanAsync(string id, ReplanLoanDto dto)
    {
        var loan = await _loans.GetByIdAsync(id);
        if (loan is null) return null;
        await RequireNotOwnAsync(loan.EmployeeProfileId);
        RequireActive(loan, "re-planned");

        var (locked, drafts) = await PeriodsAsync(loan.EmployeeProfileId);
        var firstEditable = PayrollLoans.FirstEditableIndex(loan, locked);
        var before = PayrollLoans.Settled(loan, locked, drafts);

        var after = PayrollLoans.Replan(
            before, PayrollLoans.PayrollBalance(loan), firstEditable,
            dto.Mode, dto.InstallmentCount, dto.InstallmentAmount, dto.Remainder);

        // "Over N months" or "RM X a month" described the loan as recorded. A
        // started loan re-planned is neither any more, so it becomes CUSTOM —
        // which also says at a glance that it was changed. Not started, the
        // re-plan IS the loan's terms, so the admin's mode stands.
        var mode = firstEditable > 0 || dto.Remainder is { Count: > 0 }
            ? LoanRepaymentMode.CUSTOM
            : dto.Mode;

        return await SaveScheduleAsync(
            loan, after, mode, firstEditable,
            AuditActions.PayrollLoanReplan,
            $"Re-planned a {Noun(loan)}: RM {PayrollLoans.RemainingToPlan(before, PayrollLoans.PayrollBalance(loan), firstEditable):N2} "
            + $"still owed, now over {after.Count - firstEditable} month(s)",
            before);
    }

    public async Task<EmployeeLoanDto?> SkipMonthsAsync(string id, SkipLoanMonthsDto dto)
    {
        var loan = await _loans.GetByIdAsync(id);
        if (loan is null) return null;
        await RequireNotOwnAsync(loan.EmployeeProfileId);
        RequireActive(loan, "paused");

        var (locked, drafts) = await PeriodsAsync(loan.EmployeeProfileId);
        var firstEditable = PayrollLoans.FirstEditableIndex(loan, locked);
        var before = PayrollLoans.Settled(loan, locked, drafts);
        var at = RequireChangeableMonth(loan, before.Count, dto.FromYear, dto.FromMonth, firstEditable);
        var after = PayrollLoans.InsertSkipped(before, at, dto.Months);

        return await SaveScheduleAsync(
            loan, after, LoanRepaymentMode.CUSTOM, firstEditable,
            AuditActions.PayrollLoanSkip,
            $"Skipped {dto.Months} month(s) of a {Noun(loan)} from "
            + $"{PayrollLoans.PeriodLabel(dto.FromYear, dto.FromMonth)}",
            before);
    }

    public async Task<EmployeeLoanDto?> PauseAsync(string id, PauseLoanDto dto)
    {
        var loan = await _loans.GetByIdAsync(id);
        if (loan is null) return null;
        await RequireNotOwnAsync(loan.EmployeeProfileId);
        RequireActive(loan, "paused");

        var (locked, drafts) = await PeriodsAsync(loan.EmployeeProfileId);
        var firstEditable = PayrollLoans.FirstEditableIndex(loan, locked);
        var schedule = PayrollLoans.Settled(loan, locked, drafts);
        RequireChangeableMonth(loan, schedule.Count, dto.FromYear, dto.FromMonth, firstEditable);

        SetSchedule(loan, schedule);
        loan.Status = LoanStatus.PAUSED;
        loan.PausedFromYear = dto.FromYear;
        loan.PausedFromMonth = dto.FromMonth;
        loan.UpdatedAt = DateTime.UtcNow;
        await _loans.UpdateAsync(loan);

        await _audit.WriteAsync(new AuditEvent(
            AuditActions.PayrollLoanPause,
            $"Paused a {Noun(loan)} from {PayrollLoans.PeriodLabel(dto.FromYear, dto.FromMonth)}",
            TargetType: "EmployeeLoan",
            TargetId: loan.Id,
            Metadata: new { dto.FromYear, dto.FromMonth }));

        if (_drafts is not null) await _drafts.MarkAllDraftsAsync();
        return ToDto(loan, await LoadContextAsync());
    }

    public async Task<EmployeeLoanDto?> ResumeAsync(string id, ResumeLoanDto dto)
    {
        var loan = await _loans.GetByIdAsync(id);
        if (loan is null) return null;
        await RequireNotOwnAsync(loan.EmployeeProfileId);

        if (loan.Status != LoanStatus.PAUSED || PayrollLoans.PausedIndex(loan) is not { } pausedAt)
        {
            throw new PayrollLoanException("Only a paused loan can be resumed.");
        }

        var (locked, drafts) = await PeriodsAsync(loan.EmployeeProfileId);
        var resumeAt = PayrollLoans.PeriodIndex(loan, dto.Year, dto.Month);

        if (resumeAt < pausedAt)
        {
            throw new PayrollLoanException(
                $"The loan is paused from {PausedLabel(loan)}, so it can resume from that month at the earliest.");
        }

        // The months the pause covered that are already filed took nothing,
        // so deductions can only restart after them.
        var firstEditable = PayrollLoans.FirstEditableIndex(loan, locked);
        if (resumeAt < firstEditable)
        {
            var earliest = PayrollLoans.PeriodAtIndex(loan.StartYear, loan.StartMonth, firstEditable);
            throw new PayrollLoanException(
                $"{PayrollLoans.PeriodLabel(dto.Year, dto.Month)} is already submitted or awaiting approval. "
                + $"Resume from {PayrollLoans.PeriodLabel(earliest.Year, earliest.Month)} or later.");
        }

        var before = PayrollLoans.Settled(loan, locked, drafts);
        var after = PayrollLoans.InsertSkipped(before, pausedAt, resumeAt - pausedAt);
        var pausedLabel = PausedLabel(loan);

        ClearPause(loan);
        return await SaveScheduleAsync(
            loan, after,
            resumeAt > pausedAt ? LoanRepaymentMode.CUSTOM : loan.Mode,
            firstEditable,
            AuditActions.PayrollLoanResume,
            $"Resumed a {Noun(loan)} paused from {pausedLabel}, deducting again from "
            + $"{PayrollLoans.PeriodLabel(dto.Year, dto.Month)}",
            before);
    }

    public async Task<EmployeeLoanDto?> SetStatusAsync(string id, LoanStatus status)
    {
        var loan = await _loans.GetByIdAsync(id);
        if (loan is null) return null;
        await RequireNotOwnAsync(loan.EmployeeProfileId);

        if (loan.Status == LoanStatus.PAUSED && status == LoanStatus.ACTIVE)
        {
            throw new PayrollLoanException("This loan is paused. Resume it, choosing the month deductions restart.");
        }

        // Cancelling twice must not move the month it stopped at.
        if (loan.Status == status) return ToDto(loan, await LoadContextAsync());

        // Months filed while the loan was paused or cancelled took nothing, so
        // they are written in as RM 0 first. Otherwise, once the stop is gone,
        // those months would read as repaid.
        var (locked, drafts) = await PeriodsAsync(loan.EmployeeProfileId);
        var firstEditable = PayrollLoans.FirstEditableIndex(loan, locked);
        SetSchedule(loan, PayrollLoans.Settled(loan, locked, drafts));
        ClearPause(loan);

        // Deductions stop at the first month not yet filed.
        if (status == LoanStatus.CANCELLED)
        {
            var stop = PayrollLoans.PeriodAtIndex(loan.StartYear, loan.StartMonth, firstEditable);
            loan.PausedFromYear = stop.Year;
            loan.PausedFromMonth = stop.Month;
        }

        loan.Status = status;
        loan.UpdatedAt = DateTime.UtcNow;
        await _loans.UpdateAsync(loan);

        await _audit.WriteAsync(new AuditEvent(
            AuditActions.PayrollLoanUpdate,
            $"Set a {Noun(loan)} to {status}",
            TargetType: "EmployeeLoan",
            TargetId: loan.Id,
            Metadata: new { Status = status.ToString() }));

        if (_drafts is not null) await _drafts.MarkAllDraftsAsync();
        return ToDto(loan, await LoadContextAsync());
    }

    public async Task<bool> DeleteAsync(string id)
    {
        var loan = await _loans.GetByIdAsync(id);
        if (loan is null) return false;
        await RequireNotOwnAsync(loan.EmployeeProfileId);

        // Deleting a loan that has been repaying erases the explanation for
        // deductions already on payslips that are filed or awaiting approval.
        if (PayrollLoans.Breakdown(loan, (await PeriodsAsync(loan.EmployeeProfileId)).Locked)
            .Any(i => i.Paid && i.Amount > 0m))
        {
            throw new PayrollLoanException(
                "This loan has already been deducted in at least one run that is submitted or awaiting "
                + "approval, so it cannot be deleted. Cancel it instead — the repayments stay explained.");
        }

        if (loan.OutsideRepayments.Count > 0)
        {
            throw new PayrollLoanException(
                "Repayments made outside payroll are recorded on this loan, so it cannot be deleted. "
                + "Cancel it instead, or remove those repayments first if they were a mistake.");
        }

        await _loans.DeleteAsync(loan);

        await _audit.WriteAsync(new AuditEvent(
            AuditActions.PayrollLoanDelete,
            $"Deleted a {Noun(loan)} that had not started repaying",
            TargetType: "EmployeeLoan",
            TargetId: id));

        if (_drafts is not null) await _drafts.MarkAllDraftsAsync();
        return true;
    }

    // ─── Repaid outside payroll ─────────────────────────────────────────

    public async Task<EmployeeLoanDto?> AddRepaymentAsync(string id, SaveLoanRepaymentDto dto)
    {
        var loan = await _loans.GetByIdAsync(id);
        if (loan is null) return null;
        await RequireNotOwnAsync(loan.EmployeeProfileId);
        RequireNotCancelled(loan);

        var amount = Money.Round2(dto.Amount);
        if (amount <= 0m) throw new PayrollLoanException("The amount repaid must be greater than zero.");
        if (dto.PaidOn is not { } paidOn) throw new PayrollLoanException("Enter the date it was repaid.");
        if (paidOn > DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8)))
        {
            throw new PayrollLoanException("The repayment date is in the future. Record it once the money has come in.");
        }

        if (loan.PaidOutOn is { } paidOut && paidOn < paidOut)
        {
            throw new PayrollLoanException(
                $"The repayment date is before the money was paid out ({paidOut:d MMM yyyy}).");
        }

        var (locked, drafts) = await PeriodsAsync(loan.EmployeeProfileId);
        var firstEditable = PayrollLoans.FirstEditableIndex(loan, locked);

        // Months submitted or awaiting approval are already collecting their
        // share, so only the rest can be repaid another way.
        var before = PayrollLoans.Settled(loan, locked, drafts);
        var left = PayrollLoans.RemainingToPlan(before, PayrollLoans.PayrollBalance(loan), firstEditable);
        if (amount > left)
        {
            throw new PayrollLoanException(left <= 0m
                ? "Nothing is left to repay: every remaining installment is already submitted or awaiting approval."
                : $"Only RM {left:N2} is left to repay after the months already submitted or awaiting approval.");
        }

        // Paying off exactly what is left ends the plan at the locked months,
        // whatever sen of rounding the schedule carried.
        var after = amount == left
            ? [.. before.Take(firstEditable)]
            : PayrollLoans.TakeOffEnd(before, firstEditable, amount);

        var repayment = new EmployeeLoanRepayment
        {
            Amount = amount,
            PaidOn = paidOn,
            Notes = string.IsNullOrWhiteSpace(dto.Notes) ? null : dto.Notes.Trim(),
            CreatedAt = DateTime.UtcNow,
            ScheduleBeforeJson = PayrollLoans.SerialiseSchedule(before),
            ScheduleAfterJson = PayrollLoans.SerialiseSchedule(after),
        };

        // InstallmentAmount stays the agreed monthly figure, and a pause stays
        // even when nothing is left: both come back if this is removed.
        SetSchedule(loan, after);
        await _loans.AddRepaymentAsync(loan, repayment);

        await WriteRepaymentAuditAsync(
            loan, repayment, AuditActions.PayrollLoanRepaymentAdd,
            $"Recorded RM {amount:N2} of a {Noun(loan)} repaid outside payroll", before, after);

        if (_drafts is not null) await _drafts.MarkAllDraftsAsync();
        return ToDto(loan, await LoadContextAsync());
    }

    public async Task<EmployeeLoanDto?> RemoveRepaymentAsync(string id, string repaymentId)
    {
        var loan = await _loans.GetByIdAsync(id);
        var repayment = loan?.OutsideRepayments.FirstOrDefault(r => r.Id == repaymentId);
        if (loan is null || repayment is null) return null;
        await RequireNotOwnAsync(loan.EmployeeProfileId);
        RequireNotCancelled(loan);

        var (locked, drafts) = await PeriodsAsync(loan.EmployeeProfileId);
        var firstEditable = PayrollLoans.FirstEditableIndex(loan, locked);
        var before = PayrollLoans.Settled(loan, locked, drafts);

        // Nothing changed since: the exact plan comes back. Otherwise the money
        // goes on the end of whatever the plan is now.
        var unchanged = loan.ScheduleJson is not null && loan.ScheduleJson == repayment.ScheduleAfterJson;
        var after = unchanged && PayrollLoans.ParseSchedule(repayment.ScheduleBeforeJson) is { } original
            ? PayrollLoans.RestorePlan(loan, original, PayrollLoans.ResolveSchedule(loan), locked)
            : PayrollLoans.AddToEnd(before, firstEditable, repayment.Amount, loan.InstallmentAmount);

        SetSchedule(loan, after);
        await _loans.RemoveRepaymentAsync(loan, repayment);

        await WriteRepaymentAuditAsync(
            loan, repayment, AuditActions.PayrollLoanRepaymentRemove,
            $"Removed an outside-payroll repayment of RM {repayment.Amount:N2} from a {Noun(loan)}", before, after);

        if (_drafts is not null) await _drafts.MarkAllDraftsAsync();
        return ToDto(loan, await LoadContextAsync());
    }

    private Task WriteRepaymentAuditAsync(
        EmployeeLoan loan, EmployeeLoanRepayment repayment, string action, string summary,
        IReadOnlyList<decimal> before, IReadOnlyList<decimal> after) =>
        _audit.WriteAsync(new AuditEvent(
            action,
            summary,
            TargetType: "EmployeeLoan",
            TargetId: loan.Id,
            Metadata: new
            {
                repayment.Amount,
                repayment.PaidOn,
                repayment.Notes,
                ScheduleBefore = before,
                ScheduleAfter = after,
            }));

    // What generation asks for: each employee's figures for this period.
    // Someone with two loans repays both, so those are summed; an advance is
    // kept apart from a loan.
    public async Task<IReadOnlyDictionary<string, LoanRepaymentsDue>> GetRepaymentsForPeriodAsync(
        int year, int month)
    {
        var repayments = new Dictionary<string, LoanRepaymentsDue>(StringComparer.Ordinal);

        foreach (var loan in await _loans.GetActiveAsync())
        {
            var due = PayrollLoans.InstallmentForPeriod(loan, year, month);
            if (due <= 0m) continue;

            var running = repayments.GetValueOrDefault(loan.EmployeeProfileId) ?? new LoanRepaymentsDue(0m, 0m);
            repayments[loan.EmployeeProfileId] = loan.Type == EmployeeLoanType.ADVANCE
                ? running with { Advances = running.Advances + due }
                : running with { Loans = running.Loans + due };
        }

        return repayments;
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<LoanStatementLine>>> GetStatementsForPeriodAsync(
        int year, int month)
    {
        var loans = await _loans.GetActiveAsync();
        if (loans.Count == 0) return new Dictionary<string, IReadOnlyList<LoanStatementLine>>();

        var months = (await RunPeriodsAsync(null))
            .ToLookup(p => p.EmployeeProfileId, p => new PayrollLoans.Period(p.Year, p.Month), StringComparer.Ordinal);

        return loans
            .GroupBy(l => l.EmployeeProfileId, StringComparer.Ordinal)
            .Select(g => (
                Id: g.Key,
                Lines: (IReadOnlyList<LoanStatementLine>)[.. InBorrowerOrder(g)
                    .Select(l => LoanStatements.AsAt(l, year, month, months[_payslips is null ? string.Empty : g.Key]))
                    .OfType<LoanStatementLine>()]))
            .Where(x => x.Lines.Count > 0)
            .ToDictionary(x => x.Id, x => x.Lines, StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<MyLoanDto>> GetForBorrowerAsync(
        string employeeProfileId, IReadOnlyCollection<PayrollLoans.Period> released)
    {
        var loans = await _loans.GetAllAsync(employeeProfileId);
        if (loans.Count == 0) return [];

        var onPayroll = (await RunPeriodsAsync(employeeProfileId))
            .Select(p => new PayrollLoans.Period(p.Year, p.Month)).ToList();
        return [.. InBorrowerOrder(loans)
            .Select(l => LoanStatements.ForBorrower(l, released, onPayroll))
            .OfType<MyLoanDto>()];
    }

    // Oldest first, and the same order on the screen and on every statement.
    private static IEnumerable<EmployeeLoan> InBorrowerOrder(IEnumerable<EmployeeLoan> loans) =>
        loans.OrderBy(l => l.StartYear).ThenBy(l => l.StartMonth).ThenBy(l => l.CreatedAt).ThenBy(l => l.Id, StringComparer.Ordinal);

    // ─── Helpers ────────────────────────────────────────────────────────

    private static string Noun(EmployeeLoan loan) =>
        loan.Type == EmployeeLoanType.ADVANCE ? "salary advance" : "staff loan";

    private static void SetSchedule(EmployeeLoan loan, IReadOnlyList<decimal> schedule)
    {
        loan.InstallmentCount = schedule.Count;
        loan.ScheduleJson = PayrollLoans.SerialiseSchedule(schedule);
        loan.UpdatedAt = DateTime.UtcNow;
    }

    // Whether an edit leaves the repayment terms as they are. The form always
    // sends the terms back, so an unchanged one is not a request to re-split.
    private static bool SameTerms(EmployeeLoan loan, SaveEmployeeLoanDto dto) =>
        dto.Schedule is not { Count: > 0 }
        && Money.Round2(dto.PrincipalAmount) == loan.PrincipalAmount
        && dto.Mode == loan.Mode
        && (dto.Mode == LoanRepaymentMode.FIXED
            ? dto.InstallmentCount == loan.InstallmentCount
            : dto.InstallmentAmount == loan.InstallmentAmount);

    private static void ApplyTerms(EmployeeLoan loan, SaveEmployeeLoanDto dto)
    {
        loan.PrincipalAmount = Money.Round2(dto.PrincipalAmount);
        loan.Mode = dto.Mode;

        // The plan covers only what payroll still has to collect.
        var balance = PayrollLoans.PayrollBalance(loan);
        if (loan.OutsideRepayments.Count > 0 && balance <= 0m)
        {
            throw new PayrollLoanException(
                $"RM {PayrollLoans.RepaidOutside(loan):N2} has already been repaid outside payroll, which covers "
                + "the whole amount. Remove a repayment first if one was recorded by mistake.");
        }

        if (dto.Schedule is { Count: > 0 })
        {
            // A hand-varied schedule is authoritative — it says both how much
            // each month takes and how many months there are.
            PayrollLoans.ValidateSchedule(dto.Schedule, balance);

            loan.InstallmentCount = dto.Schedule.Count;
            loan.InstallmentAmount = Money.Round2(PayrollLoans.HeadlineInstallment(dto.Schedule, 0));
            loan.ScheduleJson = PayrollLoans.SerialiseSchedule(dto.Schedule);
            return;
        }

        var (terms, schedule) = PayrollLoans.BuildFromTerms(
            dto.Mode, balance, dto.InstallmentCount, dto.InstallmentAmount);

        loan.InstallmentAmount = terms.InstallmentAmount;
        loan.InstallmentCount = terms.InstallmentCount;
        loan.ScheduleJson = PayrollLoans.SerialiseSchedule(schedule);
    }

    // One save path for re-plan, skip and resume, so each writes the same
    // fields and the same before/after audit.
    private async Task<EmployeeLoanDto> SaveScheduleAsync(
        EmployeeLoan loan,
        IReadOnlyList<decimal> schedule,
        LoanRepaymentMode mode,
        int firstEditable,
        string auditAction,
        string auditSummary,
        IReadOnlyList<decimal> before)
    {
        PayrollLoans.ValidateSchedule(schedule, PayrollLoans.PayrollBalance(loan));

        loan.Mode = mode;
        loan.InstallmentCount = schedule.Count;
        loan.InstallmentAmount = Money.Round2(PayrollLoans.HeadlineInstallment(schedule, firstEditable));
        loan.ScheduleJson = PayrollLoans.SerialiseSchedule(schedule);
        loan.UpdatedAt = DateTime.UtcNow;
        await _loans.UpdateAsync(loan);

        await _audit.WriteAsync(new AuditEvent(
            auditAction,
            auditSummary,
            TargetType: "EmployeeLoan",
            TargetId: loan.Id,
            Metadata: new
            {
                Mode = mode.ToString(),
                ScheduleBefore = before,
                ScheduleAfter = schedule,
            }));

        if (_drafts is not null) await _drafts.MarkAllDraftsAsync();
        return ToDto(loan, await LoadContextAsync());
    }

    // The payroll roster lists members who have no saved profile yet, under a
    // stand-in id that exists nowhere. A loan recorded against one would never
    // deduct — no payslip carries that id — and would show no name.
    private async Task RequireProfileAsync(string employeeProfileId)
    {
        // Payroll profiles only: a loan is repaid through payroll, which an
        // Admin or Owner is not on.
        var profiles = await _directory.PayrollProfilesAsync();
        if (!profiles.Any(p => string.Equals(p.Id, employeeProfileId, StringComparison.Ordinal)))
        {
            throw new PayrollLoanException(
                "This employee has no payroll profile yet. Open them under Payroll → Employees, "
                + "save their details, then record the loan.");
        }
    }

    private static void RequireActive(EmployeeLoan loan, string verb)
    {
        switch (loan.Status)
        {
            case LoanStatus.ACTIVE:
                return;
            case LoanStatus.PAUSED:
                throw new PayrollLoanException($"This loan is paused. Resume it before it can be {verb}.");
            default:
                throw new PayrollLoanException($"Only an active loan can be {verb}.");
        }
    }

    private static void RequireNotCancelled(EmployeeLoan loan)
    {
        if (loan.Status is not (LoanStatus.ACTIVE or LoanStatus.PAUSED))
        {
            throw new PayrollLoanException("This loan is cancelled. Reactivate it before changing its repayments.");
        }
    }

    // A skip or pause has to start inside the schedule, and on a month whose
    // payroll is not already submitted or awaiting approval.
    private static int RequireChangeableMonth(
        EmployeeLoan loan, int installments, int year, int month, int firstEditable)
    {
        var index = PayrollLoans.PeriodIndex(loan, year, month);
        var label = PayrollLoans.PeriodLabel(year, month);

        if (index < 0)
        {
            throw new PayrollLoanException(
                $"The loan starts in {PayrollLoans.PeriodLabel(loan.StartYear, loan.StartMonth)}, after "
                + $"{label}. Pick a month from the start onwards.");
        }

        if (index >= installments)
        {
            var end = PayrollLoans.PeriodAtIndex(loan.StartYear, loan.StartMonth, Math.Max(0, installments - 1));
            throw new PayrollLoanException(
                $"The last installment is in {PayrollLoans.PeriodLabel(end.Year, end.Month)}, so there is "
                + $"nothing to pause in {label}.");
        }

        if (index < firstEditable)
        {
            var earliest = PayrollLoans.PeriodAtIndex(loan.StartYear, loan.StartMonth, firstEditable);
            throw new PayrollLoanException(
                $"{label} is already submitted or awaiting approval. The earliest month that can change is "
                + $"{PayrollLoans.PeriodLabel(earliest.Year, earliest.Month)}.");
        }

        return index;
    }

    private static string PausedLabel(EmployeeLoan loan) =>
        loan.PausedFromYear is { } y && loan.PausedFromMonth is { } m
            ? PayrollLoans.PeriodLabel(y, m)
            : string.Empty;

    private static void ClearPause(EmployeeLoan loan)
    {
        loan.Status = LoanStatus.ACTIVE;
        loan.PausedFromYear = null;
        loan.PausedFromMonth = null;
    }

    // The borrower's months, by what their run allows.
    //
    // Locked: submitted OR awaiting approval — an approver is looking at that
    // payslip, deductions included, so its installment must not move under
    // them. Drafts are free to change; they are marked for a re-run.
    private async Task<(IReadOnlyList<PayrollLoans.Period> Locked, IReadOnlyList<PayrollLoans.Period> Drafts)>
        PeriodsAsync(string employeeProfileId)
    {
        var months = await RunPeriodsAsync(employeeProfileId);
        return (
            [.. months.Where(IsLocked).Select(p => new PayrollLoans.Period(p.Year, p.Month))],
            [.. months.Where(p => !IsLocked(p)).Select(p => new PayrollLoans.Period(p.Year, p.Month))]);
    }

    private static bool IsLocked(PayslipRunPeriod p) =>
        p.Status is PayrollRunStatus.SUBMITTED or PayrollRunStatus.PENDING_APPROVAL;

    // Without the payslip store (hand-built instances in tests) every
    // employee is treated as on every month's run — the old month-level rule.
    private async Task<IReadOnlyList<PayslipRunPeriod>> RunPeriodsAsync(string? employeeProfileId)
    {
        if (_payslips is not null) return await _payslips.GetRunPeriodsAsync(employeeProfileId);
        return [.. (await _runs.GetAllAsync())
            .Select(r => new PayslipRunPeriod(employeeProfileId ?? string.Empty, r.PeriodYear, r.PeriodMonth, r.Status))];
    }

    // Everything ToDto needs, loaded once per request rather than per loan.
    private sealed record LoanContext(
        Func<string, IReadOnlyList<PayrollLoans.Period>> SubmittedFor,
        Func<string, IReadOnlyList<PayrollLoans.Period>> LockedFor,
        Func<string, IReadOnlyList<PayrollLoans.Period>> DraftsFor,
        IReadOnlyDictionary<string, string> Names,
        IReadOnlyDictionary<string, EmployeeProfile> Profiles,
        ILookup<string, EmployeeLoan> LoansByEmployee);

    private async Task<LoanContext> LoadContextAsync()
    {
        // One read for every borrower, then looked up per loan.
        var months = await RunPeriodsAsync(null);
        var filed = months.Where(IsLocked).ToList();
        var submittedBy = filed.Where(p => p.Status == PayrollRunStatus.SUBMITTED)
            .ToLookup(p => p.EmployeeProfileId, p => new PayrollLoans.Period(p.Year, p.Month), StringComparer.Ordinal);
        var lockedBy = filed
            .ToLookup(p => p.EmployeeProfileId, p => new PayrollLoans.Period(p.Year, p.Month), StringComparer.Ordinal);
        // The month-level fallback has no employee on its rows, so it applies to all.
        Func<string, IReadOnlyList<PayrollLoans.Period>> submitted = _payslips is null
            ? _ => [.. submittedBy[string.Empty]]
            : id => [.. submittedBy[id]];
        Func<string, IReadOnlyList<PayrollLoans.Period>> locked = _payslips is null
            ? _ => [.. lockedBy[string.Empty]]
            : id => [.. lockedBy[id]];

        var draftsBy = months.Where(p => !IsLocked(p))
            .ToLookup(p => p.EmployeeProfileId, p => new PayrollLoans.Period(p.Year, p.Month), StringComparer.Ordinal);
        Func<string, IReadOnlyList<PayrollLoans.Period>> drafts = _payslips is null
            ? _ => [.. draftsBy[string.Empty]]
            : id => [.. draftsBy[id]];

        // The name lives on the User, not the profile, so the two are joined
        // the same way generation does it.
        var users = (await _directory.GetUsersAsync())
            .ToDictionary(u => u.Id, u => PersonName.Display(u.Name, u.Email), StringComparer.Ordinal);
        var profiles = (await _directory.GetProfilesForCurrentOrgAsync())
            .GroupBy(p => p.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var names = profiles.ToDictionary(
            kv => kv.Key,
            kv => users.GetValueOrDefault(kv.Value.UserId) ?? string.Empty,
            StringComparer.Ordinal);

        // For the 50%-of-salary check, which counts all of a person's loans.
        var loansByEmployee = (await _loans.GetActiveAsync()).ToLookup(l => l.EmployeeProfileId);

        return new LoanContext(submitted, locked, drafts, names, profiles, loansByEmployee);
    }

    private static EmployeeLoanDto ToDto(EmployeeLoan loan, LoanContext context)
    {
        var submittedPeriods = context.SubmittedFor(loan.EmployeeProfileId);
        var lockedPeriods = context.LockedFor(loan.EmployeeProfileId);
        var summary = PayrollLoans.Summarise(loan, submittedPeriods);
        var firstEditable = PayrollLoans.FirstEditableIndex(loan, lockedPeriods);
        var firstEditablePeriod = PayrollLoans.PeriodAtIndex(loan.StartYear, loan.StartMonth, firstEditable);
        var locked = lockedPeriods.ToHashSet();
        var profile = context.Profiles.GetValueOrDefault(loan.EmployeeProfileId);

        return new EmployeeLoanDto
        {
            Id = loan.Id,
            EmployeeProfileId = loan.EmployeeProfileId,
            EmployeeName = context.Names.TryGetValue(loan.EmployeeProfileId, out var name)
                ? name
                : string.Empty,
            Type = loan.Type,
            PaidOutOn = loan.PaidOutOn,
            PrincipalAmount = loan.PrincipalAmount,
            Mode = loan.Mode,
            InstallmentAmount = loan.InstallmentAmount,
            StartYear = loan.StartYear,
            StartMonth = loan.StartMonth,
            InstallmentCount = loan.InstallmentCount,
            Status = loan.Status,
            Notes = loan.Notes,
            Schedule = [.. PayrollLoans.Breakdown(loan, submittedPeriods).Select(i => new LoanInstallmentDto
            {
                Index = i.Index,
                Year = i.Year,
                Month = i.Month,
                PeriodLabel = PayrollLoans.PeriodLabel(i.Year, i.Month),
                Amount = i.Amount,
                Paid = i.Paid,
                Paused = i.Paused,
                Locked = locked.Contains(new PayrollLoans.Period(i.Year, i.Month)),
            })],
            PaidInstallments = summary.PaidInstallments,
            PaidAmount = summary.PaidAmount,
            RepaidOutsideAmount = PayrollLoans.RepaidOutside(loan),
            RemainingAmount = summary.RemainingAmount,
            OutsideRepayments = [.. loan.OutsideRepayments
                .OrderBy(r => r.PaidOn).ThenBy(r => r.CreatedAt)
                .Select(r => new LoanRepaymentDto
                {
                    Id = r.Id, Amount = r.Amount, PaidOn = r.PaidOn, Notes = r.Notes,
                })],
            EndYear = summary.EndYear,
            EndMonth = summary.EndMonth,
            FullyRepaid = summary.FullyRepaid,
            HasStarted = summary.HasStarted,
            PausedFromYear = loan.Status == LoanStatus.PAUSED ? loan.PausedFromYear : null,
            PausedFromMonth = loan.Status == LoanStatus.PAUSED ? loan.PausedFromMonth : null,
            FirstEditableYear = firstEditablePeriod.Year,
            FirstEditableMonth = firstEditablePeriod.Month,
            RemainingToPlan = PayrollLoans.RemainingToPlan(
                PayrollLoans.Settled(loan, lockedPeriods, context.DraftsFor(loan.EmployeeProfileId)), PayrollLoans.PayrollBalance(loan), firstEditable),
            Warnings = PayrollLoans.Warnings(
                loan,
                context.LoansByEmployee[loan.EmployeeProfileId],
                submittedPeriods,
                profile?.SalaryType == SalaryType.MONTHLY ? profile.MonthlySalary : null,
                profile?.LeaveDate),
        };
    }
}
