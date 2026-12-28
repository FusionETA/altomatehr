using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace AltomateHR.Api.Modules.Payroll.Pdf;

// A worksheet for Form E (C.P.8 - Pin. 2025) — the employer's own annual return
// — with the CP8D schedule of per-employee particulars behind it.
//
// Form E can only be filed online (e-E), so this is not drawn as the form: it
// lists every item under LHDN's own number and wording, ready to be typed in.
// What payroll doesn't hold is on the list too, marked as such, so nothing on
// the return is met there for the first time.
//
// The two belong in one document because they are filed together and their
// totals have to agree. Computing the totals from the rows shown, rather than
// from a stored figure, is what keeps that true.
public static class FormECp8dPdf
{
    public const string ContentType = "application/pdf";

    // The Part A headcounts. Passed in rather than derived because they are
    // about EMPLOYMENT at points in the year, not about payslips — someone
    // who joined in December and was not paid until January still counts.
    public sealed record PartA(
        int HeadcountAtYearEnd, int HeadcountSubjectToMtd, int NewEmployees, int CeasedEmployees);

    public static byte[] Render(PayrollAnnualPayload payload, PartA partA) =>
        Build(payload, partA).GeneratePdf();

    public static IDocument Build(PayrollAnnualPayload payload, PartA partA) =>
        Document.Create(doc =>
        {
            doc.Page(page =>
            {
                PayrollPdfShared.Frame(page);
                page.Header().Element(c => Title(c, $"FORM E {payload.Year} WORKSHEET",
                    "RETURN FORM OF EMPLOYER · C.P.8 (PIN. 2025) ITEM NUMBERS"));
                page.Content().Element(c => FormE(c, payload, partA));
                page.Footer().Element(c => PayrollPdfShared.Footer(
                    c, $"Form E worksheet · {payload.Year} · {FormEaPdf.EmployerName(payload)}"));
            });

            doc.Page(page =>
            {
                // Landscape: the schedule is seven columns wide and squeezing
                // a name and two identifiers into a portrait page truncates
                // exactly the fields LHDN matches on.
                page.Size(PageSizes.A4.Landscape());
                page.MarginVertical(30);
                page.MarginHorizontal(30);
                page.DefaultTextStyle(t => t
                    .FontFamily(PdfFont.Family).FontSize(8).FontColor(PayrollPdfShared.Ink));

                page.Header().Element(c => Title(c, "CP8D",
                    $"EMPLOYEES' PARTICULARS · YEAR {payload.Year}"));
                page.Content().Element(c => Cp8dTable(c, payload));
                page.Footer().Element(c => PayrollPdfShared.Footer(
                    c, $"CP8D · {payload.Year} · {FormEaPdf.EmployerName(payload)}"));
            });
        });

    private static void Title(IContainer container, string title, string subtitle) =>
        container.PaddingBottom(8).BorderBottom(1.5f).BorderColor(PayrollPdfShared.Accent)
            .PaddingBottom(6).Column(column =>
            {
                column.Item().Text(title).FontSize(16).Bold();
                column.Item().Text(subtitle).FontSize(8.5f).FontColor(PayrollPdfShared.Muted);
            });

    private static void FormE(IContainer container, PayrollAnnualPayload payload, PartA partA) =>
        container.PaddingTop(8).Column(column =>
        {
            var info = payload.CompanyInfo;

            column.Item().Background(PayrollPdfShared.PanelBg).Padding(6).Text(
                    "A worksheet, not the return. LHDN takes Form E through e-Filing (e-E) only: type each item below "
                    + "into the same-numbered box on MyTax. \"Not set\" means Payroll Settings has no value for it.")
                .FontSize(8);

            Section(column, "Basic particulars");
            Field(column, "1", "Name of employer as registered", FormEaPdf.EmployerName(payload));
            Field(column, "2", "Employer's TIN (E)", info?.EmployerTin);
            Field(column, "3", "Category of employer", FormECodes.OnForm(info?.EmployerCategory, FormECodes.Categories));
            Field(column, "4", "Status of employer", FormECodes.OnForm(info?.EmployerStatus, FormECodes.Statuses));
            Field(column, "5", "Tax Identification No. (TIN)", Tin(info));
            Field(column, "6", "Identification no.", null, OnlyForAnIndividual);
            Field(column, "7", "Passport no.", null, OnlyForAnIndividual);
            Field(column, "8", "Registration no. with SSM or others", info?.RegistrationNo);
            Field(column, "9", "Correspondence address", Address(payload));
            Field(column, "10", "Telephone no.", info?.Phone);
            Field(column, "11", "Handphone no.", info?.Handphone);
            Field(column, "12", "E-mail", info?.Email);
            Field(column, "13", "Furnish of C.P.8D", FormECodes.OnForm(info?.Cp8dFurnishType, FormECodes.Cp8dFurnishing));

            Section(column, $"Part A: Number of employees for the year ended 31 December {payload.Year}");
            Field(column, "A1", $"Number of employees as at 31/12/{payload.Year}", Count(partA.HeadcountAtYearEnd));
            Field(column, "A2", "Number of employees subjected to MTD", Count(partA.HeadcountSubjectToMtd));
            Field(column, "A3", "Number of new employees", Count(partA.NewEmployees));
            Field(column, "A4", "Number of employees who ceased employment / died", Count(partA.CeasedEmployees));
            Field(column, "A5", "Number of employees who ceased employment and left Malaysia", null, NotRecorded);
            Field(column, "A6", "Reported to LHDNM (if A5 is applicable)", null, NotRecorded);

            Section(column, "Part B: Particulars of tax agent who completes this return form");
            // A company filing for itself leaves Part B empty, so say that once
            // rather than calling seven boxes "not set".
            if (!HasAgent(info))
            {
                column.Item().Text("No tax agent in Payroll Settings: leave Part B blank if you file it yourselves.")
                    .FontSize(8).FontColor(PayrollPdfShared.Muted);
            }
            else
            {
                Field(column, "B1", "Name of tax agent", info!.TaxAgentName);
                Field(column, "B2", "Tax agent's approval no.", info.TaxAgentLicenceNo);
                Field(column, "B3", "Name of firm", info.TaxAgentFirmName);
                Field(column, "B4", "Address of firm", Joined(info.TaxAgentFirmAddressLine1, info.TaxAgentFirmAddressLine2,
                    Spaced(info.TaxAgentFirmPostcode, info.TaxAgentFirmCity), info.TaxAgentFirmState));
                Field(column, "B5", "Tax Identification No. (TIN) of firm", info.TaxAgentTin);
                Field(column, "B6", "Telephone no. of firm", info.TaxAgentPhone);
                Field(column, "B7", "E-mail of firm", info.TaxAgentEmail);
            }

            Section(column, "Part C: Declaration");
            Field(column, "", "Name", info?.DeclarantName);
            Field(column, "", "Identification / Passport no.", info?.DeclarantIdNumber);
            Field(column, "", "Designation", info?.DeclarantPosition);

            // Not items of Form E: a check that what is typed agrees with the
            // C.P.8D. Summed from the rows on the next page, never from a cached
            // figure — the two have to reconcile or the return is rejected.
            Section(column, "For checking against the C.P.8D (not on Form E)");
            Total(column, "Total gross remuneration (incl. bonus and BIK)",
                payload.Employees.Sum(e => e.TotalIncome));
            Total(column, "Total EPF (employee share)",
                payload.Employees.Sum(e => e.TotalEpfEmployee));
            Total(column, "Total PCB / MTD", payload.Employees.Sum(e => e.TotalMtdRemitted));

            var count = payload.Employees.Count;
            column.Item().PaddingTop(6).Text(
                    count == 0
                        ? $"No payroll was submitted for {payload.Year}, so the CP8D schedule is empty."
                        : $"The CP8D schedule of {count} employee{(count == 1 ? "" : "s")} follows.")
                .FontSize(8).FontColor(PayrollPdfShared.Muted);
        });

    private const string OnlyForAnIndividual = "Only if the employer is an individual";
    private const string NotRecorded = "Not recorded in payroll: fill in yourself";

    private static string Count(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static bool HasAgent(Entities.PayrollCompanyInfo? info) => info is not null && new[]
    {
        info.TaxAgentName, info.TaxAgentLicenceNo, info.TaxAgentFirmName, info.TaxAgentTin,
        info.TaxAgentPhone, info.TaxAgentEmail,
    }.Any(v => !string.IsNullOrWhiteSpace(v));

    // Item 5 is a code for the kind of taxpayer, then the number.
    private static string? Tin(Entities.PayrollCompanyInfo? info)
    {
        if (string.IsNullOrWhiteSpace(info?.ReferenceNo)) return null;
        var type = FormECodes.OnForm(info.ReferenceType, FormECodes.TinTypes);
        return type is null ? info.ReferenceNo : $"{type}  {info.ReferenceNo}";
    }

    private static string Joined(params string?[] parts) =>
        string.Join(", ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    private static string Spaced(params string?[] parts) =>
        string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    private static void Cp8dTable(IContainer container, PayrollAnnualPayload payload) =>
        container.PaddingTop(8).Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                c.ConstantColumn(28);    // no
                c.RelativeColumn(3);     // name
                c.ConstantColumn(90);    // income tax no
                c.ConstantColumn(90);    // ic
                c.ConstantColumn(40);    // category
                c.ConstantColumn(80);    // gross
                c.ConstantColumn(80);    // epf
                c.ConstantColumn(80);    // pcb
            });

            table.Header(header =>
            {
                HeaderCell(header, "No");
                HeaderCell(header, "Name");
                HeaderCell(header, "Income tax no.");
                HeaderCell(header, "IC no.");
                HeaderCell(header, "Cat");
                HeaderCell(header, "Gross", right: true);
                HeaderCell(header, "EPF", right: true);
                HeaderCell(header, "MTD", right: true);
            });

            var index = 1;
            foreach (var e in payload.Employees)
            {
                Cell(table, index++.ToString());
                Cell(table, e.EmployeeName);
                Cell(table, Dash(e.IncomeTaxNumber));
                Cell(table, Dash(e.IdNumber));
                Cell(table, PayrollAnnualReports.TaxCategory(
                    e.MaritalStatus, e.SpouseWorking, e.QualifyingChildren));
                Cell(table, PayrollPdfShared.Rm(e.TotalIncome), right: true);
                Cell(table, PayrollPdfShared.Rm(e.TotalEpfEmployee), right: true);
                Cell(table, PayrollPdfShared.Rm(e.TotalMtdRemitted), right: true);
            }

            if (payload.Employees.Count == 0) return;

            // The same totals as the worksheet's check on the previous page.
            TotalCell(table, string.Empty);
            TotalCell(table, "Total");
            TotalCell(table, string.Empty);
            TotalCell(table, string.Empty);
            TotalCell(table, string.Empty);
            TotalCell(table, PayrollPdfShared.Rm(payload.Employees.Sum(e => e.TotalIncome)), true);
            TotalCell(table, PayrollPdfShared.Rm(payload.Employees.Sum(e => e.TotalEpfEmployee)), true);
            TotalCell(table, PayrollPdfShared.Rm(payload.Employees.Sum(e => e.TotalMtdRemitted)), true);
        });

    private static void HeaderCell(TableCellDescriptor header, string text, bool right = false)
    {
        var cell = header.Cell().BorderBottom(1).BorderColor(PayrollPdfShared.Accent)
            .PaddingVertical(3).PaddingHorizontal(2);

        (right ? cell.AlignRight() : cell).Text(text).FontSize(7.5f).SemiBold();
    }

    private static void Cell(TableDescriptor table, string text, bool right = false)
    {
        var cell = table.Cell().BorderBottom(0.25f).BorderColor(PayrollPdfShared.Rule)
            .PaddingVertical(2.5f).PaddingHorizontal(2);

        (right ? cell.AlignRight() : cell).Text(text).FontSize(7.5f);
    }

    private static void TotalCell(TableDescriptor table, string text, bool right = false)
    {
        var cell = table.Cell().BorderTop(1).BorderColor(PayrollPdfShared.Accent)
            .PaddingVertical(3).PaddingHorizontal(2);

        (right ? cell.AlignRight() : cell).Text(text).FontSize(8).Bold();
    }

    private static string Dash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value;

    private static string Address(PayrollAnnualPayload payload)
    {
        var info = payload.CompanyInfo;
        return info is null ? string.Empty : Joined(
            info.AddressLine1, info.AddressLine2, Spaced(info.Postcode, info.City), info.State, info.Country);
    }

    private static void Section(ColumnDescriptor column, string text) =>
        column.Item().PaddingTop(8).PaddingBottom(2).Text(text).FontSize(9).Bold();

    // `missing` is what to say when there is no value: that the settings lack
    // it, unless the item is one payroll never holds.
    private static void Field(
        ColumnDescriptor column, string number, string label, string? value, string missing = "Not set") =>
        column.Item().PaddingVertical(1).BorderBottom(0.25f).BorderColor(PayrollPdfShared.Rule)
            .PaddingBottom(1).Row(row =>
            {
                var blank = string.IsNullOrWhiteSpace(value);
                row.ConstantItem(24).Text(number).FontSize(8).SemiBold();
                row.RelativeItem().Text(label).FontSize(8).FontColor(PayrollPdfShared.Muted);
                row.ConstantItem(270).AlignRight().Text(blank ? missing : value).FontSize(8)
                    .FontColor(blank ? PayrollPdfShared.Muted : PayrollPdfShared.Ink);
            });

    private static void Total(ColumnDescriptor column, string label, decimal amount) =>
        column.Item().PaddingVertical(1).BorderBottom(0.25f).BorderColor(PayrollPdfShared.Rule)
            .PaddingBottom(1).Row(row =>
            {
                row.RelativeItem().Text(label).FontSize(8).SemiBold();
                row.ConstantItem(110).AlignRight()
                    .Text(PayrollPdfShared.Rm(amount)).FontSize(8).Bold();
            });
}
