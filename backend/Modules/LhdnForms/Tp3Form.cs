using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Payroll;
using C = AltomateHR.Api.Modules.Payroll.PayrollAdjustmentCategories;

namespace AltomateHR.Api.Modules.LhdnForms;

// What Borang PCB/TP3 (1/2026) says about one employee's time here, from what
// payroll actually paid and granted. The next employer puts these figures into
// its own PCB formula (Y–K*, X, Z and ΣLP), so a figure left out is tax the
// employee pays twice until they file.
//
// Pure, so the figures can be checked apart from the PDF.
public sealed record Tp3Form
{
    // C1: taxable remuneration — Form EA's TOTAL.
    public decimal Remuneration { get; init; }

    // C2 i–v: the exempt part, split. Together they are Form EA's F.
    public decimal ExemptTravel { get; init; }
    public decimal ExemptChildcare { get; init; }
    public decimal ExemptAwards { get; init; }
    public decimal ExemptOther { get; init; }

    public decimal Epf { get; init; }              // C3
    public decimal Zakat { get; init; }            // C4 i — via salary and self-paid
    public decimal DepartureLevy { get; init; }    // C4 ii

    // C5, the next employer's X. Additional PCB the employee ASKED for is left
    // out, though it was remitted: MTD Spec 2026 p.11 — X "shall not include
    // additional Monthly Tax Deduction requested by the employee". Counting it
    // would have the next employer deduct less until the extra was undone.
    public decimal Pcb { get; init; }

    // D1–D17: TP1's items under their TP3 numbers, year to date.
    public IReadOnlyList<Tp1Form.Row> Reliefs { get; init; } = [];

    private static readonly IReadOnlyDictionary<string, decimal> None = new Dictionary<string, decimal>();

    public static Tp3Form From(LhdnFormYtd ytd)
    {
        var exempt = ytd.Ea.ExemptByCategory;
        var travel = exempt.GetValueOrDefault(C.AllowanceTravelOfficial);
        var childcare = exempt.GetValueOrDefault(C.AllowanceChildcare);
        var awards = exempt.GetValueOrDefault(C.BikAward);
        var levy = ytd.Ea.Tp1ByCategory.GetValueOrDefault(C.DeductDepartureLevyTp1);

        return new Tp3Form
        {
            Remuneration = ytd.Ea.Total,
            ExemptTravel = travel,
            ExemptChildcare = childcare,
            ExemptAwards = awards,
            ExemptOther = ytd.Ea.F - travel - childcare - awards,
            Epf = ytd.TotalEpfEmployee,
            // Payslip.Zakat holds all three things that offset PCB: zakat via
            // salary, self-paid zakat, and the departure levy. (Months imported
            // before the import did the same can hold the levy as a line only,
            // so never below zero.)
            Zakat = Math.Max(0m, ytd.TotalZakat - levy),
            DepartureLevy = levy,
            Pcb = ytd.TotalPcb,
            Reliefs = [.. ReliefRows(ytd)],
        };
    }

    private static IEnumerable<Tp1Form.Row> ReliefRows(LhdnFormYtd ytd)
    {
        foreach (var row in Tp1Form.Build(Tp1Form.Deductions, None, ytd.Ea.Tp1ByCategory))
        {
            // Not a line on LHDN's form, so shown only when it holds money.
            if (row.Ref == "—" && row.Cumulative == 0m) continue;

            // TP1 numbers these C1–C17, TP3 D1–D17.
            var renamed = row.IsPart || row.Ref == "—" ? row : row with { Ref = "D" + row.Ref[1..] };

            // Never claimed on TP1: payroll relieves it from the contributions.
            yield return renamed.Ref == "D14"
                ? renamed with
                {
                    Label = "Caruman kepada PERKESO mengikut Akta Keselamatan Sosial Pekerja 1969 / "
                            + "Akta Sistem Insurans Pekerjaan 2017",
                    Cumulative = Math.Min(PcbReliefs.PerkesoCap, Money.Round2(ytd.TotalPerkesoEmployee)),
                }
                : renamed;
        }
    }
}
