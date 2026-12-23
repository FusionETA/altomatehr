using System.Globalization;
using System.Text.Json;
using AltomateHR.Api.Modules.Claims.Entities;

namespace AltomateHR.Api.Modules.Claims;

public static class ClaimDecisions
{
    public const string Approved = "APPROVED";
    public const string Rejected = "REJECTED";

    // Nobody to ask: no approver when it was filed, or none left later on.
    public const string AutoApproved = "AUTO_APPROVED";
}

// One decision on a claim. The approver's name is COPIED, not looked up later:
// the trail has to still say who decided after they are renamed or leave.
public sealed record ClaimApprovalEntry(
    int Step,
    string? ApproverId,
    string? ApproverName,
    string Decision,
    DateTime DecidedAt,
    string? Notes = null);

// Who decided a claim at each step (Claim.Approvals), and the words that go in
// the bill's History & Notes in Xero. Pure: no database, no clock.
public static class ClaimApprovalTrail
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Xero's API spec gives no maximum for a note, so each is kept short and a
    // long chain takes more than one.
    public const int MaxNoteLength = 250;

    // Unreadable reads as empty: a damaged trail must not stop a claim being
    // approved or paid.
    public static List<ClaimApprovalEntry> Read(Claim claim)
    {
        if (string.IsNullOrWhiteSpace(claim.Approvals)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<ClaimApprovalEntry>>(claim.Approvals, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // Call BEFORE the claim moves on, so the entry carries the step decided.
    public static void Append(
        Claim claim, string decision, DateTime decidedAt,
        string? approverId = null, string? approverName = null, string? notes = null)
    {
        var trail = Read(claim);
        trail.Add(new ClaimApprovalEntry(
            claim.CurrentStep, approverId, approverName, decision, decidedAt, notes));
        claim.Approvals = JsonSerializer.Serialize(trail, Json);
    }

    // The notes for an approved claim, in the order to post them. A step decided
    // before AltomateHR kept approvers (or an imported claim) says so: an
    // accountant must never read a missing name as nobody having approved.
    public static IReadOnlyList<string> XeroNotes(Claim claim, string submittedBy)
    {
        var trail = Read(claim);
        var steps = claim.CurrentStep + 1;

        var sentences = new List<string>
        {
            $"AltomateHR claim {claim.ClaimNumber}, submitted by {submittedBy} on {Day(claim.SubmittedAt)}.",
        };

        for (var step = 0; step < steps; step++)
        {
            var label = steps > 1 ? $"Step {step + 1}: a" : "A";
            var decided = trail
                .Where(e => e.Step == step && e.Decision != ClaimDecisions.Rejected)
                .ToList();

            if (decided.Count == 0)
            {
                sentences.Add($"{label}pprover not recorded.");
                continue;
            }

            // One line per step: a repeat for the same step is the same decision.
            var entry = decided[^1];
            sentences.Add(entry.Decision == ClaimDecisions.AutoApproved
                ? $"{label}pproved automatically on {Moment(entry.DecidedAt)}, as there was no approver to ask."
                : $"{label}pproved by {entry.ApproverName ?? "an approver no longer on file"} on {Moment(entry.DecidedAt)}.");
        }

        return Pack(sentences);
    }

    private static List<string> Pack(IEnumerable<string> sentences)
    {
        var notes = new List<string>();
        foreach (var sentence in sentences)
        {
            var text = sentence.Length <= MaxNoteLength ? sentence : sentence[..(MaxNoteLength - 1)] + "…";
            if (notes.Count > 0 && notes[^1].Length + 1 + text.Length <= MaxNoteLength)
                notes[^1] += " " + text;
            else
                notes.Add(text);
        }
        return notes;
    }

    // Stored in UTC, read by people in Malaysia.
    private static string Day(DateTime utc) =>
        utc.AddHours(8).ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    private static string Moment(DateTime utc) =>
        utc.AddHours(8).ToString("d MMM yyyy, h:mm tt", CultureInfo.InvariantCulture);
}
