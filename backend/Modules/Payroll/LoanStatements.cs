using System.Text.Json;
using AltomateHR.Api.Modules.Payroll.Dtos;
using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll;

// One loan or advance as it stood after a month's payroll — a row of the loan
// statement that follows the payslip.
//
//   Principal = what payroll has taken so far + RepaidOutside + Balance
//
// NotPlanned is the part of the balance no month will take (see PlanOf).
// Stopped: the company cancelled the rest, so nothing more will be taken.
public sealed record LoanStatementLine(
    EmployeeLoanType Type,
    DateOnly? PaidOutOn,
    decimal Principal,
    decimal PaidThisMonth,
    decimal RepaidOutside,
    decimal Balance,
    int PaymentsLeft,
    decimal NotPlanned,
    bool Paused,
    bool Stopped = false);

// What the BORROWER sees of their loans. Pure — no EF, no clock.
//
// Two views of the same schedule: `AsAt` is one month's figures, saved on the
// payslip so January always prints January's balance; `ForBorrower` is where
// the loan stands now, for the employee's Payslips screen.
//
// Admin notes are in neither: they are written for the admin.
public static class LoanStatements
{
    // The plan as payroll will really take it. Months that took nothing are
    // RM 0, as in Settled — but Settled also adds their money after the last
    // month, and on a running loan payroll doesn't: InstallmentForPeriod
    // follows the recorded plan until an admin changes it. Telling someone
    // "RM 200 in February" would then be wrong, so that money is NotPlanned.
    //
    // A paused loan is different: resuming writes all of it into the plan.
    //
    // `filed` decides which months are over; `alsoOnPayroll` are later or
    // unfinished months the person has a payslip in, so they weren't missed.
    private static List<decimal> PlanOf(
        EmployeeLoan loan,
        IReadOnlyCollection<PayrollLoans.Period> filed,
        IReadOnlyCollection<PayrollLoans.Period> alsoOnPayroll)
    {
        var settled = PayrollLoans.Settled(loan, filed, alsoOnPayroll);
        return loan.Status == LoanStatus.ACTIVE
            ? [.. settled.Take(PayrollLoans.ResolveSchedule(loan).Count)]
            : [.. settled];
    }

    // A typed plan may be a sen off the amount lent (ValidateSchedule), and no
    // month will ever take that sen. It isn't something anyone still owes.
    private const decimal RoundingLeft = 0.01m;

    private static decimal Unplanned(decimal balance, decimal toCome)
    {
        var left = Money.Round2(balance - toCome);
        return left > RoundingLeft ? left : 0m;
    }

    // `onPayroll`: the months this person has a payslip in, whatever its run's
    // status — by the time this month is filed, the earlier ones have been.
    // The month itself is added here, as its payslip is still being made.
    //
    // Null when the loan has no place on that month's statement: not paid out
    // yet, already settled, or cancelled with nothing taken this month.
    public static LoanStatementLine? AsAt(
        EmployeeLoan loan, int year, int month, IEnumerable<PayrollLoans.Period> onPayroll)
    {
        // The same loans PayrollLoans.InstallmentForPeriod ever deducts.
        if (loan.Status != LoanStatus.ACTIVE && PayrollLoans.PausedIndex(loan) is null) return null;

        var at = new PayrollLoans.Period(year, month);
        var months = onPayroll
            .Where(p => (p.Year, p.Month).CompareTo((year, month)) < 0)
            .Append(at)
            .ToList();
        var index = PayrollLoans.PeriodIndex(loan, year, month);
        var next = Math.Max(0, index + 1);

        // Months that took nothing are RM 0 in here, so everything up to this
        // month is what was really deducted.
        IReadOnlyList<decimal> schedule = PlanOf(loan, months, []);
        var taken = Money.Round2(schedule.Take(next).Sum());
        var paid = index >= 0 && index < schedule.Count ? Money.Round2(schedule[index]) : 0m;

        // Cash repaid after the month ended isn't part of that month. It has
        // already shortened the plan, so for the payments left it goes back on.
        var first = new DateOnly(year, month, 1);
        var end = first.AddMonths(1).AddDays(-1);
        var outside = Money.Round2(loan.OutsideRepayments.Where(r => r.PaidOn <= end).Sum(r => r.Amount));
        var later = Money.Round2(PayrollLoans.RepaidOutside(loan) - outside);
        if (later > 0m) schedule = PayrollLoans.AddToEnd(schedule, next, later, loan.InstallmentAmount);

        var toCome = schedule.Skip(next).Where(n => n > 0m).ToList();
        var balance = Math.Max(0m, Money.Round2(loan.PrincipalAmount - taken - outside));
        if (toCome.Count == 0 && balance <= RoundingLeft) balance = 0m;
        var stopped = loan.Status == LoanStatus.CANCELLED;
        var started = (loan.PaidOutOn ?? new DateOnly(loan.StartYear, loan.StartMonth, 1)) <= end;
        var repaidOutsideNow = loan.OutsideRepayments.Any(r => r.PaidOn >= first && r.PaidOn <= end);

        var show = paid > 0m
            || (!stopped && started && (balance > 0m || repaidOutsideNow));
        if (!show) return null;

        return new LoanStatementLine(
            loan.Type,
            loan.PaidOutOn,
            loan.PrincipalAmount,
            paid,
            outside,
            balance,
            balance == 0m || stopped ? 0 : toCome.Count,
            stopped ? 0m : Unplanned(balance, toCome.Sum()),
            loan.Status == LoanStatus.PAUSED && index >= PayrollLoans.PausedIndex(loan),
            stopped && balance > 0m);
    }

    // `released`: the months whose payslips the employee can see. A month
    // approved but not released yet still reads as coming up — showing it as
    // paid would tell them their pay is approved before the admin does. So
    // would a month turning to "skipped", hence only released months are
    // settled. `onPayroll`: every month they have a payslip in.
    //
    // Null for a loan cancelled before anything was repaid: usually one
    // recorded by mistake, and nothing they need to know about.
    public static MyLoanDto? ForBorrower(
        EmployeeLoan loan,
        IReadOnlyCollection<PayrollLoans.Period> released,
        IReadOnlyCollection<PayrollLoans.Period> onPayroll)
    {
        var visible = released.ToHashSet();
        var stopsAt = PayrollLoans.PausedIndex(loan);
        var cancelled = loan.Status == LoanStatus.CANCELLED;

        var months = PlanOf(loan, released, onPayroll).Select((amount, index) =>
        {
            var period = PayrollLoans.PeriodAtIndex(loan.StartYear, loan.StartMonth, index);
            var state = amount <= 0m ? MyLoanMonthState.SKIPPED
                : index >= stopsAt ? MyLoanMonthState.ON_HOLD
                : visible.Contains(period) ? MyLoanMonthState.PAID
                : cancelled ? MyLoanMonthState.ON_HOLD
                : MyLoanMonthState.UPCOMING;
            return new MyLoanMonthDto
            {
                PeriodLabel = PayrollLoans.PeriodLabel(period.Year, period.Month),
                Amount = Money.Round2(amount),
                State = state,
            };
        }).ToList();

        var paid = Money.Round2(months.Where(m => m.State == MyLoanMonthState.PAID).Sum(m => m.Amount));
        var outside = PayrollLoans.RepaidOutside(loan);
        if (cancelled && paid == 0m && outside == 0m) return null;

        var toCome = months
            .Where(m => m.State is MyLoanMonthState.UPCOMING or MyLoanMonthState.ON_HOLD)
            .ToList();
        var balance = Math.Max(0m, Money.Round2(loan.PrincipalAmount - paid - outside));
        if (toCome.Count == 0 && balance <= RoundingLeft) balance = 0m;
        var state = balance == 0m || loan.Status == LoanStatus.COMPLETED ? MyLoanState.FINISHED
            : cancelled ? MyLoanState.STOPPED
            : loan.Status == LoanStatus.PAUSED ? MyLoanState.PAUSED
            : MyLoanState.ACTIVE;
        var next = state == MyLoanState.ACTIVE
            ? months.FirstOrDefault(m => m.State == MyLoanMonthState.UPCOMING)
            : null;

        var open = state is MyLoanState.ACTIVE or MyLoanState.PAUSED;

        return new MyLoanDto
        {
            Id = loan.Id,
            Type = loan.Type,
            State = state,
            PaidOutOn = loan.PaidOutOn,
            PrincipalAmount = loan.PrincipalAmount,
            PaidAmount = paid,
            RepaidOutsideAmount = outside,
            RemainingAmount = balance,
            PaymentsLeft = open ? toCome.Count : 0,
            NotPlannedAmount = open ? Unplanned(balance, toCome.Sum(m => m.Amount)) : 0m,
            NextPeriodLabel = next?.PeriodLabel,
            NextAmount = next?.Amount,
            LastPeriodLabel = state == MyLoanState.ACTIVE
                ? months.LastOrDefault(m => m.State == MyLoanMonthState.UPCOMING)?.PeriodLabel
                : null,
            // Under a cancellation the rest will never be taken, so it isn't listed.
            Months = [.. months.Where(m => !cancelled || m.State == MyLoanMonthState.PAID)],
            OutsideRepayments = [.. loan.OutsideRepayments
                .OrderBy(r => r.PaidOn).ThenBy(r => r.CreatedAt)
                .Select(r => new MyLoanRepaymentDto { Amount = r.Amount, PaidOn = r.PaidOn })],
        };
    }

    // ─── On the payslip ─────────────────────────────────────────────────

    // Null rather than "[]" for someone with no loan, so nothing is stored.
    public static string? Serialise(IReadOnlyList<LoanStatementLine>? lines) =>
        lines is { Count: > 0 } ? JsonSerializer.Serialize(lines, PayrollSnapshotJson.Options) : null;

    public static IReadOnlyList<LoanStatementLine> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<LoanStatementLine>>(json, PayrollSnapshotJson.Options) ?? [];
        }
        catch (JsonException)
        {
            // The payslip itself doesn't depend on it.
            return [];
        }
    }
}
