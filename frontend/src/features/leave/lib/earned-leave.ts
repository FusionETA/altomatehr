import type { LeaveBalance, LeaveType } from "../api";
import { formatDate } from "./leave-formatters";

// Leave types whose days are EARNED (replacement leave and the like): none
// until a request for days is approved or an admin adds them.

export const isEarnedType = (t: Pick<LeaveType, "daysSource">) => t.daysSource === "EARNED";
export const isEarnedBalance = (b: LeaveBalance) => b.daysSource === "EARNED";

/** Earned types staff may ask for days of themselves. */
export const requestableTypes = (types: LeaveType[]) =>
  types.filter((t) => !t.isArchived && isEarnedType(t) && !t.grantAdminOnly);

export const isReplacementLeave = (t: Pick<LeaveType, "grantRule">) => t.grantRule === "WORKED_OFF_DAY";

// Days read better as "12" than "12.0", but a half day has to survive.
export const formatDays = (n: number) => (Number.isInteger(n) ? String(n) : n.toFixed(1));

/** "2 days lapse on 03 Mar 2027" — the soonest expiry on an earned balance. */
export function nextExpiryText(b: LeaveBalance) {
  if (!b.nextExpiresAt || !b.nextExpiringDays) return null;
  const days = b.nextExpiringDays;
  return `${formatDays(days)} day${days === 1 ? " lapses" : "s lapse"} on ${formatDate(b.nextExpiresAt.slice(0, 10))}`;
}

/** One line on what a grant of this type gives, for forms and settings. */
export function grantSummary(t: LeaveType) {
  const parts: string[] = [];
  parts.push(
    t.grantDays
      ? `${formatDays(t.grantDays)} day${t.grantDays === 1 ? "" : "s"} per grant`
      : isReplacementLeave(t)
        ? "a full or half day per day worked"
        : "days asked for",
  );
  parts.push(t.grantExpiryDays ? `use within ${t.grantExpiryDays} days` : "no expiry");
  if (t.grantLimit === "ONCE") parts.push("once only");
  if (t.grantLimit === "PER_YEAR" && t.maxGrantsPerYear)
    parts.push(`up to ${t.maxGrantsPerYear}× a year`);
  return parts.join(" · ");
}
