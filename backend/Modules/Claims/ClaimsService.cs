using AltomateHR.Api.Modules.Accounts.Entities;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Common;
using AltomateHR.Api.Common.Tabular;
using AltomateHR.Api.Modules.Claims.Dtos;
using AltomateHR.Api.Modules.Accounts;
using AltomateHR.Api.Modules.Auth;
using AltomateHR.Api.Modules.Claims.Entities;
using AltomateHR.Api.Modules.Notifications;
using AltomateHR.Api.Modules.Notifications.Entities;
using AltomateHR.Api.Modules.Organizations;
using AltomateHR.Api.Modules.Projects;
using AltomateHR.Api.Modules.Realtime;
using AltomateHR.Api.Modules.Realtime.Dtos;
using AltomateHR.Api.Modules.Teams;
using AltomateHR.Api.Modules.Xero;
using AltomateHR.Api.Modules.Xero.Dtos;
using Microsoft.Extensions.Logging.Abstractions;

namespace AltomateHR.Api.Modules.Claims;

// Business logic: DTO → entity mapping + business rules.
public class ClaimsService : IClaimsService
{
    private const ApprovalModule Module = ApprovalModule.CLAIMS;

    // Same cap as the attendance bulk endpoints. A request larger than this is
    // refused whole rather than half-applied.
    private const int MaxBulkIds = 200;

    // The cutoff an org gets before anyone sets one. Matches the Organization
    // entity default so the settings screen and the export never disagree.
    private const int DefaultClaimRunCutoffDay = 25;

    private readonly IClaimsRepository _repo;
    private readonly IClaimReceiptStorage _receiptStorage;
    private readonly IChartOfAccountService _accounts;
    private readonly ISupervisionService _supervision;
    private readonly IApprovalRouter _router;
    private readonly ITeamService _teams;
    private readonly IOrganizationService _organizations;
    private readonly ICurrentUser _currentUser;
    private readonly IRealtimeService _realtime;
    private readonly INotificationService _notifications;
    private readonly IEmployeeRowResolver _employees;
    private readonly IProjectService _projects;
    private readonly IXeroService _xero;
    private readonly ILogger<ClaimsService> _logger;

    private readonly TeamChat.ITeamChatAlerts? _teamChat;

    public ClaimsService(
        IClaimsRepository repo,
        IClaimReceiptStorage receiptStorage,
        IChartOfAccountService accounts,
        ISupervisionService supervision,
        IApprovalRouter router,
        ITeamService teams,
        IOrganizationService organizations,
        ICurrentUser currentUser,
        IRealtimeService realtime,
        INotificationService notifications,
        IEmployeeRowResolver employees,
        IProjectService projects,
        IXeroService xero,
        ILogger<ClaimsService>? logger = null,
        TeamChat.ITeamChatAlerts? teamChat = null)
    {
        _teamChat = teamChat;
        _repo = repo;
        _receiptStorage = receiptStorage;
        _accounts = accounts;
        _supervision = supervision;
        _router = router;
        _teams = teams;
        _organizations = organizations;
        _currentUser = currentUser;
        _realtime = realtime;
        _notifications = notifications;
        _employees = employees;
        _projects = projects;
        _xero = xero;
        _logger = logger ?? NullLogger<ClaimsService>.Instance;
    }

    // The caller's own claims, labelled with their own name and email like
    // every other claim list — the detail view shows "Employee", and without
    // these it fell back to printing the raw user id.
    public async Task<IEnumerable<Claim>> GetMineAsync(string userId)
    {
        var claims = (await _repo.GetByEmployeeIdAsync(userId)).ToList();
        await LabelWithEmployeeAsync(claims);
        return claims;
    }

    // Fills the claimant's name and email on claims handed back to the screen.
    private async Task LabelWithEmployeeAsync(IReadOnlyCollection<Claim> claims)
    {
        if (claims.Count == 0) return;
        var people = claims.Select(c => c.EmployeeId).Distinct().ToList();
        var emails = await _supervision.GetEmailsAsync(people);
        var names = await _supervision.GetNamesAsync(people);
        foreach (var claim in claims)
        {
            claim.EmployeeEmail = emails.GetValueOrDefault(claim.EmployeeId);
            var name = names.GetValueOrDefault(claim.EmployeeId);
            claim.EmployeeName = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
    }

    // Claims the caller can act on: an org approver sees the whole org; a
    // supervisor sees only their direct reports. Each row is labelled with the
    // applicant's email so the approver knows who filed it.
    // A supervisor's team view: everything they can act on, plus their reports'
    // settled claims so a decision does not vanish the moment it is made.
    //
    // It used to return PENDING only, which made the screen's Approved/Rejected
    // filters unmatchable and left an approver unable to see what they had just
    // signed off. CanAct marks the rows that are genuinely theirs to decide, so
    // history is visible without offering buttons that would 404.
    public async Task<IEnumerable<Claim>> GetTeamAsync(string userId)
    {
        var all = await _repo.GetAllAsync();
        var reportIds = (await _teams.GetReportEmployeeIdsAsync(userId)).ToHashSet(StringComparer.Ordinal);

        var directory = await _employees.GetSnapshotAsync();
        var claims = new List<Claim>();

        var approversByKey = await _router.CurrentApproversForManyAsync(
            Module,
            all
                .Where(c => c.Status == ClaimStatus.PENDING)
                .Select(c => (c.EmployeeId, c.ProjectId, c.CurrentStep))
                .ToList());

        foreach (var claim in all)
        {
            var actionable = false;
            IReadOnlyList<string> approvers = [];

            if (claim.Status == ClaimStatus.PENDING)
            {
                approvers = approversByKey.GetValueOrDefault(
                    (claim.EmployeeId, claim.ProjectId, claim.CurrentStep), []);
                actionable = approvers.Contains(userId);
            }

            // Theirs to decide, or one of their people's — anything else is
            // another supervisor's business.
            if (!actionable && !reportIds.Contains(claim.EmployeeId)) continue;

            claim.CanAct = actionable;

            // Named only when it is NOT this approver's turn: telling someone a
            // claim is waiting on themselves is noise, and the button says so.
            claim.AwaitingApprovers = actionable
                ? []
                : approvers.Select(id => PersonLabel(directory, id)).ToList();

            claims.Add(claim);
        }

        var people = claims.Select(c => c.EmployeeId).Distinct().ToList();
        var emails = await _supervision.GetEmailsAsync(people);
        var names = await _supervision.GetNamesAsync(people);
        foreach (var claim in claims)
        {
            claim.EmployeeEmail = emails.GetValueOrDefault(claim.EmployeeId);
            claim.EmployeeName = names.GetValueOrDefault(claim.EmployeeId);
        }

        // Newest first: a queue is read top-down, and the settled rows are
        // history rather than work.
        return claims.OrderByDescending(c => c.SubmittedAt).ToList();
    }

    public Task<Claim?> GetByIdAsync(string id) => _repo.GetByIdAsync(id);

    public async Task<Claim?> GetVisibleByIdAsync(string id, string userId, bool isAdmin)
    {
        var claim = await _repo.GetByIdAsync(id);
        if (claim is null) return null;
        return isAdmin || claim.EmployeeId == userId ? claim : null;
    }

    public async Task<Claim> CreateAsync(CreateClaimDto dto, string employeeId)
    {
        var now = DateTime.UtcNow;
        var prepared = await PrepareClaimValuesAsync(dto, employeeId);
        var supportingDocuments = NormalizeSupportingDocuments(dto);
        var receiptUrl = Clean(dto.ReceiptUrl);

        var claim = new Claim
        {
            ClaimNumber = GenerateClaimNumber(),   // server-generated
            Title = dto.Title,
            Description = dto.Description,
            Category = dto.Category,
            Amount = prepared.Amount,
            Currency = await OrganizationCurrencyAsync(),
            SpentAt = dto.SpentAt!.Value,
            SubmittedAt = now,
            Status = ClaimStatus.PENDING,          // business rule: new claims start PENDING
            ClaimType = dto.ClaimType,
            PaymentType = dto.PaymentType,
            PayViaAccountId = prepared.PayViaAccountId,
            SpendingWith = Clean(dto.SpendingWith),
            SpendingAt = Clean(dto.SpendingAt),
            EmployeeId = employeeId,
            ProjectId = dto.ProjectId,
            ChartOfAccountId = dto.ChartOfAccountId,
            ExceedsLimit = prepared.ExceedsLimit,
            Distance = prepared.Distance,
            MileageOriginAddress = prepared.MileageOriginAddress,
            MileageDestinationAddress = prepared.MileageDestinationAddress,
            MileageRateUsed = prepared.MileageRateUsed,
            MileageUnitUsed = prepared.MileageUnitUsed,
            ReceiptUrl = receiptUrl,
            ReceiptXeroFileId = XeroReceiptId(receiptUrl),
            SupportingDocumentUrls = supportingDocuments,
            CreatedAt = now,
            UpdatedAt = now,
        };
        // Stamped from the org policy at creation, not read live at payout: an
        // admin switching the policy later must not re-route a claim that has
        // already gone to Xero, which would pay the same receipt twice.
        claim.Settlement = await SettlementForAsync(claim.PaymentType);

        // Nobody above them to ask → submitting is the decision. A PENDING claim
        // with no approver is invisible in every queue and undecidable by every
        // caller, so it would sit unresolved forever. See OrgRoles: admins are
        // oversight and are not a fallback approver.
        if (await _router.StepCountAsync(Module, employeeId, claim.ProjectId) == 0)
        {
            claim.Status = ClaimStatus.APPROVED;
            ClaimApprovalTrail.Append(claim, ClaimDecisions.AutoApproved, now);
        }

        var saved = await _repo.AddAsync(claim);

        // Approved on submission (nobody above them) → settle it here too, or
        // this would be the one approved claim still needing a manual push.
        if (saved.Status == ClaimStatus.APPROVED) saved = await SettleAsync(saved);

        await NotifyAsync(saved, RealtimeAction.SUBMITTED, notifyClaimant: false);
        // The company's WhatsApp group, if it ticked "claim submitted".
        if (_teamChat is not null)
            await _teamChat.ClaimSubmittedAsync(
                saved.OrganizationId, saved.EmployeeId, saved.Title, saved.Currency, saved.Amount,
                autoApproved: saved.Status == ClaimStatus.APPROVED);
        await LabelWithEmployeeAsync([saved]);
        return saved;
    }

    private const string ReviewedRefusal =
        "This claim has already been reviewed and can no longer be edited.";

    public async Task<Claim?> UpdateAsync(string id, CreateClaimDto dto, string userId, bool isAdmin)
    {
        var claim = await _repo.GetByIdAsync(id);
        if (claim is null) return null;
        if (!isAdmin && claim.EmployeeId != userId) return null;
        if (claim.Status is not (ClaimStatus.SUBMITTED or ClaimStatus.PENDING))
            throw new ClaimValidationException(ReviewedRefusal);
        // The step only moves once an approver signs off. Changing the claim
        // after that would change what they approved — and their name goes on
        // the bill in Xero. Admins included: their edit would do the same.
        if (claim.CurrentStep > 0)
            throw new ClaimValidationException(ReviewedRefusal);
        if (dto.ClaimType != claim.ClaimType)
            throw new ClaimValidationException("Claim type cannot be changed after submission.", nameof(dto.ClaimType));
        if (dto.PaymentType != claim.PaymentType)
            throw new ClaimValidationException("Payment source cannot be changed after submission.", nameof(dto.PaymentType));

        var supportingDocuments = NormalizeSupportingDocuments(dto);
        var receiptUrl = Clean(dto.ReceiptUrl);

        claim.Title = dto.Title;
        claim.Description = dto.Description;
        claim.Category = dto.Category;
        var prepared = await PrepareClaimValuesAsync(dto, claim.EmployeeId);
        claim.Amount = prepared.Amount;
        claim.Currency = await OrganizationCurrencyAsync();
        claim.SpentAt = dto.SpentAt!.Value;
        claim.ClaimType = dto.ClaimType;
        claim.PaymentType = dto.PaymentType;
        claim.PayViaAccountId = prepared.PayViaAccountId;
        claim.SpendingWith = Clean(dto.SpendingWith);
        claim.SpendingAt = Clean(dto.SpendingAt);
        claim.ChartOfAccountId = dto.ChartOfAccountId;
        claim.ProjectId = dto.ProjectId;
        claim.ExceedsLimit = prepared.ExceedsLimit;
        claim.Distance = prepared.Distance;
        claim.MileageOriginAddress = prepared.MileageOriginAddress;
        claim.MileageDestinationAddress = prepared.MileageDestinationAddress;
        claim.MileageRateUsed = prepared.MileageRateUsed;
        claim.MileageUnitUsed = prepared.MileageUnitUsed;
        claim.ReceiptUrl = receiptUrl;
        claim.ReceiptXeroFileId = XeroReceiptId(receiptUrl);
        claim.SupportingDocumentUrls = supportingDocuments;
        claim.UpdatedAt = DateTime.UtcNow;

        // An approval that landed after the read above wins over this edit.
        if (!await _repo.SaveEditIfUntouchedAsync(claim))
            throw new ClaimValidationException(ReviewedRefusal);

        // An approver may already be looking at this claim in their queue; an
        // edit changes what they'd be signing off on.
        await NotifyAsync(claim, RealtimeAction.UPDATED, notifyClaimant: claim.EmployeeId != userId);
        await LabelWithEmployeeAsync([claim]);
        return claim;
    }

    public async Task<bool> DeleteAsync(string id)
    {
        // Read before deleting: once the row is gone there is no org to publish
        // to and no claimant to tell that their claim vanished.
        var claim = await _repo.GetByIdAsync(id);
        var deleted = await _repo.DeleteAsync(id);

        if (deleted && claim is not null)
            await NotifyAsync(claim, RealtimeAction.DELETED, notifyClaimant: true, notifyApprovers: true);

        return deleted;
    }

    public async Task<ClaimStatusTransitionResult> ApproveAsync(string id, string approverId)
    {
        var (claim, error) = await AuthorizeAsync(id, approverId);
        if (error is not null) return error;

        var stepCount = await _router.StepCountAsync(Module, claim!.EmployeeId, claim.ProjectId);
        var isFinal = claim.CurrentStep + 1 >= stepCount;
        var approver = ApproverName(await _employees.GetSnapshotAsync(), approverId);
        ClaimApprovalTrail.Append(claim, ClaimDecisions.Approved, DateTime.UtcNow, approverId, approver);
        if (isFinal)
            claim.Status = ClaimStatus.APPROVED;
        else
            claim.CurrentStep += 1;   // advance to the next step; stays PENDING

        claim.UpdatedAt = DateTime.UtcNow;
        await _repo.UpdateAsync(claim);

        // Approval IS the trigger to pay. Nothing else has to happen by hand.
        if (isFinal) claim = await SettleAsync(claim);

        // Notifies the claimant AND, when the chain advanced rather than ended,
        // whoever is now the current-step approver — so the claim appears in the
        // next reviewer's queue without them reloading.
        await NotifyAsync(claim, RealtimeAction.APPROVED, notifyClaimant: true);
        return new ClaimStatusTransitionResult(true, true, claim);
    }

    // Approve many claims in one call. Each is judged independently — a claim the
    // caller may not approve, or that someone else already decided, fails on its
    // own line and never blocks the rest.
    //
    // Over-limit claims are deliberately EXCLUDED. ExceedsLimit marks a claim
    // that blew past the account's spend limit, which is exactly the kind that
    // wants a human looking at it; letting one ride along in a batch of twenty
    // is how an over-limit claim gets approved without anyone reading it. They
    // are refused with a reason so the approver knows to open them individually,
    // rather than silently dropped.
    public async Task<ClaimsBulkResult> BulkApproveAsync(IReadOnlyList<string> ids, string approverId)
    {
        if (ids.Count > MaxBulkIds)
        {
            return new ClaimsBulkResult(0, ids.Count, [
                new ClaimsBulkResultItem(string.Empty, false, $"Too many claims — pick fewer than {MaxBulkIds}."),
            ]);
        }

        var items = new List<ClaimsBulkResultItem>(ids.Count);
        var approved = new List<Claim>();

        // Step counts for the whole batch up front. AuthorizeAsync below stays
        // per-claim on purpose: it is the security check that only the
        // current-step approver may act, and a second batched copy of that rule
        // is exactly the kind of duplicate that drifts. The step count is not a
        // permission, so it batches safely.
        var batch = (await _repo.GetAllAsync())
            .Where(c => ids.Contains(c.Id))
            .Select(c => (c.EmployeeId, c.ProjectId))
            .Distinct()
            .ToList();
        var stepCounts = await _router.StepCountForManyAsync(Module, batch);
        var approver = ApproverName(await _employees.GetSnapshotAsync(), approverId);

        // Distinct: the same id twice would otherwise be counted as two successes
        // while only one claim moved.
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            var (claim, error) = await AuthorizeAsync(id, approverId);
            if (error is not null)
            {
                items.Add(new ClaimsBulkResultItem(id, false, error.ErrorMessage ?? "You can't approve this claim."));
                continue;
            }

            if (claim!.ExceedsLimit)
            {
                items.Add(new ClaimsBulkResultItem(id, false,
                    "Over the spend limit — approve this one on its own after reading it."));
                continue;
            }

            var stepCount = stepCounts.GetValueOrDefault((claim.EmployeeId, claim.ProjectId));
            ClaimApprovalTrail.Append(claim, ClaimDecisions.Approved, DateTime.UtcNow, approverId, approver);
            if (claim.CurrentStep + 1 >= stepCount)
                claim.Status = ClaimStatus.APPROVED;
            else
                claim.CurrentStep += 1;

            claim.UpdatedAt = DateTime.UtcNow;
            await _repo.UpdateAsync(claim);

            var settled = claim.Status == ClaimStatus.APPROVED ? await SettleAsync(claim) : claim;
            approved.Add(settled);
            items.Add(new ClaimsBulkResultItem(id, true));
        }

        // Notify after every write lands, so a claimant refreshing on the first
        // notification sees the whole batch settled rather than a partial state.
        foreach (var claim in approved)
            await NotifyAsync(claim, RealtimeAction.APPROVED, notifyClaimant: true);

        return new ClaimsBulkResult(items.Count(i => i.Ok), items.Count(i => !i.Ok), items);
    }

    public async Task<ClaimStatusTransitionResult> RejectAsync(string id, string approverId, string? reviewNotes)
    {
        var (claim, error) = await AuthorizeAsync(id, approverId);
        if (error is not null) return error;

        var cleanedReviewNotes = Clean(reviewNotes);
        if (cleanedReviewNotes is null)
        {
            return new ClaimStatusTransitionResult(
                true,
                false,
                null,
                "Enter a rejection remark before rejecting this claim.");
        }

        var approver = ApproverName(await _employees.GetSnapshotAsync(), approverId);
        ClaimApprovalTrail.Append(
            claim!, ClaimDecisions.Rejected, DateTime.UtcNow, approverId, approver, cleanedReviewNotes);
        claim!.Status = ClaimStatus.REJECTED;
        claim.ReviewNotes = cleanedReviewNotes;
        claim.UpdatedAt = DateTime.UtcNow;
        await _repo.UpdateAsync(claim);

        // Rejection is terminal, so there is no next approver — only the
        // claimant needs to know.
        await NotifyAsync(claim, RealtimeAction.REJECTED, notifyClaimant: true, notifyApprovers: true);
        return new ClaimStatusTransitionResult(true, true, claim);
    }

    // Push an approved claim to Xero as a bill.
    //
    // Only APPROVED claims: a bill is a liability the org accepts, so pushing
    // one before the chain has finished would commit money the approvers have
    // not agreed to.
    //
    // Idempotent on XeroBillId rather than on status. Status could be reset by
    // an edit; the bill id is proof a bill exists, and it is what stops a retry
    // after a partial failure from billing the same claim twice.
    // `status: null` means "whatever the org's Xero bill stage setting says".
    // Resolved here so the auto-settle path, the admin's retry and the bulk push
    // cannot drift apart on which stage a bill lands at.
    public async Task<ClaimXeroSyncResult> SyncToXeroAsync(string id, XeroBillStatus? status = null)
    {
        var stage = status ?? (await GetSettingsAsync()).XeroBillStage;

        var claim = await _repo.GetByIdAsync(id);
        if (claim is null) return new ClaimXeroSyncResult(false, false, null);

        if (!string.IsNullOrWhiteSpace(claim.XeroBillId))
            return new ClaimXeroSyncResult(true, true, claim, AlreadySynced: true);

        if (claim.Status != ClaimStatus.APPROVED)
        {
            return new ClaimXeroSyncResult(true, false, claim,
                Error: "Only approved claims can be billed to Xero.");
        }

        // Routed to payroll: it gets reimbursed through the employee's pay, so
        // billing it here as well would pay the same receipt twice.
        if (claim.Settlement == ClaimSettlement.PAYROLL)
        {
            return new ClaimXeroSyncResult(true, false, claim,
                Error: "This claim is set to be reimbursed through payroll. "
                     + "Switch it to a Xero bill first if you want it billed instead.");
        }

        // "Don't send anywhere": the company reimburses it outside the app.
        if (claim.Settlement == ClaimSettlement.NONE)
        {
            return new ClaimXeroSyncResult(true, false, claim,
                Error: "Claims are set not to be sent anywhere, so this one isn't billed to Xero. "
                     + "Change the route under Claim settings to bill it.");
        }

        var directory = await _employees.GetSnapshotAsync();
        var identity = directory.ById(claim.EmployeeId);
        var contactName = identity?.Name is { Length: > 0 } name
            ? name
            : identity?.Email ?? claim.EmployeeId;

        // Xero wants its own account CODE, not our internal id — and only a
        // code Xero actually has. A locally-created account (no XeroAccountId)
        // has a code Xero will reject, and it rejects the WHOLE document with a
        // validation dump. Refusing here says which account is at fault.
        string? accountCode = null;
        if (claim.ChartOfAccountId is not null)
        {
            var account = await _accounts.GetByIdAsync(claim.ChartOfAccountId);
            if (account is not null)
            {
                if (string.IsNullOrWhiteSpace(account.XeroAccountId))
                {
                    var unsynced =
                        $"Account {account.Code} · {account.Name} doesn't exist in Xero. " +
                        "Recode the claim to a synced account, or sync your chart of accounts.";

                    claim.XeroSyncStatus = XeroSyncStatus.ERROR;
                    claim.XeroSyncError = unsynced;
                    claim.UpdatedAt = DateTime.UtcNow;
                    await _repo.UpdateAsync(claim);
                    return new ClaimXeroSyncResult(true, false, claim, Error: unsynced);
                }

                accountCode = account.Code;
            }
        }

        // A company-paid claim never created a debt — the money already left a
        // company account — so it is a SPEND transaction, not a bill. Same
        // button to the admin, genuinely different record in Xero.
        if (claim.PaymentType == PaymentType.COMPANY)
            return await RecordCompanySpendAsync(claim, accountCode, contactName);

        var request = new XeroBillRequest(
            ContactName: contactName,
            Reference: claim.ClaimNumber,
            Date: claim.SpentAt,
            // Same day: a reimbursement is already overdue by the time it is
            // approved — the employee has been out of pocket since they spent it.
            DueDate: claim.SpentAt,
            CurrencyCode: claim.Currency,
            Status: stage,
            Lines: [new XeroBillLine(claim.Title, claim.Amount, accountCode)],
            ProjectTrackingOptionId: await ProjectTrackingOptionIdAsync(claim));

        try
        {
            var bill = await _xero.CreateBillAsync(request);

            claim.XeroBillId = bill.BillId;
            claim.XeroBillRef = bill.Reference;
            claim.XeroSyncStatus = XeroSyncStatus.SYNCED;
            claim.XeroSyncError = null;
            claim.XeroSyncedAt = DateTime.UtcNow;
            claim.UpdatedAt = DateTime.UtcNow;
            await _repo.UpdateAsync(claim);

            await AttachFilesInXeroAsync(claim, bill.BillId, XeroAttachTarget.Invoice);
            await NoteApprovalsInXeroAsync(claim, contactName, bill.BillId, XeroAttachTarget.Invoice);
            return new ClaimXeroSyncResult(true, true, claim);
        }
        catch (XeroConnectionException ex)
        {
            // The failure is recorded ON the claim, not just returned: an admin
            // coming back tomorrow needs to see which claims failed and why
            // without repeating every push to find out.
            claim.XeroSyncStatus = XeroSyncStatus.ERROR;
            claim.XeroSyncError = ex.Message;
            claim.UpdatedAt = DateTime.UtcNow;
            await _repo.UpdateAsync(claim);

            return new ClaimXeroSyncResult(true, false, claim, Error: ex.Message);
        }
    }

    // Company-paid: record where the money actually went.
    //
    // The contact is the MERCHANT, not the employee — nobody was out of pocket,
    // so naming the employee would invent a payee who was never paid. Falls
    // back to the claim title when no merchant was captured.
    private async Task<ClaimXeroSyncResult> RecordCompanySpendAsync(
        Claim claim, string? accountCode, string employeeName)
    {
        // A spend has to come from somewhere. Guessing the bank account would
        // misstate a balance, so this refuses rather than picking one.
        //
        // The Xero id, not the local one: the account has to exist in Xero for
        // the spend to land against it, and an account that was never synced
        // has no id.
        var bankId = claim.PayViaAccountId is null
            ? null
            : (await _accounts.GetByIdAsync(claim.PayViaAccountId))?.XeroAccountId;

        if (string.IsNullOrWhiteSpace(bankId))
        {
            var message = "This claim's company account isn't linked to Xero, so there's nothing to spend from.";
            claim.XeroSyncStatus = XeroSyncStatus.ERROR;
            claim.XeroSyncError = message;
            claim.UpdatedAt = DateTime.UtcNow;
            await _repo.UpdateAsync(claim);
            return new ClaimXeroSyncResult(true, false, claim, Error: message);
        }

        var spend = new XeroSpendRequest(
            ContactName: Clean(claim.SpendingAt) ?? Clean(claim.SpendingWith) ?? claim.Title,
            Reference: claim.ClaimNumber,
            Date: claim.SpentAt,
            CurrencyCode: claim.Currency,
            BankAccountId: bankId,
            Lines: [new XeroBillLine(claim.Title, claim.Amount, accountCode)],
            ProjectTrackingOptionId: await ProjectTrackingOptionIdAsync(claim));

        try
        {
            var result = await _xero.CreateSpendAsync(spend);

            // Same columns as a bill: the id is whatever Xero object proves the
            // claim landed, and the UI only needs to know that it did.
            claim.XeroBillId = result.TransactionId;
            claim.XeroBillRef = claim.ClaimNumber;
            claim.XeroSyncStatus = XeroSyncStatus.SYNCED;
            claim.XeroSyncError = null;
            claim.XeroSyncedAt = DateTime.UtcNow;
            claim.UpdatedAt = DateTime.UtcNow;
            await _repo.UpdateAsync(claim);

            await AttachFilesInXeroAsync(claim, result.TransactionId, XeroAttachTarget.BankTransaction);
            await NoteApprovalsInXeroAsync(
                claim, employeeName, result.TransactionId, XeroAttachTarget.BankTransaction);
            return new ClaimXeroSyncResult(true, true, claim);
        }
        catch (XeroConnectionException ex)
        {
            claim.XeroSyncStatus = XeroSyncStatus.ERROR;
            claim.XeroSyncError = ex.Message;
            claim.UpdatedAt = DateTime.UtcNow;
            await _repo.UpdateAsync(claim);
            return new ClaimXeroSyncResult(true, false, claim, Error: ex.Message);
        }
    }

    // The main receipt and every supporting document, attached to the bill or
    // spend just created so they show in its Files panel — what the previous
    // system did, and what an accountant reconciling in Xero looks for.
    //
    // A file already in Xero Files is attached as it is. One kept on this
    // server (filed before Xero was connected, or while it was down) is
    // uploaded to the "Claims" folder first.
    //
    // Best effort, AFTER the claim is marked synced: the record is already in
    // Xero, so a file that won't attach is logged and skipped, never a reason
    // to report the sync as failed.
    private const string XeroClaimsFolder = "Claims";

    private async Task AttachFilesInXeroAsync(Claim claim, string objectId, XeroAttachTarget target)
    {
        // Blank entries are skipped: claims carried over from the previous
        // system can hold a null where only Xero had the file.
        var urls = new List<string?> { claim.ReceiptUrl };
        urls.AddRange(claim.SupportingDocumentUrls ?? []);

        foreach (var url in urls.OfType<string>().Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.Ordinal))
        {
            // Nothing may escape from here: the claim is already saved as
            // synced, and an exception would report a 500 for a bill that
            // exists — or stop a bulk push halfway.
            try
            {
                var fileId = XeroReceiptId(url) ?? await UploadLocalReceiptToXeroAsync(url);
                if (fileId is not null)
                    await _xero.TryAttachFileAsync(fileId, objectId, target);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Couldn't attach {Url} to Xero {Target} {ObjectId} for claim {ClaimId}.",
                    url, target, objectId, claim.Id);
            }
        }
    }

    // Who filed and who approved the claim, in the History & Notes of the bill
    // or spend just created — what an accountant or auditor looks for there.
    //
    // Best effort, like the files above: a note Xero won't take is logged and
    // never makes a posted claim read as failed. Stops at the first refusal, so
    // a long trail is never left with a hole in the middle.
    private async Task NoteApprovalsInXeroAsync(
        Claim claim, string submittedBy, string objectId, XeroAttachTarget target)
    {
        try
        {
            foreach (var note in ClaimApprovalTrail.XeroNotes(claim, submittedBy))
                if (!await _xero.TryAddNoteAsync(objectId, target, note)) return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't note the approvals on Xero {Target} {ObjectId} for claim {ClaimId}.",
                target, objectId, claim.Id);
        }
    }

    private async Task<string?> UploadLocalReceiptToXeroAsync(string url)
    {
        const string prefix = "/claims/receipts/";
        if (!url.StartsWith(prefix, StringComparison.Ordinal)) return null;

        var file = await _receiptStorage.ReadAsync(url[prefix.Length..]);
        if (file is null) return null;

        var uploaded = await _xero.TryUploadFileAsync(
            XeroClaimsFolder, file.Content, file.FileName, file.ContentType);
        return uploaded?.FileId;
    }

    // Bulk push. Sequenced HERE rather than in the browser: Xero rate-limits per
    // tenant, and a client firing twenty parallel requests is how half a run
    // lands and the rest 429s.
    //
    // Each claim is judged on its own — already-billed ones report as fine
    // rather than as errors, since the desired end state is already true.
    public async Task<ClaimsBulkResult> BulkSyncToXeroAsync(
        IReadOnlyList<string> ids, XeroBillStatus? status = null)
    {
        if (ids.Count > MaxBulkIds)
        {
            return new ClaimsBulkResult(0, ids.Count, [
                new ClaimsBulkResultItem(string.Empty, false, $"Too many claims — pick fewer than {MaxBulkIds}."),
            ]);
        }

        var items = new List<ClaimsBulkResultItem>(ids.Count);

        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            var result = await SyncToXeroAsync(id, status);

            if (!result.Found)
            {
                items.Add(new ClaimsBulkResultItem(id, false, "Claim not found."));
                continue;
            }

            items.Add(new ClaimsBulkResultItem(id, result.Ok, result.Ok ? null : result.Error));
        }

        return new ClaimsBulkResult(items.Count(i => i.Ok), items.Count(i => !i.Ok), items);
    }

    public Task<ClaimReceiptUploadResult> StoreReceiptAsync(ClaimReceiptUpload upload) =>
        _receiptStorage.StoreAsync(upload);

    public async Task<ClaimReceiptFileResult?> GetReceiptForUserAsync(
        string fileName,
        string userId,
        bool isAdmin)
    {
        var receiptUrl = $"/claims/receipts/{fileName}";
        var claim = await _repo.GetByReceiptUrlAsync(receiptUrl);
        if (claim is null)
            return null;

        if (!isAdmin && claim.EmployeeId != userId)
            return null;

        return await _receiptStorage.GetAsync(fileName);
    }

    // The Xero file id carried by a receipt url, or null for a local one.
    //
    // DERIVED rather than taken from the client: the url already names the
    // file, and a separately-supplied id could disagree with it — which would
    // leave the claim pointing at one file and the proxy fetching another.
    private const string XeroReceiptPrefix = "/claims/receipts/xero/";

    private static string? XeroReceiptId(string? receiptUrl) =>
        receiptUrl is not null && receiptUrl.StartsWith(XeroReceiptPrefix, StringComparison.Ordinal)
            ? receiptUrl[XeroReceiptPrefix.Length..] is { Length: > 0 } id ? id : null
            : null;

    // The same question for a receipt that lives in Xero Files: same lookup by
    // receipt url, same owner-or-admin rule, then the bytes come from Xero
    // rather than disk so the OAuth token never reaches the browser.
    //
    // Null covers "no such receipt", "not yours" and "Xero says it is gone" —
    // one answer, because distinguishing them would confirm a receipt exists to
    // someone not entitled to know.
    public async Task<XeroFileContent?> GetXeroReceiptForUserAsync(
        string xeroFileId,
        string userId,
        bool isAdmin)
    {
        var claim = await _repo.GetByReceiptUrlAsync($"/claims/receipts/xero/{xeroFileId}");
        if (claim is null) return null;

        if (!isAdmin && claim.EmployeeId != userId) return null;

        return await _xero.GetFileContentAsync(xeroFileId);
    }

    // ---- Import / export ----

    public async Task<TabularExportResult> ExportSummaryAsync(ClaimsExportQueryDto query, TabularFormat format)
    {
        var bySubmitted = string.Equals(query.DateField, "submitted", StringComparison.OrdinalIgnoreCase);

        var claims = (await _repo.GetAllAsync())
            .Where(c => Matches(c, query, bySubmitted))
            .OrderByDescending(c => bySubmitted ? c.SubmittedAt : c.SpentAt)
            .ThenBy(c => c.ClaimNumber, StringComparer.Ordinal)
            .ToList();

        // Three lookups for the whole file rather than per row: an export of a
        // few thousand claims would otherwise be a few thousand queries.
        var employees = await _employees.GetSnapshotAsync();
        var projects = (await _projects.GetAllAsync())
            .ToDictionary(p => p.Id, p => p.Name, StringComparer.Ordinal);
        var accounts = (await _accounts.GetAllAsync())
            .ToDictionary(a => a.Id, a => (a.Code, a.Name), StringComparer.Ordinal);

        var caption = DescribeSelection(query, bySubmitted, claims.Count);

        // PDF gets a narrower, printable sheet — see ClaimsSummarySheet's note on
        // why A4 landscape can't carry the full spreadsheet column set.
        if (format == TabularFormat.Pdf)
        {
            var organizationName = await OrganizationNameAsync();
            var printable = ClaimsSummarySheet.BuildPrintable(
                claims, employees, projects, accounts, caption);

            return TabularExportResult.From(
                printable, format, ExportFileName(query),
                new TabularPdfHeader(organizationName, "Claims Report"));
        }

        var sheet = ClaimsSummarySheet.BuildExport(claims, employees, projects, accounts);
        return TabularExportResult.From(sheet, format, ExportFileName(query));
    }

    // The sentence printed under the report title. A PDF outlives the filename
    // it was downloaded under, so what it covers has to be on the page.
    private static string DescribeSelection(ClaimsExportQueryDto query, bool bySubmitted, int count)
    {
        var dateLabel = bySubmitted ? "submitted" : "spent";
        // "Period: …", matching the report finance already knows. The claim count
        // is no longer folded in here — it has its own card above the table.
        var range = (query.From, query.To) switch
        {
            ({ } from, { } to) => $"Period: {from:d MMM yyyy} – {to:d MMM yyyy} ({dateLabel})",
            ({ } from, null) => $"Period: from {from:d MMM yyyy} ({dateLabel})",
            (null, { } to) => $"Period: up to {to:d MMM yyyy} ({dateLabel})",
            _ => "Period: all dates",
        };

        // count is deliberately absent: it is on the "Matching claims" card now,
        // and printing it twice on one page invites them to disagree.
        var parts = new List<string> { range };
        if (query.Status is { } status) parts.Add($"status {status}");
        if (query.PaymentType is { } paymentType) parts.Add($"paid with {paymentType.ToString().ToLowerInvariant()} money");
        if (!string.IsNullOrWhiteSpace(query.EmployeeId)) parts.Add("one employee");
        if (!string.IsNullOrWhiteSpace(query.ProjectId)) parts.Add("one project");

        return string.Join("  ·  ", parts);
    }

    private async Task<string> OrganizationNameAsync()
    {
        var organizationId = _currentUser.OrganizationId;
        if (string.IsNullOrEmpty(organizationId)) return "Organization";
        return (await _organizations.GetByIdAsync(organizationId))?.Name ?? "Organization";
    }

    public TabularExportResult BuildImportTemplate(TabularFormat format) =>
        TabularExportResult.From(
            ClaimsSummarySheet.BuildImportTemplate(), format, "claims-import-template");

    // Bulk-import historical claims — a migration path off another system, not a
    // second way to file a claim. So, deliberately unlike CreateAsync:
    //
    //   - the row's Amount is TRUSTED as given, never recomputed from a mileage
    //     rate (the money already moved; re-deriving it would rewrite history),
    //   - the account spend-limit and mileage-account rules are NOT enforced
    //     (they gate what an employee may submit today, not what happened),
    //   - the row's Status is honoured, so settled claims import as APPROVED
    //     instead of landing in somebody's approval queue,
    //   - nothing is ever updated or deleted, so a re-upload is safe.
    public async Task<TabularImportResult> ImportAsync(byte[] content, TabularFormat format)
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

        var columns = ClaimsSummarySheet.ImportColumns;
        var (map, missing) = TabularHeaderMap.Build(
            rows[0], columns, EmployeeImportColumns.IdentityGroup);
        if (map is null)
            return TabularImportResult.FileError($"Missing required column(s): {string.Join(", ", missing)}.");
        if (rows.Count == 1)
            return TabularImportResult.FileError("The file has a header row but no data rows.");

        var result = new TabularImportResult();
        var employees = await _employees.GetSnapshotAsync();
        // Two accounts can share a code (a starter claim item type archived when
        // Xero's own came in): prefer the live one, then the one Xero has.
        var accountIdsByCode = (await _accounts.GetAllAsync())
            .GroupBy(a => a.Code.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(a => a.IsArchived)
                    .ThenBy(a => string.IsNullOrWhiteSpace(a.XeroAccountId))
                    .First().Id,
                StringComparer.OrdinalIgnoreCase);

        var existing = await _repo.GetAllAsync();
        var seenNumbers = existing
            .Select(c => c.ClaimNumber)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seenKeys = existing
            .Select(DedupeKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var now = DateTime.UtcNow;
        var imported = 0;

        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            var rowNumber = i + 1;   // 1-based, header included — what the admin sees

            if (TabularTemplate.IsExampleRow(map, row, columns))
            {
                result.CountSkipped();
                continue;
            }

            var email = map.Cell(row, "employeeEmail");
            var name = map.Cell(row, "employeeName");
            var (employeeId, ambiguous) = employees.Resolve(email, name);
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

            var title = TabularCell.Text(map.Cell(row, "title"), 200);
            if (title is null)
            {
                result.Fail(rowNumber, "Title is required.");
                continue;
            }

            var category = TabularCell.Enum<ClaimCategory>(map.Cell(row, "category"));
            if (category is null)
            {
                result.Fail(rowNumber,
                    $"Category must be one of: {string.Join(", ", Enum.GetNames<ClaimCategory>())}.");
                continue;
            }

            var amount = TabularCell.Money(map.Cell(row, "amount"));
            if (amount is null || amount <= 0)
            {
                result.Fail(rowNumber, "Amount must be a number greater than zero.");
                continue;
            }

            var spentOn = TabularCell.Date(map.Cell(row, "spentOn"));
            if (spentOn is null)
            {
                result.Fail(rowNumber, "Spent On must be a date, e.g. 2026-01-15.");
                continue;
            }

            var statusCell = map.Cell(row, "status");
            // Blank means "this already happened and was settled" — the whole
            // point of a history import. A typo, though, must not silently
            // become APPROVED.
            var status = TabularCell.IsBlank(statusCell)
                ? ClaimStatus.APPROVED
                : TabularCell.Enum<ClaimStatus>(statusCell);
            if (status is null)
            {
                result.Fail(rowNumber,
                    $"Status must be one of: {string.Join(", ", Enum.GetNames<ClaimStatus>())}.");
                continue;
            }

            var claimType = TabularCell.Enum<ClaimType>(map.Cell(row, "claimType")) ?? ClaimType.EXPENSE;
            var paymentType = TabularCell.Enum<PaymentType>(map.Cell(row, "paymentType")) ?? PaymentType.PERSONAL;

            string? chartOfAccountId = null;
            var accountCode = map.Cell(row, "accountCode");
            if (!TabularCell.IsBlank(accountCode))
            {
                if (!accountIdsByCode.TryGetValue(accountCode.Trim(), out var accountId))
                {
                    result.Fail(rowNumber, $"No chart of account has the code '{accountCode.Trim()}'.");
                    continue;
                }
                chartOfAccountId = accountId;
            }

            var suppliedNumber = TabularCell.Text(map.Cell(row, "claimNumber"), 40);

            // Two dedupe routes. An explicit Claim # is exact, so honour it; with
            // none, fall back to "same person, same day, same amount, same
            // title" — which is what a duplicated spreadsheet row looks like.
            if (suppliedNumber is not null && seenNumbers.Contains(suppliedNumber))
            {
                result.CountSkipped();
                continue;
            }

            var key = DedupeKey(employeeId, spentOn.Value, amount.Value, title);
            if (suppliedNumber is null && seenKeys.Contains(key))
            {
                result.CountSkipped();
                continue;
            }

            var claim = new Claim
            {
                ClaimNumber = suppliedNumber ?? GenerateClaimNumber(),
                Title = title,
                Description = TabularCell.Text(map.Cell(row, "description")) ?? string.Empty,
                Category = category.Value,
                Amount = decimal.Round(amount.Value, 2, MidpointRounding.AwayFromZero),
                Currency = (TabularCell.Text(map.Cell(row, "currency"), 3) ?? "MYR").ToUpperInvariant(),
                SpentAt = spentOn.Value,
                SubmittedAt = spentOn.Value,
                Status = status.Value,
                // Imported rows are historical: parking them at step 0 while
                // APPROVED is harmless (the chain is only read while PENDING),
                // and an imported PENDING row correctly starts at the first step.
                CurrentStep = 0,
                ClaimType = claimType,
                PaymentType = paymentType,
                EmployeeId = employeeId,
                ChartOfAccountId = chartOfAccountId,
                ReviewNotes = TabularCell.Text(map.Cell(row, "reviewNotes")),
                CreatedAt = now,
                UpdatedAt = now,
            };

            await _repo.AddAsync(claim);

            seenNumbers.Add(claim.ClaimNumber);
            seenKeys.Add(key);
            result.CountImported();
            imported++;
        }

        if (imported > 0) await NotifyImportAsync(employees);
        return result;
    }

    private static bool Matches(Claim claim, ClaimsExportQueryDto query, bool bySubmitted)
    {
        var when = (bySubmitted ? claim.SubmittedAt : claim.SpentAt).Date;
        if (query.From is { } from && when < from.Date) return false;
        if (query.To is { } to && when > to.Date) return false;
        if (query.Status is { } status && claim.Status != status) return false;
        if (query.PaymentType is { } paymentType && claim.PaymentType != paymentType) return false;
        if (!string.IsNullOrWhiteSpace(query.EmployeeId) && claim.EmployeeId != query.EmployeeId) return false;
        if (!string.IsNullOrWhiteSpace(query.ProjectId) && claim.ProjectId != query.ProjectId) return false;
        return true;
    }

    // The range goes in the filename so a downloads folder full of these stays
    // readable instead of being claims-summary(3).xlsx.
    private static string ExportFileName(ClaimsExportQueryDto query)
    {
        if (query.From is { } from && query.To is { } to)
            return $"claims-summary-{from:yyyy-MM-dd}-to-{to:yyyy-MM-dd}";
        return $"claims-summary-{DateTime.UtcNow:yyyy-MM-dd}";
    }

    private static string DedupeKey(Claim claim) =>
        DedupeKey(claim.EmployeeId, claim.SpentAt, claim.Amount, claim.Title);

    private static string DedupeKey(string employeeId, DateTime spentAt, decimal amount, string title) =>
        string.Join('|', employeeId, spentAt.ToString("yyyy-MM-dd"), amount.ToString("0.00"), title.Trim());

    // One nudge for the whole import, not one per row: a 500-row migration
    // shouldn't push 500 events at everyone's browser. Every member is a target
    // because an import can touch anybody's list — the client re-reads through
    // /claims, so nobody learns anything they couldn't already see.
    private async Task NotifyImportAsync(EmployeeRowIndex employees)
    {
        var organizationId = _currentUser.OrganizationId;
        if (string.IsNullOrEmpty(organizationId)) return;

        await _realtime.PublishAsync(
            organizationId,
            employees.Members.Select(m => (string?)m.Id),
            RealtimeEventDto.For(RealtimeScope.CLAIMS, RealtimeAction.SUBMITTED));
    }

    // Live nudge for one claim. Targets are derived from the claim's CURRENT
    // state: whoever must act on it now (empty once it's approved or rejected)
    // plus, optionally, the person who filed it.
    //
    // Note this pushes only an id and a scope, never the claim — the client
    // re-reads through /claims, which already enforces who may see what.
    //
    // `notifyApprovers` forces the approver fan-out for the terminal states
    // (rejected, deleted), where the PENDING check would otherwise conclude
    // there is nobody left to tell — but a peer approver at the same step still
    // needs the row to leave their queue.
    private async Task NotifyAsync(
        Claim claim, RealtimeAction action, bool notifyClaimant, bool notifyApprovers = false)
    {
        var targets = new List<string?>();
        if (notifyClaimant) targets.Add(claim.EmployeeId);

        var approvers = notifyApprovers || claim.Status == ClaimStatus.PENDING
            ? await _router.CurrentApproversAsync(Module, claim.EmployeeId, claim.CurrentStep, claim.ProjectId)
            : [];
        targets.AddRange(approvers);

        await _realtime.PublishAsync(
            claim.OrganizationId,
            targets,
            RealtimeEventDto.For(RealtimeScope.CLAIMS, action, claim.Id));

        // The team's action chat hears final decisions, not each step of a chain.
        if (_teamChat is not null
            && ((action == RealtimeAction.APPROVED && claim.Status == ClaimStatus.APPROVED)
                || (action == RealtimeAction.REJECTED && claim.Status == ClaimStatus.REJECTED)))
        {
            await _teamChat.ClaimDecidedAsync(
                claim.OrganizationId, claim.EmployeeId, claim.Title, claim.Currency, claim.Amount,
                approved: action == RealtimeAction.APPROVED);
        }

        // Persisted in-app notification, on top of the ephemeral SSE nudge above.
        // Only the two "needs someone's attention" moments get one — UPDATED and
        // DELETED are noisier than they're worth in a bell.
        switch (action)
        {
            case RealtimeAction.SUBMITTED:
                foreach (var reviewerId in approvers)
                {
                    if (string.IsNullOrEmpty(reviewerId)) continue;
                    await _notifications.NotifyAsync(
                        claim.OrganizationId, reviewerId, NotificationType.CLAIM_SUBMITTED,
                        "New claim to review",
                        $"A claim for {claim.Currency} {claim.Amount:0.00} (\"{claim.Title}\") needs your review.",
                        "/claims");
                }
                break;

            case RealtimeAction.APPROVED or RealtimeAction.REJECTED when notifyClaimant:
            {
                var title = action == RealtimeAction.APPROVED ? "Claim approved" : "Claim rejected";
                await _notifications.NotifyAsync(
                    claim.OrganizationId, claim.EmployeeId, NotificationType.CLAIM_REVIEWED,
                    title,
                    action == RealtimeAction.APPROVED
                        ? $"Your claim \"{claim.Title}\" was approved."
                        : $"Your claim \"{claim.Title}\" was rejected.{(string.IsNullOrEmpty(claim.ReviewNotes) ? "" : $" Reason: {claim.ReviewNotes}")}",
                    "/claims");
                break;
            }
        }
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
        var stuck = 0;
        var pending = (await _repo.GetAllAsync()).Where(c => c.Status == ClaimStatus.PENDING).ToList();

        // One batch, not one chain rebuild per claim. This runs over EVERY
        // pending claim in the org, so it was the worst of the loops.
        var approversByKey = await _router.CurrentApproversForManyAsync(
            Module,
            pending.Select(c => (c.EmployeeId, c.ProjectId, c.CurrentStep)).ToList());

        foreach (var claim in pending)
        {
            var approvers = approversByKey.GetValueOrDefault(
                (claim.EmployeeId, claim.ProjectId, claim.CurrentStep), []);
            if (approvers.Count > 0) continue;

            stuck++;
            if (!apply) continue;

            claim.Status = ClaimStatus.APPROVED;
            ClaimApprovalTrail.Append(claim, ClaimDecisions.AutoApproved, DateTime.UtcNow);
            claim.UpdatedAt = DateTime.UtcNow;
            await _repo.UpdateAsync(claim);
        }

        return stuck;
    }

    public async Task<IReadOnlyList<OrgApprovalDigestEntryDto>> GetOrgApprovalDigestAsync()
    {
        var countByKey = new Dictionary<(string ReviewerId, string OrganizationId), int>();
        var pending = (await _repo.GetAllAsync()).Where(c => c.Status == ClaimStatus.PENDING).ToList();

        // Note this one resolves WITHOUT a project id, unlike the reconcile
        // above — the digest counts what is waiting on each reviewer overall.
        var approversByKey = await _router.CurrentApproversForManyAsync(
            Module,
            pending.Select(c => (c.EmployeeId, (string?)null, c.CurrentStep)).ToList());

        foreach (var claim in pending)
        {
            var approvers = approversByKey.GetValueOrDefault(
                (claim.EmployeeId, null, claim.CurrentStep), []);
            foreach (var reviewerId in approvers)
            {
                var key = (reviewerId, claim.OrganizationId);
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

    // ---- Settings ----

    public async Task<ClaimSettingsDto> GetSettingsAsync()
    {
        var org = await _organizations.GetByIdAsync(_currentUser.OrganizationId ?? string.Empty);

        // Range-checked, not null-checked: ClaimRunCutoffDay is a non-nullable
        // int, so `org?.Day ?? Default` hands back 0 for a row that holds 0 —
        // the ?? never fires. And 0 would mean "the run closed on the 1st",
        // which is the exact failure the 1-28 cap exists to prevent.
        var day = org?.ClaimRunCutoffDay ?? 0;

        return new ClaimSettingsDto
        {
            ClaimRunCutoffDay = day is >= 1 and <= 28 ? day : DefaultClaimRunCutoffDay,
            SettlementRoute =
                Enum.TryParse<ClaimSettlement>(org?.ClaimSettlementRoute, out var route)
                    ? route
                    : ClaimSettlement.XERO_BILL,
            XeroBillStage =
                Enum.TryParse<XeroBillStatus>(org?.XeroBillStage, out var stage)
                    ? stage
                    : XeroBillStatus.AwaitingPayment,
        };
    }

    public async Task<ClaimSettingsDto?> UpdateSettingsAsync(UpdateClaimSettingsDto dto)
    {
        var org = await _organizations.SetClaimSettingsAsync(
            _currentUser.OrganizationId ?? string.Empty,
            dto.ClaimRunCutoffDay,
            dto.SettlementRoute,
            dto.XeroBillStage);

        if (org is null) return null;

        return new ClaimSettingsDto
        {
            ClaimRunCutoffDay = org.ClaimRunCutoffDay,
            SettlementRoute =
                Enum.TryParse<ClaimSettlement>(org.ClaimSettlementRoute, out var route)
                    ? route
                    : ClaimSettlement.XERO_BILL,
            XeroBillStage =
                Enum.TryParse<XeroBillStatus>(org.XeroBillStage, out var stage)
                    ? stage
                    : XeroBillStatus.AwaitingPayment,
        };
    }


    // PAYROLL settlement is the deliberate route out of Xero: SettleAsync
    // early-returns for it, so these claims are waiting on pay day and nothing
    // else. APPROVED is terminal in this app (there is no separate REVIEWED
    // state), so it is the only status that means "cleared its chain".
    public async Task<IReadOnlyList<Claim>> GetPayrollReimbursableAsync() =>
        (await _repo.GetAllAsync())
            .Where(c => c.Settlement == ClaimSettlement.PAYROLL
                     && c.Status == ClaimStatus.APPROVED
                     && c.PaymentType == PaymentType.PERSONAL)
            .ToList();

    // The v1 rule: anything approved, paid out of the employee's pocket and not
    // yet billed in Xero. The route it was stamped with does not matter here —
    // attaching re-routes it (RouteToPayrollAsync).
    public async Task<IReadOnlyList<Claim>> GetPayrollAttachableAsync() =>
        (await _repo.GetAllAsync())
            .Where(c => c.Status == ClaimStatus.APPROVED
                     && c.PaymentType == PaymentType.PERSONAL
                     && string.IsNullOrWhiteSpace(c.XeroBillId))
            .ToList();

    public async Task RouteToPayrollAsync(string claimId)
    {
        var claim = await _repo.GetByIdAsync(claimId);
        if (claim is null || !string.IsNullOrWhiteSpace(claim.XeroBillId)) return;
        if (claim.Settlement == ClaimSettlement.PAYROLL) return;
        // Company money was never out of anyone's pocket — nothing to reimburse.
        if (claim.PaymentType == PaymentType.COMPANY) return;

        claim.Settlement = ClaimSettlement.PAYROLL;

        // It is no longer headed for Xero, so a failed earlier attempt is not a
        // problem to retry any more — leaving ERROR up would offer a Retry that
        // SyncToXeroAsync would only refuse.
        claim.XeroSyncStatus = XeroSyncStatus.NOT_SYNCED;
        claim.XeroSyncError = null;
        claim.UpdatedAt = DateTime.UtcNow;
        await _repo.UpdateAsync(claim);
    }

    public async Task RouteToDefaultSettlementAsync(string claimId)
    {
        var claim = await _repo.GetByIdAsync(claimId);
        if (claim is null || !string.IsNullOrWhiteSpace(claim.XeroBillId)) return;

        var route = await SettlementForAsync(claim.PaymentType);
        if (claim.Settlement == route) return;

        // Not billed automatically: SettleAsync only runs on approval. The claim
        // simply shows up as unsynced in the admin table again, where Sync
        // bills it once the admin decides to.
        claim.Settlement = route;
        claim.UpdatedAt = DateTime.UtcNow;
        await _repo.UpdateAsync(claim);
    }

    // The route a claim takes under the org's setting. The Payroll route is
    // about REIMBURSING someone, which only an own-money claim needs: company
    // money already left a company account, so under Payroll it goes to Xero
    // as Spend Money (XERO_BILL, which SyncToXeroAsync turns into a spend for
    // a COMPANY claim) — when there is a Xero to go to. Without one it goes
    // nowhere (NONE), rather than waiting forever as "not in Xero yet". "Don't
    // send anywhere" applies to both kinds.
    public static ClaimSettlement SettlementFor(
        PaymentType payment, ClaimSettlement orgRoute, bool xeroConnected = true) =>
        payment == PaymentType.COMPANY && orgRoute == ClaimSettlement.PAYROLL
            ? xeroConnected ? ClaimSettlement.XERO_BILL : ClaimSettlement.NONE
            : orgRoute;

    private async Task<ClaimSettlement> SettlementForAsync(PaymentType payment)
    {
        var route = (await GetSettingsAsync()).SettlementRoute;
        // Only this case depends on Xero, so only it asks.
        var xero = payment == PaymentType.COMPANY && route == ClaimSettlement.PAYROLL
                   && await _xero.IsConnectedAsync();
        return SettlementFor(payment, route, xero);
    }

    public async Task<TabularExportResult> ExportPayrollReimbursementsAsync(
        TabularFormat format, string? month)
    {
        var cutoffDay = (await GetSettingsAsync()).ClaimRunCutoffDay;
        var run = ClaimRunWindow.For(month, cutoffDay, DateTime.UtcNow);

        var claims = (await GetPayrollReimbursableAsync())
            .Where(c => c.SubmittedAt >= run.From && c.SubmittedAt < run.To)
            .ToList();

        var employees = await _employees.GetSnapshotAsync();
        var caption =
            $"Approved out-of-pocket claims routed to payroll · submitted {TabularSheet.Date(run.From)} "
            + $"to {TabularSheet.Date(run.To.AddDays(-1))} · cutoff day {cutoffDay}";

        var sheet = ClaimsSummarySheet.BuildPayrollReimbursements(
            claims, employees, run.Label, caption);

        var fileName = $"payroll-reimbursements-{run.Label}";

        if (format == TabularFormat.Pdf)
        {
            return TabularExportResult.From(
                sheet, format, fileName,
                new TabularPdfHeader(await OrganizationNameAsync(), "Payroll Reimbursements"));
        }

        return TabularExportResult.From(sheet, format, fileName);
    }

    // The org's default currency, which every claim is denominated in. Falls back
    // to MYR rather than to a blank, since Xero rejects a bill with no currency
    // just as firmly as one in a currency the org has not subscribed to.
    private async Task<string> OrganizationCurrencyAsync()
    {
        var org = await _organizations.GetByIdAsync(_currentUser.OrganizationId ?? string.Empty);
        var code = org?.DefaultCurrency;
        return string.IsNullOrWhiteSpace(code) ? "MYR" : code.Trim().ToUpperInvariant();
    }

    // Which Xero tracking option this claim's project was synced from, so the
    // bill carries the project as a tracking tag — the same thing the previous
    // system did. Null for a claim with no project, or one on a hand-made or
    // Xero Projects-API project, which have no tracking option to tag with.
    private async Task<string?> ProjectTrackingOptionIdAsync(Claim claim) =>
        string.IsNullOrEmpty(claim.ProjectId)
            ? null
            : (await _projects.GetByIdAsync(claim.ProjectId))?.XeroTrackingOptionId;

    // Acts on the payout route the moment a claim is approved, so an admin never
    // has to press anything for a claim that cleared its chain.
    //
    // Deliberately cannot fail the approval. The supervisor's decision is made
    // and recorded; Xero being down, unconnected or refusing the bill is an
    // accounting problem to fix afterwards, not a reason to un-approve someone's
    // reimbursement. Failures land on the claim as XeroSyncStatus.ERROR with the
    // reason, which the admin table surfaces with a Retry.
    private async Task<Claim> SettleAsync(Claim claim)
    {
        // PAYROLL pushes nowhere — the payroll reimbursement export collects it.
        // NONE pushes nowhere at all — the company reimburses it outside the app.
        if (claim.Settlement != ClaimSettlement.XERO_BILL) return claim;

        // Already billed (a re-approval, or an import that arrived synced).
        if (!string.IsNullOrWhiteSpace(claim.XeroBillId)) return claim;

        try
        {
            // Not connected is NOT an error state: marking every approved claim
            // ERROR because the org has not set Xero up yet would bury the real
            // failures. Left NOT_SYNCED, so connecting Xero and syncing picks
            // them all up.
            if (!await _xero.IsConnectedAsync()) return claim;

            var result = await SyncToXeroAsync(claim.Id);   // stage comes from the org setting
            return result.Claim ?? claim;
        }
        catch (Exception)
        {
            // SyncToXeroAsync records Xero's own refusals on the claim itself;
            // this catch is for the unexpected (network, token refresh) so an
            // approval can never be lost to it.
            return claim;
        }
    }

    // Best available human label for a user id: directory name, else email,
    // else the raw id so a row is never blank.
    private static string PersonLabel(EmployeeRowIndex directory, string userId)
    {
        var name = directory.NameOf(userId);
        if (!string.IsNullOrWhiteSpace(name)) return name;

        var email = directory.EmailOf(userId);
        return string.IsNullOrWhiteSpace(email) ? userId : email;
    }

    // The approver's name (or email) for the trail; null rather than an id,
    // which would mean nothing to whoever reads it in Xero.
    private static string? ApproverName(EmployeeRowIndex directory, string userId) =>
        Clean(directory.NameOf(userId)) ?? Clean(directory.EmailOf(userId));

    private static string GenerateClaimNumber() =>
        $"CLM-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString()[..6].ToUpperInvariant()}";

    private async Task<PreparedClaimValues> PrepareClaimValuesAsync(CreateClaimDto dto, string employeeId)
    {
        if (string.IsNullOrWhiteSpace(dto.ChartOfAccountId))
            throw new ClaimValidationException("Select the chart of account for this claim.", nameof(dto.ChartOfAccountId));

        if (dto.PaymentType == PaymentType.COMPANY)
        {
            if (string.IsNullOrWhiteSpace(dto.PayViaAccountId))
                throw new ClaimValidationException("Select the company bank account that paid for this claim.", nameof(dto.PayViaAccountId));
        }

        // Every expense needs its receipt and where it was spent, whoever paid,
        // on an edit as well as a new claim. A trip has neither: its route
        // screenshot stays optional, and only a company-paid one names a payee
        // (Xero's Spend Money contact).
        if (dto.ClaimType == ClaimType.EXPENSE && string.IsNullOrWhiteSpace(dto.ReceiptUrl))
            throw new ClaimValidationException("Attach the main receipt for this claim.", nameof(dto.ReceiptUrl));

        if ((dto.ClaimType == ClaimType.EXPENSE || dto.PaymentType == PaymentType.COMPANY)
            && string.IsNullOrWhiteSpace(dto.SpendingAt))
            throw new ClaimValidationException("Enter where the money was spent (the merchant or vendor).", nameof(dto.SpendingAt));

        // A claim's project decides which team approves it and which site it is
        // costed to, so it has to be one of the claimant's own. Attendance
        // refuses a clock-in for the same reason; without this, the rule held
        // only for people using our own form.
        //
        // Required for anyone who HAS a project, and only for them: an employee
        // on no team has nothing to pick, and demanding one would lock them out
        // of claiming entirely. The form hides the field for exactly those
        // people. Same rule as the previous system.
        var mine = await _teams.GetProjectIdsForMemberAsync(employeeId);
        if (string.IsNullOrWhiteSpace(dto.ProjectId))
        {
            if (mine.Count > 0)
                throw new ClaimValidationException(
                    "Pick the project this claim belongs to.",
                    nameof(dto.ProjectId));
        }
        else if (!mine.Contains(dto.ProjectId))
        {
            throw new ClaimValidationException(
                "You're not assigned to that project. Pick one of your own, or ask an admin to add you to its team.",
                nameof(dto.ProjectId));
        }

        var account = await _accounts.GetByIdAsync(dto.ChartOfAccountId);
        // A liability is a payroll payable, never something spent against —
        // refused by type, not only by its selectable flag.
        if (account is null || account.IsArchived || ChartOfAccountTypes.IsLiability(account.Type))
            throw new ClaimValidationException("Please choose one of the enabled chart of account options.", nameof(dto.ChartOfAccountId));

        if (dto.ClaimType == ClaimType.MILEAGE && !account.AllowMileageClaim)
            throw new ClaimValidationException("Select an account configured for mileage claims.", nameof(dto.ChartOfAccountId));

        // A ticked BANK is selectable too — as a paid-from account, never as
        // what the expense is coded to.
        if (dto.ClaimType == ClaimType.EXPENSE && (!account.IsSelectable || account.Type == "BANK"))
            throw new ClaimValidationException("Select an enabled chart of account option.", nameof(dto.ChartOfAccountId));

        string? payViaAccountId = null;
        if (dto.PaymentType == PaymentType.COMPANY)
        {
            var bankAccount = await _accounts.GetByIdAsync(dto.PayViaAccountId!);
            // Only the banks the admin ticked, as in the previous system's
            // isBankAccount: an org with a card per employee does not want every
            // one of them offered to everybody.
            if (bankAccount is null || bankAccount.IsArchived || bankAccount.Type != "BANK" || !bankAccount.IsSelectable)
            {
                throw new ClaimValidationException(
                    "Select a bank account enabled by your admin for company-money claims.",
                    nameof(dto.PayViaAccountId));
            }

            payViaAccountId = bankAccount.Id;
        }

        decimal amount;
        decimal? distance = null;
        string? mileageOriginAddress = null;
        string? mileageDestinationAddress = null;
        decimal? mileageRateUsed = null;
        MileageUnit? mileageUnitUsed = null;

        if (dto.ClaimType == ClaimType.MILEAGE)
        {
            if (dto.Distance is null || dto.Distance <= 0)
                throw new ClaimValidationException("Distance must be greater than zero.", nameof(dto.Distance));

            if (string.IsNullOrWhiteSpace(dto.MileageOriginAddress))
                throw new ClaimValidationException("Enter the trip origin.", nameof(dto.MileageOriginAddress));

            if (string.IsNullOrWhiteSpace(dto.MileageDestinationAddress))
                throw new ClaimValidationException("Enter the trip destination.", nameof(dto.MileageDestinationAddress));

            var orgId = _currentUser.OrganizationId;
            if (string.IsNullOrEmpty(orgId))
                throw new ClaimValidationException("Your account is not assigned to an organization yet.");

            var org = await _organizations.GetByIdAsync(orgId);
            if (org is null)
                throw new ClaimValidationException("Your organization settings could not be found.");

            var resolvedRate = ResolveMileageRate(account.MileageRate, org.DefaultMileageRate);
            if (resolvedRate is null)
            {
                throw new ClaimValidationException(
                    "Mileage rate is not configured. Ask your admin to set the rate in Mileage claim settings.",
                    nameof(dto.ChartOfAccountId));
            }

            amount = ComputeMileageAmount(dto.Distance.Value, resolvedRate.Value);
            if (amount <= 0)
                throw new ClaimValidationException("Mileage amount must be greater than zero.", nameof(dto.Distance));

            distance = decimal.Round(dto.Distance.Value, 2, MidpointRounding.AwayFromZero);
            mileageOriginAddress = dto.MileageOriginAddress.Trim();
            mileageDestinationAddress = dto.MileageDestinationAddress.Trim();
            mileageRateUsed = decimal.Round(resolvedRate.Value, 4, MidpointRounding.AwayFromZero);
            mileageUnitUsed = org.MileageUnit;
        }
        else
        {
            if (dto.Amount is null || dto.Amount <= 0)
                throw new ClaimValidationException("Amount must be greater than zero.", nameof(dto.Amount));

            amount = dto.Amount.Value;
        }

        var exceedsLimit = account.LimitAmount is decimal limit && amount > limit;
        return new PreparedClaimValues(
            amount,
            exceedsLimit,
            payViaAccountId,
            distance,
            mileageOriginAddress,
            mileageDestinationAddress,
            mileageRateUsed,
            mileageUnitUsed);
    }

    private static decimal? ResolveMileageRate(decimal? accountRate, decimal orgDefaultRate)
    {
        if (accountRate is decimal account && account > 0) return account;
        return orgDefaultRate > 0 ? orgDefaultRate : null;
    }

    private static decimal ComputeMileageAmount(decimal distance, decimal rate) =>
        decimal.Round(distance * rate, 2, MidpointRounding.AwayFromZero);

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static List<string> NormalizeSupportingDocuments(CreateClaimDto dto)
    {
        var urls = new List<string>();

        if (dto.SupportingDocumentUrls is not null)
        {
            urls.AddRange(dto.SupportingDocumentUrls
                .Where(url => !string.IsNullOrWhiteSpace(url))
                .Select(url => url.Trim()));
        }

        urls = urls.Distinct(StringComparer.Ordinal).ToList();
        if (urls.Count > 10)
            throw new ClaimValidationException("Attach no more than 10 supporting documents.", nameof(dto.SupportingDocumentUrls));

        if (urls.Any(url => !url.StartsWith("/claims/receipts/", StringComparison.Ordinal)) ||
            (!string.IsNullOrWhiteSpace(dto.ReceiptUrl) &&
             !dto.ReceiptUrl.Trim().StartsWith("/claims/receipts/", StringComparison.Ordinal)))
            throw new ClaimValidationException("Uploaded document URL is invalid.", nameof(dto.SupportingDocumentUrls));

        return urls;
    }

    // Loads the claim and checks the caller may act at its current step. Returns
    // an error result (to return as-is) on any failure; otherwise the claim.
    private async Task<(Claim? Claim, ClaimStatusTransitionResult? Error)> AuthorizeAsync(
        string id, string approverId)
    {
        var claim = await _repo.GetByIdAsync(id);
        if (claim is null)
            return (null, new ClaimStatusTransitionResult(false, false, null));

        // Only the current-step approver may act (by team seat); others are
        // treated as not-found so the claim stays hidden.
        var approvers = await _router.CurrentApproversAsync(Module, claim.EmployeeId, claim.CurrentStep, claim.ProjectId);
        if (!approvers.Contains(approverId))
            return (null, new ClaimStatusTransitionResult(false, false, null));

        if (claim.Status != ClaimStatus.PENDING)
            return (claim, new ClaimStatusTransitionResult(true, false, claim,
                "Only pending claims can be approved or rejected."));

        return (claim, null);
    }

    public async Task<IReadOnlyList<Claim>> GetAllForOrgAsync(string? approverId = null)
    {
        var claims = await _repo.GetAllAsync();
        if (approverId is null) return claims;

        var directory = await _employees.GetSnapshotAsync();

        var approversByKey = await _router.CurrentApproversForManyAsync(
            Module,
            claims
                .Where(c => c.Status == ClaimStatus.PENDING)
                .Select(c => (c.EmployeeId, c.ProjectId, c.CurrentStep))
                .ToList());

        foreach (var claim in claims)
        {
            claim.EmployeeEmail = directory.EmailOf(claim.EmployeeId);
            // On screen, so with the nickname ("Ahmad (Mat)") — EmployeeName
            // is display-only (NotMapped); the claims files keep NameOf.
            claim.EmployeeName = string.IsNullOrWhiteSpace(directory.DisplayNameOf(claim.EmployeeId))
                ? null
                : directory.DisplayNameOf(claim.EmployeeId).Trim();
            if (claim.Status != ClaimStatus.PENDING) continue;

            var approvers = approversByKey.GetValueOrDefault(
                (claim.EmployeeId, claim.ProjectId, claim.CurrentStep), []);

            claim.CanAct = approvers.Contains(approverId);
            claim.AwaitingApprovers = claim.CanAct
                ? []
                : approvers.Select(id => PersonLabel(directory, id)).ToList();
        }

        return claims;
    }
}

// Final values after claim rules are validated and calculated, ready to copy
// onto the Claim entity for saving.
internal sealed record PreparedClaimValues(
    decimal Amount,
    bool ExceedsLimit,
    string? PayViaAccountId,
    decimal? Distance,
    string? MileageOriginAddress,
    string? MileageDestinationAddress,
    decimal? MileageRateUsed,
    MileageUnit? MileageUnitUsed);
