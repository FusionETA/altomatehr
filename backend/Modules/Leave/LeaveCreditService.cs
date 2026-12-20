using System.Text.Json;
using AltomateHR.Api.Common;
using AltomateHR.Api.Modules.Attendance;
using AltomateHR.Api.Modules.Audit;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Leave.Dtos;
using AltomateHR.Api.Modules.Leave.Entities;
using AltomateHR.Api.Modules.Notifications;
using AltomateHR.Api.Modules.Notifications.Entities;
using AltomateHR.Api.Modules.Overtime;
using AltomateHR.Api.Modules.Overtime.Entities;
using AltomateHR.Api.Modules.Realtime;
using AltomateHR.Api.Modules.Realtime.Dtos;
using AltomateHR.Api.Modules.Teams;

namespace AltomateHR.Api.Modules.Leave;

// Requests for days of EARNED leave types, and the credits they become.
// See ILeaveCreditService. Approvals follow the person's LEAVE chain, step by
// step, exactly as leave applications do (same router, same approvers).
public class LeaveCreditService : ILeaveCreditService
{
    private const ApprovalModule Module = ApprovalModule.LEAVE;
    private const double Tolerance = 1e-9;

    private readonly ILeaveCreditRequestRepository _requests;
    private readonly ILeaveCreditRepository _credits;
    private readonly ILeaveTypeRepository _types;
    private readonly ILeaveApplicationRepository _apps;
    private readonly IApprovalRouter _router;
    private readonly ISupervisionService _supervision;
    private readonly IDirectoryService _directory;
    private readonly ITeamService _teams;
    private readonly ICurrentUser _currentUser;
    private readonly IRealtimeService _realtime;
    private readonly INotificationService _notifications;
    private readonly IOtRateService _dayTypes;
    // Optional so hand-built instances in tests need not supply them; the app
    // always does.
    private readonly IOvertimeService? _overtime;
    private readonly IEmployeeProfileService? _profiles;
    private readonly IOwnRecordRule? _ownRecord;
    private readonly IAuditService? _audit;
    private readonly TimeProvider _clock;

    public LeaveCreditService(
        ILeaveCreditRequestRepository requests,
        ILeaveCreditRepository credits,
        ILeaveTypeRepository types,
        ILeaveApplicationRepository apps,
        IApprovalRouter router,
        ISupervisionService supervision,
        IDirectoryService directory,
        ITeamService teams,
        ICurrentUser currentUser,
        IRealtimeService realtime,
        INotificationService notifications,
        IOtRateService dayTypes,
        IOvertimeService? overtime = null,
        IEmployeeProfileService? profiles = null,
        IOwnRecordRule? ownRecord = null,
        IAuditService? audit = null,
        TimeProvider? clock = null)
    {
        _requests = requests;
        _credits = credits;
        _types = types;
        _apps = apps;
        _router = router;
        _supervision = supervision;
        _directory = directory;
        _teams = teams;
        _currentUser = currentUser;
        _realtime = realtime;
        _notifications = notifications;
        _dayTypes = dayTypes;
        _overtime = overtime;
        _profiles = profiles;
        _ownRecord = ownRecord;
        _audit = audit;
        _clock = clock ?? TimeProvider.System;
    }

    // The org's calendar date today (Malaysia, as attendance uses), so a date
    // worked "today" is never refused as being in the future.
    private DateTime Today => AttendanceTime.StartOfLocalDay(_clock.GetUtcNow().UtcDateTime);

    // ---- Reading ------------------------------------------------------------

    public async Task<IEnumerable<LeaveCreditRequestDto>> GetMineAsync(string userId) =>
        await ToDtosAsync(await _requests.GetByEmployeeAsync(userId));

    public async Task<IEnumerable<LeaveCreditRequestDto>> GetTeamAsync(string userId)
    {
        var pending = await _requests.GetPendingAsync();
        var approversByKey = await _router.CurrentApproversForManyAsync(
            Module, pending.Select(r => (r.EmployeeId, (string?)null, r.CurrentStep)).ToList());
        var mine = pending
            .Where(r => approversByKey.GetValueOrDefault((r.EmployeeId, null, r.CurrentStep), []).Contains(userId))
            .ToList();
        return await ToDtosAsync(mine);
    }

    public async Task<IEnumerable<LeaveCreditRequestDto>> GetAllForOrgAsync() =>
        await ToDtosAsync(await _requests.GetAllAsync());

    public async Task<LeaveCreditsResult> GetCreditsAsync(string employeeId)
    {
        if (await _directory.GetMembershipForUserAsync(employeeId) is null)
            return new LeaveCreditsResult(false, false, []);
        if (!await CanReadAsync(employeeId))
            return new LeaveCreditsResult(true, false, []);

        var rows = await _credits.GetByEmployeeAsync(employeeId);
        var apps = await _apps.GetByEmployeeAsync(employeeId);
        var typeNames = (await _types.GetAllAsync()).ToDictionary(t => t.Id, t => t.Name);
        var granters = await _supervision.GetNamesAsync(
            rows.Select(c => c.GrantedById).OfType<string>().Distinct().ToList());

        // What is left of each credit after APPROVED leave — pending leave
        // hasn't spent anything yet, as on the balance.
        var left = new Dictionary<string, double>();
        foreach (var typeId in rows.Select(c => c.LeaveTypeId).Distinct())
        {
            var allocation = LeaveCreditMath.Allocate(
                LiveCredits(rows, typeId),
                apps.Where(a => a.LeaveTypeId == typeId && a.Status == LeaveStatus.APPROVED)
                    .Select(a => new LeaveCreditMath.Use(a.Id, a.StartDate, a.TotalDays)));
            foreach (var (id, days) in allocation.Left) left[id] = days;
        }

        var today = Today;
        return new LeaveCreditsResult(true, true, [.. rows
            .OrderByDescending(c => c.EarnedOn)
            .Select(c =>
            {
                var remaining = c.RevokedAt is null ? left.GetValueOrDefault(c.Id, c.Days) : 0;
                return new LeaveCreditDto
                {
                    Id = c.Id,
                    EmployeeId = c.EmployeeId,
                    LeaveTypeId = c.LeaveTypeId,
                    LeaveTypeName = typeNames.GetValueOrDefault(c.LeaveTypeId) ?? "Leave",
                    Days = c.Days,
                    UsedDays = c.RevokedAt is null ? c.Days - remaining : 0,
                    LeftDays = remaining,
                    EarnedOn = Day(c.EarnedOn),
                    ExpiresAt = c.ExpiresAt is { } exp ? Day(exp) : null,
                    Expired = c.ExpiresAt is { } e && e.Date < today,
                    Source = c.Source,
                    RequestId = c.RequestId,
                    GrantedByName = c.GrantedById is null ? null : granters.GetValueOrDefault(c.GrantedById),
                    Note = c.Note,
                    RevokedAt = Iso(c.RevokedAt),
                };
            })]);
    }

    // ---- Asking for days ----------------------------------------------------

    public async Task<LeaveCreditRequestResult> RequestAsync(CreateLeaveCreditRequestDto dto, string employeeId)
    {
        var type = await _types.GetByIdAsync(dto.LeaveTypeId);
        if (type is null) return Refused("Leave type not found");
        if (type.IsArchived) return Refused("Leave type is archived");
        if (type.DaysSource != LeaveDaysSource.EARNED)
            return Refused($"{type.Name} has yearly days. Apply for the leave itself instead.");
        if (type.GrantAdminOnly)
            return Refused($"Only an admin can add {type.Name} days.");
        if (!LeaveEligibility.Allows(type, await GenderOfAsync(employeeId)))
            return Refused(LeaveEligibility.Refusal(type));

        var attachmentUrl = Clean(dto.AttachmentUrl) ?? XeroAttachmentUrl(Clean(dto.XeroFileId));
        if (type.GrantNeedsAttachment && attachmentUrl is null)
            return Refused($"Attach a supporting document to ask for {type.Name} days.");

        var days = type.GrantDays ?? dto.Days ?? 0;
        if (days <= 0) return Refused("Enter how many days you're asking for.");
        if (!IsHalfDays(days)) return Refused("Days must be in half days (0.5, 1, 1.5 …).");

        DateTime? workedDate = null;
        if (type.GrantRule == LeaveGrantRule.WORKED_OFF_DAY)
        {
            if (dto.WorkedDate is null) return Refused("Enter the date you worked.");
            workedDate = dto.WorkedDate.Value.Date;
            if (WorkedDayProblem(days) is { } tooMany) return Refused(tooMany);
            if (LapsedProblem(type, workedDate.Value) is { } lapsed) return Refused(lapsed);
            if (await WorkedDateProblemAsync(employeeId, workedDate.Value) is { } problem)
                return Refused(problem);
        }

        var earnedOn = workedDate ?? Today;
        if (await LimitProblemAsync(type, employeeId, earnedOn) is { } limit) return Refused(limit);

        var now = _clock.GetUtcNow().UtcDateTime;
        var request = new LeaveCreditRequest
        {
            EmployeeId = employeeId,
            LeaveTypeId = type.Id,
            WorkedDate = workedDate,
            Days = days,
            Reason = Clean(dto.Reason),
            AttachmentUrl = attachmentUrl,
            AttachmentName = attachmentUrl is null ? null : Clean(dto.AttachmentName),
            XeroFileId = Clean(dto.XeroFileId),
            Status = LeaveStatus.PENDING,
            CreatedAt = now,
            UpdatedAt = now,
        };

        // Nobody above them to ask → submitting is the decision, as for leave:
        // a request with no approver would sit in nobody's queue forever.
        if (await _router.StepCountAsync(Module, employeeId) == 0)
        {
            AppendTrail(request, 0, employeeId, "AUTO_APPROVED", "No approver above the applicant.");
            var credit = Approve(request, type, days, grantedById: null, now, Today);
            await _requests.AddAsync(request);
            await _credits.AddAsync(credit);
            await NotifyAsync(request, type, RealtimeAction.APPROVED, notifyApplicant: false);
            return new LeaveCreditRequestResult(true, (await ToDtosAsync([request])).Single(), null);
        }

        await _requests.AddAsync(request);
        await NotifyAsync(request, type, RealtimeAction.SUBMITTED, notifyApplicant: false);
        return new LeaveCreditRequestResult(true, (await ToDtosAsync([request])).Single(), null);
    }

    // ---- Deciding -----------------------------------------------------------

    public async Task<LeaveCreditTransitionResult> ApproveAsync(string id, string approverId, double? grantedDays)
    {
        var (request, error) = await AuthorizeAsync(id, approverId);
        if (error is not null) return error;
        var type = await _types.GetByIdAsync(request!.LeaveTypeId);
        if (type is null) return new LeaveCreditTransitionResult(true, false, null, "Leave type not found");

        var now = _clock.GetUtcNow().UtcDateTime;
        var isFinal = request.CurrentStep + 1 >= await _router.StepCountAsync(Module, request.EmployeeId);
        if (!isFinal)
        {
            AppendTrail(request, request.CurrentStep, approverId, "APPROVED", null);
            request.CurrentStep += 1;
            request.UpdatedAt = now;
            await _requests.UpdateAsync(request);
            await NotifyAsync(request, type, RealtimeAction.APPROVED, notifyApplicant: false);
            return new LeaveCreditTransitionResult(true, true, (await ToDtosAsync([request])).Single());
        }

        if (request.WorkedDate is { } worked && LapsedProblem(type, worked) is { } lapsed)
            return new LeaveCreditTransitionResult(true, false, null, $"{lapsed} Reject it instead.");

        var days = grantedDays ?? request.Days;
        if (days <= 0 || days > request.Days + Tolerance)
            return new LeaveCreditTransitionResult(true, false, null,
                $"Grant between 0.5 and {request.Days:0.#} day(s) — no more than was asked for.");
        if (!IsHalfDays(days))
            return new LeaveCreditTransitionResult(true, false, null, "Days must be in half days (0.5, 1, 1.5 …).");

        AppendTrail(request, request.CurrentStep, approverId, "APPROVED",
            Math.Abs(days - request.Days) > Tolerance ? $"Granted {days:0.#} of {request.Days:0.#} day(s)." : null);
        var credit = Approve(request, type, days, approverId, now, Today);
        try
        {
            await _requests.ApproveWithCreditAsync(request, credit);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            // The unique RequestId index: someone else approved it a moment ago.
            return new LeaveCreditTransitionResult(true, false, null, "This request has already been decided.");
        }

        await NotifyAsync(request, type, RealtimeAction.APPROVED, notifyApplicant: true);
        return new LeaveCreditTransitionResult(true, true, (await ToDtosAsync([request])).Single());
    }

    public async Task<LeaveCreditTransitionResult> RejectAsync(string id, string approverId, string? reviewNotes)
    {
        var (request, error) = await AuthorizeAsync(id, approverId);
        if (error is not null) return error;
        var notes = Clean(reviewNotes);
        var now = _clock.GetUtcNow().UtcDateTime;

        AppendTrail(request!, request!.CurrentStep, approverId, "REJECTED", notes);
        request.Status = LeaveStatus.REJECTED;
        request.ReviewNotes = notes;
        request.DecidedAt = now;
        request.UpdatedAt = now;
        await _requests.UpdateAsync(request);

        var type = await _types.GetByIdAsync(request.LeaveTypeId);
        await NotifyAsync(request, type, RealtimeAction.REJECTED, notifyApplicant: true, notifyApprovers: true);
        return new LeaveCreditTransitionResult(true, true, (await ToDtosAsync([request])).Single());
    }

    public async Task<LeaveCreditTransitionResult> CancelAsync(string id, string userId)
    {
        var request = await _requests.GetByIdAsync(id);
        if (request is null) return new LeaveCreditTransitionResult(false, false, null, "Request not found");
        if (request.EmployeeId != userId)
            return new LeaveCreditTransitionResult(true, false, null, "Only the person who asked can withdraw it");
        if (request.Status != LeaveStatus.PENDING)
            return new LeaveCreditTransitionResult(true, false, null, "Only a pending request can be withdrawn");

        var now = _clock.GetUtcNow().UtcDateTime;
        AppendTrail(request, request.CurrentStep, userId, "CANCELLED", null);
        request.Status = LeaveStatus.CANCELLED;
        request.DecidedAt = now;
        request.UpdatedAt = now;
        await _requests.UpdateAsync(request);

        var type = await _types.GetByIdAsync(request.LeaveTypeId);
        await NotifyAsync(request, type, RealtimeAction.CANCELLED, notifyApplicant: false, notifyApprovers: true);
        return new LeaveCreditTransitionResult(true, true, (await ToDtosAsync([request])).Single());
    }

    // ---- Admin: add or take back days ---------------------------------------

    // Bypasses the request rules (limits, the worked-day check) on purpose:
    // this is HR correcting or recording something, not staff asking.
    public async Task<LeaveCreditGrantResult> GrantAsync(string employeeId, GrantLeaveCreditDto dto, string adminId)
    {
        var membership = await _directory.GetMembershipForUserAsync(employeeId);
        if (membership is null) return new LeaveCreditGrantResult(false, false, null);
        if (_ownRecord is not null && await _ownRecord.IsCallersOwnAsync(employeeId))
            return new LeaveCreditGrantResult(true, false, null, OwnRecordRule.Refusal);

        var type = await _types.GetByIdAsync(dto.LeaveTypeId);
        if (type is null) return new LeaveCreditGrantResult(true, false, null, "Leave type not found");
        if (type.IsArchived) return new LeaveCreditGrantResult(true, false, null, "Leave type is archived");
        if (type.DaysSource != LeaveDaysSource.EARNED)
            return new LeaveCreditGrantResult(true, false, null,
                $"{type.Name} has yearly days. Change their entitlement instead.");
        if (!IsHalfDays(dto.Days) || dto.Days <= 0)
            return new LeaveCreditGrantResult(true, false, null, "Days must be in half days (0.5, 1, 1.5 …).");

        var now = _clock.GetUtcNow().UtcDateTime;
        var earnedOn = (dto.EarnedOn ?? Today).Date;
        if (earnedOn > Today)
            return new LeaveCreditGrantResult(true, false, null, "The earned-on date can't be in the future.");
        if (ExpiryOf(type, earnedOn) is { } expires && expires < Today)
            return new LeaveCreditGrantResult(true, false, null,
                $"Days earned on {earnedOn:d MMM yyyy} would already have lapsed on {expires:d MMM yyyy}.");
        var credit = new LeaveCredit
        {
            EmployeeId = employeeId,
            LeaveTypeId = type.Id,
            Days = dto.Days,
            EarnedOn = earnedOn,
            ExpiresAt = ExpiryOf(type, earnedOn),
            Source = LeaveCreditSource.ADMIN,
            GrantedById = adminId,
            Note = Clean(dto.Note),
            CreatedAt = now,
            UpdatedAt = now,
        };
        await _credits.AddAsync(credit);

        await AuditAsync(credit, AuditActions.LeaveCreditGrant,
            $"Added {credit.Days:0.#} day(s) of {type.Name} for {await PersonAsync(employeeId)}",
            new { credit.Days, earnedOn = Day(earnedOn), note = credit.Note });
        await _notifications.NotifyAsync(
            credit.OrganizationId, employeeId, NotificationType.LEAVE_REVIEWED,
            $"{type.Name} days added",
            $"{credit.Days:0.#} day(s) of {type.Name} were added to your balance"
            + (credit.ExpiresAt is { } exp ? $", to use by {exp:d MMM yyyy}." : "."),
            "/leave");
        await _realtime.PublishAsync(credit.OrganizationId, [employeeId],
            RealtimeEventDto.For(RealtimeScope.LEAVE, RealtimeAction.UPDATED, credit.Id));

        return new LeaveCreditGrantResult(true, true, await CreditDtoAsync(credit));
    }

    // Only while no leave needs it: taking back days already booked as leave
    // would leave that leave paid from nothing. Pending leave counts too —
    // it was accepted against these days.
    public async Task<LeaveCreditGrantResult> RevokeAsync(string creditId, string adminId, string? reason)
    {
        var credit = await _credits.GetByIdAsync(creditId);
        if (credit is null) return new LeaveCreditGrantResult(false, false, null);
        if (credit.RevokedAt is not null)
            return new LeaveCreditGrantResult(true, false, null, "These days were already taken back.");
        if (_ownRecord is not null && await _ownRecord.IsCallersOwnAsync(credit.EmployeeId))
            return new LeaveCreditGrantResult(true, false, null, OwnRecordRule.Refusal);

        var rows = await _credits.GetByEmployeeAsync(credit.EmployeeId);
        var uses = (await _apps.GetByEmployeeAsync(credit.EmployeeId))
            .Where(a => a.LeaveTypeId == credit.LeaveTypeId
                        && a.Status is LeaveStatus.APPROVED or LeaveStatus.PENDING)
            .Select(a => new LeaveCreditMath.Use(a.Id, a.StartDate, a.TotalDays))
            .ToList();
        var with = LeaveCreditMath.Allocate(LiveCredits(rows, credit.LeaveTypeId), uses).Uncovered;
        var without = LeaveCreditMath.Allocate(
            LiveCredits(rows.Where(c => c.Id != credit.Id), credit.LeaveTypeId), uses).Uncovered;
        if (without - with > Tolerance)
            return new LeaveCreditGrantResult(true, false, null,
                $"{without - with:0.#} day(s) of this are booked as leave. Cancel or change that leave first.");

        var now = _clock.GetUtcNow().UtcDateTime;
        credit.RevokedAt = now;
        credit.RevokedById = adminId;
        var why = Clean(reason);
        if (why is not null) credit.Note = credit.Note is null ? $"Taken back: {why}" : $"{credit.Note} · Taken back: {why}";
        credit.UpdatedAt = now;
        await _credits.UpdateAsync(credit);

        var typeName = (await _types.GetByIdAsync(credit.LeaveTypeId))?.Name ?? "leave";
        await AuditAsync(credit, AuditActions.LeaveCreditRevoke,
            $"Took back {credit.Days:0.#} day(s) of {typeName} from {await PersonAsync(credit.EmployeeId)}",
            new { credit.Days, reason = why });
        await _realtime.PublishAsync(credit.OrganizationId, [credit.EmployeeId],
            RealtimeEventDto.For(RealtimeScope.LEAVE, RealtimeAction.UPDATED, credit.Id));

        return new LeaveCreditGrantResult(true, true, await CreditDtoAsync(credit));
    }

    // ---- Rules --------------------------------------------------------------

    private static string? WorkedDayProblem(double days) =>
        days > 1 + Tolerance ? "One day worked earns at most 1 day." : null;

    // Replacement leave: the date was a rest day or public holiday for them,
    // it is past (or today), and it isn't already claimed — as replacement
    // leave, or as overtime (one rest day can't be both paid and credited).
    private async Task<string?> WorkedDateProblemAsync(string employeeId, DateTime workedDate)
    {
        if (workedDate > Today) return "The date you worked can't be in the future.";

        if (await DayTypeAsync(employeeId, workedDate) == OtDayType.NORMAL_DAY)
            return $"{workedDate:ddd d MMM yyyy} is a normal working day for you. "
                   + "Replacement leave is for work on a rest day or public holiday.";

        if (await _requests.AnyLiveForWorkedDateAsync(employeeId, workedDate))
            return $"You've already asked for replacement leave for {workedDate:d MMM yyyy}.";

        if (_overtime is not null
            && (await _overtime.GetByEmployeeAsync(employeeId)).Any(o =>
                o.WorkDate.Date == workedDate
                && o.Status is OvertimeStatus.PENDING or OvertimeStatus.APPROVED))
            return $"You've claimed overtime for {workedDate:d MMM yyyy}. "
                   + "A day worked is paid as overtime or earns replacement leave, not both.";

        return null;
    }

    // A day earns replacement leave once its credit would still be usable.
    private string? LapsedProblem(LeaveType type, DateTime workedDate) =>
        ExpiryOf(type, workedDate) is { } expires && expires < Today
            ? $"Replacement leave for {workedDate:d MMM yyyy} would already have lapsed on "
              + $"{expires:d MMM yyyy} (it must be used within {type.GrantExpiryDays} days)."
            : null;

    // The company's calendar first, then each project they're on: a holiday
    // set for one site (a state holiday) counts for the people on it, as it
    // does when their overtime for that day is priced.
    private async Task<OtDayType> DayTypeAsync(string employeeId, DateTime date)
    {
        var dayType = await _dayTypes.ResolveDayTypeAsync(employeeId, date, projectId: null);
        if (dayType != OtDayType.NORMAL_DAY) return dayType;
        foreach (var projectId in await _teams.GetProjectIdsForMemberAsync(employeeId))
        {
            var forProject = await _dayTypes.ResolveDayTypeAsync(employeeId, date, projectId);
            if (forProject != OtDayType.NORMAL_DAY) return forProject;
        }
        return dayType;
    }

    // GrantLimit, counted over unrevoked credits plus requests still pending
    // (an approved request is already a credit).
    private async Task<string?> LimitProblemAsync(LeaveType type, string employeeId, DateTime earnedOn)
    {
        if (type.GrantLimit == LeaveGrantLimit.NONE) return null;

        var credits = (await _credits.GetByEmployeeAsync(employeeId))
            .Where(c => c.LeaveTypeId == type.Id && c.RevokedAt is null)
            .Select(c => c.EarnedOn)
            .ToList();
        var pending = (await _requests.GetByEmployeeAsync(employeeId))
            .Where(r => r.LeaveTypeId == type.Id && r.Status == LeaveStatus.PENDING)
            .Select(r => r.WorkedDate ?? r.CreatedAt)
            .ToList();
        var all = credits.Concat(pending).ToList();

        if (type.GrantLimit == LeaveGrantLimit.ONCE)
            return all.Count > 0 ? $"{type.Name} can only be granted once." : null;

        var max = type.MaxGrantsPerYear ?? int.MaxValue;
        return all.Count(d => d.Year == earnedOn.Year) >= max
            ? $"{type.Name} can be granted at most {max} time(s) a year, and you've reached that for {earnedOn.Year}."
            : null;
    }

    // Marks the request approved and builds the credit it earns.
    private static LeaveCredit Approve(
        LeaveCreditRequest request, LeaveType type, double days, string? grantedById, DateTime now,
        DateTime today)
    {
        request.Status = LeaveStatus.APPROVED;
        request.GrantedDays = days;
        request.DecidedAt = now;
        request.UpdatedAt = now;

        // The date worked, else the org's calendar date today — not the UTC
        // date, which is yesterday in Malaysia until 08:00.
        var earnedOn = (request.WorkedDate ?? today).Date;
        return new LeaveCredit
        {
            OrganizationId = request.OrganizationId,
            EmployeeId = request.EmployeeId,
            LeaveTypeId = request.LeaveTypeId,
            Days = days,
            EarnedOn = earnedOn,
            ExpiresAt = ExpiryOf(type, earnedOn),
            Source = LeaveCreditSource.REQUEST,
            RequestId = request.Id,
            GrantedById = grantedById,
            Note = request.Reason,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static DateTime? ExpiryOf(LeaveType type, DateTime earnedOn) =>
        type.GrantExpiryDays is { } d ? earnedOn.Date.AddDays(d) : null;

    private static bool IsHalfDays(double days) => Math.Abs(days * 2 - Math.Round(days * 2)) < Tolerance;

    private static List<LeaveCreditMath.Credit> LiveCredits(IEnumerable<LeaveCredit> rows, string leaveTypeId) =>
        [.. rows
            .Where(c => c.LeaveTypeId == leaveTypeId && c.RevokedAt is null)
            .Select(c => new LeaveCreditMath.Credit(c.Id, c.Days, c.EarnedOn, c.ExpiresAt))];

    private async Task<(LeaveCreditRequest? Request, LeaveCreditTransitionResult? Error)> AuthorizeAsync(
        string id, string approverId)
    {
        var request = await _requests.GetByIdAsync(id);
        if (request is null)
            return (null, new LeaveCreditTransitionResult(false, false, null, "Request not found"));
        if (request.Status != LeaveStatus.PENDING)
            return (null, new LeaveCreditTransitionResult(true, false, null, "This request has already been decided."));

        var approvers = await _router.CurrentApproversAsync(Module, request.EmployeeId, request.CurrentStep);
        if (!approvers.Contains(approverId))
            return (null, new LeaveCreditTransitionResult(true, false, null, LeaveCreditTransitionResult.NotYourStep));
        return (request, null);
    }

    // Themselves, admins, or someone whose team they're on — the same rule
    // as reading their leave balances.
    private async Task<bool> CanReadAsync(string employeeId)
    {
        var callerId = _currentUser.UserId;
        if (callerId is null) return false;
        if (callerId == employeeId) return true;
        if (_supervision.IsOrgApprover(_currentUser.Role)) return true;
        return (await _teams.GetReportEmployeeIdsAsync(callerId)).Contains(employeeId);
    }

    private async Task<Employees.Entities.Gender?> GenderOfAsync(string employeeId) =>
        _profiles is null ? null : await _profiles.GetGenderAsync(employeeId);

    // ---- Telling people -----------------------------------------------------

    private async Task NotifyAsync(
        LeaveCreditRequest request, LeaveType? type, RealtimeAction action,
        bool notifyApplicant, bool notifyApprovers = false)
    {
        var typeName = type?.Name ?? "leave";
        var targets = new List<string?>();
        if (notifyApplicant) targets.Add(request.EmployeeId);
        var approvers = notifyApprovers || request.Status == LeaveStatus.PENDING
            ? await _router.CurrentApproversAsync(Module, request.EmployeeId, request.CurrentStep)
            : [];
        targets.AddRange(approvers);
        await _realtime.PublishAsync(request.OrganizationId, targets,
            RealtimeEventDto.For(RealtimeScope.LEAVE, action, request.Id));

        // A bell notification for the "someone needs to act / know" moments:
        // a request reaching a reviewer, and the final decision.
        if (request.Status == LeaveStatus.PENDING && action is RealtimeAction.SUBMITTED or RealtimeAction.APPROVED)
        {
            var who = await PersonAsync(request.EmployeeId);
            foreach (var reviewerId in approvers)
            {
                if (string.IsNullOrEmpty(reviewerId)) continue;
                await _notifications.NotifyAsync(
                    request.OrganizationId, reviewerId, NotificationType.LEAVE_SUBMITTED,
                    $"{typeName} days to review",
                    $"{who} asks for {request.Days:0.#} day(s) of {typeName}"
                    + (request.WorkedDate is { } w ? $" for working on {w:ddd d MMM}." : "."),
                    "/leave");
            }
        }
        else if (notifyApplicant && request.Status is LeaveStatus.APPROVED or LeaveStatus.REJECTED)
        {
            var approved = request.Status == LeaveStatus.APPROVED;
            await _notifications.NotifyAsync(
                request.OrganizationId, request.EmployeeId, NotificationType.LEAVE_REVIEWED,
                approved ? $"{typeName} days approved" : $"{typeName} days rejected",
                approved
                    ? $"{request.GrantedDays ?? request.Days:0.#} day(s) of {typeName} were added to your balance."
                    : $"Your request for {typeName} days was rejected."
                      + (string.IsNullOrEmpty(request.ReviewNotes) ? "" : $" Reason: {request.ReviewNotes}"),
                "/leave");
        }
    }

    private Task AuditAsync(LeaveCredit credit, string action, string summary, object? metadata) =>
        _audit is null
            ? Task.CompletedTask
            : _audit.WriteAsync(new AuditEvent(action, summary,
                TargetType: "LeaveCredit", TargetId: credit.Id, Metadata: metadata,
                OrganizationId: credit.OrganizationId));

    private async Task<string> PersonAsync(string userId)
    {
        var name = (await _supervision.GetNamesAsync([userId])).GetValueOrDefault(userId);
        if (!string.IsNullOrWhiteSpace(name)) return name;
        return (await _supervision.GetEmailsAsync([userId])).GetValueOrDefault(userId) ?? "An employee";
    }

    // ---- Shapes -------------------------------------------------------------

    private static readonly JsonSerializerOptions TrailJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static void AppendTrail(LeaveCreditRequest request, int step, string actorId, string decision, string? notes)
    {
        List<LeaveApprovalEntryDto> trail;
        try
        {
            trail = string.IsNullOrWhiteSpace(request.Approvals)
                ? []
                : JsonSerializer.Deserialize<List<LeaveApprovalEntryDto>>(request.Approvals, TrailJson) ?? [];
        }
        catch (JsonException) { trail = []; }
        trail.Add(new LeaveApprovalEntryDto
        {
            Step = step, ApproverId = actorId, Decision = decision, DecidedAt = DateTime.UtcNow, Notes = notes,
        });
        request.Approvals = JsonSerializer.Serialize(trail, TrailJson);
    }

    private async Task<List<LeaveCreditRequestDto>> ToDtosAsync(IReadOnlyCollection<LeaveCreditRequest> rows)
    {
        if (rows.Count == 0) return [];
        var people = rows.Select(r => r.EmployeeId).Distinct().ToList();
        var names = await _supervision.GetNamesAsync(people);
        var emails = await _supervision.GetEmailsAsync(people);
        var typeNames = (await _types.GetAllAsync()).ToDictionary(t => t.Id, t => t.Name);
        return [.. rows.Select(r => new LeaveCreditRequestDto
        {
            Id = r.Id,
            EmployeeId = r.EmployeeId,
            EmployeeName = names.GetValueOrDefault(r.EmployeeId),
            EmployeeEmail = emails.GetValueOrDefault(r.EmployeeId),
            LeaveTypeId = r.LeaveTypeId,
            LeaveTypeName = typeNames.GetValueOrDefault(r.LeaveTypeId) ?? "Leave",
            WorkedDate = r.WorkedDate is { } w ? Day(w) : null,
            Days = r.Days,
            GrantedDays = r.GrantedDays,
            Reason = r.Reason,
            AttachmentName = r.AttachmentName,
            AttachmentUrl = XeroAttachmentUrl(r.XeroFileId) ?? r.AttachmentUrl,
            Status = r.Status,
            CurrentStep = r.CurrentStep,
            ReviewNotes = r.ReviewNotes,
            DecidedAt = Iso(r.DecidedAt),
            CreatedAt = Iso(r.CreatedAt) ?? string.Empty,
        })];
    }

    private async Task<LeaveCreditDto> CreditDtoAsync(LeaveCredit credit) =>
        (await GetCreditsAsync(credit.EmployeeId)).Credits.First(c => c.Id == credit.Id);

    private static string Day(DateTime d) => d.ToString("yyyy-MM-dd");

    private static string? Iso(DateTime? d) =>
        d is null ? null : DateTime.SpecifyKind(d.Value, DateTimeKind.Utc).ToString("o");

    // The leave attachment proxy (GET /leave/files/{id}/content) serves
    // Xero-hosted files for these requests too — see LeaveService.GetAttachmentAsync.
    private static string? XeroAttachmentUrl(string? xeroFileId) =>
        string.IsNullOrWhiteSpace(xeroFileId) ? null : $"/leave/files/{xeroFileId}/content";

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static LeaveCreditRequestResult Refused(string error) => new(false, null, error);
}

// See ILeaveCreditLookup.
public class LeaveCreditLookup : ILeaveCreditLookup
{
    private readonly ILeaveCreditRequestRepository _requests;

    public LeaveCreditLookup(ILeaveCreditRequestRepository requests) => _requests = requests;

    public Task<bool> IsWorkedDateClaimedAsync(string employeeId, DateTime workedDate) =>
        _requests.AnyLiveForWorkedDateAsync(employeeId, workedDate);
}
