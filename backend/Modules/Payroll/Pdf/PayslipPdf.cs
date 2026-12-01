using AltomateHR.Api.Modules.Payroll.Entities;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;

namespace AltomateHR.Api.Modules.Payroll.Pdf;

// One employee's payslip.
//
// The one arithmetic rule this document must never break: the earnings total
// minus the deductions total has to equal the net pay printed at the bottom,
// which is the figure that reaches the employee's bank. That is a test
// (`PayslipPdfTests`), not a hope — a payslip whose columns do not add up is
// the single most common payroll support ticket there is.
//
// Everything shown comes from the payslip SNAPSHOT, so reprinting January in
// December reproduces January.
public static class PayslipPdf
{
    public const string ContentType = "application/pdf";

    public static byte[] Render(PayslipPdfModel model) => Build(model).GeneratePdf();

    // The document itself, so it can be rasterised for a visual check as
    // well as written to PDF.
    public static IDocument Build(PayslipPdfModel model) =>
        Document.Create(doc => doc.Page(page =>
        {
            PayrollPdfShared.Frame(page);
            page.Content().Element(c => Body(c, model));
            page.Footer().Element(c => PayrollPdfShared.Footer(
                c, model.DraftLabel is null
                    ? "Computer-generated payslip — no signature required."
                    : "DRAFT PREVIEW — not a payslip. Figures change until the run is approved."));

            // A preview must not pass for the real thing if it is printed or
            // forwarded, so the mark is across the page, not only in a banner.
            if (model.DraftLabel is not null)
            {
                page.Foreground().AlignCenter().AlignMiddle().Rotate(-30)
                    .Text("DRAFT").FontSize(110).Bold().FontColor("#e2e8f0");
            }
        }));

    private static void Body(IContainer container, PayslipPdfModel model)
    {
        var p = model.Payslip;

        container.Column(col =>
        {
            if (model.DraftLabel is { } draft)
            {
                col.Item().PaddingBottom(8).Background("#fef3c7").Border(1).BorderColor("#f59e0b")
                    .PaddingHorizontal(8).PaddingVertical(5)
                    .Text($"PREVIEW · {draft}. Re-running payroll can change every figure below.")
                    .FontSize(8).SemiBold().FontColor("#92400e");
            }

            // ---- Header ----
            col.Item().PaddingBottom(6).Row(row =>
            {
                row.RelativeItem().Column(left =>
                {
                    left.Item().Text(model.OrganizationName).FontSize(13).Bold();
                });
                row.ConstantItem(180).AlignRight().Column(right =>
                {
                    right.Item().AlignRight().Text($"Payslip for {model.PeriodLabel}")
                        .FontSize(9).SemiBold();
                    right.Item().AlignRight()
                        .Text($"Issued {PayrollPdfShared.Date(model.IssueDate)}")
                        .FontSize(8).FontColor(PayrollPdfShared.Muted);
                });
            });

            col.Item().BorderBottom(1.5f).BorderColor(PayrollPdfShared.Accent).PaddingBottom(2);

            // ---- Identity ----
            col.Item().PaddingTop(10).Row(row =>
            {
                row.RelativeItem().Column(left =>
                {
                    PayrollPdfShared.Field(left, "Employee", p.SnapshotName);
                    PayrollPdfShared.Field(left, "Employee ID", p.SnapshotEmployeeNumber);
                    PayrollPdfShared.Field(left, "IC / Passport", model.IdNumber);
                    PayrollPdfShared.Field(left, "Join date",
                        model.JoinDate is null ? null : PayrollPdfShared.Date(model.JoinDate.Value));
                });
                row.ConstantItem(16);
                row.RelativeItem().Column(right =>
                {
                    PayrollPdfShared.Field(right, "Designation", p.SnapshotPosition);
                    PayrollPdfShared.Field(right, "EPF ref", model.EpfNumber);
                    PayrollPdfShared.Field(right, "SOCSO ref", model.SocsoNumber);
                    PayrollPdfShared.Field(right, "Tax ref", model.IncomeTaxNumber);
                    PayrollPdfShared.Field(right, "Bank account",
                        PayrollPdfShared.MaskedAccount(model.BankName, model.BankAccountNumber));
                });
            });

            // ---- Earnings and deductions ----
            col.Item().PaddingTop(12).Row(row =>
            {
                row.RelativeItem().Column(earnings =>
                {
                    PayrollPdfShared.SectionLabel(earnings, "Earnings");
                    PayrollPdfShared.AmountRow(earnings, "Basic pay", p.ProratedPay);

                    // Zero rows are hidden rather than printed as RM 0.00 —
                    // an ordinary month should not read like an exception.
                    if (p.OtPay != 0m) PayrollPdfShared.AmountRow(earnings, "Overtime", p.OtPay);
                    // One row per line item, so a reimbursed claim appears by
                    // its own name rather than inside a lump called
                    // "Reimbursements" — an employee looking for the RM 85.50
                    // they claimed should find it, not a total to reverse-
                    // engineer.
                    //
                    // Only when the rows visibly add up to the "Total earnings"
                    // figure below. A YTD-imported payslip carries aggregates
                    // with no line items behind them, and itemising those
                    // prints rows that do not reconcile with the total printed
                    // under them; those collapse to the old summary instead.
                    var earningLines = BuildEarningLines(model);
                    if (earningLines.Count > 0 && EarningsReconcile(p, earningLines))
                    {
                        foreach (var line in earningLines)
                            PayrollPdfShared.AmountRow(earnings, line.Label, line.Amount);
                    }
                    else
                    {
                        if (p.TotalAllowances != 0m)
                            PayrollPdfShared.AmountRow(earnings, "Allowances", p.TotalAllowances);
                        if (p.TotalReimbursements != 0m)
                            PayrollPdfShared.AmountRow(
                                earnings, "Reimbursements", p.TotalReimbursements);
                    }

                    // GrossPay already sums the rows above — see
                    // PayslipCalculator. Re-adding them here would double it.
                    PayrollPdfShared.TotalRow(earnings, "Total earnings", p.GrossPay);
                });

                row.ConstantItem(16);

                row.RelativeItem().Column(deductions =>
                {
                    PayrollPdfShared.SectionLabel(deductions, "Deductions");
                    PayrollPdfShared.AmountRow(deductions, "Employee EPF", p.EpfEmployee);

                    // Post-zakat: the calculator has already offset it, so this
                    // is what is actually withheld. Includes Additional PCB —
                    // remitted in the same CP39 field, so shown as one figure.
                    // PCB the company pays is shown with its contributions below,
                    // not taken from the employee.
                    var employeePcb = p.Pcb - p.PcbBorneByEmployer + p.VoluntaryPcb;
                    if (p.PcbBorneByEmployer == 0m || employeePcb != 0m)
                        PayrollPdfShared.AmountRow(deductions, "PCB / MTD", employeePcb);

                    // One row per deduction, by the name it was given — a
                    // loan repayment, zakat, CP38, a one-off — rather than a
                    // lump called "Other deductions". Only when the rows add
                    // up to what was deducted; otherwise the old summary rows.
                    // An imported payslip's zakat and CP38 have no line item
                    // and sit outside TotalDeductions, so they are rows of
                    // their own — and added to the total, or its columns
                    // wouldn't reach net pay.
                    var deductionLines = PayslipDisplayLines.Deductions(model.LineItems);
                    var itemised = PayslipDisplayLines.DeductionsReconcile(p, deductionLines);
                    var outsideTotal = PayslipDisplayLines.OutsideTotalDeductions(p, model.LineItems);

                    if (!itemised && p.Cp38 > 0m)
                        PayrollPdfShared.AmountRow(deductions, "CP38 arrears", p.Cp38);

                    PayrollPdfShared.AmountRow(deductions, "Employee SOCSO", p.SocsoEmployee);
                    PayrollPdfShared.AmountRow(deductions, "Employee EIS", p.EisEmployee);

                    if (p.SkbbkEmployee > 0m)
                        PayrollPdfShared.AmountRow(
                            deductions, "SKBBK (LINDUNG 24 Jam)", p.SkbbkEmployee);

                    if (itemised)
                    {
                        foreach (var line in deductionLines.Concat(outsideTotal))
                            PayrollPdfShared.AmountRow(deductions, line.Label, line.Amount);
                    }
                    else
                    {
                        if (p.Zakat > 0m) PayrollPdfShared.AmountRow(deductions, "Zakat", p.Zakat);

                        // Zakat, CP38 and Additional PCB are inside TotalDeductions
                        // and already shown above, so the catch-all nets them off
                        // rather than counting them twice.
                        var other = p.TotalDeductions - p.Zakat - p.Cp38 - p.VoluntaryPcb;
                        if (other > 0m) PayrollPdfShared.AmountRow(deductions, "Other deductions", other);
                    }

                    PayrollPdfShared.TotalRow(deductions, "Total deductions",
                        TotalDeductions(p) + outsideTotal.Sum(l => l.Amount));
                });
            });

            // ---- Breakdown ----
            // With earnings shown by type, the lines behind each total: one
            // per outlet, say, or an OT line with its hours and rate. Only
            // when Earnings itemised at all (the totals reconcile) — an
            // imported payslip shows plain totals and has nothing to break down.
            var breakdown = BuildEarningsBreakdown(model);
            if (breakdown.Count > 0)
                col.Item().PaddingTop(12).Element(c => BreakdownSection(c, breakdown));

            // ---- Overtime ----
            // What the one "Overtime" figure in Earnings is made of. Absent on
            // a payslip from before the rates were kept.
            var overtime = PayslipDisplayLines.Overtime(p);
            if (overtime.Count > 0)
                col.Item().PaddingTop(12).Element(c => OvertimeTable(c, overtime));

            // ---- Net pay ----
            col.Item().PaddingTop(12).Background(PayrollPdfShared.PanelBg)
                .Border(1).BorderColor(PayrollPdfShared.Rule).Padding(10).Row(row =>
                {
                    row.RelativeItem().AlignMiddle().Text("Net pay").FontSize(11).Bold();
                    row.ConstantItem(160).AlignRight().AlignMiddle()
                        .Text($"MYR {PayrollPdfShared.Rm(p.NetPay)}").FontSize(13).Bold();
                });

            // ---- Employer contributions ----
            // Shown so the employee can see the full cost of employing them,
            // and check their own EPF statement against it.
            col.Item().PaddingTop(14).Column(section =>
            {
                PayrollPdfShared.SectionLabel(section, "Employer contributions");
                section.Item().Row(row =>
                {
                    row.RelativeItem().Column(left =>
                    {
                        PayrollPdfShared.AmountRow(left, "Employer EPF", p.EpfEmployer);
                        PayrollPdfShared.AmountRow(left, "Employer SOCSO", p.SocsoEmployer);
                    });
                    row.ConstantItem(16);
                    row.RelativeItem().Column(right =>
                    {
                        PayrollPdfShared.AmountRow(right, "Employer EIS", p.EisEmployer);
                        PayrollPdfShared.AmountRow(right, "HRDF", p.Hrdf);
                        if (p.PcbBorneByEmployer > 0m)
                            PayrollPdfShared.AmountRow(right, "PCB / MTD (paid by employer)", p.PcbBorneByEmployer);
                    });
                });
            });

            // ---- Benefits in kind ----
            // Never paid in cash, so they are outside gross — but they are
            // taxed, which is why an employee needs to see what drove it.
            if (p.TotalBenefitsInKind > 0m)
            {
                var bik = model.LineItems
                    .Where(li => PayrollAdjustmentCategories.Find(li.Category)?.NonCash == true)
                    .ToList();

                col.Item().PaddingTop(12).Column(section =>
                {
                    PayrollPdfShared.SectionLabel(section, "Benefits in kind (non-cash)");

                    foreach (var line in bik)
                    {
                        PayrollPdfShared.AmountRow(section, line.Label, line.Amount);
                    }

                    // A payslip imported from another system may carry the
                    // total with no itemisation behind it.
                    if (bik.Count == 0)
                    {
                        PayrollPdfShared.AmountRow(section, "Total", p.TotalBenefitsInKind);
                    }
                    else
                    {
                        PayrollPdfShared.TotalRow(section, "Total BIK", p.TotalBenefitsInKind);
                    }
                });
            }

            // ---- Year to date ----
            col.Item().PaddingTop(14).Column(section =>
            {
                PayrollPdfShared.SectionLabel(section, $"Year to date (through {model.PeriodLabel})");

                PayrollPdfShared.AmountRow(section, "Gross pay", model.Ytd.Gross);
                PayrollPdfShared.AmountRow(section, "Net pay", model.Ytd.Net);

                section.Item().PaddingTop(6).Table(table =>
                {
                    table.ColumnsDefinition(c =>
                    {
                        c.RelativeColumn();
                        c.ConstantColumn(70);
                        c.ConstantColumn(70);
                        c.ConstantColumn(70);
                    });

                    table.Header(h =>
                    {
                        HeaderCell(h, "");
                        HeaderCell(h, "Employee", right: true);
                        HeaderCell(h, "Employer", right: true);
                        HeaderCell(h, "Total", right: true);
                    });

                    MatrixRow(table, "EPF", model.Ytd.EpfEmployee, model.Ytd.EpfEmployer);
                    MatrixRow(table, "SOCSO", model.Ytd.SocsoEmployee, model.Ytd.SocsoEmployer);
                    MatrixRow(table, "EIS", model.Ytd.EisEmployee, model.Ytd.EisEmployer);

                    if (model.Ytd.SkbbkEmployee > 0m)
                        MatrixRow(table, "SKBBK", model.Ytd.SkbbkEmployee, 0m);

                    MatrixRow(table, "PCB", model.Ytd.Pcb, 0m);
                    MatrixRow(table, "HRDF", 0m, model.Ytd.Hrdf);
                });
            });
        });
    }

    // A bank account as its owner sees it: enough to recognise, not enough
    // to be useful to whoever picks the payslip up off a printer.
    public static string MaskedAccount(string? bankName, string? accountNumber) =>
        PayrollPdfShared.MaskedAccount(bankName, accountNumber);

    // What the employee actually loses from gross. Mirrors
    // PayslipCalculator's net-pay arithmetic exactly — the statutory items,
    // PCB, and the line-item deductions bucket (which already contains zakat
    // and CP38).
    public static decimal TotalDeductions(Payslip p) =>
        p.EpfEmployee + p.SocsoEmployee + p.EisEmployee + p.SkbbkEmployee
        + p.TotalDeductions + p.Pcb - p.PcbBorneByEmployer;

    private static void HeaderCell(TableCellDescriptor header, string text, bool right = false)
    {
        var cell = header.Cell().PaddingBottom(2)
            .BorderBottom(1).BorderColor(PayrollPdfShared.Rule);

        (right ? cell.AlignRight() : cell)
            .Text(text).FontSize(7.5f).FontColor(PayrollPdfShared.Muted);
    }

    private static void MatrixRow(TableDescriptor table, string label, decimal employee, decimal employer)
    {
        table.Cell().PaddingVertical(1.5f).Text(label).FontSize(8.5f);
        table.Cell().PaddingVertical(1.5f).AlignRight()
            .Text(PayrollPdfShared.Rm(employee)).FontSize(8.5f);
        table.Cell().PaddingVertical(1.5f).AlignRight()
            .Text(PayrollPdfShared.Rm(employer)).FontSize(8.5f);
        table.Cell().PaddingVertical(1.5f).AlignRight()
            .Text(PayrollPdfShared.Rm(employee + employer)).FontSize(8.5f).SemiBold();
    }

    // The cash lines making up the Earnings column — see
    // PayslipDisplayLines.Earnings, which the employee's on-screen payslip
    // shares. Public so the rule can be asserted directly, the way
    // TotalDeductions is — a PDF's bytes are a poor place to test what it
    // decided to print.
    public static List<(string Label, decimal Amount)> BuildEarningLines(PayslipPdfModel model) =>
        (model.EarningsByType
            ? PayslipDisplayLines.EarningsByType(model.LineItems, model.Payslip.OtPay).Totals
            : PayslipDisplayLines.Earnings(model.LineItems))
        .Select(l => (l.Label, l.Amount)).ToList();

    // The Breakdown section's groups: empty unless earnings are shown by type
    // AND Earnings itemised (its rows reconcile to gross).
    public static IReadOnlyList<PayslipDisplayLines.BreakdownGroup> BuildEarningsBreakdown(PayslipPdfModel model)
    {
        if (!model.EarningsByType) return [];
        var byType = PayslipDisplayLines.EarningsByType(model.LineItems, model.Payslip.OtPay);
        return PayslipDisplayLines.EarningsReconcile(model.Payslip, byType.Totals) ? byType.Breakdown : [];
    }

    // Each pay type's lines under its name, its total on the type's own row
    // so the section reads against the Earnings column above it.
    private static void BreakdownSection(
        IContainer container, IReadOnlyList<PayslipDisplayLines.BreakdownGroup> groups)
    {
        container.Column(section =>
        {
            PayrollPdfShared.SectionLabel(section, "Breakdown");
            foreach (var group in groups)
            {
                section.Item().PaddingTop(4).PaddingVertical(1.5f).Row(row =>
                {
                    row.RelativeItem().Text(group.Label).FontSize(8.5f).SemiBold();
                    row.ConstantItem(80).AlignRight().Text(PayrollPdfShared.Rm(group.Total)).FontSize(8.5f).SemiBold();
                });
                foreach (var line in group.Lines)
                {
                    section.Item().PaddingLeft(12).PaddingVertical(1f).Row(row =>
                    {
                        row.RelativeItem().Text(line.Label).FontSize(8.5f);
                        row.ConstantItem(80).AlignRight().Text(PayrollPdfShared.Rm(line.Amount)).FontSize(8.5f);
                    });
                }
            }
        });
    }

    // Itemise only when the rows account for gross exactly.
    public static bool EarningsReconcile(
        Entities.Payslip p, List<(string Label, decimal Amount)> lines) =>
        PayslipDisplayLines.EarningsReconcile(
            p, lines.Select(l => new PayslipDisplayLines.Line(l.Label, l.Amount)));

    // The Overtime table: multiplier, rate per hour, hours, amount — the
    // breakdown of the one "Overtime" figure in Earnings.
    private static void OvertimeTable(
        IContainer container, IReadOnlyList<PayslipDisplayLines.OvertimeRow> rows)
    {
        container.Column(section =>
        {
            PayrollPdfShared.SectionLabel(section, "Overtime");
            section.Item().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.RelativeColumn();
                    c.ConstantColumn(80);
                    c.ConstantColumn(80);
                    c.ConstantColumn(80);
                });

                table.Header(h =>
                {
                    HeaderCell(h, "");
                    HeaderCell(h, "Rate", right: true);
                    HeaderCell(h, "Hrs", right: true);
                    HeaderCell(h, "Amount", right: true);
                });

                foreach (var row in rows)
                {
                    table.Cell().PaddingVertical(1.5f).Text(row.Label).FontSize(8.5f);
                    table.Cell().PaddingVertical(1.5f).AlignRight()
                        .Text(row.Rate.ToString("N4", PdfCulture)).FontSize(8.5f);
                    table.Cell().PaddingVertical(1.5f).AlignRight()
                        .Text(row.Hours.ToString("N2", PdfCulture)).FontSize(8.5f);
                    table.Cell().PaddingVertical(1.5f).AlignRight()
                        .Text(PayrollPdfShared.Rm(row.Amount)).FontSize(8.5f);
                }
            });
        });
    }

    private static readonly System.Globalization.CultureInfo PdfCulture =
        System.Globalization.CultureInfo.InvariantCulture;
}

// Everything one payslip needs, assembled by the service so the renderer
// stays pure.
public sealed record PayslipPdfModel
{
    public required Payslip Payslip { get; init; }
    public required string OrganizationName { get; init; }
    public required string PeriodLabel { get; init; }
    public required DateTime IssueDate { get; init; }
    public required PayslipYtdSummary Ytd { get; init; }

    public IReadOnlyList<PayslipLineItem> LineItems { get; init; } = [];

    // Live identity, as with the statutory files — a corrected EPF number
    // should reach the next reprint.
    public string? IdNumber { get; init; }
    public string? EpfNumber { get; init; }
    public string? SocsoNumber { get; init; }
    public string? IncomeTaxNumber { get; init; }
    public string? BankName { get; init; }
    public string? BankAccountNumber { get; init; }
    public DateTime? JoinDate { get; init; }

    // Set while the run is not yet approved ("Draft — not yet approved"): the
    // PDF is then a watermarked preview, not a payslip.
    public string? DraftLabel { get; init; }

    // PayrollSettings.PayslipEarningsByType: one total per pay type in
    // Earnings, the lines behind each in a Breakdown section.
    public bool EarningsByType { get; init; }
}
