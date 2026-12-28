using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.Policies.Entities;

namespace AltomateHR.Api.Tests.Payroll;

// The orchestrator. These cover the routing decisions it owns — which wage each
// agency sees, and which statute supplies which divisor — rather than the
// statutory arithmetic, which has its own suites next door.
public class PayslipCalculatorTests
{
    // A full-month, mid-salary Malaysian on the 26-day basis. Deliberately plain:
    // each test perturbs exactly one thing.
    private static PayslipCalculator.Input Make(
        int year = 2026,
        int month = 1,
        SalaryType salaryType = SalaryType.MONTHLY,
        decimal? monthlySalary = 5000m,
        decimal? hourlyRate = null,
        DateTime? joinDate = null,
        DateTime? leaveDate = null,
        string? nationality = "Malaysian",
        WorkingDaysRule rule = WorkingDaysRule.TWENTY_SIX,
        IReadOnlyList<FixedAllowance>? allowances = null,
        bool hrdfEnabled = false,
        decimal? hrdfRate = null,
        decimal otNormalHours = 0m,
        decimal? workedHours = null,
        decimal ytdTaxable = 0m,
        decimal ytdEpf = 0m,
        IReadOnlyDictionary<string, decimal>? ytdByCategory = null) => new()
        {
            PeriodYear = year,
            PeriodMonth = month,
            SalaryType = salaryType,
            MonthlySalary = monthlySalary,
            HourlyRate = hourlyRate,
            JoinDate = joinDate,
            LeaveDate = leaveDate,
            FixedAllowances = allowances ?? [],
            Nationality = nationality,
            DateOfBirth = new DateTime(1990, 6, 15),
            IsResident = true,
            EpfEmployeeRate = 11m,
            SocsoScheme = SocsoScheme.EMPLOYMENT_INJURY_INVALIDITY,
            ContributeToEis = true,
            IncomeTaxNumber = "SG12345678",
            EpfNumber = "1234567",
            SocsoNumber = "900615012345",
            WorkingDaysRule = rule,
            HrdfEnabled = hrdfEnabled,
            HrdfRate = hrdfRate,
            OtNormalHours = otNormalHours,
            WorkedHours = workedHours,
            YtdTaxable = ytdTaxable,
            YtdEpf = ytdEpf,
            YtdAllowanceByCategory = ytdByCategory ?? new Dictionary<string, decimal>(),
        };

    private static FixedAllowance Allowance(
        string category, decimal amount, bool treatAsRecurring = false) => new()
        {
            Category = category,
            Name = null,
            Amount = amount,
            TreatAsRecurring = treatAsRecurring,
        };

    // ─── Proration: two divisors, two statutes ──────────────────────────

    [Fact]
    public void FullMonth_PaysTheWholeSalary()
    {
        var r = PayslipCalculator.Calculate(Make());

        Assert.Equal(5000m, r.BasicPay);
        Assert.Equal(5000m, r.ProratedPay);
        Assert.Equal(1m, r.ProratedFactor);
        // The fixture is on TWENTY_SIX, so the basis is the month's real
        // Mon-Sat count — 27 for Jan 2026, not 31 and not a flat 26. A full
        // month is still a full month: 27/27.
        Assert.Equal(27, r.ProratedDays);
        Assert.Equal(27, r.ProrationDaysInPeriod);
    }

    // s.18A opens "Notwithstanding section 60I" precisely so the ÷26 basis does
    // NOT govern an incomplete month. The org rule still sets the s.60I basis
    // that drives the hourly rate, so the two figures deliberately disagree.
    [Fact]
    public void Proration_FollowsTheOrgsRule_NotAlwaysCalendarDays()
    {
        // Jan 2026 has 31 calendar days and 27 Mon-Sat days. Joining on the
        // 2nd (a Friday) misses only the 1st, which is a Thursday — so 26 of
        // the 27 working days, not 30 of 31.
        var r = PayslipCalculator.Calculate(Make(
            rule: WorkingDaysRule.TWENTY_SIX,
            joinDate: new DateTime(2026, 1, 2)));

        // The hourly rate stays on the flat 26 (s.60I) — two divisors, two
        // statutes. If these ever collapse into one, an admin changing how
        // joiners are prorated would silently change everyone's overtime rate.
        Assert.Equal(26, r.TotalWorkingDays);

        Assert.Equal(26, r.ProratedDays);
        Assert.Equal(27, r.ProrationDaysInPeriod);
        Assert.Equal(Money.Round2(5000m * 26m / 27m), r.ProratedPay);
    }

    // A mid-month joiner: the monthly allowance shrinks with the days worked,
    // but a stated amount does not — their RM 1,000 bonus is RM 1,000, their
    // RM 300 TP1 claim is RM 300, and so is a RM 200 advance being recovered.
    // v1 had this (30 categories); v2 used to prorate all of them.
    [Fact]
    public void Proration_ShrinksMonthlyAllowances_ButNotStatedAmounts()
    {
        var r = PayslipCalculator.Calculate(Make(
            rule: WorkingDaysRule.CALENDAR,
            joinDate: new DateTime(2026, 1, 17),
            allowances:
            [
                Allowance("allowance_parking", 310m),
                Allowance("wages_bonus_non_annual", 1000m),
                Allowance("deduct_tp1_life_insurance", 300m),
                Allowance("deduct_advance", 200m),
                Allowance("deduct_zakat", 50m),
            ]));

        decimal Line(string category) => r.LineItems.Single(l => l.Category == category).Amount;

        Assert.True(r.ProratedFactor < 1m);
        Assert.Equal(Money.Round2(310m * r.ProratedFactor), Line("allowance_parking"));
        Assert.Equal(1000m, Line("wages_bonus_non_annual"));
        Assert.Equal(300m, Line("deduct_tp1_life_insurance"));
        Assert.Equal(200m, Line("deduct_advance"));
        Assert.Equal(50m, Line("deduct_zakat"));
    }

    // The ABPay case, with the real July 2026 figures. The timesheet already
    // cut a 22 July joiner to 10 of 31 days (RM 1,800 → 580.65, RM 500 travel →
    // 161.29). Prorating again cut them to 9 of 27 Mon-Sat days — 193.55 and
    // 53.76 — which is the double proration a final-figures run must not do.
    [Fact]
    public void SkipProration_PaysAJoinersFiguresExactlyAsSent()
    {
        var input = Make(
            year: 2026, month: 7,
            monthlySalary: 580.65m,
            joinDate: new DateTime(2026, 7, 22),
            allowances: [Allowance("allowance_travel_official", 161.29m)]);

        decimal Travel(PayslipCalculator.Result r) =>
            r.LineItems.Single(l => l.Category == "allowance_travel_official").Amount;

        var prorated = PayslipCalculator.Calculate(input);
        Assert.Equal(193.55m, prorated.ProratedPay);
        Assert.Equal(53.76m, Travel(prorated));

        var final = PayslipCalculator.Calculate(input with { SkipProration = true });
        Assert.Equal(580.65m, final.ProratedPay);
        Assert.Equal(161.29m, Travel(final));
        Assert.Equal(741.94m, final.GrossPay);

        // Recorded as a whole period, so the payslip says nothing was cut.
        Assert.Equal(1m, final.ProratedFactor);
        Assert.Equal(27, final.ProratedDays);
        Assert.Equal(27, final.ProrationDaysInPeriod);
    }

    // The flag only stops the SECOND cut. Someone who worked the whole month
    // is paid the same either way.
    [Fact]
    public void SkipProration_ChangesNothingForAFullMonth()
    {
        var input = Make(allowances: [Allowance("allowance_travel_official", 500m)]);

        var normal = PayslipCalculator.Calculate(input);
        var final = PayslipCalculator.Calculate(input with { SkipProration = true });

        Assert.Equal(normal.GrossPay, final.GrossPay);
        Assert.Equal(normal.NetPay, final.NetPay);
    }

    // Every category v1 leaves unprorated is unprorated here too — and so is
    // every TP1 item and rebate added since, being stated amounts as well.
    [Fact]
    public void TheUnproratedCategories_MatchV1()
    {
        string[] v1 =
        [
            "wages_bonus_annual", "wages_bonus_non_annual", "wages_commission", "wages_incentive",
            "wages_arrears", "wages_overtime", "wages_service_charge", "wages_leave_pay",
            // Not v1: the same back pay owed for an earlier year (Form EA B2).
            "wages_arrears_prior_year",
            "wages_gratuity", "wages_compensation_loss_employment", "wages_ex_gratia",
            "wages_tax_borne_by_employer", "wages_director_fee", "wages_expense_claim",
            "deduct_unpaid_leave", "deduct_advance", "deduct_miscellaneous", "deduct_loan_repayment",
            "deduct_cp38", "deduct_additional_pcb", "deduct_zakat", "deduct_zakat_tp1", "deduct_tp1",
            "deduct_tp1_life_insurance", "deduct_tp1_medical_insurance", "deduct_tp1_prs",
            "deduct_tp1_serious_disease_medical", "deduct_tp1_lifestyle",
            "deduct_tp1_sports_equipment", "deduct_tp1_other",
            // Not v1: last year's employer-paid PCB, a stated yearly total.
            "bik_tax_borne_by_employer",
            // Not v1: an advance paid outside payroll, repaid like a loan.
            "deduct_advance_repayment",
        ];

        var unprorated = PayrollAdjustmentCategories.All.Values.Where(c => c.SkipProration).Select(c => c.Code).ToHashSet();

        Assert.Subset(unprorated, v1.ToHashSet());
        Assert.All(
            PayrollAdjustmentCategories.All.Values.Where(c => c.FeedsLp1Relief || c.OffsetsPcb),
            c => Assert.Contains(c.Code, unprorated));
        // Nothing else: allowances are the monthly figures proration is for.
        Assert.All(
            unprorated.Except(v1),
            code => Assert.True(PayrollAdjustmentCategories.Find(code)!.FeedsLp1Relief
                                || PayrollAdjustmentCategories.Find(code)!.OffsetsPcb));
    }

    // ─── TP1 limits (LHDN MTD Spec 2026, Borang TP1 C1–C17) ─────────────

    private static PayslipCalculator.Result WithTp1(
        decimal salary = 9000m, bool? spouseWorking = null, bool contributeToEpf = true,
        params (string Category, decimal Amount)[] claims) =>
        PayslipCalculator.Calculate(Make(
            monthlySalary: salary,
            allowances: [.. claims.Select(c => Allowance(c.Category, c.Amount))]) with
        {
            SpouseWorking = spouseWorking,
            ContributeToEpf = contributeToEpf,
        });

    private static decimal Granted(PayslipCalculator.Result r, string category)
    {
        var line = r.LineItems.Single(l => l.Category == category);
        return line.PcbTaxableAmount ?? line.Amount;
    }

    // C4: each sub-item has its own RM 1,000, and all of C4 shares RM 10,000.
    [Fact]
    public void Tp1_MedicalSubItems_HaveTheirOwnLimitsInsideTheGroupLimit()
    {
        var r = WithTp1(claims:
        [
            ("deduct_tp1_vaccination", 1500m),               // → 1,000 (own cap)
            ("deduct_tp1_dental", 800m),                     // → 800
            ("deduct_tp1_serious_disease_medical", 9000m),   // → 8,200 (group left)
        ]);

        Assert.Equal(1000m, Granted(r, "deduct_tp1_vaccination"));
        Assert.Equal(800m, Granted(r, "deduct_tp1_dental"));
        Assert.Equal(8200m, Granted(r, "deduct_tp1_serious_disease_medical"));
    }

    // C3 and C4: a) and b) have a row each, sharing the limit with the amounts
    // recorded before they did.
    [Fact]
    public void Tp1_SplitItems_ShareTheLimitWithTheOldCombinedOnes()
    {
        var r = WithTp1(claims:
        [
            ("deduct_tp1_education_fees", 4000m),
            ("deduct_tp1_education_postgrad", 2000m),
            ("deduct_tp1_education_undergrad", 5000m),        // → 1,000 (group left)
            ("deduct_tp1_serious_disease_medical", 3000m),
            ("deduct_tp1_serious_disease", 5000m),
            ("deduct_tp1_fertility", 6000m),                  // → 2,000 (group left)
        ]);

        Assert.Equal(1000m, Granted(r, "deduct_tp1_education_undergrad"));
        Assert.Equal(2000m, Granted(r, "deduct_tp1_fertility"));
    }

    // Arrears are treated alike whichever year they are for; only Form EA differs.
    [Fact]
    public void ArrearsForAnEarlierYear_AreCalculatedLikeAnyArrears()
    {
        var thisYear = PayslipCalculator.Calculate(Make(monthlySalary: 6000m, allowances: [Allowance("wages_arrears", 900m)]));
        var earlier = PayslipCalculator.Calculate(Make(monthlySalary: 6000m, allowances: [Allowance("wages_arrears_prior_year", 900m)]));

        Assert.Equal(thisYear.NetPay, earlier.NetPay);
        Assert.Equal(thisYear.Pcb, earlier.Pcb);
        Assert.Equal(thisYear.EpfEmployee, earlier.EpfEmployee);
    }

    // C16: one first home — RM 7,000 up to RM 500k, RM 5,000 above, never both.
    [Fact]
    public void Tp1_HousingLoanInterest_IsOneRm7000Limit()
    {
        var r = WithTp1(claims:
        [
            ("deduct_tp1_housing_loan_750k", 6000m),   // → 5,000 (own cap)
            ("deduct_tp1_housing_loan_500k", 4000m),   // → 2,000 (group left)
        ]);

        Assert.Equal(5000m, Granted(r, "deduct_tp1_housing_loan_750k"));
        Assert.Equal(2000m, Granted(r, "deduct_tp1_housing_loan_500k"));
    }

    // C10: not allowed when the wife relief is claimed (spouse not working).
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 4000)]
    public void Tp1_Alimony_IsDroppedAlongsideTheWifeRelief(bool spouseWorking, decimal expected)
    {
        var r = WithTp1(spouseWorking: spouseWorking, claims: [("deduct_tp1_alimony", 5000m)]);

        Assert.Equal(expected, Granted(r, "deduct_tp1_alimony"));
    }

    // MTD Spec p.25 example v: compulsory EPF already fills the RM 4,000, so of
    // RM 1,000 voluntary EPF + RM 3,000 life insurance only the insurance counts.
    [Fact]
    public void Tp1_VoluntaryEpf_HasNoRoomWhenCompulsoryEpfFillsTheRelief()
    {
        var r = WithTp1(salary: 40000m, claims:
        [
            ("deduct_tp1_voluntary_epf", 1000m),
            ("deduct_tp1_life_insurance", 3000m),
        ]);

        Assert.Equal(3000m, Granted(r, "deduct_tp1_life_insurance"));
        Assert.Equal(0m, Granted(r, "deduct_tp1_voluntary_epf"));
    }

    // Example vi: no compulsory EPF (a director's fee) — RM 7,000 voluntary EPF
    // counts in full: RM 4,000 as EPF relief plus RM 3,000 in C11b.
    [Fact]
    public void Tp1_VoluntaryEpf_WithNoCompulsoryEpf_CountsUpToRm7000()
    {
        var r = WithTp1(salary: 40000m, contributeToEpf: false, claims:
        [
            ("deduct_tp1_voluntary_epf", 8000m),
        ]);

        Assert.Equal(7000m, Granted(r, "deduct_tp1_voluntary_epf"));
    }

    // MTD Spec p.25 example vi, reproduced to the published P: a monthly
    // director's fee of RM 40,000 with no compulsory EPF and RM 7,000
    // voluntary EPF on TP1, in January (n = 11).
    //   P = (40,000 − 0) + (40,000 × 11) − (9,000 + 7,000) = 464,000
    [Fact]
    public void Lhdn_ExampleVi_VoluntaryEpfWithNoCompulsoryEpf_MatchesThePublishedP()
    {
        var r = PayslipCalculator.Calculate(Make(
            month: 1,
            monthlySalary: 40000m,
            allowances: [Allowance("deduct_tp1_voluntary_epf", 7000m)]) with
        {
            ContributeToEpf = false,
            // The example has no SOCSO/EIS line; a director is outside both.
            SocsoScheme = null,
            ContributeToEis = false,
        });

        Assert.Equal(11, r.PcbCalculation.N);
        Assert.Equal(7000m, r.PcbCalculation.Lp1);
        Assert.Equal(464000m, r.PcbCalculation.P);
    }

    // The 2026 MTD test's Employee B, March: a one-off RM 100,000 director's
    // fee (additional remuneration — "director's fee (not paid monthly)",
    // spec p.11), no salary, RM 12,000 zakat through salary, four TP1 claims,
    // and four children: two in diploma-or-above study in Malaysia (RM 8,000
    // each) and two under 18 not claimed by this parent. The form prints
    // QC 16,000 as "Q 2,000 × C 8" — C is QC ÷ Q, not a head count.
    // Worked by hand from the spec:
    //   LP1 = 850 + 450 + 1,200 + 1,000 (voluntary EPF, example vi) = 3,500
    //   P   = 100,000 − (9,000 + 2 × 8,000 + 3,500)                   = 71,500
    //   CS  = (71,500 − 70,000) × 19% + 3,700                          = 3,985
    //   PCB = 3,985 − 12,000 zakat → 0.00
    // PayrollPanda's worksheet for the same month leaves the voluntary EPF
    // out (LP1 2,500 → P 72,500, CS 4,175) and also lands on PCB 0.00; the
    // second half of this test pins that that line is the only difference.
    [Fact]
    public void MtdTest_EmployeeB_March_MatchesTheSpecByHand()
    {
        PayslipCalculator.Result Run(bool withVoluntaryEpf) => PayslipCalculator.Calculate(Make(
            month: 3,
            monthlySalary: 0m,
            allowances:
            [
                Allowance("wages_director_fee", 100000m),
                Allowance("deduct_zakat", 12000m),
                Allowance("deduct_tp1_medical_exam", 850m),
                Allowance("deduct_tp1_vaccination", 450m),
                Allowance("deduct_tp1_lifestyle", 1200m),
                .. withVoluntaryEpf ? [Allowance("deduct_tp1_voluntary_epf", 1000m)] : Array.Empty<FixedAllowance>(),
            ]) with
        {
            Children =
            [
                new ChildRelief { CurrentlyStudying = ChildStudyingLevel.DIPLOMA_MALAYSIA, PcbDeduction = ChildPcbDeductionLevel.FULL },
                new ChildRelief { CurrentlyStudying = ChildStudyingLevel.DIPLOMA_MALAYSIA, PcbDeduction = ChildPcbDeductionLevel.FULL },
                new ChildRelief { CurrentlyStudying = ChildStudyingLevel.UNDER_18, PcbDeduction = ChildPcbDeductionLevel.NONE },
                new ChildRelief { CurrentlyStudying = ChildStudyingLevel.UNDER_18, PcbDeduction = ChildPcbDeductionLevel.NONE },
            ],
            SpouseWorking = true,
        });

        var ours = Run(withVoluntaryEpf: true);
        Assert.Equal(9, ours.PcbCalculation.N);
        Assert.Equal(16000m, ours.PcbCalculation.QC);
        Assert.Equal(3500m, ours.PcbCalculation.Lp1);
        Assert.Equal(3985m, ours.PcbCalculation.Ar!.Cs);
        Assert.Equal(0m, ours.Pcb);
        Assert.Equal(12000m, ours.Zakat);

        var withoutVoluntaryEpf = Run(withVoluntaryEpf: false);
        Assert.Equal(2500m, withoutVoluntaryEpf.PcbCalculation.Lp1);
        Assert.Equal(4175m, withoutVoluntaryEpf.PcbCalculation.Ar!.Cs);   // PayrollPanda's figure
        Assert.Equal(0m, withoutVoluntaryEpf.Pcb);
    }

    // Example iv: a modest salary leaves room under RM 4,000, so a small
    // voluntary top-up counts in full.
    [Fact]
    public void Tp1_VoluntaryEpf_SmallTopUpCountsInFull()
    {
        var r = WithTp1(salary: 2500m, claims: [("deduct_tp1_voluntary_epf", 200m)]);

        Assert.Equal(200m, Granted(r, "deduct_tp1_voluntary_epf"));
    }

    // The childcare ALLOWANCE exemption is RM 3,000 a year from 2026 (p.21).
    [Fact]
    public void ChildcareAllowance_IsExemptUpToRm3000()
    {
        Assert.Equal(3000m, PayrollAdjustmentCategories.Find("allowance_childcare")!.TaxExemptLimit);
    }

    [Fact]
    public void Proration_OnTheCalendarRule_StillUsesCalendarDays()
    {
        var r = PayslipCalculator.Calculate(Make(
            rule: WorkingDaysRule.CALENDAR,
            joinDate: new DateTime(2026, 1, 2)));

        Assert.Equal(30, r.ProratedDays);
        Assert.Equal(31, r.ProrationDaysInPeriod);
        Assert.Equal(Money.Round2(5000m * 30m / 31m), r.ProratedPay);
    }

    // The flat 26 is an average no month equals, and using it literally breaks
    // both ways: a joiner who missed one of Jul 2026's 27 working days would
    // score 26/26 and take home a full month.
    [Fact]
    public void Proration_CountsTheMonthsRealWorkingDays_NotAFlatTwentySix()
    {
        var r = PayslipCalculator.Calculate(Make(
            rule: WorkingDaysRule.TWENTY_SIX,
            year: 2026,
            month: 7,
            joinDate: new DateTime(2026, 7, 2)));

        Assert.Equal(27, r.ProrationDaysInPeriod);
        Assert.True(r.ProratedPay < 5000m, "a joiner who missed a day must not be paid in full");
    }

    // Regression: the money must use the EXACT ratio, and the stored factor is
    // only a snapshot. Rounding the factor first and then multiplying loses sen
    // — at 4 dp this employee is short 21 sen.
    [Fact]
    public void Proration_MultipliesByTheExactRatio_NotTheRoundedFactor()
    {
        // Pinned to CALENDAR so the 10/28 figures stay fixed: this guards the
        // exact-vs-rounded arithmetic, which is independent of which basis the
        // org uses, and a moving denominator would obscure that.
        var r = PayslipCalculator.Calculate(Make(
            year: 2026, month: 2,
            rule: WorkingDaysRule.CALENDAR,
            monthlySalary: 4999.99m,
            joinDate: new DateTime(2026, 2, 19)));

        Assert.Equal(10, r.ProratedDays);
        Assert.Equal(28, r.ProrationDaysInPeriod);

        // 4999.99 × 10/28 = 1785.7107… → 1785.71
        Assert.Equal(1785.71m, r.ProratedPay);

        // Whereas 4999.99 × round4(10/28) = 4999.99 × 0.3571 = 1785.50.
        Assert.NotEqual(1785.50m, r.ProratedPay);
    }

    // Hourly pay is already the exact quantity worked. Applying the join/leave
    // factor on top would dock the same days a second time.
    [Fact]
    public void HourlyStaff_ArePaidForHoursAndNotProratedAgain()
    {
        var r = PayslipCalculator.Calculate(Make(
            salaryType: SalaryType.HOURLY,
            monthlySalary: null,
            hourlyRate: 20m,
            workedHours: 80m,
            joinDate: new DateTime(2026, 1, 15)));

        Assert.Equal(1600m, r.BasicPay);
        Assert.Equal(1600m, r.ProratedPay);
    }

    // ─── Overtime ───────────────────────────────────────────────────────

    // The hourly rate is the s.60I ordinary rate — monthly ÷ (basis × daily
    // hours) — so the org's rule reaches OT through the basis, not proration.
    [Fact]
    public void Overtime_PaysOffTheOrdinaryRateFromTheWorkingDaysBasis()
    {
        var r = PayslipCalculator.Calculate(Make(otNormalHours: 10m));

        // 5000 ÷ (26 × 8) = 24.0384…, × 10 h × 1.5 = 360.58
        Assert.Equal(360.58m, r.OtPay);
    }

    // EPF Act 1991 s.2 excludes overtime from wages; SOCSO and EIS include it.
    // If OT were leaking into the EPF base, the contribution would move.
    [Fact]
    public void Overtime_StaysOutOfTheEpfWage()
    {
        var withoutOt = PayslipCalculator.Calculate(Make());
        var withOt = PayslipCalculator.Calculate(Make(otNormalHours: 20m));

        Assert.Equal(withoutOt.EpfEmployee, withOt.EpfEmployee);
        Assert.Equal(withoutOt.EpfEmployer, withOt.EpfEmployer);
    }

    // Overtime is not a fixed monthly amount, so LHDN taxes it through the
    // additional-remuneration formula rather than projecting it forward.
    [Fact]
    public void Overtime_IsTaxedAsAdditionalRemuneration()
    {
        var r = PayslipCalculator.Calculate(Make(otNormalHours: 40m));

        Assert.True(r.PcbAdditional > 0m);
    }

    // ─── Allowance routing ──────────────────────────────────────────────

    // Parking is exempt outright (LHDN PR 5/2019 §7.2.2) but is still wages, so
    // it raises the EPF contribution while leaving PCB untouched.
    [Fact]
    public void PcbExemptAllowance_RaisesEpfButNotPcb()
    {
        var plain = PayslipCalculator.Calculate(Make());
        var withParking = PayslipCalculator.Calculate(Make(
            allowances: [Allowance(PayrollAdjustmentCategories.AllowanceParking, 300m)]));

        Assert.Equal(plain.Pcb, withParking.Pcb);
        Assert.True(withParking.EpfEmployee > plain.EpfEmployee);
        Assert.Equal(300m, withParking.TotalAllowances);
        Assert.Equal(5300m, withParking.GrossPay);
    }

    // Official-duty travel is outside every contribution base, so only gross and
    // the PCB ceiling see it.
    [Fact]
    public void OfficialTravelAllowance_TouchesNoContributionBase()
    {
        var plain = PayslipCalculator.Calculate(Make());
        var withTravel = PayslipCalculator.Calculate(Make(
            allowances: [Allowance(PayrollAdjustmentCategories.AllowanceTravelOfficial, 400m)]));

        Assert.Equal(plain.EpfEmployee, withTravel.EpfEmployee);
        Assert.Equal(plain.SocsoEmployee, withTravel.SocsoEmployee);
        Assert.Equal(plain.EisEmployee, withTravel.EisEmployee);
        Assert.Equal(5400m, withTravel.GrossPay);
    }

    // A bonus is a one-off, so its tax lands in PCB(C) — the delta it adds to
    // annual chargeable income — and not in the recurring monthly projection.
    [Fact]
    public void AnnualBonus_RoutesToAdditionalRemuneration()
    {
        var r = PayslipCalculator.Calculate(Make(
            allowances: [Allowance(PayrollAdjustmentCategories.WagesBonusAnnual, 6000m)]));

        Assert.True(r.PcbAdditional > 0m);

        // The normal side must look like a bonus-free month.
        var plain = PayslipCalculator.Calculate(Make());
        Assert.Equal(plain.PcbNormal, r.PcbNormal);
    }

    // Ticking "treat as recurring" says the payment really is monthly, so it
    // belongs in the smoothed projection instead of the one-shot formula.
    [Fact]
    public void BonusTickedAsRecurring_RoutesToTheNormalPcbPath()
    {
        var r = PayslipCalculator.Calculate(Make(
            allowances:
            [
                Allowance(PayrollAdjustmentCategories.WagesBonusAnnual, 6000m,
                    treatAsRecurring: true),
            ]));

        Assert.Equal(0m, r.PcbAdditional);
        Assert.True(r.PcbNormal > 0m);
    }

    // Whatever the tax treatment, every wage paid in the month joins the wage
    // that picks the KWSP tier — EPF Act s.2 reads "wages" broadly. The flag has
    // never controlled EPF, and letting it do so forced admins to choose between
    // correct EPF and correct PCB on the same line.
    [Fact]
    public void Bonus_JoinsTheEpfWageWhicheverWayItIsTaxedForPcb()
    {
        var asAdditional = PayslipCalculator.Calculate(Make(
            allowances: [Allowance(PayrollAdjustmentCategories.WagesBonusAnnual, 2000m)]));

        var asRecurring = PayslipCalculator.Calculate(Make(
            allowances:
            [
                Allowance(PayrollAdjustmentCategories.WagesBonusAnnual, 2000m,
                    treatAsRecurring: true),
            ]));

        var plain = PayslipCalculator.Calculate(Make());

        Assert.True(asAdditional.EpfEmployee > plain.EpfEmployee);
        Assert.Equal(asRecurring.EpfEmployee, asAdditional.EpfEmployee);
    }

    // The 13%→12% employer cliff is decided by the REGULAR wage. A bonus must
    // not tip a sub-RM-5,000 employee onto the lower employer rate for one month.
    [Fact]
    public void Bonus_DoesNotPushTheEmployerAcrossTheKwspCliff()
    {
        var r = PayslipCalculator.Calculate(Make(
            monthlySalary: 4000m,
            allowances: [Allowance(PayrollAdjustmentCategories.WagesBonusAnnual, 3000m)]));

        // 13% of the combined 7,000, ceiled — not 12%.
        Assert.Equal(910m, r.EpfEmployer);
    }

    // An unrecognised category is skipped, not fatal. These rows arrive as
    // free-form JSON from an older system; one bad code must not take a month's
    // payroll down.
    [Fact]
    public void UnknownCategory_IsSkipped()
    {
        var r = PayslipCalculator.Calculate(Make(
            allowances: [Allowance("allowance_from_the_future", 500m)]));

        Assert.Empty(r.LineItems);
        Assert.Equal(0m, r.TotalAllowances);
        Assert.Equal(5000m, r.GrossPay);
    }

    // ─── Annual exemption ceilings ──────────────────────────────────────

    // Childcare is exempt to RM 2,400/year (PR 5/2019 §7.2.4), so a RM 500 month
    // on a fresh year contributes nothing to the PCB base.
    //
    // PCB does not come out IDENTICAL to a no-allowance month, and should not:
    // childcare is still EPF-able, so the extra contribution buys a little more
    // EPF relief and the withholding dips. What matters is that it never rises,
    // and that the same RM 500 in a taxable category does raise it.
    [Fact]
    public void AllowanceUnderItsCeiling_IsFullyPcbExempt()
    {
        var plain = PayslipCalculator.Calculate(Make());
        var withChildcare = PayslipCalculator.Calculate(Make(
            allowances: [Allowance(PayrollAdjustmentCategories.AllowanceChildcare, 500m)]));
        var withTaxable = PayslipCalculator.Calculate(Make(
            allowances: [Allowance(PayrollAdjustmentCategories.AllowanceStandard, 500m)]));

        Assert.True(withChildcare.Pcb <= plain.Pcb);
        Assert.True(withChildcare.Pcb < withTaxable.Pcb);

        var line = Assert.Single(withChildcare.LineItems);
        Assert.Equal(500m, line.Amount);
        Assert.Equal(0m, line.PcbTaxableAmount);   // clamped to nothing taxable
    }

    // Once the year's headroom is used up, only the overflow is taxable — and
    // the exempt part must be recorded so it cannot leak into next month's Y.
    [Fact]
    public void AllowanceOverItsCeiling_TaxesOnlyTheOverflow()
    {
        var r = PayslipCalculator.Calculate(Make(
            month: 6,
            allowances: [Allowance(PayrollAdjustmentCategories.AllowanceChildcare, 500m)],
            ytdByCategory: new Dictionary<string, decimal>
            {
                [PayrollAdjustmentCategories.AllowanceChildcare] = 2900m,
            }));

        // RM 100 of headroom left, so RM 400 of the 500 is taxable.
        var line = Assert.Single(r.LineItems);
        Assert.Equal(500m, line.Amount);
        Assert.Equal(400m, line.PcbTaxableAmount);
    }

    // Two rows in the same category within ONE run must not each claim the whole
    // remaining headroom.
    [Fact]
    public void TwoRowsInOneCategory_ShareTheSameHeadroom()
    {
        var r = PayslipCalculator.Calculate(Make(
            allowances:
            [
                Allowance(PayrollAdjustmentCategories.AllowanceChildcare, 2000m),
                Allowance(PayrollAdjustmentCategories.AllowanceChildcare, 1600m),
            ]));

        // Ceiling is 3,000: the first row is fully exempt, the second has only
        // RM 1,000 of headroom left, so RM 600 of it is taxable.
        Assert.Equal(0m, r.LineItems[0].PcbTaxableAmount);
        Assert.Equal(600m, r.LineItems[1].PcbTaxableAmount);
    }

    // No ceiling on the category means no clamp, and null is what tells the YTD
    // read to fall back to the full amount.
    [Fact]
    public void AllowanceWithNoCeiling_RecordsNoClamp()
    {
        var r = PayslipCalculator.Calculate(Make(
            allowances: [Allowance(PayrollAdjustmentCategories.AllowanceStandard, 500m)]));

        Assert.Null(Assert.Single(r.LineItems).PcbTaxableAmount);
    }

    // ─── Zakat ──────────────────────────────────────────────────────────

    // Zakat comes off the PCB ringgit for ringgit — the employee pays it OUT OF
    // the tax owed, not on top of it.
    [Fact]
    public void Zakat_OffsetsThePcbForTheMonth()
    {
        var plain = PayslipCalculator.Calculate(Make(monthlySalary: 9000m));
        var withZakat = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m,
            allowances: [Allowance(PayrollAdjustmentCategories.DeductZakat, 100m)]));

        Assert.True(plain.Pcb > 0m);
        Assert.Equal(Money.Round2(plain.Pcb - 100m), withZakat.Pcb);
        Assert.Equal(100m, withZakat.Zakat);
    }

    [Fact]
    public void Zakat_NeverPushesPcbBelowZero()
    {
        var r = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m,
            allowances: [Allowance(PayrollAdjustmentCategories.DeductZakat, 999_999m)]));

        Assert.Equal(0m, r.Pcb);
    }

    // Self-paid zakat declared on TP1 is cash-neutral: it lowers the withholding
    // but nothing leaves this payslip, because the employee already paid it.
    [Fact]
    public void SelfPaidZakat_LowersPcbWithoutTouchingTakeHome()
    {
        var plain = PayslipCalculator.Calculate(Make(monthlySalary: 9000m));
        var withTp1 = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m,
            allowances: [Allowance(PayrollAdjustmentCategories.DeductZakatTp1, 100m)]));

        Assert.Equal(Money.Round2(plain.Pcb - 100m), withTp1.Pcb);
        Assert.Equal(0m, withTp1.TotalDeductions);

        // Net rises by exactly the PCB no longer withheld.
        Assert.Equal(Money.Round2(plain.NetPay + 100m), withTp1.NetPay);
    }

    // ─── Unpaid leave ───────────────────────────────────────────────────

    // Lost earnings come off GROSS and are deliberately absent from the
    // deductions total — counting them in both halves docks the employee twice.
    [Fact]
    public void UnpaidLeave_ReducesGrossAndIsNotAlsoADeduction()
    {
        var r = PayslipCalculator.Calculate(Make(
            allowances: [Allowance(PayrollAdjustmentCategories.DeductUnpaidLeave, 192.31m)]));

        Assert.Equal(Money.Round2(5000m - 192.31m), r.GrossPay);
        Assert.Equal(0m, r.TotalDeductions);

        // The base-salary figure still shows the full salary; the absence is its
        // own line.
        Assert.Equal(5000m, r.ProratedPay);
    }

    // It is already stated at the full daily rate, so the join/leave factor must
    // not be applied to it a second time.
    [Fact]
    public void UnpaidLeave_IsNotProratedAgainForALateJoiner()
    {
        var r = PayslipCalculator.Calculate(Make(
            joinDate: new DateTime(2026, 1, 16),
            allowances: [Allowance(PayrollAdjustmentCategories.DeductUnpaidLeave, 192.31m)]));

        Assert.Equal(192.31m, Assert.Single(r.LineItems).Amount);
    }

    // It never became wages, so no agency should see it.
    [Fact]
    public void UnpaidLeave_ShrinksEveryWageBase()
    {
        var plain = PayslipCalculator.Calculate(Make());
        var withLeave = PayslipCalculator.Calculate(Make(
            allowances: [Allowance(PayrollAdjustmentCategories.DeductUnpaidLeave, 500m)]));

        Assert.True(withLeave.EpfEmployee < plain.EpfEmployee);
        Assert.True(withLeave.SocsoEmployee <= plain.SocsoEmployee);
        Assert.True(withLeave.Pcb < plain.Pcb);
    }

    // ─── Benefits in kind ───────────────────────────────────────────────

    // The employer pays the lease; the employee gets a taxable benefit but no
    // money. So it never reaches gross — yet the tax on it is real, and comes
    // out of the cash the employee does receive. Net therefore falls by exactly
    // the extra PCB, which is the whole reason a BIK needs its own subtotal.
    [Fact]
    public void BenefitInKind_IsTaxedButNeverPaid()
    {
        var plain = PayslipCalculator.Calculate(Make());
        var withCar = PayslipCalculator.Calculate(Make(
            allowances: [Allowance(PayrollAdjustmentCategories.BikCar, 700m)]));

        Assert.Equal(700m, withCar.TotalBenefitsInKind);
        Assert.Equal(0m, withCar.TotalAllowances);
        Assert.Equal(plain.GrossPay, withCar.GrossPay);

        // Taxable income, but outside every contribution base.
        Assert.True(withCar.Pcb > plain.Pcb);
        Assert.Equal(plain.EpfEmployee, withCar.EpfEmployee);
        Assert.Equal(plain.SocsoEmployee, withCar.SocsoEmployee);

        Assert.Equal(Money.Round2(plain.NetPay - (withCar.Pcb - plain.Pcb)), withCar.NetPay);
    }

    // ─── HRDF ───────────────────────────────────────────────────────────

    // PSMB Act 2001 s.2 defines the levy's "employee" as a Malaysian citizen, so
    // a foreign worker is outside it however the org is configured.
    [Fact]
    public void Hrdf_AppliesToCitizensOnly()
    {
        var citizen = PayslipCalculator.Calculate(Make(
            hrdfEnabled: true, hrdfRate: 1m));

        var foreigner = PayslipCalculator.Calculate(Make(
            nationality: "Indonesian", hrdfEnabled: true, hrdfRate: 1m));

        Assert.Equal(5000m, citizen.HrdfWage);
        Assert.Equal(50m, citizen.Hrdf);

        Assert.Equal(0m, foreigner.HrdfWage);
        Assert.Equal(0m, foreigner.Hrdf);
    }

    // The Act names travel allowance and bonus among the exclusions.
    [Fact]
    public void Hrdf_ExcludesTravelAndBonusFromTheLevyWage()
    {
        var r = PayslipCalculator.Calculate(Make(
            hrdfEnabled: true, hrdfRate: 1m,
            allowances:
            [
                Allowance(PayrollAdjustmentCategories.AllowanceTravelOfficial, 400m),
                Allowance(PayrollAdjustmentCategories.WagesBonusAnnual, 3000m),
                Allowance(PayrollAdjustmentCategories.AllowanceMeal, 200m),
            ]));

        // Only the meal allowance is of "a like nature" to fixed wages.
        Assert.Equal(5200m, r.HrdfWage);
        Assert.Equal(52m, r.Hrdf);
    }

    // An employer HRDF levy entered on the run is the final answer: it
    // replaces the formula — rate, citizenship and on/off alike — while the
    // HRDF wage stays the statutory one. Net pay never moves: it's employer cost.
    [Fact]
    public void Hrdf_AnEnteredLevyReplacesTheComputedOne()
    {
        var computed = PayslipCalculator.Calculate(Make(hrdfEnabled: true, hrdfRate: 1m));
        var entered = PayslipCalculator.Calculate(Make(hrdfEnabled: true, hrdfRate: 1m) with { HrdfOverride = 80m });
        var foreigner = PayslipCalculator.Calculate(
            Make(nationality: "Indonesian", hrdfEnabled: true, hrdfRate: 1m) with { HrdfOverride = 12.345m });
        var zero = PayslipCalculator.Calculate(Make(hrdfEnabled: true, hrdfRate: 1m) with { HrdfOverride = 0m });

        Assert.Equal(50m, computed.Hrdf);
        Assert.Equal(80m, entered.Hrdf);
        Assert.Equal(5000m, entered.HrdfWage);
        Assert.Equal(computed.NetPay, entered.NetPay);
        Assert.Equal(computed.TotalCostToEmployer + 30m, entered.TotalCostToEmployer);
        Assert.Equal(12.35m, foreigner.Hrdf);
        Assert.Equal(0m, foreigner.HrdfWage);
        Assert.Equal(0m, zero.Hrdf);
    }

    [Fact]
    public void Hrdf_IsZeroWhenTheLevyIsOff()
    {
        var r = PayslipCalculator.Calculate(Make(hrdfEnabled: false, hrdfRate: 1m));

        Assert.Equal(0m, r.Hrdf);
        Assert.Equal(0m, r.HrdfWage);
    }

    // ─── Aggregates ─────────────────────────────────────────────────────

    [Fact]
    public void NetPay_IsGrossLessEveryEmployeeSideAmount()
    {
        var r = PayslipCalculator.Calculate(Make(
            allowances: [Allowance(PayrollAdjustmentCategories.DeductLoanRepayment, 250m)]));

        Assert.Equal(
            Money.Round2(
                r.GrossPay - r.EpfEmployee - r.SocsoEmployee - r.EisEmployee
                - r.SkbbkEmployee - r.TotalDeductions - r.Pcb),
            r.NetPay);
    }

    // SKBBK is employee-only, so it lowers net without raising the employer's
    // cost. HRDF is employer-only, so it does the reverse.
    [Fact]
    public void CostToEmployer_IsGrossPlusTheEmployerSideOnly()
    {
        var r = PayslipCalculator.Calculate(Make(hrdfEnabled: true, hrdfRate: 1m));

        Assert.Equal(
            Money.Round2(
                r.GrossPay + r.EpfEmployer + r.SocsoEmployer + r.EisEmployer + r.Hrdf),
            r.TotalCostToEmployer);
    }

    // A deduction the company keeps (other deduction, loan repayment) never
    // leaves the company, so it comes off cost as well as net — PayrollPanda's
    // cost for the same payslip. (Muhammad Afiq: RM 175 other deduction made
    // cost 11,077.75 instead of 10,902.75.)
    [Theory]
    [InlineData(PayrollAdjustmentCategories.DeductMiscellaneous)]
    [InlineData(PayrollAdjustmentCategories.DeductLoanRepayment)]
    public void CostToEmployer_LeavesOutADeductionTheCompanyKeeps(string category)
    {
        var plain = PayslipCalculator.Calculate(Make(monthlySalary: 5000m));
        var r = PayslipCalculator.Calculate(Make(monthlySalary: 5000m, allowances: [Allowance(category, 175m)]));

        Assert.Equal(plain.GrossPay, r.GrossPay);
        Assert.Equal(Money.Round2(plain.NetPay - 175m), r.NetPay);
        Assert.Equal(Money.Round2(plain.TotalCostToEmployer - 175m), r.TotalCostToEmployer);
        // = everything paid out: net + PCB + employee and employer contributions.
        Assert.Equal(
            Money.Round2(r.NetPay + r.Pcb + r.EpfEmployee + r.SocsoEmployee + r.EisEmployee + r.SkbbkEmployee
                + r.EpfEmployer + r.SocsoEmployer + r.EisEmployer + r.Hrdf),
            r.TotalCostToEmployer);
    }

    // What the run table shows as Gross (PayrollPanda's figure) is gross less
    // the kept deduction, read back off cost — so the calculator's cost must
    // keep that identity.
    [Theory]
    [InlineData(PayrollAdjustmentCategories.DeductMiscellaneous)]
    [InlineData(PayrollAdjustmentCategories.DeductLoanRepayment)]
    public void GrossShown_IsGrossLessTheKeptDeduction(string category)
    {
        var r = PayslipCalculator.Calculate(Make(monthlySalary: 5000m, allowances: [Allowance(category, 175m)]));
        var p = new AltomateHR.Api.Modules.Payroll.Entities.Payslip
        {
            GrossPay = r.GrossPay, EpfEmployer = r.EpfEmployer, SocsoEmployer = r.SocsoEmployer,
            EisEmployer = r.EisEmployer, Hrdf = r.Hrdf, TotalCostToEmployer = r.TotalCostToEmployer,
        };

        Assert.Equal(Money.Round2(r.GrossPay - 175m), PayrollGrossShown.Of(p));
    }

    // Passed on to someone else — CP38 and extra PCB to LHDN, zakat to the
    // zakat centre — is still money the company pays out: cost is unchanged.
    [Theory]
    [InlineData(PayrollAdjustmentCategories.DeductCp38)]
    [InlineData(PayrollAdjustmentCategories.DeductAdditionalPcb)]
    [InlineData(PayrollAdjustmentCategories.DeductZakat)]
    public void CostToEmployer_KeepsADeductionPassedOnToSomeoneElse(string category)
    {
        var plain = PayslipCalculator.Calculate(Make(monthlySalary: 9000m));
        var r = PayslipCalculator.Calculate(Make(monthlySalary: 9000m, allowances: [Allowance(category, 100m)]));

        Assert.Equal(plain.TotalCostToEmployer, r.TotalCostToEmployer);
    }

    // ─── Statutory warnings ─────────────────────────────────────────────

    // LHDN's MTD spec never gates the calculation on holding a tax number — the
    // number is needed to FILE. So the money is still computed and the gap is
    // reported instead.
    [Fact]
    public void MissingTaxNumber_WarnsButStillComputesPcb()
    {
        var r = PayslipCalculator.Calculate(Make(monthlySalary: 9000m) with
        {
            IncomeTaxNumber = null,
        });

        Assert.Contains(PayslipCalculator.Warnings.MissingIncomeTaxNumber, r.StatutoryWarnings);
        Assert.True(r.Pcb > 0m);
    }

    [Fact]
    public void MissingMemberNumbers_AreReportedPerScheme()
    {
        var r = PayslipCalculator.Calculate(Make() with
        {
            EpfNumber = "  ",
            SocsoNumber = null,
        });

        Assert.Contains(PayslipCalculator.Warnings.MissingEpfNumber, r.StatutoryWarnings);
        Assert.Contains(PayslipCalculator.Warnings.MissingSocsoNumber, r.StatutoryWarnings);
    }

    // An employee outside a scheme cannot be missing its number.
    [Fact]
    public void NonContributor_IsNotWarnedAboutTheNumberTheyDoNotNeed()
    {
        var r = PayslipCalculator.Calculate(Make() with
        {
            ContributeToEpf = false,
            EpfNumber = null,
            SocsoScheme = null,
            SocsoNumber = null,
        });

        Assert.DoesNotContain(PayslipCalculator.Warnings.MissingEpfNumber, r.StatutoryWarnings);
        Assert.DoesNotContain(PayslipCalculator.Warnings.MissingSocsoNumber, r.StatutoryWarnings);
    }

    // No scheme and none can be suggested (a Malaysian aged 55–59 at period
    // end): SOCSO is 0, and the payslip says why instead of staying quiet.
    [Fact]
    public void NoSchemeForAMalaysianAged55To59_IsWarned()
    {
        var r = PayslipCalculator.Calculate(Make(year: 2026, month: 10) with
        {
            DateOfBirth = new DateTime(1971, 10, 28),   // turns 55 on 28 Oct
            SocsoScheme = null,
        });

        Assert.Contains(PayslipCalculator.Warnings.MissingSocsoScheme, r.StatutoryWarnings);
        Assert.Equal(0m, r.SocsoEmployee);
    }

    [Fact]
    public void NoSchemeForAForeignWorkerAged57_IsNotWarned()
    {
        var r = PayslipCalculator.Calculate(Make(year: 2026, month: 10, nationality: "Indonesian") with
        {
            DateOfBirth = new DateTime(1969, 5, 10),
            SocsoScheme = null,
        });

        Assert.DoesNotContain(PayslipCalculator.Warnings.MissingSocsoScheme, r.StatutoryWarnings);
    }

    [Fact]
    public void CompleteProfile_ProducesNoWarnings()
    {
        Assert.Empty(PayslipCalculator.Calculate(Make()).StatutoryWarnings);
    }

    // ─── Citizenship detection ──────────────────────────────────────────

    // Free-text nationality arrives spelled every way there is, and getting it
    // wrong routes a citizen into the wrong EPF branch and drops them out of the
    // HRDF levy.
    [Theory]
    [InlineData("Malaysian")]
    [InlineData("malaysia")]
    [InlineData("MY")]
    [InlineData("mys")]
    [InlineData("Warganegara Malaysia")]
    [InlineData("  rakyat malaysia  ")]
    public void MalaysianNationality_IsRecognisedInItsCommonSpellings(string value) =>
        Assert.True(PayslipCalculator.IsMalaysianNationality(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Singaporean")]
    [InlineData("Indonesian")]
    public void NonMalaysianNationality_IsNotMistakenForCitizenship(string? value) =>
        Assert.False(PayslipCalculator.IsMalaysianNationality(value));

    // ─── EPF snapshot ───────────────────────────────────────────────────

    // The branch overrides the profile's declared rate everywhere but Part A, so
    // the snapshot records what was applied rather than what was configured.
    [Fact]
    public void EpfSnapshot_RecordsTheRatesTheBranchActuallyApplied()
    {
        var r = PayslipCalculator.Calculate(Make() with
        {
            DateOfBirth = new DateTime(1960, 1, 1),   // 66 at period end
        });

        Assert.Equal(EpfBranch.MALAYSIAN_CITIZEN_60_PLUS, r.EpfRates.Branch);
        Assert.Equal(0m, r.EpfRates.Employee);        // Part E: employer only
        Assert.Equal(4m, r.EpfRates.Employer);
        Assert.Equal(0m, r.EpfEmployee);
    }

    // The mandatory/voluntary split lets the payslip render two lines without
    // redoing the arithmetic from a single total.
    [Fact]
    public void EpfSnapshot_SplitsMandatoryFromVoluntary()
    {
        var r = PayslipCalculator.Calculate(Make() with
        {
            EpfEmployeeVoluntary = 3m,
        });

        Assert.Equal(150m, r.EpfRates.VoluntaryAmountEmployee);   // ceil(3% of 5,000)
        Assert.Equal(
            Money.Round2(r.EpfEmployee - 150m),
            r.EpfRates.MandatoryAmountEmployee);
    }

    // ─── SKBBK ──────────────────────────────────────────────────────────

    // SKBBK started in Jun 2026, so a rerun of an earlier month must produce 0
    // rather than today's phase — the period, not the clock, decides.
    [Fact]
    public void Skbbk_IsZeroForAPeriodBeforeItExisted()
    {
        var r = PayslipCalculator.Calculate(Make(year: 2026, month: 1) with
        {
            ContributeToSkbbk = true,
        });

        Assert.Equal(0m, r.SkbbkEmployee);
    }

    [Fact]
    public void Skbbk_IsChargedOnceTheSchemeStarts()
    {
        var r = PayslipCalculator.Calculate(Make(year: 2026, month: 6) with
        {
            ContributeToSkbbk = true,
        });

        Assert.True(r.SkbbkEmployee > 0m);
        Assert.Equal(5000m, r.SkbbkWage);
    }

    // Opting out means no contribution, whatever the period.
    [Fact]
    public void Skbbk_IsNotChargedWithoutTheOptIn()
    {
        var r = PayslipCalculator.Calculate(Make(year: 2026, month: 6));

        Assert.Equal(0m, r.SkbbkEmployee);
    }

    // ─── Line item snapshots ────────────────────────────────────────────

    // The catalogue can change; a filed payslip cannot. So the flags are copied
    // onto the row rather than re-read at query time.
    [Fact]
    public void LineItems_SnapshotTheCategorysFlags()
    {
        var r = PayslipCalculator.Calculate(Make(
            allowances: [Allowance(PayrollAdjustmentCategories.AllowanceTravelOfficial, 400m)]));

        var line = Assert.Single(r.LineItems);
        Assert.Equal(PayslipLineKind.ALLOWANCE, line.Kind);
        Assert.Equal("Travel/Petrol/Toll (Official Duty)", line.Label);
        Assert.False(line.SubjectToEpf);
        Assert.False(line.SubjectToSocso);
        Assert.False(line.SubjectToEis);
        Assert.True(line.SubjectToPcb);
    }

    [Fact]
    public void LineItems_PreferTheAdminsOwnLabel()
    {
        var r = PayslipCalculator.Calculate(Make(
            allowances:
            [
                new FixedAllowance
                {
                    Category = PayrollAdjustmentCategories.AllowanceStandard,
                    Name = "Site Allowance",
                    Amount = 100m,
                },
            ]));

        Assert.Equal("Site Allowance", Assert.Single(r.LineItems).Label);
    }

    // A zero or negative row is noise, not a deduction of the other sign.
    [Fact]
    public void NonPositiveRows_AreDropped()
    {
        var r = PayslipCalculator.Calculate(Make(
            allowances:
            [
                Allowance(PayrollAdjustmentCategories.AllowanceStandard, 0m),
                Allowance(PayrollAdjustmentCategories.AllowanceStandard, -50m),
            ]));

        Assert.Empty(r.LineItems);
    }

    // ─── Per-run extras (the phase 4 inputs) ────────────────────────────

    // A reimbursement is not wage, so it reaches gross without touching a single
    // contribution base.
    [Fact]
    public void Reimbursement_AddsToGrossButNotToAnyWageBase()
    {
        var plain = PayslipCalculator.Calculate(Make());
        var withClaim = PayslipCalculator.Calculate(Make() with
        {
            Reimbursements = [new PayslipCalculator.Reimbursement("claim-1", "Taxi", 80m)],
        });

        Assert.Equal(80m, withClaim.TotalReimbursements);
        Assert.Equal(Money.Round2(plain.GrossPay + 80m), withClaim.GrossPay);
        Assert.Equal(plain.EpfEmployee, withClaim.EpfEmployee);
        Assert.Equal(plain.Pcb, withClaim.Pcb);

        var line = Assert.Single(withClaim.LineItems);
        Assert.Equal(PayslipLineKind.REIMBURSEMENT, line.Kind);
        Assert.Equal("claim-1", line.ClaimId);
    }

    [Fact]
    public void ManualDeduction_ComesOffTakeHomeOnly()
    {
        var plain = PayslipCalculator.Calculate(Make());
        var withDeduction = PayslipCalculator.Calculate(Make() with
        {
            ManualDeductions = [new PayslipCalculator.ManualDeduction("Canteen", 45m)],
        });

        Assert.Equal(45m, withDeduction.TotalDeductions);
        Assert.Equal(plain.GrossPay, withDeduction.GrossPay);
        Assert.Equal(Money.Round2(plain.NetPay - 45m), withDeduction.NetPay);
    }

    // ─── CP38 ───────────────────────────────────────────────────────────

    // Court-ordered arrears are withheld and remitted, but held apart from PCB:
    // the MTD spec's X excludes tax instalments, so folding CP38 in would
    // suppress next month's withholding.
    [Fact]
    public void Cp38_IsWithheldSeparatelyFromPcb()
    {
        var plain = PayslipCalculator.Calculate(Make(monthlySalary: 9000m));
        var withCp38 = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m,
            allowances: [Allowance(PayrollAdjustmentCategories.DeductCp38, 150m)]));

        Assert.Equal(150m, withCp38.Cp38);
        Assert.Equal(plain.Pcb, withCp38.Pcb);
        Assert.Equal(150m, withCp38.TotalDeductions);
        Assert.Equal(Money.Round2(plain.NetPay - 150m), withCp38.NetPay);
    }

    // CP38 and Additional PCB are stated ringgit amounts, not monthly
    // entitlements, so a mid-month joiner has the whole amount withheld — as
    // the previous system did. Prorating them under-remits to LHDN.
    [Theory]
    [InlineData(PayrollAdjustmentCategories.DeductCp38)]
    [InlineData(PayrollAdjustmentCategories.DeductAdditionalPcb)]
    public void TaxInstalments_AreNotProratedForAMidMonthJoiner(string category)
    {
        var r = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m,
            joinDate: new DateTime(2026, 1, 16),
            allowances: [Allowance(category, 150m)]));

        Assert.True(r.ProratedFactor < 1m);
        Assert.Equal(150m, r.TotalDeductions);
    }

    // Additional PCB (Employment Income) comes out of take-home pay like any
    // cash deduction, but is held apart from Pcb: the MTD spec's X excludes
    // "additional MTD requested by the employee", so folding it in would
    // suppress next month's withholding. CP39 files Pcb + VoluntaryPcb.
    [Fact]
    public void AdditionalPcb_IsWithheldButKeptOffTheFormulaPcb()
    {
        var plain = PayslipCalculator.Calculate(Make(monthlySalary: 9000m));
        var withExtra = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m,
            allowances: [Allowance(PayrollAdjustmentCategories.DeductAdditionalPcb, 200m)]));

        Assert.Equal(200m, withExtra.VoluntaryPcb);
        Assert.Equal(plain.Pcb, withExtra.Pcb);
        Assert.Equal(0m, withExtra.Cp38);
        Assert.Equal(200m, withExtra.TotalDeductions);
        Assert.Equal(Money.Round2(plain.NetPay - 200m), withExtra.NetPay);
        // Touches no wage base.
        Assert.Equal(plain.EpfEmployee, withExtra.EpfEmployee);
        Assert.Equal(plain.SocsoEmployee, withExtra.SocsoEmployee);
    }

    // ─── TP1 declarations ───────────────────────────────────────────────

    // A TP1 item lowers chargeable income, hence the month's PCB, but takes
    // nothing from the payslip — the employee already paid the third party.
    [Fact]
    public void Tp1Declaration_LowersPcbWithoutTouchingTakeHome()
    {
        var plain = PayslipCalculator.Calculate(Make(monthlySalary: 9000m));
        var withTp1 = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m,
            allowances:
            [
                Allowance(PayrollAdjustmentCategories.DeductTp1LifeInsurance, 250m),
            ]));

        Assert.True(withTp1.Pcb < plain.Pcb);
        Assert.Equal(0m, withTp1.TotalDeductions);
    }

    // An over-claim clamps to LHDN's per-item ceiling rather than
    // under-withholding all year.
    [Fact]
    public void Tp1OverClaim_ClampsToTheItemCeiling()
    {
        var atCeiling = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m,
            allowances:
            [
                // Life insurance is capped at RM 3,000/year.
                Allowance(PayrollAdjustmentCategories.DeductTp1LifeInsurance, 3000m),
            ]));

        var wayOver = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m,
            allowances:
            [
                Allowance(PayrollAdjustmentCategories.DeductTp1LifeInsurance, 9000m),
            ]));

        Assert.Equal(atCeiling.Pcb, wayOver.Pcb);
    }

    // The admin-trusted catch-all is deliberately uncapped.
    [Fact]
    public void Tp1Other_HasNoCeiling()
    {
        var small = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m,
            allowances: [Allowance(PayrollAdjustmentCategories.DeductTp1Other, 1000m)]));

        var large = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m,
            allowances: [Allowance(PayrollAdjustmentCategories.DeductTp1Other, 5000m)]));

        Assert.True(large.Pcb < small.Pcb);
    }

    // ─── PERKESO relief toggle ──────────────────────────────────────────

    // The RM 350 SOCSO + EIS relief is applied without waiting for a TP1 because
    // the employer already knows the figure — unless the org opts out and leaves
    // it to the employee's year-end return.
    [Fact]
    public void PerkesoRelief_CanBeLeftToTheEmployee()
    {
        var autoApplied = PayslipCalculator.Calculate(Make(monthlySalary: 9000m));
        var leftToEmployee = PayslipCalculator.Calculate(Make(monthlySalary: 9000m) with
        {
            AutoApplySocsoEisRelief = false,
        });

        Assert.True(leftToEmployee.Pcb > autoApplied.Pcb);
    }

    // ─── Year to date ───────────────────────────────────────────────────

    // The whole point of carrying YTD: a mid-year joiner's earlier income lifts
    // the annualised estimate, so they are not under-withheld until December.
    [Fact]
    public void YearToDateIncome_RaisesTheMonthsWithholding()
    {
        var freshYear = PayslipCalculator.Calculate(Make(month: 7, monthlySalary: 9000m));
        var withHistory = PayslipCalculator.Calculate(Make(
            month: 7, monthlySalary: 9000m, ytdTaxable: 54_000m, ytdEpf: 5_940m));

        Assert.True(withHistory.Pcb > freshYear.Pcb);
    }

    // PCB borne by the employer: worked out the same, kept out of net pay,
    // added to the company's cost.
    [Fact]
    public void PcbBorneByEmployer_IsNotTakenFromNetPay_ButCostsTheEmployer()
    {
        var usual = PayslipCalculator.Calculate(Make(monthlySalary: 9000m));
        var borne = PayslipCalculator.Calculate(Make(monthlySalary: 9000m) with { PcbBorneByEmployer = true });

        Assert.True(usual.Pcb > 0m);
        Assert.Equal(usual.Pcb, borne.Pcb);
        Assert.Equal(usual.Pcb, borne.PcbBorneByEmployer);
        Assert.Equal(usual.NetPay + usual.Pcb, borne.NetPay);
        Assert.Equal(usual.TotalCostToEmployer + usual.Pcb, borne.TotalCostToEmployer);
        Assert.Equal(0m, usual.PcbBorneByEmployer);
    }

    // v1 had admins enter the borne tax by hand as a CASH wages line; old
    // payslips and profile rows with it must still pay it out. Only the
    // automatic next-year perquisite is non-cash.
    [Fact]
    public void WagesTaxBorneByEmployer_StaysCash_TheAutomaticPerquisiteDoesNot()
    {
        var plain = PayslipCalculator.Calculate(Make(monthlySalary: 9000m));
        var cash = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m, allowances: [Allowance("wages_tax_borne_by_employer", 500m)]));
        var perquisite = PayslipCalculator.Calculate(Make(
            monthlySalary: 9000m, allowances: [Allowance("bik_tax_borne_by_employer", 500m)]));

        Assert.Equal(9500m, cash.GrossPay);
        Assert.Equal(9000m, perquisite.GrossPay);
        Assert.True(perquisite.Pcb > plain.Pcb);
    }

    // ─── Employer EPF: KWSP's table in commission and bonus months ──────
    //
    // Ayu Borneo, October 2026: in every commission month the employer share
    // was RM 1–3 short of KWSP's table (an exact 13%), or stayed at 13% where
    // commission took the wage over RM 5,000. SQL Payroll matched the table.

    // LANA CHALSE's wage: 1,800 basic + 901.83 commission = 2,701.83, in the
    // 2,700.01–2,720 band → 13% × 2,720 = 353.60 → 354 (the exact 13% gave 352).
    [Fact]
    public void Commission_EmployerEpfReadsTheKwspTable()
    {
        var r = PayslipCalculator.Calculate(Make(monthlySalary: 1800m,
            allowances: [Allowance(PayrollAdjustmentCategories.WagesCommission, 901.83m)]));

        Assert.Equal(354m, r.EpfEmployer);
        Assert.Equal(300m, r.EpfEmployee);   // 11% × 2,720 = 299.20 → 300, already the table
    }

    // FREDDY BIN MAPINSIN: 1,800 basic + 3,221.37 commission = 5,021.37.
    // Commission is ordinary EPF wages, so the wage is over RM 5,000 and the
    // tier is 12%: the 5,000.01–5,100 band → 12% × 5,100 = 612 (13% gave 653).
    [Fact]
    public void Commission_CountsTowardTheTwelvePercentTier()
    {
        var r = PayslipCalculator.Calculate(Make(monthlySalary: 1800m,
            allowances: [Allowance(PayrollAdjustmentCategories.WagesCommission, 3221.37m)]));

        Assert.Equal(612m, r.EpfEmployer);
        Assert.Equal(12m, r.EpfRates!.Employer);   // the snapshot says what was charged
    }

    // A bonus is KWSP's one exception: 4,290 + 500 bonus = 4,790 stays under
    // RM 5,000, so it's simply the table — 4,780.01–4,800 → 13% × 4,800 = 624
    // (the exact 13% of 4,790 gave 623).
    [Fact]
    public void BonusUnderTheCliff_EmployerEpfReadsTheKwspTable()
    {
        var r = PayslipCalculator.Calculate(Make(monthlySalary: 4290m,
            allowances: [Allowance(PayrollAdjustmentCategories.WagesBonusNonAnnual, 500m)]));

        Assert.Equal(624m, r.EpfEmployer);
    }

    // …and a bonus that takes the wage over RM 5,000 keeps the employee at 13%,
    // which the table doesn't list above RM 5,000: the exact 13% of the total.
    [Fact]
    public void BonusOverTheCliff_KeepsThirteenPercent()
    {
        var r = PayslipCalculator.Calculate(Make(monthlySalary: 4100m,
            allowances: [Allowance(PayrollAdjustmentCategories.WagesBonusNonAnnual, 1218m)]));

        Assert.Equal(692m, r.EpfEmployer);   // ceil(13% × 5,318)
    }
}
