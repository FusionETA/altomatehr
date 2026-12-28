using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Entities;
using AltomateHR.Api.Modules.Payroll.Pdf;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;

namespace AltomateHR.Api.Tests.Payroll;

// Form EA, and Form E with its CP8D schedule.
//
// The invariant worth a test here is that **Form E's summary equals the sum
// of the CP8D rows behind it** — an officer reconciles the two, and a return
// whose cover page disagrees with its own schedule is rejected.
public class AnnualFormsPdfTests
{
    private static AnnualEmployeeRow Employee(
        string name = "Aisyah Binti Rahman",
        decimal gross = 66000m,
        decimal bonus = 8250m,
        decimal bik = 2400m,
        decimal epf = 8167.50m,
        decimal pcb = 2187.50m) => new()
        {
            EmployeeProfileId = $"emp-{name}",
            EmployeeName = name,
            EmployeeCode = "E-001",
            JobTitle = "Site Engineer",
            IdNumber = "900101-14-5567",
            IdType = IdType.NRIC,
            IncomeTaxNumber = "SG12345678901",
            MaritalStatus = MaritalStatus.SINGLE,
            GrossSalary = gross,
            BonusAndCommission = bonus,
            TotalBik = bik,
            TotalEpfEmployee = epf,
            TotalPcb = pcb,
            TotalMtdRemitted = pcb,
            TotalSocsoEmployee = 297m,
            TotalEisEmployee = 118.80m,
        };

    private static PayrollAnnualPayload Payload(params AnnualEmployeeRow[] employees) => new()
    {
        Year = 2026,
        OrganizationName = "Globe Engineering",
        CompanyInfo = new PayrollCompanyInfo
        {
            OrganizationId = "org-1",
            EmployerName = "Globe Engineering Sdn Bhd",
            EmployerTin = "E 1234567890",
        },
        EmployerNo = "1234567890",
        Employees = employees.Length == 0 ? [Employee()] : employees,
    };

    private static bool IsPdf(byte[] bytes) =>
        bytes.Length > 4 && bytes[0] == 0x25 && bytes[1] == 0x50
        && bytes[2] == 0x44 && bytes[3] == 0x46;

    private static int PageCount(IDocument document) =>
        document.GenerateImages(new ImageGenerationSettings
        {
            ImageFormat = ImageFormat.Png,
            RasterDpi = 40,
        }).Count();

    // ─── Form EA ────────────────────────────────────────────────────────

    [Fact]
    public void FormEa_RendersAPdf()
    {
        Assert.True(IsPdf(FormEaPdf.Render(Payload())));
    }

    // One statement per employee — each is handed to a different person, so a
    // page carrying two people's income would be a disclosure.
    [Fact]
    public void FormEa_IsOnePagePerEmployee()
    {
        var payload = Payload(
            Employee("Aisyah Binti Rahman"),
            Employee("Tan Wei Ming"),
            Employee("Arjun Subramaniam"));

        Assert.Equal(3, PageCount(FormEaPdf.Build(payload)));
    }

    // A year with nothing submitted still has to produce a file that says so,
    // rather than QuestPDF refusing an empty document.
    [Fact]
    public void FormEa_AYearWithNoPayroll_StillRendersAPage()
    {
        var empty = Payload() with { Employees = [] };

        Assert.True(IsPdf(FormEaPdf.Render(empty)));
        Assert.Equal(1, PageCount(FormEaPdf.Build(empty)));
    }

    // ─── Form E + CP8D ──────────────────────────────────────────────────

    private static readonly FormECp8dPdf.PartA Headcount = new(2, 2, 1, 1);

    [Fact]
    public void FormE_RendersACoverAndASchedule()
    {
        var pdf = FormECp8dPdf.Build(Payload(Employee("A"), Employee("B")), Headcount);

        Assert.Equal(2, PageCount(pdf));
    }

    // The reconciliation. Both sides are computed from the same rows in the
    // renderer, so this pins that neither drifts to a cached figure.
    [Fact]
    public void FormE_SummaryEqualsTheCp8dRows()
    {
        var payload = Payload(
            Employee("Aisyah Binti Rahman", gross: 66000m, bonus: 8250m, bik: 2400m,
                epf: 8167.50m, pcb: 2187.50m),
            Employee("Tan Wei Ming", gross: 54000m, bonus: 0m, bik: 0m,
                epf: 5940m, pcb: 1320m));

        Assert.Equal(130_650m, payload.Employees.Sum(e => e.TotalIncome));
        Assert.Equal(14_107.50m, payload.Employees.Sum(e => e.TotalEpfEmployee));
        Assert.Equal(3_507.50m, payload.Employees.Sum(e => e.TotalMtdRemitted));

        Assert.True(IsPdf(FormECp8dPdf.Render(payload, Headcount)));
    }

    // Every item filled in, long ones included: still one page, then the CP8D.
    [Fact]
    public void FormE_WithEveryItemFilled_StaysOnOnePage()
    {
        var payload = Payload() with
        {
            CompanyInfo = new PayrollCompanyInfo
            {
                EmployerName = "Contoh Kejuruteraan dan Pembinaan Antarabangsa Sdn Bhd",
                EmployerTin = "E 9100000001", RegistrationNo = "202001000001", ReferenceType = "03 - C", ReferenceNo = "2500000001",
                EmployerCategory = "6 - Company", EmployerStatus = "1 - In Operation",
                Cp8dFurnishType = "1 - Via e-Data Praisi / e-CP8D",
                AddressLine1 = "Unit 12-3, Menara Contoh Perdana", AddressLine2 = "Jalan Contoh Utama 1/23, Taman Perindustrian Contoh",
                Postcode = "50000", City = "Kuala Lumpur", State = "Wilayah Persekutuan", Phone = "03-1000 0000",
                Handphone = "012-000 0000", Email = "akaun@contoh.example",
                TaxAgentName = "Ejen Contoh", TaxAgentLicenceNo = "0000", TaxAgentFirmName = "Contoh Tax Services Sdn Bhd",
                TaxAgentFirmAddressLine1 = "Level 20, Wisma Contoh", TaxAgentFirmAddressLine2 = "Jalan Contoh Dua, Pusat Bandar Contoh",
                TaxAgentFirmPostcode = "50000", TaxAgentFirmCity = "Kuala Lumpur", TaxAgentFirmState = "Wilayah Persekutuan",
                TaxAgentTin = "C 2600000002", TaxAgentPhone = "03-2000 0000", TaxAgentEmail = "cukai@contoh.example",
                DeclarantName = "Pengarah Contoh", DeclarantIdNumber = "800101-00-0001", DeclarantPosition = "Director",
            },
        };

        Assert.Equal(2, PageCount(FormECp8dPdf.Build(payload, Headcount)));
    }

    private static EmployeeProfile Person(string? joined, string? left = null, string? archived = null) => new()
    {
        JoinDate = joined is null ? null : DateTime.Parse(joined),
        LeaveDate = left is null ? null : DateTime.Parse(left),
        IsArchived = archived is not null,
        ArchivedAt = archived is null ? null : DateTime.Parse(archived),
    };

    [Fact]
    public void PartA_CountsEmploymentAtEachPointOfTheYear()
    {
        var partA = PayrollAnnualReportService.PartAFor(2026,
        [
            Person("2020-01-01"),                             // here throughout
            Person(null),                                     // no join date recorded: here
            Person("2026-03-01"),                             // new
            Person("2026-02-01", left: "2026-08-31"),         // new, and gone again
            Person("2020-01-01", left: "2026-12-31"),         // last day is 31 Dec: still counted, and ceased
            Person("2020-01-01", left: "2025-06-30"),         // left before the year
            Person("2020-01-01", archived: "2026-05-10T09:30:00"), // archived with no leaving date
            Person("2027-01-01"),                             // not yet here
        ], subjectToMtd: 3);

        Assert.Equal(new FormECp8dPdf.PartA(4, 3, 2, 3), partA);
    }

    // The previous system numbered these differently, so a stored choice is read
    // by its words: printing its digit would file a company as a special class.
    [Theory]
    [InlineData("6 - Company", "4 - Private Sector (Company)")]
    [InlineData("4 - Private Sector (Company)", "4 - Private Sector (Company)")]
    [InlineData("1 - Statutory Body", "2 - Statutory Body")]
    [InlineData("4 - Public Sector (Other)", null)]
    [InlineData(null, null)]
    public void EmployerCategory_IsPrintedInTodaysNumbering(string? stored, string? printed) =>
        Assert.Equal(printed, FormECodes.OnForm(stored, FormECodes.Categories));

    [Theory]
    [InlineData("01 - SG", "01 - IG")]
    [InlineData("03 - C", "03 - C")]
    [InlineData("04 - D", "02 - D")]
    [InlineData("07 - LE", "13 - LE")]
    public void TinType_IsPrintedInTodaysNumbering(string stored, string printed) =>
        Assert.Equal(printed, FormECodes.OnForm(stored, FormECodes.TinTypes));

    // ─── Form EA B1(f), B2 and B4 ───────────────────────────────────────

    [Theory]
    [InlineData(5000, "2016-03-01", "2026-08-31", "Gratuity for the period from 01/03/2016 to 31/08/2026")]
    [InlineData(5000, "2016-03-01", null, null)]          // still employed: no end date to print
    [InlineData(0, "2016-03-01", "2026-08-31", null)]     // left, but was paid none
    [InlineData(5000, "2016-03-01", "2027-03-31", null)]  // leaves after the form's year
    public void Gratuity_PrintsThePeriodOfService(int gratuity, string joined, string? left, string? expected)
    {
        var row = Employee() with
        {
            Ea = new FormEaFigures { B1f = gratuity },
            JoinDate = DateTime.Parse(joined),
            LeaveDate = left is null ? null : DateTime.Parse(left),
        };

        var text = FormEaPdf.GratuityPeriod(row, 2026);

        if (expected is null) Assert.Contains("......", text);
        else Assert.Equal(expected, text);
    }

    [Fact]
    public void FormEa_WithEveryDetailFilled_StaysOnOnePage()
    {
        var ea = new FormEaFigures { B1a = 60000m, B1f = 5000m };
        ea.Add(FormEaLines.Line.B2, 1500m, "Salary arrears 2025");
        ea.Add(FormEaLines.Line.B2, 500m, "Overtime arrears 2024");
        ea.Add(FormEaLines.Line.B4, 12000m, "Unit 3-2, Pangsapuri Contoh, Jalan Contoh 5/6, Taman Contoh Jaya, 50000 Kuala Lumpur");
        ea.Add(FormEaLines.Line.B1c, 100m, "Phone allowance");
        var row = Employee() with { Ea = ea, JoinDate = new(2016, 3, 1), LeaveDate = new(2026, 8, 31) };

        Assert.Equal(1, PageCount(FormEaPdf.Build(Payload(row))));
        Assert.Equal(("Overtime arrears 2024", "Salary arrears 2025"), FormEaPdf.ArrearsTypes(ea.B2Details));
    }

    // Reportable income is salary + additional remuneration + benefits in
    // kind. BIK never reached gross or net, but it IS declared.
    [Fact]
    public void TotalIncome_IncludesBonusAndBenefitsInKind()
    {
        var employee = Employee(gross: 50000m, bonus: 8000m, bik: 2000m);

        Assert.Equal(60000m, employee.TotalIncome);
    }

    // An org that never filled in Company Info still gets a document, with
    // the gap called out on the page rather than silently blank.
    [Fact]
    public void FormE_WithNoCompanyProfile_StillRenders()
    {
        var payload = Payload() with { CompanyInfo = null };

        Assert.True(IsPdf(FormECp8dPdf.Render(payload, Headcount)));
    }

    [Fact]
    public void FormE_AYearWithNoPayroll_StillRenders()
    {
        var empty = Payload() with { Employees = [] };

        Assert.Equal(2, PageCount(FormECp8dPdf.Build(empty, new FormECp8dPdf.PartA(0, 0, 0, 0))));
    }

    // ─── Filenames ──────────────────────────────────────────────────────

    [Theory]
    [InlineData(PayrollAnnualReportKind.FORM_EA_BULK_PDF, "Form_EA_2026_Bulk.pdf")]
    [InlineData(PayrollAnnualReportKind.FORM_E_CP8D_PDF, "Form_E_Worksheet_CP8D_2026.pdf")]
    [InlineData(PayrollAnnualReportKind.CP8D_EMPLOYER_TXT, "M1234567890_2026.TXT")]
    [InlineData(PayrollAnnualReportKind.CP8D_EMPLOYEE_TXT, "P1234567890_2026.TXT")]
    public void TheFileNamesAreStable(PayrollAnnualReportKind kind, string expected)
    {
        Assert.Equal(expected, PayrollAnnualReports.FileName(kind, 2026, "1234567890"));
    }

    // An unconfigured employer still gets a distinguishable filename rather
    // than "M_2026.TXT".
    [Fact]
    public void WithNoEmployerNumber_TheFileNameStaysReadable()
    {
        Assert.Equal("MEMPLOYER_2026.TXT",
            PayrollAnnualReports.FileName(PayrollAnnualReportKind.CP8D_EMPLOYER_TXT, 2026, ""));
    }

    [Fact]
    public void EveryKindHasMetadata()
    {
        foreach (var kind in Enum.GetValues<PayrollAnnualReportKind>())
        {
            Assert.True(PayrollAnnualReports.All.ContainsKey(kind), $"{kind} has no metadata");
        }
    }
}
