using System.Text.Json;
using System.Text.Json.Serialization;
using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Employees.Dtos;
using AltomateHR.Api.Modules.LhdnForms.Dtos;
using AltomateHR.Api.Modules.LhdnForms.Pdf;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Payroll;
using AltomateHR.Api.Modules.Policies.Entities;   // SalaryType

namespace AltomateHR.Api.Modules.LhdnForms;

// Assembles the per-employee LHDN form payload and dispatches to the matching
// PDF renderer. Reads other modules only through their public service
// surfaces (IEmployeeProfileService, IDirectoryService, IOrganizationService,
// and payroll's company info + annual figures) — never their repositories —
// per this codebase's module-isolation rule.
public class LhdnFormsService : ILhdnFormsService
{
    private readonly IEmployeeProfileService _profiles;
    private readonly IDirectoryService _directory;
    private readonly IOrganizationService _organizations;
    private readonly ICurrentUser _currentUser;
    private readonly IPayrollCompanyInfoService _companyInfo;
    private readonly IPayrollAnnualReportService _annual;

    public LhdnFormsService(
        IEmployeeProfileService profiles,
        IDirectoryService directory,
        IOrganizationService organizations,
        ICurrentUser currentUser,
        IPayrollCompanyInfoService companyInfo,
        IPayrollAnnualReportService annual)
    {
        _profiles = profiles;
        _directory = directory;
        _organizations = organizations;
        _currentUser = currentUser;
        _companyInfo = companyInfo;
        _annual = annual;
    }

    public async Task<IEnumerable<LhdnFormDescriptorDto>?> GetDescriptorsAsync(string userId, int? year = null)
    {
        var profile = await _profiles.GetAsync(userId);
        if (profile is null) return null;

        var today = DateTime.UtcNow;
        var ea = await EaStateAsync(profile, year ?? today.Year);

        return LhdnFormMeta.All.Values.Select(meta =>
        {
            var available = LhdnFormMeta.IsAvailable(meta.Kind, profile.IsArchived, profile.LeaveDate);
            var dto = new LhdnFormDescriptorDto
            {
                Kind = meta.Kind.ToString(),
                Code = meta.Code,
                Title = meta.Title,
                Description = meta.Description,
                NeedsYearPicker = meta.NeedsYearPicker,
                Enabled = available,
                DisabledReason = available ? null : meta.Requires switch
                {
                    LhdnFormAvailability.Leaving => "Available once a leave date is set",
                    LhdnFormAvailability.ActiveOnly => "Available only for active employees",
                    _ => null,
                },
            };
            if (meta.Kind == LhdnFormKind.EA)
            {
                dto.Enabled = ea.Ready;
                dto.DisabledReason = ea.Ready ? null : ea.Reason;
            }
            if (available && meta.Kind is LhdnFormKind.CP22 or LhdnFormKind.CP22A or LhdnFormKind.CP21)
            {
                var badge = meta.Kind == LhdnFormKind.CP22
                    ? LhdnFormMeta.Cp22DeadlineBadge(profile.JoinDate, today)
                    : LhdnFormMeta.CessationDeadlineBadge(profile.LeaveDate, today);
                if (badge is { } b)
                {
                    dto.Badge = b.Text;
                    dto.BadgeVariant = b.Variant;
                }
            }
            return dto;
        }).ToList();
    }

    public async Task<(bool Ok, byte[]? Bytes, string? FileName, string? Error)> GenerateAsync(
        string userId, LhdnFormKind kind, int? year)
    {
        var profile = await _profiles.GetAsync(userId);
        if (profile is null) return (false, null, null, null);

        if (!LhdnFormMeta.IsAvailable(kind, profile.IsArchived, profile.LeaveDate))
        {
            var reason = LhdnFormMeta.All[kind].Requires == LhdnFormAvailability.Leaving
                ? "Set the employee's leave date (their last working day) before generating this form."
                : "This form is only available for active employees.";
            return (false, null, null, reason);
        }

        var resolvedYear = year ?? DateTime.UtcNow.Year;

        // EA is payroll's own form, rendered by payroll: the same page the
        // employee downloads and the bulk EA holds, under the same rule.
        if (kind == LhdnFormKind.EA)
        {
            if (profile.EmployeeProfileId is null) return (false, null, null, NotPaid(resolvedYear));

            var ea = await _annual.RenderEmployeeEaAsync(profile.EmployeeProfileId, resolvedYear);
            if (!ea.Ok) return (false, null, null, ea.Error ?? NotPaid(resolvedYear));

            var code = FirstNonBlank((await _directory.GetMembershipForUserAsync(userId))?.EmployeeNumber, profile.Name, userId);
            return (true, ea.Content, LhdnFormMeta.FileName(kind, code, resolvedYear), null);
        }

        var payload = await BuildPayloadAsync(userId, profile, resolvedYear);
        var bytes = kind switch
        {
            LhdnFormKind.PCB2II => Pcb2IiPdf.Render(payload),
            LhdnFormKind.CP22 => Cp22Pdf.Render(payload),
            LhdnFormKind.CP22A => Cp22APdf.Render(payload),
            LhdnFormKind.CP21 => Cp21Pdf.Render(payload),
            LhdnFormKind.TP3 => Tp3Pdf.Render(payload),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var fileName = LhdnFormMeta.FileName(kind, payload.Employee.EmployeeCode, resolvedYear);
        return (true, bytes, fileName, null);
    }

    private async Task<LhdnFormPayload> BuildPayloadAsync(
        string userId, EmployeeProfileDto profile, int year)
    {
        var membership = await _directory.GetMembershipForUserAsync(userId);
        var org = _currentUser.OrganizationId is { } orgId ? await _organizations.GetByIdAsync(orgId) : null;

        var (qualifyingChildren, annualChildRelief) = ComputeChildRelief(profile.ChildReliefJson);

        // The employer block comes from Payroll Settings → Company Info; the
        // money from the year's SUBMITTED runs (a draft month was not paid).
        // Mid-year forms (CP22A, CP21, TP3, PCB 2(II)) use what is filed so far.
        var info = await _companyInfo.GetEntityAsync();
        var profileId = (await _directory.GetProfilesForCurrentOrgAsync())
            .FirstOrDefault(p => string.Equals(p.UserId, userId, StringComparison.Ordinal))?.Id;
        var annual = await _annual.LoadAsync(year);
        var row = profileId is null
            ? null
            : annual.Employees.FirstOrDefault(e => string.Equals(e.EmployeeProfileId, profileId, StringComparison.Ordinal));

        var perMonth = new LhdnFormMonthPcb?[12];
        foreach (var month in row?.Months ?? [])
        {
            // The receipt of the run this person was paid in that month.
            var receipt = month.Receipt ?? annual.Receipts.GetValueOrDefault(month.Month);
            perMonth[month.Month - 1] = new LhdnFormMonthPcb
            {
                Month = month.Month, Mtd = month.Pcb, Cp38 = month.Cp38, Zakat = month.Zakat,
                MtdReceiptNo = receipt?.PcbReceiptNo,
                MtdReceiptDate = receipt?.PcbReceiptDate,
                Cp38ReceiptNo = receipt?.Cp38ReceiptNo,
                Cp38ReceiptDate = receipt?.Cp38ReceiptDate,
            };
        }

        return new LhdnFormPayload
        {
            OrganizationName = org?.Name ?? "",
            Employer = info is null ? new LhdnFormEmployer() : new LhdnFormEmployer
            {
                EmployerName = Blank(info.EmployerName),
                EmployerTin = Blank(info.EmployerTin),
                FullAddress = Blank(string.Join(", ", new[]
                    {
                        info.AddressLine1, info.AddressLine2,
                        string.Join(" ", new[] { info.Postcode, info.City }.Where(v => !string.IsNullOrWhiteSpace(v))),
                        info.State,
                    }.Where(v => !string.IsNullOrWhiteSpace(v)))),
                Phone = Blank(info.Phone) ?? Blank(info.Handphone),
                Email = Blank(info.Email),
                DeclarantName = Blank(info.DeclarantName),
                DeclarantPosition = Blank(info.DeclarantPosition),
                DeclarantIdNumber = Blank(info.DeclarantIdNumber),
            },
            Employee = new LhdnFormEmployee
            {
                Name = profile.Name,
                EmployeeCode = FirstNonBlank(membership?.EmployeeNumber, profile.Name, userId),
                JobTitle = membership?.JobTitle,
                IdNumber = profile.IdNumber,
                IdType = profile.IdType?.ToString(),
                IncomeTaxNumber = profile.IncomeTaxNumber,
                Nationality = profile.Nationality,
                Gender = profile.Gender?.ToString(),
                DateOfBirth = profile.DateOfBirth,
                MaritalStatus = profile.MaritalStatus?.ToString(),
                Phone = profile.Phone,
                AlternateEmail = profile.AlternateEmail,
                Email = profile.Email,
                AddressLine1 = profile.AddressLine1,
                AddressLine2 = profile.AddressLine2,
                City = profile.City,
                Postcode = profile.Postcode,
                State = profile.State,
                JoinDate = profile.JoinDate,
                LeaveDate = profile.LeaveDate,
                IsArchived = profile.IsArchived,
                ArchiveReason = profile.ArchiveReason,
                SpouseIdNumber = profile.SpouseIdNumber,
                SpousePcbNumber = profile.SpousePcbNumber,
                MonthlySalary = profile.SalaryType == SalaryType.MONTHLY ? profile.MonthlySalary : null,
                PcbBorneByEmployer = profile.PcbBorneByEmployer,
                FixedAllowancesTotal = SumAllowances(profile.FixedAllowancesJson),
                QualifyingChildren = qualifyingChildren,
                AnnualChildRelief = annualChildRelief,
                PrevEmploymentYear = profile.PrevEmploymentYear,
                PrevRemuneration = profile.PrevRemuneration,
                PrevEpf = profile.PrevEpf,
            },
            PerMonth = perMonth,
            Year = year,
            Ytd = row is null ? new LhdnFormYtd() : new LhdnFormYtd
            {
                GrossSalary = row.GrossSalary,
                BonusAndCommission = row.BonusAndCommission,
                TotalBik = row.TotalBik,
                Ea = row.Ea,
                TotalPcb = row.TotalPcb,
                TotalMtdRemitted = row.TotalMtdRemitted,
                TotalPerkesoEmployee = row.TotalSocsoEmployee + row.TotalEisEmployee,
                TotalZakat = row.TotalZakat,
                TotalEpfEmployee = row.TotalEpfEmployee,
            },
            HasPayrollHistory = row is not null,
            GeneratedAt = DateTime.UtcNow,
        };
    }

    // Whether this employee's EA for the year can be downloaded, and why not.
    private async Task<(bool Ready, string? Reason)> EaStateAsync(EmployeeProfileDto profile, int year)
    {
        if (profile.EmployeeProfileId is null) return (false, NotPaid(year));

        var form = (await _annual.GetEmployeeEaYearsAsync(profile.EmployeeProfileId))
            .FirstOrDefault(f => f.Year == year);

        if (form is null) return (false, NotPaid(year));

        return (form.Available, form.NotReadyReason);
    }

    private static string NotPaid(int year) => $"No approved payroll for this employee in {year}.";

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string FirstNonBlank(params string?[] candidates) =>
        candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)) ?? "employee";

    // ---- Child relief (JSON column written by the frontend, camelCase) ----

    private class ChildReliefRecord
    {
        [JsonPropertyName("abilityStatus")] public string? AbilityStatus { get; set; }
        [JsonPropertyName("currentlyStudying")] public string? CurrentlyStudying { get; set; }
        [JsonPropertyName("pcbDeduction")] public string? PcbDeduction { get; set; }
    }

    /// Mirrors the frontend's isAdultChild/relief tables — LHDN Public Ruling
    /// 5/2019 §7.3: RM 2,000 for a non-disabled UNDER_18/PRE_UNIVERSITY child,
    /// RM 8,000 for a disabled child or one in diploma-or-above education
    /// (either alone), RM 16,000 when both apply. Half when pcbDeduction is
    /// "HALF" (split with the spouse); excluded entirely when "NONE".
    private static (int Count, decimal Total) ComputeChildRelief(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (0, 0);
        List<ChildReliefRecord>? children;
        try { children = JsonSerializer.Deserialize<List<ChildReliefRecord>>(json); }
        catch (JsonException) { return (0, 0); }
        if (children is null) return (0, 0);

        var count = 0;
        decimal total = 0;
        foreach (var child in children)
        {
            if (child.PcbDeduction == "NONE") continue;
            count++;

            var isDisabled = child.AbilityStatus == "DISABLED";
            var isHigherEd = child.CurrentlyStudying is "DIPLOMA_MALAYSIA" or "DEGREE_ABROAD" or "HIGHER_ED";
            decimal amount = (isDisabled, isHigherEd) switch
            {
                (true, true) => 16000,
                (true, false) => 8000,
                (false, true) => 8000,
                (false, false) => 2000,
            };
            total += child.PcbDeduction == "HALF" ? Math.Round(amount / 2, 2) : amount;
        }
        return (count, total);
    }

    // ---- Fixed allowances (JSON column written by the frontend, camelCase) ----

    private class FixedAllowanceRecord
    {
        [JsonPropertyName("category")] public string? Category { get; set; }
        [JsonPropertyName("amount")] public decimal? Amount { get; set; }
    }

    /// Sum of recurring positive cash allowances — mirrors the frontend's
    /// sumAllowances: a "deduct_"-prefixed category never counts, matching
    /// how the category code itself is the kind marker (see
    /// frontend/src/features/employees/lib/payroll-adjustments.ts).
    private static decimal? SumAllowances(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        List<FixedAllowanceRecord>? items;
        try { items = JsonSerializer.Deserialize<List<FixedAllowanceRecord>>(json); }
        catch (JsonException) { return null; }
        if (items is not { Count: > 0 }) return null;

        decimal total = 0;
        foreach (var item in items)
        {
            if (item.Category is { } category && !category.StartsWith("deduct_") && item.Amount is > 0)
                total += item.Amount.Value;
        }
        return Math.Round(total, 2);
    }
}
