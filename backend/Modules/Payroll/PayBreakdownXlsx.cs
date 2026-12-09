using AltomateHR.Api.Modules.Payroll.Pdf;
using AltomateHR.Api.Modules.Teams;
using ClosedXML.Excel;

namespace AltomateHR.Api.Modules.Payroll;

// One company's pay breakdown for a run, as ABPay downloads it (ABPay zips
// every company's for a month). It used to be the payroll summary workbook's
// third sheet. One sheet:
//
//   Emp no. | Name | Nickname | IC No | Branch | HR Group | Department
//   | Bank | Bank Acc No | EPF No
//   | the pay items (PayrollSummaryBreakdown): Basic, U/L, Travelling … Total
//     Gross, then the items not in Total Gross
//   | the payroll summary's contribution columns (PayrollSummaryXlsx.Amounts,
//     less its Gross): PCB, employee EPF/SOCSO/EIS/SKBBK, Net, employer
//     EPF/SOCSO/EIS/HRDF (PCB paid by employer when any), Cost to employer
//
// Ayu Borneo's SQL report had these who-columns; here they come from:
//   Nickname    the membership's nickname (SQL NAME2)
//   Branch      the projects of the person's teams in Company Structure
//   HR Group    their work location (the profile's Location)
//   Department  their teams in Company Structure
// Someone on more than one team shows each, separated by " / ".
public static class PayBreakdownXlsx
{
    public const string ContentType =
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public const string SheetName = "Pay breakdown";

    // Row of the column headings; employee rows follow.
    public const int HeaderRow = 4;

    public static readonly IReadOnlyList<string> IdentityHeaders =
        ["Emp no.", "Name", "Nickname", "IC No", "Branch", "HR Group", "Department", "Bank", "Bank Acc No", "EPF No"];

    private const string MoneyFormat = "#,##0.00";

    private static readonly XLColor HeadFill = XLColor.FromHtml("#F1F5F9");
    private static readonly XLColor Muted = XLColor.FromHtml("#64748B");
    private static readonly XLColor Negative = XLColor.FromHtml("#BE123C");
    private static readonly XLColor NotInTotalFill = XLColor.FromHtml("#F8FAFC");

    // placements: TeamPlacement by user id (ITeamService.GetPlacementsAsync).
    public static byte[] Render(
        PayrollDocumentModel model, IReadOnlyDictionary<string, TeamPlacement> placements)
    {
        using var workbook = new XLWorkbook();
        Write(workbook.AddWorksheet(SheetName), model, placements);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    // The who-columns for one row, in IdentityHeaders order.
    public static string[] IdentityOf(
        PayrollSummaryBreakdown.Row row, IReadOnlyDictionary<string, TeamPlacement> placements)
    {
        var e = row.Employee;
        var placement = placements.GetValueOrDefault(e.Payslip.UserId);
        return
        [
            row.EmployeeNumber,
            e.EmployeeName,
            e.Nickname?.Trim() ?? string.Empty,
            e.IdNumber?.Trim() ?? string.Empty,
            placement is null ? string.Empty : string.Join(" / ", placement.Projects),
            e.Location?.Trim() ?? string.Empty,
            placement is null ? string.Empty : string.Join(" / ", placement.Teams),
            e.BankName?.Trim() ?? string.Empty,
            e.BankAccountNumber?.Trim() ?? string.Empty,
            e.EpfNumber?.Trim() ?? string.Empty,
        ];
    }

    private static void Write(
        IXLWorksheet sheet, PayrollDocumentModel model, IReadOnlyDictionary<string, TeamPlacement> placements)
    {
        var table = PayrollSummaryBreakdown.Build(model);
        var identity = IdentityHeaders;
        var first = identity.Count + 1;                  // first item column
        // The summary's Gross is left out: it is not Total Gross (see
        // PayrollSummaryBreakdown), and two grosses side by side would mislead.
        var totals = PayrollSummaryTotals.Of(table.Rows.Select(x => x.Employee.Payslip));
        var contributions = PayrollSummaryXlsx.Amounts(totals.PcbEr > 0m).Where(a => a.Header != "Gross").ToList();
        var firstContribution = identity.Count + table.Columns.Count + 1;
        var lastCol = identity.Count + table.Columns.Count + contributions.Count;
        var hasNotInTotal = table.Columns.Any(c => c.Kind == PayrollSummaryBreakdown.ColumnKind.NotInTotal);

        sheet.Cell(1, 1).Value = $"{model.OrganizationName} — pay breakdown, {model.PeriodLabel} ({model.StatusLabel})";
        sheet.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(13);
        sheet.Cell(2, 1).Value =
            "One row per employee, one column per pay item. Deductions are negative. Total Gross adds up "
            + "the money columns (not Hours)."
            + (hasNotInTotal
                ? " The grey columns after Total Gross are for information and are not part of it."
                : string.Empty)
            + " Contributions, net pay and cost to employer follow, as on the payroll summary.";
        sheet.Cell(2, 1).Style.Font.SetItalic().Font.SetFontColor(Muted);

        const int headerRow = HeaderRow;

        if (hasNotInTotal)
        {
            var cols = Enumerable.Range(0, table.Columns.Count)
                .Where(i => table.Columns[i].Kind == PayrollSummaryBreakdown.ColumnKind.NotInTotal)
                .Select(i => first + i)
                .ToList();
            var band = sheet.Range(headerRow - 1, cols.Min(), headerRow - 1, cols.Max()).Merge();
            band.Value = "NOT IN TOTAL GROSS";
            band.Style.Font.SetBold().Font.SetFontColor(Muted);
            band.Style.Fill.SetBackgroundColor(NotInTotalFill);
            band.Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center);
        }

        ContributionBand(sheet, contributions, firstContribution, headerRow - 1,
            PayrollSummaryXlsx.Band.Emp, "EMPLOYEE CONTRIBUTIONS");
        ContributionBand(sheet, contributions, firstContribution, headerRow - 1,
            PayrollSummaryXlsx.Band.Er, "EMPLOYER CONTRIBUTIONS");

        // ── Column headings ──
        for (var c = 0; c < identity.Count; c++)
            Heading(sheet.Cell(headerRow, c + 1), identity[c]);
        for (var c = 0; c < table.Columns.Count; c++)
        {
            var column = table.Columns[c];
            var cell = sheet.Cell(headerRow, first + c);
            Heading(cell, column.Header);
            cell.Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Right);
            if (column.Kind == PayrollSummaryBreakdown.ColumnKind.NotInTotal)
                cell.Style.Fill.SetBackgroundColor(NotInTotalFill).Font.SetFontColor(Muted);
        }
        for (var c = 0; c < contributions.Count; c++)
        {
            var cell = sheet.Cell(headerRow, firstContribution + c);
            Heading(cell, contributions[c].Header);
            cell.Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Right);
            if (BandFill(contributions[c].Band) is { } fill) cell.Style.Fill.SetBackgroundColor(fill);
        }

        var note = sheet.Cell(headerRow, first + table.TotalGrossIndex).CreateComment();
        note.Author = "AltomateHR";
        note.AddText(PayrollSummaryBreakdown.TotalGrossNote);
        note.Style.Size.SetWidth(40).Size.SetHeight(8);

        // ── One row per employee ──
        var r = headerRow + 1;
        foreach (var row in table.Rows)
        {
            var who = IdentityOf(row, placements);
            // Text throughout, so "00027", IC and account numbers keep their
            // leading zeros and aren't turned into numbers.
            for (var c = 0; c < who.Length; c++) sheet.Cell(r, c + 1).SetValue(who[c]);
            for (var c = 0; c < table.Columns.Count; c++)
                Amount(sheet.Cell(r, first + c), row.Values[c], table.Columns[c].Kind);
            for (var c = 0; c < contributions.Count; c++)
                Contribution(sheet.Cell(r, firstContribution + c),
                    contributions[c].Value(row.Employee.Payslip), contributions[c].Band);
            r++;
        }
        var lastEmployeeRow = r - 1;

        // ── Totals row: each column summed, as values ──
        var totalsRow = r;
        var count = table.Rows.Count;
        sheet.Cell(totalsRow, 2).Value = $"Total ({count} employee{(count == 1 ? "" : "s")})";
        for (var c = 0; c < table.Columns.Count; c++)
            Amount(sheet.Cell(totalsRow, first + c), table.Rows.Sum(x => x.Values[c]), table.Columns[c].Kind);
        for (var c = 0; c < contributions.Count; c++)
            Contribution(sheet.Cell(totalsRow, firstContribution + c),
                contributions[c].Total(totals), contributions[c].Band);
        var totalsRange = sheet.Range(totalsRow, 1, totalsRow, lastCol);
        totalsRange.Style.Font.SetBold();
        totalsRange.Style.Border.SetTopBorder(XLBorderStyleValues.Thin);
        totalsRange.Style.Border.SetBottomBorder(XLBorderStyleValues.Double);

        // Filter over the employees only, so sorting never moves the totals.
        sheet.Range(headerRow, 1, Math.Max(lastEmployeeRow, headerRow), lastCol).SetAutoFilter();
        sheet.SheetView.FreezeRows(headerRow);
        sheet.SheetView.FreezeColumns(2);

        int[] identityWidths = [11, 34, 20, 16, 14, 22, 16, 22, 18, 12];
        for (var c = 0; c < identityWidths.Length; c++) sheet.Column(c + 1).Width = identityWidths[c];
        var headingLines = 1;
        for (var c = 0; c < table.Columns.Count; c++)
        {
            var header = table.Columns[c].Header;
            var width = Math.Clamp(header.Length + 3, 12, 24);
            sheet.Column(first + c).Width = width;
            headingLines = Math.Max(headingLines, (int)Math.Ceiling((header.Length + 2) / (double)(width - 1)));
        }
        for (var c = 0; c < contributions.Count; c++)
            sheet.Column(firstContribution + c).Width = Math.Max(13, contributions[c].Header.Length + 4);
        sheet.Row(headerRow).Height = 15 * Math.Min(headingLines, 4);

        sheet.PageSetup.PageOrientation = XLPageOrientation.Landscape;
        sheet.PageSetup.FitToPages(1, 0);
        sheet.PageSetup.SetRowsToRepeatAtTop(headerRow - 1, headerRow);
    }

    // "EMPLOYEE CONTRIBUTIONS" / "EMPLOYER CONTRIBUTIONS" over their columns,
    // tinted as on the payroll summary.
    private static void ContributionBand(
        IXLWorksheet sheet,
        List<(string Header, PayrollSummaryXlsx.Band Band, Func<Entities.Payslip, decimal> Value, Func<PayrollSummaryTotals, decimal> Total)> contributions,
        int firstContribution, int row, PayrollSummaryXlsx.Band band, string label)
    {
        var cols = Enumerable.Range(0, contributions.Count)
            .Where(i => contributions[i].Band == band)
            .Select(i => firstContribution + i)
            .ToList();
        if (cols.Count == 0) return;
        var range = sheet.Range(row, cols.Min(), row, cols.Max()).Merge();
        range.Value = label;
        range.Style.Font.SetBold().Font.SetFontColor(
            band == PayrollSummaryXlsx.Band.Emp ? PayrollSummaryXlsx.EmpInk : PayrollSummaryXlsx.ErInk);
        range.Style.Fill.SetBackgroundColor(BandFill(band)!);
        range.Style.Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center);
    }

    private static XLColor? BandFill(PayrollSummaryXlsx.Band band) => band switch
    {
        PayrollSummaryXlsx.Band.Emp => PayrollSummaryXlsx.EmpFill,
        PayrollSummaryXlsx.Band.Er => PayrollSummaryXlsx.ErFill,
        _ => null,
    };

    private static void Contribution(IXLCell cell, decimal value, PayrollSummaryXlsx.Band band)
    {
        cell.Value = value;
        cell.Style.NumberFormat.Format = MoneyFormat;
        if (value < 0m) cell.Style.Font.SetFontColor(Negative);
        if (BandFill(band) is { } fill) cell.Style.Fill.SetBackgroundColor(fill);
    }

    private static void Heading(IXLCell cell, string text)
    {
        cell.Value = text;
        cell.Style.Font.SetBold();
        cell.Style.Fill.SetBackgroundColor(HeadFill);
        cell.Style.Border.SetBottomBorder(XLBorderStyleValues.Thin);
        cell.Style.Alignment.SetWrapText(true);
        cell.Style.Alignment.SetVertical(XLAlignmentVerticalValues.Center);
    }

    private static void Amount(IXLCell cell, decimal value, PayrollSummaryBreakdown.ColumnKind kind)
    {
        cell.Value = value;
        cell.Style.NumberFormat.Format = MoneyFormat;
        if (value < 0m) cell.Style.Font.SetFontColor(Negative);
        if (kind == PayrollSummaryBreakdown.ColumnKind.TotalGross) cell.Style.Font.SetBold();
        if (kind == PayrollSummaryBreakdown.ColumnKind.NotInTotal)
            cell.Style.Fill.SetBackgroundColor(NotInTotalFill);
    }
}
