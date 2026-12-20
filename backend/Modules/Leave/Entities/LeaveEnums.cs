namespace AltomateHR.Api.Modules.Leave.Entities;

// Mirrors the Prisma LeaveStatus enum. Stored as a string in the DB and
// serialized as a string in JSON.
public enum LeaveStatus
{
    PENDING,
    APPROVED,
    REJECTED,
    CANCELLED,
}

// An employee's request to cancel leave that was already approved. APPROVED
// means the chain agreed and the leave is now CANCELLED.
public enum LeaveCancellationStatus
{
    PENDING,
    APPROVED,
    REJECTED,
    WITHDRAWN,
}

// How a year's entitlement becomes available.
//   LUMP_SUM  — the whole entitlement from day one of the year.
//   PRO_RATED — EntitledDays/12 accrues each month (the monthly cron).
// Resolved narrowest-wins: LeaveEntitlement → PolicyLeaveEntitlement → LeaveType.
public enum LeaveAccrualMethod
{
    LUMP_SUM,
    PRO_RATED,
}

// Half-day leave. MORNING/AFTERNOON must start and end on the same date and
// count as 0.5 days.
public enum LeaveDuration
{
    FULL_DAY,
    MORNING,
    AFTERNOON,
}

// Where a leave type's days come from.
//   YEARLY — a set allowance each year: the type's days, a policy's days,
//            accrual and carry-forward. Every type before EARNED existed.
//   EARNED — nothing until days are granted: an approved request for days
//            (LeaveCreditRequest) or an admin adding them. Each grant is a
//            LeaveCredit with its own expiry, and leave of the type uses
//            them up. Replacement leave (cuti ganti) is the usual example.
public enum LeaveDaysSource
{
    YEARLY,
    EARNED,
}

// How often one person may be granted days of an EARNED type.
//   PER_YEAR — at most LeaveType.MaxGrantsPerYear grants in a calendar year.
//   ONCE     — once in their employment (Haj leave, for example).
public enum LeaveGrantLimit
{
    NONE,
    PER_YEAR,
    ONCE,
}

// An extra check on a request for days of an EARNED type.
//   WORKED_OFF_DAY — replacement leave: the request names a past date the
//   person worked that was a rest day or public holiday for them. One date
//   earns at most one day, and can't also be claimed as overtime.
public enum LeaveGrantRule
{
    NONE,
    WORKED_OFF_DAY,
}

// How a LeaveCredit came about.
public enum LeaveCreditSource
{
    REQUEST,
    ADMIN,
}
