using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.Payroll.Pdf;
using C = AltomateHR.Api.Modules.Payroll.PayrollAdjustmentCategories;

namespace AltomateHR.Api.Tests.Payroll;

// PayrollSettings.PayslipEarningsByType: Earnings as one total per pay type,
// the lines behind each total in a Breakdown section — the way SQL Payroll's
// payslip reads, for Ayu Borneo's per-outlet ABPay lines.
public class PayslipEarningsByTypeTests
{
    private static PayslipLineItem Line(PayslipLineKind kind, string label, decimal amount, string? category) =>
        new() { Kind = kind, Label = label, Amount = amount, Category = category };

    // Yoong's October, as ABPay posts it with commission at several outlets.
    private static List<PayslipLineItem> AyuLines() =>
    [
        Line(PayslipLineKind.ALLOWANCE, "OT 60 hrs @ RM 22.31/hr (SA / OUT)", 1338.70m, C.WagesOvertime),
        Line(PayslipLineKind.ALLOWANCE, "Comm (SA / OUT)", 1153.49m, C.WagesCommission),
        Line(PayslipLineKind.ALLOWANCE, "OT 38 hrs @ RM 22.31/hr (BB / OUT)", 847.85m, C.WagesOvertime),
        Line(PayslipLineKind.ALLOWANCE, "Comm (BB / OUT)", 1269.71m, C.WagesCommission),
        Line(PayslipLineKind.ALLOWANCE, "Comm (PS / OUT)", 766.66m, C.WagesCommission),
        Line(PayslipLineKind.ALLOWANCE, "Meal Allowance", 250m, C.AllowanceMeal),
        Line(PayslipLineKind.ALLOWANCE, "Parking (HQ / OUT)", 150m, C.AllowanceParking),
    ];

    private static Payslip PaidFor(IEnumerable<PayslipLineItem> lines, decimal basic = 2900m)
    {
        var earned = PayslipDisplayLines.Earnings(lines).Sum(l => l.Amount);
        return new Payslip { BasicPay = basic, ProratedPay = basic, GrossPay = basic + earned };
    }

    [Fact]
    public void EarningsByType_OneTotalPerPayType_InTheOrderEachFirstAppears()
    {
        var result = PayslipDisplayLines.EarningsByType(AyuLines());

        Assert.Equal(
            [("Overtime", 2186.55m), ("Commission", 3189.86m), ("Meal Allowance", 250m), ("Parking Allowance", 150m)],
            result.Totals.Select(l => (l.Label, l.Amount)));
    }

    [Fact]
    public void EarningsByType_Breakdown_ListsTheLinesBehindATotal_OnlyWhereATotalHidesSomething()
    {
        var breakdown = PayslipDisplayLines.EarningsByType(AyuLines()).Breakdown;

        // Overtime and commission: several outlets. Meal and parking: one line
        // each, so their totals say it all — even "Parking (HQ / OUT)".
        Assert.Equal(["Overtime", "Commission"], breakdown.Select(g => g.Label));

        var commission = breakdown[1];
        Assert.Equal(3189.86m, commission.Total);
        Assert.Equal(["Comm (SA / OUT)", "Comm (BB / OUT)", "Comm (PS / OUT)"], commission.Lines.Select(l => l.Label));
    }

    [Fact]
    public void EarningsByType_AddsUpExactlyAsTheLineByLineList_SoGrossStillReconciles()
    {
        var lines = AyuLines();
        lines.Add(Line(PayslipLineKind.DEDUCTION, "U/L (HQ / OUT)", 120m, C.DeductUnpaidLeave));
        var p = PaidFor(lines);

        var byType = PayslipDisplayLines.EarningsByType(lines);

        Assert.Equal(PayslipDisplayLines.Earnings(lines).Sum(l => l.Amount), byType.Totals.Sum(l => l.Amount));
        Assert.True(PayslipDisplayLines.EarningsReconcile(p, byType.Totals));
        // Unpaid leave comes off gross, as a negative total of its own.
        Assert.Contains(byType.Totals, l => l.Label == "Unpaid Leave deduction" && l.Amount == -120m);
    }

    [Fact]
    public void EarningsByType_ASingleOvertimeLine_StillShowsItsHoursAndRate()
    {
        var breakdown = PayslipDisplayLines.EarningsByType(
        [
            Line(PayslipLineKind.ALLOWANCE, "OT 98 hrs @ RM 22.31/hr (HQ / OUT)", 2186.55m, C.WagesOvertime),
            Line(PayslipLineKind.ALLOWANCE, "Comm (HQ / OUT)", 5562.53m, C.WagesCommission),
        ]).Breakdown;

        var overtime = Assert.Single(breakdown);
        Assert.Equal("Overtime", overtime.Label);
        Assert.Equal("OT 98 hrs @ RM 22.31/hr (HQ / OUT)", Assert.Single(overtime.Lines).Label);
    }

    // Calculated overtime prints as its own "Overtime" row; overtime pay
    // lines beside it must not be a second row of the same name.
    [Fact]
    public void EarningsByType_BesideCalculatedOvertime_PayLinesReadAsOtherOvertime()
    {
        var lines = new List<PayslipLineItem>
        {
            Line(PayslipLineKind.ALLOWANCE, "OT 10 hrs @ RM 20/hr (HQ)", 200m, C.WagesOvertime),
        };
        var p = PaidFor(lines);
        p.OtPay = 300m;
        p.GrossPay += 300m;

        var dto = PayslipMapper.ToDto(p, lines, earningsByType: true);

        Assert.Equal("Other overtime", Assert.Single(dto.EarningLines!).Label);
        Assert.Equal("Other overtime", Assert.Single(dto.EarningBreakdown!).Label);
        // With no calculated overtime beside them, the lines are plain "Overtime".
        Assert.Equal("Overtime", Assert.Single(PayslipDisplayLines.EarningsByType(lines).Totals).Label);
    }

    [Fact]
    public void EarningsByType_ALineWithNoCategory_IsItsOwnType()
    {
        var result = PayslipDisplayLines.EarningsByType(
        [
            Line(PayslipLineKind.ALLOWANCE, "Uniform refund", 40m, null),
            Line(PayslipLineKind.ALLOWANCE, "Site bonus", 60m, null),
        ]);

        Assert.Equal(["Uniform refund", "Site bonus"], result.Totals.Select(l => l.Label));
        Assert.Empty(result.Breakdown);
    }

    // ─── The PDF ────────────────────────────────────────────────────────

    private static PayslipPdfModel Model(bool byType)
    {
        var lines = AyuLines();
        return new PayslipPdfModel
        {
            Payslip = PaidFor(lines),
            OrganizationName = "Ayu Borneo (Management) Sdn Bhd",
            PeriodLabel = "October 2026",
            IssueDate = new DateTime(2026, 10, 31),
            Ytd = new PayslipYtdSummary(),
            LineItems = lines,
            EarningsByType = byType,
        };
    }

    [Fact]
    public void Pdf_Off_KeepsEveryLineInEarningsByItsOwnName_AndHasNoBreakdown()
    {
        var model = Model(byType: false);

        Assert.Equal(7, PayslipPdf.BuildEarningLines(model).Count);
        Assert.Empty(PayslipPdf.BuildEarningsBreakdown(model));
    }

    [Fact]
    public void Pdf_On_ShowsTotalsInEarnings_AndTheLinesInTheBreakdown()
    {
        var model = Model(byType: true);

        Assert.Equal(
            ["Overtime", "Commission", "Meal Allowance", "Parking Allowance"],
            PayslipPdf.BuildEarningLines(model).Select(l => l.Label));
        Assert.Equal(2, PayslipPdf.BuildEarningsBreakdown(model).Count);
        Assert.True(PayslipPdf.Render(model).Length > 0);
    }

    [Fact]
    public void Pdf_On_ButEarningsDoNotItemise_ShowsNoBreakdown()
    {
        // An imported payslip: totals with no line items that add up to gross.
        var model = Model(byType: true) with
        {
            Payslip = new Payslip { BasicPay = 2900m, ProratedPay = 2900m, GrossPay = 9999m },
        };

        Assert.Empty(PayslipPdf.BuildEarningsBreakdown(model));
    }

    // ─── The on-screen payslip ──────────────────────────────────────────

    [Fact]
    public void Mapper_FollowsTheSameRuleAsThePdf()
    {
        var lines = AyuLines();
        var p = PaidFor(lines);

        var off = PayslipMapper.ToDto(p, lines);
        Assert.Equal(7, off.EarningLines!.Count);
        Assert.Null(off.EarningBreakdown);

        var on = PayslipMapper.ToDto(p, lines, earningsByType: true);
        Assert.Equal(["Overtime", "Commission", "Meal Allowance", "Parking Allowance"], on.EarningLines!.Select(l => l.Label));
        Assert.Equal(["Overtime", "Commission"], on.EarningBreakdown!.Select(g => g.Label));
        Assert.Equal(2186.55m, on.EarningBreakdown![0].Total);
    }
}
