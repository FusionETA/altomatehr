// Leave-day figures dated "from year Y" — the frontend half of the backend's
// LeaveDaysSchedule. A leave type (and a policy, per leave type) has a BASE
// figure plus optional changes; a year uses the latest change that has
// started, else the base. Rules the server enforces:
//   - a NEW change starts next year or later (this year is changed by editing
//     the figure itself, as before);
//   - a change whose year has started can't be removed, only have its days edited.

export type LeaveDaysChange = { fromYear: number; defaultDays: number };

const yearInMalaysia = new Intl.DateTimeFormat("en", { timeZone: "Asia/Kuala_Lumpur", year: "numeric" });

/** The current leave year, in Malaysian time (as the server counts it). */
export function currentLeaveYear(now = new Date()): number {
  return Number(yearInMalaysia.format(now));
}

/** Has this change's year already started? Then it can't be removed. */
export function hasStarted(change: LeaveDaysChange, year = currentLeaveYear()): boolean {
  return change.fromYear <= year;
}

/** The figure a year gets: the latest change that has started by it, else the base. */
export function daysForYear(baseDays: number, changes: LeaveDaysChange[], year: number): number {
  const started = changes.filter((c) => c.fromYear <= year).sort((a, b) => b.fromYear - a.fromYear);
  return started[0]?.defaultDays ?? baseDays;
}

const days = (n: number) => `${n} ${n === 1 ? "day" : "days"}`;

/** "12 days · from 2027: 14 days". `base` may be a label ("Type default") instead of a number. */
export function formatDaysSchedule(base: number | string, changes: LeaveDaysChange[]): string {
  const head = typeof base === "number" ? days(base) : base;
  const tail = [...changes]
    .sort((a, b) => a.fromYear - b.fromYear)
    .map((c) => `from ${c.fromYear}: ${days(c.defaultDays)}`);
  return [head, ...tail].join(" · ");
}

/** The latest change that has started — the figure in force now — if any. */
export function changeInForce(changes: LeaveDaysChange[], year = currentLeaveYear()): LeaveDaysChange | undefined {
  return [...changes].filter((c) => c.fromYear <= year).sort((a, b) => b.fromYear - a.fromYear)[0];
}
