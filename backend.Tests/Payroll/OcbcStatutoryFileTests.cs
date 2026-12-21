using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Tests.Payroll;

// OCBC Velocity's statutory payment files (EPF, SOCSO, EIS, PCB).
//
// Velocity parses them by byte position, so these assert exact slices. Where
// OCBC published a sample file ("Payment File Format – Statutory Payment"),
// the test rebuilds its records from the same made-up company and staff.
public class OcbcStatutoryFileTests
{
    private const string Account = "7011234567";

    // A Monday — OCBC refuses a weekend debit date.
    private static readonly DateTime Debit = new(2011, 1, 3);

    private static PayrollCompanyInfo Company(
        string name = "TEST SOLE PROPRIETOR",
        string? epfNo = "2448531",
        string? perkeso = "A1234567899B",
        string? registration = "12345-M",
        string? tin = "9016259605",
        string? phone = "03-2341 1119",
        string? declarant = "CONTACT PERSON NAME",
        string? state = null) => new()
    {
        OrganizationId = "org-1",
        EmployerName = name,
        EpfEmployerNo = epfNo,
        PerkesoEmployerCode = perkeso,
        RegistrationNo = registration,
        EmployerTin = tin,
        Phone = phone,
        DeclarantName = declarant,
        State = state,
    };

    private static StatutoryEmployeeRow Row(
        string name = "EMPLOYEE 1",
        string code = "STAFF NO1",
        string? ic = "801112-10-7788",
        IdType idType = IdType.NRIC,
        string nationality = "Malaysian",
        string? epfNo = "6125688",
        string? socsoNo = null,
        string? tin = null,
        decimal epfEr = 200m, decimal epfEe = 200m, decimal epfWage = 2800m,
        decimal socsoEr = 0m, decimal socsoEe = 0m, decimal skbbk = 0m,
        decimal eisEr = 0m, decimal eisEe = 0m,
        decimal pcb = 0m, decimal cp38 = 0m,
        DateTime? joined = null, DateTime? left = null) => new()
    {
        Payslip = new Payslip
        {
            Id = Guid.NewGuid().ToString(),
            OrganizationId = "org-1",
            PayrollRunId = "run-1",
            EmployeeProfileId = "emp-1",
            UserId = "usr-1",
            SnapshotName = name,
            EpfWage = epfWage,
            EpfEmployer = epfEr,
            EpfEmployee = epfEe,
            SocsoEmployer = socsoEr,
            SocsoEmployee = socsoEe,
            SkbbkEmployee = skbbk,
            EisEmployer = eisEr,
            EisEmployee = eisEe,
            Pcb = pcb,
            Cp38 = cp38,
        },
        EmployeeName = name,
        EmployeeCode = code,
        IdNumber = ic,
        IdType = idType,
        Nationality = nationality,
        EpfNumber = epfNo,
        SocsoNumber = socsoNo,
        IncomeTaxNumber = tin,
        JoinDate = joined,
        LeaveDate = left,
    };

    private static StatutoryRunPayload Payload(
        IEnumerable<StatutoryEmployeeRow> rows,
        PayrollCompanyInfo? company = null,
        int year = 2010,
        int month = 12) => new()
    {
        Run = new PayrollRun { Id = "run-1", OrganizationId = "org-1", PeriodYear = year, PeriodMonth = month },
        CompanyInfo = company ?? Company(),
        Rows = rows.ToList(),
    };

    private static StatutoryFileResult Render(
        StatutoryRunPayload payload, OcbcStatutoryFile file, bool test = false,
        string tape = "1", DateTime? debit = null, string? account = Account) =>
        PayrollStatutoryOcbc.Render(payload, file, debit ?? Debit, account, tape, test);

    private static string[] Records(StatutoryFileResult result)
    {
        Assert.True(result.Ok, result.Error);
        var text = System.Text.Encoding.ASCII.GetString(result.Content!);
        Assert.EndsWith("\r\n", text);
        var records = text[..^2].Split("\r\n");
        Assert.All(records, r => Assert.Equal(480, r.Length));
        return records;
    }

    // 1-based, inclusive — the spec's own numbering.
    private static string At(string record, int from, int to) => record[(from - 1)..to];

    // ─── KWSP (EPF) ─────────────────────────────────────────────────────

    // OCBC's "KWSP TEST file": every byte but the employer number (the
    // sample's 1234567890 is the counting sequence, refused as a placeholder),
    // the branch (the sample's 00788
    // doesn't follow from its account; ours is 00 + the account's first three
    // digits, as the GIRO salary file and OCBC's SOCSO sample have it) and
    // the debit date (the sample's 1 Jan 2011 was a Saturday).
    [Fact]
    public void Epf_RebuildsOcbcsPublishedKwspTestFile()
    {
        var records = Records(Render(Payload([Row()]), OcbcStatutoryFile.Epf, test: true));

        Assert.Equal(
            ("01EPF MONTHLY FORM A  00100701TEST SOLE PROPRIETOR          00000000007011234567D 03012011KWSP      "
             + "0000000000002448531012011014CONTACT PERSON NAME                     00000000000323411119N00Y")
            .PadRight(480),
            records[0]);
        Assert.Equal(
            ("020000000000006125688801112107788   EMPLOYEE 1                                                                      "
             + "STAFF NO1           000000000000200000000000000002000000000000000280000").PadRight(480),
            records[1]);
        Assert.Equal("9900000010000000000002000000000000000020000".PadRight(480), records[2]);
        Assert.Equal(3, records.Length);
    }

    // KWSP books November's wages as December's contribution.
    [Fact]
    public void Epf_ContributionMonthIsTheMonthAfterTheWages()
    {
        var header = Records(Render(Payload([Row()], year: 2026, month: 11), OcbcStatutoryFile.Epf,
            debit: new DateTime(2026, 12, 15)))[0];

        Assert.Equal("122026", At(header, 120, 125));
        Assert.Equal("15122026", At(header, 83, 90));
        Assert.Equal("N", At(header, 192, 192));
    }

    [Fact]
    public void Epf_TotalsEveryContributorAndSkipsAnyoneWithNoEpf()
    {
        var records = Records(Render(Payload([
            Row(epfEr: 1463m, epfEe: 1073m, epfWage: 9749m),
            Row(name: "No Epf", epfEr: 0m, epfEe: 0m, epfNo: null),
            Row(name: "Second", epfEr: 864m, epfEe: 638m, epfWage: 5755m),
        ]), OcbcStatutoryFile.Epf));

        Assert.Equal(4, records.Length);
        Assert.Equal("00000000000146300", At(records[1], 137, 153));
        Assert.Equal("00000000000107300", At(records[1], 154, 170));
        Assert.Equal("00000000000974900", At(records[1], 171, 187));
        Assert.Equal("0000002", At(records[3], 3, 9));
        Assert.Equal("00000000000232700", At(records[3], 10, 26));
        Assert.Equal("00000000000171100", At(records[3], 27, 43));
    }

    // A passport goes in the 15-character identification field too.
    [Fact]
    public void Epf_FilesAForeignerByPassport()
    {
        var detail = Records(Render(Payload([
            Row(name: "Aafaq Ul Basit", ic: "AX3878271", idType: IdType.PASSPORT, nationality: "Pakistani"),
        ]), OcbcStatutoryFile.Epf))[1];

        Assert.Equal("AX3878271      ", At(detail, 22, 36));
        Assert.Equal("AAFAQ UL BASIT".PadRight(40), At(detail, 37, 76));
    }

    [Fact]
    public void Epf_ContinuesALongNameOnLineTwo()
    {
        var detail = Records(Render(Payload([
            Row(name: "MUHAMMAD AFIQ BIN PAHARAZI BIN ABDULLAH SULAIMAN"),
        ]), OcbcStatutoryFile.Epf))[1];

        Assert.Equal("MUHAMMAD AFIQ BIN PAHARAZI BIN ABDULLAH ", At(detail, 37, 76));
        Assert.Equal("SULAIMAN".PadRight(40), At(detail, 77, 116));
    }

    // Leaving someone out of a payment underpays KWSP, so the file names them.
    [Fact]
    public void Epf_RefusesAContributorWithNoEpfNumber()
    {
        var result = Render(Payload([Row(name: "Kang Nickee", code: "EMP-003", epfNo: null)]), OcbcStatutoryFile.Epf);

        Assert.False(result.Ok);
        Assert.Contains("Kang Nickee (EMP-003) has no EPF number", result.Error);
    }

    [Fact]
    public void Epf_NeedsTheKwspEmployerNumber()
    {
        var result = Render(Payload([Row()], Company(epfNo: null)), OcbcStatutoryFile.Epf);

        Assert.False(result.Ok);
        Assert.Contains("KWSP employer number is missing", result.Error);
    }

    // KWSP's header names who to call, from Form E as CIMB's PCB file does.
    [Theory]
    [InlineData(null, "CONTACT PERSON NAME", "Contact phone")]
    [InlineData("03-2341 1119", null, "Declarant name")]
    public void Epf_NeedsAContactPersonAndPhone(string? phone, string? declarant, string named)
    {
        var result = Render(Payload([Row()], Company(phone: phone, declarant: declarant)), OcbcStatutoryFile.Epf);

        Assert.False(result.Ok);
        Assert.Contains(named, result.Error);
    }

    // ─── PERKESO (SOCSO and EIS) ────────────────────────────────────────

    // OCBC's "SOCSO LIVE file", first staff member: every byte but the tape
    // (ours is typed per file) and the debit date. The trailer's hash total
    // is "not applicable to Velocity" and left blank.
    [Fact]
    public void Socso_RebuildsOcbcsPublishedSample()
    {
        var payload = Payload(
            [Row(name: "STAFF NAME A", ic: "810108081818", socsoEr: 13.00m, socsoEe: 5.80m,
                joined: new DateTime(2008, 8, 1))],
            Company(name: "SYARIKAT ABC SDN BHD"), year: 2015, month: 12);

        var records = Records(Render(payload, OcbcStatutoryFile.Socso, tape: "14", debit: new DateTime(2016, 1, 4)));

        Assert.Equal(
            ("01                    01400701SYARIKAT ABC SDN BHD          00000000007011234567D 04012016SOCSO     "
             + "         122015014N                8A12345M              A1234567899B").PadRight(480),
            records[0]);
        Assert.Equal(
            "02         810108081818STAFF NAME A                                     12345M              01082008 00000000001880"
                .PadRight(480),
            records[1]);
        Assert.Equal("990000100000000001880".PadRight(480), records[2]);
    }

    // SKBBK goes to PERKESO with SOCSO, and this layout has one amount.
    [Fact]
    public void Socso_PaysSocsoAndSkbbkTogether()
    {
        var records = Records(Render(Payload([
            Row(socsoEr: 100m, socsoEe: 33.90m, skbbk: 44.65m, eisEr: 9.10m, eisEe: 9.10m),
        ]), OcbcStatutoryFile.Socso));

        Assert.Equal("00000000017855", At(records[1], 102, 115));
        Assert.Equal("8A", At(records[0], 136, 137));
    }

    [Fact]
    public void Eis_IsItsOwnFileOfTypeO1AndNeverATest()
    {
        var result = Render(Payload([
            Row(socsoEr: 100m, socsoEe: 33.90m, eisEr: 9.10m, eisEe: 9.10m),
            Row(name: "Foreigner", ic: "AX1", idType: IdType.PASSPORT, nationality: "Pakistani",
                socsoNo: "202403519600", socsoEr: 100m, eisEr: 0m, eisEe: 0m),
        ]), OcbcStatutoryFile.Eis, test: true);
        var records = Records(result);

        Assert.Equal(3, records.Length);   // the foreigner pays no EIS
        Assert.Equal("01", At(records[0], 136, 137));
        Assert.Equal("SOCSO     ", At(records[0], 91, 100));
        Assert.Equal("N", At(records[0], 119, 119));
        Assert.Equal("00000000001820", At(records[1], 102, 115));
        Assert.DoesNotContain("TEST", result.FileName);
    }

    // A foreigner has no IC, so PERKESO knows them by their SOCSO number.
    [Fact]
    public void Socso_KeysAForeignerBySocsoNumber()
    {
        var detail = Records(Render(Payload([
            Row(name: "Aafaq Ul Basit", ic: "AX3878271", idType: IdType.PASSPORT, nationality: "Pakistani",
                socsoNo: "202403519600", socsoEr: 133.90m),
        ]), OcbcStatutoryFile.Socso))[1];

        Assert.Equal("202403519600", At(detail, 12, 23));
    }

    // OCBC's spec asks for the SSFW number; some companies keep the passport
    // in the SOCSO field, so SSFW wins when both are filled.
    [Fact]
    public void Socso_PrefersTheForeignWorkersSsfwNumber()
    {
        var row = Row(name: "Foreign", ic: "AX3878271", idType: IdType.PASSPORT, nationality: "Pakistani",
            socsoNo: "AX3878271", socsoEr: 133.90m) with { SsfwNumber = "202403519600" };

        Assert.Equal("202403519600", At(Records(Render(Payload([row]), OcbcStatutoryFile.Socso))[1], 12, 23));
    }

    [Fact]
    public void Socso_MarksThisMonthsJoinersAndLeavers()
    {
        var records = Records(Render(Payload([
            Row(name: "New", socsoEr: 10m, joined: new DateTime(2026, 11, 3)),
            Row(name: "Quit", socsoEr: 10m, joined: new DateTime(2020, 1, 6), left: new DateTime(2026, 11, 20)),
            Row(name: "Staying", socsoEr: 10m, joined: new DateTime(2020, 1, 6)),
        ], year: 2026, month: 11), OcbcStatutoryFile.Socso));

        Assert.Equal("03112026B", At(records[1], 93, 101));
        Assert.Equal("20112026H", At(records[2], 93, 101));
        Assert.Equal("06012020 ", At(records[3], 93, 101));
    }

    [Fact]
    public void Socso_TestFileIsFlaggedAndNamed()
    {
        var result = Render(Payload([Row(socsoEr: 10m)], year: 2026, month: 11), OcbcStatutoryFile.Socso,
            test: true, tape: "311", debit: new DateTime(2026, 12, 15));

        Assert.Equal("Y", At(Records(result)[0], 119, 119));
        Assert.Equal("OCBC_SOCSO_112026_T311_TEST.txt", result.FileName);
    }

    // ─── LHDN (PCB) ─────────────────────────────────────────────────────

    // OCBC's "LHDN LIVE file": every byte but the branch, the date and the month
    // (the sample pays January 2011 off a December 2010 run).
    [Fact]
    public void Pcb_RebuildsOcbcsPublishedLhdnSample()
    {
        var records = Records(Render(Payload([
            Row(name: "EMPLOYEE 2", code: "", ic: "821212102233", tin: "23456789990", pcb: 700m, cp38: 700m),
        ]), OcbcStatutoryFile.Pcb, tape: "2"));

        Assert.Equal(
            ("01                    00200701TEST SOLE PROPRIETOR          00000000007011234567D 03012011LHDN      "
             + "90162596059016259605122010014N").PadRight(480),
            records[0]);
        Assert.Equal(
            ("0223456789990821212102233                        EMPLOYEE 2                                "
             + "                            0007000000070000MY").PadRight(480),
            records[1]);
        Assert.Equal("99000010000070000000010000070000".PadRight(480), records[2]);
    }

    // OCBC's layout takes zeros for someone with no tax number yet.
    [Fact]
    public void Pcb_TakesZerosForAMissingTaxNumber()
    {
        var detail = Records(Render(Payload([Row(tin: null, pcb: 169.20m)]), OcbcStatutoryFile.Pcb))[1];

        Assert.Equal("00000000000", At(detail, 3, 13));
        Assert.Equal("00016920", At(detail, 120, 127));
    }

    [Fact]
    public void Pcb_FilesAForeignerByPassportAndCountry()
    {
        var detail = Records(Render(Payload([
            Row(name: "Aafaq Ul Basit", code: "EMP-001", ic: "AX3878271", idType: IdType.PASSPORT,
                nationality: "Pakistani", tin: "IG58633627030", pcb: 877.50m),
        ]), OcbcStatutoryFile.Pcb))[1];

        Assert.Equal("58633627030", At(detail, 3, 13));
        Assert.Equal(new string(' ', 12), At(detail, 14, 25));
        Assert.Equal("AX3878271   ", At(detail, 38, 49));
        Assert.Equal("EMP-001   ", At(detail, 110, 119));
        Assert.Equal("PK", At(detail, 136, 137));
    }

    [Theory]
    [InlineData("Sabah", "012")]
    [InlineData("SARAWAK", "013")]
    [InlineData("Selangor", "014")]
    [InlineData(null, "014")]
    public void Pcb_PaysIntoTheCompanysLhdnRegion(string? state, string code)
    {
        var header = Records(Render(Payload([Row(pcb: 10m)], Company(state: state)), OcbcStatutoryFile.Pcb))[0];

        Assert.Equal(code, At(header, 127, 129));
    }

    [Fact]
    public void Pcb_RefusesWhenNobodyHadTaxWithheld()
    {
        var result = Render(Payload([Row(pcb: 0m)]), OcbcStatutoryFile.Pcb);

        Assert.False(result.Ok);
        Assert.Contains("No PCB", result.Error);
    }

    // ─── Every file ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(OcbcStatutoryFile.Epf)]
    [InlineData(OcbcStatutoryFile.Socso)]
    [InlineData(OcbcStatutoryFile.Eis)]
    [InlineData(OcbcStatutoryFile.Pcb)]
    public void EveryFileRefusesAWeekendDebitDate(OcbcStatutoryFile file)
    {
        var result = Render(Payload([Row(socsoEr: 1m, eisEr: 1m, pcb: 1m)]), file, debit: new DateTime(2026, 12, 12));

        Assert.False(result.Ok);
        Assert.Contains("weekend", result.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("12")]
    public void EveryFileNeedsTheOcbcAccount(string? account)
    {
        var result = Render(Payload([Row()]), OcbcStatutoryFile.Epf, account: account);

        Assert.False(result.Ok);
        Assert.Contains("OCBC debiting account", result.Error);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1000")]
    [InlineData("abc")]
    public void EveryFileNeedsATapeIdFrom001To999(string tape)
    {
        var result = Render(Payload([Row()]), OcbcStatutoryFile.Epf, tape: tape);

        Assert.False(result.Ok);
        Assert.Contains("Tape ID", result.Error);
    }

    [Theory]
    [InlineData(OcbcStatutoryFile.Epf, "OCBC_KWSP_122010_T007.txt")]
    [InlineData(OcbcStatutoryFile.Pcb, "OCBC_LHDN_122010_T007.txt")]
    public void FilesAreNamedByAgencyPeriodAndTape(OcbcStatutoryFile file, string name)
    {
        var result = Render(Payload([Row(pcb: 1m)]), file, tape: "7");

        Assert.Equal(name, result.FileName);
    }

    // The 15th of the next month, moved back to a Friday off a weekend.
    [Theory]
    [InlineData(2026, 11, "2026-12-15")]
    [InlineData(2026, 2, "2026-03-13")]   // 15 Mar 2026 is a Sunday
    [InlineData(2026, 12, "2027-01-15")]
    public void TheDefaultDebitDateIsTheDueDate(int year, int month, string due)
    {
        var run = new PayrollRun { PeriodYear = year, PeriodMonth = month };

        Assert.Equal(DateTime.Parse(due), StatutoryFileService.StatutoryDueDate(run));
    }
}
