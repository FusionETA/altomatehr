using AltomateHR.Api.Data;
using AltomateHR.Api.Modules.Auth.Entities;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Dtos;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Tests.Audit;
using AltomateHR.Api.Tests.Common;
using Microsoft.EntityFrameworkCore;

namespace AltomateHR.Api.Tests.Payroll;

// Staff loans against a real EF context.
//
// The arithmetic is covered by PayrollLoansTests. What is pinned here is the
// behaviour around a loan that has STARTED repaying — the point after which
// changing it would restate months already filed.
public class EmployeeLoanServiceTests : IDisposable
{
    private readonly AppDbContext _db;
    private readonly StubCurrentUser _currentUser = new();
    private readonly FakeAuditService _audit = new();
    private readonly EmployeeLoanService _service;

    public EmployeeLoanServiceTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"payroll-loans-{Guid.NewGuid()}")
            .Options;
        _db = new AppDbContext(options, _currentUser);

        _service = new EmployeeLoanService(
            new EmployeeLoanRepository(_db),
            new PayrollRunRepository(_db),
            TestDirectory.Over(
                new OrganizationMembershipRepository(_db),
                new UserRepository(_db),
                new EmployeeProfileRepository(_db)),
            _audit);

        Seed();
    }

    public void Dispose() => _db.Dispose();

    private void Seed()
    {
        _db.Users.Add(new User { Id = "usr-1", Email = "aisyah@x.com", Name = "Aisyah Binti Rahman" });
        _db.EmployeeProfiles.Add(new EmployeeProfile
        {
            Id = "emp-1",
            OrganizationId = "org-1",
            UserId = "usr-1",
        });
        _db.SaveChanges();
    }

    private void SeedSubmittedRun(int year, int month) =>
        SeedRun(year, month, PayrollRunStatus.SUBMITTED);

    private void SeedRun(int year, int month, PayrollRunStatus status)
    {
        _db.PayrollRuns.Add(new PayrollRun
        {
            Id = $"run-{year}-{month}",
            OrganizationId = "org-1",
            PeriodYear = year,
            PeriodMonth = month,
            Status = status,
        });
        _db.SaveChanges();
    }

    // An installment is paid by the borrower's OWN payslip in a filed month.
    // With several runs a month, another group's approved run says nothing
    // about whether this borrower was paid — or had anything deducted.
    [Fact]
    public async Task AnInstallment_IsPaidOnlyByAFiledPayslipOfTheBorrower()
    {
        var service = new EmployeeLoanService(
            new EmployeeLoanRepository(_db),
            new PayrollRunRepository(_db),
            TestDirectory.Over(
                new OrganizationMembershipRepository(_db),
                new UserRepository(_db),
                new EmployeeProfileRepository(_db)),
            _audit,
            payslips: new PayslipRepository(_db));
        SeedSubmittedRun(2026, 1);
        SeedSubmittedRun(2026, 2);
        _db.Payslips.AddRange(
            new Payslip { OrganizationId = "org-1", PayrollRunId = "run-2026-1", EmployeeProfileId = "emp-1",
                          PeriodYear = 2026, PeriodMonth = 1 },
            new Payslip { OrganizationId = "org-1", PayrollRunId = "run-2026-2", EmployeeProfileId = "emp-other",
                          PeriodYear = 2026, PeriodMonth = 2 });
        await _db.SaveChangesAsync();

        var loan = await service.CreateAsync(Save(principal: 1200m, count: 12, startYear: 2026, startMonth: 1));

        Assert.Equal(1, loan.PaidInstallments);
    }

    // An Employee & admin can't lend themselves money from the admin portal:
    // a loan names its borrower in the body, where no route guard looks.
    [Fact]
    public async Task An_employee_and_admin_cannot_record_their_own_loan()
    {
        _db.OrganizationMemberships.Add(new OrganizationMembership
        {
            OrganizationId = "org-1", UserId = "usr-1", Role = "Admin", EmploymentRole = "Employee",
        });
        await _db.SaveChangesAsync();
        _currentUser.UserId = "usr-1";
        var directory = TestDirectory.Over(
            new OrganizationMembershipRepository(_db), new UserRepository(_db), new EmployeeProfileRepository(_db));
        var service = new EmployeeLoanService(
            new EmployeeLoanRepository(_db), new PayrollRunRepository(_db), directory, _audit,
            ownRecord: new OwnRecordRule(_currentUser, directory));

        var ex = await Assert.ThrowsAsync<PayrollLoanException>(() => service.CreateAsync(Save()));

        Assert.Contains("your own employee record", ex.Message);
        Assert.Empty(_db.EmployeeLoans);
    }

    private static SaveEmployeeLoanDto Save(
        decimal principal = 1200m,
        LoanRepaymentMode mode = LoanRepaymentMode.FIXED,
        int? count = 12,
        decimal? amount = null,
        int startYear = 2026,
        int startMonth = 1,
        IReadOnlyList<decimal>? schedule = null) => new()
        {
            EmployeeProfileId = "emp-1",
            PrincipalAmount = principal,
            Mode = mode,
            InstallmentCount = count,
            InstallmentAmount = amount,
            StartYear = startYear,
            StartMonth = startMonth,
            Schedule = schedule,
        };

    // ─── Creating ───────────────────────────────────────────────────────

    [Fact]
    public async Task ANewLoan_GetsAScheduleAndAName()
    {
        var loan = await _service.CreateAsync(Save());

        Assert.Equal(12, loan.InstallmentCount);
        Assert.Equal(100m, loan.InstallmentAmount);
        Assert.Equal(12, loan.Schedule.Count);
        Assert.Equal(1200m, loan.Schedule.Sum(i => i.Amount));
        Assert.Equal("Aisyah Binti Rahman", loan.EmployeeName);
        Assert.Equal("Jan 2026", loan.Schedule[0].PeriodLabel);
    }

    [Fact]
    public async Task AHandVariedSchedule_IsKeptVerbatim()
    {
        var loan = await _service.CreateAsync(Save(
            principal: 1200m, schedule: [100m, 100m, 1000m]));

        Assert.Equal(3, loan.InstallmentCount);
        Assert.Equal([100m, 100m, 1000m], loan.Schedule.Select(i => i.Amount));
    }

    [Fact]
    public async Task AScheduleThatDoesNotAddUp_IsRefused()
    {
        await Assert.ThrowsAsync<PayrollLoanException>(() =>
            _service.CreateAsync(Save(principal: 1200m, schedule: [100m, 100m])));
    }

    [Fact]
    public async Task CreatingIsAudited()
    {
        await _service.CreateAsync(Save());

        Assert.True(_audit.Recorded("payroll.loan.create"));
    }

    // ─── A loan that has started is fixed ───────────────────────────────

    // Its earlier installments are inside filed payslips. Re-terming it would
    // leave those months deducting an amount the schedule no longer contains.
    [Fact]
    public async Task ALoanThatHasStarted_CannotBeReTermed()
    {
        var created = await _service.CreateAsync(Save());
        SeedSubmittedRun(2026, 1);

        var ex = await Assert.ThrowsAsync<PayrollLoanException>(() =>
            _service.UpdateAsync(created.Id, Save(principal: 2400m)));

        Assert.Contains("already started repaying", ex.Message);
    }

    [Fact]
    public async Task ALoanThatHasStarted_CannotBeDeleted()
    {
        var created = await _service.CreateAsync(Save());
        SeedSubmittedRun(2026, 1);

        var ex = await Assert.ThrowsAsync<PayrollLoanException>(() =>
            _service.DeleteAsync(created.Id));

        Assert.Contains("Cancel it instead", ex.Message);
    }

    // Before it starts, it is just a plan — editing and deleting are free.
    [Fact]
    public async Task ALoanThatHasNotStarted_CanBeEditedAndDeleted()
    {
        var created = await _service.CreateAsync(Save());

        var updated = await _service.UpdateAsync(created.Id, Save(principal: 2400m, count: 6));
        Assert.Equal(2400m, updated!.PrincipalAmount);
        Assert.Equal(6, updated.InstallmentCount);

        Assert.True(await _service.DeleteAsync(created.Id));
        Assert.Empty(await _service.GetAllAsync());
    }

    // A DRAFT run is not evidence of anything being deducted yet.
    [Fact]
    public async Task ADraftRun_DoesNotStartALoan()
    {
        var created = await _service.CreateAsync(Save());
        _db.PayrollRuns.Add(new PayrollRun
        {
            Id = "run-draft",
            OrganizationId = "org-1",
            PeriodYear = 2026,
            PeriodMonth = 1,
            Status = PayrollRunStatus.DRAFT,
        });
        await _db.SaveChangesAsync();

        Assert.False((await _service.GetAsync(created.Id))!.HasStarted);
    }

    // ─── Progress tracks the submitted runs ─────────────────────────────

    [Fact]
    public async Task ProgressFollowsTheSubmittedRuns()
    {
        var created = await _service.CreateAsync(Save());
        SeedSubmittedRun(2026, 1);
        SeedSubmittedRun(2026, 2);

        var loan = await _service.GetAsync(created.Id);

        Assert.Equal(2, loan!.PaidInstallments);
        Assert.Equal(200m, loan.PaidAmount);
        Assert.Equal(1000m, loan.RemainingAmount);
        Assert.True(loan.Schedule[0].Paid);
        Assert.False(loan.Schedule[2].Paid);
    }

    // ─── What a run deducts ─────────────────────────────────────────────

    [Fact]
    public async Task TheRepaymentForAPeriod_IsTheInstallmentDue()
    {
        await _service.CreateAsync(Save());

        var due = await _service.GetRepaymentsForPeriodAsync(2026, 1);

        Assert.Equal(new LoanRepaymentsDue(100m, 0m), due["emp-1"]);
    }

    // Someone with two loans repays both in the same month.
    [Fact]
    public async Task TwoLoansForOnePerson_AreSummed()
    {
        await _service.CreateAsync(Save(principal: 1200m, count: 12));
        await _service.CreateAsync(Save(principal: 600m, count: 6));

        var due = await _service.GetRepaymentsForPeriodAsync(2026, 1);

        Assert.Equal(new LoanRepaymentsDue(200m, 0m), due["emp-1"]);
    }

    // Cancelling has to stop the deduction from the very next run.
    [Fact]
    public async Task ACancelledLoan_StopsDeducting()
    {
        var created = await _service.CreateAsync(Save());
        await _service.SetStatusAsync(created.Id, LoanStatus.CANCELLED);

        Assert.Empty(await _service.GetRepaymentsForPeriodAsync(2026, 1));
    }

    [Fact]
    public async Task APeriodBeforeTheLoanStarts_DeductsNothing()
    {
        await _service.CreateAsync(Save(startYear: 2026, startMonth: 6));

        Assert.Empty(await _service.GetRepaymentsForPeriodAsync(2026, 1));
    }

    // ─── Tenant isolation ───────────────────────────────────────────────

    [Fact]
    public async Task AnotherOrgSeesNoneOfOurLoans()
    {
        await _service.CreateAsync(Save());

        _currentUser.OrganizationId = "org-2";
        Assert.Empty(await _service.GetAllAsync());
        Assert.Empty(await _service.GetRepaymentsForPeriodAsync(2026, 1));

        _currentUser.OrganizationId = "org-1";
        Assert.Single(await _service.GetAllAsync());
    }

    [Fact]
    public async Task AMissingLoan_IsNotFound()
    {
        Assert.Null(await _service.GetAsync("nope"));
        Assert.Null(await _service.UpdateAsync("nope", Save()));
        Assert.False(await _service.DeleteAsync("nope"));
    }

    // ─── Changing a loan that has started ───────────────────────────────

    // RM 1,200 over 12 months from Jan 2026 (RM 100 a month), Jan–Mar filed.
    private async Task<EmployeeLoanDto> StartedLoanAsync()
    {
        var created = await _service.CreateAsync(Save());
        SeedSubmittedRun(2026, 1);
        SeedSubmittedRun(2026, 2);
        SeedSubmittedRun(2026, 3);
        return (await _service.GetAsync(created.Id))!;
    }

    [Fact]
    public async Task AStartedLoan_ShowsWhatIsLeftToPlan()
    {
        var loan = await StartedLoanAsync();

        Assert.Equal(2026, loan.FirstEditableYear);
        Assert.Equal(4, loan.FirstEditableMonth);
        Assert.Equal(900m, loan.RemainingToPlan);
        Assert.All(loan.Schedule.Take(3), i => Assert.True(i.Locked));
    }

    // Longer: the RM 900 left over 18 months instead of 9. The filed months
    // stay, the end moves out, and "over N months" no longer describes it.
    [Fact]
    public async Task ReplanningAStartedLoan_KeepsTheFiledMonthsAndMakesItCustom()
    {
        var loan = await StartedLoanAsync();

        var replanned = (await _service.ReplanAsync(loan.Id, new ReplanLoanDto
        {
            Mode = LoanRepaymentMode.FIXED,
            InstallmentCount = 18,
        }))!;

        Assert.Equal(LoanRepaymentMode.CUSTOM, replanned.Mode);
        Assert.Equal(21, replanned.InstallmentCount);
        Assert.Equal([100m, 100m, 100m], replanned.Schedule.Take(3).Select(i => i.Amount));
        Assert.Equal(50m, replanned.InstallmentAmount);
        Assert.Equal(3, replanned.PaidInstallments);
        Assert.Equal((2027, 9), (replanned.EndYear, replanned.EndMonth));
        Assert.Equal(1200m, replanned.Schedule.Sum(i => i.Amount));

        var audit = _audit.Written.Single(e => e.Action == AuditActions.PayrollLoanReplan);
        Assert.Contains("900.00", audit.Summary);
    }

    // An approver is looking at April's payslips, loan deduction included —
    // it must not move under them.
    [Fact]
    public async Task AMonthAwaitingApproval_IsLockedToo()
    {
        var created = await _service.CreateAsync(Save());
        SeedRun(2026, 1, PayrollRunStatus.PENDING_APPROVAL);

        var replanned = (await _service.ReplanAsync(created.Id, new ReplanLoanDto
        {
            Mode = LoanRepaymentMode.FIXED,
            InstallmentCount = 2,
        }))!;

        Assert.Equal([100m, 550m, 550m], replanned.Schedule.Select(i => i.Amount));
    }

    // The old "cancel and record a new one" dead end now points to Re-plan.
    [Fact]
    public async Task EditingAStartedLoanWholesale_PointsToReplan()
    {
        var loan = await StartedLoanAsync();

        var ex = await Assert.ThrowsAsync<PayrollLoanException>(() =>
            _service.UpdateAsync(loan.Id, Save(principal: 2400m)));

        Assert.Contains("Re-plan", ex.Message);
    }

    [Fact]
    public async Task SkippingMonths_PushesTheLoanLater()
    {
        var loan = await StartedLoanAsync();

        var skipped = (await _service.SkipMonthsAsync(loan.Id, new SkipLoanMonthsDto
        {
            FromYear = 2026, FromMonth = 5, Months = 2,
        }))!;

        Assert.Equal(0m, await RepaymentAsync(2026, 5));
        Assert.Equal(0m, await RepaymentAsync(2026, 6));
        Assert.Equal(100m, await RepaymentAsync(2026, 7));
        Assert.Equal((2027, 2), (skipped.EndYear, skipped.EndMonth));
        Assert.Equal(LoanRepaymentMode.CUSTOM, skipped.Mode);
    }

    [Fact]
    public async Task AFiledMonth_CannotBeSkipped()
    {
        var loan = await StartedLoanAsync();

        var ex = await Assert.ThrowsAsync<PayrollLoanException>(() =>
            _service.SkipMonthsAsync(loan.Id, new SkipLoanMonthsDto
            {
                FromYear = 2026, FromMonth = 2, Months = 1,
            }));

        Assert.Contains("Apr 2026", ex.Message);   // the earliest that can change
    }

    // Paused from April, April and May run while paused, resumed from June:
    // those two months become RM 0 and the loan ends two months later.
    [Fact]
    public async Task PausingThenResuming_WritesThePauseInAndEndsLater()
    {
        var loan = await StartedLoanAsync();

        var paused = (await _service.PauseAsync(loan.Id, new PauseLoanDto { FromYear = 2026, FromMonth = 4 }))!;
        Assert.Equal(LoanStatus.PAUSED, paused.Status);
        Assert.Equal(100m, await RepaymentAsync(2026, 3));
        Assert.Equal(0m, await RepaymentAsync(2026, 4));

        SeedSubmittedRun(2026, 4);
        SeedSubmittedRun(2026, 5);
        var whilePaused = (await _service.GetAsync(loan.Id))!;
        Assert.Equal(3, whilePaused.PaidInstallments);   // April and May took nothing

        var resumed = (await _service.ResumeAsync(loan.Id, new ResumeLoanDto { Year = 2026, Month = 6 }))!;

        Assert.Equal(LoanStatus.ACTIVE, resumed.Status);
        Assert.Null(resumed.PausedFromYear);
        Assert.Equal(0m, resumed.Schedule[3].Amount);
        Assert.Equal(0m, resumed.Schedule[4].Amount);
        Assert.Equal(100m, await RepaymentAsync(2026, 6));
        Assert.Equal((2027, 2), (resumed.EndYear, resumed.EndMonth));
        Assert.Equal(900m, resumed.RemainingAmount);
    }

    [Fact]
    public async Task ResumingIntoAFiledMonth_IsRefused()
    {
        var loan = await StartedLoanAsync();
        await _service.PauseAsync(loan.Id, new PauseLoanDto { FromYear = 2026, FromMonth = 4 });
        SeedSubmittedRun(2026, 4);

        var ex = await Assert.ThrowsAsync<PayrollLoanException>(() =>
            _service.ResumeAsync(loan.Id, new ResumeLoanDto { Year = 2026, Month = 4 }));

        Assert.Contains("May 2026", ex.Message);
    }

    // "Reactivate" would silently resume from whenever — Resume asks which month.
    [Fact]
    public async Task APausedLoan_IsResumedNotReactivated()
    {
        var loan = await StartedLoanAsync();
        await _service.PauseAsync(loan.Id, new PauseLoanDto { FromYear = 2026, FromMonth = 4 });

        await Assert.ThrowsAsync<PayrollLoanException>(() =>
            _service.SetStatusAsync(loan.Id, LoanStatus.ACTIVE));
    }

    // Cancelled while paused: the paused months already filed took nothing,
    // so they are written in as RM 0 rather than read back as repaid.
    [Fact]
    public async Task CancellingAPausedLoan_DoesNotCountThePausedMonthsAsRepaid()
    {
        var loan = await StartedLoanAsync();
        await _service.PauseAsync(loan.Id, new PauseLoanDto { FromYear = 2026, FromMonth = 4 });
        SeedSubmittedRun(2026, 4);

        var cancelled = (await _service.SetStatusAsync(loan.Id, LoanStatus.CANCELLED))!;

        Assert.Equal(300m, cancelled.PaidAmount);
        Assert.Equal(0m, cancelled.Schedule[3].Amount);
        Assert.Equal(900m, cancelled.RemainingAmount);
    }

    [Fact]
    public async Task APausedLoan_CannotBeReplannedUntilResumed()
    {
        var loan = await StartedLoanAsync();
        await _service.PauseAsync(loan.Id, new PauseLoanDto { FromYear = 2026, FromMonth = 4 });

        var ex = await Assert.ThrowsAsync<PayrollLoanException>(() =>
            _service.ReplanAsync(loan.Id, new ReplanLoanDto { InstallmentCount = 3 }));

        Assert.Contains("Resume", ex.Message);
    }

    // The payroll roster lists members without a saved profile under a
    // stand-in id. A loan against one would never deduct.
    [Fact]
    public async Task ALoanForSomeoneWithNoPayrollProfile_IsRefused()
    {
        var dto = Save();
        dto.EmployeeProfileId = "stand-in-guid";

        var ex = await Assert.ThrowsAsync<PayrollLoanException>(() => _service.CreateAsync(dto));

        Assert.Contains("no payroll profile", ex.Message);
    }

    private async Task<decimal> RepaymentAsync(int year, int month) =>
        (await _service.GetRepaymentsForPeriodAsync(year, month)).GetValueOrDefault("emp-1")?.Total ?? 0m;

    // ─── Loan or advance ────────────────────────────────────────────────

    [Fact]
    public async Task AnAdvance_IsKeptApartFromALoan()
    {
        await _service.CreateAsync(Save(principal: 1200m, count: 12));
        var dto = Save(principal: 300m, count: 1);
        dto.Type = EmployeeLoanType.ADVANCE;
        dto.PaidOutOn = new DateOnly(2025, 12, 20);
        var advance = await _service.CreateAsync(dto);

        Assert.Equal(EmployeeLoanType.ADVANCE, advance.Type);
        Assert.Equal(new DateOnly(2025, 12, 20), advance.PaidOutOn);
        Assert.Equal(new LoanRepaymentsDue(100m, 300m),
            (await _service.GetRepaymentsForPeriodAsync(2026, 1))["emp-1"]);
    }

    // An API caller from before the type existed doesn't send one.
    [Fact]
    public async Task ATypeLeftOut_IsALoanWhenNew_AndUnchangedWhenEdited()
    {
        Assert.Equal(EmployeeLoanType.LOAN, (await _service.CreateAsync(Save())).Type);

        var dto = Save();
        dto.Type = EmployeeLoanType.ADVANCE;
        var advance = await _service.CreateAsync(dto);
        var updated = await _service.UpdateAsync(advance.Id, Save(principal: 600m, count: 6));

        Assert.Equal(EmployeeLoanType.ADVANCE, updated!.Type);
    }

    // ─── Cancelled loans keep a true balance ────────────────────────────

    // Months filed after a cancellation deducted nothing.
    [Fact]
    public async Task MonthsFiledAfterCancelling_AreNotRepaid()
    {
        var loan = await _service.CreateAsync(Save(principal: 400m, count: 4));
        SeedSubmittedRun(2026, 1);
        await _service.SetStatusAsync(loan.Id, LoanStatus.CANCELLED);
        SeedSubmittedRun(2026, 2);
        await _service.SetStatusAsync(loan.Id, LoanStatus.CANCELLED);   // again: must not move the stop
        SeedSubmittedRun(2026, 3);

        var cancelled = (await _service.GetAsync(loan.Id))!;
        Assert.Equal(100m, cancelled.PaidAmount);
        Assert.Equal(300m, cancelled.RemainingAmount);
        Assert.Null(cancelled.PausedFromYear);

        var active = (await _service.SetStatusAsync(loan.Id, LoanStatus.ACTIVE))!;
        Assert.Equal([100, 0, 0, 100, 100, 100], Amounts(active));
        Assert.Equal(300m, active.RemainingAmount);
        Assert.Equal(300m, active.RemainingToPlan);
        Assert.Equal(100m, await RepaymentAsync(2026, 4));
    }

    // A month awaiting approval when the loan is cancelled did deduct.
    [Fact]
    public async Task AMonthAwaitingApprovalWhenCancelled_StillCountsOnceApproved()
    {
        var loan = await _service.CreateAsync(Save(principal: 400m, count: 4));
        SeedRun(2026, 1, PayrollRunStatus.PENDING_APPROVAL);
        await _service.SetStatusAsync(loan.Id, LoanStatus.CANCELLED);
        (await _db.PayrollRuns.SingleAsync()).Status = PayrollRunStatus.SUBMITTED;
        await _db.SaveChangesAsync();

        Assert.Equal(300m, (await _service.GetAsync(loan.Id))!.RemainingAmount);
    }

    // January is sent back after the cancellation and re-run: it has to deduct
    // the same RM 100 again, because it will count as repaid once approved.
    [Fact]
    public async Task AMonthBeforeTheCancellation_StillDeductsWhenReRun()
    {
        var loan = await _service.CreateAsync(Save(principal: 400m, count: 4));
        SeedRun(2026, 1, PayrollRunStatus.PENDING_APPROVAL);
        await _service.SetStatusAsync(loan.Id, LoanStatus.CANCELLED);
        (await _db.PayrollRuns.SingleAsync()).Status = PayrollRunStatus.DRAFT;
        await _db.SaveChangesAsync();

        Assert.Equal(100m, await RepaymentAsync(2026, 1));
        Assert.Equal(0m, await RepaymentAsync(2026, 2));
    }

    [Fact]
    public async Task ACancelledLoan_CannotBeEdited()
    {
        var loan = await _service.CreateAsync(Save(principal: 400m, count: 4));
        await _service.SetStatusAsync(loan.Id, LoanStatus.CANCELLED);

        await Assert.ThrowsAsync<PayrollLoanException>(
            () => _service.UpdateAsync(loan.Id, Save(principal: 400m, count: 4, startMonth: 6)));
        Assert.Single(await _service.GetAllAsync());
    }

    [Fact]
    public async Task ALoanInAMonthAwaitingApproval_CannotBeDeleted()
    {
        var loan = await _service.CreateAsync(Save(principal: 400m, count: 4));
        SeedRun(2026, 1, PayrollRunStatus.PENDING_APPROVAL);
        await _service.SetStatusAsync(loan.Id, LoanStatus.CANCELLED);

        await Assert.ThrowsAsync<PayrollLoanException>(() => _service.DeleteAsync(loan.Id));
    }

    // ─── A month the borrower was not paid in ───────────────────────────

    // February passed without a payslip for them, so its RM 100 is still owed
    // and can be re-planned or repaid in cash.
    [Fact]
    public async Task AMissedMonth_CanBeReplanned()
    {
        var loan = await _service.CreateAsync(Save(principal: 300m, count: 3));
        SeedSubmittedRun(2026, 1);
        SeedSubmittedRun(2026, 3);

        Assert.Equal(100m, (await _service.GetAsync(loan.Id))!.RemainingToPlan);
        var after = (await _service.ReplanAsync(loan.Id, new ReplanLoanDto { InstallmentCount = 2 }))!;

        Assert.Equal([100, 0, 100, 50, 50], Amounts(after));
        Assert.Equal(100m, after.RemainingAmount);
    }

    [Fact]
    public async Task AMissedMonth_CanBeRepaidInCash()
    {
        var loan = await _service.CreateAsync(Save(principal: 300m, count: 3));
        SeedSubmittedRun(2026, 1);
        SeedSubmittedRun(2026, 3);

        var paid = (await _service.AddRepaymentAsync(loan.Id, Cash(100m)))!;

        Assert.Equal([100, 0, 100], Amounts(paid));
        Assert.True(paid.FullyRepaid);
        Assert.Equal(0m, paid.RemainingAmount);
    }

    // December is reverted while January stays filed (the cascade stops at the
    // year end). Whatever changes before the re-run, December must come out
    // with the deduction it had.
    [Theory]
    [InlineData("cash")]
    [InlineData("replan")]
    [InlineData("cancel")]
    public async Task ARevertedMonthBeforeAFiledOne_KeepsItsDeduction(string change)
    {
        var loan = await _service.CreateAsync(Save(principal: 1200m, count: 12, startYear: 2026, startMonth: 11));
        SeedSubmittedRun(2026, 11);
        SeedRun(2026, 12, PayrollRunStatus.DRAFT);
        SeedSubmittedRun(2027, 1);

        switch (change)
        {
            case "cash": await _service.AddRepaymentAsync(loan.Id, Cash(50m)); break;
            case "replan": await _service.ReplanAsync(loan.Id, new ReplanLoanDto { InstallmentCount = 3 }); break;
            default: await _service.SetStatusAsync(loan.Id, LoanStatus.CANCELLED); break;
        }

        Assert.Equal(100m, await RepaymentAsync(2026, 12));
    }

    // ─── Moving the start month ─────────────────────────────────────────

    [Fact]
    public async Task MovingTheStart_KeepsASkippedCalendarMonth()
    {
        var loan = await _service.CreateAsync(Save(principal: 400m, count: 4));
        var skipped = (await _service.SkipMonthsAsync(
            loan.Id, new SkipLoanMonthsDto { FromYear = 2026, FromMonth = 3, Months = 1 }))!;
        var dto = Save(principal: 400m, startMonth: 2, mode: LoanRepaymentMode.CUSTOM, count: null, amount: skipped.InstallmentAmount);

        var after = (await _service.UpdateAsync(loan.Id, dto))!;

        Assert.Equal([100, 0, 100, 100, 100], Amounts(after));   // Feb, Mar skipped, Apr…
    }

    [Fact]
    public async Task RemovingCashAfterMovingTheStart_DoesNotMoveAnOldSkip()
    {
        var loan = await _service.CreateAsync(Save(principal: 400m, count: 4));
        await _service.SkipMonthsAsync(loan.Id, new SkipLoanMonthsDto { FromYear = 2026, FromMonth = 2, Months = 1 });
        var paid = (await _service.AddRepaymentAsync(loan.Id, Cash(300m)))!;
        await _service.UpdateAsync(loan.Id, Save(
            principal: 400m, startMonth: 3, mode: LoanRepaymentMode.CUSTOM, count: null, amount: paid.InstallmentAmount));

        var back = (await _service.RemoveRepaymentAsync(loan.Id, paid.OutsideRepayments.Single().Id))!;

        Assert.Equal([100, 100, 100, 100], Amounts(back));
    }

    [Fact]
    public async Task ALoan_CannotBeMovedToAnotherPerson()
    {
        var loan = await _service.CreateAsync(Save());
        var dto = Save();
        dto.EmployeeProfileId = "emp-2";

        await Assert.ThrowsAsync<PayrollLoanException>(() => _service.UpdateAsync(loan.Id, dto));
    }

    // Its only filed month was paused, so nothing was ever deducted.
    [Fact]
    public async Task ALoanThatNeverDeducted_CanBeDeleted()
    {
        var loan = await _service.CreateAsync(Save(principal: 400m, count: 4));
        await _service.PauseAsync(loan.Id, new PauseLoanDto { FromYear = 2026, FromMonth = 1 });
        SeedSubmittedRun(2026, 1);
        await _service.SetStatusAsync(loan.Id, LoanStatus.CANCELLED);

        Assert.True(await _service.DeleteAsync(loan.Id));
    }

    // ─── Any order of events ────────────────────────────────────────────

    // Whatever an admin does and in whatever order, what is still owed is the
    // amount lent less what payslips really deducted less cash. The deduction
    // is recorded here as each month is filed, not read back from the loan.
    [Fact]
    public async Task AnyOrderOfChanges_KeepsTheBalanceTrue()
    {
        for (var seed = 0; seed < 150; seed++)
        {
            var random = new Random(seed);
            _db.PayrollRuns.RemoveRange(_db.PayrollRuns);
            _db.EmployeeLoans.RemoveRange(_db.EmployeeLoans);
            await _db.SaveChangesAsync();

            var principal = random.Next(3, 40) * 50m + random.Next(0, 3) * 0.01m;
            var id = (await _service.CreateAsync(Save(principal: principal, count: random.Next(1, 9)))).Id;
            var deducted = new SortedDictionary<int, decimal>();   // filed month → what it took
            var month = 1;
            var log = new List<string>();

            for (var step = 0; step < 25 && month <= 24; step++)
            {
                var loan = (await _service.GetAsync(id))!;
                var (year, monthOfYear) = (2026 + (month - 1) / 12, (month - 1) % 12 + 1);
                var action = random.Next(0, 11);
                log.Add($"{action}@{month}");

                try
                {
                    switch (action)
                    {
                        case 0 or 1 or 2:
                            var due = await RepaymentAsync(year, monthOfYear);
                            var line = await StatementAsync(year, monthOfYear);
                            SeedSubmittedRun(year, monthOfYear);
                            deducted[month++] = due;

                            // The statement saved with that payslip: what it
                            // took, and what is left at the month's end.
                            var monthEnd = new DateOnly(year, monthOfYear, 1).AddMonths(1).AddDays(-1);
                            var left = principal - deducted.Values.Sum()
                                - loan.OutsideRepayments.Where(r => r.PaidOn <= monthEnd).Sum(r => r.Amount);
                            Assert.True(
                                line is null
                                    ? due == 0m && (left == 0m || loan.Status == LoanStatus.CANCELLED)
                                    : line.PaidThisMonth == due && line.Balance == left
                                        && line.Stopped == (left > 0m && loan.Status == LoanStatus.CANCELLED)
                                        && (line.PaymentsLeft > 0 || line.NotPlanned > 0m || line.Stopped) == (left > 0m)
                                        && line.NotPlanned <= left,
                                $"seed {seed} [{string.Join(' ', log)}]: statement {line}, took {due}, left {left}");
                            break;
                        case 3:   // not on payroll this month
                            month++;
                            break;
                        case 4 when deducted.Count > 0:   // the last filed month is reverted
                            var last = deducted.Keys.Last();
                            _db.PayrollRuns.Remove(await _db.PayrollRuns.SingleAsync(
                                r => r.PeriodYear == 2026 + (last - 1) / 12 && r.PeriodMonth == (last - 1) % 12 + 1));
                            await _db.SaveChangesAsync();
                            deducted.Remove(last);
                            month = last;
                            break;
                        case 5:
                            await _service.AddRepaymentAsync(
                                id, Cash(random.Next(1, 8) * 25m, $"2026-{random.Next(1, 13):00}-10"));
                            break;
                        case 6 when loan.OutsideRepayments.Count > 0:
                            await _service.RemoveRepaymentAsync(
                                id, loan.OutsideRepayments[random.Next(loan.OutsideRepayments.Count)].Id);
                            break;
                        case 7:
                            await _service.PauseAsync(id, new PauseLoanDto { FromYear = year, FromMonth = monthOfYear });
                            break;
                        case 8:
                            await _service.ResumeAsync(id, new ResumeLoanDto { Year = year, Month = monthOfYear });
                            break;
                        case 9:
                            await _service.SetStatusAsync(
                                id, loan.Status == LoanStatus.CANCELLED ? LoanStatus.ACTIVE : LoanStatus.CANCELLED);
                            break;
                        case 10 when random.Next(2) == 0:
                            await _service.SkipMonthsAsync(id, new SkipLoanMonthsDto { FromYear = year, FromMonth = monthOfYear, Months = 1 });
                            break;
                        case 10:
                            await _service.ReplanAsync(id, new ReplanLoanDto { InstallmentCount = random.Next(1, 6) });
                            break;
                    }
                }
                catch (PayrollLoanException)
                {
                    // Refused with a reason; nothing may have changed.
                }

                loan = (await _service.GetAsync(id))!;
                var owed = principal - deducted.Values.Sum() - loan.RepaidOutsideAmount;
                Assert.True(owed == loan.RemainingAmount && owed == loan.RemainingToPlan,
                    $"seed {seed} [{string.Join(' ', log)}]: owed {owed}, shown {loan.RemainingAmount}, "
                    + $"to plan {loan.RemainingToPlan}, {loan.Status}, plan {string.Join('/', Amounts(loan))}, "
                    + $"deducted {string.Join('/', deducted)}");

                // What the borrower sees adds up to the same balance, with the
                // latest month still to come until its payslip is released.
                foreach (var hidden in new[] { 0, Math.Min(1, deducted.Count) })
                {
                    var seen = deducted.SkipLast(hidden).ToList();
                    var mine = (await _service.GetForBorrowerAsync("emp-1",
                        [.. seen.Select(d => new PayrollLoans.Period(2026 + (d.Key - 1) / 12, (d.Key - 1) % 12 + 1))]))
                        .SingleOrDefault();
                    var myPaid = seen.Sum(d => d.Value);
                    if (mine is null)
                    {
                        Assert.True(loan.Status == LoanStatus.CANCELLED && myPaid == 0m && loan.RepaidOutsideAmount == 0m);
                        continue;
                    }

                    var toCome = mine.Months
                        .Where(m => m.State is MyLoanMonthState.UPCOMING or MyLoanMonthState.ON_HOLD).Sum(m => m.Amount);
                    Assert.True(
                        mine.PaidAmount == myPaid
                        && mine.RemainingAmount == principal - myPaid - loan.RepaidOutsideAmount
                        && (loan.Status == LoanStatus.CANCELLED || toCome + mine.NotPlannedAmount == mine.RemainingAmount),
                        $"seed {seed} [{string.Join(' ', log)}] hidden {hidden}: paid {mine.PaidAmount}/{myPaid}, "
                        + $"left {mine.RemainingAmount}, to come {toCome}");

                    // A payment they are told is coming is one payroll takes.
                    if (hidden > 0 || mine.State != MyLoanState.ACTIVE) continue;
                    var entity = await _db.EmployeeLoans.SingleAsync();
                    foreach (var coming in mine.Months.Select((m, i) => (Month: m, Index: i))
                        .Where(x => x.Month.State == MyLoanMonthState.UPCOMING))
                    {
                        var at = PayrollLoans.PeriodAtIndex(entity.StartYear, entity.StartMonth, coming.Index);
                        Assert.Equal(PayrollLoans.InstallmentForPeriod(entity, at.Year, at.Month), coming.Month.Amount);
                    }
                }
            }
        }
    }

    private async Task<LoanStatementLine?> StatementAsync(int year, int month) =>
        (await _service.GetStatementsForPeriodAsync(year, month)).GetValueOrDefault("emp-1")?.SingleOrDefault();

    // ─── What the borrower sees ─────────────────────────────────────────

    [Fact]
    public async Task AStatement_KeepsTheMonthsOwnBalance()
    {
        var id = (await _service.CreateAsync(Save(principal: 1000m, count: 10))).Id;
        SeedSubmittedRun(2026, 1);
        // Repaid in February: not part of January, but part of February.
        await _service.AddRepaymentAsync(id, Cash(250m, "2026-02-10"));

        var january = (await StatementAsync(2026, 1))!;
        var february = (await StatementAsync(2026, 2))!;

        Assert.Equal((100m, 0m, 900m, 9), (january.PaidThisMonth, january.RepaidOutside, january.Balance, january.PaymentsLeft));
        Assert.Equal((100m, 250m, 550m, 6), (february.PaidThisMonth, february.RepaidOutside, february.Balance, february.PaymentsLeft));
    }

    // An advance handed over in December and taken from January's pay is on
    // December's statement in full, and not on November's.
    [Fact]
    public async Task AStatement_StartsWhenTheMoneyWasPaidOut()
    {
        var dto = Save(principal: 500m, count: 1, startYear: 2027, startMonth: 1);
        dto.Type = EmployeeLoanType.ADVANCE;
        dto.PaidOutOn = new DateOnly(2026, 12, 10);
        await _service.CreateAsync(dto);

        Assert.Null(await StatementAsync(2026, 11));
        var december = (await StatementAsync(2026, 12))!;
        Assert.Equal((EmployeeLoanType.ADVANCE, 0m, 500m, 1),
            (december.Type, december.PaidThisMonth, december.Balance, december.PaymentsLeft));

        // Its last month is shown at zero, then it is gone.
        var last = (await StatementAsync(2027, 1))!;
        Assert.Equal((500m, 0m, 0), (last.PaidThisMonth, last.Balance, last.PaymentsLeft));
        SeedSubmittedRun(2027, 1);
        Assert.Null(await StatementAsync(2027, 2));
    }

    [Fact]
    public async Task ThePausedMonth_SaysPaused_AndTheBorrowerHasNoNextPayment()
    {
        var id = (await _service.CreateAsync(Save(principal: 300m, count: 3))).Id;
        SeedSubmittedRun(2026, 1);
        await _service.PauseAsync(id, new PauseLoanDto { FromYear = 2026, FromMonth = 2 });

        var line = (await StatementAsync(2026, 2))!;
        Assert.Equal((0m, 200m, 2, true), (line.PaidThisMonth, line.Balance, line.PaymentsLeft, line.Paused));

        var mine = Assert.Single(await _service.GetForBorrowerAsync("emp-1", [new(2026, 1)]));
        Assert.Equal((MyLoanState.PAUSED, 200m, 2), (mine.State, mine.RemainingAmount, mine.PaymentsLeft));
        Assert.Null(mine.NextAmount);
    }

    // Not on payroll in February, so its payment was never taken. Payroll
    // doesn't take it later by itself, so nobody is told that it will.
    [Fact]
    public async Task AMissedMonthsMoney_IsNotPlanned_UntilAnAdminReplans()
    {
        var id = (await _service.CreateAsync(Save(principal: 300m, count: 3))).Id;
        SeedSubmittedRun(2026, 1);
        SeedSubmittedRun(2026, 3);

        var mine = Assert.Single(await _service.GetForBorrowerAsync("emp-1", [new(2026, 1), new(2026, 3)]));
        Assert.Equal((100m, 0, 100m), (mine.RemainingAmount, mine.PaymentsLeft, mine.NotPlannedAmount));
        Assert.Null(mine.NextPeriodLabel);
        Assert.Empty(await _service.GetRepaymentsForPeriodAsync(2026, 4));
        Assert.Equal((0, 100m), ((await StatementAsync(2026, 4))!.PaymentsLeft, (await StatementAsync(2026, 4))!.NotPlanned));

        await _service.ReplanAsync(id, new ReplanLoanDto { InstallmentCount = 1 });

        mine = Assert.Single(await _service.GetForBorrowerAsync("emp-1", [new(2026, 1), new(2026, 3)]));
        Assert.Equal(("Apr 2026", 1, 0m), (mine.NextPeriodLabel, mine.PaymentsLeft, mine.NotPlannedAmount));
    }

    // Approved but not released: their own screen must not say it was paid.
    [Fact]
    public async Task AMonthNotReleasedYet_StillReadsAsComingUp()
    {
        await _service.CreateAsync(Save(principal: 300m, count: 3));
        SeedSubmittedRun(2026, 1);
        SeedSubmittedRun(2026, 2);

        var mine = Assert.Single(await _service.GetForBorrowerAsync("emp-1", [new(2026, 1)]));

        Assert.Equal((100m, 200m, "Feb 2026"), (mine.PaidAmount, mine.RemainingAmount, mine.NextPeriodLabel));
    }

    [Fact]
    public async Task ACancelledLoan_IsStoppedForTheBorrower_AndHiddenIfNothingWasTaken()
    {
        var id = (await _service.CreateAsync(Save(principal: 300m, count: 3))).Id;
        SeedSubmittedRun(2026, 1);
        await _service.SetStatusAsync(id, LoanStatus.CANCELLED);
        var mistake = (await _service.CreateAsync(Save(principal: 999m, count: 3, startMonth: 5))).Id;
        await _service.SetStatusAsync(mistake, LoanStatus.CANCELLED);

        var mine = Assert.Single(await _service.GetForBorrowerAsync("emp-1", [new(2026, 1)]));

        Assert.Equal((MyLoanState.STOPPED, 0), (mine.State, mine.PaymentsLeft));
        Assert.Single(mine.Months);
    }

    // Neither may a month turning to "skipped": it only does once a later
    // month is filed.
    [Fact]
    public async Task ASkippedMonth_ShowsOnlyOnceALaterPayslipIsReleased()
    {
        await _service.CreateAsync(Save(principal: 300m, count: 3));
        SeedSubmittedRun(2026, 1);
        var before = Assert.Single(await _service.GetForBorrowerAsync("emp-1", [new(2026, 1)]));
        SeedSubmittedRun(2026, 3);   // not on payroll in February

        var hidden = Assert.Single(await _service.GetForBorrowerAsync("emp-1", [new(2026, 1)]));
        Assert.Equal(before.Months.Select(m => m.State), hidden.Months.Select(m => m.State));
        Assert.Equal((2, 0m), (hidden.PaymentsLeft, hidden.NotPlannedAmount));

        var released = Assert.Single(await _service.GetForBorrowerAsync("emp-1", [new(2026, 1), new(2026, 3)]));
        Assert.Equal(MyLoanMonthState.SKIPPED, released.Months[1].State);
        Assert.Equal(100m, released.NotPlannedAmount);
    }

    [Fact]
    public async Task APausedMonth_StaysOnHoldUntilItsPayslipIsReleased()
    {
        var id = (await _service.CreateAsync(Save(principal: 300m, count: 3))).Id;
        SeedSubmittedRun(2026, 1);
        await _service.PauseAsync(id, new PauseLoanDto { FromYear = 2026, FromMonth = 2 });
        var before = Assert.Single(await _service.GetForBorrowerAsync("emp-1", [new(2026, 1)]));
        SeedSubmittedRun(2026, 2);

        var after = Assert.Single(await _service.GetForBorrowerAsync("emp-1", [new(2026, 1)]));

        Assert.Equal(before.Months.Select(m => (m.PeriodLabel, m.State)), after.Months.Select(m => (m.PeriodLabel, m.State)));
    }

    // January is re-run after the loan was cancelled from February.
    [Fact]
    public async Task ACancelledLoansStatement_PromisesNoMorePayments()
    {
        var id = (await _service.CreateAsync(Save(principal: 300m, count: 3))).Id;
        SeedSubmittedRun(2026, 1);
        await _service.SetStatusAsync(id, LoanStatus.CANCELLED);

        var line = (await StatementAsync(2026, 1))!;

        Assert.Equal((100m, 200m, 0, 0m, true),
            (line.PaidThisMonth, line.Balance, line.PaymentsLeft, line.NotPlanned, line.Stopped));
    }

    // A plan may be a sen short of the loan. Nobody is told they owe it.
    [Fact]
    public async Task APlanOneSenShort_StillFinishes()
    {
        var dto = Save(principal: 100m, count: 3);
        dto.Schedule = [33.33m, 33.33m, 33.33m];
        await _service.CreateAsync(dto);

        SeedSubmittedRun(2026, 1);
        SeedSubmittedRun(2026, 2);
        var open = Assert.Single(await _service.GetForBorrowerAsync("emp-1", [new(2026, 1), new(2026, 2)]));
        Assert.Equal((MyLoanState.ACTIVE, 1, 0m), (open.State, open.PaymentsLeft, open.NotPlannedAmount));

        Assert.Equal((0m, 0), ((await StatementAsync(2026, 3))!.Balance, (await StatementAsync(2026, 3))!.PaymentsLeft));
        SeedSubmittedRun(2026, 3);
        Assert.Null(await StatementAsync(2026, 4));
        var done = Assert.Single(await _service.GetForBorrowerAsync("emp-1", [new(2026, 1), new(2026, 2), new(2026, 3)]));
        Assert.Equal((MyLoanState.FINISHED, 0m), (done.State, done.RemainingAmount));
    }

    // ─── Editing without changing the terms ─────────────────────────────

    [Fact]
    public async Task EditingOnlyTheNotes_KeepsThePlan()
    {
        var loan = await _service.CreateAsync(Save(principal: 1200m, count: 12));
        var paid = (await _service.AddRepaymentAsync(loan.Id, Cash(150m)))!;
        var dto = Save(principal: 1200m, count: paid.InstallmentCount);
        dto.Notes = "Car repair";

        var after = (await _service.UpdateAsync(loan.Id, dto))!;

        Assert.Equal("Car repair", after.Notes);
        Assert.Equal([100, 100, 100, 100, 100, 100, 100, 100, 100, 100, 50], Amounts(after));
    }

    // ─── Repaid outside payroll ─────────────────────────────────────────

    // A repayment typed by mistake and removed leaves no trace on the plan.
    [Theory]
    [InlineData(10000, 12, 1000)]   // last month carries sen of rounding
    [InlineData(1000, 3, 100)]
    [InlineData(1000, 3, 1000)]
    public async Task RecordingAndRemovingCash_IsANoOp(int principal, int count, int cash)
    {
        var loan = await _service.CreateAsync(Save(principal: principal, count: count));
        var paid = (await _service.AddRepaymentAsync(loan.Id, Cash(cash)))!;
        var back = (await _service.RemoveRepaymentAsync(loan.Id, paid.OutsideRepayments.Single().Id))!;

        Assert.Equal(Amounts(loan), Amounts(back));
    }

    [Fact]
    public async Task RemovingCash_BringsBackASkippedMonthAndAPause()
    {
        var loan = await _service.CreateAsync(Save(principal: 400m, count: 4));
        await _service.SkipMonthsAsync(loan.Id, new SkipLoanMonthsDto { FromYear = 2026, FromMonth = 3, Months = 1 });
        SeedSubmittedRun(2026, 1);
        await _service.PauseAsync(loan.Id, new PauseLoanDto { FromYear = 2026, FromMonth = 5 });

        var paid = (await _service.AddRepaymentAsync(loan.Id, Cash(300m)))!;
        Assert.True(paid.FullyRepaid);
        var back = (await _service.RemoveRepaymentAsync(loan.Id, paid.OutsideRepayments.Single().Id))!;

        Assert.Equal([100, 100, 0, 100, 100], Amounts(back));
        Assert.Equal(LoanStatus.PAUSED, back.Status);
        Assert.Equal(5, back.PausedFromMonth);
    }

    // The plan was changed in between, so the money goes on the end of it —
    // with the sen on the last month, not a month of their own.
    [Fact]
    public async Task RemovingCashAfterAReplan_AddsToTheNewPlan()
    {
        var loan = await _service.CreateAsync(Save(principal: 1000m, count: 3));
        var paid = (await _service.AddRepaymentAsync(loan.Id, Cash(100m)))!;
        await _service.ReplanAsync(loan.Id, new ReplanLoanDto { InstallmentCount = 9 });   // 9 × 100
        var back = (await _service.RemoveRepaymentAsync(loan.Id, paid.OutsideRepayments.Single().Id))!;

        Assert.Equal(10, back.Schedule.Count);
        Assert.Equal(1000m, back.Schedule.Sum(i => i.Amount));
    }

    private static SaveLoanRepaymentDto Cash(decimal amount, string paidOn = "2026-02-10") =>
        new() { Amount = amount, PaidOn = DateOnly.Parse(paidOn), Notes = "Cash" };

    private static decimal[] Amounts(EmployeeLoanDto loan) => [.. loan.Schedule.Select(i => i.Amount)];

    [Fact]
    public async Task ACashRepayment_ShortensThePlanFromItsEnd()
    {
        var loan = await _service.CreateAsync(Save(principal: 1200m, count: 12));
        SeedSubmittedRun(2026, 1);

        var after = (await _service.AddRepaymentAsync(loan.Id, Cash(250m)))!;

        Assert.Equal([100, 100, 100, 100, 100, 100, 100, 100, 100, 50], Amounts(after));
        Assert.Equal(100m, after.PaidAmount);
        Assert.Equal(250m, after.RepaidOutsideAmount);
        Assert.Equal(850m, after.RemainingAmount);
        Assert.Equal(850m, after.RemainingToPlan);
        Assert.Equal(100m, after.InstallmentAmount);
        Assert.Equal(100m, await RepaymentAsync(2026, 2));
        Assert.Equal(0m, await RepaymentAsync(2026, 11));
    }

    [Fact]
    public async Task RemovingACashRepayment_PutsThePlanBack()
    {
        var loan = await _service.CreateAsync(Save(principal: 1000m, mode: LoanRepaymentMode.CUSTOM, count: null, amount: 300m));
        Assert.Equal([300, 300, 300, 100], Amounts(loan));

        var paid = (await _service.AddRepaymentAsync(loan.Id, Cash(450m)))!;
        Assert.Equal([300, 250], Amounts(paid));

        var back = (await _service.RemoveRepaymentAsync(loan.Id, paid.OutsideRepayments.Single().Id))!;
        Assert.Equal([300, 300, 300, 100], Amounts(back));
        Assert.Empty(back.OutsideRepayments);
        Assert.Equal(1000m, back.RemainingAmount);
    }

    [Fact]
    public async Task PayingOffTheRest_StopsTheDeductions_AndCanBeUndone()
    {
        var loan = await _service.CreateAsync(Save(principal: 300m, count: 3));
        SeedSubmittedRun(2026, 1);

        var settled = (await _service.AddRepaymentAsync(loan.Id, Cash(200m)))!;
        Assert.True(settled.FullyRepaid);
        Assert.Equal(0m, settled.RemainingAmount);
        Assert.Equal(0m, await RepaymentAsync(2026, 2));

        // February is filed with nothing taken, then the entry turns out wrong.
        SeedSubmittedRun(2026, 2);
        var back = (await _service.RemoveRepaymentAsync(loan.Id, settled.OutsideRepayments.Single().Id))!;
        Assert.Equal([100, 0, 100, 100], Amounts(back));
        Assert.Equal(200m, back.RemainingAmount);
        Assert.False(back.FullyRepaid);
    }

    [Fact]
    public async Task ALoanPaidOffBeforeItStarted_HasAnEmptyPlan()
    {
        var loan = await _service.CreateAsync(Save(principal: 300m, count: 3));

        var settled = (await _service.AddRepaymentAsync(loan.Id, Cash(300m)))!;

        Assert.Empty(settled.Schedule);
        Assert.True(settled.FullyRepaid);
        Assert.Equal(0m, await RepaymentAsync(2026, 1));
    }

    // A month awaiting approval is already collecting its share; taking the
    // same money in cash would collect it twice.
    [Fact]
    public async Task ACashRepayment_CannotCoverAMonthAwaitingApproval()
    {
        var loan = await _service.CreateAsync(Save(principal: 300m, count: 3));
        SeedRun(2026, 1, PayrollRunStatus.PENDING_APPROVAL);

        var ex = await Assert.ThrowsAsync<PayrollLoanException>(
            () => _service.AddRepaymentAsync(loan.Id, Cash(200.01m)));

        Assert.Contains("RM 200.00", ex.Message);
        Assert.Empty((await _service.GetAsync(loan.Id))!.OutsideRepayments);
    }

    [Fact]
    public async Task ARepaymentDate_CannotBeInTheFutureOrBeforeThePayout()
    {
        var dto = Save();
        dto.PaidOutOn = new DateOnly(2026, 1, 15);
        var loan = await _service.CreateAsync(dto);

        await Assert.ThrowsAsync<PayrollLoanException>(() => _service.AddRepaymentAsync(loan.Id, Cash(50m, "2026-01-14")));
        await Assert.ThrowsAsync<PayrollLoanException>(() => _service.AddRepaymentAsync(loan.Id, Cash(50m, "2099-01-01")));
        Assert.NotNull(await _service.AddRepaymentAsync(loan.Id, Cash(50m, "2026-01-15")));
    }

    // The months a pause covered took nothing. Cash on a paused loan must not
    // make them look collected.
    [Fact]
    public async Task ACashRepayment_OnAPausedLoan_KeepsThePausedMonthsOwed()
    {
        var loan = await _service.CreateAsync(Save(principal: 400m, count: 4));
        SeedSubmittedRun(2026, 1);
        await _service.PauseAsync(loan.Id, new PauseLoanDto { FromYear = 2026, FromMonth = 2 });
        SeedSubmittedRun(2026, 2);

        var paid = (await _service.AddRepaymentAsync(loan.Id, Cash(100m)))!;
        Assert.Equal(200m, paid.RemainingAmount);
        Assert.Equal(200m, paid.RemainingToPlan);

        var resumed = (await _service.ResumeAsync(loan.Id, new ResumeLoanDto { Year = 2026, Month = 3 }))!;
        Assert.Equal([100, 0, 100, 100], Amounts(resumed));
        Assert.Equal(200m, resumed.RemainingAmount);
    }

    [Fact]
    public async Task ReplanningAfterCash_SpreadsOnlyWhatIsLeft()
    {
        var loan = await _service.CreateAsync(Save(principal: 1200m, count: 12));
        SeedSubmittedRun(2026, 1);
        await _service.AddRepaymentAsync(loan.Id, Cash(300m));

        var after = (await _service.ReplanAsync(loan.Id, new ReplanLoanDto { InstallmentCount = 4 }))!;

        Assert.Equal([100, 200, 200, 200, 200], Amounts(after));
    }

    // Before any month is filed the whole record can still be edited.
    [Fact]
    public async Task EditingTheTermsAfterCash_PlansOnlyWhatIsLeft()
    {
        var loan = await _service.CreateAsync(Save(principal: 1200m, count: 12));
        await _service.AddRepaymentAsync(loan.Id, Cash(200m));

        var after = (await _service.UpdateAsync(loan.Id, Save(principal: 1200m, count: 10)))!;

        Assert.Equal(1000m, after.Schedule.Sum(i => i.Amount));
        Assert.Equal(1000m, after.RemainingAmount);
        await Assert.ThrowsAsync<PayrollLoanException>(() => _service.UpdateAsync(loan.Id, Save(principal: 200m, count: 1)));
    }

    [Fact]
    public async Task ALoanWithCashRepayments_CannotBeDeleted()
    {
        var loan = await _service.CreateAsync(Save());
        await _service.AddRepaymentAsync(loan.Id, Cash(50m));

        await Assert.ThrowsAsync<PayrollLoanException>(() => _service.DeleteAsync(loan.Id));
    }

    [Fact]
    public async Task AnotherOrg_CannotSeeOrTouchOurRepayments()
    {
        var loan = await _service.CreateAsync(Save());
        var paid = (await _service.AddRepaymentAsync(loan.Id, Cash(50m)))!;

        _currentUser.OrganizationId = "org-2";
        Assert.Empty(await _db.EmployeeLoanRepayments.ToListAsync());
        Assert.Null(await _service.AddRepaymentAsync(loan.Id, Cash(50m)));
        Assert.Null(await _service.RemoveRepaymentAsync(loan.Id, paid.OutsideRepayments.Single().Id));

        _currentUser.OrganizationId = "org-1";
        Assert.Equal("org-1", (await _db.EmployeeLoanRepayments.SingleAsync()).OrganizationId);
    }
}
