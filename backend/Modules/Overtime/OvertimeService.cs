using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Notifications;
using AltomateHR.Api.Modules.Notifications.Entities;
using AltomateHR.Api.Modules.Overtime.Dtos;
using AltomateHR.Api.Modules.Overtime.Entities;
using AltomateHR.Api.Modules.Teams;

namespace AltomateHR.Api.Modules.Overtime;

public class OvertimeService : IOvertimeService
{
    private const ApprovalModule Module = ApprovalModule.OT;
    private const string PhotoRoutePrefix = "/overtime/photos/";

    // Same cap as the claims and attendance bulk endpoints.
    private const int MaxBulkIds = 200;

    private readonly IOvertimeRepository _requests;
    private readonly IOvertimePhotoStorage _photos;
    private readonly ISupervisionService _supervision;
    private readonly IApprovalRouter _router;
    private readonly INotificationService _notifications;
    private readonly ITeamService _teams;
    private readonly Xero.IXeroFileReader _xero;
    // Optional so hand-built instances in tests need not supply it; the app
    // always does.
    private readonly Payroll.IPayrollDraftStaleness? _drafts;

    private readonly IOvertimeTypeService? _types;

    // Optional so hand-built instances in tests need not supply it; the app
    // always does. Without it a rest day claimed as replacement leave could
    // also be claimed as overtime — paid twice.
    private readonly Leave.ILeaveCreditLookup? _replacementDays;

    public OvertimeService(
        IOvertimeRepository requests,
        IOvertimePhotoStorage photos,
        ISupervisionService supervision,
        IApprovalRouter router,
        INotificationService notifications,
        ITeamService teams,
        Xero.IXeroFileReader xero,
        Payroll.IPayrollDraftStaleness? drafts = null,
        IOvertimeTypeService? types = null,
        Leave.ILeaveCreditLookup? replacementDays = null)
    {
        _replacementDays = replacementDays;
        _types = types;
        _drafts = drafts;
        _requests = requests;
        _photos = photos;
        _supervision = supervision;
        _router = router;
        _notifications = notifications;
        _teams = teams;
        _xero = xero;
    }

    public async Task<IEnumerable<OvertimeRequestDto>> GetMineAsync(string userId) =>
        await WithTypeNamesAsync((await _requests.GetByEmployeeAsync(userId)).Select(ToDto));

    public async Task<IEnumerable<OvertimeRequestDto>> GetTeamAsync(string userId)
    {
        var all = await _requests.GetAllAsync();

        // Note this walks EVERY request, not just pending ones — the OT queue
        // shows decided rows too — so the loop cost scaled with the whole
        // history rather than the backlog.
        var approversByKey = await _router.CurrentApproversForManyAsync(
            Module,
            all.Select(r => (r.EmployeeId, r.ProjectId, r.CurrentStep)).ToList());

        var visible = all
            .Where(r => approversByKey
                .GetValueOrDefault((r.EmployeeId, r.ProjectId, r.CurrentStep), [])
                .Contains(userId))
            .ToList();

        var people = visible.Select(r => r.EmployeeId).Distinct().ToList();
        var emails = await _supervision.GetEmailsAsync(people);
        var names = await _supervision.GetNamesAsync(people);
        return await WithTypeNamesAsync(visible.Select(request =>
        {
            var dto = ToDto(request);
            dto.EmployeeEmail = emails.GetValueOrDefault(request.EmployeeId);
            dto.EmployeeName = names.GetValueOrDefault(request.EmployeeId);
            return dto;
        }));
    }

    public async Task<IEnumerable<OvertimeRequestDto>> GetAllForAdminAsync()
    {
        var all = (await _requests.GetAllAsync())
            .OrderByDescending(r => r.WorkDate)
            .ToList();

        // Reviewers resolved in the same lookup as employees — the admin table
        // names both, and two round trips for one directory would be silly.
        var people = all.Select(r => r.EmployeeId)
            .Concat(all.Select(r => r.ReviewerId).Where(id => id is not null)!)
            .Distinct()
            .ToList();
        var emails = await _supervision.GetEmailsAsync(people!);
        var names = await _supervision.GetNamesAsync(people!);

        return await WithTypeNamesAsync(all.Select(request =>
        {
            var dto = ToDto(request);
            dto.EmployeeEmail = emails.GetValueOrDefault(request.EmployeeId);
            dto.EmployeeName = names.GetValueOrDefault(request.EmployeeId);
            dto.ReviewerEmail = request.ReviewerId is null
                ? null
                : emails.GetValueOrDefault(request.ReviewerId);
            dto.ReviewerName = request.ReviewerId is null
                ? null
                : names.GetValueOrDefault(request.ReviewerId);
            return dto;
        }));
    }

    // The picked overtime type's name, for the requests that have one.
    private async Task<IEnumerable<OvertimeRequestDto>> WithTypeNamesAsync(IEnumerable<OvertimeRequestDto> dtos)
    {
        var list = dtos.ToList();
        if (_types is null || list.All(d => d.OvertimeTypeId is null)) return list;
        var names = (await _types.GetAllAsync(includeArchived: true)).ToDictionary(t => t.Id, t => t.Name);
        foreach (var dto in list)
            if (dto.OvertimeTypeId is { } id) dto.OvertimeTypeName = names.GetValueOrDefault(id);
        return list;
    }

    public async Task<OvertimeRequestDto?> GetVisibleByIdAsync(string id, string userId, bool isAdmin)
    {
        var request = await _requests.GetByIdAsync(id);
        if (request is null) return null;
        return isAdmin || request.EmployeeId == userId ? (await WithTypeNamesAsync([ToDto(request)])).Single() : null;
    }

    public async Task<OvertimeSubmitResult> SubmitAsync(CreateOvertimeRequestDto dto, string employeeId)
    {
        var reason = Clean(dto.Reason);
        if (reason is null)
            return new OvertimeSubmitResult(false, null, "Enter the overtime reason.");

        var (before, beforeError) = NormalizeAttachments(
            dto.BeforeAttachments, dto.BeforePhotoUrl, existing: [], "before-work");
        if (beforeError is not null)
            return new OvertimeSubmitResult(false, null, beforeError);
        if (before.Count == 0)
            return new OvertimeSubmitResult(false, null,
                "Attach at least one before-work photo or file before submitting overtime.");

        if (dto.WorkDate is null || dto.StartAt is null || dto.EndAt is null)
            return new OvertimeSubmitResult(false, null, "Enter the overtime date, start time, and end time.");

        var startAt = dto.StartAt.Value;
        var endAt = dto.EndAt.Value;
        if (endAt <= startAt)
            return new OvertimeSubmitResult(false, null, "The overtime end time must be after the start time.");

        var requestedMinutes = (int)Math.Round((endAt - startAt).TotalMinutes);
        if (requestedMinutes <= 0)
            return new OvertimeSubmitResult(false, null, "Overtime duration must be greater than zero.");

        // A rest day or public holiday already claimed as replacement leave
        // earns time off instead of pay — the two can't both be claimed.
        if (_replacementDays is not null
            && await _replacementDays.IsWorkedDateClaimedAsync(employeeId, dto.WorkDate.Value.Date))
            return new OvertimeSubmitResult(false, null,
                $"You've asked for replacement leave for {dto.WorkDate.Value:d MMM yyyy}. "
                + "A day worked earns replacement leave or is paid as overtime, not both.");

        // The project decides which team approves this request — the router
        // looks the chain up by (employee, project) — and which site the hours
        // are costed to. Picking one the employee isn't on falls back to a team
        // they ARE on: plausible approvers, wrong costing. Claims and
        // attendance already refuse this; overtime was the last one that didn't.
        //
        // Required for anyone who HAS a project, and only for them: an employee
        // on no team has nothing to pick, and demanding one would lock them out
        // of claiming overtime entirely.
        var projectId = Clean(dto.ProjectId);
        var mine = await _teams.GetProjectIdsForMemberAsync(employeeId);
        if (projectId is null)
        {
            if (mine.Count > 0)
                return new OvertimeSubmitResult(false, null, "Pick the project this overtime is for.");
        }
        else if (!mine.Contains(projectId))
        {
            return new OvertimeSubmitResult(false, null,
                "You're not assigned to that project. Pick one of your own, or ask an admin to add you to its team.");
        }

        // A type is optional, but must be one this employee's policy offers.
        var typeId = Clean(dto.OvertimeTypeId);
        if (typeId is not null && _types is not null
            && (await _types.PickableForEmployeeAsync(employeeId)).All(t => t.Id != typeId))
        {
            return new OvertimeSubmitResult(false, null,
                "That overtime type isn't available to you. Pick another, or leave it on automatic.");
        }

        var now = DateTime.UtcNow;
        var request = new OvertimeRequest
        {
            EmployeeId = employeeId,
            ProjectId = projectId,
            OvertimeTypeId = typeId,
            WorkDate = dto.WorkDate.Value.Date,
            StartAt = startAt,
            EndAt = endAt,
            RequestedMinutes = requestedMinutes,
            Reason = reason,
            // Sets BeforePhotoUrl too — the first file, for single-photo readers.
            BeforeAttachments = before,
            AfterAttachments = [],
            Status = OvertimeStatus.PENDING,
            CurrentStep = 0,
            SubmittedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        await _requests.AddAsync(request);
        await NotifyReviewersAsync(request);
        return new OvertimeSubmitResult(true, (await WithTypeNamesAsync([ToDto(request)])).Single(), null);
    }

    // Removes EVERY after-work file from a request (DELETE /after-photo, kept
    // for older clients). Same guards as attaching: owner-only, and only while
    // PENDING — once a supervisor has decided, the files were part of what they
    // reviewed, so they stay. Before-work files are deliberately NOT removable:
    // at least one is required, and they are what the request was filed on.
    public async Task<OvertimeTransitionResult> DeleteAfterPhotoAsync(string id, string userId)
    {
        var (request, refusal) = await EditableByOwnerAsync(id, userId);
        if (refusal is not null) return refusal;

        var removed = request!.AfterAttachments;
        if (removed.Count == 0)
            return new OvertimeTransitionResult(true, false, ToDto(request),
                "There's no after-work file to remove.");

        // Clear the reference first: if the file delete fails we'd rather have
        // an orphaned file on disk than a request pointing at a missing one.
        request.AfterAttachments = [];
        request.UpdatedAt = DateTime.UtcNow;
        await _requests.UpdateAsync(request);

        foreach (var file in removed) await DeleteStoredFileAsync(file.Url);
        return new OvertimeTransitionResult(true, true, ToDto(request));
    }

    // One after-work file, by its id. A before-work file is refused rather
    // than removed — see DeleteAfterPhotoAsync.
    public async Task<OvertimeTransitionResult> DeleteAttachmentAsync(string id, string attachmentId, string userId)
    {
        var (request, refusal) = await EditableByOwnerAsync(id, userId);
        if (refusal is not null) return refusal;

        if (request!.BeforeAttachments.Any(a => a.Id == attachmentId))
            return new OvertimeTransitionResult(true, false, ToDto(request),
                "Before-work files can't be removed once the request is submitted.");

        var after = request.AfterAttachments;
        var file = after.FirstOrDefault(a => a.Id == attachmentId);
        if (file is null)
            return new OvertimeTransitionResult(true, false, ToDto(request),
                "That file isn't on this request any more.");

        request.AfterAttachments = [.. after.Where(a => a.Id != attachmentId)];
        request.UpdatedAt = DateTime.UtcNow;
        await _requests.UpdateAsync(request);

        await DeleteStoredFileAsync(file.Url);
        return new OvertimeTransitionResult(true, true, ToDto(request));
    }

    private async Task<(OvertimeRequest? Request, OvertimeTransitionResult? Refusal)> EditableByOwnerAsync(
        string id, string userId)
    {
        var request = await _requests.GetByIdAsync(id);
        if (request is null || request.EmployeeId != userId)
            return (null, new OvertimeTransitionResult(false, false, null));

        if (request.Status != OvertimeStatus.PENDING)
            return (null, new OvertimeTransitionResult(true, false, ToDto(request),
                "Only pending overtime requests can be updated."));

        return (request, null);
    }

    // Best-effort, and local files only. A Xero-hosted file's "name" is its
    // Xero id, which the local store can't delete — asking it to was a silent
    // no-op dressed as a delete. Those stay in Xero Files, as claim receipts do.
    private async Task DeleteStoredFileAsync(string url)
    {
        if (url.StartsWith($"{PhotoRoutePrefix}{OvertimePhotoStorage.XeroSegment}/", StringComparison.Ordinal))
            return;
        try { await _photos.DeleteAsync(Path.GetFileName(url)); } catch { /* best-effort */ }
    }

    public async Task<OvertimeTransitionResult> AttachAfterPhotoAsync(
        string id,
        string userId,
        AttachOvertimeAfterPhotoDto dto)
    {
        var (request, refusal) = await EditableByOwnerAsync(id, userId);
        if (refusal is not null) return refusal;

        // ADDS to what is there — several files can arrive over several visits.
        var existing = request!.AfterAttachments;
        var (added, error) = NormalizeAttachments(dto.Attachments, dto.AfterPhotoUrl, existing, "after-work");
        if (error is not null)
            return new OvertimeTransitionResult(true, false, ToDto(request), error);
        if (added.Count == 0)
            return new OvertimeTransitionResult(true, false, ToDto(request),
                "Attach an after-work photo or file.");

        var now = DateTime.UtcNow;
        request.AfterAttachments = [.. existing, .. added];

        // Nobody above them to ask → this completes the request. Unlike the
        // other modules the decision can't happen at submit: ApproveAsync
        // refuses without an after-work photo, and there isn't one until now.
        // So the request waits here, not on an approver who doesn't exist.
        // See OrgRoles — admins are oversight, not a fallback approver.
        if (await _router.StepCountAsync(Module, request.EmployeeId, request.ProjectId) == 0)
        {
            request.Status = OvertimeStatus.APPROVED;
            request.DecidedAt = now;
        }

        request.UpdatedAt = now;
        await _requests.UpdateAsync(request);
        // The auto-approval above pays these hours like any other approval.
        await MarkPayrollIfApprovedAsync(request);
        return new OvertimeTransitionResult(true, true, ToDto(request));
    }

    // Approved overtime is paid through that month's payroll run, so a
    // generated draft for its month is now behind. A step that only advanced
    // the chain changes nothing yet.
    private async Task MarkPayrollIfApprovedAsync(OvertimeRequest request)
    {
        if (_drafts is null || request.Status != OvertimeStatus.APPROVED) return;
        await _drafts.MarkDraftsCoveringAsync(request.WorkDate, request.WorkDate, request.EmployeeId);
    }

    public async Task<OvertimeTransitionResult> ApproveAsync(string id, string approverId)
    {
        var (request, error) = await AuthorizeAsync(id, approverId);
        if (error is not null) return error;

        if (string.IsNullOrWhiteSpace(request!.AfterPhotoUrl))
            return new OvertimeTransitionResult(true, false, ToDto(request),
                "An after-work photo or file must be attached before approval.");

        var now = DateTime.UtcNow;
        var stepCount = await _router.StepCountAsync(Module, request.EmployeeId, request.ProjectId);
        var isFinal = request.CurrentStep + 1 >= stepCount;
        // Recorded whether or not this is the final step: "who last acted on
        // this" is the useful answer while a request is still climbing a chain.
        request.ReviewerId = approverId;
        if (isFinal)
        {
            request.Status = OvertimeStatus.APPROVED;
            request.DecidedAt = now;
        }
        else
        {
            request.CurrentStep += 1;
        }

        request.UpdatedAt = now;
        await _requests.UpdateAsync(request);
        await MarkPayrollIfApprovedAsync(request);
        await NotifyDecisionAsync(request, approved: true);
        return new OvertimeTransitionResult(true, true, ToDto(request));
    }

    // Approve many requests in one gesture. Every id is judged on its own: one
    // that isn't the caller's to decide, or that someone else already decided,
    // fails on its own line and never blocks the rest.
    //
    // There is deliberately no bulk REJECT counterpart. Rejection requires a
    // remark, and one remark stapled to a dozen unrelated requests tells each
    // employee nothing about why theirs was refused — so rejection stays one at
    // a time, where the reason can be about that request.
    //
    // A request with no after-work photo is refused WITH ITS REASON rather than
    // silently dropped. ApproveAsync gates on that photo, so these would fail
    // anyway; saying so is what tells the approver to chase the photo instead of
    // wondering why the row is still in their queue.
    public async Task<OvertimeBulkResult> BulkApproveAsync(IReadOnlyList<string> ids, string approverId)
    {
        if (ids.Count > MaxBulkIds)
        {
            return new OvertimeBulkResult(0, ids.Count, [
                new OvertimeBulkResultItem(string.Empty, false, $"Too many requests — pick fewer than {MaxBulkIds}."),
            ]);
        }

        var items = new List<OvertimeBulkResultItem>(ids.Count);

        // Same split as the claims bulk: step counts batched, AuthorizeAsync
        // left per-request because it is the permission check.
        var batch = (await _requests.GetAllAsync())
            .Where(r => ids.Contains(r.Id))
            .Select(r => (r.EmployeeId, r.ProjectId))
            .Distinct()
            .ToList();
        var stepCounts = await _router.StepCountForManyAsync(Module, batch);

        // Distinct: the same id twice would otherwise count as two successes
        // while only one request moved.
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            var (request, error) = await AuthorizeAsync(id, approverId);
            if (error is not null)
            {
                items.Add(new OvertimeBulkResultItem(id, false,
                    error.Error ?? "You can't approve this overtime request."));
                continue;
            }

            if (string.IsNullOrWhiteSpace(request!.AfterPhotoUrl))
            {
                items.Add(new OvertimeBulkResultItem(id, false,
                    "An after-work photo or file must be attached before approval."));
                continue;
            }

            var now = DateTime.UtcNow;
            var stepCount = stepCounts.GetValueOrDefault((request.EmployeeId, request.ProjectId));
            request.ReviewerId = approverId;
            if (request.CurrentStep + 1 >= stepCount)
            {
                request.Status = OvertimeStatus.APPROVED;
                request.DecidedAt = now;
            }
            else
            {
                request.CurrentStep += 1;
            }

            request.UpdatedAt = now;
            await _requests.UpdateAsync(request);
            await MarkPayrollIfApprovedAsync(request);
            items.Add(new OvertimeBulkResultItem(id, true));
        }

        return new OvertimeBulkResult(items.Count(i => i.Ok), items.Count(i => !i.Ok), items);
    }

    public async Task<OvertimeTransitionResult> RejectAsync(string id, string approverId, string? reviewNotes)
    {
        var (request, error) = await AuthorizeAsync(id, approverId);
        if (error is not null) return error;

        var cleanedReviewNotes = Clean(reviewNotes);
        if (cleanedReviewNotes is null)
            return new OvertimeTransitionResult(true, false, null,
                "Enter a rejection remark before rejecting this overtime request.");

        var now = DateTime.UtcNow;
        request!.Status = OvertimeStatus.REJECTED;
        request.ReviewNotes = cleanedReviewNotes;
        request.ReviewerId = approverId;
        request.DecidedAt = now;
        request.UpdatedAt = now;
        await _requests.UpdateAsync(request);
        await NotifyDecisionAsync(request, approved: false);
        return new OvertimeTransitionResult(true, true, ToDto(request));
    }

    public async Task<OvertimeTransitionResult> CancelAsync(string id, string userId)
    {
        var request = await _requests.GetByIdAsync(id);
        if (request is null || request.EmployeeId != userId)
            return new OvertimeTransitionResult(false, false, null);

        if (request.Status != OvertimeStatus.PENDING)
            return new OvertimeTransitionResult(true, false, ToDto(request),
                "Only pending overtime requests can be cancelled.");

        request.Status = OvertimeStatus.CANCELLED;
        request.UpdatedAt = DateTime.UtcNow;
        await _requests.UpdateAsync(request);
        return new OvertimeTransitionResult(true, true, ToDto(request));
    }

    public Task<OvertimePhotoUploadResult> StorePhotoAsync(OvertimePhotoUpload upload) =>
        _photos.StoreAsync(upload);

    public async Task<OvertimePhotoFileResult?> GetPhotoForUserAsync(
        string fileName,
        string userId,
        bool isAdmin)
    {
        var photoUrl = $"{PhotoRoutePrefix}{fileName}";
        var request = await _requests.GetByPhotoUrlAsync(photoUrl);
        if (request is null)
            return null;

        if (!isAdmin && request.EmployeeId != userId)
        {
            var approvers = await _router.CurrentApproversAsync(Module, request.EmployeeId, request.CurrentStep, request.ProjectId);
            if (!approvers.Contains(userId)) return null;
        }

        return await _photos.GetAsync(fileName);
    }

    // The same question for a photo held in Xero Files: same lookup by photo
    // url, same three-way rule — the owner, an admin, or whoever the request is
    // currently waiting on — then the bytes come from Xero rather than disk so
    // the OAuth token never reaches the browser.
    //
    // The approver matters here in a way it does not for a clock-in selfie: an
    // overtime request cannot be approved without its after-work photo, so
    // hiding it from the approver would make the request undecidable.
    public async Task<Xero.XeroFileContent?> GetXeroPhotoForUserAsync(
        string xeroFileId,
        string userId,
        bool isAdmin)
    {
        var request = await _requests.GetByPhotoUrlAsync(
            $"{PhotoRoutePrefix}{OvertimePhotoStorage.XeroSegment}/{xeroFileId}");
        if (request is null) return null;

        if (!isAdmin && request.EmployeeId != userId)
        {
            var approvers = await _router.CurrentApproversAsync(
                Module, request.EmployeeId, request.CurrentStep, request.ProjectId);
            if (!approvers.Contains(userId)) return null;
        }

        return await _xero.GetFileContentAsync(xeroFileId);
    }

    private async Task<(OvertimeRequest? Request, OvertimeTransitionResult? Error)> AuthorizeAsync(
        string id,
        string approverId)
    {
        var request = await _requests.GetByIdAsync(id);
        if (request is null)
            return (null, new OvertimeTransitionResult(false, false, null));

        var approvers = await _router.CurrentApproversAsync(Module, request.EmployeeId, request.CurrentStep, request.ProjectId);
        if (!approvers.Contains(approverId))
            return (null, new OvertimeTransitionResult(false, false, null));

        if (request.Status != OvertimeStatus.PENDING)
            return (request, new OvertimeTransitionResult(true, false, ToDto(request),
                "Only pending overtime requests can be approved or rejected."));

        return (request, null);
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
        var pending = (await _requests.GetAllAsync())
            .Where(r => r.Status == OvertimeStatus.PENDING)
            .ToList();

        var approversByKey = await _router.CurrentApproversForManyAsync(
            Module,
            pending.Select(r => (r.EmployeeId, r.ProjectId, r.CurrentStep)).ToList());

        foreach (var request in pending)
        {
            // Waiting on the employee's after-work photo, not on an approver.
            // Approval refuses without it, and reconciliation must not be a way
            // around that.
            if (string.IsNullOrWhiteSpace(request.AfterPhotoUrl)) continue;

            var approvers = approversByKey.GetValueOrDefault(
                (request.EmployeeId, request.ProjectId, request.CurrentStep), []);
            if (approvers.Count > 0) continue;

            stuck++;
            if (!apply) continue;

            request.Status = OvertimeStatus.APPROVED;
            request.DecidedAt = now;
            request.UpdatedAt = now;
            await _requests.UpdateAsync(request);
        }

        return stuck;
    }

    public async Task<IReadOnlyList<OrgApprovalDigestEntryDto>> GetOrgApprovalDigestAsync()
    {
        var countByKey = new Dictionary<(string ReviewerId, string OrganizationId), int>();
        var pendingForDigest = (await _requests.GetAllAsync())
            .Where(r => r.Status == OvertimeStatus.PENDING)
            .ToList();

        var digestApprovers = await _router.CurrentApproversForManyAsync(
            Module,
            pendingForDigest.Select(r => (r.EmployeeId, (string?)null, r.CurrentStep)).ToList());

        foreach (var request in pendingForDigest)
        {
            // Same exclusion as ReconcileUnreachableApprovalsAsync: without an
            // after-work photo this isn't actually approvable yet, so counting
            // it would overstate a reviewer's real backlog.
            if (string.IsNullOrWhiteSpace(request.AfterPhotoUrl)) continue;

            var approvers = digestApprovers.GetValueOrDefault(
                (request.EmployeeId, null, request.CurrentStep), []);
            foreach (var reviewerId in approvers)
            {
                var key = (reviewerId, request.OrganizationId);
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

    // A newly-submitted request: nudge whoever has to review it. Same shape as
    // Claims/Leave's SUBMITTED notification — no realtime SSE nudge here since
    // Overtime never had one, but the persisted bell entry is the part that was
    // asked for.
    private async Task NotifyReviewersAsync(OvertimeRequest request)
    {
        var approvers = await _router.CurrentApproversAsync(Module, request.EmployeeId, request.CurrentStep, request.ProjectId);
        foreach (var reviewerId in approvers)
        {
            if (string.IsNullOrEmpty(reviewerId)) continue;
            await _notifications.NotifyAsync(
                request.OrganizationId, reviewerId, NotificationType.OVERTIME_SUBMITTED,
                "New overtime request to review",
                $"{request.RequestedMinutes / 60.0:0.#}h of overtime on {request.WorkDate:MMM d} needs your review.",
                "/overtime");
        }
    }

    // Notifies the employee of a decision.
    private async Task NotifyDecisionAsync(OvertimeRequest request, bool approved)
    {
        var title = approved ? "Overtime approved" : "Overtime rejected";
        await _notifications.NotifyAsync(
            request.OrganizationId, request.EmployeeId, NotificationType.OVERTIME_REVIEWED,
            title,
            approved
                ? $"Your overtime request on {request.WorkDate:MMM d} was approved."
                : $"Your overtime request on {request.WorkDate:MMM d} was rejected.{(string.IsNullOrEmpty(request.ReviewNotes) ? "" : $" Reason: {request.ReviewNotes}")}",
            "/overtime");
    }

    private static bool IsOvertimePhotoUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) && url.StartsWith(PhotoRoutePrefix, StringComparison.Ordinal);

    // The files a client sent, checked and turned into attachments. Only urls
    // our own upload endpoint hands out are accepted; one already on the
    // request (or twice in the batch) is quietly skipped rather than doubled;
    // and the side is capped at OvertimeRequest.MaxAttachmentsPerSide.
    private static (List<OvertimeAttachment> Added, string? Error) NormalizeAttachments(
        IEnumerable<OvertimeAttachmentInputDto>? items,
        string? singleUrl,
        IReadOnlyList<OvertimeAttachment> existing,
        string side)
    {
        var inputs = (items ?? []).ToList();
        if (Clean(singleUrl) is { } legacy) inputs.Add(new OvertimeAttachmentInputDto { Url = legacy });

        var seen = existing.Select(a => a.Url).ToHashSet(StringComparer.Ordinal);
        var added = new List<OvertimeAttachment>();
        var now = DateTime.UtcNow;

        foreach (var input in inputs)
        {
            var url = Clean(input.Url);
            if (!IsOvertimePhotoUrl(url))
                return ([], $"One of the {side} files wasn't uploaded here. Remove it and attach it again.");
            if (!seen.Add(url!)) continue;

            var name = Clean(Path.GetFileName(input.FileName ?? string.Empty)) ?? url!.Split('/').Last();
            added.Add(new OvertimeAttachment
            {
                Url = url!,
                FileName = name.Length > 255 ? name[..255] : name,
                AddedAt = now,
            });
        }

        if (existing.Count + added.Count > OvertimeRequest.MaxAttachmentsPerSide)
            return ([], existing.Count == 0
                ? $"You can attach up to {OvertimeRequest.MaxAttachmentsPerSide} {side} files."
                : $"You can attach up to {OvertimeRequest.MaxAttachmentsPerSide} {side} files — "
                  + $"{existing.Count} {(existing.Count == 1 ? "is" : "are")} already on this request.");

        return (added, null);
    }

    private static OvertimeAttachmentDto ToDto(OvertimeAttachment a) => new()
    {
        Id = a.Id,
        Url = a.Url,
        FileName = a.FileName,
        AddedAt = Iso(a.AddedAt) ?? string.Empty,
    };

    private static string? Clean(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static string? Iso(DateTime? d) =>
        d is null ? null : DateTime.SpecifyKind(d.Value, DateTimeKind.Utc).ToString("o");

    private static OvertimeRequestDto ToDto(OvertimeRequest request) => new()
    {
        Id = request.Id,
        EmployeeId = request.EmployeeId,
        ProjectId = request.ProjectId,
        WorkDate = request.WorkDate.ToString("yyyy-MM-dd"),
        StartAt = Iso(request.StartAt) ?? string.Empty,
        EndAt = Iso(request.EndAt) ?? string.Empty,
        RequestedMinutes = request.RequestedMinutes,
        OvertimeTypeId = request.OvertimeTypeId,
        Reason = request.Reason,
        BeforePhotoUrl = request.BeforePhotoUrl,
        AfterPhotoUrl = request.AfterPhotoUrl,
        BeforeAttachments = [.. request.BeforeAttachments.Select(ToDto)],
        AfterAttachments = [.. request.AfterAttachments.Select(ToDto)],
        Status = request.Status,
        CurrentStep = request.CurrentStep,
        ReviewNotes = request.ReviewNotes,
        ReviewerId = request.ReviewerId,
        SubmittedAt = Iso(request.SubmittedAt) ?? string.Empty,
        DecidedAt = Iso(request.DecidedAt),
        CreatedAt = Iso(request.CreatedAt) ?? string.Empty,
        UpdatedAt = Iso(request.UpdatedAt) ?? string.Empty,
    };

    public async Task<IReadOnlyList<OvertimeRequest>> GetByEmployeeAsync(string employeeId) =>
        await _requests.GetByEmployeeAsync(employeeId);
}
