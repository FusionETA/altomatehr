import { useMemo, useState } from "react";
import { Download, FileText, LoaderCircle, Mail, X } from "lucide-react";
import {
  downloadAllowanceDeductionZip,
  downloadAbPayTimesheet,
  downloadAllPayslips,
  downloadBankFile,
  downloadEpfCsv,
  downloadManualPayments,
  downloadOcbcStatutory,
  downloadPaymentSchedule,
  downloadPayrollSummary,
  downloadPayrollSummaryXlsx,
  downloadPcbDetails,
  downloadPcbCimbTxt,
  downloadPcbTxt,
  downloadTp1Claims,
  downloadPerkesoSkbbkTxt,
  downloadPerkesoTxt,
  downloadStatutoryZip,
  emailRunPayslips,
  getPayrollSettings,
  type OcbcStatutoryFile,
  type PayrollRun,
  type PayslipEmailBulkResult,
} from "../api";
import { DISBURSEMENT_BANKS, formatFor } from "../lib/disbursement";
import { formatDay, isWeekend, previousWeekday } from "../lib/working-day";
import { getHolidays } from "@/features/settings/api";
import { useCachedQuery } from "@/shared/lib/use-cached-query";
import { saveFile } from "@/shared/lib/api-client";
import {
  BUTTON,
  BUTTON_GHOST,
  BUTTON_GHOST_SM,
  CARD,
  HINT,
  ICON_BUTTON,
  INPUT_SM,
  LABEL,
} from "../lib/ui";
import { CheckBox } from "./PayrollCheckbox";
import { useConfirm } from "@/shared/components/ConfirmDialog";
import { ModalPortal } from "./ModalPortal";

// Everything a generated run produces, behind one button.
//
// A modal rather than a section on the page: these are needed once, at the
// end of the month, and eight cards permanently parked under the payslips
// pushed the run's actual figures off the screen.
//
// The groups are the audiences — reports get read, statutory files get
// uploaded to a named portal, payslips go to people, and the bank file moves
// money. Each statutory file is rejected outright if a field is missing,
// which is why a refusal here names the field rather than failing generically.
type Group = "REPORTS" | "STATUTORY" | "PAYSLIPS" | "BANK";

const GROUP_LABELS: Record<Group, string> = {
  REPORTS: "Reports",
  STATUTORY: "Statutory uploads",
  PAYSLIPS: "Payslips",
  BANK: "Bank",
};

type Item = {
  key: string;
  group: Group;
  title: string;
  description: string;
  // Where it is uploaded, when it is uploaded anywhere. Shown beside the
  // title so an admin can find the right file for the portal they have open.
  portal: string | null;
  // `note` is something to say beside the row once it's saved — what a zip
  // left out, say.
  download: (
    runId: string,
    ctx: DownloadContext,
  ) => Promise<{ blob: Blob; fileName: string; note?: string }>;
  // The same document as an Excel workbook, when it comes in both. The row
  // then offers "PDF" and "Excel" buttons, and ticking it downloads both.
  downloadXlsx?: (runId: string) => Promise<{ blob: Blob; fileName: string }>;
  // The file's key in the statutory zip, for the four agency uploads that
  // the zip button bundles.
  zipKey?: string;
  // Another portal's copy of a file above, which only some companies use:
  // ticked on its own, never by Select all.
  alternative?: boolean;
};

// Always offered, whatever the company's payroll bank: the people the bank file
// never pays — Other bank / e-wallet (Merchantrade, overseas banks), Cash,
// Cheque, and anyone missing bank details.
const MANUAL_PAYMENTS_ITEM: Item = {
  key: "manual-payments",
  group: "BANK",
  title: "Manual Payments (Excel)",
  description:
    "Everyone not in the bank file — other banks and e-wallets such as Merchantrade, cash, cheque, and anyone missing bank details — with account, amount and totals, to pay by hand.",
  portal: null,
  download: (runId) => downloadManualPayments(runId),
};

// What the bank files need beyond the run itself. Hong Leong and OCBC read the
// reference, OCBC the tape ID and ID check; the date reaches every format.
// The statutory* fields are OCBC's EPF / SOCSO / EIS / PCB payment files.
type DownloadContext = {
  paymentDate: string;
  recipientReference: string;
  tapeId: string;
  idCheck: boolean;
  statutoryDate: string;
  statutoryTape: string;
  testFile: boolean;
};

// OCBC's statutory payment files, in the order their tape IDs are numbered
// from the one typed: EPF takes it, SOCSO the next, then EIS, then PCB — so a
// month's four files never share a tape ID on the same debit date.
const OCBC_STATUTORY: { file: OcbcStatutoryFile; title: string; pays: string; portal: string; test: boolean }[] = [
  { file: "epf", title: "EPF (KWSP)", pays: "EPF to KWSP", portal: "KWSP i-Akaun", test: true },
  { file: "socso", title: "SOCSO", pays: "SOCSO and SKBBK to PERKESO (Borang 8A)", portal: "PERKESO ASSIST", test: true },
  { file: "eis", title: "EIS", pays: "EIS to PERKESO", portal: "PERKESO ASSIST", test: false },
  { file: "pcb", title: "PCB / CP38 (LHDN)", pays: "PCB and CP38 to LHDN", portal: "LHDN e-PCB", test: false },
];

/**
 * The tape ID file `index` of OCBC_STATUTORY gets, from the first one typed.
 * OCBC takes 001–999, so it wraps past 999 (997 → 997, 998, 999, 001) and a
 * typed 000 counts as 001.
 */
const ocbcStatutoryTape = (first: string, index: number) => {
  const n = Number.parseInt(first || "1", 10);
  if (Number.isNaN(n)) return first;
  const start = Math.min(Math.max(n, 1), 999);
  return String(((start - 1 + index) % 999) + 1).padStart(3, "0");
};

/** EPF, SOCSO, EIS and PCB are due by the 15th of the next month; a weekend 15th moves to the Friday. */
const statutoryDueDate = (year: number, month: number) =>
  previousWeekday(new Date(Date.UTC(year, month, 15)).toISOString().slice(0, 10));

const ITEMS: Item[] = [
  {
    key: "summary",
    group: "REPORTS",
    title: "Payroll Summary",
    description:
      "Internal one-pager of run totals — gross, net, EPF, SOCSO, EIS, PCB, HRDF, headcount. As a PDF, or as Excel with one row per employee to sort and filter.",
    portal: null,
    download: (runId) => downloadPayrollSummary(runId),
    downloadXlsx: (runId) => downloadPayrollSummaryXlsx(runId),
  },
  {
    key: "allowances-deductions",
    group: "REPORTS",
    title: "Allowance & Deduction Reports (ZIP)",
    description:
      "Both Excel reports in one zip — one row per employee, one column per allowance or deduction, with totals. Deductions are those other than EPF, SOCSO, EIS and PCB: loans, unpaid leave, advances.",
    portal: null,
    download: (runId) => downloadAllowanceDeductionZip(runId),
  },
  {
    key: "schedule",
    group: "REPORTS",
    title: "Payment Schedule",
    description:
      "Who is paid what, split into the bank file and those paid manually, with each account in full. The sheet finance signs before releasing pay.",
    portal: null,
    download: (runId) => downloadPaymentSchedule(runId),
  },
  {
    key: "pcb-details",
    group: "REPORTS",
    title: "PCB Calculation Details",
    description:
      "The LHDN MTD §E worksheet for each employee — numbered sections with LHDN's own variable names, audit-ready. One PDF covering the run.",
    portal: null,
    download: (runId) => downloadPcbDetails(runId),
  },
  {
    key: "epf",
    group: "STATUTORY",
    title: "EPF Contribution CSV",
    description:
      "Bulk-upload CSV with EPF number, IC, name, wage, and both contributions.",
    portal: "KWSP i-Akaun (Majikan)",
    download: (runId) => downloadEpfCsv(runId),
    zipKey: "epf",
  },
  {
    key: "perkeso",
    group: "STATUTORY",
    title: "SOCSO + EIS Contribution TXT (v1)",
    description:
      "Combined SOCSO + EIS upload (278-char fixed-width per PERKESO spec v1.0). Use this for periods before Jun 2026, or during the v1/v2 grace window (Jun-Sep 2026).",
    portal: "PERKESO ASSIST Portal",
    download: (runId) => downloadPerkesoTxt(runId),
    zipKey: "socso-eis",
  },
  {
    key: "perkeso-skbbk",
    group: "STATUTORY",
    title: "SOCSO + EIS + SKBBK Contribution TXT (ASSIST 2.0)",
    description:
      "Combined SOCSO + EIS + SKBBK (LINDUNG 24 Jam) upload (278-char fixed-width per PERKESO ASSIST 2.0 spec). Mandatory from Jun 2026 onward; until then PERKESO accepts either format.",
    portal: "PERKESO ASSIST 2.0 Portal",
    download: (runId) => downloadPerkesoSkbbkTxt(runId),
    zipKey: "socso-eis-skbbk",
  },
  {
    key: "pcb",
    group: "STATUTORY",
    title: "PCB / MTD TXT",
    description: "Monthly tax deduction remittance, LHDN's CP39 fixed-width format.",
    portal: "LHDN e-PCB",
    download: (runId) => downloadPcbTxt(runId),
    zipKey: "pcb",
  },
  {
    key: "pcb-cimb",
    group: "STATUTORY",
    title: "PCB / MTD TXT (CIMB)",
    description:
      "The same PCB file for paying through CIMB BizChannel's IRB CP39 upload instead of LHDN e-PCB. Its header carries the Contact phone and Declarant name from Payroll Settings → Form E (LHDN).",
    portal: "CIMB BizChannel",
    download: (runId) => downloadPcbCimbTxt(runId),
    alternative: true,
  },
  {
    key: "tp1-claims",
    group: "STATUTORY",
    title: "TP1 / TP3 Claims List",
    description:
      "Every employee who claimed reliefs or rebates on Borang PCB/TP1 this month, with the month's and the year's totals, and anyone who declared a previous employer on TP3. Each employee's own TP1 form is on the payslip row.",
    portal: null,
    download: (runId) => downloadTp1Claims(runId),
  },
  {
    key: "payslips",
    group: "PAYSLIPS",
    title: "Bulk Payslips (ZIP of individual PDFs)",
    description:
      "One PDF per employee, so payroll can forward each payslip individually without splitting a combined file.",
    portal: null,
    download: (runId) => downloadAllPayslips(runId),
  },
];

// Ayu Borneo companies only: offered when the company is connected to ABPay
// (an active API key named "ABPay…", reported as abPayEnabled on the payroll
// settings). The server refuses it otherwise too.
const AB_PAY_TIMESHEET_ITEM: Item = {
  key: "ab-pay-timesheet",
  group: "REPORTS",
  title: "AB Pay timesheet (Excel)",
  description:
    "Each employee's pay in the AB Pay timesheet layout, ready for ABPay to re-import, plus a Statutory sheet with EPF, SOCSO, EIS, PCB and net pay. Notes in the file explain how Total Gross is worked out and any pay with no AB Pay column.",
  portal: null,
  download: (runId) => downloadAbPayTimesheet(runId),
};

// The bank rows depend on the company's OWN bank, because the layouts are not
// interchangeable — a Maybank customer offered Public Bank's sheet downloads a
// file their portal rejects with nothing to say why. So the file on offer is
// derived from the setting, and when nothing is set the section says which
// setting to go and fill in.
//
// Hong Leong is the only bank with two rows: it publishes two upload portals
// taking different files, and nothing in payroll data says which one a company
// uses.
function bankItems(bankName: string | null | undefined): Item[] {
  const format = formatFor(bankName);
  const label = DISBURSEMENT_BANKS.find((b) => formatFor(b.value) === format)?.label;

  const refusedByServer =
    "Refused outright if a required setting is unset or an employee's bank name is unrecognised — silently dropping a row means someone is not paid and nobody notices.";

  switch (format) {
    case "PbEcpXlsx":
      return [
        {
          key: "bank",
          group: "BANK",
          title: "Public Bank ECP (Bulk Payroll)",
          description: `Bulk salary disbursement sheet, named the way PB's upload expects. ${refusedByServer}`,
          portal: "PB enterprise (Public Bank)",
          download: (runId, ctx) => downloadBankFile(runId, ctx.paymentDate),
        },
      ];

    case "MbbM2eTxt":
      return [
        {
          key: "bank",
          group: "BANK",
          title: "Maybank2E Universal Payment File",
          description: `Pipe-delimited bulk payment file. Maybank staff pay as an intra-bank book transfer, everyone else over IBG. ${refusedByServer}`,
          portal: "Maybank2E → Bulk Payment",
          download: (runId, ctx) => downloadBankFile(runId, ctx.paymentDate),
        },
      ];

    case "CimbAutopayTxt":
      return [
        {
          key: "bank",
          group: "BANK",
          title: "BizChannel@CIMB Bulk Payroll (Autopay TXT)",
          description: `Fixed-width Autopay file, routed by BNM bank code — everyone paid by bank transfer, IC and passport holders alike. Needs the CIMB Autopay Organisation Code in Payroll settings. ${refusedByServer}`,
          portal: "BizChannel@CIMB → Bulk Payments → Payroll (File Format: Autopay TXT)",
          download: (runId, ctx) => downloadBankFile(runId, ctx.paymentDate),
        },
      ];

    case "HlbConnect":
      return [
        {
          key: "bank-hlb-first",
          group: "BANK",
          title: "HLB Connect First (Bulk Payroll)",
          description: `Fixed-width file for the Connect First portal. ${refusedByServer}`,
          portal: "HLB Connect First",
          download: (runId, ctx) =>
            downloadBankFile(runId, ctx.paymentDate, {
              channel: "ConnectFirst",
              recipientReference: ctx.recipientReference,
            }),
        },
        {
          key: "bank-hlb-biz",
          group: "BANK",
          title: "HLB ConnectBiz (CBIZ Bulk Payroll)",
          description: `HLB's own CBIZ template spreadsheet, for the ConnectBiz portal. Download whichever of the two your company submits through. ${refusedByServer}`,
          portal: "HLB ConnectBiz",
          download: (runId, ctx) =>
            downloadBankFile(runId, ctx.paymentDate, {
              channel: "ConnectBiz",
              recipientReference: ctx.recipientReference,
            }),
        },
      ];

    case "OcbcVelocityGiroTxt":
      return [
        {
          key: "bank",
          group: "BANK",
          title: "OCBC Velocity GIRO (Payroll)",
          description: `Fixed-width GIRO file for Velocity — every employee's bank routed by OCBC's own routing ID, OCBC staff included. ${refusedByServer}`,
          portal: "Velocity@ocbc → GIRO file upload",
          download: (runId, ctx) =>
            downloadBankFile(runId, ctx.paymentDate, {
              recipientReference: ctx.recipientReference,
              tapeId: ctx.tapeId,
              idCheck: ctx.idCheck,
            }),
        },
        // Paying the month's statutory contributions through OCBC instead of
        // on each agency's portal — so, like the CIMB PCB file, never ticked
        // by Select all.
        ...OCBC_STATUTORY.map(
          ({ file, title, pays, portal, test }, index): Item => ({
            key: `ocbc-${file}`,
            group: "BANK",
            title: `OCBC statutory payment — ${title}`,
            description: `Pays this month's ${pays} from your OCBC account on the debit date above, instead of through ${portal}.${
              test ? " Tick Test file for the first one you ever send." : ""
            } Refused, naming who, if anyone is missing a number the file needs.`,
            portal: "Velocity@ocbc → Statutory payment upload",
            download: (runId, ctx) =>
              downloadOcbcStatutory(runId, file, {
                debitDate: ctx.statutoryDate,
                tapeId: ocbcStatutoryTape(ctx.statutoryTape, index),
                testFile: test && ctx.testFile,
              }),
            alternative: true,
          }),
        ),
      ];

    default:
      // "Other" and unset both produce no file. Saying so here beats a row
      // that downloads a 409 — but they are different problems, so the
      // section's own note tells them apart rather than this list.
      void label;
      return [];
  }
}

export function PayrollRunDownloads({
  run,
  generated,
}: {
  run: PayrollRun;
  generated: boolean;
}) {
  const [open, setOpen] = useState(false);

  // Approval is the point the figures stop moving. Until then a regenerate
  // rebuilds every payslip, so anything cut from the run is a filing the org
  // cannot stand behind — the service refuses too, this just says so before
  // the click.
  const approved = run.status === "SUBMITTED";

  if (!generated) return null;

  // Before approval only the payroll summary is offered — marked DRAFT / FOR
  // APPROVAL — so it can go to whoever signs off (the previous system's
  // "download summary" on a pending run). Everything filed, paid or sent
  // appears once approval makes the files real.
  if (!approved) {
    return run.source === "IMPORTED" ? null : <SummaryForApproval run={run} />;
  }

  return (
    <>
      <section className={`${CARD} flex flex-wrap items-center justify-between gap-4`}>
        <div>
          <h2 className="text-base font-semibold text-foreground">Documents and files</h2>
          <p className={HINT}>
            {run.source === "IMPORTED"
              ? "Payslips for this run. This month came from your previous payroll "
                + "system, which owns its statutory filings and payments."
              : "Reports, statutory uploads, payslips and the bank file for this run."}
          </p>
        </div>

        <button type="button" className={BUTTON} onClick={() => setOpen(true)}>
          <Download className="size-4" aria-hidden />
          Download files
        </button>
      </section>

      {open ? <DownloadsModal run={run} onClose={() => setOpen(false)} /> : null}
    </>
  );
}

function SummaryForApproval({ run }: { run: PayrollRun }) {
  const [busy, setBusy] = useState<"pdf" | "xlsx" | null>(null);
  const [error, setError] = useState<string | null>(null);

  async function get(kind: "pdf" | "xlsx") {
    setBusy(kind);
    setError(null);
    try {
      saveFile(await (kind === "pdf" ? downloadPayrollSummary(run.id) : downloadPayrollSummaryXlsx(run.id)));
    } catch (e) {
      setError(e instanceof Error ? e.message : "Couldn't download the summary.");
    } finally {
      setBusy(null);
    }
  }

  return (
    <section className={`${CARD} flex flex-wrap items-center justify-between gap-4`}>
      <div>
        <h2 className="text-base font-semibold text-foreground">Payroll summary for approval</h2>
        <p className={HINT}>
          Marked {run.status === "PENDING_APPROVAL" ? "FOR APPROVAL" : "DRAFT"} — the figures can still
          change. Send it to whoever approves the run. Statutory files, the bank file and payslips come
          after approval.
        </p>
        {error ? <p className="mt-1 text-sm font-medium text-destructive">{error}</p> : null}
      </div>
      <div className="flex flex-wrap gap-2">
        <button type="button" className={BUTTON_GHOST} disabled={busy !== null} onClick={() => void get("pdf")}>
          {busy === "pdf" ? <LoaderCircle className="size-4 animate-spin" aria-hidden /> : <FileText className="size-4" aria-hidden />}
          Summary PDF
        </button>
        <button type="button" className={BUTTON_GHOST} disabled={busy !== null} onClick={() => void get("xlsx")}>
          {busy === "xlsx" ? <LoaderCircle className="size-4 animate-spin" aria-hidden /> : <Download className="size-4" aria-hidden />}
          Excel
        </button>
      </div>
    </section>
  );
}

function DownloadsModal({ run, onClose }: { run: PayrollRun; onClose: () => void }) {
  const [picked, setPicked] = useState<Set<string>>(new Set());
  const [busy, setBusy] = useState<string | null>(null);
  // Keyed by item, because a batch half-succeeds routinely: the EPF file
  // comes down while the CP39 refuses for a missing tax number, and one
  // shared error line would hide which needs fixing.
  const [errors, setErrors] = useState<Record<string, string>>({});
  // What the statutory zip left out, or why there was none.
  const [zipNote, setZipNote] = useState<string | null>(null);
  const [notes, setNotes] = useState<Record<string, string>>({});

  // Emailing is its own action, not a download — it can half-succeed the
  // same way a download batch does (one address bounces, the rest don't),
  // so the result is a sent/failed breakdown rather than a single error.
  const [emailBusy, setEmailBusy] = useState(false);
  const [emailResult, setEmailResult] = useState<PayslipEmailBulkResult | null>(null);
  const [emailError, setEmailError] = useState<string | null>(null);
  const [confirm, confirmDialog] = useConfirm();

  // The bank file embeds a value date, so it is picked rather than assumed.
  // Defaults to the last day of the period — the conventional pay date, and
  // what the server falls back to.
  const [paymentDate, setPaymentDate] = useState(() =>
    new Date(Date.UTC(run.periodYear, run.periodMonth, 0)).toISOString().slice(0, 10),
  );

  // Hong Leong makes this mandatory and nothing in payroll data implies it —
  // it is what the employee sees on their own bank statement. Prefilled with
  // the period, which is what an admin types anyway, but still theirs to edit.
  // The 3-letter month, as the server's own default: "SALARY SEPTEMBER 2026"
  // is 21 characters and would lose its last digit to the 20-character limit.
  const [recipientReference, setRecipientReference] = useState(() =>
    `SALARY ${new Date(Date.UTC(run.periodYear, run.periodMonth - 1, 1)).toLocaleString("en", {
      month: "short",
      timeZone: "UTC",
    })} ${run.periodYear}`
      .toUpperCase()
      .slice(0, 20),
  );

  // OCBC: Tape ID must differ between files with the same payment date from
  // the same account (a second run paid that day takes 002). ID check asks
  // the employee's bank to match the IC to the account — safer, but OCBC
  // warns it rejects more payments, so it starts off.
  const [tapeId, setTapeId] = useState("001");
  const [idCheck, setIdCheck] = useState(false);

  // OCBC statutory payments: debited on their own date (due by the 15th of
  // the next month), with their own tape IDs, and a test flag for the first
  // EPF and SOCSO files KWSP and PERKESO ever receive.
  const [statutoryDate, setStatutoryDate] = useState(() =>
    statutoryDueDate(run.periodYear, run.periodMonth),
  );
  const [statutoryTape, setStatutoryTape] = useState("101");
  const [testFile, setTestFile] = useState(false);

  // Which bank file this org gets is a setting, so the rows are not known
  // until it loads. Cached, so reopening the modal doesn't re-fetch.
  const { data: settings } = useCachedQuery("payroll-settings", getPayrollSettings);
  const bankName = settings?.payrollBankName ?? null;
  const abPayEnabled = settings?.abPayEnabled ?? false;

  // An imported month's figures were typed in from the previous system, not
  // calculated here. Its payslips render those figures faithfully, so they
  // stay; everything else would assert numbers this system never computed to
  // LHDN, KWSP, PERKESO or the bank, against filings and payments the old
  // system already made.
  //
  // Filtered rather than shown-and-refused: a row you can tick and download
  // only to be told no is a worse answer than not offering it. The service
  // refuses too — that is the enforcement, and it covers a typed URL; this
  // just stops the admin finding out by clicking.
  const imported = run.source === "IMPORTED";

  const items = useMemo(
    () => {
      const all = [
        ...ITEMS,
        ...(abPayEnabled ? [AB_PAY_TIMESHEET_ITEM] : []),
        ...bankItems(bankName),
        MANUAL_PAYMENTS_ITEM,
      ];
      return imported ? all.filter((item) => item.group === "PAYSLIPS") : all;
    },
    [bankName, abPayEnabled, imported],
  );
  const needsReference = formatFor(bankName) === "HlbConnect";
  const isOcbc = formatFor(bankName) === "OcbcVelocityGiroTxt";
  // Whether this company's payroll bank produces an upload file at all.
  const hasBankFile = bankItems(bankName).length > 0;

  const grouped = useMemo(
    () =>
      (["REPORTS", "STATUTORY", "PAYSLIPS", "BANK"] as Group[])
        .map((group) => ({
          group,
          items: items.filter((item) => item.group === group),
        }))
        // A heading with nothing under it reads as something failing to load.
        // An imported run has only payslips, so the other three go entirely.
        .filter(({ items: rows }) => rows.length > 0),
    [items],
  );

  const context: DownloadContext = {
    paymentDate,
    recipientReference,
    tapeId,
    idCheck,
    statutoryDate,
    statutoryTape,
    testFile,
  };

  // OCBC takes only a KL working day. A weekend is refused by the server, so
  // it is flagged here with the Friday before; a company-wide public holiday
  // is only a warning — the holiday list may be another state's, not KL's.
  const holidaysQuery = useCachedQuery(isOcbc ? "/holidays" : null, getHolidays);
  const ocbcWeekend = isOcbc && isWeekend(paymentDate);
  const ocbcHoliday = isOcbc
    ? (holidaysQuery.data ?? []).find((h) => h.projectId === null && h.date === paymentDate)
    : undefined;
  const statutoryWeekend = isOcbc && isWeekend(statutoryDate);
  const statutoryHoliday = isOcbc
    ? (holidaysQuery.data ?? []).find((h) => h.projectId === null && h.date === statutoryDate)
    : undefined;

  function toggle(key: string) {
    setPicked((current) => {
      const next = new Set(current);
      if (!next.delete(key)) next.add(key);
      return next;
    });
  }

  async function get(item: Item, format: "default" | "xlsx" = "default") {
    setBusy(format === "xlsx" ? `${item.key}:xlsx` : item.key);
    setErrors((current) => {
      const { [item.key]: _gone, ...rest } = current;
      return rest;
    });

    try {
      const file: Awaited<ReturnType<Item["download"]>> =
        format === "xlsx" && item.downloadXlsx
          ? await item.downloadXlsx(run.id)
          : await item.download(run.id, context);
      saveFile(file);
      noteFor(item, file.note);
    } catch (err) {
      setErrors((current) => ({
        ...current,
        [item.key]:
          err instanceof Error ? err.message : `Could not produce the ${item.title}.`,
      }));
    } finally {
      setBusy(null);
    }
  }

  // One at a time rather than in parallel: each is a server-side render, and
  // eight at once is how a month-end download times one of them out.
  function noteFor(item: Item, note: string | undefined) {
    setNotes((current) => {
      const { [item.key]: _gone, ...rest } = current;
      return note ? { ...rest, [item.key]: note } : rest;
    });
  }

  async function getPicked() {
    setBusy("batch");
    setErrors({});

    for (const item of items.filter((entry) => picked.has(entry.key))) {
      try {
        const file = await item.download(run.id, context);
        saveFile(file);
        noteFor(item, file.note);
        if (item.downloadXlsx) saveFile(await item.downloadXlsx(run.id));
      } catch (err) {
        setErrors((current) => ({
          ...current,
          [item.key]:
            err instanceof Error ? err.message : `Could not produce the ${item.title}.`,
        }));
      }
    }

    setBusy(null);
  }

  // The four agency uploads in one zip. A file the server couldn't produce is
  // left out, and its row shows why — the reason comes from asking for that
  // file alone, so it reads exactly as a single download's refusal does.
  async function getStatutoryZip() {
    const zipped = items.filter((item) => item.zipKey);
    setBusy("statutory-zip");
    setZipNote(null);
    setErrors((current) =>
      Object.fromEntries(
        Object.entries(current).filter(([key]) => !zipped.some((item) => item.key === key)),
      ),
    );

    let missing = zipped;
    let zipError: string | null = null;
    try {
      const { file, skipped } = await downloadStatutoryZip(run.id);
      saveFile(file);
      missing = zipped.filter((item) => skipped.includes(item.zipKey!));
    } catch (err) {
      zipError = err instanceof Error ? err.message : "Could not produce the statutory files.";
    }

    for (const item of missing) {
      try {
        await item.download(run.id, context);
      } catch (err) {
        setErrors((current) => ({
          ...current,
          [item.key]:
            err instanceof Error ? err.message : `Could not produce the ${item.title}.`,
        }));
      }
    }

    if (zipError) setZipNote(zipError);
    else if (missing.length > 0)
      setZipNote(
        `Downloaded ${zipped.length - missing.length} of ${zipped.length} files. ` +
          `${missing.length === 1 ? "The file" : "The files"} left out ${missing.length === 1 ? "says" : "say"} why below.`,
      );
    setBusy(null);
  }

  async function sendAllPayslips() {
    const ok = await confirm({
      title: `Email every payslip on ${run.label}?`,
      message: "Each employee is sent their own payslip. This can't be recalled once sent.",
      confirmLabel: "Send payslips",
    });
    if (!ok) return;

    setEmailBusy(true);
    setEmailError(null);
    setEmailResult(null);
    try {
      setEmailResult(await emailRunPayslips(run.id));
    } catch (err) {
      setEmailError(err instanceof Error ? err.message : "Could not email the payslips.");
    } finally {
      setEmailBusy(false);
    }
  }

  const everyday = items.filter((item) => !item.alternative);
  const allPicked = picked.size > 0 && everyday.every((item) => picked.has(item.key));

  return (
    <ModalPortal label={`Download files for ${run.label}`} onClose={onClose}>
      {confirmDialog}
      <header className="flex items-start justify-between gap-4 border-b border-border/60 p-6">
        <div>
          <h2 className="text-xl font-semibold text-foreground">
            Download files — {run.label}
          </h2>
          <p className="mt-1 text-sm text-muted-foreground">
            {imported
              ? "Payslips for this run, rendered from the figures you imported."
              : "Reports, statutory uploads, and payslips for this run."}
          </p>
        </div>

        <button
          type="button"
          aria-label="Close"
          className={ICON_BUTTON}
          onClick={onClose}
        >
          <X className="size-4" aria-hidden />
        </button>
      </header>

      <div className="flex-1 overflow-y-auto p-6">
        <div className="mb-5 flex items-center justify-between gap-2 rounded-xl border border-border/60 bg-muted/30 px-3 py-2 text-xs">
          <label className="flex cursor-pointer items-center gap-2 font-medium text-foreground">
            <CheckBox
              checked={allPicked}
              onChange={() =>
                setPicked(allPicked ? new Set() : new Set(everyday.map((item) => item.key)))
              }
              ariaLabel="Select all files"
            />
            Select all ({everyday.length})
          </label>
          <span className="text-muted-foreground">
            {picked.size > 0 ? `${picked.size} selected` : "none"}
          </span>
        </div>

        <div className="space-y-5">
          {grouped.map(({ group, items }) => (
            <section key={group} className="space-y-2">
              <div className="flex items-center justify-between gap-3">
                <h3 className="text-xs font-semibold uppercase tracking-wide text-muted-foreground">
                  {GROUP_LABELS[group]}
                </h3>
                {group === "STATUTORY" && items.some((item) => item.zipKey) ? (
                  <button
                    type="button"
                    className={BUTTON_GHOST_SM}
                    disabled={busy !== null}
                    onClick={() => void getStatutoryZip()}
                  >
                    {busy === "statutory-zip" ? (
                      <LoaderCircle className="size-3.5 animate-spin" aria-hidden />
                    ) : (
                      <Download className="size-3.5" aria-hidden />
                    )}
                    Download EPF, SOCSO &amp; PCB (zip)
                  </button>
                ) : null}
              </div>
              {group === "STATUTORY" && zipNote ? (
                <p className="text-xs font-medium text-destructive">{zipNote}</p>
              ) : null}

              {/* The bank file writes this date into the sheet and into the
                  filename the portal parses, so it is chosen here rather than
                  silently defaulted. */}
              {group === "BANK" && hasBankFile ? (
                <div className="flex flex-wrap items-end gap-3 rounded-xl border border-border/60 bg-muted/30 px-3 py-2">
                  <div className="w-44">
                    <label className={`${LABEL} text-xs`} htmlFor="paymentDate">
                      Payment date
                    </label>
                    <input
                      id="paymentDate"
                      type="date"
                      className={INPUT_SM}
                      value={paymentDate}
                      onChange={(e) => setPaymentDate(e.target.value)}
                    />
                  </div>

                  {ocbcWeekend ? (
                    <p className="basis-full text-xs font-medium text-destructive">
                      {formatDay(paymentDate)} is a weekend — OCBC only accepts a working day in
                      Kuala Lumpur.{" "}
                      <button
                        type="button"
                        className="font-semibold underline underline-offset-2"
                        onClick={() => setPaymentDate(previousWeekday(paymentDate))}
                      >
                        Use {formatDay(previousWeekday(paymentDate))}
                      </button>
                    </p>
                  ) : ocbcHoliday ? (
                    <p className="basis-full text-xs font-medium text-warning-foreground">
                      {formatDay(paymentDate)} is {ocbcHoliday.name} in your holiday list. If it's
                      a public holiday in Kuala Lumpur, OCBC will reject the file — pick another day.
                    </p>
                  ) : null}

                  {/* Hong Leong refuses the file without one, so it is asked
                      for here rather than discovered as a 409. OCBC takes it
                      too, but falls back to "SALARY <MON> <YEAR>". */}
                  {needsReference || isOcbc ? (
                    <div className="w-56">
                      <label className={`${LABEL} text-xs`} htmlFor="recipientReference">
                        Recipient reference
                      </label>
                      <input
                        id="recipientReference"
                        type="text"
                        maxLength={20}
                        className={INPUT_SM}
                        value={recipientReference}
                        onChange={(e) => setRecipientReference(e.target.value)}
                      />
                      <p className={`${HINT} text-[11px]`}>
                        What your employees see on their bank statement. Max 20 characters.
                      </p>
                    </div>
                  ) : null}

                  {isOcbc ? (
                    <>
                      <div className="w-28">
                        <label className={`${LABEL} text-xs`} htmlFor="tapeId">
                          Tape ID
                        </label>
                        <input
                          id="tapeId"
                          type="text"
                          inputMode="numeric"
                          maxLength={3}
                          className={INPUT_SM}
                          value={tapeId}
                          onChange={(e) => setTapeId(e.target.value.replace(/\D/g, ""))}
                        />
                        <p className={`${HINT} text-[11px]`}>001–999, new for each file on the same date.</p>
                      </div>
                      <label className="flex max-w-xs items-start gap-2 pb-1 text-xs text-foreground">
                        <input
                          type="checkbox"
                          className="mt-0.5"
                          checked={idCheck}
                          onChange={(e) => setIdCheck(e.target.checked)}
                        />
                        <span>
                          <span className="font-semibold">ID check</span>
                          <span className={`${HINT} block text-[11px]`}>
                            The employee's bank matches their IC or passport to the account before crediting.
                            Safer, but mismatches get rejected.
                          </span>
                        </span>
                      </label>
                    </>
                  ) : null}

                  {isOcbc ? (
                    <div className="flex basis-full flex-wrap items-end gap-3 border-t border-border/60 pt-2">
                      <p className="basis-full text-xs font-semibold text-foreground">
                        OCBC statutory payments (EPF, SOCSO, EIS, PCB)
                      </p>
                      <div className="w-44">
                        <label className={`${LABEL} text-xs`} htmlFor="statutoryDate">
                          Debit date
                        </label>
                        <input
                          id="statutoryDate"
                          type="date"
                          className={INPUT_SM}
                          value={statutoryDate}
                          onChange={(e) => setStatutoryDate(e.target.value)}
                        />
                        <p className={`${HINT} text-[11px]`}>Due by the 15th of next month.</p>
                      </div>
                      <div className="w-40">
                        <label className={`${LABEL} text-xs`} htmlFor="statutoryTape">
                          First tape ID
                        </label>
                        <input
                          id="statutoryTape"
                          type="text"
                          inputMode="numeric"
                          maxLength={3}
                          className={INPUT_SM}
                          value={statutoryTape}
                          onChange={(e) => setStatutoryTape(e.target.value.replace(/\D/g, ""))}
                        />
                        <p className={`${HINT} text-[11px]`}>
                          EPF {ocbcStatutoryTape(statutoryTape, 0)}, SOCSO {ocbcStatutoryTape(statutoryTape, 1)}, EIS{" "}
                          {ocbcStatutoryTape(statutoryTape, 2)}, PCB {ocbcStatutoryTape(statutoryTape, 3)}.
                        </p>
                      </div>
                      <label className="flex max-w-xs items-start gap-2 pb-1 text-xs text-foreground">
                        <input
                          type="checkbox"
                          className="mt-0.5"
                          checked={testFile}
                          onChange={(e) => setTestFile(e.target.checked)}
                        />
                        <span>
                          <span className="font-semibold">Test file</span>
                          <span className={`${HINT} block text-[11px]`}>
                            KWSP and PERKESO want one test file accepted before the first live EPF and SOCSO
                            payment. Untick once they've accepted it.
                          </span>
                        </span>
                      </label>
                      {statutoryWeekend ? (
                        <p className="basis-full text-xs font-medium text-destructive">
                          {formatDay(statutoryDate)} is a weekend — OCBC only accepts a working day in Kuala
                          Lumpur.{" "}
                          <button
                            type="button"
                            className="font-semibold underline underline-offset-2"
                            onClick={() => setStatutoryDate(previousWeekday(statutoryDate))}
                          >
                            Use {formatDay(previousWeekday(statutoryDate))}
                          </button>
                        </p>
                      ) : statutoryHoliday ? (
                        <p className="basis-full text-xs font-medium text-warning-foreground">
                          {formatDay(statutoryDate)} is {statutoryHoliday.name} in your holiday list. If it's a
                          public holiday in Kuala Lumpur, OCBC will reject the files — pick another day.
                        </p>
                      ) : null}
                    </div>
                  ) : null}
                </div>
              ) : null}

              {/* No bank file at all. Which of the two reasons it is matters:
                  one is a setting nobody filled in, the other is a decision
                  already taken. */}
              {group === "BANK" && !hasBankFile && !imported ? (
                <p className="rounded-xl border border-border/60 bg-muted/30 px-3 py-2.5 text-xs text-muted-foreground">
                  {bankName
                    ? "This company's payroll bank produces no bulk-upload file. Pay the salaries through your bank's own process — the Payment Schedule above lists every account and amount."
                    : "No payroll bank is set, so there is no upload file to generate. Choose one under Payroll Settings → Company Info — it decides which bank's file a run produces."}
                </p>
              ) : null}

              <ul className="space-y-2">
                {items.map((item) => (
                  <li
                    key={item.key}
                    className="flex items-start justify-between gap-3 rounded-xl border border-border/60 bg-card/40 px-3 py-2.5"
                  >
                    <div className="flex min-w-0 items-start gap-3">
                      <span className="mt-0.5">
                        <CheckBox
                          checked={picked.has(item.key)}
                          onChange={() => toggle(item.key)}
                          ariaLabel={`Select ${item.title}`}
                        />
                      </span>
                      <FileText
                        className="mt-1 size-4 shrink-0 text-muted-foreground"
                        aria-hidden
                      />

                      <div className="min-w-0">
                        <p className="text-sm font-medium text-foreground">
                          {item.title}
                          {item.portal ? (
                            <span className="ml-2 text-xs font-normal text-muted-foreground">
                              → {item.portal}
                            </span>
                          ) : null}
                        </p>
                        <p className="mt-0.5 text-xs text-muted-foreground">
                          {item.description}
                        </p>
                        {errors[item.key] ? (
                          <p className="mt-1 text-xs font-medium text-destructive">
                            {errors[item.key]}
                          </p>
                        ) : notes[item.key] ? (
                          <p className="mt-1 text-xs font-medium text-foreground">
                            {notes[item.key]}
                          </p>
                        ) : null}
                      </div>
                    </div>

                    {item.downloadXlsx ? (
                      <div className="flex shrink-0 gap-1.5">
                        <button
                          type="button"
                          className={BUTTON_GHOST_SM}
                          disabled={busy !== null}
                          aria-label={`Download ${item.title} as PDF`}
                          onClick={() => void get(item)}
                        >
                          {busy === item.key ? (
                            <LoaderCircle className="size-3.5 animate-spin" aria-hidden />
                          ) : (
                            <Download className="size-3.5" aria-hidden />
                          )}
                          PDF
                        </button>
                        <button
                          type="button"
                          className={BUTTON_GHOST_SM}
                          disabled={busy !== null}
                          aria-label={`Download ${item.title} as Excel`}
                          onClick={() => void get(item, "xlsx")}
                        >
                          {busy === `${item.key}:xlsx` ? (
                            <LoaderCircle className="size-3.5 animate-spin" aria-hidden />
                          ) : (
                            <Download className="size-3.5" aria-hidden />
                          )}
                          Excel
                        </button>
                      </div>
                    ) : (
                      <button
                        type="button"
                        className={`${BUTTON_GHOST_SM} shrink-0`}
                        disabled={busy !== null}
                        onClick={() => void get(item)}
                      >
                        {busy === item.key ? (
                          <LoaderCircle className="size-3.5 animate-spin" aria-hidden />
                        ) : (
                          <Download className="size-3.5" aria-hidden />
                        )}
                        Download
                      </button>
                    )}
                  </li>
                ))}
              </ul>

              {/* Emailing isn't a download — it can half-succeed the same way
                  a download batch does, so its result is a sent/failed
                  breakdown rather than the shared per-item error above. */}
              {group === "PAYSLIPS" ? (
                <div className="rounded-xl border border-border/60 bg-card/40 px-3 py-2.5">
                  <div className="flex items-start justify-between gap-3">
                    <div className="min-w-0">
                      <p className="text-sm font-medium text-foreground">
                        Email every payslip to its employee
                      </p>
                      <p className="mt-0.5 text-xs text-muted-foreground">
                        Sends each employee their own payslip PDF by email. One address
                        bouncing does not stop the rest from going out.
                      </p>
                      {!run.payslipsReleased ? (
                        <p className="mt-1 text-xs font-medium text-amber-700 dark:text-amber-300">
                          Release the payslips to employees first (the button on the run).
                        </p>
                      ) : null}
                      {emailError ? (
                        <p className="mt-1 text-xs font-medium text-destructive">{emailError}</p>
                      ) : emailResult ? (
                        <div className="mt-1.5 text-xs">
                          <p className="font-medium text-foreground">
                            Sent {emailResult.sent}
                            {emailResult.failed.length > 0
                              ? `, ${emailResult.failed.length} failed`
                              : ""}
                            .
                          </p>
                          {emailResult.failed.length > 0 ? (
                            <ul className="mt-1 space-y-0.5 text-destructive">
                              {emailResult.failed.slice(0, 8).map((f) => (
                                <li key={f.employeeName}>
                                  {f.employeeName}: {f.reason}
                                </li>
                              ))}
                            </ul>
                          ) : null}
                        </div>
                      ) : null}
                    </div>

                    <button
                      type="button"
                      className={`${BUTTON_GHOST_SM} shrink-0`}
                      disabled={emailBusy || !run.payslipsReleased}
                      title={
                        run.payslipsReleased
                          ? undefined
                          : "Release the payslips to employees first"
                      }
                      onClick={() => void sendAllPayslips()}
                    >
                      {emailBusy ? (
                        <LoaderCircle className="size-3.5 animate-spin" aria-hidden />
                      ) : (
                        <Mail className="size-3.5" aria-hidden />
                      )}
                      Email all
                    </button>
                  </div>
                </div>
              ) : null}
            </section>
          ))}
        </div>
      </div>

      <footer className="flex flex-wrap items-center justify-between gap-3 border-t border-border/60 p-6">
        <button
          type="button"
          className={BUTTON}
          disabled={picked.size === 0 || busy !== null}
          onClick={() => void getPicked()}
        >
          {busy === "batch" ? (
            <LoaderCircle className="size-4 animate-spin" aria-hidden />
          ) : (
            <Download className="size-4" aria-hidden />
          )}
          {picked.size === 0 ? "Download selected" : `Download ${picked.size} selected`}
        </button>

        <button type="button" className={BUTTON_GHOST} onClick={onClose}>
          Close
        </button>
      </footer>
    </ModalPortal>
  );
}
