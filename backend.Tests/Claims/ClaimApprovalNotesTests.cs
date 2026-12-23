using AltomateHR.Api.Modules.Claims;
using AltomateHR.Api.Modules.Claims.Entities;
using AltomateHR.Api.Modules.Employees;
using AltomateHR.Api.Modules.Xero;
using AltomateHR.Api.Tests.Support;
using static AltomateHR.Api.Tests.Claims.ClaimsTestFactory;

namespace AltomateHR.Api.Tests.Claims;

// Who approved a claim is kept on the claim, and written into the History &
// Notes of the bill or spend it becomes in Xero.
public class ClaimApprovalNotesTests
{
    private static readonly FakeEmployeeDirectory People = new(
        new EmployeeIdentity("usr-emp", "ahmad@x.com", "Ahmad Ali", "Employee"),
        new EmployeeIdentity("usr-lead", "siti@x.com", "Siti Aminah", "Supervisor"),
        new EmployeeIdentity("usr-head", "lim@x.com", "", "Supervisor"));   // no name on file

    private static FakeApprovalRouter Chain(params string[] approvers) =>
        new(new() { ["usr-emp"] = approvers.Select(a => new List<string> { a }).ToList() });

    // 3 Dec 2026, 6:30 am in Malaysia — still 2 Dec in UTC.
    private static readonly DateTime Submitted = new(2026, 12, 2, 22, 30, 0, DateTimeKind.Utc);

    private static Claim Pending(string id = "claim-1")
    {
        var claim = NewClaim(id, "usr-emp");
        claim.SubmittedAt = Submitted;
        return claim;
    }

    [Fact]
    public async Task ApprovingAClaim_RecordsWhoAndNotesItOnTheBill()
    {
        var claim = Pending();
        var xero = new FakeXeroBillService();
        var service = CreateService([claim], router: Chain("usr-lead"), employees: People, xero: xero);

        await service.ApproveAsync("claim-1", "usr-lead");

        var entry = Assert.Single(ClaimApprovalTrail.Read(claim));
        Assert.Equal(("usr-lead", "Siti Aminah", ClaimDecisions.Approved, 0),
            (entry.ApproverId, entry.ApproverName, entry.Decision, entry.Step));

        var (objectId, target, note) = Assert.Single(xero.Notes);
        Assert.Equal("xero-bill-1", objectId);
        Assert.Equal(XeroAttachTarget.Invoice, target);
        Assert.StartsWith("AltomateHR claim CLM-claim-1, submitted by Ahmad Ali on 3 Dec 2026. "
            + "Approved by Siti Aminah on ", note);
    }

    [Fact]
    public async Task EveryStepOfTheChainIsNoted_OnceTheLastApproves()
    {
        var claim = Pending();
        var xero = new FakeXeroBillService();
        var service = CreateService(
            [claim], router: Chain("usr-lead", "usr-head"), employees: People, xero: xero);

        await service.ApproveAsync("claim-1", "usr-lead");
        Assert.Empty(xero.Notes);   // nothing is in Xero yet

        await service.ApproveAsync("claim-1", "usr-head");

        var note = string.Join(" ", xero.Notes.Select(n => n.Note));
        Assert.Contains("Step 1: approved by Siti Aminah on ", note);
        // No name on file: the email, never a raw user id.
        Assert.Contains("Step 2: approved by lim@x.com on ", note);
        Assert.DoesNotContain("not recorded", note);
    }

    [Fact]
    public async Task ABulkApprovalIsRecordedLikeASingleOne()
    {
        var first = Pending("a");
        var second = Pending("b");
        var xero = new FakeXeroBillService();
        var service = CreateService([first, second], router: Chain("usr-lead"), employees: People, xero: xero);

        await service.BulkApproveAsync(["a", "b"], "usr-lead");

        Assert.Equal(2, xero.Notes.Count);
        Assert.All(xero.Notes, n => Assert.Contains("Approved by Siti Aminah", n.Note));
    }

    [Fact]
    public async Task ACompanyPaidClaimIsNotedOnTheSpend()
    {
        var claim = Pending();
        claim.PaymentType = PaymentType.COMPANY;
        claim.PayViaAccountId = "acct-bank";
        var xero = new FakeXeroBillService();
        var service = CreateService([claim], router: Chain("usr-lead"), employees: People, xero: xero);

        await service.ApproveAsync("claim-1", "usr-lead");

        Assert.Single(xero.Spends);
        var note = Assert.Single(xero.Notes);
        Assert.Equal(("xero-spend-1", XeroAttachTarget.BankTransaction), (note.ObjectId, note.Target));
        Assert.Contains("submitted by Ahmad Ali", note.Note);
    }

    [Fact]
    public async Task ANoteXeroRefusesLeavesTheClaimSynced()
    {
        var claim = Pending();
        var xero = new FakeXeroBillService { RefuseNotes = true };
        var service = CreateService([claim], router: Chain("usr-lead"), employees: People, xero: xero);

        await service.ApproveAsync("claim-1", "usr-lead");

        Assert.Equal(1, xero.NoteAttempts);
        Assert.Equal(XeroSyncStatus.SYNCED, claim.XeroSyncStatus);
        Assert.Null(claim.XeroSyncError);
    }

    // Already in Xero: a second press must not add the note again — Xero has no
    // way to take one back.
    [Fact]
    public async Task SyncingAgainDoesNotRepeatTheNote()
    {
        var claim = Pending();
        var xero = new FakeXeroBillService();
        var service = CreateService([claim], router: Chain("usr-lead"), employees: People, xero: xero);

        await service.ApproveAsync("claim-1", "usr-lead");
        await service.SyncToXeroAsync("claim-1");

        Assert.Single(xero.Notes);
    }

    [Fact]
    public async Task ARejectionIsKeptOnTheClaimWithItsReason()
    {
        var claim = Pending();
        var service = CreateService([claim], router: Chain("usr-lead"), employees: People);

        await service.RejectAsync("claim-1", "usr-lead", "No receipt");

        var entry = Assert.Single(ClaimApprovalTrail.Read(claim));
        Assert.Equal((ClaimDecisions.Rejected, "Siti Aminah", "No receipt"),
            (entry.Decision, entry.ApproverName, entry.Notes));
    }

    // Approved before approvers were kept, or imported.
    [Fact]
    public async Task AClaimWithNoTrailSaysTheApproverWasNotRecorded()
    {
        var claim = NewClaim("old", "usr-emp", ClaimStatus.APPROVED);
        var xero = new FakeXeroBillService();
        var service = CreateService([claim], employees: People, xero: xero);

        await service.SyncToXeroAsync("old");

        Assert.EndsWith("Approver not recorded.", Assert.Single(xero.Notes).Note);
    }

    // Step 1 was approved the day before this shipped, step 2 the day after.
    [Fact]
    public void AStepDecidedBeforeTheTrailExistedIsNotSkippedSilently()
    {
        var claim = Pending();
        claim.CurrentStep = 1;
        ClaimApprovalTrail.Append(claim, ClaimDecisions.Approved, Submitted, "usr-lead", "Siti Aminah");

        Assert.Equal(
            "AltomateHR claim CLM-claim-1, submitted by Ahmad Ali on 3 Dec 2026. "
            + "Step 1: approver not recorded. Step 2: approved by Siti Aminah on 3 Dec 2026, 6:30 AM.",
            string.Join(" ", ClaimApprovalTrail.XeroNotes(claim, "Ahmad Ali")));
    }

    [Fact]
    public void AnAutomaticApprovalIsNeverPresentedAsAPersons()
    {
        var claim = Pending();
        ClaimApprovalTrail.Append(claim, ClaimDecisions.AutoApproved, Submitted);

        Assert.Contains("Approved automatically on 3 Dec 2026, 6:30 AM, as there was no approver to ask.",
            Assert.Single(ClaimApprovalTrail.XeroNotes(claim, "Ahmad Ali")));
    }

    [Fact]
    public void ALongChainIsSplitBetweenSentencesNotInsideOne()
    {
        var claim = Pending();
        for (var step = 0; step < 6; step++)
        {
            claim.CurrentStep = step;
            ClaimApprovalTrail.Append(claim, ClaimDecisions.Approved, Submitted, $"u{step}",
                $"Approver Number {step} Bin Abdul Rahman");
        }

        var notes = ClaimApprovalTrail.XeroNotes(claim, "Ahmad Ali");

        Assert.True(notes.Count > 1);
        Assert.All(notes, n => Assert.True(n.Length <= ClaimApprovalTrail.MaxNoteLength && n.EndsWith('.')));
        Assert.Contains("Step 6: approved by Approver Number 5", notes[^1]);
    }

    [Fact]
    public void ADamagedTrailReadsAsEmpty()
    {
        var claim = Pending();
        claim.Approvals = "not json";

        Assert.Empty(ClaimApprovalTrail.Read(claim));
    }
}
