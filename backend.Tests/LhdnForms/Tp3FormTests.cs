using AltomateHR.Api.Modules.LhdnForms;
using AltomateHR.Api.Modules.LhdnForms.Pdf;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Entities;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;
using C = AltomateHR.Api.Modules.Payroll.PayrollAdjustmentCategories;

namespace AltomateHR.Api.Tests.LhdnForms;

// Borang PCB/TP3 — what the next employer is told. Every figure goes into its
// PCB formula, so one left out or counted twice changes the employee's tax.
public class Tp3FormTests
{
    private static PayslipLineItem Line(PayslipLineKind kind, string category, decimal amount, decimal? granted = null) => new()
    {
        Kind = kind, Category = category, Amount = amount, PcbTaxableAmount = granted, SubjectToPcb = true, Label = category,
    };

    private static FormEaFigures Ea(decimal gross, decimal zakat, params PayslipLineItem[] lines) =>
        FormEaLines.For(new Payslip { GrossPay = gross, Zakat = zakat }, lines);

    private static Tp1Form.Row Row(Tp3Form form, string reference) =>
        Assert.Single(form.Reliefs, r => !r.IsPart && r.Ref == reference);

    // Section D is TP1's items at what was GRANTED, summed over the year.
    [Fact]
    public void SectionD_CarriesTheReliefsAlreadyGranted()
    {
        var ea = new FormEaFigures();
        ea.Add(Ea(5000m, 0m,
            Line(PayslipLineKind.DEDUCTION, C.DeductTp1Lifestyle, 2000m),
            Line(PayslipLineKind.DEDUCTION, C.DeductTp1MedicalInsurance, 1200m)));
        ea.Add(Ea(5000m, 0m, Line(PayslipLineKind.DEDUCTION, C.DeductTp1Lifestyle, 900m, granted: 500m)));

        var form = Tp3Form.From(new LhdnFormYtd { Ea = ea.Rounded() });

        Assert.Equal(2500m, Row(form, "D5").Cumulative);
        Assert.Equal(1200m, Row(form, "D13").Cumulative);
        Assert.Equal(0m, Row(form, "D1").Cumulative);
        Assert.Equal(
            Enumerable.Range(1, 17).Select(i => $"D{i}"),
            form.Reliefs.Where(r => !r.IsPart).Select(r => r.Ref));
    }

    // LHDN's form has no such line, so it appears only when money sits there.
    [Fact]
    public void AnUnclassifiedRelief_IsShown_RatherThanLost()
    {
        var form = Tp3Form.From(new LhdnFormYtd
        {
            Ea = Ea(5000m, 0m, Line(PayslipLineKind.DEDUCTION, C.DeductTp1Other, 300m)),
        });

        Assert.Equal(300m, Row(form, "—").Cumulative);
    }

    [Theory]
    [InlineData(812.35, 350)]
    [InlineData(156, 156)]
    public void Perkeso_IsWhatWasContributed_UpToItsLimit(decimal contributed, decimal shown)
    {
        var form = Tp3Form.From(new LhdnFormYtd { TotalPerkesoEmployee = contributed });

        Assert.Equal(shown, Row(form, "D14").Cumulative);
    }

    // Payslip.Zakat holds all three; TP3 asks for the levy on its own line.
    [Fact]
    public void Zakat_AndTheDepartureLevy_AreApart()
    {
        var ea = Ea(5000m, 450m,
            Line(PayslipLineKind.DEDUCTION, C.DeductZakat, 100m),
            Line(PayslipLineKind.DEDUCTION, C.DeductZakatTp1, 300m),
            Line(PayslipLineKind.DEDUCTION, C.DeductDepartureLevyTp1, 50m));

        var form = Tp3Form.From(new LhdnFormYtd { Ea = ea, TotalZakat = 450m });

        Assert.Equal(400m, form.Zakat);
        Assert.Equal(50m, form.DepartureLevy);
    }

    // C5 becomes the next employer's X, which "shall not include additional
    // Monthly Tax Deduction requested by the employee" (MTD Spec 2026).
    [Fact]
    public void Pcb_LeavesOutTheAdditionalPcbTheEmployeeAskedFor()
    {
        var form = Tp3Form.From(new LhdnFormYtd { TotalPcb = 7606.55m, TotalMtdRemitted = 8106.55m });

        Assert.Equal(7606.55m, form.Pcb);
    }

    [Fact]
    public void ExemptPay_IsSplit_AndAddsUpToEasF()
    {
        var ea = Ea(9000m, 0m,
            Line(PayslipLineKind.ALLOWANCE, C.AllowanceTravelOfficial, 700m, granted: 100m),
            Line(PayslipLineKind.ALLOWANCE, C.AllowanceChildcare, 250m, granted: 0m),
            new PayslipLineItem { Kind = PayslipLineKind.ALLOWANCE, Category = C.AllowanceMeal, Amount = 200m, SubjectToPcb = false, Label = "Meal" });

        var form = Tp3Form.From(new LhdnFormYtd { Ea = ea });

        Assert.Equal(600m, form.ExemptTravel);
        Assert.Equal(250m, form.ExemptChildcare);
        Assert.Equal(200m, form.ExemptOther);
        Assert.Equal(ea.F, form.ExemptTravel + form.ExemptChildcare + form.ExemptAwards + form.ExemptOther);
        Assert.Equal(ea.Total, form.Remuneration);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheForm_Renders(bool hasHistory)
    {
        var pages = Tp3Pdf.Build(new LhdnFormPayload { Year = 2026, HasPayrollHistory = hasHistory })
            .GenerateImages(new ImageGenerationSettings { ImageFormat = ImageFormat.Png, RasterDpi = 40 }).Count();

        Assert.InRange(pages, 1, 3);
    }
}
