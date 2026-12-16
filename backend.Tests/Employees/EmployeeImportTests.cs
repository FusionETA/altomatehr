using System.Text;
using System.Text.Json;
using AltomateHR.Api.Common.Tabular;
using AltomateHR.Api.Modules.Auth.Entities;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Dtos;
using AltomateHR.Api.Modules.Employees.Entities;
using AltomateHR.Api.Modules.Policies;
using AltomateHR.Api.Modules.Policies.Dtos;
using AltomateHR.Api.Modules.Policies.Entities;
using AltomateHR.Api.Modules.Shifts;
using AltomateHR.Api.Modules.Shifts.Dtos;
using AltomateHR.Api.Modules.Shifts.Entities;

namespace AltomateHR.Api.Tests.Employees;

// The one employee spreadsheet: adds people, and bulk-updates their record —
// membership, profile, statutory and salary details.
//
// The things worth a test each because getting them wrong is silent:
//   - what a BLANK cell does, in each of the two modes the admin picks from;
//   - that a column MISSING from the file is left alone in both;
//   - that a row with any bad value saves nothing at all;
//   - that UpdateEmployeeDto's unconditional fields (policy, shift, role,
//     modules) are carried over rather than reset;
//   - and that an export imports back without moving anything.
public class EmployeeImportTests
{
    // ─── Fixtures ───────────────────────────────────────────────────────

    private static readonly string Header = string.Join(",", EmployeeImportSheet.Columns.Select(
        c => c.Required ? $"*{c.Label}" : c.Label));

    private static byte[] Csv(params string[] dataRows) =>
        Encoding.UTF8.GetBytes(Header + "\r\n" + string.Join("\r\n", dataRows) + "\r\n");

    // A file with only the named columns — for "a column that isn't there".
    private static byte[] CsvWith(string[] labels, params string[] dataRows) =>
        Encoding.UTF8.GetBytes(string.Join(",", labels) + "\r\n" + string.Join("\r\n", dataRows) + "\r\n");

    // The membership columns lead the sheet in this order; anything else is
    // set by key through `extra`, and every other column is blank.
    private static string Row(
        string email, string name = "", string role = "", string number = "",
        string jobTitle = "", string joinDate = "", string dateOfBirth = "1990-11-23",
        string policy = "", string shift = "", params (string Key, string Value)[] extra)
    {
        var values = new Dictionary<string, string>
        {
            [EmployeeImportSheet.EmailKey] = email,
            [EmployeeImportSheet.NameKey] = name,
            [EmployeeImportSheet.RoleKey] = role,
            [EmployeeImportSheet.EmployeeNumberKey] = number,
            [EmployeeImportSheet.JobTitleKey] = jobTitle,
            [EmployeeImportSheet.JoinDateKey] = joinDate,
            [EmployeeImportSheet.DateOfBirthKey] = dateOfBirth,
            [EmployeeImportSheet.PolicyKey] = policy,
            [EmployeeImportSheet.ShiftKey] = shift,
        };
        foreach (var (key, value) in extra) values[key] = value;
        return string.Join(",", EmployeeImportSheet.Columns.Select(c => values.GetValueOrDefault(c.Key, "")));
    }

    // A new person's row: the three things a new person needs, filled.
    private static string NewRow(string email, string name = "New Person", string number = "EMP-100",
        params (string Key, string Value)[] extra) =>
        Row(email, name, number: number, extra: extra);

    internal sealed record Harness(
        EmployeeImportService Service, FakeEmployeeService Employees, FakeProfileService Profiles);

    internal static Harness Make(
        IEnumerable<EmployeeDto>? existing = null,
        IEnumerable<EmployeeProfile>? profiles = null,
        IEnumerable<string>? accountsInOtherCompanies = null,
        bool payrollAccess = true)
    {
        var members = existing?.ToList() ?? [];
        var employees = new FakeEmployeeService(members);
        var store = new FakeProfileService(profiles ?? []);
        var directory = new FakeDirectory(
            store,
            [.. members.Select(m => new User { Id = m.Id, Email = m.Email }),
             .. (accountsInOtherCompanies ?? []).Select(e => new User { Id = $"other-{e}", Email = e })]);
        return new Harness(
            new EmployeeImportService(
                employees, store, directory, new FakePolicyService(), new FakeShiftService(),
                new FakeModuleAccess(payrollAccess)),
            employees, store);
    }

    private static Harness Make(params EmployeeDto[] existing) => Make(existing, null, null);

    internal static EmployeeDto Member(
        string id, string email, string role = "Employee", string? policyId = "pol-full",
        string? shiftId = "shift-office", List<string>? modules = null) => new()
        {
            Id = id,
            Email = email,
            Name = "Existing Person",
            Role = role,
            EmployeeNumber = "E-001",
            JobTitle = "Site Engineer",
            PolicyId = policyId,
            ShiftId = shiftId,
            Modules = modules,
        };

    private static EmployeeProfile Profile(string userId) => new()
    {
        UserId = userId,
        IdNumber = "900101-14-5567",
        BankName = "Maybank",
        BankAccountNumber = "112233445566",
        MonthlySalary = 5000m,
        HasPr = true,
        IsResident = false,
        DateOfBirth = new DateTime(1990, 1, 1),
    };

    private static Task<EmployeeImportResult> Erase(EmployeeImportService service, byte[] file) =>
        service.ImportAsync(file, TabularFormat.Csv, EmployeeImportBlankCells.Erase);

    // ─── Role: the staff role only ──────────────────────────────────────

    // Admin access is the owner's to give from the Admin access tab, never
    // the spreadsheet's — whoever runs the import.
    [Theory]
    [InlineData("Admin")]
    [InlineData("Owner")]
    public async Task A_new_person_cannot_be_imported_as_an_admin(string role)
    {
        var h = Make();

        var result = await h.Service.ImportAsync(
            Csv(Row("boss@example.com", "Boss", role, "EMP-900")), TabularFormat.Csv);

        Assert.Empty(h.Employees.Created);
        Assert.Contains("Admin access tab", Assert.Single(result.Errors).Message);
    }

    // Re-importing an Employee & admin as "Employee" sets their staff role and
    // keeps their admin access — it used to overwrite their only role.
    [Fact]
    public async Task Re_importing_an_employee_and_admin_keeps_their_admin_access()
    {
        var hr = Member("usr-hr", "hr@example.com", role: "Admin");
        hr.EmploymentRole = "Employee";
        var h = Make([hr], [Profile("usr-hr")]);

        var result = await h.Service.ImportAsync(
            Csv(Row("hr@example.com", "Aminah", "Supervisor", "E-001")), TabularFormat.Csv);

        Assert.True(result.Ok, result.Message);
        var (_, dto) = Assert.Single(h.Employees.Updated);
        Assert.Equal("Admin", dto.Role);
        Assert.Equal("Supervisor", dto.EmploymentRole);
    }

    // An admin-only row exports with their own Admin/Owner, which must read
    // back as "no change" so an export imports back cleanly.
    [Fact]
    public async Task An_admin_only_row_with_their_own_role_changes_nothing()
    {
        var h = Make([Member("usr-acc", "acc@example.com", role: "Admin")], [Profile("usr-acc")]);

        var result = await h.Service.ImportAsync(
            Csv(Row("acc@example.com", "Kelvin", "Admin", "E-001")), TabularFormat.Csv);

        Assert.True(result.Ok, result.Message);
        Assert.Empty(result.Errors);
        Assert.All(h.Employees.Updated, u => Assert.Equal("Admin", u.Dto.Role));
    }

    [Fact]
    public async Task A_row_cannot_turn_staff_into_an_admin()
    {
        var h = Make([Member("usr-emp", "emp@example.com")], [Profile("usr-emp")]);

        var result = await h.Service.ImportAsync(
            Csv(Row("emp@example.com", "Ali", "Admin", "E-001")), TabularFormat.Csv);

        Assert.Empty(h.Employees.Updated);
        Assert.Contains("Admin access tab", Assert.Single(result.Errors).Message);
    }

    // ─── Creating ───────────────────────────────────────────────────────

    [Fact]
    public async Task CreatesAPersonWhoIsNotInTheOrgYet()
    {
        var h = Make();

        // Deliberately NOT the template's example values — those are skipped
        // by IsExampleRow, which is its own test below.
        var result = await h.Service.ImportAsync(
            Csv(Row("chan@example.com", "Chan Mei Ling", "Employee", "EMP-042",
                "QS Executive", "2026-01-15", policy: "Full-time", shift: "Office Hours")),
            TabularFormat.Csv);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(1, result.Created);
        Assert.Equal(0, result.Updated);
        var created = Assert.Single(h.Employees.Created);
        Assert.Equal("chan@example.com", created.Email);
        Assert.Equal("Chan Mei Ling", created.Name);
        Assert.Equal("EMP-042", created.EmployeeNumber);
        Assert.Equal(new DateTime(2026, 1, 15), created.JoinDate);
        // Names in the sheet, ids in the call.
        Assert.Equal("pol-full", created.PolicyId);
        Assert.Equal("shift-office", created.ShiftId);
    }

    [Fact]
    public async Task ANewPersonsPayrollDetailsAreSavedToTheirProfile()
    {
        var h = Make();

        await h.Service.ImportAsync(
            Csv(NewRow("chan@example.com", extra: [("monthlySalary", "\"RM 4,200.00\""), ("bankName", "CIMB")])),
            TabularFormat.Csv);

        var saved = Assert.Single(h.Profiles.Saves);
        Assert.Equal(4200m, saved.Dto.MonthlySalary);
        Assert.Equal("CIMB", saved.Dto.BankName);
    }

    // A placeholder EPF number fails the row BEFORE an account exists — never
    // a crash that loses the accounts already made in the same file.
    [Fact]
    public async Task ANewPersonWithAPlaceholderEpfNumber_IsRefusedBeforeTheAccountIsMade()
    {
        var h = Make();

        var result = await h.Service.ImportAsync(
            Csv(NewRow("chan@example.com", extra: [("epfNumber", "XXXXXX")]),
                NewRow("lim@example.com", number: "EMP-101")),
            TabularFormat.Csv);

        Assert.Equal("lim@example.com", Assert.Single(h.Employees.Created).Email);
        var error = Assert.Single(result.Errors);
        Assert.Contains("digits only", error.Message);
    }

    // For someone already here, nothing on the row is written — not even the
    // membership half.
    [Fact]
    public async Task AnExistingPersonsRowWithAPlaceholderEpfNumber_ChangesNothing()
    {
        var h = Make(Member("usr-1", "aisyah@example.com"));

        var result = await h.Service.ImportAsync(
            Csv(Row("aisyah@example.com", jobTitle: "Safety Officer", extra: [("epfNumber", "XXXXXX")])),
            TabularFormat.Csv);

        Assert.Empty(h.Employees.Updated);
        Assert.Contains("digits only", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task AWorkPermitInTheSheet_IsSavedToTheProfile()
    {
        var h = Make();

        await h.Service.ImportAsync(
            Csv(NewRow("chan@example.com", extra: [("workPermitNumber", "PLKS-0001"), ("workPermitExpiry", "2027-03-31")])),
            TabularFormat.Csv);

        var saved = Assert.Single(h.Profiles.Saves);
        Assert.Equal("PLKS-0001", saved.Dto.WorkPermitNumber);
        Assert.Equal(new DateTime(2027, 3, 31), saved.Dto.WorkPermitExpiry);
    }

    // As in the previous system: a blank SOCSO number takes the IC, since in
    // Malaysia most employees' SOCSO number IS their IC.
    [Fact]
    public async Task ABlankSocsoNumber_TakesTheIc()
    {
        var h = Make();

        await h.Service.ImportAsync(
            Csv(NewRow("chan@example.com", extra: [("idNumber", "900101-14-5567")])),
            TabularFormat.Csv);

        Assert.Equal("900101-14-5567", Assert.Single(h.Profiles.Saves).Dto.SocsoNumber);
    }

    [Fact]
    public async Task ASocsoNumberInTheSheet_IsKept()
    {
        var h = Make();

        await h.Service.ImportAsync(
            Csv(NewRow("chan@example.com", extra: [("idNumber", "900101-14-5567"), ("socsoNumber", "A1234567")])),
            TabularFormat.Csv);

        Assert.Equal("A1234567", Assert.Single(h.Profiles.Saves).Dto.SocsoNumber);
    }

    // The whole point of returning them: they are shown once and stored nowhere.
    [Fact]
    public async Task ReturnsThePasswordForEachAccountItCreated()
    {
        var h = Make();

        var result = await h.Service.ImportAsync(
            Csv(NewRow("a@example.com", number: "A-1"), NewRow("b@example.com", number: "B-1")),
            TabularFormat.Csv);

        Assert.Equal(2, result.CreatedAccounts.Count);
        Assert.Equal(
            result.CreatedAccounts.Select(a => a.Password),
            h.Employees.Created.Select(c => c.Password));
        Assert.All(result.CreatedAccounts, a => Assert.False(string.IsNullOrWhiteSpace(a.Password)));
    }

    // The house convention: email + birthday as MMDD — derived so the welcome
    // email can state the RULE and never the credential itself.
    [Fact]
    public async Task PasswordsFollowTheEmailPlusBirthdayConvention()
    {
        var h = Make();

        var result = await h.Service.ImportAsync(
            Csv(Row("a@example.com", "Person A", number: "A-1", dateOfBirth: "1990-11-23"),
                Row("b@example.com", "Person B", number: "B-1", dateOfBirth: "1985-01-05")),
            TabularFormat.Csv);

        var passwords = result.CreatedAccounts.Select(a => a.Password).ToList();
        Assert.Equal(["a@example.com1123", "b@example.com0105"], passwords);
    }

    // An account that already exists in another company is LINKED, and keeps
    // its own password — handing out the derived one would give the admin a
    // password that does not work.
    [Fact]
    public async Task APersonFromAnotherCompanyIsAddedWithoutAPasswordToHandOut()
    {
        var h = Make(existing: null, profiles: null, accountsInOtherCompanies: ["shared@example.com"]);

        var result = await h.Service.ImportAsync(Csv(NewRow("shared@example.com")), TabularFormat.Csv);

        Assert.Equal(1, result.Created);
        Assert.Empty(result.CreatedAccounts);
    }

    [Theory]
    [InlineData("name", "Name is required")]
    [InlineData("number", "Employee No is required")]
    [InlineData("dob", "Date of Birth is required")]
    public async Task ANewPersonMissingWhatTheyNeedFailsTheirRowOnly(string missing, string expected)
    {
        var h = Make();
        var bad = Row("bad@example.com",
            name: missing == "name" ? "" : "Person",
            number: missing == "number" ? "" : "X-1",
            dateOfBirth: missing == "dob" ? "" : "1990-11-23");

        var result = await h.Service.ImportAsync(Csv(bad, NewRow("fine@example.com")), TabularFormat.Csv);

        Assert.Contains(expected, Assert.Single(result.Errors).Message);
        // The good row still landed — each row is an independent person.
        Assert.Equal("fine@example.com", Assert.Single(h.Employees.Created).Email);
    }

    // ─── Updating: filled cells, and what must survive ──────────────────

    [Fact]
    public async Task AnExistingEmailIsUpdatedRatherThanDuplicated()
    {
        var h = Make(Member("usr-1", "aisyah@example.com"));

        var result = await h.Service.ImportAsync(
            Csv(Row("aisyah@example.com", jobTitle: "Safety Officer")), TabularFormat.Csv);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(0, result.Created);
        Assert.Equal(1, result.Updated);
        Assert.Empty(h.Employees.Created);
        Assert.Equal("Safety Officer", Assert.Single(h.Employees.Updated).Dto.JobTitle);
    }

    // A nickname column fills the membership's nickname; payslips and forms
    // keep the legal name, so the Name sent is untouched.
    [Fact]
    public async Task ANicknameColumnIsImported()
    {
        var h = Make(Member("usr-1", "aisyah@example.com"));

        var result = await h.Service.ImportAsync(
            Csv(Row("aisyah@example.com", extra: [(EmployeeImportSheet.NicknameKey, "Ecah")])), TabularFormat.Csv);

        Assert.True(result.Ok, result.Message);
        Assert.Equal("Ecah", Assert.Single(h.Employees.Updated).Dto.Nickname);
    }

    // UpdateEmployeeDto writes policy, shift, modules and role unconditionally,
    // so they must be carried over, not left at the DTO's defaults.
    [Fact]
    public async Task KeepMode_BlankCellsDoNotClearPolicyShiftRoleOrModules()
    {
        var h = Make(Member(
            "usr-1", "aisyah@example.com",
            role: "Supervisor", policyId: "pol-full", shiftId: "shift-office",
            modules: ["claims", "leave"]));

        var result = await h.Service.ImportAsync(
            Csv(Row("aisyah@example.com", jobTitle: "Safety Officer")), TabularFormat.Csv);

        Assert.True(result.Ok, result.Message);
        var sent = Assert.Single(h.Employees.Updated).Dto;
        Assert.Equal("Supervisor", sent.Role);
        Assert.Equal("pol-full", sent.PolicyId);
        Assert.Equal("shift-office", sent.ShiftId);
        Assert.Equal(["claims", "leave"], sent.Modules);
        Assert.Null(sent.Name);             // null → unchanged
        Assert.Null(sent.EmployeeNumber);
        Assert.False(sent.ClearJoinDate);
    }

    [Fact]
    public async Task KeepMode_BlankProfileCellsLeaveTheExistingValue()
    {
        var h = Make([Member("usr-1", "aisyah@example.com")], [Profile("usr-1")]);

        var result = await h.Service.ImportAsync(
            // Not the template's example department — a row of nothing but
            // example values is skipped as the sample line.
            Csv(Row("aisyah@example.com", dateOfBirth: "", extra: [("department", "Finance")])), TabularFormat.Csv);

        Assert.True(result.Ok, string.Join(" | ", result.Errors.Select(e => e.Message)));
        var saved = Assert.Single(h.Profiles.Saves).Dto;
        Assert.Equal("Finance", saved.Department);
        Assert.Equal("Maybank", saved.BankName);
        Assert.Equal(5000m, saved.MonthlySalary);
        Assert.True(saved.HasPr);
        Assert.Equal(new DateTime(1990, 1, 1), saved.DateOfBirth);
    }

    [Fact]
    public async Task AFilledColumnStillOverridesTheExistingValue()
    {
        var h = Make(Member("usr-1", "aisyah@example.com", policyId: "pol-full"));

        await h.Service.ImportAsync(
            Csv(Row("aisyah@example.com", policy: "Probation")), TabularFormat.Csv);

        Assert.Equal("pol-probation", Assert.Single(h.Employees.Updated).Dto.PolicyId);
    }

    // Matching is on email, so the login must never be rewritten from the sheet.
    [Fact]
    public async Task TheEmailColumnIsNeverWrittenBack()
    {
        var h = Make(Member("usr-1", "aisyah@example.com"));

        await h.Service.ImportAsync(Csv(Row("aisyah@example.com", "New Name")), TabularFormat.Csv);

        var sent = Assert.Single(h.Employees.Updated).Dto;
        Assert.Null(sent.Email);
        Assert.Equal("New Name", sent.Name);
    }

    // ─── Erase mode ─────────────────────────────────────────────────────

    [Fact]
    public async Task EraseMode_BlankCellsClearTheExistingValues()
    {
        var h = Make([Member("usr-1", "aisyah@example.com")], [Profile("usr-1")]);

        var result = await Erase(h.Service, Csv(Row(
            "aisyah@example.com", "Aisyah", "Employee", "E-001", dateOfBirth: "",
            extra: [("salaryType", "MONTHLY"), ("contributeToEpf", "Yes"), ("contributeToEis", "Yes")])));

        Assert.True(result.Ok, string.Join(" | ", result.Errors.Select(e => e.Message)));
        var sent = Assert.Single(h.Employees.Updated).Dto;
        Assert.Equal(string.Empty, sent.JobTitle);   // "" is the service's "clear"
        Assert.True(sent.ClearJoinDate);
        Assert.Null(sent.PolicyId);                  // → the company default
        Assert.Null(sent.ShiftId);

        var saved = Assert.Single(h.Profiles.Saves).Dto;
        Assert.Null(saved.BankName);
        Assert.Null(saved.IdNumber);
        Assert.Null(saved.MonthlySalary);
        Assert.Null(saved.DateOfBirth);
        // Yes/No fields go back to their defaults, not to "unknown".
        Assert.False(saved.HasPr);
        Assert.True(saved.IsResident);
    }

    [Theory]
    [InlineData("name", "Name can't be blank")]
    [InlineData("role", "Role can't be blank")]
    [InlineData("number", "Employee No can't be blank")]
    [InlineData("salaryType", "Salary Type can't be blank")]
    [InlineData("contributeToEpf", "Contribute to EPF can't be blank")]
    [InlineData("contributeToEis", "Contribute to EIS can't be blank")]
    public async Task EraseMode_AFieldThatMustHaveAValueFailsTheRowInsteadOfClearing(string blank, string expected)
    {
        var h = Make([Member("usr-1", "aisyah@example.com")], [Profile("usr-1")]);
        var extra = new List<(string, string)>
        {
            ("salaryType", "MONTHLY"), ("contributeToEpf", "Yes"), ("contributeToEis", "Yes"),
        };
        extra.RemoveAll(e => e.Item1 == blank);

        var result = await Erase(h.Service, Csv(Row(
            "aisyah@example.com",
            name: blank == "name" ? "" : "Aisyah",
            role: blank == "role" ? "" : "Employee",
            number: blank == "number" ? "" : "E-001",
            extra: [.. extra])));

        Assert.Contains(expected, Assert.Single(result.Errors).Message);
        Assert.Empty(h.Employees.Updated);
        Assert.Empty(h.Profiles.Saves);
    }

    // The column-level rule: only headers IN the file are applied, so a sheet
    // trimmed to the bank columns cannot erase anything else — in either mode.
    [Fact]
    public async Task EraseMode_AColumnMissingFromTheFileIsLeftAlone()
    {
        var h = Make([Member("usr-1", "aisyah@example.com", role: "Supervisor")], [Profile("usr-1")]);

        var result = await Erase(h.Service, CsvWith(
            ["Email", "Bank Name"], "aisyah@example.com,RHB"));

        Assert.True(result.Ok, string.Join(" | ", result.Errors.Select(e => e.Message)));
        var sent = Assert.Single(h.Employees.Updated).Dto;
        Assert.Equal("Supervisor", sent.Role);
        Assert.Null(sent.JobTitle);                  // null → unchanged
        Assert.False(sent.ClearJoinDate);
        Assert.Equal("pol-full", sent.PolicyId);

        var saved = Assert.Single(h.Profiles.Saves).Dto;
        Assert.Equal("RHB", saved.BankName);
        Assert.Equal("900101-14-5567", saved.IdNumber);
        Assert.Equal(5000m, saved.MonthlySalary);
    }

    // ─── Bad values ─────────────────────────────────────────────────────

    // Every problem on the row is reported at once, and NOTHING on it is
    // saved — the replaced payroll import half-saved a row that failed.
    [Fact]
    public async Task ARowWithBadValuesSavesNothingAndNamesEveryProblem()
    {
        var h = Make([Member("usr-1", "aisyah@example.com")], [Profile("usr-1")]);

        var result = await h.Service.ImportAsync(Csv(Row(
            "aisyah@example.com", jobTitle: "Changed",
            extra: [("monthlySalary", "lots"), ("gender", "F?"), ("hasPr", "maybe"), ("leaveDate", "someday")])),
            TabularFormat.Csv);

        var message = Assert.Single(result.Errors).Message;
        Assert.Contains("Monthly Salary isn't a number", message);
        Assert.Contains("isn't a valid Gender", message);
        Assert.Contains("isn't Yes or No", message);
        Assert.Contains("Leave Date isn't a date", message);
        Assert.Empty(h.Employees.Updated);
        Assert.Empty(h.Profiles.Saves);
    }

    [Fact]
    public async Task AnUnknownPolicyNameFailsTheRowRatherThanSilentlyDefaulting()
    {
        var h = Make();

        var result = await h.Service.ImportAsync(
            Csv(Row("a@example.com", "Person A", number: "A-1", policy: "Platinum")), TabularFormat.Csv);

        Assert.False(result.Ok);
        Assert.Contains("No policy named \"Platinum\"", Assert.Single(result.Errors).Message);
        Assert.Empty(h.Employees.Created);
    }

    [Fact]
    public async Task AMissingEmailColumnRejectsTheFile()
    {
        var h = Make();
        var content = Encoding.UTF8.GetBytes("Name,Role\r\nAisyah,Employee\r\n");

        var result = await h.Service.ImportAsync(content, TabularFormat.Csv);

        Assert.False(result.Ok);
        Assert.Contains("Missing required column", result.Message);
    }

    [Fact]
    public async Task ARowWithDataButNoEmailIsReportedNotSkipped()
    {
        var h = Make();

        var result = await h.Service.ImportAsync(Csv(Row("", "Somebody", number: "S-1")), TabularFormat.Csv);

        Assert.Contains("Email is blank", Assert.Single(result.Errors).Message);
    }

    // ─── The template and the export ────────────────────────────────────

    [Fact]
    public async Task TheTemplatesExampleRowIsNotImported()
    {
        var h = Make();
        var template = await h.Service.BuildTemplateAsync(TabularFormat.Csv);

        var result = await h.Service.ImportAsync(template.Content, TabularFormat.Csv);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(0, result.Created);
        Assert.Empty(h.Employees.Created);
    }

    // The XLSX leads with the READ ME warning, so the import has to find the
    // data by sheet name rather than taking the first sheet.
    [Fact]
    public async Task TheXlsxTemplateLeadsWithTheGuide_AndStillImports()
    {
        var h = Make();
        var template = await h.Service.BuildTemplateAsync(TabularFormat.Xlsx);

        var sheets = TabularReader.ReadAllSheets(template.Content, TabularFormat.Xlsx);
        Assert.Equal(
            [EmployeeImportSheet.ReadMeSheetName, EmployeeImportSheet.SheetName, EmployeeImportSheet.ColumnsSheetName],
            sheets.Select(s => s.Name));
        Assert.Contains(sheets[0].Rows.SelectMany(r => r), c => c.Contains("ERASES"));
        Assert.Equal(EmployeeImportSheet.Columns.Count + 1, sheets[2].Rows.Count);   // header + one per column

        var result = await h.Service.ImportAsync(template.Content, TabularFormat.Xlsx);
        Assert.True(result.Ok, result.Message);
        Assert.Equal(0, result.Created);
    }

    // Export, import back with ERASE chosen. If the export left any column
    // blank that the record actually has (Date of Birth used to be), this
    // would wipe it.
    [Fact]
    public async Task TheExportImportsBackUnchanged_EvenInEraseMode()
    {
        var h = Make(
            [Member("usr-1", "aisyah@example.com"), Member("usr-2", "chan@example.com", role: "Supervisor")],
            [Profile("usr-1"), Profile("usr-2")]);

        var export = await h.Service.ExportAsync(TabularFormat.Csv);
        var result = await Erase(h.Service, export.Content);

        Assert.True(result.Ok, string.Join(" | ", result.Errors.Select(e => e.Message)));
        Assert.Equal(0, result.Created);
        Assert.Equal(2, result.Updated);

        var back = h.Employees.Updated.Single(u => u.Id == "usr-2").Dto;
        Assert.Equal("Supervisor", back.Role);
        Assert.Equal("E-001", back.EmployeeNumber);
        Assert.Equal("Site Engineer", back.JobTitle);
        Assert.Equal("pol-full", back.PolicyId);

        var profile = h.Profiles.Saves.Single(s => s.UserId == "usr-2").Dto;
        Assert.Equal(new DateTime(1990, 1, 1), profile.DateOfBirth);
        Assert.Equal("Maybank", profile.BankName);
        Assert.Equal(5000m, profile.MonthlySalary);
        Assert.True(profile.HasPr);
        Assert.False(profile.IsResident);
    }

    [Fact]
    public async Task TheExportWritesPolicyAndShiftNamesNotIds()
    {
        var h = Make(Member("usr-1", "aisyah@example.com"));

        var text = Encoding.UTF8.GetString((await h.Service.ExportAsync(TabularFormat.Csv)).Content);

        Assert.Contains("Full-time", text);
        Assert.Contains("Office Hours", text);
        Assert.DoesNotContain("pol-full", text);
        Assert.DoesNotContain("shift-office", text);
    }

    // A password is generated per created account and returned once. An export
    // is a file that sits in Downloads; it must never carry one.
    [Fact]
    public async Task TheExportCarriesNoPasswordColumn()
    {
        var h = Make(Member("usr-1", "aisyah@example.com"));

        var export = await h.Service.ExportAsync(TabularFormat.Csv);

        Assert.DoesNotContain("assword", Encoding.UTF8.GetString(export.Content));
    }

    // The employee spreadsheet is the bulk way to FIX records, and it has no
    // effective date or reason — so a salary edited there is a correction,
    // not a raise in the salary history.
    [Fact]
    public async Task ASalaryEditedByTheSpreadsheet_IsACorrection()
    {
        var h = Make([Member("usr-1", "aisyah@example.com")], [Profile("usr-1")]);

        var result = await h.Service.ImportAsync(Csv(Row(
            "aisyah@example.com", extra: [("monthlySalary", "6000")])), TabularFormat.Csv);

        Assert.True(result.Ok, string.Join(" | ", result.Errors.Select(e => e.Message)));
        var saved = Assert.Single(h.Profiles.Saves).Dto;
        Assert.Equal(6000m, saved.MonthlySalary);
        Assert.True(saved.SalaryChangeIsCorrection);
    }

    // ─── Export with chosen fields ──────────────────────────────────────

    // Every column is offered under exactly one heading in the export dialog,
    // so none can be added without deciding where people will find it.
    [Fact]
    public void EveryColumnIsInExactlyOneExportGroup()
    {
        var grouped = EmployeeImportSheet.Groups.SelectMany(g => g.Keys).ToList();

        Assert.Equal(grouped.Count, grouped.Distinct().Count());
        Assert.Equal(
            EmployeeImportSheet.Columns.Select(c => c.Key).OrderBy(k => k),
            grouped.OrderBy(k => k));
    }

    // The chosen columns, in the sheet's own order whatever order they were
    // ticked in, and nothing else.
    [Fact]
    public async Task AnExportOfChosenFields_HasOnlyThoseColumnsInSheetOrder()
    {
        var h = Make([Member("usr-1", "aisyah@example.com")], [Profile("usr-1")]);

        var export = await h.Service.ExportSelectedAsync(
            TabularFormat.Csv, ["monthlySalary", "name", "employeeNumber"], includeArchived: true);

        var lines = Encoding.UTF8.GetString(export!.Content)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal("Name,Employee No,Monthly Salary", lines[0].TrimStart('\uFEFF'));
        Assert.Equal(2, lines.Length);
        Assert.EndsWith("5000.00", lines[1]);
    }

    // Asking for a payroll column without Payroll access gets nothing for it —
    // the field list is a wish list, not a way round the grant.
    [Fact]
    public async Task AChosenPayrollField_IsDroppedWithoutPayrollAccess()
    {
        var h = Make([Member("usr-1", "aisyah@example.com")], [Profile("usr-1")], payrollAccess: false);

        var fields = await h.Service.ExportFieldsAsync();
        var export = await h.Service.ExportSelectedAsync(
            TabularFormat.Csv, ["name", "monthlySalary", "bankAccountNumber"], includeArchived: true);
        var onlyPayroll = await h.Service.ExportSelectedAsync(
            TabularFormat.Csv, ["monthlySalary"], includeArchived: true);

        Assert.DoesNotContain(fields, f => f.Key == "monthlySalary");
        Assert.Contains(fields, f => f.Key == "phone" && f.Group == "Contact & address");
        var text = Encoding.UTF8.GetString(export!.Content);
        Assert.DoesNotContain("Monthly Salary", text);
        Assert.DoesNotContain("112233445566", text);
        Assert.Null(onlyPayroll);   // nothing left to export
    }

    [Fact]
    public async Task AnExportCanLeaveOutArchivedEmployees()
    {
        var archived = Profile("usr-2");
        archived.IsArchived = true;
        var h = Make(
            [Member("usr-1", "aisyah@example.com"), Member("usr-2", "chan@example.com")],
            [Profile("usr-1"), archived]);

        var active = Encoding.UTF8.GetString((await h.Service.ExportSelectedAsync(
            TabularFormat.Csv, ["email"], includeArchived: false))!.Content);
        var everyone = Encoding.UTF8.GetString((await h.Service.ExportSelectedAsync(
            TabularFormat.Csv, ["email"], includeArchived: true))!.Content);

        Assert.DoesNotContain("chan@example.com", active);
        Assert.Contains("chan@example.com", everyone);
    }

    [Theory]
    [InlineData(TabularFormat.Xlsx, "employee-details.xlsx")]
    [InlineData(TabularFormat.Pdf, "employee-details.pdf")]
    public async Task AChosenFieldExport_ComesAsExcelOrPdf(TabularFormat format, string fileName)
    {
        var h = Make([Member("usr-1", "aisyah@example.com")], [Profile("usr-1")]);

        var export = await h.Service.ExportSelectedAsync(format, ["name", "email", "phone"], includeArchived: true);

        Assert.Equal(fileName, export!.FileName);
        Assert.NotEmpty(export.Content);
        if (format == TabularFormat.Pdf) Assert.Equal("%PDF", Encoding.ASCII.GetString(export.Content, 0, 4));
    }

    // ─── Payroll access ─────────────────────────────────────────────────

    // Manage Employee hides payroll from an admin whose grant leaves it out;
    // the spreadsheet must not be the way around that.
    [Fact]
    public async Task WithoutPayrollAccess_TheTemplateAndExportLeaveOutPayrollColumns()
    {
        var h = Make([Member("usr-1", "aisyah@example.com")], [Profile("usr-1")], payrollAccess: false);

        var template = Encoding.UTF8.GetString((await h.Service.BuildTemplateAsync(TabularFormat.Csv)).Content);
        var export = Encoding.UTF8.GetString((await h.Service.ExportAsync(TabularFormat.Csv)).Content);

        foreach (var text in new[] { template, export })
        {
            Assert.Contains("Employee No", text);
            Assert.Contains("Phone", text);
            Assert.DoesNotContain("Monthly Salary", text);
            Assert.DoesNotContain("Bank Account No", text);
            Assert.DoesNotContain("IC / Passport No", text);
        }
        Assert.DoesNotContain("112233445566", export);
    }

    [Fact]
    public async Task WithoutPayrollAccess_PayrollColumnsInAFileAreIgnoredAndSaidSo()
    {
        var h = Make([Member("usr-1", "aisyah@example.com")], [Profile("usr-1")], payrollAccess: false);

        // A full file (someone else's export), in Erase mode — the payroll
        // columns must neither be written nor erased.
        var result = await Erase(h.Service, Csv(Row(
            "aisyah@example.com", "Aisyah", "Employee", "E-001",
            extra: [("monthlySalary", "9999"), ("phone", "012-000 0000")])));

        Assert.True(result.Ok, string.Join(" | ", result.Errors.Select(e => e.Message)));
        var saved = Assert.Single(h.Profiles.Saves).Dto;
        Assert.Equal(5000m, saved.MonthlySalary);        // untouched, not 9999, not erased
        Assert.Equal("Maybank", saved.BankName);
        Assert.Equal("012-000 0000", saved.Phone);        // non-payroll still applies
        Assert.Contains(result.Warnings, w => w.Row == 1 && w.Message.Contains("doesn't include Payroll"));
    }

    // ─── Nationality ────────────────────────────────────────────────────

    [Fact]
    public async Task AnUnrecognisedNationalityImportsAsTypedWithAWarning()
    {
        var h = Make([Member("usr-1", "aisyah@example.com")], [Profile("usr-1")]);

        var result = await h.Service.ImportAsync(Csv(
            Row("aisyah@example.com", extra: [("nationality", "Atlantean")])), TabularFormat.Csv);

        Assert.True(result.Ok);
        Assert.Equal(1, result.Updated);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(2, warning.Row);
        Assert.Contains("Atlantean", warning.Message);
    }

    [Fact]
    public async Task ARecognisedNationalityRaisesNoWarning()
    {
        var h = Make([Member("usr-1", "aisyah@example.com")], [Profile("usr-1")]);

        var result = await h.Service.ImportAsync(Csv(
            Row("aisyah@example.com", extra: [("nationality", "Malaysia")])), TabularFormat.Csv);

        Assert.Empty(result.Warnings);
    }

    // ─── Checking only (FAH's import card) ──────────────────────────────

    [Fact]
    public async Task CheckingOnly_CountsWhatWouldHappen_AndSavesNothing()
    {
        var h = Make([Member("u1", "existing@x.test")], [Profile("u1")]);
        var file = Csv(
            Row("existing@x.test", jobTitle: "Lead"),
            NewRow("new@x.test"),
            NewRow("new@x.test", number: "EMP-101"),   // a repeat: the update it would be
            Row("broken@x.test", name: "No Number"));

        var result = await h.Service.ImportAsync(file, TabularFormat.Csv, checkOnly: true);

        Assert.Equal(1, result.Created);
        Assert.Equal(2, result.Updated);
        Assert.Equal(5, Assert.Single(result.Errors).Row);
        Assert.Empty(h.Employees.Created);
        Assert.Empty(h.Employees.Updated);
        Assert.Empty(result.CreatedAccounts);
    }

    // ─── Doubles ────────────────────────────────────────────────────────

    internal sealed class FakeModuleAccess(bool payroll) : AltomateHR.Api.Modules.Organizations.IModuleAccessService
    {
        private static readonly string[] Base = ["employees", "leave", "teams", "policies", "overtime"];

        public Task<IReadOnlyCollection<string>> GetEnabledModulesAsync() =>
            Task.FromResult<IReadOnlyCollection<string>>(payroll ? [.. Base, "payroll"] : Base);

        public Task<IReadOnlyCollection<string>> GetOrgModulesAsync() =>
            Task.FromResult<IReadOnlyCollection<string>>([.. Base, "payroll"]);
    }

    internal sealed class FakeEmployeeService : IEmployeeService
    {
        public Task<SetPasswordResult> SetPasswordAsync(string userId, string newPassword) =>
            Task.FromResult(new SetPasswordResult(true, null));

        private readonly List<EmployeeDto> _existing;

        public FakeEmployeeService(IEnumerable<EmployeeDto> existing) => _existing = [.. existing];

        public List<CreateEmployeeDto> Created { get; } = [];
        public List<(string Id, UpdateEmployeeDto Dto)> Updated { get; } = [];

        public Task<IEnumerable<EmployeeDto>> GetAllAsync() =>
            Task.FromResult<IEnumerable<EmployeeDto>>(_existing);

        public Task<EmployeeSaveResult> CreateAsync(CreateEmployeeDto dto)
        {
            Created.Add(dto);
            return Task.FromResult(new EmployeeSaveResult(
                true, new EmployeeDto { Id = $"new-{dto.Email}", Email = dto.Email }, null));
        }

        public Task<EmployeeSaveResult> UpdateAsync(string id, UpdateEmployeeDto dto)
        {
            Updated.Add((id, dto));
            return Task.FromResult(new EmployeeSaveResult(true, new EmployeeDto { Id = id }, null));
        }
    }

    // Profiles held as entities (what the export reads through the directory)
    // and handed out as DTOs (what the import edits) — converted through JSON,
    // since the two share their field names. GetAsync returns a COPY, so a row
    // that fails and is never saved can't leave its edits behind in the store.
    internal sealed class FakeProfileService(IEnumerable<EmployeeProfile> profiles) : IEmployeeProfileService
    {
        public Task<IReadOnlyList<IdentityDocumentsDto>> GetIdentityDocumentsAsync() =>
            Task.FromResult<IReadOnlyList<IdentityDocumentsDto>>([]);

        public Dictionary<string, EmployeeProfile> Store { get; } =
            profiles.ToDictionary(p => p.UserId);

        public List<(string UserId, EmployeeProfileDto Dto)> Saves { get; } = [];

        public Task<EmployeeProfileDto?> GetAsync(string userId)
        {
            var dto = Store.TryGetValue(userId, out var entity)
                ? JsonSerializer.Deserialize<EmployeeProfileDto>(JsonSerializer.Serialize(entity))!
                : new EmployeeProfileDto();
            dto.Id = userId;
            return Task.FromResult<EmployeeProfileDto?>(dto);
        }

        public Task<EmployeeProfileDto?> SaveAsync(string userId, EmployeeProfileDto dto)
        {
            Saves.Add((userId, dto));
            var entity = JsonSerializer.Deserialize<EmployeeProfile>(JsonSerializer.Serialize(dto))!;
            entity.UserId = userId;
            Store[userId] = entity;
            return Task.FromResult<EmployeeProfileDto?>(dto);
        }
    }

    private sealed class FakeDirectory(FakeProfileService profiles, List<User> users) : IDirectoryService
    {
        public Task<List<EmployeeProfile>> GetProfilesForCurrentOrgAsync() =>
            Task.FromResult(profiles.Store.Values.ToList());

        public Task<List<User>> GetUsersAsync() => Task.FromResult(users);

        public Task<OrganizationMembership?> GetMembershipForUserAsync(string userId) => throw new NotSupportedException();
        public Task<List<OrganizationMembership>> GetMembershipsForCurrentOrgAsync() => throw new NotSupportedException();
        public Task<OrganizationMembership?> GetMembershipAsync(string organizationId, string userId) =>
            throw new NotSupportedException();
        public Task<List<OrganizationMembership>> GetMembershipsByUserAsync(string userId) =>
            throw new NotSupportedException();
        public Task<int> CountMembershipsByShiftAsync(string shiftId) => throw new NotSupportedException();
        public Task<User?> GetUserAsync(string id) => throw new NotSupportedException();
    }

    // Only GetAllAsync is exercised; the rest exist because the interface is
    // wide and the import only ever asks it one question.
    private sealed class FakePolicyService : IPolicyService
    {
        public Task<IEnumerable<PolicyDto>> GetAllAsync() =>
            Task.FromResult<IEnumerable<PolicyDto>>(
            [
                new() { Id = "pol-full", Name = "Full-time" },
                new() { Id = "pol-probation", Name = "Probation" },
            ]);

        public Task<PolicySaveResult> CreateAsync(SavePolicyDto dto) => throw new NotSupportedException();
        public Task<PolicySaveResult> UpdateAsync(string id, SavePolicyDto dto) => throw new NotSupportedException();
        public Task<PolicySaveResult> SetArchivedAsync(string id, bool archived) => throw new NotSupportedException();
        public Task<PolicySaveResult> SetDefaultAsync(string id) => throw new NotSupportedException();
        public Task<EmployeePolicy?> GetEffectivePolicyAsync(string employeeId) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, EmployeePolicy>> GetEffectivePoliciesForEmployeesAsync(
            IEnumerable<string> employeeIds) => throw new NotSupportedException();
        public Task<bool> RequiresGeofenceAsync(string employeeId) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, double>> GetLeaveEntitlementsAsync(string employeeId, int year) =>
            throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>>
            GetLeaveEntitlementsForEmployeesAsync(IEnumerable<string> employeeIds, int year) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<EmployeePolicy>> GetAllAcrossOrgsAsync() => throw new NotSupportedException();
        public Task<IReadOnlyList<PolicyLeaveEntitlement>> GetAllPolicyEntitlementsAsync() =>
            throw new NotSupportedException();
    
    // Module access is not what these tests are about; full access keeps them
    // on topic.
    public Task<AltomateHR.Api.Modules.Policies.PolicyModuleAccess> GetModuleAccessAsync(string employeeId) =>
        Task.FromResult(AltomateHR.Api.Modules.Policies.PolicyModuleAccess.All);
}

    private sealed class FakeShiftService : IShiftService
    {
        public Task<IEnumerable<ShiftDto>> GetAllAsync() =>
            Task.FromResult<IEnumerable<ShiftDto>>(
                [new() { Id = "shift-office", Name = "Office Hours" }]);

        public Task<IEnumerable<ShiftDto>> GetForProjectAsync(string projectId) => throw new NotSupportedException();
        public Task<ShiftSaveResult> CreateAsync(CreateShiftDto dto) => throw new NotSupportedException();
        public Task<ShiftSaveResult> UpdateAsync(string id, UpdateShiftDto dto) => throw new NotSupportedException();
        public Task<ShiftDeleteResult> DeleteAsync(string id) => throw new NotSupportedException();
        public Task<ShiftSaveResult> SetDefaultAsync(string id) => throw new NotSupportedException();
        public Task<ShiftSaveResult> SetArchivedAsync(string id, bool archived) => throw new NotSupportedException();
        public Task<Shift?> GetEffectiveShiftAsync(string employeeId) => throw new NotSupportedException();
        public Task<Shift?> GetByIdAsync(string id) => throw new NotSupportedException();
    }
}
