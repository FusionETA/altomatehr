using System.Globalization;
using AltomateHR.Api.Common.Tabular;
using AltomateHR.Api.Modules.Payroll.Entities;

namespace AltomateHR.Api.Modules.Payroll;

// Reading a year of historical payroll out of a spreadsheet.
//
// This is what makes a mid-year migration possible: PCB annualises against
// the year to date, so an org that switches systems in July gets every
// remaining month wrong unless January through June are on file. The months
// are imported as SUBMITTED runs marked `IMPORTED`, and their figures are
// taken EXACTLY as typed — never recomputed. They were paid; what this
// engine would have calculated is beside the point.
//
// Sheet shape, one block per employee:
//
//     Employee Name | Personal ID | Basic Salary | PCB | ... (the header row,
//                                                  carrying YTD totals)
//     January       |             | 5000.00      | 110 | ...
//     February      |             | 5000.00      | 110 | ...
//     … twelve month rows …
//
// Pure: no EF, no clock. Byte-level column matching lives here so the
// service can stay about persistence.
public static class YtdImportParser
{
    // Matched case-insensitively with whitespace collapsed, so "Employee EPF"
    // and "employee  epf" are the same column. Order does not matter — the
    // header text is the contract, not the position.
    private static readonly IReadOnlyDictionary<string, string> MandatoryColumns =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["basic salary"] = nameof(YtdMonthAmounts.BasicSalary),
            ["pcb"] = nameof(YtdMonthAmounts.Pcb),
            ["employee epf"] = nameof(YtdMonthAmounts.EpfEmployee),
            ["employee socso"] = nameof(YtdMonthAmounts.SocsoEmployee),
            ["employee eis"] = nameof(YtdMonthAmounts.EisEmployee),
            ["employer epf"] = nameof(YtdMonthAmounts.EpfEmployer),
            ["employer socso"] = nameof(YtdMonthAmounts.SocsoEmployer),
            ["employer eis"] = nameof(YtdMonthAmounts.EisEmployer),
        };

    // Everything else routes through a payroll category, so an imported
    // bonus feeds next month's additional-remuneration base exactly as a
    // computed one would. Several spellings map to one category on purpose —
    // the sheet came from another system, not from us.
    private static readonly IReadOnlyDictionary<string, string> OptionalColumns =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bonus"] = PayrollAdjustmentCategories.WagesBonusAnnual,
            ["annual bonus"] = PayrollAdjustmentCategories.WagesBonusAnnual,
            ["commission"] = PayrollAdjustmentCategories.WagesCommission,
            ["overtime"] = PayrollAdjustmentCategories.WagesOvertime,
            ["ot"] = PayrollAdjustmentCategories.WagesOvertime,
            ["service charge"] = PayrollAdjustmentCategories.WagesServiceCharge,
            ["arrears"] = PayrollAdjustmentCategories.WagesArrears,
            ["director fee"] = PayrollAdjustmentCategories.WagesDirectorFee,
            ["travel allowance"] = PayrollAdjustmentCategories.AllowanceTravelPrivate,
            ["travel/petrol allowance"] = PayrollAdjustmentCategories.AllowanceTravelPrivate,
            ["petrol allowance"] = PayrollAdjustmentCategories.AllowanceTravelPrivate,
            ["parking allowance"] = PayrollAdjustmentCategories.AllowanceParking,
            ["meal allowance"] = PayrollAdjustmentCategories.AllowanceMeal,
            ["phone allowance"] = PayrollAdjustmentCategories.AllowancePhoneFixed,
            ["other allowance"] = PayrollAdjustmentCategories.AllowanceStandard,
            // The reference system's own template spellings, so a sheet
            // exported from it imports here without being re-headed.
            ["phone/broadband allowance"] = PayrollAdjustmentCategories.AllowancePhoneFixed,
            ["broadband allowance"] = PayrollAdjustmentCategories.AllowancePhoneFixed,
            ["unpaid leave"] = PayrollAdjustmentCategories.DeductUnpaidLeave,
            ["net salary deduction"] = PayrollAdjustmentCategories.DeductMiscellaneous,
            // The labels these two had before C3 and C4 were split, so a sheet
            // headed with them still imports.
            ["tp1 · education fees (self)"] = PayrollAdjustmentCategories.DeductTp1EducationFees,
            ["tp1 · serious disease / fertility / medical"] = PayrollAdjustmentCategories.DeductTp1SeriousDiseaseMedical,
        };

    // Every adjustment category, addressable by its own label.
    //
    // The alias table above is the friendly spellings another payroll system
    // is likely to use. This is the rest of the catalogue — 46 categories,
    // including the whole deduction set and the benefits in kind, which the
    // importer simply could not accept before: an "Unpaid Leave" or
    // "Living Accommodation" column was reported as unrecognised and dropped.
    //
    // Built once. Aliases win on a clash, since they are the deliberate
    // mapping and a label collision would otherwise silently reroute one.
    private static readonly IReadOnlyDictionary<string, string> CategoryLabels =
        PayrollAdjustmentCategories.All.Values
            .GroupBy(m => Normalise(m.Label), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Code, StringComparer.Ordinal);

    // SKBBK (Skim LINDUNG 24 Jam), employee share.
    //
    // Not a category — it is a statutory contribution like EPF, and it has to
    // reach the payslip's own SkbbkEmployee field so it counts toward the
    // RM 350 PERKESO relief. Folding it into a generic deduction column makes
    // net pay right and the filing wrong.
    //
    // OPTIONAL because the scheme only started 1 Jun 2026: a history load
    // covering earlier months has no such column, and a missing one reads as 0.
    private static readonly IReadOnlySet<string> SkbbkColumns =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "employee skbbk",
            "skbbk",
            "skbbk employee",
        };

    // HRDF and zakat are employer/statutory columns rather than categories,
    // so they land on their own payslip fields like the mandatory set.
    //
    // HRDF goes by several names: PayrollPanda exports it as "Employer HRDF
    // Levy", others say "HRD Corp levy". Only "HRDF" used to match, so a
    // PayrollPanda history file's levy was reported unrecognised and every
    // imported month carried HRDF 0.
    private static readonly IReadOnlySet<string> HrdfColumns =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "hrdf",
            "hrdf levy",
            "employer hrdf",
            "employer hrdf levy",
            "hrdf employer",
            "hrdf (employer)",
            "hrd corp",
            "hrd corp levy",
            "employer hrd corp levy",
        };
    private const string ZakatHeader = "zakat";
    private const string Cp38Header = "cp38";

    private static readonly string[] MonthNames =
    [
        "january", "february", "march", "april", "may", "june",
        "july", "august", "september", "october", "november", "december",
    ];

    public sealed record Result(
        IReadOnlyList<YtdEmployeeRows> Employees,
        IReadOnlyList<string> Errors,
        // Headers present in the sheet that nothing recognised. Reported
        // rather than ignored: a mistyped "Bonis" column silently dropping a
        // year of bonuses is exactly the failure this import must not have.
        IReadOnlyList<string> UnrecognisedColumns)
    {
        public bool Ok => Errors.Count == 0;
    }

    public sealed record YtdEmployeeRows(
        string EmployeeName,
        string? PersonalId,
        // One entry per month that carried any figure at all. A month the
        // employee had not joined yet is simply absent.
        IReadOnlyList<YtdMonthAmounts> Months);

    public sealed record YtdMonthAmounts
    {
        public required int Month { get; init; }

        public decimal BasicSalary { get; init; }
        public decimal Pcb { get; init; }
        public decimal Cp38 { get; init; }
        public decimal Zakat { get; init; }
        public decimal EpfEmployee { get; init; }
        public decimal EpfEmployer { get; init; }
        public decimal SocsoEmployee { get; init; }
        public decimal SocsoEmployer { get; init; }
        public decimal EisEmployee { get; init; }
        public decimal EisEmployer { get; init; }
        public decimal Hrdf { get; init; }

        // Employee SKBBK. 0 for any month before June 2026, and for any sheet
        // that simply doesn't carry the column.
        public decimal SkbbkEmployee { get; init; }

        // Category code → amount, from the optional columns.
        public IReadOnlyDictionary<string, decimal> CategoryAmounts { get; init; }
            = new Dictionary<string, decimal>();

        // The categories, bucketed the way PayslipCalculator buckets a computed
        // month — because an imported payslip sits beside computed ones in
        // every report that reads these fields.
        //
        // Previously everything non-NonCash was simply added to gross. That was
        // only ever right because the importer accepted earnings and nothing
        // else; the moment it takes a deduction column, adding it to gross pays
        // the employee MORE for money withheld from them.

        // Cash earnings. These make gross.
        public decimal Allowances => SumWhere(m => m.Kind == PayslipLineKind.ALLOWANCE && !m.NonCash);

        // A benefit in kind is taxable income but not money: never in gross,
        // never in net, still on Form EA.
        public decimal BenefitsInKind => SumWhere(m => m.Kind == PayslipLineKind.ALLOWANCE && m.NonCash);

        public decimal Reimbursements => SumWhere(m => m.Kind == PayslipLineKind.REIMBURSEMENT);

        // Lost earnings — unpaid leave. Comes off GROSS and is deliberately
        // absent from the deductions total: subtracting it in both places docks
        // the employee twice for one absence.
        public decimal GrossReducingDeductions =>
            SumWhere(m => m.Kind == PayslipLineKind.DEDUCTION && m.ReducesGross);

        // Withheld from the payout only. Cash-neutral rows are excluded — they
        // lower PCB but take nothing from the payslip, because the employee
        // already paid the third party directly.
        public decimal NetOnlyDeductions =>
            SumWhere(m => m.Kind == PayslipLineKind.DEDUCTION && !m.ReducesGross && !m.CashNeutral);

        // Payslip.Zakat as a computed month holds it: everything that offsets
        // PCB. That is the Zakat column plus self-paid zakat and the departure
        // levy, when the sheet gives those their own columns.
        public decimal PcbOffsets =>
            Zakat + SumWhere(m => m.Kind == PayslipLineKind.DEDUCTION && m.OffsetsPcb);

        // Additional PCB the employee asked for: remitted with PCB, held apart
        // from it. Already in NetOnlyDeductions, so net does not subtract it again.
        public decimal VoluntaryPcb =>
            SumWhere(m => m.Kind == PayslipLineKind.DEDUCTION && m.AddsToStandardPcb);

        // An unknown code counts as a cash allowance, which is what the import
        // service assumes when it writes the line item.
        private decimal SumWhere(Func<PayrollAdjustmentCategoryMeta, bool> predicate) =>
            CategoryAmounts.Sum(kv =>
            {
                var meta = PayrollAdjustmentCategories.Find(kv.Key);
                if (meta is null)
                    return predicate(UnknownAsAllowance) ? kv.Value : 0m;
                return predicate(meta) ? kv.Value : 0m;
            });

        private static readonly PayrollAdjustmentCategoryMeta UnknownAsAllowance = new()
        {
            Code = "",
            Label = "",
            Kind = PayslipLineKind.ALLOWANCE,
            SubjectToEpf = false,
            SubjectToSocso = false,
            SubjectToEis = false,
            SubjectToPcb = true,
            SubjectToHrdf = false,
        };

        // Matches PayslipCalculator: earnings plus reimbursements, less the
        // deductions that represent earnings never made.
        public decimal Gross =>
            BasicSalary + Allowances + Reimbursements - GrossReducingDeductions;

        // Mirrors PayslipCalculator's own net: gross less the employee-side
        // statutory contributions, then PCB and the net-only deductions.
        // SKBBK belongs in that list — it was missing, so an imported June 2026
        // payslip overstated take-home by the whole contribution.
        public decimal Net =>
            Gross - (EpfEmployee + SocsoEmployee + EisEmployee + SkbbkEmployee
                     + Pcb + Cp38 + Zakat + NetOnlyDeductions);
    }

    public static Result Parse(byte[] content, TabularFormat format)
    {
        IReadOnlyList<IReadOnlyList<string>> rows;

        try
        {
            // The reference system's workbook leads with an instructions sheet
            // and keeps the data on the second, so taking sheet one would read
            // prose and report the file as empty. Take the first sheet that
            // actually carries a header row, and only fall back to sheet one
            // so a single-sheet file still reports its own error.
            var sheets = TabularReader.ReadAllSheets(content, format);
            rows = sheets.FirstOrDefault(sheet => FindHeaderRow(sheet.Rows) >= 0)?.Rows
                   ?? sheets.FirstOrDefault()?.Rows
                   ?? [];
        }
        catch (Exception ex)
        {
            return new Result([], [$"That file could not be read: {ex.Message}"], []);
        }

        if (rows.Count < 2)
        {
            return new Result([], ["The sheet is empty."], []);
        }

        var headerIndex = FindHeaderRow(rows);
        if (headerIndex < 0)
        {
            return new Result([], [
                "No header row found. The sheet needs a row containing 'Employee Name' and "
                + "'Basic Salary'.",
            ], []);
        }

        var header = rows[headerIndex];
        var (columns, unrecognised) = MapColumns(header);

        // WHICH column holds the employee name is read from the header too.
        // That column does double duty: on a block's first row it carries the
        // name, and on the twelve rows under it the month. Detecting the row
        // TYPE by position would mean column order only appeared not to
        // matter — reorder the sheet and every row would be misread.
        var nameColumn = IndexOf(header, "employee name");
        if (nameColumn < 0) nameColumn = IndexOf(header, "full name");
        var idColumn = IndexOf(header, "personal id");

        var missing = MandatoryColumns.Values
            .Where(field => !columns.Values.Any(c => c.Field == field))
            .ToList();

        if (missing.Count > 0)
        {
            var labels = MandatoryColumns
                .Where(kv => missing.Contains(kv.Value))
                .Select(kv => kv.Key);

            return new Result([], [
                "These required columns are missing: " + string.Join(", ", labels) + ".",
            ], unrecognised);
        }

        return ReadEmployees(rows, headerIndex, nameColumn, idColumn, columns, unrecognised);
    }

    // The header row is wherever "employee name" and "basic salary" both
    // appear — the template carries title and instruction rows above it, and
    // an admin may well add their own.
    private static int FindHeaderRow(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        for (var i = 0; i < Math.Min(rows.Count, 20); i++)
        {
            var cells = rows[i].Select(Normalise).ToList();

            // "Full Name" is the reference system's label for the same column.
            var hasName = cells.Contains("employee name") || cells.Contains("full name");
            if (hasName && cells.Contains("basic salary")) return i;
        }

        return -1;
    }

    private sealed record Column(string Field, bool IsCategory);

    private static int IndexOf(IReadOnlyList<string> header, string name)
    {
        for (var i = 0; i < header.Count; i++)
        {
            if (Normalise(header[i]) == name) return i;
        }

        return -1;
    }

    private static (Dictionary<int, Column> Columns, List<string> Unrecognised) MapColumns(
        IReadOnlyList<string> header)
    {
        var columns = new Dictionary<int, Column>();
        var unrecognised = new List<string>();

        for (var i = 0; i < header.Count; i++)
        {
            var name = Normalise(header[i]);
            if (name.Length == 0) continue;

            // The two identity columns are positional in every other sense
            // but are still matched by name.
            if (name is "employee name" or "full name" or "personal id" or "month") continue;

            if (MandatoryColumns.TryGetValue(name, out var field))
            {
                columns[i] = new Column(field, IsCategory: false);
                continue;
            }

            if (HrdfColumns.Contains(name)) { columns[i] = new(nameof(YtdMonthAmounts.Hrdf), false); continue; }
            if (name == ZakatHeader) { columns[i] = new(nameof(YtdMonthAmounts.Zakat), false); continue; }
            if (name == Cp38Header) { columns[i] = new(nameof(YtdMonthAmounts.Cp38), false); continue; }

            if (SkbbkColumns.Contains(name))
            {
                columns[i] = new(nameof(YtdMonthAmounts.SkbbkEmployee), false);
                continue;
            }

            if (OptionalColumns.TryGetValue(name, out var category))
            {
                columns[i] = new Column(category, IsCategory: true);
                continue;
            }

            // Any other category, by its own label.
            if (CategoryLabels.TryGetValue(name, out var byLabel))
            {
                columns[i] = new Column(byLabel, IsCategory: true);
                continue;
            }

            // A column nobody recognised. Reported, never silently dropped.
            unrecognised.Add(header[i].Trim());
        }

        return (columns, unrecognised);
    }

    private static Result ReadEmployees(
        IReadOnlyList<IReadOnlyList<string>> rows,
        int headerIndex,
        int nameColumn,
        int idColumn,
        Dictionary<int, Column> columns,
        List<string> unrecognised)
    {
        var employees = new List<YtdEmployeeRows>();
        var errors = new List<string>();

        string? currentName = null;
        string? currentId = null;
        var months = new List<YtdMonthAmounts>();

        // Where the current block's name row was, and whether the admin typed
        // amounts on it. Both only exist to catch the mistake below.
        var currentNameRow = 0;
        var currentNameRowHadAmounts = false;

        void Flush()
        {
            if (currentName is null) return;

            // The name row's amount columns are ignored by design (see above) —
            // which, filled in with no month rows beneath, produced a file that
            // imported cleanly and brought in nothing at all. Silence was the
            // worst possible answer there, so it is now an error that says
            // where the figures should have gone.
            if (months.Count == 0 && currentNameRowHadAmounts)
            {
                errors.Add(
                    $"Row {currentNameRow}: the amounts on the \"{currentName}\" row are ignored — "
                    + "YTD figures belong on the month rows beneath it, not on the employee's own row.");
            }

            employees.Add(new YtdEmployeeRows(currentName, currentId, [.. months]));
            months = [];
        }

        for (var r = headerIndex + 1; r < rows.Count; r++)
        {
            var row = rows[r];
            if (row.Count == 0) continue;

            if (row.All(c => c.Trim().Length == 0)) continue;

            var label = nameColumn < row.Count ? row[nameColumn].Trim() : string.Empty;
            if (label.Length == 0) continue;

            var monthIndex = MonthIndex(label);

            if (monthIndex is null)
            {
                // A non-month first cell starts a new employee block. The
                // header row of a block carries YTD totals we deliberately
                // ignore — they are for the admin's eye, and recomputing
                // them from the month rows is what makes the import
                // self-consistent.
                Flush();
                currentName = label;
                currentId = idColumn >= 0 && idColumn < row.Count
                    ? StripIdPrefix(NullIfBlank(row[idColumn]))
                    : null;
                currentNameRow = r + 1;
                currentNameRowHadAmounts = HasAnyAmount(row, columns);
                continue;
            }

            if (currentName is null)
            {
                errors.Add($"Row {r + 1}: a month row appears before any employee name.");
                continue;
            }

            var amounts = ReadMonth(row, monthIndex.Value, columns, r, errors);

            // A month with nothing in it is a month the employee was not
            // paid — before they joined, say. Skipped rather than imported
            // as a zero payslip nobody was given.
            if (amounts is not null && amounts.Gross > 0m) months.Add(amounts);
        }

        Flush();

        if (employees.Count == 0 && errors.Count == 0)
        {
            errors.Add("No employees found in the sheet.");
        }

        return new Result(employees, errors, unrecognised);
    }

    private static YtdMonthAmounts? ReadMonth(
        IReadOnlyList<string> row,
        int month,
        Dictionary<int, Column> columns,
        int rowNumber,
        List<string> errors)
    {
        var values = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var categories = new Dictionary<string, decimal>(StringComparer.Ordinal);

        foreach (var (index, column) in columns)
        {
            if (index >= row.Count) continue;

            var raw = row[index];
            if (string.IsNullOrWhiteSpace(raw)) continue;

            if (!TryAmount(raw, out var amount))
            {
                errors.Add($"Row {rowNumber + 1}: '{raw.Trim()}' is not a number.");
                continue;
            }

            if (column.IsCategory)
            {
                // Two headers can map to one category — sum rather than
                // overwrite, or the second column silently wins.
                categories.TryGetValue(column.Field, out var running);
                categories[column.Field] = running + amount;
            }
            else
            {
                values[column.Field] = amount;
            }
        }

        decimal Get(string field) => values.GetValueOrDefault(field);

        return new YtdMonthAmounts
        {
            Month = month,
            BasicSalary = Get(nameof(YtdMonthAmounts.BasicSalary)),
            Pcb = Get(nameof(YtdMonthAmounts.Pcb)),
            Cp38 = Get(nameof(YtdMonthAmounts.Cp38)),
            Zakat = Get(nameof(YtdMonthAmounts.Zakat)),
            EpfEmployee = Get(nameof(YtdMonthAmounts.EpfEmployee)),
            EpfEmployer = Get(nameof(YtdMonthAmounts.EpfEmployer)),
            SocsoEmployee = Get(nameof(YtdMonthAmounts.SocsoEmployee)),
            SocsoEmployer = Get(nameof(YtdMonthAmounts.SocsoEmployer)),
            EisEmployee = Get(nameof(YtdMonthAmounts.EisEmployee)),
            EisEmployer = Get(nameof(YtdMonthAmounts.EisEmployer)),
            Hrdf = Get(nameof(YtdMonthAmounts.Hrdf)),
            SkbbkEmployee = Get(nameof(YtdMonthAmounts.SkbbkEmployee)),
            CategoryAmounts = categories,
        };
    }

    // Tolerant on purpose: the sheet came from another payroll system or a
    // hand-kept spreadsheet, and "RM 5,000.00" is a number an admin typed in
    // good faith.
    private static bool TryAmount(string raw, out decimal amount)
    {
        var cleaned = new string([.. raw
            .Where(c => char.IsDigit(c) || c is '.' or '-')]);

        if (cleaned.Length == 0 || cleaned == "-")
        {
            amount = 0m;
            return true;
        }

        // Rounded to the sen here, once: each figure is stored to two
        // decimals on its own, and cost is derived from them — a raw 589.875
        // stored as 589.88 beside a cost worked out from 589.875 would leave
        // the two a sen apart (and the shown gross with it).
        if (!decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.InvariantCulture, out amount))
            return false;
        amount = Money.Round2(amount);
        return true;
    }

    // Any money column on this row carrying something. Used only to tell a
    // plain grouping row ("Rachel") from one the admin filled in by mistake.
    private static bool HasAnyAmount(IReadOnlyList<string> row, Dictionary<int, Column> columns)
    {
        foreach (var index in columns.Keys)
        {
            if (index < row.Count && TabularCell.Money(row[index]) is > 0m) return true;
        }
        return false;
    }

    // "January", "Jan", "1", "01" all read as month 1.
    private static int? MonthIndex(string cell)
    {
        var name = Normalise(cell);
        if (name.Length == 0) return null;

        for (var i = 0; i < MonthNames.Length; i++)
        {
            if (name == MonthNames[i] || name == MonthNames[i][..3]) return i + 1;
        }

        return int.TryParse(name, out var number) && number is >= 1 and <= 12 ? number : null;
    }

    private static string Normalise(string raw) =>
        string.Join(' ', raw.ToLowerInvariant()
            .Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries));

    private static string? NullIfBlank(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // The template's column order, so the generated sheet and the parser
    // cannot disagree about what a valid file looks like.
    // "NRIC: 001127-08-0576" / "Passport: A1234567" — the reference system
    // labels the kind of document in the same cell. The number is what an
    // employee record is matched on, so the label comes off before matching.
    private static string? StripIdPrefix(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;

        var colon = value.IndexOf(':');
        if (colon < 0) return value.Trim();

        var prefix = value[..colon].Trim();
        if (!prefix.Equals("NRIC", StringComparison.OrdinalIgnoreCase)
            && !prefix.Equals("Passport", StringComparison.OrdinalIgnoreCase))
        {
            return value.Trim();
        }

        return NullIfBlank(value[(colon + 1)..]);
    }

    public static IReadOnlyList<string> TemplateHeaders() =>
    [
        "Employee Name", "Personal ID",
        "Basic Salary", "PCB", "CP38", "Zakat",
        "Employee EPF", "Employer EPF",
        "Employee SOCSO", "Employer SOCSO",
        "Employee EIS", "Employer EIS",
        // Blank for any month before June 2026 — the scheme did not exist, so
        // an older payroll system has nothing to put here.
        "Employee SKBBK",
        "HRDF",
        "Bonus", "Commission", "Overtime", "Other Allowance",
    ];

    public static IReadOnlyList<string> MonthLabels() =>
        [.. MonthNames.Select(m => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(m))];
}
