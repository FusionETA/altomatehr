# Modules/Payroll — context for Claude

Malaysian statutory payroll, ported from the Next.js monolith's
`modules/payroll/` (~34,600 LOC — the most domain-heavy module in that repo).
Reference source: https://github.com/FusionETA/ClaimGuard.

Country: Malaysia only. Currency: MYR only.

## Migration status

| Phase | Scope | State |
|---|---|---|
| 0 | Pure domain math: statutory tables, EPF, SOCSO/EIS/SKBBK, proration, OT pay | ✅ done |
| 1 | PCB engine (tax bands, reliefs, additional remuneration, zakat) | ✅ done |
| 2 | `PayrollSettings` + `PayrollCompanyInfo` — org config, first vertical slice | ✅ done |
| 3 | `PayrollRun` / `Payslip` / `PayslipLineItem` — generate + snapshot | ✅ done |
| 4 | `PayrollRunAdjustment` + `PayrollRunClaim` — survive regeneration | ✅ done |
| 5 | Run state machine: DRAFT → PENDING_APPROVAL → SUBMITTED, revert, staleness | ✅ done |
| 6a | `calcPcbBreakdown` — the LHDN form decomposition | ✅ done |
| 6b | Statutory files: EPF CSV, SOCSO/EIS TXT, PCB TXT + the readiness guard | ✅ done |
| 6c | Documents: payslip PDF, summary, payment schedule, bank file | ✅ done |
| 6d | The PCB calculation-details PDF (renders the 6a breakdown) | ⬜ **next** |
| 7 | Xero sync — needs manual journals + tracking categories on `IXeroClient` first | ⬜ |
| 8 | Loans, YTD import, employee import, annual EA/CP8D/Form E, portal payslips | ⬜ |

## Layers

Controller → Service → Repository, one direction only — the same house rule as
every other module. Files sit flat at the module root; only `Dtos/` and
`Entities/` are subfolders.

The statutory math is a set of **pure static classes** — `StatutoryTables`,
`EpfCalculator`, `PerkesoCalculator`, `PcbCalculator`, `PcbTaxBands`, `PcbReliefs`,
`PayPeriod`, `OvertimePay`, `SocsoSchemeAdvisor`, `Money`, and the `PayslipCalculator`
that composes them — in the same spirit as `AttendanceHoursMath` next
door. No EF Core, no `DbContext`, no HTTP, no clock: everything they need arrives
as a parameter, including the payroll period, so rerunning an old month
reproduces that month's law rather than today's. Services orchestrate them; the
math never reaches for data itself.

They are unit-tested in `backend.Tests/Payroll/`, and those tests are the
regression net for every phase above. Keep them green.

## Conventions

- **Money is `decimal`, never `double`.** Cent drift on a contribution is a filing
  discrepancy. `Money.Round2` rounds half away from zero — not .NET's default
  banker's rounding.
- **Statutory rates live in `StatutoryTables.cs`** with the circular that
  set them. Never inline a rate at a call site, and never "fix" a failing table
  test by editing the expectation — check the gazette PDF first.
- **Read the table, don't compute the percentage.** SOCSO, EIS and SKBBK are
  gazetted stepped tables whose values do not equal `rate × wage` (SKBBK band 5
  pays RM 0.90 where 0.75% × 140 would give RM 1.05).
- **Two divisors, two statutes.** `PayPeriod.WorkingDaysForPeriod` is the s.60I
  ordinary-rate basis (honours the org's CALENDAR/TWENTY_SIX setting) and drives
  the hourly rate. Proration uses s.18A, which is always calendar days and
  explicitly overrides s.60I. Do not collapse them.
- **Round once, at the end.** Keep the hourly rate unrounded through the OT
  multiplication.
- **Period-gate anything dated.** SKBBK started Jun 2026; a historical rerun must
  return 0, not today's phase.

## Tenancy

Every payroll table implements `ITenantScoped` and gets a global query filter in
`AppDbContext`. The Prisma originals key off `employeeProfileId` rather than
`organizationId` — porting that shape verbatim would be a tenant-isolation leak,
so each new table gets its own `OrganizationId` regardless of what the reference
schema does.

`PayrollSettings` and `PayrollCompanyInfo` are one row per org, so their tenant
column is a UNIQUE index rather than a plain one, and their repositories have no
id-based lookup — the tenant filter is the lookup.

## Generation is destructive

Pressing Generate **discards the run's payslips and line items** and rebuilds them
from the employees' current profiles. That is what makes a draft run safe to
re-run after fixing a profile — and why anything that must survive a
regeneration cannot live on a payslip alone. `PayrollRunAdjustment` and
`PayrollRunClaim` exist for exactly that: overtime hours, one-off pay and
attached reimbursements live there and are re-applied on every generation.

Both are DRAFT-only, and every mutation on either calls
`IPayrollRunRepository.MarkMutatedAsync` — the payslips on screen were built
from the inputs as they were, so an admin has to be told they are behind.
Generation clears it again.

**One-off rows go through the category catalogue, not around it.**
`PayrollRunAdjustments.Merge` folds a run's manual line items and fixed-allowance
overrides into the same list the calculator already prices, so a one-off
deduction obeys `ReducesBase`, the exemption ceilings and the six `SubjectTo*`
flags exactly as a recurring one does. An override keeps the original row's
CATEGORY — overriding the amount but losing it would silently move a travel
allowance into the EPF base.

Payslips **snapshot** what applied at generation: identity, salary, the EPF rates
the branch actually used, and each line item's `subjectTo*` flags. Raising
someone's salary in March must not rewrite what January paid them.

Only a DRAFT run can be generated, adjusted, or have claims attached.

## Final figures (`PayrollRun.SkipProration`)

A run fed by ABPay carries pay that the timesheet has already cut to the days
a joiner or leaver worked. Prorating it again cuts the same days twice — July
2026 for Ayu Borneo (Management) underpaid nine people RM 3,332.29 that way. So
a run can say its figures are final: `PayslipCalculator` then uses a factor of
1 for basic AND the prorated allowance categories. Join/leave dates still reach
the input — they are statutory facts (CP22/CP22A, EA), not pay — and
`SkipReasonFor` still drops someone not employed in the period at all.

Per run, not per org, so a run an admin builds by hand in the same company
still prorates. Set on `POST /payroll/runs` (`skipProration`) or
`PATCH /payroll/runs/{id}`; DRAFT-only, and changing it on a generated run
stamps `LastMutatedAt` so it asks for a re-run.

## The status machine

```
DRAFT ──submit──▶ PENDING_APPROVAL ──approve──▶ SUBMITTED
  ▲                      │                          │
  └───────reject─────────┘                          │
  └──────────────────revert──────────────────────────┘
```

Two steps, two actors, recorded apart: `SubmittedForApprovalById` proposed the
month, `SubmittedById` put it live. An audit of a filing asks the second.

**SUBMITTED is the only status that feeds YTD.** `GetYtdByEmployeeAsync` reads
submitted runs only, and a payslip snapshot is immutable once filed. That single
fact is why:

- **Getting in is guarded.** Submission refuses an ungenerated run, a stale one,
  anyone taking home zero or less, and — the subtle one — a month submitted out
  of order. Submitting February before January freezes February's PCB, EPF and
  SOCSO against a zero year-to-date, and submitting January afterwards cannot go
  back and fix it. Both the "January is still a draft" and the "there is no
  January at all" cases are refused; an org's genuine first run is not. The
  order is PER PERSON: only a previous-month run sharing someone with this
  one has to be submitted first (see "Several runs in a month").
- **Getting out cascades.** Reverting a month also reverts every later SUBMITTED
  run in the same year that shares any of its people, because their
  YTD-cumulative figures were computed off it. `GetRevertImpactAsync` names
  them for the confirm dialog first. IMPORTED months are never in the cascade
  (their figures were typed in, not computed off this one), can't be reverted
  themselves, and can't be generated — re-importing is how one is corrected.

A status change never touches `LastMutatedAt` — submitting a run does not make
its payslips any fresher.

A **dated** input (unpaid leave approved or cancelled, overtime) stamps
`LastMutatedAt` on that month's run whatever its status — draft, pending or
submitted. `IsStale` only reads true for a DRAFT, so a pending run is approved
and a filed one left alone as normal; but when either goes back to draft (sent
back by the approver, or reverted) the stamp makes it ask for a re-run, because
its payslips predate the change. The org-wide sweep (`MarkAllDraftsAsync`, for
profile/settings edits) stays drafts-only.

## Statutory files

KWSP, PERKESO and LHDN parse by **byte position**. A field one character short
shifts every column after it, and the row is rejected — or silently misread
into someone else's account. So `StatutoryFileFields` is total: every helper
returns exactly `width` characters, truncating rather than overflowing, and the
tests assert exact slices rather than "contains".

The renderers are **pure functions over `StatutoryRunPayload`** — no EF, no
clock — which is what makes byte-exact tests possible. `StatutoryFileService`
does the loading.

- **Money comes from the payslip snapshot; identifiers are read LIVE.** What
  someone was paid is the month's filed figure and must never move. An EPF
  number is a current fact about a person, so a corrected typo should reach the
  next regeneration rather than being frozen into a bad submission.
- **One PERKESO renderer, two files.** v1 and v2 (SKBBK) differ by a single
  6-byte column carved out of filler. Both are offered, as the previous system
  did (`files/socso-eis` and `files/socso-eis-skbbk`) — the caller picks the
  layout; the period does not.
- **Additional PCB rides in CP39's PCB field.** `deduct_additional_pcb` lands
  in `Payslip.VoluntaryPcb`, never `Payslip.Pcb` (the MTD spec's X excludes
  it, so next month's formula must not see it). `PcbCp39Txt` files
  `Pcb + VoluntaryPcb`; CP38 keeps its own column. Run totals use
  `Pcb` alone. The year-end forms report what was REMITTED, additional PCB
  included (`TotalMtdRemitted`: EA D1, CP8D 19, Form E, CP21, CP22A, PCB 2(II)).
  TP3 C5 is the exception: it becomes the next employer's X, which excludes it.
- **CP8D (C.P.8D Pin. 2025, `Cp8dTxt`).** Field 10 is EA's TOTAL, *including*
  the BIK, housing and ESOS also shown in 11–13 (LHDN's Form E notes). Every
  employee paid in the year has a row, with or without a tax number. Whole
  ringgit fields drop the sen. A number too long for its field is refused by
  employee name, never cut.
- **The PCB (CP39) file is named `{10-digit employer no}{mm}{yyyy}.txt`** —
  Exhibit 4's order, but without its underscore: the e-PCB upload refuses a
  name that isn't letters and digits. Not v1's `PCB_MMYYYY.txt`. Everything
  else below holds.
- **Names and bytes match the previous system.** File names, run-document
  names (`Payroll_Summary_January_2026.pdf`, `Payslips_2026_01_All.zip`,
  `{id}_{name}_{MM-YYYY}.pdf`) and the edge-case field rules (untrimmed EPF
  number, null-coalescing SOCSO id, its tax-ref normaliser) are ported as
  they were, deliberately — "tidying" one changes what gets filed.
  **Two deliberate exceptions — the wage fields.** v1 wrote gross pay as the
  EPF CSV's "Member Wage" and the PERKESO TXT's "Employee salary", so reimbursed
  claims (and, for EPF, OT and non-EPF allowances) showed up as wages the
  contributions beside them didn't match. They now carry the wage each agency
  was contributed on: `Payslip.EpfWage` / `Payslip.SocsoWage`, stamped by the
  calculator, rebuilt from line items for older payslips (`PayslipEpfWage`,
  `PayslipSocsoWage`). Never write `GrossPay` into a statutory wage field.
- **A named run's files carry its name.** A month with several runs must
  never hand out two files with the same name, so a run's `Name` (letters and
  digits only — `PayrollPeriodLabel.FileTag`) is added before the extension:
  `Payroll_Summary_January_2026_Workers.pdf`, and with no separator on the
  all-alphanumeric CP39 name. An unnamed first run keeps exactly the old
  names. The Maybank batch ID adds `R{RunNumber}` for a month's later runs.
- **Bank upload files are the exception: never add the run's name.** A bank's
  portal reads the file name — Public Bank rejected `…PR17112601Workers.xlsx`.
  Each bank keeps runs apart its own way instead: PB's `<NN>` day sequence is
  the run number (`…PR17112602.xlsx` for the second run), Maybank's batch ID
  carries `R{RunNumber}`.
- **A missing IC is a refusal, not an exception.** It is an admin's data
  problem with a specific fix, so it returns a message naming the person and
  the controller answers 409.

## Documents

QuestPDF, following `Modules/LhdnForms/Pdf` conventions. Each renderer is a
pure function of a model the service builds, and exposes `Build` (the
`IDocument`) as well as `Render` (the bytes) — `Build` is what lets a document
be rasterised and LOOKED AT.

**Look at a rendered page before believing a document is finished.** The
compiler and the unit tests both passed on a payroll summary whose columns had
silently shifted by one and whose rows no longer reconciled; a single PNG made
it obvious.

Rules the documents keep:

- **A payslip's columns must sum to its net pay** — the figure that reaches
  the bank. `PayslipPdf.TotalDeductions` mirrors `PayslipCalculator`'s net-pay
  arithmetic exactly, and is tested against it.
- **Zakat and CP38 are inside `TotalDeductions`** and also have their own
  rows, so the catch-all "Other" nets them off rather than counting twice.
  **Additional PCB** (`VoluntaryPcb`) is too, but is shown INSIDE the
  "PCB / MTD" row (`Pcb + VoluntaryPcb`) rather than as its own row.
- **The summary is the previous system's layout** (A3 landscape): GROSS,
  the employee PCB/EPF/SOCSO/EIS/SKBBK band, NET, the employer
  EPF/SOCSO/EIS/HRDF band, COST — run totals under each heading — and every
  employee's base salary, overtime and line items itemised under their name
  (deductions in red), then the summary block. There is no "other deductions"
  column; non-statutory deductions reconcile through the itemised lines. Each
  employee's block is kept whole across a page break.
- **A payslip masks the bank account; the payment schedule shows it in full.**
  One is handed to an employee, the other exists so an approver can verify the
  destination before money moves.

## Bank file

`MalaysianBanks.Find` matches the free-text `EmployeeProfile.BankName` against
43 banks and their aliases. An unrecognised name returns **null**, and
`PayrollBankFileXlsx` REFUSES the whole file rather than dropping the row —
silently omitting someone means they are not paid and nobody notices until
they say so. (No account number at all is different: there is nothing to pay
into, so the row is skipped and the payment schedule flags it.)

Public Bank ECP quirks, each of which rejects the upload if got wrong: the
payment date must be a real Excel date, every amount is TEXT with exactly two
decimals (a numeric cell drops a trailing zero), and the footer `TOTAL:` row
is validated.

## OCBC statutory payments

A company whose payroll bank is OCBC can pay EPF, SOCSO, EIS and PCB through
Velocity instead of the agency portals (`PayrollStatutoryOcbc`, from OCBC's
"Payment File Format – Statutory Payment"; tests rebuild OCBC's own samples).
Four 480-character files, approved runs only, offered in the Bank group. Rules
that differ from the portal files:

- **EPF's month is the next one** — KWSP books November's wages as December's
  contribution. SOCSO, EIS and PCB carry the wage month.
- **SOCSO's one amount is SOCSO + SKBBK**; EIS is its own file (type 01).
- **Foreigners' PERKESO id is the SSFW number first**, then the SOCSO number —
  OCBC's spec asks for SSFW, and some companies keep the passport in the SOCSO
  field. (The PERKESO portal file keeps its SOCSO-first rule.)
- **A missing tax number is zeros**, which OCBC's layout allows; CP39 refuses.
- **A missing EPF number refuses the file** rather than dropping the row — this
  file moves money, and a dropped row underpays KWSP.
- Not run-tagged (bank upload); the tape ID keeps runs apart.

## The readiness guard

Submission is refused while the fields those files need are missing.
`PayrollRunReadiness` lives beside the generators because **they** define what
required means. Company Info needs all four of employer name, LHDN E-number,
SSM number and PERKESO code; each employee needs a payroll number and an IC
(or passport).

The income tax number is deliberately **not** in the gate — PCB computes
without one, and a new joiner waiting on a TIN must not hold up everyone
else's pay. `PcbCp39Txt` checks it at generation time instead, and only for
employees who actually had tax withheld.

## 15% approvals (REP, knowledge worker, C-suite)

`EmployeeProfile.SpecialTaxScheme` + `SpecialTaxFrom/To` (months). For a
period inside the range (`PayslipCalculator.SpecialTaxSchemeFor`) PCB swaps
"(P − M)R + B" for "P × 15% − T" via `PcbTaxBands.AnnualTax/BandFor` — M = 0,
R = 15%, B = −T — in BOTH the normal and the additional-remuneration steps. P,
reliefs, zakat, X and rounding are unchanged. T (RM 400, RM 800 in category 2)
applies to REP and knowledge workers only when P ≤ RM 35,000; C-suite never
(Table 4 lists only P above RM 35,000 — confirm the below-35,000 case with
LHDN before relying on it). Residents only; the breakdown records the scheme
and the details PDF says so.

## TP1 reliefs

Every Borang TP1 (1/2026) item C1–C17 is a `deduct_tp1_*` category
(`FeedsLp1Relief`, `CashNeutral`, unprorated), plus the D1b departure-levy
rebate beside self-paid zakat (`OffsetsPcb`).

- **Two limits.** `TaxExemptLimit` is the item's own; `ReliefGroup` +
  `Tp1ReliefGroups` is the one it shares (C1 parents 8,000, C3 education
  7,000, C4 medical 10,000, C11 insurance+EPF 7,000, C16 housing 7,000). A
  claim gets the smaller headroom (`PayslipCalculator.Tp1Headroom`).
- **C11 is variable.** Voluntary EPF on TP1 counts against the RM 4,000 EPF
  relief with compulsory EPF, so it is limited only after EPF is computed
  (`ApplyVoluntaryEpfClaims`): C11 = 3,000 + what compulsory EPF leaves of
  4,000. Life insurance takes C11b first (MTD Spec p.24–25 examples iv–vi).
- **C10 alimony is dropped when the wife relief applies** (spouse not working).
- **Borang TP1 and the claims list** (`Tp1Form`, `Tp1FormService`, MTD Spec
  item 16): built from payroll, not typed twice — SEMASA from this run's TP1
  lines, TERKUMPUL from it plus the year's earlier SUBMITTED months, both at
  the GRANTED figure. Approved runs only, like every run document. The
  employee downloads their own from their payslip (`GET /payslips/{id}/tp1`).
- **Yearly limits include the previous employer.** TP3's totals cannot say
  how much of an exemption or relief limit is used, so
  `EmployeeProfile.PrevByCategoryJson` holds the previous employer's figures
  item by item (`PreviousEmployerItems`; eligible =
  `PayrollAdjustmentCategories.CarriesFromPreviousEmployer`). They join the
  per-category YTD every limit reads. An exempt allowance only uses up its
  ceiling (not pay, not relief); a TP1 item is also relief already given, so
  it adds to ΣLP, capped at its own limit. Never put a previous employer's
  exempt allowance in `PrevAllowableDeductions` — that makes it a relief.
- **ΣLP and the limits count what was GRANTED.** A clamped TP1 row stores the
  granted figure in `PcbTaxableAmount`; the YTD read uses it, so an
  over-claim does not relieve all year or eat its group's limit.

## Several runs in a month

A month can be split into runs — one per staff group — each prepared,
approved, filed and paid on its own. The one rule that never bends: **a person
is in at most one run a month**, enforced in the database by unique
(org, year, month, employee) indexes on `Payslip` and `PayrollRunMember`
(each row carries its own `PeriodYear`/`PeriodMonth` for this).

- **At most one run a month is unnamed**; the others carry a `Name`, unique in
  the month — and so is its file tag (`NameClash`: "Team 1" and "Team-1" both
  file as Team1). Each has a `RunNumber` (unique per month in the database).
  `PayrollPeriodLabel.ForRun` gives "October 2026 – Workers". `POST
  /payroll/runs` without a name while the month has an unnamed run is still
  the 409 it always was — ABPay relies on that, and can recreate its own run
  after deleting it beside named ones.
- **A run's people** are its roster plus its payslips (someone on the roster
  but skipped, e.g. not joined yet, is still its); a run with neither (only
  ever a month's sole run) is everyone. People taken by other runs when a
  picker run is made are stored as unticked, so deleting the other run never
  moves them in on a re-run. A run and its roster are saved together
  (`TryAddWithRosterAsync`). Adding a second run
  first writes the existing runs' people into their rosters
  (`PinRosterAsync`), then drops anyone taken from the new one; the picker
  shows them greyed (`TakenByRunLabel`). Generation leaves out anyone another
  run that month holds, whatever this run's roster says.
- **Month-wide rules are per person**: submission order and the revert
  cascade (overlap of people), loan paid/locked (the borrower's payslip),
  re-run flags for one person's leave/OT (runs whose roster holds them), PCB
  2(II) receipts (the person's own run). EA/CP8D readiness counts a month only
  once **every** run in it is submitted.
- **The month as a whole** is read-only: `GET /payroll/runs/month/{y}/{m}/summary`
  merges every run's rows into one summary, watermarked while any run is not
  approved. Nothing is filed from it.
- **YTD import stays one run a month**: it only ever touches the month's
  IMPORTED run, and skips a month with any computed run.

## Loans

`PayrollLoans` (pure) + `EmployeeLoanService`. The schedule is POSITIONAL —
installment i is start + i months — and an installment is PAID when the
BORROWER'S own payslip for that month is on a SUBMITTED run (another staff
group's approved run that month says nothing about them). Nothing records
payments, which is why reverting a month un-pays it for free, and why every
change below keeps money tied to its month.

- **Locked months never change.** A month where the borrower's payslip is on a
  SUBMITTED or PENDING_APPROVAL run is locked (`FirstEditableIndex`). A started loan cannot
  be re-termed wholesale; `Replan` keeps the locked prefix and re-spreads what
  is left (over N months, RM X a month, or typed month by month). Re-planning
  a started loan makes it CUSTOM.
- **RM 0 is a skipped month, and skips are calendar months.** `InsertSkipped`
  moves what was due into the next months that are NOT skipped, so a later
  skip or pause never drags an earlier one along. A trailing RM 0 is invalid.
- **PAUSED deducts nothing from `PausedFrom`**, and months under it are never
  "paid" whatever run exists. Resume writes the paused months in as RM 0 (the
  same `InsertSkipped`).
- **Every change starts from `PayrollLoans.Settled`**, never `ResolveSchedule`:
  it writes RM 0 into months that passed without collecting — filed under a
  pause or cancellation, or no payslip for the borrower (not even a draft one)
  though a later month is filed — and moves that money later, so it can still
  be planned or repaid. A month back in DRAFT keeps its installment: December
  can be reverted while January stays filed.
- **Warnings are advisory**: repayments past the leaving date, and a month
  where the person's loans together exceed half the monthly salary.
- **CANCELLED stops at a month too** (`PausedFrom`, the first unfiled one), so
  months filed afterwards never read as repaid. Months BEFORE it still deduct:
  one can be sent back and re-run, and must come out the same. Reactivating
  writes the stopped months in as RM 0, like Resume.
- **LOAN or ADVANCE** (`EmployeeLoan.Type`). Same schedule rules; the type picks
  the payslip line — `deduct_loan_repayment` or `deduct_advance_repayment` —
  and so the Xero account (`DeductionAccounts[category]`, else the Deductions
  slot). Both come off net pay only. `deduct_advance` is NOT this: it cuts
  gross and every wage base, for an advance that was itself paid through payroll.
- **Repaid outside payroll** (`EmployeeLoanRepayment`: cash, transfer) is the
  only repayment that is stored. The schedule adds up to
  `PayrollBalance` = principal − those, never the bare principal. Recording one
  takes it off the END of the plan (`TakeOffEnd`), never a locked month, and at
  most `RemainingToPlan`. Removing it restores the exact earlier plan if
  nothing changed since (`RestorePlan`), else adds to the end (`AddToEnd`).
  `AnyOrderOfChanges_KeepsTheBalanceTrue` checks all of this against what was
  really deducted — extend it when adding a loan action. Always load a
  loan with its `OutsideRepayments`, or its balance reads too high.
- **The borrower's view is `LoanStatements` (pure), in two forms.** `AsAt` is one
  month's figures, saved on the payslip at generation (`Payslip.LoanStatementJson`,
  vault-sealed) and printed as the PDF's own loan page: never recomputed on
  print, and cash repaid after that month's end is left out. `ForBorrower` is
  the loan now (`GET /payslips/loans`): only RELEASED months read as paid or skipped, so it
  never shows a run was approved before its payslips are out. Neither carries
  the admin's notes. Both show what payroll WILL take (`PlanOf`): an active
  loan's missed month is not collected later by itself, so it reads as "not
  planned" until an admin re-plans. An approve or revert marks next year's drafts stale when
  the run has a statement (`CarriesIntoNextYearAsync`); deleting a draft that
  has one marks every later draft stale.
- **The loan page is separate from the payslip**: its own page numbers, and
  `?loanStatement=false` leaves it out, so staff can hand over a payslip
  without their balance. Emails and admin downloads include it.
- **A loan needs a real EmployeeProfile.** The payroll roster lists members
  without one under a stand-in id no payslip carries; `CreateAsync` refuses.

## Attendance and unpaid leave

`WorkedHours` / `ExpectedHours` come from `IHoursSummaryService`, overridable
per run by the admin. Two rules:

- **NORMAL minutes only.** `BeyondShiftMin` becomes money through an approved
  overtime submission, never here — counting it as worked hours as well pays it
  twice, once flat and once at the OT multiplier.
- **No attendance access → null, not zero.** For MONTHLY staff the figures are
  display-only, but for HOURLY staff `WorkedHours` IS the paid quantity, so a
  confident zero is a zero payslip.

Approved UNPAID leave is docked as its own `deduct_unpaid_leave` line (MONTHLY
only) rather than by shrinking the salary, so the payslip says why. The divisor
is the month's CALENDAR days whatever the org's setting: leave without pay is an
EA s.18A incomplete-month case, and s.18A overrides the s.60I ÷26. The
CALENDAR/TWENTY_SIX setting still drives proration and the overtime rate. The
run-adjustment form's preview and its typed-days cap use the same divisor.

Unpaid leave decided AFTER its month was filed (approved late, cancelled or
edited after it was docked) is settled on the person's next run of the same year
— `UnpaidLeaveCarryForward`: an "approved late" deduction or a refund (arrears of
wages), priced at THAT month's salary ÷ its calendar days.

What each payslip docked is recorded per leave application and month in
`UnpaidLeaveSettlement`. Generation writes them provisional; approval makes them
final; a revert makes them provisional again; only final ones count. So drafts
never see each other's settlements, and a settled application that is still
approved with the same type and dates is never recounted — a later change to the
leave type, work week or holidays can't re-price a filed month (a changed one
gets a fresh 0-day record even when its days don't move). An approved unpaid
leave with no record in a month whose payslip `TracksUnpaidLeave` wasn't docked
there, so it's owed — approved late, or moved in / made unpaid by an admin edit
(which doesn't touch `DecidedAt`). A payslip from before the records existed
only has `DecidedAt` to go on: owed only if approved after it was generated, and
its cancellations aren't refunded automatically. Reverting a month also sends
later runs awaiting approval back to draft, needing a re-run. Imported months and months with unpaid days typed on the run are
never revisited. Approving a run, or a change to unpaid leave, marks later
drafts of the year stale (`MarkLaterDraftsAsync`, drafts only).

## PCB borne by employer

With the profile's `PcbBorneByEmployer` on, PCB is worked out exactly as usual —
no gross-up in the month (LHDN PR 3/2024 §6.1: the tax is a perquisite of the
FOLLOWING year) — but stays out of net pay and joins the company's cost
(`Payslip.PcbBorneByEmployer` records the amount; it's still inside `Pcb`, the
CP39 file and the YTD). The person's first run of the next year (January, or
their first month paid) adds last year's total as `bik_tax_borne_by_employer`:
non-cash, taxed as additional remuneration, no EPF/SOCSO/EIS, Form EA B1(d).
`wages_tax_borne_by_employer` is NOT that line — it stays CASH, because v1 had
admins enter the borne tax by hand with it and old payslips must read the same.
The Xero journal debits it to the optional "PCB borne by employer" account,
falling back to Salary. CP38, zakat and voluntary PCB stay the employee's.

The perquisite crosses the year boundary, which the YTD rules don't: approving
or reverting a run with borne PCB marks next year's drafts stale
(`MarkDraftsOfYearAsync`), and a run can't be reverted while a next-year run
holding the same people is pending or approved. Imported months never count
as borne (the file doesn't say who paid); the YTD preview warns.

## One formula, one implementation

`PcbCalculator.Explain` returns the deducted money AND every intermediate the
LHDN form names (Y, K, Y1, K1, Y2, K2, D, S, Du, Su, Q, C, QC, ΣLP, LP1, P, M,
R, B, Z, X, and the five AR steps). `Calculate` is a three-line read of it.

**Never compute the breakdown separately.** The reference has two routines —
`calcPcb` for the money, `calcPcbBreakdown` for the form — with a comment asking
whoever edits one to remember the other. They have already drifted: the form
subtracts a 2dp-rounded CS and the money an unrounded one, so its PDF can print
a PCB(C) a sen away from what left the employee's pay. `PcbBreakdownTests`
pins the agreement.

`Payslip.PcbCalculationJson` carries this snapshot, so a Detailed Calculations
PDF rendered years later shows the arithmetic that actually applied. Nullable
only for payslips generated before phase 6a.

## Not yet true (but will be)

Nothing on the payslip is a placeholder any more.

## Don't

- Don't compute PCB inline — call `PcbCalculator`.
- Don't add a second implementation of the PCB formula for display purposes.
  `Explain` already returns every intermediate a form needs.
- Don't let the org's `WorkingDaysRule` reach proration.
- Don't add a rate without a source comment.
- Don't inline a `subjectTo*` decision — read `PayrollAdjustmentCategories`.
- Don't put anything on a `PayslipLineItem` that has to survive a regeneration.
- Don't pay cash OT without checking the policy — `TIME_BANK` already credited
  the same hours as time off, and paying them again pays them twice.
- Don't mutate an adjustment or attachment without `MarkMutatedAsync`.
- Don't change anything a draft is built from OUTSIDE the run (an employee's
  payroll profile, a loan, unpaid leave, approved OT, payroll settings, salary
  history, YTD figures) without `IPayrollDraftStaleness` — otherwise the draft
  keeps yesterday's figures and can still be submitted. The UI calls this
  "Run payroll" / "Re-run payroll", as the previous system did.
- Don't let a status change touch `LastMutatedAt`.
- Don't revert a month without cascading to the later submitted months in its
  year — their year-to-date depends on it.
- Don't count `BeyondShiftMin` as worked hours.
- Don't build a statutory field by hand — use `StatutoryFileFields`, which
  cannot return the wrong width.
- Don't snapshot a statutory identifier onto the payslip; read it live.
- Don't throw for a missing employee field in a renderer — refuse with a
  message naming the person.
- Don't ship a document without rasterising a page and looking at it.
- Don't add a deduction to a payslip or summary without checking the row
  still reconciles to net pay.
- Don't guess at an unrecognised bank name.
