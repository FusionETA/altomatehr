using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Tests.Payroll;

// The monthly submission files.
//
// KWSP, PERKESO and LHDN parse these by BYTE POSITION. A field one character
// short shifts every column after it, and the file is either rejected or —
// far worse — silently misread into the wrong employee's account. So the
// assertions here are on exact widths and exact slices, not on "contains".
public class StatutoryFileTests
{
    // ─── Fixtures ───────────────────────────────────────────────────────

    private static PayrollCompanyInfo CompanyInfo() => new()
    {
        OrganizationId = "org-1",
        EmployerName = "Globe Engineering Sdn Bhd",
        // Not "E1234567890": that is the counting sequence, which the renderer
        // now refuses as a placeholder — LHDN rejected a real submission on
        // exactly that value.
        EmployerTin = "E6034866703",
        RegistrationNo = "202001012345",
        PerkesoEmployerCode = "A1234567890",
    };

    private static Payslip Payslip(
        decimal gross = 5000m,
        decimal? epfWage = 5000m,
        decimal? socsoWage = 5000m,
        decimal epfEmployee = 550m,
        decimal epfEmployer = 650m,
        decimal socsoEmployee = 24.75m,
        decimal socsoEmployer = 86.65m,
        decimal eisEmployee = 9.90m,
        decimal eisEmployer = 9.90m,
        decimal skbbk = 0m,
        decimal pcb = 110m,
        decimal cp38 = 0m,
        decimal voluntaryPcb = 0m,
        string name = "Aisyah Binti Rahman") => new()
    {
        OrganizationId = "org-1",
        PayrollRunId = "run-1",
        EmployeeProfileId = "emp-1",
        UserId = "usr-1",
        SnapshotName = name,
        GrossPay = gross,
        EpfWage = epfWage,
        SocsoWage = socsoWage,
        EpfEmployee = epfEmployee,
        EpfEmployer = epfEmployer,
        SocsoEmployee = socsoEmployee,
        SocsoEmployer = socsoEmployer,
        EisEmployee = eisEmployee,
        EisEmployer = eisEmployer,
        SkbbkEmployee = skbbk,
        Pcb = pcb,
        Cp38 = cp38,
        VoluntaryPcb = voluntaryPcb,
    };

    private static StatutoryEmployeeRow Row(
        Payslip? payslip = null,
        string name = "Aisyah Binti Rahman",
        string employeeCode = "E-001",
        string? idNumber = "900101-14-5567",
        string? epfNumber = "12345678",
        string? socsoNumber = null,
        string? ssfwNumber = null,
        string? incomeTaxNumber = "SG12345678900",
        string? nationality = "Malaysian",
        bool hasPr = false,
        Gender? gender = Gender.FEMALE,
        MaritalStatus? maritalStatus = MaritalStatus.SINGLE,
        IdType? idType = null) => new()
    {
        Payslip = payslip ?? Payslip(name: name),
        EmployeeName = name,
        EmployeeCode = employeeCode,
        IdNumber = idNumber,
        EpfNumber = epfNumber,
        SocsoNumber = socsoNumber,
        SsfwNumber = ssfwNumber,
        IncomeTaxNumber = incomeTaxNumber,
        Nationality = nationality,
        IdType = idType,
        HasPr = hasPr,
        Gender = gender,
        MaritalStatus = maritalStatus,
    };

    private static StatutoryRunPayload Payload(
        IEnumerable<StatutoryEmployeeRow>? rows = null,
        PayrollCompanyInfo? companyInfo = null,
        int year = 2026,
        int month = 3) => new()
    {
        Run = new PayrollRun
        {
            Id = "run-1",
            OrganizationId = "org-1",
            PeriodYear = year,
            PeriodMonth = month,
        },
        CompanyInfo = companyInfo ?? CompanyInfo(),
        Rows = rows?.ToList() ?? [Row()],
    };

    private static string[] Lines(StatutoryFileResult result)
    {
        Assert.True(result.Ok, result.Error);
        return System.Text.Encoding.UTF8.GetString(result.Content!)
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
    }

    // ─── EPF CSV ────────────────────────────────────────────────────────

    // Only names the file.
    private static readonly DateOnly GeneratedOn = new(2026, 4, 5);

    // {DDMMYYYY generated}-EPF_iAkaun-{YYYY}_{MM}.csv, as before.
    [Fact]
    public void EpfCsv_IsNamedAsThePreviousSystemNamedIt()
    {
        Assert.Equal("05042026-EPF_iAkaun-2026_03.csv",
            EpfContributionCsv.Render(Payload(), GeneratedOn).FileName);
    }

    [Fact]
    public void EpfCsv_WritesTheHeaderAndOneRowPerContributingEmployee()
    {
        var lines = Lines(EpfContributionCsv.Render(Payload(), GeneratedOn));

        Assert.Equal(
            "Member EPF No.,Member IC No.,Member Name,Member Wage,"
            + "Employer Contribution Amount,Member Contribution Amount",
            lines[0]);

        // Contributions are WHOLE ringgit — KWSP's Third Schedule already
        // rounded them up, so the file must not re-decimalise them.
        Assert.Equal("12345678,900101145567,Aisyah Binti Rahman,5000.00,650,550", lines[1]);
    }

    // Member Wage is the wage EPF was worked out on. Gross carries reimbursed
    // claims (and OT), which aren't EPF wages — RM 8,993.72 gross against
    // contributions worked out on RM 8,300 was the reported file.
    [Fact]
    public void EpfCsv_MemberWageIsTheEpfWageNotGross()
    {
        var lines = Lines(EpfContributionCsv.Render(Payload([
            Row(payslip: Payslip(gross: 8993.72m, epfWage: 8300m, epfEmployee: 913m, epfEmployer: 996m)),
        ]), GeneratedOn));

        Assert.Equal("12345678,900101145567,Aisyah Binti Rahman,8300.00,996,913", lines[1]);
    }

    // A payslip generated before the EPF wage was stored has it rebuilt from
    // its line items: basic + EPF-able allowances; the claim and the non-EPF
    // allowance stay out.
    [Fact]
    public void EpfCsv_RebuildsTheWageForAPayslipThatPredatesIt()
    {
        var payslip = Payslip(gross: 8993.72m, epfWage: null, epfEmployee: 913m, epfEmployer: 996m);
        payslip.ProratedPay = 8000m;

        PayslipLineItem Line(PayslipLineKind kind, decimal amount, string? category, bool epf) => new()
        {
            PayslipId = payslip.Id, Kind = kind, Label = "x", Amount = amount,
            Category = category, SubjectToEpf = epf,
        };

        var lineItems = new Dictionary<string, IReadOnlyList<PayslipLineItem>>
        {
            [payslip.Id] =
            [
                Line(PayslipLineKind.ALLOWANCE, 300m, PayrollAdjustmentCategories.AllowanceStandard, true),
                Line(PayslipLineKind.ALLOWANCE, 500m, PayrollAdjustmentCategories.AllowanceTravelOfficial, false),
                Line(PayslipLineKind.REIMBURSEMENT, 193.72m, null, false),
            ],
        };

        var lines = Lines(EpfContributionCsv.Render(Payload([Row(payslip: payslip)]), GeneratedOn, lineItems));

        Assert.Equal("12345678,900101145567,Aisyah Binti Rahman,8300.00,996,913", lines[1]);
    }

    // i-Akaun rejects a row with no EPF number, so the file omits it rather
    // than shipping something that fails on upload.
    [Fact]
    public void EpfCsv_OmitsEmployeesWithNoEpfNumber()
    {
        var lines = Lines(EpfContributionCsv.Render(Payload([
            Row(name: "Has EPF"),
            Row(name: "No EPF", epfNumber: null),
        ]), GeneratedOn));

        Assert.Equal(2, lines.Length);          // header + one row
        Assert.Contains("Has EPF", lines[1]);
    }

    // KWSP refuses the whole file over one non-numeric EPF number, so the
    // download names who, instead of handing over a file that will bounce.
    [Fact]
    public void EpfCsv_IsRefusedWhileSomeoneInItHasANonDigitEpfNumber()
    {
        var result = EpfContributionCsv.Render(Payload([
            Row(name: "Has EPF"),
            Row(name: "Hindun", epfNumber: "XXXXXX"),
        ]), GeneratedOn);

        Assert.False(result.Ok);
        Assert.Contains("Hindun (\"XXXXXX\")", result.Error!);
        Assert.DoesNotContain("Has EPF", result.Error!);
    }

    // Someone with nothing to remit isn't in the file, so their number can't
    // make KWSP refuse it.
    [Fact]
    public void EpfCsv_IgnoresABadNumberOnSomeoneNotInTheFile()
    {
        var result = EpfContributionCsv.Render(Payload([
            Row(name: "Has EPF"),
            Row(name: "EIS only", epfNumber: "N/A", payslip: Payslip(epfEmployee: 0m, epfEmployer: 0m)),
        ]), GeneratedOn);

        Assert.True(result.Ok, result.Error);
    }

    // A foreigner on EIS only, or an archived stub — nothing to remit.
    [Fact]
    public void EpfCsv_OmitsEmployeesWithNothingToContribute()
    {
        var lines = Lines(EpfContributionCsv.Render(Payload([
            Row(name: "Zero", payslip: Payslip(epfEmployee: 0m, epfEmployer: 0m)),
        ]), GeneratedOn));

        Assert.Single(lines);                   // header only
    }

    // Written as stored, as the previous system wrote it.
    [Fact]
    public void EpfCsv_WritesTheEpfNumberUntrimmed()
    {
        var payload = Payload([Row(epfNumber: " 12345678")]);

        var row = Lines(EpfContributionCsv.Render(payload, GeneratedOn))[1];

        Assert.StartsWith(" 12345678,", row);
    }

    [Fact]
    public void EpfCsv_QuotesOnlyTheFieldsThatNeedIt()
    {
        var lines = Lines(EpfContributionCsv.Render(Payload([
            Row(name: "Rahman, Aisyah"),
        ]), GeneratedOn));

        Assert.Contains("\"Rahman, Aisyah\"", lines[1]);
    }

    // ─── PERKESO SOCSO / EIS / SKBBK TXT ────────────────────────────────

    [Fact]
    public void PerkesoTxt_LaysEveryFieldOutAtItsSpecifiedPosition()
    {
        var line = Assert.Single(Lines(PerkesoContributionTxt.Render(Payload(), PerkesoLayout.SocsoEis)));

        Assert.Equal(278, line.Length);

        // Positions from the ASSIST spec, 1-indexed inclusive.
        Assert.Equal("A1234567890 ", line[0..12]);       // 001-012 employer code
        Assert.Equal("202001012345        ", line[12..32]);  // 013-032 MyCoID
        Assert.Equal("900101145567", line[32..44]);      // 033-044 IC, dashes stripped
        Assert.Equal("Aisyah Binti Rahman", line[44..63].TrimEnd());  // 045-194 name
        Assert.Equal("032026", line[194..200]);          // 195-200 MMYYYY
        Assert.Equal("        500000", line[200..214]);  // 201-214 salary in sen
        Assert.Equal("  8665", line[214..220]);          // 215-220 SOCSO employer
        Assert.Equal("  2475", line[220..226]);          // 221-226 SOCSO employee
        Assert.Equal("   990", line[226..232]);          // 227-232 EIS employer
        Assert.Equal("   990", line[232..238]);          // 233-238 EIS employee
    }

    // Two files, as before: the v1 layout never carries SKBBK, whatever the
    // period — those bytes are filler.
    [Fact]
    public void PerkesoTxt_SalaryIsTheSocsoWageNotGross()
    {
        // Gross 8,993.72 carries a RM 193.72 claim and a non-SOCSO allowance;
        // SOCSO/EIS were worked out on 8,300.
        var payload = Payload([Row(payslip: Payslip(gross: 8993.72m, socsoWage: 8300m))]);

        var line = Assert.Single(Lines(PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEis)));

        Assert.Equal("        830000", line[200..214]);
    }

    // A payslip generated before the SOCSO wage was stored has it rebuilt:
    // basic + overtime + SOCSO-able allowances; the claim and the non-SOCSO
    // allowance stay out.
    [Fact]
    public void PerkesoTxt_RebuildsTheSalaryForAPayslipThatPredatesIt()
    {
        var payslip = Payslip(gross: 9093.72m, socsoWage: null);
        payslip.ProratedPay = 8000m;
        payslip.OtPay = 100m;

        PayslipLineItem Line(PayslipLineKind kind, decimal amount, string? category, bool socso) => new()
        {
            PayslipId = payslip.Id, Kind = kind, Label = "x", Amount = amount,
            Category = category, SubjectToSocso = socso,
        };

        var lineItems = new Dictionary<string, IReadOnlyList<PayslipLineItem>>
        {
            [payslip.Id] =
            [
                Line(PayslipLineKind.ALLOWANCE, 300m, PayrollAdjustmentCategories.AllowanceStandard, true),
                Line(PayslipLineKind.ALLOWANCE, 500m, PayrollAdjustmentCategories.AllowanceTravelOfficial, false),
                Line(PayslipLineKind.REIMBURSEMENT, 193.72m, null, false),
            ],
        };

        foreach (var layout in new[] { PerkesoLayout.SocsoEis, PerkesoLayout.SocsoEisSkbbk })
        {
            var line = Assert.Single(Lines(PerkesoContributionTxt.Render(
                Payload([Row(payslip: payslip)]), layout, lineItems)));
            Assert.Equal("        840000", line[200..214]);
        }
    }

    [Fact]
    public void PerkesoTxt_V1LayoutLeavesTheSkbbkBytesAsFiller()
    {
        var payload = Payload([Row(payslip: Payslip(skbbk: 0.90m))], year: 2026, month: 6);

        var result = PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEis);
        var line = Assert.Single(Lines(result));

        Assert.Equal(278, line.Length);
        Assert.Equal(new string(' ', 40), line[238..278]);   // all filler
        Assert.Equal("SOCSO_EIS_062026.txt", result.FileName);
    }

    [Fact]
    public void PerkesoTxt_SkbbkLayoutWritesTheSkbbkColumn()
    {
        var payload = Payload(
            [Row(payslip: Payslip(skbbk: 0.90m))], year: 2026, month: 6);

        var result = PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEisSkbbk);
        var line = Assert.Single(Lines(result));

        Assert.Equal(278, line.Length);
        Assert.Equal("   090", line[238..244]);              // 239-244 SKBBK, in sen
        Assert.Equal(new string(' ', 34), line[244..278]);   // filler, 6 bytes shorter
        Assert.Equal("SOCSO_EIS_SKBBK_062026.txt", result.FileName);
    }

    // The two tests above each check ONE layout against the spec. This one
    // checks them against EACH OTHER: one renderer produces both files, and
    // the promise (module CLAUDE.md, "One PERKESO renderer, not two") is that
    // they cannot drift apart because there is only one code path to edit.
    // Bytes 000-238 (everything before the SKBBK column) must come out
    // byte-for-byte identical from both layouts, for every row — not just
    // "the same shape", but the same characters.
    [Fact]
    public void PerkesoTxt_V1AndV2AreByteIdenticalOutsideTheSkbbkColumn()
    {
        var payload = Payload([
            Row(name: "Aisyah Binti Rahman", payslip: Payslip(name: "Aisyah Binti Rahman", skbbk: 0.90m)),
            Row(
                name: "Muthu A/L Samy",
                idNumber: null,
                socsoNumber: "F0099887766",
                nationality: "Indian",
                payslip: Payslip(name: "Muthu A/L Samy", skbbk: 1.35m)),
        ], year: 2026, month: 6);

        var v1Lines = Lines(PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEis));
        var v2Lines = Lines(PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEisSkbbk));

        Assert.Equal(v1Lines.Length, v2Lines.Length);

        for (var i = 0; i < v1Lines.Length; i++)
        {
            Assert.Equal(278, v1Lines[i].Length);
            Assert.Equal(278, v2Lines[i].Length);
            Assert.Equal(v1Lines[i][..238], v2Lines[i][..238]);
        }
    }

    // The ASSIST parser rejects a bare "0": every money field keeps its two
    // cents digits, so a zero share is "000" and 50 sen is "050".
    [Fact]
    public void PerkesoTxt_MoneyFieldsAlwaysCarryTheirCentsDigits()
    {
        var payload = Payload([Row(payslip: Payslip(eisEmployee: 0m, eisEmployer: 0.5m))]);

        var line = Assert.Single(Lines(PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEis)));

        Assert.Equal("   050", line[226..232]);   // EIS employer
        Assert.Equal("   000", line[232..238]);   // EIS employee
    }

    // The previous system's spellings of Malaysian all route to the IC.
    [Theory]
    [InlineData("Malaysia")]
    [InlineData("MY")]
    [InlineData("Warganegara Malaysia")]
    public void PerkesoTxt_KeysEverySpellingOfMalaysianByIc(string nationality)
    {
        var payload = Payload([Row(nationality: nationality, socsoNumber: "F0099887766")]);

        var line = Assert.Single(Lines(PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEis)));

        Assert.Equal("900101145567", line[32..44]);
    }

    // Foreigners have no NRIC, so PERKESO keys them by their SOCSO number.
    [Fact]
    public void PerkesoTxt_KeysForeignersByTheirSocsoNumberRatherThanAnIc()
    {
        var payload = Payload([Row(
            nationality: "Nepalese",
            idNumber: "P1234567",
            socsoNumber: "F0099887766")]);

        var line = Assert.Single(Lines(PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEis)));

        Assert.Equal("F0099887766 ", line[32..44]);
    }

    // Null-coalescing, as the previous system chose: a SOCSO number stored as
    // an empty string is still "the SOCSO number", so the foreign-worker
    // number behind it is not reached.
    [Fact]
    public void PerkesoTxt_TakesAnEmptySocsoNumberAsThePreviousSystemDid()
    {
        var payload = Payload([Row(
            nationality: "Nepalese",
            idNumber: "P1234567",
            socsoNumber: "",
            ssfwNumber: "F0099887766")]);

        var line = Assert.Single(Lines(PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEis)));

        Assert.Equal(new string(' ', 12), line[32..44]);
    }

    // A PR is treated as local for identification even though they are not
    // Malaysian by nationality.
    [Fact]
    public void PerkesoTxt_TreatsAPermanentResidentAsLocal()
    {
        var payload = Payload([Row(nationality: "Indonesian", hasPr: true)]);

        var line = Assert.Single(Lines(PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEis)));

        Assert.Equal("900101145567", line[32..44]);
    }

    [Fact]
    public void PerkesoTxt_OmitsEmployeesWithNothingToRemit()
    {
        var payload = Payload([Row(payslip: Payslip(
            socsoEmployee: 0m, socsoEmployer: 0m,
            eisEmployee: 0m, eisEmployer: 0m, skbbk: 0m))]);

        Assert.Empty(Lines(PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEis)));
    }

    [Fact]
    public void PerkesoTxt_RefusesWithoutAnEmployerCode()
    {
        var payload = Payload(companyInfo: new PayrollCompanyInfo { OrganizationId = "org-1" });

        var result = PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEis);

        Assert.False(result.Ok);
        Assert.Contains("PERKESO Employer Code", result.Error);
    }

    // A long name must be truncated, never allowed to push the columns along.
    [Fact]
    public void PerkesoTxt_TruncatesRatherThanShiftingTheColumnsAfterAName()
    {
        var payload = Payload([Row(name: new string('X', 200))]);

        var line = Assert.Single(Lines(PerkesoContributionTxt.Render(payload, PerkesoLayout.SocsoEis)));

        Assert.Equal(278, line.Length);
        Assert.Equal("032026", line[194..200]);   // the month is still where it belongs
    }

    // ─── LHDN CP39 PCB TXT ──────────────────────────────────────────────

    // Exhibit 4's order (employer number, month, year) without its
    // underscore: the e-PCB upload accepts letters and digits only.
    [Fact]
    public void PcbTxt_IsNamedEmployerMonthYear_LettersAndDigitsOnly()
    {
        var result = PcbCp39Txt.Render(Payload());
        var employerNo = Lines(result)[0][1..11];   // the header's HQ employer number

        Assert.Equal($"{employerNo}032026.txt", result.FileName);
        Assert.Matches("^[A-Za-z0-9]+\\.txt$", result.FileName);
    }

    [Fact]
    public void PcbTxt_WritesAHeaderCarryingTheTotalsOfTheRowsBelow()
    {
        var payload = Payload([
            Row(name: "Aisyah", employeeCode: "E-001", payslip: Payslip(pcb: 110m, name: "Aisyah")),
            Row(name: "Bala", employeeCode: "E-002", payslip: Payslip(pcb: 250.55m, name: "Bala")),
        ]);

        var lines = Lines(PcbCp39Txt.Render(payload));
        var header = lines[0];

        Assert.Equal(57, header.Length);
        Assert.Equal("H", header[0..1]);
        Assert.Equal("6034866703", header[1..11]);    // 002-011 HQ number
        Assert.Equal("6034866703", header[11..21]);   // 012-021 branch number
        Assert.Equal("2026", header[21..25]);         // 022-025 year
        Assert.Equal("03", header[25..27]);           // 026-027 month
        Assert.Equal("0000036055", header[27..37]);   // 028-037 total PCB in sen
        Assert.Equal("00002", header[37..42]);        // 038-042 PCB record count
        Assert.Equal("0000000000", header[42..52]);   // 043-052 total CP38
        Assert.Equal("00000", header[52..57]);        // 053-057 CP38 count
    }

    [Fact]
    public void PcbTxt_LaysTheDetailRowOutAtItsSpecifiedPositions()
    {
        var lines = Lines(PcbCp39Txt.Render(Payload()));
        var detail = lines[1];

        Assert.Equal(136, detail.Length);
        Assert.Equal("D", detail[0..1]);
        Assert.Equal("1234567890", detail[1..11]);           // 002-011 tax ref, wife code stripped
        Assert.Equal("0", detail[11..12]);                   // 012 wife code
        Assert.Equal("Aisyah Binti Rahman", detail[12..31]); // 013-072 name
        Assert.Equal(new string(' ', 12), detail[72..84]);   // 073-084 Old IC — always blank
        Assert.Equal("900101145567", detail[84..96]);        // 085-096 New IC
        Assert.Equal(new string(' ', 12), detail[96..108]);  // 097-108 passport
        Assert.Equal("  ", detail[108..110]);                // 109-110 country — blank for a local
        Assert.Equal("00011000", detail[110..118]);          // 111-118 PCB in sen
        Assert.Equal("00000000", detail[118..126]);          // 119-126 CP38
        Assert.Equal("E-001     ", detail[126..136]);        // 127-136 employee number
    }

    // The code this was ported from wrote the New IC into the Old IC slot too,
    // filing everyone as having an old-format IC. Deliberately not reproduced.
    [Fact]
    public void PcbTxt_LeavesTheOldIcColumnBlank()
    {
        var detail = Lines(PcbCp39Txt.Render(Payload()))[1];

        Assert.Equal(new string(' ', 12), detail[72..84]);
        Assert.NotEqual(detail[72..84], detail[84..96]);
    }

    [Fact]
    public void PcbTxt_PutsAForeignerInThePassportColumnAndLeavesTheIcBlank()
    {
        var payload = Payload([Row(nationality: "Nepalese", idNumber: "P-1234567")]);

        var detail = Lines(PcbCp39Txt.Render(payload))[1];

        Assert.Equal(new string(' ', 12), detail[84..96]);   // no New IC
        Assert.Equal("P1234567    ", detail[96..108]);       // passport, separators stripped
    }

    // A married woman assessed with her husband carries a non-zero wife code,
    // taken from the tax reference when it has one.
    [Fact]
    public void PcbTxt_ReadsTheWifeCodeOffTheTaxReference()
    {
        var payload = Payload([Row(
            incomeTaxNumber: "SG12345678903",
            gender: Gender.FEMALE,
            maritalStatus: MaritalStatus.MARRIED)]);

        var detail = Lines(PcbCp39Txt.Render(payload))[1];

        Assert.Equal("1234567890", detail[1..11]);
        Assert.Equal("3", detail[11..12]);
    }

    // LHDN rejected the Aug 2026 submission with nine "Tax Identification
    // Number ... does not exist" errors: a 10-digit TIN kept all ten digits
    // and had a wife code guessed from gender APPENDED, shifting the number.
    // IG numbers are really 9-11 digits (LHDN kept the old SG/OG digits in
    // 2023), so a short one is valid and is zero-padded on the LEFT only.
    [Theory]
    [InlineData("IG2661447020", "02661447020")]   // 10 digits, married woman — no wife code guessed
    [InlineData("IG4040080091", "04040080091")]   // LHDN's own 10-digit example
    [InlineData("IG115002000", "00115002000")]    // LHDN's own 9-digit example
    [InlineData("SG 26614470 20", "02661447020")] // legacy prefix and spaces stripped
    public void PcbTxt_LeftPadsAShortTaxNumberWithoutChangingIt(string stored, string filed)
    {
        var result = PcbCp39Txt.Render(Payload([Row(
            name: "Siti",
            incomeTaxNumber: stored,
            gender: Gender.FEMALE,
            maritalStatus: MaritalStatus.MARRIED)]));

        Assert.True(result.Ok, result.Error);
        Assert.Equal(filed, Lines(result)[1][1..12]);
    }

    [Theory]
    [InlineData("IG12345678", "8-digit")]
    [InlineData("IG123456789012", "12-digit")]
    public void PcbTxt_RefusesATaxNumberThatCannotFillTheSlot(string stored, string reason)
    {
        var result = PcbCp39Txt.Render(Payload([Row(name: "Siti", incomeTaxNumber: stored)]));

        Assert.False(result.Ok);
        Assert.Contains(reason, result.Error);
        Assert.Contains("Siti", result.Error);
    }

    [Fact]
    public void PcbTxt_RefusesATaxNumberWithNonDigits()
    {
        var result = PcbCp39Txt.Render(Payload([Row(name: "Siti", incomeTaxNumber: "IG1234/56789")]));

        Assert.False(result.Ok);
        Assert.Contains("characters other than digits", result.Error);
    }

    [Fact]
    public void PcbTxt_WritesAnElevenDigitTaxNumberThrough()
    {
        var detail = Lines(PcbCp39Txt.Render(Payload([Row(
            incomeTaxNumber: "IG02661447020")])))[1];

        // Positions 2-12 are one number — no split, nothing inferred.
        Assert.Equal("02661447020", detail[1..12]);
    }

    // Record 101 of the rejected file carried "5712674" as an IC: a passport
    // with its letter stripped, taking the local branch.
    [Fact]
    public void PcbTxt_RefusesAnIcThatIsNotTwelveDigits()
    {
        var result = PcbCp39Txt.Render(Payload([Row(name: "Ravi", idNumber: "5712674")]));

        Assert.False(result.Ok);
        Assert.Contains("7-digit IC number", result.Error);
    }

    // An explicit passport must beat a stale "Malaysian" nationality, or the
    // passport's digits go out in the IC column.
    [Fact]
    public void PcbTxt_TreatsAPassportHolderAsForeignEvenWhenNationalitySaysMalaysian()
    {
        var detail = Lines(PcbCp39Txt.Render(Payload([Row(
            idNumber: "A1234567",
            nationality: "Malaysian",
            idType: IdType.PASSPORT)])))[1];

        // D(1) + TIN(11) + name(60) + oldIC(12) = 84, so the new-IC column is
        // 84..96 and the passport 96..108.
        Assert.Equal(new string(' ', 12), detail[84..96]);
        Assert.Equal("A1234567    ", detail[96..108]);
    }

    // The country code sat hard-coded blank with a TODO.
    [Fact]
    public void PcbTxt_FillsTheCountryCodeFromTheNationality()
    {
        var detail = Lines(PcbCp39Txt.Render(Payload([Row(
            idNumber: "A1234567",
            nationality: "Indonesian",
            idType: IdType.PASSPORT)])))[1];

        Assert.Equal("ID", detail[108..110]);   // LHDN positions 109-110
    }

    // A seeded demo E-number passes the "is it missing" check and is caught
    // only by LHDN — and it sits in the header, so it fails the whole file.
    [Fact]
    public void PcbTxt_RefusesAPlaceholderEmployerNumber()
    {
        var payload = Payload([Row()]);
        payload.CompanyInfo!.EmployerTin = "E1234567890";

        var result = PcbCp39Txt.Render(payload);

        Assert.False(result.Ok);
        Assert.Contains("looks like a placeholder", result.Error);
    }

    // Nine bad employees should cost one download, not nine.
    [Fact]
    public void PcbTxt_ReportsEveryUnfilableEmployeeAtOnce()
    {
        var result = PcbCp39Txt.Render(Payload([
            Row(name: "Aisyah", employeeCode: "E-001", incomeTaxNumber: null),
            Row(name: "Ravi", employeeCode: "E-002", idNumber: "5712674"),
        ]));

        Assert.False(result.Ok);
        Assert.Contains("Aisyah", result.Error);
        Assert.Contains("Ravi", result.Error);
        Assert.Contains("2 employee(s)", result.Error);
    }

    // CP38 is a court-ordered arrears instalment, filed separately from PCB.
    // A row with CP38 and no PCB still belongs in the file.
    [Fact]
    public void PcbTxt_IncludesACp38OnlyRowAndCountsItSeparately()
    {
        var payload = Payload([Row(payslip: Payslip(pcb: 0m, cp38: 300m))]);

        var lines = Lines(PcbCp39Txt.Render(payload));

        Assert.Equal(2, lines.Length);
        Assert.Equal("0000000000", lines[0][27..37]);   // no PCB
        Assert.Equal("00000", lines[0][37..42]);
        Assert.Equal("0000030000", lines[0][42..52]);   // CP38 total
        Assert.Equal("00001", lines[0][52..57]);        // CP38 count
        Assert.Equal("00030000", lines[1][118..126]);
    }

    // Additional PCB has no CP39 column of its own. The previous system filed
    // it inside the standard PCB field (pcb + voluntaryPcb), and the header
    // total follows.
    [Fact]
    public void PcbTxt_FoldsAdditionalPcbIntoThePcbField()
    {
        var payload = Payload([Row(payslip: Payslip(pcb: 110m, voluntaryPcb: 50m))]);

        var lines = Lines(PcbCp39Txt.Render(payload));

        Assert.Equal("0000016000", lines[0][27..37]);   // PCB total
        Assert.Equal("00001", lines[0][37..42]);
        Assert.Equal("0000000000", lines[0][42..52]);   // no CP38
        Assert.Equal("00016000", lines[1][110..118]);
        Assert.Equal("00000000", lines[1][118..126]);
    }

    // Someone whose only withholding is Additional PCB is still filed.
    [Fact]
    public void PcbTxt_FilesARowWhoseOnlyWithholdingIsAdditionalPcb()
    {
        var payload = Payload([Row(payslip: Payslip(pcb: 0m, voluntaryPcb: 40m))]);

        var lines = Lines(PcbCp39Txt.Render(payload));

        Assert.Equal(2, lines.Length);
        Assert.Equal("00004000", lines[1][110..118]);
    }

    // The previous system's PCB rule compared the nationality to "malaysian"
    // WITHOUT trimming, so a padded value went down the passport branch. Kept
    // so the file's bytes match what was filed before.
    [Fact]
    public void PcbTxt_ComparesTheNationalityUntrimmedAsThePreviousSystemDid()
    {
        var payload = Payload([Row(nationality: "Malaysian ", idNumber: "A1234567")]);

        var detail = Lines(PcbCp39Txt.Render(payload))[1];

        Assert.Equal(new string(' ', 12), detail[84..96]);   // no New IC
        Assert.Equal("A1234567    ", detail[96..108]);        // passport
    }

    [Fact]
    public void PcbTxt_OmitsEmployeesWithNothingWithheld()
    {
        var payload = Payload([
            Row(name: "Withheld"),
            Row(name: "Nothing", payslip: Payslip(pcb: 0m, cp38: 0m, name: "Nothing")),
        ]);

        var lines = Lines(PcbCp39Txt.Render(payload));

        Assert.Equal(2, lines.Length);
        Assert.DoesNotContain(lines, l => l.Contains("Nothing"));
    }

    // A header with a record count of 00000 and nothing below it is what
    // CIMB / e-PCB bounced as "Line 1 : Line Length is too short" and "PCB
    // total record is not valid" (AYU BORNEO (PJ), TP Nov 2026 run).
    [Fact]
    public void PcbTxt_RefusesARunWhereNobodyHasAnythingToFile()
    {
        var payload = Payload([Row(payslip: Payslip(pcb: 0m, cp38: 0m))]);

        var result = PcbCp39Txt.Render(payload);

        Assert.False(result.Ok);
        Assert.Contains("No PCB or CP38 to file", result.Error);
    }

    // CIMB's PCB upload rejects a row with both STD and CP38 at zero, so a
    // RM 0.00 row is left out and the header counts only the rows filed.
    [Fact]
    public void PcbTxt_LeavesOutAZeroAmountRow()
    {
        var payload = Payload([
            Row(name: "Withheld"),
            Row(name: "Zero this month", payslip: Payslip(pcb: 0m, name: "Zero this month")),
        ]);

        var lines = Lines(PcbCp39Txt.Render(payload));

        Assert.Equal(2, lines.Length);
        Assert.DoesNotContain(lines, l => l.Contains("Zero this month"));
        Assert.Equal("00001", lines[0][37..42]);        // one MTD record
    }

    // A new joiner whose TIN has not been issued only blocks the file if tax
    // was actually withheld from them.
    [Fact]
    public void PcbTxt_IgnoresAMissingTaxNumberOnSomeoneWithNoDeduction()
    {
        var payload = Payload([
            Row(name: "Withheld"),
            Row(name: "New joiner", incomeTaxNumber: null, payslip: Payslip(pcb: 0m, name: "New joiner")),
        ]);

        var lines = Lines(PcbCp39Txt.Render(payload));

        Assert.Equal(2, lines.Length);
        Assert.Contains("Withheld", lines[1]);
    }

    [Fact]
    public void PcbTxt_RefusesAndNamesAnEmployeeMissingATaxNumber()
    {
        var payload = Payload([Row(name: "Aisyah", employeeCode: "E-001", incomeTaxNumber: null)]);

        var result = PcbCp39Txt.Render(payload);

        Assert.False(result.Ok);
        Assert.Contains("Aisyah", result.Error);
        Assert.Contains("income tax number", result.Error);
    }

    [Fact]
    public void PcbTxt_RefusesWithoutAnEmployerNumber()
    {
        var payload = Payload(companyInfo: new PayrollCompanyInfo { OrganizationId = "org-1" });

        var result = PcbCp39Txt.Render(payload);

        Assert.False(result.Ok);
        Assert.Contains("E-number", result.Error);
    }

    // ─── CIMB CP39 PCB TXT ──────────────────────────────────────────────

    private static PayrollCompanyInfo CimbCompanyInfo(
        string? phone = "03-9133 8889", string? declarantName = "HENG TEIK KUNG") => new()
    {
        OrganizationId = "org-1",
        EmployerTin = "E9174709301",
        Phone = phone,
        DeclarantName = declarantName,
    };

    private static StatutoryEmployeeRow CimbRow(string name, string tin, string ic, decimal pcb, string code) =>
        Row(name: name, incomeTaxNumber: tin, idNumber: ic, employeeCode: code,
            payslip: Payslip(pcb: pcb, name: name));

    // The October 2026 file Ayu Borneo uploaded to CIMB BizChannel, byte for
    // byte: same detail rows as LHDN's, a 137-char header with the HQ number
    // blank and the contact phone and person at the end.
    [Fact]
    public void PcbCimbTxt_MatchesTheFileCimbAccepted()
    {
        var payload = Payload([
                CimbRow("ESTHER JOHN", "IG50096807010", "000328121878", 32.05m, "00003"),
                CimbRow("NUR SAKINAH BINTI SAIT", "IG56422707020", "970920125234", 44.15m, "00004"),
                CimbRow("NURUL FERAH AIN BINTI TUNGGI", "IG56950905100", "991220126642", 62.25m, "00009"),
                CimbRow("SHERLYN PINUS", "IG50982102020", "020802120206", 17.50m, "00007"),
                CimbRow("SYLVERTINUS MERIS", "IG28759455060", "960917126421", 15.25m, "00002"),
                CimbRow("ZICOCHITO AU", "IG50755427020", "011229120785", 102.95m, "00020"),
            ],
            companyInfo: CimbCompanyInfo(), year: 2026, month: 10);

        var expected = string.Join("\r\n",
            "H          9174709301202610000002741500006000000000000000                                        0391338889     HENG TEIK KUNG           ",
            "D50096807010ESTHER JOHN                                                             000328121878              000032050000000000003     ",
            "D56422707020NUR SAKINAH BINTI SAIT                                                  970920125234              000044150000000000004     ",
            "D56950905100NURUL FERAH AIN BINTI TUNGGI                                            991220126642              000062250000000000009     ",
            "D50982102020SHERLYN PINUS                                                           020802120206              000017500000000000007     ",
            "D28759455060SYLVERTINUS MERIS                                                       960917126421              000015250000000000002     ",
            "D50755427020ZICOCHITO AU                                                            011229120785              000102950000000000020     ",
            "");

        var result = PcbCp39Txt.RenderCimb(payload);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(result.Content!));
        Assert.Equal("CIBBMY_IRB_CP39_9174709301102026.txt", result.FileName);
    }

    // Same rows, same totals — only the header differs from LHDN's file.
    [Fact]
    public void PcbCimbTxt_KeepsLhdnsDetailRows()
    {
        var payload = Payload(companyInfo: CimbCompanyInfo());

        var lhdn = Lines(PcbCp39Txt.Render(payload));
        var cimb = Lines(PcbCp39Txt.RenderCimb(payload));

        Assert.Equal(lhdn[1..], cimb[1..]);
        Assert.Equal(lhdn[0][11..57], cimb[0][11..57]);
    }

    [Theory]
    [InlineData("+60 3-9133 8889", "0391338889")]
    [InlineData("603-91338889", "0391338889")]
    [InlineData("012-345 6789", "0123456789")]
    [InlineData("+60 4-123 4567", "041234567")]
    [InlineData("+60 88-123 456", "088123456")]
    public void PcbCimbTxt_WritesThePhoneAsLocalDigits(string stored, string filed)
    {
        var header = Lines(PcbCp39Txt.RenderCimb(Payload(companyInfo: CimbCompanyInfo(phone: stored))))[0];

        Assert.Equal(137, header.Length);
        Assert.Equal(filed.PadRight(15), header[97..112]);
    }

    [Fact]
    public void PcbCimbTxt_CutsALongContactNameToItsField()
    {
        var header = Lines(PcbCp39Txt.RenderCimb(Payload(
            companyInfo: CimbCompanyInfo(declarantName: "  Muhammad Hafiz Bin Abdul Rahman  "))))[0];

        Assert.Equal(137, header.Length);
        Assert.Equal("Muhammad Hafiz Bin Abdul ", header[112..137]);
    }

    [Fact]
    public void PcbCimbTxt_KeepsTheHeaderAt137BytesForAnAccentedName()
    {
        var result = PcbCp39Txt.RenderCimb(Payload(companyInfo: CimbCompanyInfo(declarantName: "Chloé Tan")));

        var header = System.Text.Encoding.UTF8.GetString(result.Content!).Split("\r\n")[0];
        Assert.Equal(137, System.Text.Encoding.UTF8.GetByteCount(header));
        Assert.Equal("Chlo Tan".PadRight(25), header[112..137]);
    }

    [Theory]
    [InlineData(null, "HENG TEIK KUNG", "Contact phone")]
    [InlineData("  ", "HENG TEIK KUNG", "Contact phone")]
    [InlineData("03-9133 8889", null, "Declarant name")]
    [InlineData("03-9133 8889", " ", "Declarant name")]
    public void PcbCimbTxt_RefusesWithoutTheContactDetails(string? phone, string? declarant, string named)
    {
        var result = PcbCp39Txt.RenderCimb(Payload(
            companyInfo: CimbCompanyInfo(phone: phone, declarantName: declarant)));

        Assert.False(result.Ok);
        Assert.Contains(named, result.Error);
        Assert.Contains("Form E (LHDN)", result.Error);
    }

    [Fact]
    public void PcbCimbTxt_RefusesAPhoneTooLongForItsField()
    {
        var result = PcbCp39Txt.RenderCimb(Payload(
            companyInfo: CimbCompanyInfo(phone: "03-9133 8889 ext 123456")));

        Assert.False(result.Ok);
        Assert.Contains("Contact phone", result.Error);
    }

    // LHDN's file doesn't carry them, so it mustn't start needing them.
    [Fact]
    public void PcbTxt_DoesNotNeedTheCimbContactDetails()
    {
        var result = PcbCp39Txt.Render(Payload(
            companyInfo: CimbCompanyInfo(phone: null, declarantName: null)));

        Assert.True(result.Ok, result.Error);
    }

    // ─── Readiness ──────────────────────────────────────────────────────

    // The previous system's normaliseTaxRef: ASCII letters, whitespace and
    // - _ ( ) go; anything else stays and counts toward the 11.
    [Theory]
    [InlineData("SG 1234-5678(90)1", "12345678901")]
    [InlineData("OG_12345678901", "12345678901")]
    [InlineData("12345/678901", "12345/678901")]
    [InlineData(null, "")]
    public void NormaliseTaxRef_StripsWhatThePreviousSystemStripped(string? input, string expected)
    {
        Assert.Equal(expected, StatutoryFileFields.NormaliseTaxRef(input));
    }

    [Fact]
    public void Readiness_IsOkWhenEveryRequiredFieldIsPresent()
    {
        Assert.True(PayrollRunReadiness.Check(Payload()).Ok);
    }

    [Fact]
    public void Readiness_NamesTheCompanyFieldsTheFilesWillNeed()
    {
        var result = PayrollRunReadiness.Check(
            Payload(companyInfo: new PayrollCompanyInfo { OrganizationId = "org-1" }));

        Assert.False(result.Ok);
        Assert.Equal(4, result.OrgIssues.Count);
        Assert.Contains("PERKESO employer code", result.OrgIssues);
        Assert.Contains("Company Info is missing", result.Describe());
    }

    [Fact]
    public void Readiness_AsksForAnIcFromLocalsAndAPassportFromForeigners()
    {
        var result = PayrollRunReadiness.Check(Payload([
            Row(name: "Local", idNumber: null),
            Row(name: "Foreigner", nationality: "Nepalese", idNumber: null),
        ]));

        Assert.Equal(["IC number"], result.EmployeeIssues[0].Missing);
        Assert.Equal(["Passport number"], result.EmployeeIssues[1].Missing);
    }

    // PCB computes fine without a TIN, and a new joiner waiting on one must
    // not hold up the whole month's payroll. The CP39 renderer catches it
    // later, and only for people who actually had tax withheld.
    [Fact]
    public void Readiness_DoesNotBlockOnAMissingIncomeTaxNumber()
    {
        Assert.True(PayrollRunReadiness.Check(
            Payload([Row(incomeTaxNumber: null)])).Ok);
    }

    [Fact]
    public void Readiness_CountsEveryMissingFieldAcrossOrgAndEmployees()
    {
        var result = PayrollRunReadiness.Check(Payload(
            [Row(idNumber: null, employeeCode: "")],
            companyInfo: new PayrollCompanyInfo { OrganizationId = "org-1" }));

        Assert.Equal(6, result.TotalMissingCount);   // 4 org + 2 for the employee
    }
}
