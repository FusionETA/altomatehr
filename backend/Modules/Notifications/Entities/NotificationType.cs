namespace AltomateHR.Api.Modules.Notifications.Entities;

// What triggered the notification. Deliberately named after the domain event,
// not the surface, so the bell can render a per-type icon later without
// re-deriving it from title text. Mirrors the real app's NotificationType enum
// (globe-engineering-claim's Prisma schema) plus LEAVE_* for this sandbox's
// Leave module, which the reference app doesn't have yet.
public enum NotificationType
{
    CLAIM_SUBMITTED,
    CLAIM_REVIEWED,
    LEAVE_SUBMITTED,
    LEAVE_REVIEWED,
    ATTENDANCE_APPROVAL,
    OVERTIME_SUBMITTED,
    OVERTIME_REVIEWED,

    // The once-daily cross-module pending-approval summary (Claims + Leave +
    // Attendance + Overtime combined) — see Modules/Approvals/ApprovalDigestService.
    // Not tagged as any one module's type since it always spans all four.
    APPROVAL_DIGEST,

    // Sent by an external partner app (e.g. AppraisifyAlt) via POST
    // /partner/notifications. Deliberately generic: the partner supplies its
    // own title/body directly rather than us templating one per business
    // event, since the partner spec carries no event-type field.
    PARTNER_MESSAGE,

    // A foreign worker's work permit or passport expires soon, today, or has
    // expired — to the person and to the admins chosen in Settings →
    // Notifications. See Modules/DocumentExpiry.
    DOCUMENT_EXPIRY,

    // A message an admin sent to a group of staff through FAH. See
    // Modules/Announcements; the row's AnnouncementId links it back.
    ANNOUNCEMENT,
}
