using AltomateHR.Api.Modules.Audit;
using System.Text.Json;
using System.IO.Compression;
using AltomateHR.Api.Common;
using AltomateHR.Api.Common.Tabular;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Leave.Dtos;
using AltomateHR.Api.Modules.Leave.Entities;
using AltomateHR.Api.Modules.Holidays;
using AltomateHR.Api.Modules.Notifications;
using AltomateHR.Api.Modules.Notifications.Entities;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Policies;
using AltomateHR.Api.Modules.Projects;
using AltomateHR.Api.Modules.Realtime;
using AltomateHR.Api.Modules.Realtime.Dtos;
using AltomateHR.Api.Modules.Teams;
using AltomateHR.Api.Modules.Xero;

namespace AltomateHR.Api.Modules.Leave;

// Business logic: apply, list (mine vs team), approve/reject/cancel, balances.
// Approvals route through the team's LEAVE chain (multi-step) via IApprovalRouter,
// falling back to a single supervisor step when there's no chain.
public class LeaveService : ILeaveService
{
    private const ApprovalModule Module = ApprovalModule.LEAVE;

    // Same cap as the claims and attendance bulk endpoints.
    private const int MaxBulkIds = 200;

    private readonly IDirectoryService _directory;
    private readonly ILeaveApplicationRepository _apps;
    private readonly ILeaveTypeRepository _types;
    private readonly ISupervisionService _supervision;
    private readonly IPolicyService _policies;
    private readonly IApprovalRouter _router;
    private readonly ICurrentUser _currentUser;
    private readonly ILeaveEntitlementRepository _entitlements;
    private readonly IXeroService _xero;
    private readonly IOrganizationService _organizations;
    private readonly IHolidayService _holidays;
    private readonly IRealtimeService _realtime;
    private readonly INotificationService _notifications;
    private readonly IEmployeeRowResolver _employees;
    private readonly ITeamService _teams;
    private readonly IProjectService _projects;
    // Optional so hand-built instances in tests need not supply it; the app
    // always does.
    private readonly Payroll.IPayrollDraftStaleness? _drafts;
    // Optional for the same reason. Records every step of cancelling leave —
    // see AuditActions.LeaveCancelRequest.
    private readonly Audit.IAuditService? _audit;
    // Optional so hand-built instances in tests need not supply it; the app
    // always does. Without it nobody's gender is known, so no leave type is
    // restricted (LeaveEligibility treats unknown as allowed).
    private readonly Employees.IEmployeeProfileService? _profiles;

    private readonly TeamChat.ITeamChatAlerts? _teamChat;
    // An Employee & admin can't change their own leave from the admin portal.
    private readonly Employees.IOwnRecordRule? _ownRecord;

    // Granted days of EARNED leave types. Optional so hand-built instances in
    // tests need not supply it; without it nobody holds any earned days.
    private readonly ILeaveCreditRepository? _credits;
    private readonly ILeaveCreditRequestRepository? _creditRequests;
    private readonly TimeProvider _clock;

    private async Task<bool> IsCallersOwnAsync(string employeeId) =>
        _ownRecord is not null && await _ownRecord.IsCallersOwnAsync(employeeId);

    public LeaveService(
        ILeaveApplicationRepository apps,
        ILeaveTypeRepository types,
        ISupervisionService supervision,
        IPolicyService policies,
        IApprovalRouter router,
        IDirectoryService directory,
        ICurrentUser currentUser,
        ILeaveEntitlementRepository entitlements,
        IXeroService xero,
        IOrganizationService organizations,
        IHolidayService holidays,
        IRealtimeService realtime,
        INotificationService notifications,
        IEmployeeRowResolver employees,
        ITeamService teams,
        IProjectService projects,
        Payroll.IPayrollDraftStaleness? drafts = null,
        Audit.IAuditService? audit = null,
        Employees.IEmployeeProfileService? profiles = null,
        TeamChat.ITeamChatAlerts? teamChat = null,
        Employees.IOwnRecordRule? ownRecord = null,
        ILeaveCreditRepository? credits = null,
        TimeProvider? clock = null,
        ILeaveCreditRequestRepository? creditRequests = null)
    {
        _creditRequests = creditRequests;
        _credits = credits;
        _clock = clock ?? TimeProvider.System;
        _ownRecord = ownRecord;
        _teamChat = teamChat;
        _drafts = drafts;
        _audit = audit;
        _profiles = profiles;
        _apps = apps;
        _types = types;
        _supervision = supervision;
        _policies = policies;
        _router = router;
        _directory = directory;
        _currentUser = currentUser;
        _entitlements = entitlements;
        _xero = xero;
        _organizations = organizations;
        _holidays = holidays;
        _realtime = realtime;
        _notifications = notifications;
        _employees = employees;
        _teams = teams;
        _projects = projects;
    }

    public async Task<IEnumerable<LeaveApplicationDto>> GetMineAsync(string userId) =>
        (await _apps.GetByEmployeeAsync(userId)).Select(ToDto);

    // Applications the caller can act on right now: PENDING applications where
    // the caller is an approver at the application's current chain step. Purely
    // by team seat — a role alone (Admin/Owner) grants nothing here.
    // Every application in the org, newest first — the admin history screen.
    //
    // Distinct from the overview's RecentApplications, which is capped at ten
    // for the dashboard. A history you can filter and page through has to be
    // able to reach the eleventh.
    public async Task<IEnumerable<LeaveApplicationDto>> GetAllForOrgAsync()
    {
        var all = (await _apps.GetAllAsync())
            .OrderByDescending(a => a.CreatedAt)
            .ToList();

        var people = all.Select(a => a.EmployeeId).Distinct().ToList();
        var emails = await _supervision.GetEmailsAsync(people);
        var names = await _supervision.GetNamesAsync(people);
        return all.Select(a =>
        {
            var dto = ToDto(a);
            dto.EmployeeEmail = emails.GetValueOrDefault(a.EmployeeId);
            dto.EmployeeName = names.GetValueOrDefault(a.EmployeeId);
            return dto;
        });
    }

    public async Task<IEnumerable<LeaveApplicationDto>> GetTeamAsync(string userId)
    {
        var all = await _apps.GetAllAsync();
        // New requests and requests to cancel approved leave both wait here.
        var pending = all.Where(a => ReviewStep(a) is not null).ToList();

        // Leave has no project of its own, so every key carries a null project
        // id and the chain falls back to the alphabetically-first project's
        // team — see ApprovalChainService.
        var approversByKey = await _router.CurrentApproversForManyAsync(
            Module,
            pending.Select(a => (a.EmployeeId, (string?)null, ReviewStep(a)!.Value)).ToList());

        var visible = pending
            .Where(a => approversByKey
                .GetValueOrDefault((a.EmployeeId, null, ReviewStep(a)!.Value), [])
                .Contains(userId))
            .ToList();

        var people = visible.Select(a => a.EmployeeId).Distinct().ToList();
        var emails = await _supervision.GetEmailsAsync(people);
        var names = await _supervision.GetNamesAsync(people);
        return visible.Select(a =>
        {
            var dto = ToDto(a);
            dto.EmployeeEmail = emails.GetValueOrDefault(a.EmployeeId);
            dto.EmployeeName = names.GetValueOrDefault(a.EmployeeId);
            return dto;
        });
    }

    // Org-wide balances grid (admin). Deliberately bulk: one read for members,
    // one for types, one for applications and a per-DISTINCT-policy entitlement
    // read — not per employee. Production hit the same N+1 and solved it the
    // same way, with a bulk reader behind the grid.
    public async Task<IEnumerable<EmployeeLeaveBalancesDto>> GetOrgBalancesAsync(int year)
    {
        // Staff only — the Owner and admins administer the company and aren't on
        // its leave roster (as on payroll). In scope: a policy-limited admin's
        // grid is their people.
        var members = (await _directory.GetMembershipsInScopeAsync())
            .Where(m => m.IsEmployed())
            .ToList();
        if (members.Count == 0) return Array.Empty<EmployeeLeaveBalancesDto>();

        var userIds = members.Select(m => m.UserId).Distinct().ToList();
        var types = (await _types.GetAllAsync()).Where(t => !t.IsArchived).ToList();
        var appsByEmployee = (await _apps.GetAllAsync())
            .GroupBy(a => a.EmployeeId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var entitlements = await _policies.GetLeaveEntitlementsForEmployeesAsync(userIds, year);
        var genders = _profiles is null
            ? new Dictionary<string, Employees.Entities.Gender>()
            : await _profiles.GetGendersAsync();
        var emails = await _supervision.GetEmailsAsync(userIds);
        var names = await _supervision.GetNamesAsync(userIds);
        var creditsByEmployee = (_credits is null ? [] : await _credits.GetAllAsync())
            .GroupBy(c => c.EmployeeId)
            .ToDictionary(g => g.Key, g => (IReadOnlyCollection<LeaveCredit>)g.ToList());
        var today = Attendance.AttendanceTime.StartOfLocalDay(_clock.GetUtcNow().UtcDateTime);
        var rowsByEmployee = (await _entitlements.GetByYearAsync(year))
            .GroupBy(e => e.EmployeeId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(e => e.LeaveTypeId));
        // Profile join date first, the membership's as a fallback — the same
        // precedence JoinDateOfAsync uses for one employee.
        var profileJoinDates = _profiles is null
            ? new Dictionary<string, DateTime>()
            : (await _profiles.GetJoinDatesAsync())
                .GroupBy(j => j.UserId)
                .ToDictionary(g => g.Key, g => g.First().JoinDate);

        return members.Select(m => new EmployeeLeaveBalancesDto
        {
            UserId = m.UserId,
            Email = emails.GetValueOrDefault(m.UserId) ?? string.Empty,
            Name = names.GetValueOrDefault(m.UserId),
            Role = m.Role,
            Balances = BuildBalances(
                types,
                appsByEmployee.GetValueOrDefault(m.UserId) ?? new List<LeaveApplication>(),
                entitlements.GetValueOrDefault(m.UserId) ?? new Dictionary<string, double>(),
                rowsByEmployee.GetValueOrDefault(m.UserId) ?? new Dictionary<string, LeaveEntitlement>(),
                year,
                genders.TryGetValue(m.UserId, out var g) ? g : null,
                profileJoinDates.TryGetValue(m.UserId, out var jd) ? jd : m.JoinDate,
                creditsByEmployee.GetValueOrDefault(m.UserId) ?? [],
                today),
        });
    }

    // Another employee's balances. Access mirrors production's
    // resolveEmployeeReportAccess: admin/owner → anyone in the org;
    // anyone → themselves; supervisor → their direct reports; else refused.
    public async Task<LeaveBalancesResult> GetBalancesForEmployeeAsync(string employeeId, int year)
    {
        var membership = await _directory.GetMembershipForUserAsync(employeeId);
        if (membership is null)
            return new LeaveBalancesResult(false, false, Array.Empty<LeaveBalanceDto>(), year);

        if (!await CanReadBalancesAsync(employeeId))
            return new LeaveBalancesResult(true, false, Array.Empty<LeaveBalanceDto>(), year);

        var balances = await GetBalancesAsync(employeeId, year);
        return new LeaveBalancesResult(true, true, balances, year);
    }

    // Balances for ONE employee as a spreadsheet. Reuses the same access rule
    // as the JSON reader — an export must never be a way around it.
    public async Task<LeaveExportResult> ExportBalancesAsync(
        string employeeId, int year, TabularFormat format)
    {
        var balances = await GetBalancesForEmployeeAsync(employeeId, year);
        if (!balances.Found || !balances.Allowed)
            return new LeaveExportResult(balances.Found, balances.Allowed, [], "");

        var directory = await _employees.GetSnapshotAsync();
        var identity = directory.ById(employeeId);
        var label = identity?.Email
            ?? (await _supervision.GetEmailsAsync([employeeId])).GetValueOrDefault(employeeId)
            ?? employeeId;

        var sheet = LeaveBalancesSheet.BuildBalances(balances.Balances, label, identity?.Role ?? "");
        return new LeaveExportResult(
            true, true,
            TabularWriter.Write(sheet, format),
            $"leave-summary-{year}.{format.Extension()}");
    }

    // Every employee's balances in one file. Gated at the controller (Admin/Owner)
    // because it spans the whole org rather than one person.
    public async Task<LeaveExportResult> ExportOrgBalancesAsync(int year, TabularFormat format)
    {
        var rows = await GetOrgBalancesAsync(year);
        var sheet = LeaveBalancesSheet.BuildOrgBalances(rows);
        return new LeaveExportResult(
            true, true,
            TabularWriter.Write(sheet, format),
            $"leave-summary-all-{year}.{format.Extension()}");
    }

    public TabularExportResult BuildImportTemplate(TabularFormat format) =>
        TabularExportResult.From(
            LeaveBalancesSheet.BuildImportTemplate(), format, "leave-history-import-template");

    // Bulk-import historical leave applications — a migration off another system
    // (Jibble, Payroll Panda, a spreadsheet). Deliberately unlike ApplyAsync:
    //
    //   - the row's Status is honoured, so settled leave imports as APPROVED
    //     rather than landing in a supervisor's queue,
    //   - the source Days figure is TRUSTED instead of recomputed from the
    //     working-week calendar — the org's calendar today may not be the one
    //     that was in force then, and re-deriving would rewrite history,
    //   - the balance-sufficiency gate is SKIPPED: the leave already happened,
    //     and refusing to record it wouldn't un-take it,
    //   - archived leave types still resolve, so historical types work,
    //   - a request already on file for the same employee/type/exact dates is
    //     skipped, so a re-run never double-counts.
    //
    // Entitlement rows are opened as a side effect (EnsureEntitlementAsync), so
    // an imported APPROVED request shows up in the year's balances immediately —
    // `taken` is derived from approved applications, not stored separately.
    public async Task<TabularImportResult> ImportHistoryAsync(
        byte[] content, TabularFormat format, string adminUserId)
    {
        IReadOnlyList<IReadOnlyList<string>> rows;
        try
        {
            rows = TabularReader.Read(content, format);
        }
        catch (InvalidDataException ex)
        {
            return TabularImportResult.FileError(ex.Message);
        }

        if (rows.Count == 0) return TabularImportResult.FileError("The file is empty.");

        var columns = LeaveBalancesSheet.ImportColumns;
        var (map, missing) = TabularHeaderMap.Build(
            rows[0], columns, EmployeeImportColumns.IdentityGroup);
        if (map is null)
            return TabularImportResult.FileError($"Missing required column(s): {string.Join(", ", missing)}.");
        if (rows.Count == 1)
            return TabularImportResult.FileError("The file has a header row but no data rows.");

        var result = new TabularImportResult();
        var directory = await _employees.GetSnapshotAsync();

        // Archived types included on purpose — a type the org retired last year
        // is exactly what a year of history refers to.
        var allTypes = await _types.GetAllAsync();
        var typesByKey = new Dictionary<string, LeaveType>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in allTypes)
        {
            typesByKey.TryAdd(type.Name.Trim(), type);
            typesByKey.TryAdd(type.Code.Trim(), type);
        }

        var seen = (await _apps.GetAllAsync())
            .Select(a => HistoryKey(a.EmployeeId, a.LeaveTypeId, a.StartDate, a.EndDate))
            .ToHashSet(StringComparer.Ordinal);

        var now = DateTime.UtcNow;
        var imported = 0;

        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            var rowNumber = i + 1;

            if (TabularTemplate.IsExampleRow(map, row, columns))
            {
                result.CountSkipped();
                continue;
            }

            var email = map.Cell(row, "employeeEmail");
            var name = map.Cell(row, "employeeName");
            var (employeeId, ambiguous) = directory.Resolve(email, name);
            if (ambiguous)
            {
                result.Fail(rowNumber, $"More than one employee is named '{name}'. Use the Employee Email column.");
                continue;
            }
            if (employeeId is null)
            {
                result.Fail(rowNumber, $"No employee in this organization matches '{(email.Length > 0 ? email : name)}'.");
                continue;
            }

            var typeCell = map.Cell(row, "leaveType").Trim();
            if (!typesByKey.TryGetValue(typeCell, out var leaveType))
            {
                var why = $"No leave type matches '{typeCell}' (try its name or code).";
                // A blank cell names nothing to create, so it is an ordinary failure.
                if (typeCell.Length == 0) result.Fail(rowNumber, why);
                else result.FailMissing(rowNumber, "leaveType", typeCell, why);
                continue;
            }

            var start = TabularCell.Date(map.Cell(row, "startDate"));
            var end = TabularCell.Date(map.Cell(row, "endDate"));
            if (start is null || end is null)
            {
                result.Fail(rowNumber, "Start Date and End Date must both be dates, e.g. 2026-01-15.");
                continue;
            }
            if (end < start)
            {
                result.Fail(rowNumber, "End Date is before Start Date.");
                continue;
            }

            var days = TabularCell.Number(map.Cell(row, "days"));
            if (days is null || days <= 0)
            {
                result.Fail(rowNumber, "Days must be a number greater than zero.");
                continue;
            }

            var status = TabularCell.Enum<LeaveStatus>(map.Cell(row, "status"));
            if (status is null)
            {
                result.Fail(rowNumber,
                    $"Status must be one of: {string.Join(", ", Enum.GetNames<LeaveStatus>())}.");
                continue;
            }

            var key = HistoryKey(employeeId, leaveType.Id, start.Value, end.Value);
            if (seen.Contains(key))
            {
                result.CountSkipped();
                continue;
            }

            // Open the year for this employee/type if the rollover never did,
            // otherwise the imported days would have no entitlement row to sit
            // against and the balance would read as "not opened".
            // (An EARNED type has no yearly row: its days are credits.)
            if (leaveType.DaysSource == LeaveDaysSource.YEARLY)
                await EnsureEntitlementAsync(employeeId, leaveType, start.Value.Year);

            var reason = TabularCell.Text(map.Cell(row, "reason"));
            var application = new LeaveApplication
            {
                EmployeeId = employeeId,
                LeaveTypeId = leaveType.Id,
                StartDate = start.Value,
                EndDate = end.Value,
                // Half-days can't be expressed by a date range, so the source
                // Days figure carries the fraction and Duration stays FULL_DAY.
                Duration = LeaveDuration.FULL_DAY,
                TotalDays = days.Value,
                Reason = reason,
                Status = status.Value,
                CurrentStep = 0,
                AppliedByAdminId = adminUserId,
                DecidedAt = status.Value == LeaveStatus.PENDING ? null : now,
                CreatedAt = now,
                UpdatedAt = now,
            };

            // Records who really created it, so the audit trail doesn't claim
            // the employee filed it themselves.
            AppendTrail(application, 0, adminUserId, "IMPORTED", reason);

            await _apps.AddAsync(application);
            seen.Add(key);
            result.CountImported();
            imported++;
        }

        if (imported > 0) await NotifyImportAsync(directory);
        return result;
    }

    private static string HistoryKey(string employeeId, string leaveTypeId, DateTime start, DateTime end) =>
        string.Join('|', employeeId, leaveTypeId, start.ToString("yyyy-MM-dd"), end.ToString("yyyy-MM-dd"));

    // One nudge for the whole import rather than one per row — same reasoning as
    // ClaimsService.NotifyImportAsync.
    private async Task NotifyImportAsync(EmployeeRowIndex directory)
    {
        var organizationId = _currentUser.OrganizationId;
        if (string.IsNullOrEmpty(organizationId)) return;

        await _realtime.PublishAsync(
            organizationId,
            directory.Members.Select(m => (string?)m.Id),
            RealtimeEventDto.For(RealtimeScope.LEAVE, RealtimeAction.UPDATED));
    }

    // Streams a leave attachment out of Xero Files. The id alone proves nothing,
    // so it's resolved back to its leave application first and the caller is
    // checked against THAT — an attachment is only as visible as its request.
    //
    // Every refusal is a 404, including "file exists but isn't yours": a 403
    // would confirm the file exists.
    public async Task<LeaveAttachmentResult> GetAttachmentAsync(string xeroFileId)
    {
        // A leave application's document, or one on a request for days
        // (LeaveCreditRequest) — both upload through POST /leave/attachments.
        var ownerId = (await _apps.GetByXeroFileIdAsync(xeroFileId))?.EmployeeId
                      ?? (_creditRequests is null ? null
                          : (await _creditRequests.GetByXeroFileIdAsync(xeroFileId))?.EmployeeId);
        if (ownerId is null) return NotFoundAttachment;

        if (!await CanReadBalancesAsync(ownerId)) return NotFoundAttachment;

        var file = await _xero.GetFileContentAsync(xeroFileId);
        return file is null
            ? NotFoundAttachment
            : new LeaveAttachmentResult(true, file.Content, file.ContentType, file.FileName);
    }

    private static readonly LeaveAttachmentResult NotFoundAttachment = new(false, [], "", "");

    private async Task<bool> CanReadBalancesAsync(string employeeId)
    {
        var callerId = _currentUser.UserId;
        if (callerId is null) return false;
        if (callerId == employeeId) return true;                       // your own
        if (_supervision.IsOrgApprover(_currentUser.Role)) return true; // admin/owner
        var reports = await _teams.GetReportEmployeeIdsAsync(callerId);   // your team
        return reports.Contains(employeeId);
    }

    // One employee's per-type balances for a given year. Callers that need the
    // org-membership check first should use GetBalancesForEmployeeAsync.
    // One employee's per-type balances for a given year. Callers that need the
    // org-membership check first should use GetBalancesForEmployeeAsync.
    // Ported from production's buildEmployeeSection. Two rules worth keeping
    // visible: a request is bucketed entirely into its START month (a
    // 28 Dec - 3 Jan request counts as December), and Balance is
    // Entitled + Carried - Total, deliberately NOT accrued-based.
    public async Task<LeaveSummaryReportResult> GetSummaryReportAsync(string employeeId, int year)
    {
        var membership = await _directory.GetMembershipForUserAsync(employeeId);
        if (membership is null) return new LeaveSummaryReportResult(false, false, null);
        if (!await CanReadBalancesAsync(employeeId))
            return new LeaveSummaryReportResult(true, false, null);

        var typesById = (await _types.GetAllAsync()).ToDictionary(t => t.Id);
        var rows = await _entitlements.GetForEmployeeYearAsync(employeeId, year);
        var approved = (await _apps.GetByEmployeeAsync(employeeId))
            .Where(a => a.Status == LeaveStatus.APPROVED && a.StartDate.Year == year)
            .ToList();

        // leaveTypeId → 12 months of days taken.
        var usage = new Dictionary<string, double[]>();
        foreach (var a in approved)
        {
            if (!usage.TryGetValue(a.LeaveTypeId, out var months))
                usage[a.LeaveTypeId] = months = new double[12];
            months[a.StartDate.Month - 1] += a.TotalDays;
        }

        var monthlyRows = rows.Select(ent =>
        {
            var months = usage.GetValueOrDefault(ent.LeaveTypeId) ?? new double[12];
            var total = months.Sum();
            return new LeaveMonthlyRowDto
            {
                LeaveTypeName = typesById.GetValueOrDefault(ent.LeaveTypeId)?.Name ?? ent.LeaveTypeId,
                EntitledDays = ent.EntitledDays,
                CarriedDays = ent.CarriedDays,
                Monthly = months.Select(v => v == 0 ? (double?)null : v).ToList(),
                Total = total,
                Balance = ent.EntitledDays + ent.CarriedDays - total,
            };
        }).ToList();

        // EARNED types have no entitlement row. One line each for a year that
        // saw days granted or taken: granted that year, and what the credits
        // leave (LeaveCreditMath) rather than granted − taken, since credits
        // cross year ends and lapse.
        foreach (var earned in (await GetBalancesAsync(employeeId, year))
                     .Where(b => b.DaysSource == nameof(LeaveDaysSource.EARNED)
                                 && (b.EntitlementDays > 0 || usage.ContainsKey(b.LeaveTypeId))))
        {
            var months = usage.GetValueOrDefault(earned.LeaveTypeId) ?? new double[12];
            monthlyRows.Add(new LeaveMonthlyRowDto
            {
                LeaveTypeName = earned.Name,
                EntitledDays = earned.EntitlementDays,
                CarriedDays = 0,
                Monthly = months.Select(v => v == 0 ? (double?)null : v).ToList(),
                Total = months.Sum(),
                Balance = earned.RemainingDays,
            });
        }

        var detailRows = approved
            .OrderBy(a => a.StartDate)
            .Select(a => new LeaveDetailRowDto
            {
                From = a.StartDate,
                To = a.EndDate,
                LeaveTypeName = typesById.GetValueOrDefault(a.LeaveTypeId)?.Name ?? a.LeaveTypeId,
                Days = a.TotalDays,
                Reason = a.Reason,
                // Production shows the attachment's filename; V2 stores only the
                // Xero file id, so that is what surfaces until AttachmentName exists.
                AttachmentName = a.AttachmentName ?? a.XeroFileId,
            })
            .ToList();

        var emails = await _supervision.GetEmailsAsync([employeeId]);
        var org = _currentUser.OrganizationId is { } orgId
            ? await _organizations.GetByIdAsync(orgId)
            : null;

        return new LeaveSummaryReportResult(true, true, new LeaveSummaryReportDto
        {
            OrganizationName = org?.Name ?? "Organization",
            EmployeeLabel = emails.GetValueOrDefault(employeeId) ?? employeeId,
            Year = year,
            ReportDate = DateTime.UtcNow,
            MonthlyRows = monthlyRows,
            DetailRows = detailRows,
        });
    }

    public async Task<LeaveExportResult> ExportSummaryPdfAsync(string employeeId, int year)
    {
        var report = await GetSummaryReportAsync(employeeId, year);
        if (!report.Found || !report.Allowed)
            return new LeaveExportResult(report.Found, report.Allowed, [], "");

        return new LeaveExportResult(true, true,
            LeaveSummaryPdf.Render(report.Report!),
            $"leave-summary-{year}.pdf");
    }

    public async Task<LeaveExportResult> ExportBulkSummaryZipAsync(
        int year, IReadOnlyList<string>? employeeIds)
    {
        var members = (await _directory.GetMembershipsInScopeAsync())
            .Where(m => m.IsEmployed())
            .ToList();
        var wanted = employeeIds is { Count: > 0 } ? employeeIds.ToHashSet() : null;
        var targets = members
            .Select(m => m.UserId)
            .Where(id => wanted is null || wanted.Contains(id))
            .Distinct()
            .ToList();

        if (targets.Count == 0)
            return new LeaveExportResult(false, true, [], "");

        var emails = await _supervision.GetEmailsAsync(targets);

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var employeeId in targets)
            {
                var report = await GetSummaryReportAsync(employeeId, year);
                if (!report.Found || !report.Allowed) continue;   // skip, don't fail the batch

                var label = emails.GetValueOrDefault(employeeId) ?? employeeId;
                var name = UniqueName(used, $"{SafeFileName(label)}_{year}.pdf");

                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                await using var stream = entry.Open();
                var pdf = LeaveSummaryPdf.Render(report.Report!);
                await stream.WriteAsync(pdf);
            }
        }

        return new LeaveExportResult(true, true, buffer.ToArray(), $"leave-summaries-{year}.zip");
    }

    // Two people sharing a name would otherwise overwrite each other inside
    // the archive, so a clash becomes "Name_2026_2.pdf".
    private static string UniqueName(HashSet<string> used, string baseName)
    {
        if (used.Add(baseName)) return baseName;

        var stem = Path.GetFileNameWithoutExtension(baseName);
        var ext = Path.GetExtension(baseName);
        for (var n = 2; ; n++)
        {
            var candidate = $"{stem}_{n}{ext}";
            if (used.Add(candidate)) return candidate;
        }
    }

    private static string SafeFileName(string value)
    {
        var cleaned = new string(value
            .Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or '\\' ? '_' : c)
            .ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "Employee" : cleaned;
    }

    // Override ONE employee's entitlement for a year. Production recomputes a
    // PRO_RATED row's accrued days from the JOIN DATE here; V2 has no join
    // date, so a pro-rated row keeps its accrued progress capped at the new
    // entitlement instead. Documented divergence, not an oversight.
    //
    // The Employment Act minimum is a floor even for an admin: a figure above
    // it is kept as typed, one below it is lifted to it (StatutoryLeaveMinimum).
    public async Task<LeaveEntitlementResult> SetEntitlementAsync(
        string employeeId, string leaveTypeId, int year, SetEntitlementDto dto)
    {
        if (dto.EntitledDays < 0)
            return new LeaveEntitlementResult(false, null, "Entitled days cannot be negative");

        var type = await _types.GetByIdAsync(leaveTypeId);
        if (type is null) return new LeaveEntitlementResult(false, null, "Leave type not found");
        if (type.DaysSource == LeaveDaysSource.EARNED)
            return new LeaveEntitlementResult(false, null, EarnedHasNoYearlyDays(type));

        var membership = await _directory.GetMembershipForUserAsync(employeeId);
        if (membership is null) return new LeaveEntitlementResult(false, null, null);   // → 404

        var effective = dto.AccrualMethod ?? type.AccrualMethod;
        var entitled = StatutoryLeaveMinimum.Apply(
            dto.EntitledDays, type, await JoinDateOfAsync(employeeId), year, effective);

        var row = await EnsureEntitlementAsync(employeeId, type, year);
        row.EntitledDays = entitled;
        row.AccrualMethod = dto.AccrualMethod;

        row.AccruedDays = effective == LeaveAccrualMethod.PRO_RATED
            ? Math.Min(row.AccruedDays, entitled)   // keep progress, capped
            : entitled;                             // LUMP_SUM: credit in full
        row.UpdatedAt = DateTime.UtcNow;
        await _entitlements.SaveAsync();

        var balance = (await GetBalancesAsync(employeeId, year))
            .FirstOrDefault(b => b.LeaveTypeId == leaveTypeId);
        return new LeaveEntitlementResult(true, balance, null);
    }

    // Clears the override: back to the policy value, else the type default —
    // either lifted to the Employment Act minimum for their service. This is
    // also how a row opened before that floor existed picks it up.
    public async Task<LeaveEntitlementResult> ResetEntitlementAsync(
        string employeeId, string leaveTypeId, int year)
    {
        var type = await _types.GetByIdAsync(leaveTypeId);
        if (type is null) return new LeaveEntitlementResult(false, null, "Leave type not found");
        if (type.DaysSource == LeaveDaysSource.EARNED)
            return new LeaveEntitlementResult(false, null, EarnedHasNoYearlyDays(type));

        // The figure for THIS row's year: a dated change ("from 2027") counts.
        var overrides = await _policies.GetLeaveEntitlementsAsync(employeeId, year);
        var days = StatutoryLeaveMinimum.Apply(
            LeaveDaysSchedule.Configured(overrides, type, year),
            type, await JoinDateOfAsync(employeeId), year, type.AccrualMethod);

        return await SetEntitlementAsync(employeeId, leaveTypeId, year,
            new SetEntitlementDto { EntitledDays = days, AccrualMethod = null });
    }

    private static string EarnedHasNoYearlyDays(LeaveType type) =>
        $"{type.Name} has no yearly days: its days are added one grant at a time.";

    // Re-derive PRO_RATED accrual after the join date changes. Ported from
    // production's recomputeProRatedAccrualForEmployee, including its four
    // guards — this deliberately touches only rows it is SAFE to rewrite:
    //
    //   1. leave already taken  → skip. Never move a balance someone has spent
    //                             against; that could push them negative.
    //   2. per-employee method override → skip. An admin set it by hand.
    //   3. entitled days differ from the resolved default → skip. Someone has
    //      customised this row; re-deriving would silently undo them. The
    //      default is checked under the new join date AND the one it replaced:
    //      the statutory floor depends on service, so a row opened under a
    //      mistyped date (16 days for "2019") is still the system's figure,
    //      not a hand edit — it is moved to the new default (8 for "2026").
    //   4. not effectively PRO_RATED → skip. Nothing to pro-rate.
    public async Task<int> RecomputeProRatedAccrualAsync(
        string employeeId, int year, DateTime? previousJoinDate)
    {
        var membership = await _directory.GetMembershipForUserAsync(employeeId);
        if (membership is null) return 0;

        var typesById = (await _types.GetAllAsync()).ToDictionary(t => t.Id);
        // Every row here is `year`'s, so "the system's figure" is that year's.
        var overrides = await _policies.GetLeaveEntitlementsAsync(employeeId, year);
        var rows = await _entitlements.GetForEmployeeYearAsync(employeeId, year);
        var joinDate = await JoinDateOfAsync(employeeId);

        var taken = (await _apps.GetByEmployeeAsync(employeeId))
            .Where(a => a.Status == LeaveStatus.APPROVED && a.StartDate.Year == year)
            .GroupBy(a => a.LeaveTypeId)
            .ToDictionary(g => g.Key, g => g.Sum(a => a.TotalDays));

        var touched = 0;
        foreach (var row in rows)
        {
            if (taken.GetValueOrDefault(row.LeaveTypeId) > 0) continue;          // 1
            if (row.AccrualMethod is not null) continue;                          // 2
            if (!typesById.TryGetValue(row.LeaveTypeId, out var type)) continue;

            // Resolved the way the row would have been opened, statutory floor
            // included — otherwise every floored row would look hand-edited.
            var configured = LeaveDaysSchedule.Configured(overrides, type, row.Year);
            var resolvedDays = StatutoryLeaveMinimum.Apply(configured, type, joinDate, year, type.AccrualMethod);
            var previousDays = StatutoryLeaveMinimum.Apply(configured, type, previousJoinDate, year, type.AccrualMethod);
            if (Math.Abs(row.EntitledDays - resolvedDays) > Tolerance
                && Math.Abs(row.EntitledDays - previousDays) > Tolerance) continue;  // 3
            if (type.AccrualMethod != LeaveAccrualMethod.PRO_RATED) continue;     // 4

            var entitledMoved = Math.Abs(row.EntitledDays - resolvedDays) > Tolerance;
            if (entitledMoved) row.EntitledDays = resolvedDays;

            var next = LeaveAccrualMath.ProRatedAccrualOnDate(
                row.EntitledDays, membership.JoinDate, year, DateTime.UtcNow);

            if (!entitledMoved && Math.Abs(next - row.AccruedDays) < 0.005) continue;   // nothing moved

            row.AccruedDays = next;
            row.UpdatedAt = DateTime.UtcNow;
            touched++;
        }

        if (touched > 0) await _entitlements.SaveAsync();
        return touched;
    }

    // Opens the year for one employee — the per-person half of the rollover,
    // for someone who joins after the cron has already run.
    public async Task<int> SeedEntitlementsAsync(string employeeId, int year)
    {
        var created = 0;
        foreach (var type in (await _types.GetAllAsync())
                     .Where(t => !t.IsArchived && t.DaysSource == LeaveDaysSource.YEARLY))
        {
            var before = (await _entitlements.GetForEmployeeYearAsync(employeeId, year))
                .Any(e => e.LeaveTypeId == type.Id);
            if (before) continue;
            await EnsureEntitlementAsync(employeeId, type, year);
            created++;
        }
        return created;
    }

    // Approved leave days overlapping a range — payroll and reporting ask this.
    public async Task<double> GetApprovedDaysInRangeAsync(string employeeId, DateTime from, DateTime to)
    {
        var start = from.Date;
        var end = to.Date;
        return (await _apps.GetByEmployeeAsync(employeeId))
            .Where(a => a.Status == LeaveStatus.APPROVED
                        && a.StartDate.Date <= end && a.EndDate.Date >= start)
            .Sum(a => a.TotalDays);
    }

    public async Task<IReadOnlyDictionary<string, double>> GetApprovedUnpaidDaysForOrgAsync(
        DateTime from, DateTime to)
    {
        var start = from.Date;
        var end = to.Date;
        if (end < start) return new Dictionary<string, double>(StringComparer.Ordinal);

        var unpaidTypeIds = (await _types.GetAllAsync())
            .Where(t => !t.Paid)
            .Select(t => t.Id)
            .ToHashSet(StringComparer.Ordinal);

        if (unpaidTypeIds.Count == 0) return new Dictionary<string, double>(StringComparer.Ordinal);

        var overlapping = (await _apps.GetAllAsync())
            .Where(a => a.Status == LeaveStatus.APPROVED
                     && unpaidTypeIds.Contains(a.LeaveTypeId)
                     && a.StartDate.Date <= end
                     && a.EndDate.Date >= start)
            .ToList();

        if (overlapping.Count == 0) return new Dictionary<string, double>(StringComparer.Ordinal);

        // Every application is clipped to [start, end] below, so the window's
        // calendar covers all of them — including a window that straddles two
        // years, whose holidays come from both.
        var (workingDays, holidays) = await ResolveCalendarAsync(start, end);

        var totals = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var app in overlapping)
        {
            // Clip to the window, then recount against the same calendar the
            // application was costed with — so a weekend or public holiday
            // inside the absence is not docked, exactly as it was not charged.
            var clippedStart = app.StartDate.Date < start ? start : app.StartDate.Date;
            var clippedEnd = app.EndDate.Date > end ? end : app.EndDate.Date;

            var days = LeaveAccrualMath.ComputeTotalDays(
                clippedStart, clippedEnd, app.Duration, workingDays, holidays);

            if (days <= 0) continue;

            totals[app.EmployeeId] = totals.GetValueOrDefault(app.EmployeeId) + days;
        }

        return totals;
    }

    public async Task<IReadOnlyList<UnpaidLeavePartDto>> GetLeavePartsForOrgAsync(DateTime from, DateTime to)
    {
        var start = from.Date;
        var end = to.Date;
        if (end < start) return [];

        var overlapping = (await _apps.GetAllAsync())
            .Where(a => a.StartDate.Date <= end && a.EndDate.Date >= start)
            .ToList();
        if (overlapping.Count == 0) return [];

        var paidByType = (await _types.GetAllAsync()).ToDictionary(t => t.Id, t => t.Paid, StringComparer.Ordinal);
        var (workingDays, holidays) = await ResolveCalendarAsync(start, end);

        return [.. overlapping.Select(app =>
        {
            var clippedStart = app.StartDate.Date < start ? start : app.StartDate.Date;
            var clippedEnd = app.EndDate.Date > end ? end : app.EndDate.Date;
            return new UnpaidLeavePartDto(
                app.Id, app.EmployeeId, app.LeaveTypeId,
                // A type deleted since counts as paid: nothing to dock for it.
                paidByType.GetValueOrDefault(app.LeaveTypeId, true),
                app.Status, app.StartDate.Date, app.EndDate.Date, app.DecidedAt,
                Math.Max(0, LeaveAccrualMath.ComputeTotalDays(
                    clippedStart, clippedEnd, app.Duration, workingDays, holidays)));
        })];
    }

    // Org dashboard: status totals, days used per type, who's out, and the
    // most recent requests.
    public async Task<LeaveOverviewDto> GetOverviewAsync(int year)
    {
        var types = (await _types.GetAllAsync()).ToDictionary(t => t.Id);
        var all = (await _apps.GetAllAsync())
            .Where(a => a.StartDate.Year == year)
            .ToList();

        var people = all.Select(a => a.EmployeeId).Distinct().ToList();
        var emails = await _supervision.GetEmailsAsync(people);
        var names = await _supervision.GetNamesAsync(people);

        return new LeaveOverviewDto
        {
            Year = year,
            Totals = new LeaveStatusTotalsDto
            {
                Pending = all.Count(a => a.Status == LeaveStatus.PENDING),
                Approved = all.Count(a => a.Status == LeaveStatus.APPROVED),
                Rejected = all.Count(a => a.Status == LeaveStatus.REJECTED),
                Cancelled = all.Count(a => a.Status == LeaveStatus.CANCELLED),
            },
            DaysUsedByType = types.Values.Select(t => new LeaveDaysByTypeDto
            {
                LeaveTypeId = t.Id,
                Code = t.Code,
                Name = t.Name,
                Paid = t.Paid,
                DaysUsed = all.Where(a => a.LeaveTypeId == t.Id && a.Status == LeaveStatus.APPROVED)
                              .Sum(a => a.TotalDays),
            }).ToList(),
            OnLeaveToday = await GetOnLeaveTodayAsync(DateTime.UtcNow),
            RecentApplications = all
                .OrderByDescending(a => a.CreatedAt)
                .Take(10)
                .Select(a =>
                {
                    var dto = ToDto(a);
                    dto.EmployeeEmail = emails.GetValueOrDefault(a.EmployeeId);
                    dto.EmployeeName = names.GetValueOrDefault(a.EmployeeId);
                    return dto;
                })
                .ToList(),
        };
    }

    // Balances for the caller's team(s) — the supervisor view of the admin grid.
    // Reuses the same bulk readers as GetOrgBalancesAsync, so it stays one flat
    // set of queries rather than one per report.
    //
    // A supervisor can oversee several teams (project-scoped) and switch
    // between them; a report is repeated once per supervised team they're on
    // — "which of my sites is this person on" is a real question when they're
    // on more than one.
    public async Task<IEnumerable<EmployeeLeaveBalancesDto>> GetTeamBalancesAsync(
        string supervisorId, int year)
    {
        var supervised = await _teams.GetSupervisedTeamsAsync(supervisorId);
        if (supervised.Count == 0) return [];

        var orgBalances = (await GetOrgBalancesAsync(year)).ToDictionary(r => r.UserId);
        var projectNames = (await _projects.GetAllAsync()).ToDictionary(p => p.Id, p => p.Name);

        var rows = new List<EmployeeLeaveBalancesDto>();

        foreach (var team in supervised)
        {
            foreach (var employeeId in team.MemberIds)
            {
                if (!orgBalances.TryGetValue(employeeId, out var row)) continue;
                rows.Add(new EmployeeLeaveBalancesDto
                {
                    UserId = row.UserId,
                    Email = row.Email,
                    Name = row.Name,
                    Role = row.Role,
                    Balances = row.Balances,
                    TeamId = team.TeamId,
                    TeamName = team.TeamName,
                    ProjectId = team.ProjectId,
                    ProjectName = projectNames.GetValueOrDefault(team.ProjectId),
                });
            }
        }

        return rows;
    }

    // Who is out on APPROVED leave on `today` — the admin dashboard panel.
    public async Task<IEnumerable<OnLeaveTodayDto>> GetOnLeaveTodayAsync(DateTime today)
    {
        var day = today.Date;
        var typesById = (await _types.GetAllAsync()).ToDictionary(t => t.Id);

        var out_ = (await _apps.GetAllAsync())
            .Where(a => a.Status == LeaveStatus.APPROVED
                        && a.StartDate.Date <= day && day <= a.EndDate.Date)
            .ToList();

        var away = out_.Select(a => a.EmployeeId).Distinct().ToList();
        var emails = await _supervision.GetEmailsAsync(away);
        var names = await _supervision.GetNamesAsync(away);

        return out_.Select(a =>
        {
            typesById.TryGetValue(a.LeaveTypeId, out var type);
            return new OnLeaveTodayDto
            {
                EmployeeId = a.EmployeeId,
                Email = emails.GetValueOrDefault(a.EmployeeId),
                Name = names.GetValueOrDefault(a.EmployeeId),
                LeaveTypeId = a.LeaveTypeId,
                LeaveTypeCode = type?.Code ?? string.Empty,
                LeaveTypeName = type?.Name ?? string.Empty,
                StartDate = a.StartDate,
                EndDate = a.EndDate,
                TotalDays = a.TotalDays,
            };
        });
    }

    // Count only — the approval badge shouldn't have to pull the whole queue.
    public async Task<int> CountPendingApprovalsAsync(string reviewerId) =>
        (await GetTeamAsync(reviewerId)).Count();

    public async Task<IEnumerable<LeaveBalanceDto>> GetBalancesAsync(string employeeId, int year)
    {
        var types = (await _types.GetAllAsync()).Where(t => !t.IsArchived).ToList();
        var apps = await _apps.GetByEmployeeAsync(employeeId);
        var overrides = await _policies.GetLeaveEntitlementsAsync(employeeId, year);
        var rows = (await _entitlements.GetForEmployeeYearAsync(employeeId, year))
            .ToDictionary(e => e.LeaveTypeId);
        return BuildBalances(
            types, apps, overrides, rows, year,
            await GenderOfAsync(employeeId), await JoinDateOfAsync(employeeId),
            await CreditRowsForAsync(employeeId),
            Attendance.AttendanceTime.StartOfLocalDay(_clock.GetUtcNow().UtcDateTime));
    }

    // Pure projection shared by the single-employee and org-wide readers, so the
    // balance rules live in ONE place.
    //
    // Prefers the STORED entitlement row (what the crons maintain: accrual and
    // carry-forward). Falls back to the policy/type default when the year hasn't
    // been opened yet — that projection is what the rollover would create, and
    // IsOpened=false tells the caller it isn't stored state.
    private static List<LeaveBalanceDto> BuildBalances(
        IEnumerable<LeaveType> types,
        IReadOnlyCollection<LeaveApplication> apps,
        IReadOnlyDictionary<string, double> overrides,
        IReadOnlyDictionary<string, LeaveEntitlement> rows,
        int year,
        Employees.Entities.Gender? gender,
        DateTime? joinDate,
        IReadOnlyCollection<LeaveCredit> credits,
        DateTime today) =>
        types
        // A type that isn't for them (maternity for a man) is left out — unless
        // they have pending or approved leave of it this year, which must stay
        // visible (marked not Eligible, so it isn't offered for a new request).
        .Where(t => LeaveEligibility.Allows(t, gender)
                    || apps.Any(a => a.LeaveTypeId == t.Id && a.StartDate.Year == year
                                     && a.Status is LeaveStatus.PENDING or LeaveStatus.APPROVED))
        .Select(t =>
        {
            var forType = apps.Where(a => a.LeaveTypeId == t.Id && a.StartDate.Year == year).ToList();
            var taken = forType.Where(a => a.Status == LeaveStatus.APPROVED).Sum(a => a.TotalDays);
            var pending = forType.Where(a => a.Status == LeaveStatus.PENDING).Sum(a => a.TotalDays);

            if (t.DaysSource == LeaveDaysSource.EARNED)
                return EarnedBalance(t, apps, credits, year, today, taken, pending, gender);

            rows.TryGetValue(t.Id, out var row);
            var opened = row is not null;

            // What the policy / type configures FOR THIS YEAR (overrides are
            // already the year's; the type's dated changes resolve here), and
            // the Employment Act floor for their service. An unopened year
            // projects the floored figure, exactly what the rollover or
            // EnsureEntitlementAsync would store.
            var configured = LeaveDaysSchedule.Configured(overrides, t, year);
            var method = row?.AccrualMethod ?? t.AccrualMethod;
            var statutoryMin = StatutoryLeaveMinimum.MinimumFor(t.Code, joinDate, year, method);
            var entitled = row?.EntitledDays
                           ?? StatutoryLeaveMinimum.Apply(configured, t, joinDate, year, method);
            // An unopened year projects what the rollover would seed: the whole
            // entitlement for LUMP_SUM, nothing yet for PRO_RATED.
            var accrued = row?.AccruedDays
                          ?? (method == LeaveAccrualMethod.PRO_RATED ? 0 : entitled);
            var carried = row?.CarriedDays ?? 0;
            var carriedExpired = row?.CarriedExpired ?? false;

            return new LeaveBalanceDto
            {
                LeaveTypeId = t.Id,
                Code = t.Code,
                Name = t.Name,
                Paid = t.Paid,
                Year = year,
                IsOpened = opened,
                AccrualMethod = method.ToString(),
                EntitlementDays = entitled,
                AccruedDays = accrued,
                CarriedDays = carried,
                CarriedExpiresAt = row?.CarriedExpiresAt,
                CarriedExpired = carriedExpired,
                TakenDays = taken,
                PendingDays = pending,
                RemainingDays = LeaveAccrualMath.AvailableDays(
                    method, entitled, accrued, carried, carriedExpired, taken),
                Eligible = LeaveEligibility.Allows(t, gender),
                StatutoryMinimumDays = statutoryMin,
                // Lifted, not customised: the policy figure fell short and the
                // entitlement sits exactly on the minimum.
                RaisedToStatutoryMinimum = statutoryMin is { } min
                                           && configured < min
                                           && Math.Abs(entitled - min) < Tolerance,
            };
        }).ToList();

    // An EARNED type's balance for `year`, read as of a date: today for this
    // year, 31 Dec for a past year (what was left at its end), 1 Jan for a
    // future one. "Entitlement" is the days granted in that year; Remaining is
    // every unexpired credit, whenever it was earned, less approved leave —
    // pending is reported apart, as for yearly types.
    private static LeaveBalanceDto EarnedBalance(
        LeaveType t,
        IReadOnlyCollection<LeaveApplication> apps,
        IReadOnlyCollection<LeaveCredit> credits,
        int year,
        DateTime today,
        double taken,
        double pending,
        Employees.Entities.Gender? gender)
    {
        var thisYear = today.Year;
        var asOf = year == thisYear ? today.Date
                 : year < thisYear ? new DateTime(year, 12, 31)
                 : new DateTime(year, 1, 1);

        var own = CreditsOf(credits, t.Id);
        var uses = apps
            .Where(a => a.LeaveTypeId == t.Id && a.Status == LeaveStatus.APPROVED
                        // A past year's balance is what was left at its end:
                        // leave after it hadn't been spent yet.
                        && (year >= thisYear || a.StartDate.Year <= year))
            .Select(a => new LeaveCreditMath.Use(a.Id, a.StartDate, a.TotalDays))
            .ToList();
        var summary = LeaveCreditMath.Summarise(own, uses, asOf);
        var earned = own.Where(c => c.EarnedOn.Year == year).Sum(c => c.Days);

        return new LeaveBalanceDto
        {
            LeaveTypeId = t.Id,
            Code = t.Code,
            Name = t.Name,
            Paid = t.Paid,
            Year = year,
            IsOpened = true,
            AccrualMethod = LeaveAccrualMethod.LUMP_SUM.ToString(),
            DaysSource = t.DaysSource.ToString(),
            EntitlementDays = earned,
            AccruedDays = earned,
            TakenDays = taken,
            PendingDays = pending,
            RemainingDays = summary.Remaining,
            ExpiredDays = summary.Expired,
            NextExpiresAt = summary.NextExpiresAt,
            NextExpiringDays = summary.NextExpiringDays,
            Eligible = LeaveEligibility.Allows(t, gender),
        };
    }

    // Order mirrors production's submitLeaveApplication: shape checks, then
    // ensure the entitlement row exists, then the balance check — which is
    // SKIPPED for unpaid types (usage is still tracked, negative is allowed).
    public async Task<LeaveApplyResult> ApplyAsync(CreateLeaveApplicationDto dto, string employeeId)
    {
        var type = await _types.GetByIdAsync(dto.LeaveTypeId);
        if (type is null) return new LeaveApplyResult(false, null, "Leave type not found");
        if (type.IsArchived) return new LeaveApplyResult(false, null, "Leave type is archived");
        if (!LeaveEligibility.Allows(type, await GenderOfAsync(employeeId)))
            return new LeaveApplyResult(false, null, LeaveEligibility.Refusal(type));

        var start = dto.StartDate!.Value.Date;
        var end = dto.EndDate!.Value.Date;
        if (end < start)
            return new LeaveApplyResult(false, null, "End date is before start date");

        if (dto.Duration != LeaveDuration.FULL_DAY && start != end)
            return new LeaveApplyResult(false, null,
                "Half-day leave must start and end on the same day");

        var totalDays = await CountDaysAsync(start, end, dto.Duration);
        if (totalDays <= 0)
            return new LeaveApplyResult(false, null, "Selected dates contain no working days");

        if (await BalanceProblemAsync(employeeId, type, start, totalDays, excludeApplicationId: null)
            is { } balanceProblem)
            return new LeaveApplyResult(false, null, balanceProblem);

        var now = DateTime.UtcNow;
        var application = new LeaveApplication
        {
            EmployeeId = employeeId,
            LeaveTypeId = type.Id,
            StartDate = start,
            EndDate = end,
            Duration = dto.Duration,
            TotalDays = totalDays,
            Reason = dto.Reason,
            XeroFileId = AttachmentXeroFileId(dto),
            AttachmentName = dto.AttachmentName,
            AttachmentUrl = AttachmentUrlOf(dto),
            Status = LeaveStatus.PENDING,
            CurrentStep = 0,
            CreatedAt = now,
            UpdatedAt = now,
        };
        // Nobody above them to ask → submitting is the decision. A PENDING
        // application with no approver never appears in a queue and can never be
        // decided, so it would sit unresolved forever. See OrgRoles: admins are
        // oversight and are not a fallback approver.
        if (await _router.StepCountAsync(Module, employeeId) == 0)
        {
            application.Status = LeaveStatus.APPROVED;
            application.DecidedAt = now;
            AppendTrail(application, 0, employeeId, "AUTO_APPROVED", "No approver above the applicant.");
        }

        await _apps.AddAsync(application);
        await MarkPayrollIfUnpaidApprovedAsync(application);
        await NotifyAsync(application, RealtimeAction.SUBMITTED, notifyApplicant: false);
        // The company's WhatsApp group, if it ticked "leave applied".
        if (_teamChat is not null)
            await _teamChat.LeaveAppliedAsync(
                application.OrganizationId, employeeId, type.Name, application.TotalDays,
                application.StartDate, application.EndDate,
                autoApproved: application.Status == LeaveStatus.APPROVED);
        return new LeaveApplyResult(true, ToDto(application), null);
    }

    // An admin files leave on an employee's behalf. Production lands it
    // APPROVED, bypassing the supervisor chain, because the admin already has
    // authority to grant — and stamps AppliedByAdminId plus a synthetic
    // ADMIN_APPLIED trail entry so the history shows who really created it.
    //
    // The same balance check runs first, so an admin can't quietly over-grant
    // paid leave. Unpaid types stay exempt, as everywhere else.
    public async Task<LeaveApplyResult> ApplyOnBehalfAsync(
        string employeeId, CreateLeaveApplicationDto dto, string adminUserId)
    {
        var membership = await _directory.GetMembershipForUserAsync(employeeId);
        if (membership is null) return new LeaveApplyResult(false, null, null);   // → 404
        if (await IsCallersOwnAsync(employeeId))
            return new LeaveApplyResult(false, null, Employees.OwnRecordRule.Refusal);

        var result = await ApplyAsync(dto, employeeId);
        if (!result.Ok) return result;

        var app = await _apps.GetByIdAsync(result.Application!.Id);
        app!.Status = LeaveStatus.APPROVED;
        app.DecidedAt = DateTime.UtcNow;
        app.AppliedByAdminId = adminUserId;
        AppendTrail(app, app.CurrentStep, adminUserId, "ADMIN_APPLIED", dto.Reason);
        app.UpdatedAt = DateTime.UtcNow;
        await _apps.UpdateAsync(app);
        await MarkPayrollIfUnpaidApprovedAsync(app);

        // The employee never asked for this, so their calendar/balance changing
        // out from under them is exactly the case live updates exist for.
        await NotifyAsync(app, RealtimeAction.APPROVED, notifyApplicant: true);
        return new LeaveApplyResult(true, ToDto(app), null);
    }

    // The decision trail. Visible to whoever may read the employee's balances,
    // so an employee sees their own history and a supervisor sees their team's.
    public async Task<LeaveAuditResult> GetAuditTrailAsync(string applicationId)
    {
        var app = await _apps.GetByIdAsync(applicationId);
        if (app is null) return new LeaveAuditResult(false, false, null);
        if (!await CanReadBalancesAsync(app.EmployeeId))
            return new LeaveAuditResult(true, false, null);

        return new LeaveAuditResult(true, true, ReadTrail(app.Approvals));
    }

    // Edit a pending request. Rules ported from production's
    // editLeaveApplication: your own leave only, still pending, and untouched
    // by an approver — re-editing after someone has reviewed a step would
    // silently change what they approved.
    public async Task<LeaveApplyResult> EditAsync(
        string id, CreateLeaveApplicationDto dto, string actorUserId)
    {
        var app = await _apps.GetByIdAsync(id);
        if (app is null) return new LeaveApplyResult(false, null, "Application not found");
        if (app.EmployeeId != actorUserId)
            return new LeaveApplyResult(false, null, "You can only edit your own leave");
        if (app.Status != LeaveStatus.PENDING)
            return new LeaveApplyResult(false, null, "Only pending leave can be edited");

        // Production inspects the `approvals` JSON trail. V2 has no such column
        // yet, so CurrentStep > 0 stands in: the chain only advances once an
        // approver has acted. Same intent, coarser evidence.
        if (app.CurrentStep > 0)
            return new LeaveApplyResult(false, null, ReviewedRefusal);

        // Imported history and leave an admin filed carry a day count the
        // employee never chose (an import keeps the source's half days as a
        // FULL_DAY row with 0.5 days), so recomputing it on edit would silently
        // change what was recorded. HR changes those, not the employee.
        if (!FiledByApplicant(app))
            return new LeaveApplyResult(false, null, NotApplicantsRefusal);

        var type = await _types.GetByIdAsync(dto.LeaveTypeId);
        if (type is null) return new LeaveApplyResult(false, null, "Leave type not found");
        // Keeping the type a request already has is fine even after HR archived
        // it — archiving stops NEW use. Only switching TO an archived type isn't.
        if (type.IsArchived && type.Id != app.LeaveTypeId)
            return new LeaveApplyResult(false, null, "Leave type is archived");
        // Same for who it's for: a request may keep its type, but not switch to
        // one that isn't for them.
        if (type.Id != app.LeaveTypeId && !LeaveEligibility.Allows(type, await GenderOfAsync(actorUserId)))
            return new LeaveApplyResult(false, null, LeaveEligibility.Refusal(type));

        var start = dto.StartDate!.Value.Date;
        var end = dto.EndDate!.Value.Date;
        if (end < start)
            return new LeaveApplyResult(false, null, "End date is before start date");

        if (dto.Duration != LeaveDuration.FULL_DAY && start != end)
            return new LeaveApplyResult(false, null,
                "Half-day leave must start and end on the same day");

        // Same type, dates and duration: what the request costs hasn't changed,
        // so keep the stored figure. A reason-only edit must never recompute —
        // the calendar (holidays, working week) may have moved since it was
        // filed, and re-checking the balance would refuse an edit of days that
        // were already accepted.
        var unchanged = type.Id == app.LeaveTypeId
                        && start == app.StartDate.Date
                        && end == app.EndDate.Date
                        && dto.Duration == app.Duration;

        var totalDays = app.TotalDays;
        if (!unchanged)
        {
            totalDays = await CountDaysAsync(start, end, dto.Duration);
            if (totalDays <= 0)
                return new LeaveApplyResult(false, null, "Selected dates contain no working days");

            // Exclude THIS request from the pending total, or an edit would be
            // checked against a balance its own days are already reserving.
            if (await BalanceProblemAsync(actorUserId, type, start, totalDays, excludeApplicationId: id)
                is { } balanceProblem)
                return new LeaveApplyResult(false, null, balanceProblem);
        }

        app.LeaveTypeId = type.Id;
        app.StartDate = start;
        app.EndDate = end;
        app.Duration = dto.Duration;
        app.TotalDays = totalDays;
        app.Reason = dto.Reason;
        // Only replaced when the edit carries a new one — an edit that just
        // moves the dates must not drop the MC that was already attached. When
        // it is replaced, the file id goes WITH the url and name: the read side
        // prefers the Xero id, so a stale id would keep serving the old file
        // under the new name, and a new local file must clear it.
        var newUrl = AttachmentUrlOf(dto);
        if (newUrl is not null)
        {
            app.AttachmentUrl = newUrl;
            app.AttachmentName = dto.AttachmentName;
            app.XeroFileId = AttachmentXeroFileId(dto);
        }
        app.UpdatedAt = DateTime.UtcNow;

        // Conditional on the row still being PENDING at step 0: an approval
        // that landed after the read above wins, rather than being overwritten.
        if (!await _apps.SaveEditIfUntouchedAsync(app))
            return new LeaveApplyResult(false, null, ReviewedRefusal);

        // The dates or type just changed under whoever is about to review it.
        await NotifyAsync(app, RealtimeAction.UPDATED, notifyApplicant: false);
        return new LeaveApplyResult(true, ToDto(app), null);
    }

    // Join date for years of service: the employee profile's (what HR and
    // payroll maintain, and what the payroll import writes), else the
    // membership's (what the add/edit-employee form writes). Null = unknown,
    // and then no statutory floor applies.
    private async Task<DateTime?> JoinDateOfAsync(string employeeId)
    {
        if (_profiles is not null && await _profiles.GetJoinDateAsync(employeeId) is { } fromProfile)
            return fromProfile;
        return (await _directory.GetMembershipForUserAsync(employeeId))?.JoinDate;
    }

    private async Task<Employees.Entities.Gender?> GenderOfAsync(string employeeId) =>
        _profiles is null ? null : await _profiles.GetGenderAsync(employeeId);

    private const string ReviewedRefusal =
        "Cannot edit — an approver has already reviewed this leave";

    private const string NotApplicantsRefusal =
        "This leave was imported or filed by an admin, so it can't be edited here — ask HR to change it";

    // What a request for these dates would cost, against the org's calendar —
    // the number the apply form shows before anything is submitted. Invalid
    // shapes (end before start, a half day across several dates) cost 0; the
    // apply call is what explains why.
    public async Task<double> PreviewDaysAsync(DateTime startDate, DateTime endDate, LeaveDuration duration)
    {
        var start = startDate.Date;
        var end = endDate.Date;
        if (end < start) return 0;
        if (duration != LeaveDuration.FULL_DAY && start != end) return 0;
        return await CountDaysAsync(start, end, duration);
    }

    private async Task<double> CountDaysAsync(DateTime start, DateTime end, LeaveDuration duration)
    {
        var (workingDays, holidays) = await ResolveCalendarAsync(start, end);
        return LeaveAccrualMath.ComputeTotalDays(start, end, duration, workingDays, holidays);
    }

    // Whether the employee filed this request themselves. Imported history
    // and on-behalf leave both stamp AppliedByAdminId; the IMPORTED trail
    // marker is checked too, so a row is recognised even if that column was
    // never carried over.
    private static bool FiledByApplicant(LeaveApplication a) =>
        a.AppliedByAdminId is null
        && (a.Approvals is null || !a.Approvals.Contains("\"IMPORTED\"", StringComparison.Ordinal));

    // The state rules EditAsync enforces, for the Edit button.
    private static bool CanApplicantEdit(LeaveApplication a) =>
        a.Status == LeaveStatus.PENDING && a.CurrentStep == 0 && FiledByApplicant(a);

    // POST /leave/attachments returns the url AND the Xero file id. The id is
    // what the attachment proxy resolves by, so a Xero-hosted file saved
    // without it 404s. A client that only echoes the url — older builds of
    // this one did — is covered by reading the id back out of the proxy url.
    private static string? AttachmentXeroFileId(CreateLeaveApplicationDto dto)
    {
        if (!string.IsNullOrWhiteSpace(dto.XeroFileId)) return dto.XeroFileId.Trim();

        const string prefix = "/leave/files/";
        const string suffix = "/content";
        var url = dto.AttachmentUrl?.Trim();
        if (url is null
            || !url.StartsWith(prefix, StringComparison.Ordinal)
            || !url.EndsWith(suffix, StringComparison.Ordinal)
            || url.Length <= prefix.Length + suffix.Length)
            return null;

        var id = url[prefix.Length..^suffix.Length];
        return id.Contains('/') || id.Length > 80 ? null : id;
    }

    // The url to store: the one sent, or the proxy url when only the Xero id
    // came. Null = no attachment in this request.
    private static string? AttachmentUrlOf(CreateLeaveApplicationDto dto) =>
        !string.IsNullOrWhiteSpace(dto.AttachmentUrl) ? dto.AttachmentUrl
        : XeroAttachmentUrl(dto.XeroFileId);

    // The org's working week, and its public holidays between `from` and `to`
    // — every year the range spans, so a 30 Dec - 2 Jan request skips New
    // Year's Day. Both are org-wide: production notes leave doesn't need
    // attendance's project-scoped resolution. Null WorkingDays means Mon-Fri;
    // the working week is one setting, the same in every year.
    private async Task<(HashSet<int> WorkingDays, IReadOnlySet<DateTime> Holidays)>
        ResolveCalendarAsync(DateTime from, DateTime to)
    {
        var org = _currentUser.OrganizationId is { } orgId
            ? await _organizations.GetByIdAsync(orgId)
            : null;

        // Main's Holidays module owns the calendar. GetInRangeAsync returns both
        // org-wide rows (ProjectId null) and project-scoped ones; leave is
        // org-wide, so only the former apply.
        var rows = await _holidays.GetInRangeAsync(from.Date, to.Date);

        return (LeaveAccrualMath.ParseWorkingDays(org?.WorkingDays),
                rows.Where(h => h.ProjectId is null)
                    .Select(h => DateTime.Parse(h.Date).Date)   // DTO carries yyyy-MM-dd
                    .ToHashSet());
    }

    // Rows are normally created by the year-rollover cron, but an employee may
    // apply before it has run for that year — so create on demand, exactly as
    // production's ensureEntitlement does.
    private async Task<LeaveEntitlement> EnsureEntitlementAsync(
        string employeeId, LeaveType type, int year)
    {
        var existing = (await _entitlements.GetForEmployeeYearAsync(employeeId, year))
            .FirstOrDefault(e => e.LeaveTypeId == type.Id);
        if (existing is not null) return existing;

        // Policy override, else the type default, as configured for `year` —
        // lifted to the Employment Act minimum for their years of service
        // (annual / sick leave only).
        var overrides = await _policies.GetLeaveEntitlementsAsync(employeeId, year);
        var entitled = StatutoryLeaveMinimum.Apply(
            LeaveDaysSchedule.Configured(overrides, type, year),
            type, await JoinDateOfAsync(employeeId), year, type.AccrualMethod);
        var now = DateTime.UtcNow;

        var row = new LeaveEntitlement
        {
            EmployeeId = employeeId,
            LeaveTypeId = type.Id,
            Year = year,
            EntitledDays = entitled,
            // PRO_RATED fills monthly via the cron; LUMP_SUM is whole up front.
            AccruedDays = type.AccrualMethod == LeaveAccrualMethod.PRO_RATED ? 0 : entitled,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await _entitlements.AddAsync(row);
        await _entitlements.SaveAsync();
        return row;
    }

    // Days the employee may book right now. Approved days are already counted
    // by AvailableDays; PENDING days are subtracted too, otherwise three
    // simultaneous requests could each pass the check on the same balance.
    private static readonly JsonSerializerOptions ApprovalJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static List<LeaveApprovalEntryDto> ReadTrail(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<LeaveApprovalEntryDto>>(json, ApprovalJson) ?? []; }
        catch (JsonException) { return []; }   // never let a bad trail block a decision
    }

    // Resolves requests that no longer have anyone to approve them.
    //
    // The submit-time rule only applies going forward. Rows written earlier can
    // become unreachable when the hierarchy changes underneath them — most
    // sharply when admins were removed from it (see OrgRoles), which deleted the
    // step that requests parked on. An unreachable request appears in no queue
    // and is refused for every caller: it is stuck, not pending.
    //
    // `apply: false` counts them without changing anything, so the damage can be
    // inspected before it is acted on. Idempotent: a resolved row is no longer
    // PENDING, so a second run finds nothing.
    public async Task<int> ReconcileUnreachableApprovalsAsync(bool apply)
    {
        var now = DateTime.UtcNow;
        var stuck = 0;
        var pending = (await _apps.GetAllAsync()).Where(a => ReviewStep(a) is not null).ToList();

        var approversByKey = await _router.CurrentApproversForManyAsync(
            Module,
            pending.Select(a => (a.EmployeeId, (string?)null, ReviewStep(a)!.Value)).ToList());

        foreach (var app in pending)
        {
            var approvers = approversByKey.GetValueOrDefault(
                (app.EmployeeId, null, ReviewStep(app)!.Value), []);
            if (approvers.Count > 0) continue;

            stuck++;
            if (!apply) continue;

            // Same rule as a new request with nobody to ask: it goes through.
            if (IsCancellationUnderReview(app))
            {
                await CompleteCancellationAsync(app, app.EmployeeId, "CANCELLATION_AUTO_APPROVED",
                    "No approver above the applicant.", byWhom: null);
                continue;
            }

            app.Status = LeaveStatus.APPROVED;
            app.DecidedAt = now;
            app.UpdatedAt = now;
            AppendTrail(app, app.CurrentStep, app.EmployeeId, "AUTO_APPROVED", "No approver above the applicant.");
            await _apps.UpdateAsync(app);
        }

        return stuck;
    }

    public async Task<IReadOnlyList<OrgApprovalDigestEntryDto>> GetOrgApprovalDigestAsync()
    {
        var countByKey = new Dictionary<(string ReviewerId, string OrganizationId), int>();
        var pending = (await _apps.GetAllAsync()).Where(a => ReviewStep(a) is not null).ToList();

        var approversByKey = await _router.CurrentApproversForManyAsync(
            Module,
            pending.Select(a => (a.EmployeeId, (string?)null, ReviewStep(a)!.Value)).ToList());

        foreach (var app in pending)
        {
            var approvers = approversByKey.GetValueOrDefault(
                (app.EmployeeId, null, ReviewStep(app)!.Value), []);
            foreach (var reviewerId in approvers)
            {
                var key = (reviewerId, app.OrganizationId);
                countByKey[key] = countByKey.GetValueOrDefault(key) + 1;
            }
        }

        return countByKey
            .Select(kv => new OrgApprovalDigestEntryDto
            {
                ReviewerId = kv.Key.ReviewerId,
                OrganizationId = kv.Key.OrganizationId,
                PendingCount = kv.Value,
            })
            .ToList();
    }

    private static void AppendTrail(
        LeaveApplication app, int step, string actorId, string decision, string? notes)
    {
        var trail = ReadTrail(app.Approvals);
        trail.Add(new LeaveApprovalEntryDto
        {
            Step = step,
            ApproverId = actorId,
            Decision = decision,
            DecidedAt = DateTime.UtcNow,
            Notes = notes,
        });
        app.Approvals = JsonSerializer.Serialize(trail, ApprovalJson);
    }

    private const double Tolerance = 0.0001;

    // Days the employee may book right now.
    //
    // Both APPROVED and PENDING days are subtracted. This is a DELIBERATE
    // divergence from production, which checks approved usage only: there, four
    // requests of 1 + 7 + 6 + 1 days each pass individually against a 14-day
    // entitlement, leaving 15 days pending that nothing ever summed. Approving
    // them in turn walks the employee past zero, because production's approve
    // path has no balance check either.
    //
    // Here a pending request holds its place, so the total can never exceed the
    // entitlement and an approver can say yes to anything in their queue without
    // checking the arithmetic themselves.
    //
    // The cost is that an employee can't submit alternatives ("either this week
    // or that week") and let the approver pick — they must cancel one first.
    // That is the accepted trade.
    // The balance check every apply and edit path runs. Null = the days fit.
    //
    // YEARLY types: the year's entitlement row is opened (unpaid ones too —
    // their usage is still tracked) and paid ones are checked against it.
    // EARNED types have no row: the person's credits are the balance.
    private async Task<string?> BalanceProblemAsync(
        string employeeId, LeaveType type, DateTime start, double totalDays, string? excludeApplicationId)
    {
        if (type.DaysSource == LeaveDaysSource.EARNED)
            return await EarnedBalanceProblemAsync(employeeId, type, start, totalDays, excludeApplicationId);

        var year = start.Year;
        var entitlement = await EnsureEntitlementAsync(employeeId, type, year);
        if (!type.Paid) return null;

        var available = await AvailableForApplyAsync(
            employeeId, type, entitlement, year, excludeApplicationId, startDate: start);
        if (totalDays <= available + Tolerance) return null;
        var rounded = Math.Round(available * 100) / 100;
        return $"Insufficient balance: requesting {totalDays} but only {rounded} available";
    }

    // EARNED: the request must fit alongside every approved and pending leave
    // of the type, each spending the credit that lapses soonest (see
    // LeaveCreditMath). Checked over ALL the person's leave of the type, not
    // one year's: credits cross year ends.
    private async Task<string?> EarnedBalanceProblemAsync(
        string employeeId, LeaveType type, DateTime start, double totalDays, string? excludeApplicationId)
    {
        var credits = CreditsOf(await CreditRowsForAsync(employeeId), type.Id);
        var existing = (await _apps.GetByEmployeeAsync(employeeId))
            .Where(a => a.LeaveTypeId == type.Id
                        && a.Status is LeaveStatus.APPROVED or LeaveStatus.PENDING
                        && a.Id != excludeApplicationId)
            .Select(a => new LeaveCreditMath.Use(a.Id, a.StartDate, a.TotalDays))
            .ToList();

        var extra = new LeaveCreditMath.Use("new", start, totalDays);
        if (LeaveCreditMath.Fits(credits, existing, extra)) return null;

        if (credits.Count == 0)
            return $"You have no {type.Name} days. Request days first, and apply once they're approved.";
        var available = LeaveCreditMath.AvailableOn(
            credits, LeaveCreditMath.Allocate(credits, existing), start);
        var rounded = Math.Round(available * 100) / 100;
        return $"Insufficient balance: requesting {totalDays} but only {rounded} {type.Name} "
               + $"day(s) are still valid on {start:d MMM yyyy}";
    }

    private async Task<List<LeaveCredit>> CreditRowsForAsync(string employeeId) =>
        _credits is null ? [] : await _credits.GetByEmployeeAsync(employeeId);

    // The live (unrevoked) credits of one type, for LeaveCreditMath.
    private static List<LeaveCreditMath.Credit> CreditsOf(IEnumerable<LeaveCredit> rows, string leaveTypeId) =>
        [.. rows
            .Where(c => c.LeaveTypeId == leaveTypeId && c.RevokedAt is null)
            .Select(c => new LeaveCreditMath.Credit(c.Id, c.Days, c.EarnedOn, c.ExpiresAt))];

    private async Task<double> AvailableForApplyAsync(
        string employeeId, LeaveType type, LeaveEntitlement row, int year,
        string? excludeApplicationId = null, DateTime? startDate = null)
    {
        var apps = (await _apps.GetByEmployeeAsync(employeeId))
            .Where(a => a.LeaveTypeId == type.Id && a.StartDate.Year == year)
            // An EDIT must not be checked against days its own request is
            // already reserving, or raising 2 days to 3 would fail at 14/14.
            .Where(a => excludeApplicationId is null || a.Id != excludeApplicationId)
            .ToList();

        var taken = apps.Where(a => a.Status == LeaveStatus.APPROVED).Sum(a => a.TotalDays);
        var pending = apps.Where(a => a.Status == LeaveStatus.PENDING).Sum(a => a.TotalDays);

        var method = row.AccrualMethod ?? type.AccrualMethod;

        // For PRO_RATED, production checks what the employee will have accrued
        // BY THE LEAVE START DATE, not today — so booking December leave in
        // March is allowed if they'll have earned it by then. Needs a join date;
        // without one we fall back to the accrued-so-far figure.
        var accrued = row.AccruedDays;
        if (method == LeaveAccrualMethod.PRO_RATED && startDate is { } start)
        {
            var membership = await _directory.GetMembershipForUserAsync(employeeId);
            var forecast = LeaveAccrualMath.ProRatedAccrualOnDate(
                row.EntitledDays, membership?.JoinDate, year, start);
            accrued = Math.Max(accrued, forecast);
        }

        var available = LeaveAccrualMath.AvailableDays(
            method, row.EntitledDays, accrued, row.CarriedDays, row.CarriedExpired, taken);

        return Math.Max(0, available - pending);
    }

    // Approved UNPAID leave is docked from pay, so a generated payroll draft for
    // any month it touches is now behind — mark it, so it has to be re-run
    // before it can be submitted. Paid leave changes no figure, and flagging
    // every annual-leave approval would bury the warnings that matter. Still-
    // pending leave (a step advanced, not decided) changes nothing yet.
    private async Task MarkPayrollIfUnpaidApprovedAsync(LeaveApplication app)
    {
        if (_drafts is null || app.Status != LeaveStatus.APPROVED) return;
        var type = await _types.GetByIdAsync(app.LeaveTypeId);
        if (type is null || type.Paid) return;
        await _drafts.MarkDraftsCoveringAsync(app.StartDate, app.EndDate, app.EmployeeId);
        await _drafts.MarkLaterDraftsAsync(app.EndDate, app.EmployeeId);
    }

    public async Task<LeaveTransitionResult> ApproveAsync(string id, string approverId)
    {
        var (found, error) = await AuthorizeAsync(id, approverId);
        if (error is not null) return error;

        // AuthorizeAsync only ever returns a null application together with an
        // error, so past the guard this is non-null.
        var app = found!;
        var now = DateTime.UtcNow;
        AppendTrail(app, app.CurrentStep, approverId, "APPROVED", null);
        var stepCount = await _router.StepCountAsync(Module, app.EmployeeId);
        var isFinal = app.CurrentStep + 1 >= stepCount;
        if (isFinal)
        {
            app.Status = LeaveStatus.APPROVED;
            app.DecidedAt = now;
        }
        else
        {
            app.CurrentStep += 1;   // advance to the next step; stays PENDING
        }
        app.UpdatedAt = now;
        await _apps.UpdateAsync(app);
        await MarkPayrollIfUnpaidApprovedAsync(app);

        // Still PENDING here means the chain advanced, so NotifyAsync also
        // reaches the next step's approver.
        await NotifyAsync(app, RealtimeAction.APPROVED, notifyApplicant: true);
        return new LeaveTransitionResult(true, true, ToDto(app));
    }

    // Approve many applications in one gesture. Every id is judged on its own:
    // one that isn't the caller's to decide, or that someone else already
    // decided, fails on its own line and never blocks the rest.
    //
    // There is deliberately no bulk REJECT counterpart. Rejection requires a
    // remark, and one remark stapled to a dozen unrelated requests tells each
    // employee nothing about why theirs was refused — so rejection stays one at
    // a time, where the reason can be about that request.
    //
    // No balance check here, matching the single-approve path above (and
    // production, which checks balance on APPLY only). Adding one here would
    // make bulk stricter than the button next to it.
    public async Task<LeaveBulkResult> BulkApproveAsync(IReadOnlyList<string> ids, string approverId)
    {
        if (ids.Count > MaxBulkIds)
        {
            return new LeaveBulkResult(0, ids.Count, [
                new LeaveBulkResultItem(string.Empty, false, $"Too many requests — pick fewer than {MaxBulkIds}."),
            ]);
        }

        var items = new List<LeaveBulkResultItem>(ids.Count);
        var approved = new List<LeaveApplication>();

        // Same split as the claims bulk: step counts batched, AuthorizeAsync
        // left per-application because it is the permission check.
        var batch = (await _apps.GetAllAsync())
            .Where(a => ids.Contains(a.Id))
            .Select(a => (a.EmployeeId, (string?)null))
            .Distinct()
            .ToList();
        var stepCounts = await _router.StepCountForManyAsync(Module, batch);

        // Distinct: the same id twice would otherwise count as two successes
        // while only one application moved.
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            var (found, error) = await AuthorizeAsync(id, approverId);
            if (error is not null)
            {
                items.Add(new LeaveBulkResultItem(id, false,
                    error.Error ?? "You can't approve this leave request."));
                continue;
            }

            var app = found!;
            var now = DateTime.UtcNow;
            AppendTrail(app, app.CurrentStep, approverId, "APPROVED", null);
            var stepCount = stepCounts.GetValueOrDefault((app.EmployeeId, null));
            if (app.CurrentStep + 1 >= stepCount)
            {
                app.Status = LeaveStatus.APPROVED;
                app.DecidedAt = now;
            }
            else
            {
                app.CurrentStep += 1;   // advance to the next step; stays PENDING
            }

            app.UpdatedAt = now;
            await _apps.UpdateAsync(app);
            await MarkPayrollIfUnpaidApprovedAsync(app);
            approved.Add(app);
            items.Add(new LeaveBulkResultItem(id, true));
        }

        // Notify after every write lands, so an applicant refreshing on the first
        // notification sees the whole batch decided rather than a partial state.
        foreach (var app in approved)
            await NotifyAsync(app, RealtimeAction.APPROVED, notifyApplicant: true);

        return new LeaveBulkResult(items.Count(i => i.Ok), items.Count(i => !i.Ok), items);
    }

    public async Task<LeaveTransitionResult> RejectAsync(string id, string approverId, string? reviewNotes)
    {
        var (found, error) = await AuthorizeAsync(id, approverId);
        if (error is not null) return error;

        // AuthorizeAsync only ever returns a null application together with an
        // error, so past the guard this is non-null.
        var app = found!;
        var now = DateTime.UtcNow;
        AppendTrail(app, app.CurrentStep, approverId, "REJECTED", reviewNotes);
        app.Status = LeaveStatus.REJECTED;
        app.ReviewNotes = reviewNotes;
        app.DecidedAt = now;
        app.UpdatedAt = now;
        await _apps.UpdateAsync(app);

        // notifyApprovers: the request just left every reviewer's queue, and a
        // rejected row is no longer PENDING for NotifyAsync to infer that from.
        await NotifyAsync(app, RealtimeAction.REJECTED, notifyApplicant: true, notifyApprovers: true);
        return new LeaveTransitionResult(true, true, ToDto(app));
    }

    // Cancel is PENDING-only, and that is a deliberate narrowing.
    //
    // Production ships no cancel at all: `cancelLeaveApplication` exists in its
    // service layer but nothing calls it — an employee's only escape hatch is
    // editing a request that hasn't been reviewed yet. So there is no rule here
    // to port, and anything we allow is a NEW feature.
    //
    // Pending-only is the conservative shape: an employee can withdraw a request
    // nobody has acted on, which changes no balance (pending days were never
    // deducted). Undoing APPROVED leave means returning days someone already
    // granted — and, with no date guard, days the employee may already have
    // taken. That stays with an admin until the business decides otherwise.
    public async Task<LeaveTransitionResult> CancelAsync(string id, string userId)
    {
        var application = await _apps.GetByIdAsync(id);
        if (application is null)
            return new LeaveTransitionResult(false, false, null, "Application not found");

        if (application.EmployeeId != userId)
            return new LeaveTransitionResult(true, false, null, "Only the applicant can cancel");

        if (application.Status == LeaveStatus.CANCELLED)
            return new LeaveTransitionResult(true, true, ToDto(application));   // idempotent

        if (application.Status != LeaveStatus.PENDING)
            return new LeaveTransitionResult(true, false, ToDto(application),
                "Only pending leave can be cancelled");

        application.Status = LeaveStatus.CANCELLED;
        application.UpdatedAt = DateTime.UtcNow;
        AppendTrail(application, application.CurrentStep, userId, "WITHDRAWN", null);
        await _apps.UpdateAsync(application);

        // The approvers are the ones who need this: a withdrawn request should
        // disappear from their queue rather than sit there until they reload.
        await NotifyAsync(application, RealtimeAction.CANCELLED,
            notifyApplicant: false, notifyApprovers: true);
        await AuditAsync(application, AuditActions.LeaveCancelled,
            $"{await PersonAsync(userId)} withdrew their pending {await TypeNameAsync(application)} request",
            new { Before = "PENDING" });
        return new LeaveTransitionResult(true, true, ToDto(application));
    }

    // An admin/owner cancels leave in any live state: a PENDING request nobody
    // has decided, APPROVED leave (days return), or approved leave with a
    // cancellation request still working its way up the chain. The controller
    // gates the role.
    public async Task<LeaveTransitionResult> AdminCancelAsync(string id, string adminId, string? reason)
    {
        var application = await _apps.GetByIdAsync(id);
        if (application is null)
            return new LeaveTransitionResult(false, false, null, "Application not found");
        if (await IsCallersOwnAsync(application.EmployeeId))
            return new LeaveTransitionResult(true, false, ToDto(application), Employees.OwnRecordRule.Refusal);

        if (application.Status == LeaveStatus.CANCELLED)
            return new LeaveTransitionResult(true, true, ToDto(application));   // idempotent

        if (application.Status is not (LeaveStatus.PENDING or LeaveStatus.APPROVED))
            return new LeaveTransitionResult(true, false, ToDto(application),
                "Rejected leave has nothing to cancel.");

        var note = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        var before = application.Status;
        var wasUnderReview = IsCancellationUnderReview(application);
        // Read BEFORE the change: whoever this was waiting on needs it gone
        // from their queue, and once it is CANCELLED it waits on nobody.
        var reviewers = await ReviewersAsync(application);

        application.Status = LeaveStatus.CANCELLED;
        if (wasUnderReview) application.CancellationStatus = LeaveCancellationStatus.APPROVED;
        application.UpdatedAt = DateTime.UtcNow;
        // On the trail rather than in ReviewNotes: that field holds the
        // approver's last word, which should survive the cancellation.
        AppendTrail(application, ReviewStep(application) ?? application.CurrentStep, adminId, "ADMIN_CANCELLED", note);
        await _apps.UpdateAsync(application);

        // Unpaid APPROVED leave fed payroll's deductions, so an open draft
        // covering these dates was built from days that no longer count.
        if (before == LeaveStatus.APPROVED) await MarkPayrollIfUnpaidAsync(application);

        await PublishAsync(application, RealtimeAction.CANCELLED, [application.EmployeeId, .. reviewers]);
        await NotifyCancelledAsync(application, byWhom: "an admin", note, daysReturned: before == LeaveStatus.APPROVED);
        await AuditAsync(application, AuditActions.LeaveAdminCancel,
            $"Cancelled {await PersonAsync(application.EmployeeId)}'s {before.ToString().ToLowerInvariant()} "
            + $"{await TypeNameAsync(application)} ({application.StartDate:d MMM}–{application.EndDate:d MMM yyyy})",
            new { Before = before.ToString(), CancellationWasPending = wasUnderReview, Reason = note, application.TotalDays });
        return new LeaveTransitionResult(true, true, ToDto(application));
    }

    // ---- An admin changes someone's leave before it starts ----
    //
    // Type, dates, duration and reason, on PENDING or APPROVED leave that hasn't
    // started yet (Malaysia time) and has no cancellation under review. The
    // status stays: approved leave stays approved — an admin may grant leave
    // directly, as applying on behalf does — and pending leave stays at its
    // step, now showing the new dates to whoever reviews it. The same checks
    // as applying run on the new figures: working days, the balance (without
    // this request's own days), who the type is for. The new dates can't be in
    // the past either.
    public async Task<LeaveApplyResult> AdminEditAsync(
        string id, CreateLeaveApplicationDto dto, string adminId)
    {
        var app = await _apps.GetByIdAsync(id);
        if (app is null) return new LeaveApplyResult(false, null, null);   // → 404
        if (await IsCallersOwnAsync(app.EmployeeId))
            return new LeaveApplyResult(false, null, Employees.OwnRecordRule.Refusal);

        if (app.Status is not (LeaveStatus.PENDING or LeaveStatus.APPROVED))
            return new LeaveApplyResult(false, null, "Only pending or approved leave can be changed.");
        if (IsCancellationUnderReview(app))
            return new LeaveApplyResult(false, null,
                "A cancellation request is under review for this leave. Decide that first.");

        var today = Attendance.AttendanceTime.StartOfLocalDay(DateTime.UtcNow).Date;
        if (app.StartDate.Date <= today)
            return new LeaveApplyResult(false, null,
                "This leave has already started, so it can't be changed. Cancel it instead if it shouldn't stand.");

        var type = await _types.GetByIdAsync(dto.LeaveTypeId);
        if (type is null) return new LeaveApplyResult(false, null, "Leave type not found");
        // Keeping the type it already has is fine even if it was archived since;
        // switching TO an archived one, or to one that isn't for this employee, isn't.
        if (type.Id != app.LeaveTypeId)
        {
            if (type.IsArchived) return new LeaveApplyResult(false, null, "Leave type is archived");
            if (!LeaveEligibility.Allows(type, await GenderOfAsync(app.EmployeeId)))
                return new LeaveApplyResult(false, null, LeaveEligibility.Refusal(type));
        }

        var start = dto.StartDate!.Value.Date;
        var end = dto.EndDate!.Value.Date;
        if (end < start)
            return new LeaveApplyResult(false, null, "End date is before start date");
        if (start < today)
            return new LeaveApplyResult(false, null, "The new dates can't be in the past.");
        if (dto.Duration != LeaveDuration.FULL_DAY && start != end)
            return new LeaveApplyResult(false, null,
                "Half-day leave must start and end on the same day");

        var unchanged = type.Id == app.LeaveTypeId
                        && start == app.StartDate.Date
                        && end == app.EndDate.Date
                        && dto.Duration == app.Duration;
        // Null = not sent, keep it; blank = clear it.
        var newReason = dto.Reason is null ? app.Reason
            : string.IsNullOrWhiteSpace(dto.Reason) ? null : dto.Reason.Trim();
        var reasonChanged = newReason != app.Reason;

        // Saved with nothing different: nothing to record or tell anyone.
        if (unchanged && !reasonChanged) return new LeaveApplyResult(true, ToDto(app), null);

        var totalDays = app.TotalDays;
        if (!unchanged)
        {
            totalDays = await CountDaysAsync(start, end, dto.Duration);
            if (totalDays <= 0)
                return new LeaveApplyResult(false, null, "Selected dates contain no working days");

            if (await BalanceProblemAsync(app.EmployeeId, type, start, totalDays, excludeApplicationId: id)
                is { } balanceProblem)
                return new LeaveApplyResult(false, null, balanceProblem);
        }

        var oldType = await _types.GetByIdAsync(app.LeaveTypeId);
        var before = $"{oldType?.Name ?? "Leave"} {app.StartDate:d MMM}–{app.EndDate:d MMM yyyy} ({app.TotalDays:0.#} day(s))";
        var oldStart = app.StartDate;
        var oldEnd = app.EndDate;

        app.LeaveTypeId = type.Id;
        app.StartDate = start;
        app.EndDate = end;
        app.Duration = dto.Duration;
        app.TotalDays = totalDays;
        app.Reason = newReason;
        app.UpdatedAt = DateTime.UtcNow;

        var after = $"{type.Name} {start:d MMM}–{end:d MMM yyyy} ({totalDays:0.#} day(s))";
        AppendTrail(app, app.CurrentStep, adminId, "ADMIN_EDITED", unchanged ? "Reason changed" : $"{before} → {after}");
        await _apps.UpdateAsync(app);

        // Approved unpaid leave is docked from pay: a draft covering either the
        // old dates or the new ones was built from days that have now moved.
        if (app.Status == LeaveStatus.APPROVED && !unchanged && _drafts is not null)
        {
            if (oldType is { Paid: false })
            {
                await _drafts.MarkDraftsCoveringAsync(oldStart, oldEnd, app.EmployeeId);
                await _drafts.MarkLaterDraftsAsync(oldEnd, app.EmployeeId);
            }
            if (!type.Paid)
            {
                await _drafts.MarkDraftsCoveringAsync(start, end, app.EmployeeId);
                await _drafts.MarkLaterDraftsAsync(end, app.EmployeeId);
            }
        }

        await NotifyAsync(app, RealtimeAction.UPDATED, notifyApplicant: true);
        if (!unchanged)
        {
            await _notifications.NotifyAsync(
                app.OrganizationId, app.EmployeeId, NotificationType.LEAVE_REVIEWED,
                "Your leave was changed",
                $"An admin changed your leave: {before} → {after}.",
                "/leave");
        }
        await AuditAsync(app, AuditActions.LeaveAdminEdit,
            $"Changed {await PersonAsync(app.EmployeeId)}'s {app.Status.ToString().ToLowerInvariant()} leave: "
            + (unchanged ? "reason only" : $"{before} → {after}"),
            new { Before = before, After = after, app.Status });
        return new LeaveApplyResult(true, ToDto(app), null);
    }

    // ---- The employee asks to cancel APPROVED leave ----
    //
    // Goes up the SAME chain the leave did, layer by layer; the last layer's
    // yes cancels it and the days come back. Nobody above the employee → it
    // cancels at once. Only before the leave starts: once it has begun the
    // days are being (or were) taken, and undoing that is an admin's call.

    public async Task<LeaveTransitionResult> RequestCancellationAsync(string id, string userId, string? reason)
    {
        var application = await _apps.GetByIdAsync(id);
        if (application is null)
            return new LeaveTransitionResult(false, false, null, "Application not found");

        if (application.EmployeeId != userId)
            return new LeaveTransitionResult(true, false, null, "Only the applicant can ask to cancel");

        if (IsCancellationUnderReview(application))
            return new LeaveTransitionResult(true, true, ToDto(application));   // already asked

        if (application.Status != LeaveStatus.APPROVED)
            return new LeaveTransitionResult(true, false, ToDto(application),
                "Only approved leave needs a cancellation request — a pending one can be cancelled directly.");

        var today = Attendance.AttendanceTime.StartOfLocalDay(DateTime.UtcNow);
        if (application.StartDate.Date <= today.Date)
            return new LeaveTransitionResult(true, false, ToDto(application),
                "This leave has already started, so it can't be cancelled from here. Ask an admin.");

        var note = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        var now = DateTime.UtcNow;
        application.CancellationStatus = LeaveCancellationStatus.PENDING;
        application.CancellationStep = 0;
        application.CancellationReason = note;
        application.CancellationRequestedAt = now;
        application.UpdatedAt = now;
        AppendTrail(application, 0, userId, "CANCELLATION_REQUESTED", note);

        var who = await PersonAsync(userId);
        var typeName = await TypeNameAsync(application);
        await AuditAsync(application, AuditActions.LeaveCancelRequest,
            $"{who} asked to cancel their approved {typeName} ({application.StartDate:d MMM}–{application.EndDate:d MMM yyyy})",
            new { Reason = note, application.TotalDays });

        if (await _router.StepCountAsync(Module, application.EmployeeId) == 0)
        {
            await CompleteCancellationAsync(application, userId, "CANCELLATION_AUTO_APPROVED",
                "No approver above the applicant.", byWhom: null);
            return new LeaveTransitionResult(true, true, ToDto(application));
        }

        await _apps.UpdateAsync(application);

        var reviewers = await ReviewersAsync(application);
        await PublishAsync(application, RealtimeAction.UPDATED, reviewers);
        foreach (var reviewerId in reviewers)
        {
            await _notifications.NotifyAsync(
                application.OrganizationId, reviewerId, NotificationType.LEAVE_SUBMITTED,
                "Leave cancellation to review",
                $"{who} wants to cancel their approved {typeName} ({application.StartDate:MMM d}–{application.EndDate:MMM d})."
                + (note is null ? "" : $" Reason: {note}"),
                "/leave");
        }
        return new LeaveTransitionResult(true, true, ToDto(application));
    }

    public async Task<LeaveTransitionResult> WithdrawCancellationAsync(string id, string userId)
    {
        var application = await _apps.GetByIdAsync(id);
        if (application is null)
            return new LeaveTransitionResult(false, false, null, "Application not found");

        if (application.EmployeeId != userId)
            return new LeaveTransitionResult(true, false, null, "Only the applicant can withdraw it");

        if (!IsCancellationUnderReview(application))
            return new LeaveTransitionResult(true, false, ToDto(application),
                "There's no cancellation request waiting on this leave.");

        var reviewers = await ReviewersAsync(application);
        application.CancellationStatus = LeaveCancellationStatus.WITHDRAWN;
        application.UpdatedAt = DateTime.UtcNow;
        AppendTrail(application, application.CancellationStep, userId, "CANCELLATION_WITHDRAWN", null);
        await _apps.UpdateAsync(application);

        await PublishAsync(application, RealtimeAction.UPDATED, reviewers);
        await AuditAsync(application, AuditActions.LeaveCancelWithdraw,
            $"{await PersonAsync(userId)} withdrew their request to cancel {await TypeNameAsync(application)}",
            null);
        return new LeaveTransitionResult(true, true, ToDto(application));
    }

    public async Task<LeaveTransitionResult> ApproveCancellationAsync(string id, string approverId)
    {
        var (application, error) = await AuthorizeCancellationAsync(id, approverId);
        if (error is not null) return error;

        var steps = await _router.StepCountAsync(Module, application!.EmployeeId);
        var isFinal = application.CancellationStep + 1 >= steps;
        var who = await PersonAsync(application.EmployeeId);
        var typeName = await TypeNameAsync(application);

        await AuditAsync(application, AuditActions.LeaveCancelApprove,
            $"Approved {who}'s request to cancel {typeName}"
            + (isFinal ? " — final step, leave cancelled" : $" — step {application.CancellationStep + 1} of {steps}"),
            new { Step = application.CancellationStep + 1, Steps = steps, Final = isFinal });

        if (isFinal)
        {
            await CompleteCancellationAsync(application, approverId, "CANCELLATION_APPROVED", null, byWhom: "your approver");
            return new LeaveTransitionResult(true, true, ToDto(application));
        }

        AppendTrail(application, application.CancellationStep, approverId, "CANCELLATION_APPROVED", null);
        application.CancellationStep += 1;
        application.UpdatedAt = DateTime.UtcNow;
        await _apps.UpdateAsync(application);

        // Off this approver's queue, onto the next layer's.
        var next = await ReviewersAsync(application);
        await PublishAsync(application, RealtimeAction.UPDATED, [approverId, .. next]);
        foreach (var reviewerId in next)
        {
            await _notifications.NotifyAsync(
                application.OrganizationId, reviewerId, NotificationType.LEAVE_SUBMITTED,
                "Leave cancellation to review",
                $"{who} wants to cancel their approved {typeName} ({application.StartDate:MMM d}–{application.EndDate:MMM d}).",
                "/leave");
        }
        return new LeaveTransitionResult(true, true, ToDto(application));
    }

    public async Task<LeaveTransitionResult> RejectCancellationAsync(string id, string approverId, string? reviewNotes)
    {
        var (application, error) = await AuthorizeCancellationAsync(id, approverId);
        if (error is not null) return error;

        var note = string.IsNullOrWhiteSpace(reviewNotes) ? null : reviewNotes.Trim();
        application!.CancellationStatus = LeaveCancellationStatus.REJECTED;
        application.UpdatedAt = DateTime.UtcNow;
        AppendTrail(application, application.CancellationStep, approverId, "CANCELLATION_REJECTED", note);
        await _apps.UpdateAsync(application);

        var typeName = await TypeNameAsync(application);
        await PublishAsync(application, RealtimeAction.UPDATED, [application.EmployeeId, approverId]);
        await _notifications.NotifyAsync(
            application.OrganizationId, application.EmployeeId, NotificationType.LEAVE_REVIEWED,
            "Cancellation declined",
            $"Your request to cancel {typeName} ({application.StartDate:MMM d}–{application.EndDate:MMM d}) was declined — the leave still stands."
            + (note is null ? "" : $" Reason: {note}"),
            "/leave");
        await AuditAsync(application, AuditActions.LeaveCancelReject,
            $"Rejected {await PersonAsync(application.EmployeeId)}'s request to cancel {typeName}",
            new { Step = application.CancellationStep + 1, Reason = note });
        return new LeaveTransitionResult(true, true, ToDto(application));
    }

    // The leave is cancelled: by the last layer of the chain, by nobody being
    // above the employee, or by the unreachable-approver sweep. The days come
    // back on their own — "taken" only sums APPROVED leave.
    private async Task CompleteCancellationAsync(
        LeaveApplication application, string actorId, string decision, string? note, string? byWhom)
    {
        var reviewers = await ReviewersAsync(application);
        AppendTrail(application, application.CancellationStep, actorId, decision, note);
        application.Status = LeaveStatus.CANCELLED;
        application.CancellationStatus = LeaveCancellationStatus.APPROVED;
        application.UpdatedAt = DateTime.UtcNow;
        await _apps.UpdateAsync(application);

        await MarkPayrollIfUnpaidAsync(application);
        await PublishAsync(application, RealtimeAction.CANCELLED, [application.EmployeeId, .. reviewers]);
        await NotifyCancelledAsync(application, byWhom, application.CancellationReason, daysReturned: true);
        await AuditAsync(application, AuditActions.LeaveCancelled,
            $"{await PersonAsync(application.EmployeeId)}'s {await TypeNameAsync(application)} "
            + $"({application.StartDate:d MMM}–{application.EndDate:d MMM yyyy}) cancelled — {application.TotalDays:0.#} day(s) returned",
            new { Via = decision, application.TotalDays });
    }

    private async Task<(LeaveApplication? App, LeaveTransitionResult? Error)> AuthorizeCancellationAsync(
        string id, string approverId)
    {
        var app = await _apps.GetByIdAsync(id);
        if (app is null)
            return (null, new LeaveTransitionResult(false, false, null, "Application not found"));

        if (!IsCancellationUnderReview(app))
            return (app, new LeaveTransitionResult(true, false, ToDto(app),
                "There's no cancellation request waiting on this leave."));

        var approvers = await _router.CurrentApproversAsync(Module, app.EmployeeId, app.CancellationStep);
        if (!approvers.Contains(approverId))
            return (null, new LeaveTransitionResult(true, false, null,
                "You are not authorized to review this step"));

        return (app, null);
    }

    // The step a leave waits on a reviewer at — a new request, or a request to
    // cancel an approved one — or null when it waits on nobody.
    private static int? ReviewStep(LeaveApplication a) =>
        a.Status == LeaveStatus.PENDING ? a.CurrentStep
        : IsCancellationUnderReview(a) ? a.CancellationStep
        : null;

    private static bool IsCancellationUnderReview(LeaveApplication a) =>
        a.Status == LeaveStatus.APPROVED && a.CancellationStatus == LeaveCancellationStatus.PENDING;

    private async Task<IReadOnlyList<string>> ReviewersAsync(LeaveApplication a) =>
        ReviewStep(a) is { } step ? await _router.CurrentApproversAsync(Module, a.EmployeeId, step) : [];

    private Task PublishAsync(LeaveApplication a, RealtimeAction action, IEnumerable<string?> targets) =>
        _realtime.PublishAsync(a.OrganizationId, targets.Distinct().ToList(),
            RealtimeEventDto.For(RealtimeScope.LEAVE, action, a.Id));

    // `daysReturned`: false for a request that was only PENDING — nothing had
    // been taken from the balance, so saying it came back would be untrue.
    private async Task NotifyCancelledAsync(LeaveApplication a, string? byWhom, string? reason, bool daysReturned)
    {
        var typeName = await TypeNameAsync(a);
        await _notifications.NotifyAsync(
            a.OrganizationId, a.EmployeeId, NotificationType.LEAVE_REVIEWED,
            "Leave cancelled",
            $"Your {typeName} ({a.StartDate:MMM d}–{a.EndDate:MMM d}) was cancelled"
            + (byWhom is null ? "." : $" by {byWhom}.")
            + (daysReturned ? $" The {a.TotalDays:0.#} day(s) are back in your balance." : "")
            + (string.IsNullOrEmpty(reason) ? "" : $" Reason: {reason}"),
            "/leave");
    }

    // Unpaid leave feeds payroll's deductions, so an open draft covering these
    // dates was built from days that no longer count. Paid leave changes no
    // payslip figure.
    private async Task MarkPayrollIfUnpaidAsync(LeaveApplication a)
    {
        if (_drafts is null) return;
        var type = await _types.GetByIdAsync(a.LeaveTypeId);
        if (type is { Paid: false })
        {
            await _drafts.MarkDraftsCoveringAsync(a.StartDate, a.EndDate, a.EmployeeId);
            await _drafts.MarkLaterDraftsAsync(a.EndDate, a.EmployeeId);
        }
    }

    private async Task<string> PersonAsync(string userId)
    {
        var name = (await _supervision.GetNamesAsync([userId])).GetValueOrDefault(userId);
        if (!string.IsNullOrWhiteSpace(name)) return name;
        return (await _supervision.GetEmailsAsync([userId])).GetValueOrDefault(userId) ?? "An employee";
    }

    private async Task<string> TypeNameAsync(LeaveApplication a) =>
        (await _types.GetByIdAsync(a.LeaveTypeId))?.Name ?? "leave";

    private Task AuditAsync(LeaveApplication a, string action, string summary, object? metadata) =>
        _audit is null
            ? Task.CompletedTask
            : _audit.WriteAsync(new AuditEvent(action, summary,
                TargetType: "LeaveApplication", TargetId: a.Id, Metadata: metadata,
                // Explicit: the reconcile sweep can run without a request org.
                OrganizationId: a.OrganizationId));

    // Live nudge for one leave request. Approvers are resolved from the row's
    // CURRENT step, so a multi-step chain notifies exactly the people who now
    // have to act — and nobody who doesn't.
    //
    // `notifyApprovers` forces the approver fan-out for the terminal states
    // (rejected, cancelled), where the PENDING check would otherwise conclude
    // there is nobody left to tell.
    private async Task NotifyAsync(
        LeaveApplication app,
        RealtimeAction action,
        bool notifyApplicant,
        bool notifyApprovers = false)
    {
        var targets = new List<string?>();
        if (notifyApplicant) targets.Add(app.EmployeeId);

        var approvers = notifyApprovers || app.Status == LeaveStatus.PENDING
            ? await _router.CurrentApproversAsync(Module, app.EmployeeId, app.CurrentStep)
            : [];
        targets.AddRange(approvers);

        await _realtime.PublishAsync(
            app.OrganizationId,
            targets,
            RealtimeEventDto.For(RealtimeScope.LEAVE, action, app.Id));

        // The team's action chat hears final decisions, not each step of a chain.
        if (_teamChat is not null
            && ((action == RealtimeAction.APPROVED && app.Status == LeaveStatus.APPROVED)
                || (action == RealtimeAction.REJECTED && app.Status == LeaveStatus.REJECTED)))
        {
            var leaveType = (await _types.GetByIdAsync(app.LeaveTypeId))?.Name ?? "Leave";
            await _teamChat.LeaveDecidedAsync(
                app.OrganizationId, app.EmployeeId, leaveType, app.TotalDays, app.StartDate, app.EndDate,
                approved: action == RealtimeAction.APPROVED,
                // Applied for them by an admin (ApplyOnBehalfAsync), not an
                // imported row a supervisor then decided.
                byAdmin: action == RealtimeAction.APPROVED
                         && app.Approvals?.Contains("\"ADMIN_APPLIED\"", StringComparison.Ordinal) == true);
        }

        // Persisted in-app notification, on top of the ephemeral SSE nudge above.
        // Only the two "needs someone's attention" moments get one — UPDATED and
        // CANCELLED are noisier than they're worth in a bell (same call as Claims).
        switch (action)
        {
            case RealtimeAction.SUBMITTED:
            {
                var typeName = (await _types.GetByIdAsync(app.LeaveTypeId))?.Name ?? "Leave";
                foreach (var reviewerId in approvers)
                {
                    if (string.IsNullOrEmpty(reviewerId)) continue;
                    await _notifications.NotifyAsync(
                        app.OrganizationId, reviewerId, NotificationType.LEAVE_SUBMITTED,
                        "New leave request to review",
                        $"{app.TotalDays:0.#} day(s) of {typeName} ({app.StartDate:MMM d}–{app.EndDate:MMM d}) needs your review.",
                        "/leave");
                }
                break;
            }

            case RealtimeAction.APPROVED or RealtimeAction.REJECTED when notifyApplicant:
            {
                var typeName = (await _types.GetByIdAsync(app.LeaveTypeId))?.Name ?? "Leave";
                var title = action == RealtimeAction.APPROVED ? "Leave approved" : "Leave rejected";
                await _notifications.NotifyAsync(
                    app.OrganizationId, app.EmployeeId, NotificationType.LEAVE_REVIEWED,
                    title,
                    action == RealtimeAction.APPROVED
                        ? $"Your {typeName} request ({app.StartDate:MMM d}–{app.EndDate:MMM d}) was approved."
                        : $"Your {typeName} request ({app.StartDate:MMM d}–{app.EndDate:MMM d}) was rejected.{(string.IsNullOrEmpty(app.ReviewNotes) ? "" : $" Reason: {app.ReviewNotes}")}",
                    "/leave");
                break;
            }

        }
    }

    // Loads the app and checks the caller may act at its current step. Returns
    // an error result (to return as-is) on any failure; otherwise the app.
    private async Task<(LeaveApplication? App, LeaveTransitionResult? Error)> AuthorizeAsync(
        string id, string approverId)
    {
        var app = await _apps.GetByIdAsync(id);
        if (app is null)
            return (null, new LeaveTransitionResult(false, false, null, "Application not found"));

        if (app.Status != LeaveStatus.PENDING)
            return (app, new LeaveTransitionResult(true, false, ToDto(app),
                "Application is not pending"));

        // DECIDED: 403 with a message, not a 404 that hides the request.
        // An earlier V2 draft returned 404 so a non-approver couldn't tell the
        // request existed. We match production instead — and it keeps the module
        // self-consistent, since /leave/balances/{employeeId} already answers 403
        // for someone in your org who isn't yours to read. Revisit only if
        // approvals are ever exposed to an external API-key caller.
        var approvers = await _router.CurrentApproversAsync(Module, app.EmployeeId, app.CurrentStep);
        if (!approvers.Contains(approverId))
            return (null, new LeaveTransitionResult(true, false, null,
                "You are not authorized to review this step"));

        return (app, null);
    }

    private static string? Iso(DateTime? d) =>
        d is null ? null : DateTime.SpecifyKind(d.Value, DateTimeKind.Utc).ToString("o");

    // Where the proxy for a Xero-hosted attachment lives. Null for a local
    // file, whose own stored url is already right.
    private static string? XeroAttachmentUrl(string? xeroFileId) =>
        string.IsNullOrWhiteSpace(xeroFileId) ? null : $"/leave/files/{xeroFileId}/content";

    private static LeaveApplicationDto ToDto(LeaveApplication a) => new()
    {
        Id = a.Id,
        EmployeeId = a.EmployeeId,
        LeaveTypeId = a.LeaveTypeId,
        StartDate = a.StartDate.ToString("yyyy-MM-dd"),
        EndDate = a.EndDate.ToString("yyyy-MM-dd"),
        TotalDays = a.TotalDays,
        Duration = a.Duration,
        Reason = a.Reason,
        Status = a.Status,
        ReviewNotes = a.ReviewNotes,
        DecidedAt = Iso(a.DecidedAt),
        CancellationStatus = a.CancellationStatus,
        CancellationReason = a.CancellationReason,
        CancellationRequestedAt = Iso(a.CancellationRequestedAt),
        CreatedAt = Iso(a.CreatedAt) ?? string.Empty,
        AttachmentName = a.AttachmentName,
        // DERIVED from the file id whenever there is one, rather than trusting
        // the stored url. Rows imported from the reference app carry ITS route
        // — "/api/leave/files/{id}/content" — which this API does not serve, so
        // the browser asked for a path that 404s and the attachment looked lost
        // even with the file sitting in Xero. The id is the real data; the url
        // is a function of it.
        AttachmentUrl = XeroAttachmentUrl(a.XeroFileId) ?? a.AttachmentUrl,
        // Same state rules EditAsync enforces.
        CanEdit = CanApplicantEdit(a),
    };
}
