// Leave days in whole per-year SETS — the frontend half of the backend's
// LeaveDaysSchedule. The base set, plus sets "from 2027", …; a year uses the
// latest set that has started by it, else the base. Rules the server enforces:
//   - a NEW year's set starts next year or later (this year is changed by
//     editing the days in force, as before);
//   - a set whose year has started can't be removed, only have its days edited.

export type LeaveDaysChange = { fromYear: number; defaultDays: number };

const yearInMalaysia = new Intl.DateTimeFormat("en", { timeZone: "Asia/Kuala_Lumpur", year: "numeric" });

/** The current leave year, in Malaysian time (as the server counts it). */
export function currentLeaveYear(now = new Date()): number {
  return Number(yearInMalaysia.format(now));
}

/** The figure a year gets: the latest change that has started by it, else the base. */
export function daysForYear(baseDays: number, changes: LeaveDaysChange[], year: number): number {
  const started = changes.filter((c) => c.fromYear <= year).sort((a, b) => b.fromYear - a.fromYear);
  return started[0]?.defaultDays ?? baseDays;
}

/** Which year set applies to `year`: the latest from-year <= year, else null (the base set). */
export function setInForce(years: number[], year = currentLeaveYear()): number | null {
  const started = years.filter((y) => y <= year);
  return started.length ? Math.max(...started) : null;
}

/** Tab label for a year set: "From 2027"; the base set is "Up to 2026" once a later set exists. */
export function setLabel(year: number | null, years: number[]): string {
  if (year !== null) return `From ${year}`;
  return years.length ? `Up to ${Math.min(...years) - 1}` : "Every year";
}

/** A year inside the base set's span, for showing what it gives. */
export function baseSpanYear(years: number[], year = currentLeaveYear()): number {
  const first = years.length ? Math.min(...years) : Infinity;
  return first <= year ? first - 1 : year;
}
