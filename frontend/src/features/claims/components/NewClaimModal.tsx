import { type FormEvent, useEffect, useMemo, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { ApiError } from "@/shared/lib/api-client";
import {
  ArrowLeft,
  ArrowRight,
  Building2,
  FileText,
  LoaderCircle,
  Sparkles,
  MapPin,
  Receipt,
  TriangleAlert,
  Upload,
  Wallet,
  X,
} from "lucide-react";
import {
  createClaim,
  updateClaim,
  analyzeClaimReceipt,
  analyzeMileageScreenshot,
  loadClaimReceiptObjectUrl,
  openClaimReceipt,
  uploadClaimReceipt,
  type AnalyzeMileageResponse,
  type AnalyzeReceiptResponse,
  type Claim,
  type MileageExtraction,
  type CreateClaimRequest,
} from "../api";
import {
  getAccounts,
  getOrganization,
  getMyProjects,
  type ChartOfAccount,
  type Organization,
  type Project,
} from "@/features/settings/api";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/shared/components/ui/select";
import { useCachedQuery } from "@/shared/lib/use-cached-query";
import { Skeleton } from "@/shared/components/Skeleton";
import { businessToday } from "@/shared/lib/business-day";
import { useAccountTerms } from "@/features/settings/lib/account-terms";

type FlowStep = "payment" | "type" | "receipt" | "form";
type ClaimType = "EXPENSE" | "MILEAGE";
type PaymentType = "PERSONAL" | "COMPANY";

// Everything is priced in ringgit for now. One constant so a claim, a
// pre-fill fallback and the copy that explains it cannot disagree.
const DEFAULT_CURRENCY = "MYR";

const INPUT =
  "h-12 w-full rounded-2xl border border-border bg-white/80 px-4 text-sm shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary";
// iPhone Safari draws a date input at its own minimum width and centres the
// text; this lets it shrink to the field like the others.
const DATE_INPUT = `${INPUT} block min-w-0 appearance-none text-left`;
const TEXTAREA =
  "min-h-[112px] w-full rounded-2xl border border-border bg-white/80 px-4 py-3 text-sm shadow-sm focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary";
const LABEL = "text-sm font-semibold text-foreground";

export function NewClaimModal({
  onClose,
  onCreated,
  editingClaim,
  onUpdated,
}: {
  onClose: () => void;
  onCreated: (claim: Claim) => void;
  editingClaim?: Claim;
  onUpdated?: (claim: Claim) => void;
}) {
  const isEditing = Boolean(editingClaim);
  const [step, setStep] = useState<FlowStep>(isEditing ? "form" : "payment");
  const [claimType, setClaimType] = useState<ClaimType | null>(
    editingClaim ? toClaimType(editingClaim.claimType) : null,
  );
  const [paymentType, setPaymentType] = useState<PaymentType | null>(
    editingClaim ? toPaymentType(editingClaim.paymentType) : null,
  );
  const [receiptFile, setReceiptFile] = useState<File | null>(null);
  // What OCR read, and where the analyze call already stored the file. Holding
  // the url matters: analyze stores the receipt itself, so submitting must reuse
  // it rather than uploading the same bytes a second time.
  const [scan, setScan] = useState<AnalyzeReceiptResponse | null>(null);
  // The same for a mileage claim's route screenshot.
  const [routeScan, setRouteScan] = useState<AnalyzeMileageResponse | null>(null);
  // Where a FAILED read stored the file. Analyze stores before it reads, and its
  // 502/503 body still carries the url (AI off, provider down) — reuse it on
  // submit instead of uploading the same bytes again and orphaning this copy.
  const [storedByFailedRead, setStoredByFailedRead] = useState<string | null>(null);
  const [supportingFiles, setSupportingFiles] = useState<File[]>([]);

  useEffect(() => {
    const scrollY = window.scrollY;
    const { overflow, position, top, width } = document.body.style;

    document.body.style.overflow = "hidden";
    document.body.style.position = "fixed";
    document.body.style.top = `-${scrollY}px`;
    document.body.style.width = "100%";

    return () => {
      document.body.style.overflow = overflow;
      document.body.style.position = position;
      document.body.style.top = top;
      document.body.style.width = width;
      window.scrollTo(0, scrollY);
    };
  }, []);

  return createPortal(
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-background/80 p-4 backdrop-blur-sm">
      <div
        className="flex max-h-[calc(100svh-2rem)] w-full max-w-[720px] flex-col overflow-hidden rounded-[32px] border border-white/40 bg-card/95 shadow-panel backdrop-blur-xl"
        style={{ minHeight: "min(620px, calc(100svh - 2rem))" }}
      >
        <ModalHeader onClose={onClose} isEditing={isEditing} />

        <div className="nice-scrollbar flex-1 overflow-y-auto overflow-x-hidden px-6 pb-6 pt-0 sm:px-8 sm:pb-8">
          {step === "payment" && !isEditing ? (
            <PaymentStep
              onPick={(type) => {
                setPaymentType(type);
                setStep("type");
              }}
            />
          ) : null}

          {step === "type" && paymentType && !isEditing ? (
            <TypeStep
              onBack={() => {
                setPaymentType(null);
                setStep("payment");
              }}
              onPick={(type) => {
                setClaimType(type);
                setStep("receipt");
              }}
            />
          ) : null}

          {step === "receipt" && claimType && paymentType && !isEditing ? (
            <ReceiptStep
              copy={claimType === "MILEAGE" ? ROUTE_COPY : RECEIPT_COPY}
              receiptFile={receiptFile}
              setReceiptFile={(file) => {
                setReceiptFile(file);
                // A new file invalidates the previous read, and its stored copy.
                setScan(null);
                setRouteScan(null);
                setStoredByFailedRead(null);
              }}
              read={async (file) => {
                // Only this claim type's read may pre-fill the form: one left over
                // from going back and switching type would win on submit.
                setStoredByFailedRead(null);
                try {
                  if (claimType === "MILEAGE") {
                    setScan(null);
                    setRouteScan(await analyzeMileageScreenshot(file));
                  } else {
                    setRouteScan(null);
                    setScan(await analyzeClaimReceipt(file));
                  }
                } catch (e: unknown) {
                  const body = e instanceof ApiError ? e.body : undefined;
                  if (body && typeof body === "object" && "receiptUrl" in body) {
                    const url = (body as { receiptUrl?: unknown }).receiptUrl;
                    if (typeof url === "string" && url) setStoredByFailedRead(url);
                  }
                  throw e;
                }
              }}
              onSkip={() => {
                setScan(null);
                setRouteScan(null);
              }}
              onBack={() => {
                setClaimType(null);
                setScan(null);
                setRouteScan(null);
                setStoredByFailedRead(null);
                setStep("type");
              }}
              onContinue={() => setStep("form")}
            />
          ) : null}

          {step === "form" && claimType && paymentType ? (
            <ClaimDetailsForm
              claimType={claimType}
              paymentType={paymentType}
              receiptFile={receiptFile}
              setReceiptFile={(file) => {
                setReceiptFile(file);
                // A new file invalidates the previous read, and its stored copy.
                setScan(null);
                setRouteScan(null);
                setStoredByFailedRead(null);
              }}
              scan={scan}
              routeScan={routeScan}
              storedByFailedRead={storedByFailedRead}
              supportingFiles={supportingFiles}
              setSupportingFiles={setSupportingFiles}
              onBack={() => setStep("receipt")}
              onClose={onClose}
              onCreated={onCreated}
              editingClaim={editingClaim}
              onUpdated={onUpdated}
            />
          ) : null}
        </div>
      </div>
    </div>,
    document.body,
  );
}

function ModalHeader({ onClose, isEditing }: { onClose: () => void; isEditing: boolean }) {
  return (
    <div className="mb-6 flex shrink-0 items-start justify-between gap-4 border-b border-border/60 p-6 pb-4 sm:p-8 sm:pb-4">
      <div>
        <h2 className="text-2xl font-black text-foreground">
          {isEditing ? "Edit claim" : "Submit a claim"}
        </h2>
        <p className="mt-1 text-sm text-muted-foreground">
          {isEditing
            ? "Update the details before this claim is approved."
            : "Choose how it was paid, then enter the claim details."}
        </p>
      </div>
      <button
        type="button"
        aria-label="Close"
        onClick={onClose}
        className="flex h-10 w-10 shrink-0 items-center justify-center rounded-full text-muted-foreground transition hover:bg-muted hover:text-foreground"
      >
        <X className="h-4 w-4" />
      </button>
    </div>
  );
}

function PaymentStep({ onPick }: { onPick: (type: PaymentType) => void }) {
  return (
    <section className="space-y-5">
      <StepIntro
        eyebrow="Step 1 - How was this paid?"
        title="Who paid for this?"
        description="Pick whether you paid personally or it was already paid with company money."
      />
      <div className="grid gap-3 sm:grid-cols-2">
        <ChoiceCard
          icon={<Wallet className="h-5 w-5" />}
          title="My own money"
          description="You paid personally and need to be reimbursed."
          onClick={() => onPick("PERSONAL")}
        />
        <ChoiceCard
          icon={<Building2 className="h-5 w-5" />}
          title="Company money"
          description="Already paid from a company card, cash, or bank account."
          onClick={() => onPick("COMPANY")}
        />
      </div>
    </section>
  );
}

function TypeStep({
  onPick,
  onBack,
}: {
  onPick: (type: ClaimType) => void;
  onBack: () => void;
}) {
  return (
    <section className="space-y-5">
      <StepWithBack
        eyebrow="Step 2 - Pick a claim type"
        title="What kind of claim is this?"
        onBack={onBack}
      />
      <div className="grid gap-3 sm:grid-cols-2">
        <ChoiceCard
          icon={<Receipt className="h-5 w-5" />}
          title="Expense claim"
          description="Attach a receipt, then fill amount, account, and business context."
          onClick={() => onPick("EXPENSE")}
        />
        <ChoiceCard
          icon={<MapPin className="h-5 w-5" />}
          title="Mileage claim"
          description="Upload a Google Maps or Waze route screenshot and AI reads the distance, or enter it yourself. Amount is calculated from the mileage rate."
          onClick={() => onPick("MILEAGE")}
        />
      </div>
    </section>
  );
}

// The document step's wording: a receipt for an expense, a route screenshot
// for mileage. Same upload, same AI read, different words.
type DocumentStepCopy = {
  title: string;
  noun: string;
  empty: string;
  attached: string;
  hint: string;
  read: string;
  reading: string;
  /** No file, no going on. The server refuses the claim too. */
  required: boolean;
};

const RECEIPT_COPY: DocumentStepCopy = {
  title: "Attach the main receipt",
  noun: "receipt",
  empty: "Upload main receipt",
  attached: "Main receipt attached",
  hint: "Required. JPG, PNG, WEBP, HEIC, HEIF, or PDF up to 8 MB. AI can read the supplier, amount and date off it so you don't have to type them.",
  read: "Read receipt & continue",
  reading: "Reading receipt…",
  required: true,
};

const ROUTE_COPY: DocumentStepCopy = {
  title: "Attach a route screenshot",
  noun: "screenshot",
  empty: "Upload route screenshot",
  attached: "Route screenshot attached",
  hint: "Optional. Plan the trip in Google Maps or Waze and screenshot the route with its distance. AI reads the distance, start and end, and the screenshot stays on the claim for your approver.",
  read: "Read route & continue",
  reading: "Reading route…",
  required: false,
};

function ReceiptStep({
  copy,
  receiptFile,
  setReceiptFile,
  read,
  onSkip,
  onBack,
  onContinue,
}: {
  copy: DocumentStepCopy;
  receiptFile: File | null;
  setReceiptFile: (file: File | null) => void;
  read: (file: File) => Promise<void>;
  onSkip: () => void;
  onBack: () => void;
  onContinue: () => void;
}) {
  const [reading, setReading] = useState(false);
  const [readError, setReadError] = useState<string | null>(null);
  // HEIC/HEIF are accepted by the API but most browsers can't decode them, and
  // a PDF isn't an <img> at all — so a preview is best-effort and this flips to
  // the filename-only fallback when the image fails to load.
  const [previewBroken, setPreviewBroken] = useState(false);

  const missingFile = copy.required && !receiptFile;

  const isImage = receiptFile?.type.startsWith("image/") ?? false;
  const previewUrl = useMemo(
    () => (receiptFile && isImage ? URL.createObjectURL(receiptFile) : null),
    [receiptFile, isImage],
  );

  // Revoke on change and on unmount, or every re-pick leaks the last blob for
  // as long as the tab lives.
  useEffect(() => {
    setPreviewBroken(false);
    if (!previewUrl) return;
    return () => URL.revokeObjectURL(previewUrl);
  }, [previewUrl]);

  // Read the receipt, then continue either way.
  //
  // A failed read must not block the claim: the endpoint stores the file before
  // it calls the model and returns its url even on failure (kept by the parent's
  // `read`), so the upload is never wasted, and the form still opens for manual
  // entry. Only the pre-fill is lost.
  //
  // A route screenshot is optional: with no file this just continues to the
  // form. An expense can't get here without its receipt (`missingFile`).
  async function scanAndContinue() {
    if (!receiptFile) {
      onContinue();
      return;
    }
    setReading(true);
    setReadError(null);
    try {
      await read(receiptFile);
      onContinue();
    } catch (e: unknown) {
      onSkip();
      setReadError(
        e instanceof Error
          ? `Couldn't read the ${copy.noun} (${e.message}). Fill it in below.`
          : `Couldn't read the ${copy.noun}. Fill it in below.`,
      );
      setReading(false);
    }
  }

  return (
    <section className="space-y-5">
      {/* No going back or swapping the file while it's being read: the read
          finishes later and would put this document on whatever came next. */}
      <StepWithBack
        eyebrow="Step 3 - Main document"
        title={copy.title}
        onBack={reading ? undefined : onBack}
      />
      {/* Once a file is attached the receipt itself replaces the prompt. Reading
          it is about to be done by a model, and the only way to know it picked
          the right document — or that the photo is legible at all — is to see
          it. The whole tile stays the file picker, so tapping the image
          re-opens it. */}
      <label
        htmlFor="claimReceipt"
        className="flex min-h-44 cursor-pointer flex-col items-center justify-center rounded-[28px] border border-dashed border-border/80 bg-surface-low/50 px-5 py-8 text-center transition hover:border-primary/50"
      >
        {receiptFile && previewUrl && !previewBroken ? (
          <>
            <img
              src={previewUrl}
              alt={`Preview: ${receiptFile.name}`}
              onError={() => setPreviewBroken(true)}
              // Contained and capped: a portrait phone photo would otherwise
              // push the buttons off the bottom of the modal.
              className="max-h-64 w-auto max-w-full rounded-2xl border border-border/60 bg-background object-contain shadow-sm"
            />
            <p className="mt-3 max-w-full truncate text-xs font-medium text-muted-foreground">
              {receiptFile.name}
            </p>
            <p className="mt-1 text-xs font-semibold text-primary">Tap to choose a different file</p>
          </>
        ) : (
          <>
            <div className="grid h-12 w-12 place-items-center rounded-2xl bg-primary/10 text-primary">
              {receiptFile ? <FileText className="h-5 w-5" /> : <Upload className="h-5 w-5" />}
            </div>
            <p className="mt-4 text-sm font-bold text-foreground">
              {receiptFile ? copy.attached : copy.empty}
            </p>
            {receiptFile ? (
              <>
                <p className="mt-1 max-w-full truncate text-xs font-medium text-muted-foreground">
                  {receiptFile.name}
                </p>
                <p className="mt-1 max-w-sm text-xs leading-5 text-muted-foreground">
                  {isImage
                    ? "This format can't be previewed here, but it will still be read."
                    : "PDFs can't be previewed here, but they will still be read."}
                </p>
              </>
            ) : (
              <p className="mt-1 max-w-sm text-xs leading-5 text-muted-foreground">{copy.hint}</p>
            )}
          </>
        )}
      </label>
      <input
        id="claimReceipt"
        type="file"
        accept="image/jpeg,image/png,image/webp,image/heic,image/heif,application/pdf"
        className="sr-only"
        disabled={reading}
        onChange={(event) => setReceiptFile(event.target.files?.[0] ?? null)}
      />
      {readError ? (
        <p className="text-sm font-medium text-destructive">{readError}</p>
      ) : null}

      <div className="flex flex-col-reverse gap-3 sm:flex-row sm:justify-end">
        {/* Skips the AI read; an attached file is still uploaded with the claim. */}
        <button
          type="button"
          disabled={reading || missingFile}
          onClick={() => {
            onSkip();
            onContinue();
          }}
          className="rounded-2xl bg-muted px-4 py-3 text-sm font-semibold text-muted-foreground transition hover:text-foreground disabled:opacity-50"
        >
          Skip AI and fill manually
        </button>
        <button
          type="button"
          disabled={reading || missingFile}
          onClick={() => void scanAndContinue()}
          className="inline-flex items-center justify-center gap-2 rounded-2xl bg-primary px-5 py-3 text-sm font-semibold text-primary-foreground shadow-[0_12px_30px_rgba(76,26,134,0.18)] transition hover:bg-primary/90 disabled:opacity-60"
        >
          {reading ? <LoaderCircle className="h-4 w-4 animate-spin" /> : <Sparkles className="h-4 w-4" />}
          {reading ? copy.reading : receiptFile ? copy.read : "Continue"}
          {reading ? null : <ArrowRight className="h-4 w-4" />}
        </button>
      </div>
    </section>
  );
}

function ClaimDetailsForm({
  claimType,
  paymentType,
  receiptFile,
  setReceiptFile,
  scan,
  routeScan,
  storedByFailedRead,
  supportingFiles,
  setSupportingFiles,
  onBack,
  onClose,
  onCreated,
  editingClaim,
  onUpdated,
}: {
  claimType: ClaimType;
  paymentType: PaymentType;
  receiptFile: File | null;
  setReceiptFile: (file: File) => void;
  scan: AnalyzeReceiptResponse | null;
  routeScan: AnalyzeMileageResponse | null;
  /** Where a failed read still stored the main file; reused on submit. */
  storedByFailedRead: string | null;
  supportingFiles: File[];
  setSupportingFiles: (files: File[]) => void;
  onBack: () => void;
  onClose: () => void;
  onCreated: (claim: Claim) => void;
  editingClaim?: Claim;
  onUpdated?: (claim: Claim) => void;
}) {
  const terms = useAccountTerms();
  const isEditing = Boolean(editingClaim);

  // Seeded from the OCR read where there is one. Pre-fill only — every field
  // stays editable, because the model is instructed to return null rather than
  // guess and a receipt can still be misread.
  const read = scan?.extraction ?? null;
  const route = routeScan?.extraction ?? null;

  // Claims carried over from the previous system can hold blank entries; the
  // server ignores them, so the list and the limit do too.
  const existingDocuments = (editingClaim?.supportingDocumentUrls ?? []).filter(
    (url): url is string => Boolean(url && url.trim()),
  );

  // Replacing the receipt after an AI read clears that read, but the fields
  // it filled keep their values — so say where they came from.
  const [readFromReplaced, setReadFromReplaced] = useState(false);

  const [title, setTitle] = useState(editingClaim?.title ?? read?.supplier ?? "");
  const [description, setDescription] = useState(
    editingClaim?.description ?? read?.description ?? route?.description ?? "",
  );
  const [amount, setAmount] = useState(
    editingClaim ? String(editingClaim.amount) : read?.total != null ? String(read.total) : "",
  );
  const [spentAt, setSpentAt] = useState(
    editingClaim?.spentAt
      ? editingClaim.spentAt.slice(0, 10)
      : (read?.date ?? route?.date ?? businessToday()),
  );
  const [projectId, setProjectId] = useState(editingClaim?.projectId ?? "");
  const [chartOfAccountId, setChartOfAccountId] = useState(
    editingClaim?.chartOfAccountId ?? read?.suggestedAccountId ?? "",
  );
  const [payViaAccountId, setPayViaAccountId] = useState(editingClaim?.payViaAccountId ?? "");
  const [spendingAt, setSpendingAt] = useState(
    editingClaim ? (editingClaim.spendingAt ?? "") : (read?.supplier ?? "").slice(0, 200),
  );
  const [spendingWith, setSpendingWith] = useState(editingClaim?.spendingWith ?? "");
  const [distance, setDistance] = useState(
    editingClaim?.distance
      ? String(editingClaim.distance)
      : route?.distance != null
        ? String(route.distance)
        : "",
  );
  const [mileageOriginAddress, setMileageOriginAddress] = useState(
    editingClaim?.mileageOriginAddress ?? route?.origin ?? "",
  );
  const [mileageDestinationAddress, setMileageDestinationAddress] = useState(
    editingClaim?.mileageDestinationAddress ?? route?.destination ?? "",
  );
  const [additionalSupportingFiles, setAdditionalSupportingFiles] = useState<File[]>([]);
  const [projects, setProjects] = useState<Project[]>([]);
  const [accounts, setAccounts] = useState<ChartOfAccount[]>([]);
  const [organization, setOrganization] = useState<Organization | null>(null);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  // All three are reference data, so on a second open the dropdowns are
  // already populated and the form is usable immediately.
  //
  // The employee's OWN projects, not the org's. A claim's project decides
  // which team approves it, so offering one they aren't on produces a claim
  // that routes through a fallback team and is costed to the wrong site — and
  // it shows everyone the names of every project the company runs. Attendance
  // already refuses a clock-in on someone else's project; this is the same rule.
  const projectsQuery = useCachedQuery("/projects/mine", getMyProjects);
  const accountsQuery = useCachedQuery("/accounts", getAccounts);
  const orgQuery = useCachedQuery("/organizations/current", getOrganization);

  // What the claim will actually be denominated in.
  //
  // This used to show the receipt's own currency, which is not what gets
  // saved: the server stamps the org default and CreateClaimDto carries no
  // currency at all. A USD receipt therefore displayed "USD · set in Claims →
  // Settings" on an org whose setting said MYR, and the claim came back MYR.
  //
  // An existing claim keeps the code it was stamped with; a new one shows the
  // org's current default. DEFAULT_CURRENCY is only the stand-in for the tick
  // before the org loads.
  const currency =
    editingClaim?.currency ?? organization?.defaultCurrency ?? DEFAULT_CURRENCY;

  // The receipt was priced in something else. The amount still has to be
  // entered in the org's currency, so this is worth saying rather than leaving
  // the employee to notice two different codes on one screen.
  const receiptCurrency = read?.detectedCurrency?.toUpperCase() ?? null;
  const foreignReceipt =
    receiptCurrency !== null && receiptCurrency !== currency.toUpperCase();

  useEffect(() => {
    setProjects((projectsQuery.data ?? []).filter((p) => !p.isArchived));
  }, [projectsQuery.data]);
  useEffect(() => {
    setAccounts((accountsQuery.data ?? []).filter((a) => !a.isArchived));
  }, [accountsQuery.data]);
  useEffect(() => {
    setOrganization(orgQuery.data ?? null);
  }, [orgQuery.data]);

  const visibleAccounts = useMemo(
    () =>
      accounts.filter((account) =>
        claimType === "MILEAGE"
          ? account.allowMileageClaim
          : account.isSelectable && account.type !== "BANK",
      ),
    [accounts, claimType],
  );
  const bankAccounts = useMemo(
    // Only the banks an admin ticked — on a bank, "selectable" means offered here.
    () => accounts.filter((account) => account.type === "BANK" && account.isSelectable),
    [accounts],
  );
  const selectedAccount = visibleAccounts.find((a) => a.id === chartOfAccountId) ?? null;
  const mileageRate =
    claimType === "MILEAGE"
      ? selectedAccount?.mileageRate ?? organization?.defaultMileageRate ?? 0
      : 0;
  const distanceNumber = Number(distance);
  const computedMileageAmount =
    claimType === "MILEAGE" && distanceNumber > 0 && mileageRate > 0
      ? Math.round(distanceNumber * mileageRate * 100) / 100
      : 0;
  const liveAmount = claimType === "MILEAGE" ? computedMileageAmount : Number(amount);
  const overLimit =
    selectedAccount?.limitAmount != null &&
    Number.isFinite(liveAmount) &&
    liveAmount > selectedAccount.limitAmount;
  // The main document this claim will be sent with, wherever it came from.
  const storedReceiptUrl =
    scan?.receiptUrl ??
    routeScan?.receiptUrl ??
    storedByFailedRead ??
    (editingClaim?.receiptUrl || null);
  const receiptRequired = claimType === "EXPENSE";
  // A trip has no merchant, so only a company-paid mileage claim needs one.
  const spendingAtRequired = claimType === "EXPENSE" || paymentType === "COMPANY";
  const canSubmit =
    (!receiptRequired || Boolean(receiptFile || storedReceiptUrl)) &&
    (!spendingAtRequired || Boolean(spendingAt.trim())) &&
    Boolean(title.trim()) &&
    Boolean(description.trim()) &&
    Boolean(spentAt) &&
    Boolean(chartOfAccountId) &&
    (claimType === "EXPENSE"
      ? Number(amount) > 0
      : distanceNumber > 0 &&
        mileageRate > 0 &&
        mileageOriginAddress.trim().length > 0 &&
        mileageDestinationAddress.trim().length > 0) &&
    (paymentType === "PERSONAL" || payViaAccountId.length > 0);

  async function handleSubmit(e: FormEvent) {
    e.preventDefault();

    // The project decides which team approves the claim and what it's costed
    // against, so it can't be left blank by anyone who has one to pick. The
    // server enforces the same rule; this just says so before the round trip.
    if (projects.length > 0 && !projectId) {
      setError("Pick the project this claim belongs to.");
      return;
    }

    setSaving(true);
    setError(null);

    try {
      const existingSupportingDocumentUrls = existingDocuments;
      // Analyze already stored this exact file and gave us its url — uploading
      // again would leave two copies on disk and charge the claim the second.
      const storedByRead = scan?.receiptUrl ?? routeScan?.receiptUrl ?? storedByFailedRead ?? null;
      const uploadedReceipt = storedByRead
        ? { receiptUrl: storedByRead }
        : receiptFile
          ? await uploadClaimReceipt(receiptFile)
          : null;
      const filesToUpload = isEditing ? additionalSupportingFiles : supportingFiles;
      const uploadedSupportingDocuments = await Promise.all(filesToUpload.map((file) => uploadClaimReceipt(file)));
      const supportingDocumentUrls = [
        ...existingSupportingDocumentUrls,
        ...uploadedSupportingDocuments.map((doc) => doc.receiptUrl),
      ];
      const body: CreateClaimRequest = {
        title: title.trim(),
        description: description.trim(),
        category: claimType === "MILEAGE" ? "TRANSPORT" : "OTHER",
        spentAt: new Date(`${spentAt}T00:00:00`).toISOString(),
        claimType,
        paymentType,
        projectId: projectId || undefined,
        chartOfAccountId,
        payViaAccountId: paymentType === "COMPANY" ? payViaAccountId : undefined,
        spendingAt: spendingAt.trim() || undefined,
        spendingWith: spendingWith.trim() || undefined,
        receiptUrl: uploadedReceipt?.receiptUrl ?? editingClaim?.receiptUrl ?? undefined,
        supportingDocumentUrls,
      };

      if (claimType === "EXPENSE") {
        body.amount = Number(amount);
      } else {
        body.distance = Number(distance);
        body.mileageOriginAddress = mileageOriginAddress.trim();
        body.mileageDestinationAddress = mileageDestinationAddress.trim();
      }

      const claim = editingClaim
        ? await updateClaim(editingClaim.id, body)
        : await createClaim(body);
      if (editingClaim) onUpdated?.(claim);
      else onCreated(claim);
      onClose();
    } catch (err) {
      setError(err instanceof Error ? err.message : `Could not ${isEditing ? "update" : "create"} claim`);
    } finally {
      setSaving(false);
    }
  }

  return (
    <form onSubmit={handleSubmit} className="space-y-5">
      <StepWithBack
        eyebrow={isEditing ? "Edit before approval" : "Final step - Claim details"}
        title={claimType === "MILEAGE" ? "Mileage details" : "Expense details"}
        onBack={isEditing ? undefined : onBack}
      />

      <div className="rounded-2xl border border-border/70 bg-surface-low/50 px-4 py-3 text-sm">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <span className="font-semibold text-foreground">
            {paymentType === "COMPANY" ? "Company money" : "My own money"}
          </span>
          <span className="text-[11px] font-semibold uppercase tracking-[0.14em] text-muted-foreground">
            {claimType === "MILEAGE" ? "Mileage claim" : "Expense claim"}
          </span>
        </div>
      </div>

      {/* Say where these values came from. A pre-filled form that doesn't
          explain itself invites the employee to trust a reading of a photo —
          and it is the employee who signs the claim, not the model. */}
      {read ? (
        <div className="flex gap-3 rounded-2xl border border-primary/25 bg-primary/5 px-4 py-3">
          <Sparkles className="mt-0.5 h-4 w-4 shrink-0 text-primary" />
          <div className="min-w-0 text-xs">
            <p className="font-bold text-primary">Filled in from your receipt</p>
            <p className="mt-0.5 text-muted-foreground">
              Check every field before submitting &mdash; especially the amount.
              {read.currencyWasOverridden
                ? ` The currency wasn't readable, so ${currency.toUpperCase()} was used.`
                : foreignReceipt
                  ? ` The receipt is in ${receiptCurrency}, but claims are recorded in ${currency.toUpperCase()} — enter the amount in ${currency.toUpperCase()}.`
                  : ""}
            </p>
          </div>
        </div>
      ) : null}

      {route ? <RouteReadNote route={route} /> : null}

      {/* grid-cols-1 (minmax(0, 1fr)), not the implicit auto column: iPhone
          Safari gives a date input a minimum width, and an auto column grew to
          fit it, so the whole form slid sideways. */}
      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
        <label className="space-y-3 sm:col-span-2">
          <span className={LABEL}>Title</span>
          <input
            required
            value={title}
            onChange={(e) => setTitle(e.target.value)}
            placeholder={claimType === "MILEAGE" ? "Client visit" : "Client dinner"}
            className={INPUT}
          />
        </label>

        <SelectField
          label={claimType === "MILEAGE" ? `Mileage ${terms.singular.toLowerCase()}` : terms.singular}
          placeholder={
            claimType === "MILEAGE"
              ? `Select mileage ${terms.singular.toLowerCase()}`
              : `Select ${terms.singular.toLowerCase()}`
          }
          value={chartOfAccountId}
          onValueChange={setChartOfAccountId}
          options={visibleAccounts.map((account) => ({
            value: account.id,
            label: `${account.code} - ${account.name}`,
          }))}
          emptyMessage={
            claimType === "MILEAGE"
              ? `No mileage ${terms.singular.toLowerCase()} enabled yet. Ask your admin to switch on mileage for one.`
              : `No ${terms.singular.toLowerCase()} enabled yet.`
          }
          loading={accountsQuery.loading}
        />

        {/* Required when they're on a project, hidden entirely when they're
            not — an empty dropdown asks a question with no answers, and
            requiring one would lock an unassigned employee out of claiming
            altogether. Matches the previous system.
            While the list is still loading neither is known yet, so the row is
            held rather than appearing into the middle of the form. */}
        {projectsQuery.loading || projects.length > 0 ? (
          <SelectField
            label="Project"
            placeholder="Select project"
            value={projectId}
            onValueChange={setProjectId}
            options={projects.map((project) => ({ value: project.id, label: project.name }))}
            loading={projectsQuery.loading}
          />
        ) : null}

        {claimType === "EXPENSE" ? (
          <>
            <label className="space-y-3">
              <span className={LABEL}>Amount</span>
              <input
                required
                min="0.01"
                step="0.01"
                type="number"
                value={amount}
                onChange={(e) => setAmount(e.target.value)}
                className={INPUT}
              />
            </label>
            <label className="space-y-3">
              <span className={LABEL}>Expense date</span>
              <input
                required
                type="date"
                value={spentAt}
                onChange={(e) => setSpentAt(e.target.value)}
                className={DATE_INPUT}
              />
            </label>
          </>
        ) : (
          <>
            <label className="space-y-3">
              <span className={LABEL}>
                Distance ({organization?.mileageUnit === "MILE" ? "miles" : "km"})
              </span>
              <input
                required
                min="0.01"
                step="0.01"
                type="number"
                value={distance}
                onChange={(e) => setDistance(e.target.value)}
                className={INPUT}
              />
            </label>
            <label className="space-y-3">
              <span className={LABEL}>Trip date</span>
              <input
                required
                type="date"
                value={spentAt}
                onChange={(e) => setSpentAt(e.target.value)}
                className={DATE_INPUT}
              />
            </label>
            <label className="space-y-3">
              <span className={LABEL}>From</span>
              <input
                required
                value={mileageOriginAddress}
                onChange={(e) => setMileageOriginAddress(e.target.value)}
                className={INPUT}
              />
            </label>
            <label className="space-y-3">
              <span className={LABEL}>To</span>
              <input
                required
                value={mileageDestinationAddress}
                onChange={(e) => setMileageDestinationAddress(e.target.value)}
                className={INPUT}
              />
            </label>
          </>
        )}

        {/* Read-only: claims are denominated in the org's default currency and
            the server stamps it. This was a free-text box, which is how a USD
            claim got filed against a Xero org subscribed only to MYR — a
            mistake that surfaced only when the bill was refused. */}
        <label className="space-y-3">
          <span className={LABEL}>Currency</span>
          <p className={`${INPUT} flex items-center text-muted-foreground`}>
            {currency.toUpperCase()}
            <span className="ml-2 text-xs">· set in Claims → Settings</span>
          </p>
        </label>

        {paymentType === "COMPANY" ? (
          <SelectField
            label="Company bank account"
            placeholder="Select company bank account"
            value={payViaAccountId}
            onValueChange={setPayViaAccountId}
            options={bankAccounts.map((account) => ({
              value: account.id,
              label: `${account.code} - ${account.name}`,
            }))}
            emptyMessage="No company bank account enabled yet."
            loading={accountsQuery.loading}
          />
        ) : null}

        <label className="space-y-3">
          <span className={LABEL}>
            Spending at{" "}
            <span className="font-normal text-muted-foreground">
              {spendingAtRequired ? "(required)" : "(optional)"}
            </span>
          </span>
          <input
            required={spendingAtRequired}
            maxLength={200}
            value={spendingAt}
            onChange={(e) => setSpendingAt(e.target.value)}
            placeholder="Merchant or vendor"
            className={INPUT}
          />
        </label>

        <label className="space-y-3">
          <span className={LABEL}>
            Spending with <span className="font-normal text-muted-foreground">(optional)</span>
          </span>
          <input
            maxLength={200}
            value={spendingWith}
            onChange={(e) => setSpendingWith(e.target.value)}
            placeholder="Client, vendor, or team"
            className={INPUT}
          />
        </label>

        <label className="space-y-3 sm:col-span-2">
          <span className={LABEL}>Business context</span>
          <textarea
            required
            value={description}
            onChange={(e) => setDescription(e.target.value)}
            placeholder="Describe why this expense was needed for work."
            className={TEXTAREA}
          />
        </label>
      </div>

      {claimType === "MILEAGE" ? (
        <InfoBox>
          {mileageRate > 0
            ? distanceNumber > 0
              ? `${distanceNumber.toFixed(2)} ${organization?.mileageUnit === "MILE" ? "miles" : "km"} x ${mileageRate} = ${computedMileageAmount.toFixed(2)}`
              : `Rate: ${mileageRate} per ${organization?.mileageUnit === "MILE" ? "mile" : "km"}`
            : "No mileage rate configured. Ask your admin to set it in mileage claim settings."}
        </InfoBox>
      ) : null}

      <MainReceiptField
        label={claimType === "MILEAGE" ? "Route screenshot" : "Main receipt"}
        file={receiptFile}
        storedUrl={storedReceiptUrl}
        required={receiptRequired}
        onPick={(file) => {
          if (read || route) setReadFromReplaced(true);
          setReceiptFile(file);
        }}
      />
      {readFromReplaced ? (
        <p className="flex items-start gap-2 rounded-2xl border border-amber-300/60 bg-amber-50 px-4 py-3 text-sm text-amber-700">
          <TriangleAlert className="mt-0.5 h-4 w-4 shrink-0" />
          <span>
            {claimType === "MILEAGE"
              ? "The trip above was read from the screenshot you replaced. Check it against the new one, especially the distance."
              : "The details above were read from the receipt you replaced. Check them against the new one, especially the amount and date."}
          </span>
        </p>
      ) : null}

      {!isEditing ? (
        <SupportingDocumentsField
          label="Supporting documents"
          hint="Optional: invoices, approvals, secondary receipts, or other supporting files."
          files={supportingFiles}
          onChange={setSupportingFiles}
          attached={0}
        />
      ) : null}

      {isEditing ? (
        <SupportingDocumentsField
          label="Supporting documents"
          hint={
            existingDocuments.length
              ? "Already attached ones are kept. Tap one to open it, or add more."
              : "Optional: invoices, approvals, secondary receipts, or other supporting files."
          }
          files={additionalSupportingFiles}
          onChange={setAdditionalSupportingFiles}
          attached={existingDocuments.length}
          existing={existingDocuments}
        />
      ) : null}

      {overLimit && selectedAccount ? (
        <p className="flex items-start gap-2 rounded-2xl border border-amber-300/60 bg-amber-50 px-4 py-3 text-sm text-amber-700">
          <TriangleAlert className="mt-0.5 h-4 w-4 shrink-0" />
          <span>
            This is over the {selectedAccount.code} spend limit of {currency.toUpperCase()}{" "}
            {selectedAccount.limitAmount}. You can still submit it. It will be flagged for review.
          </span>
        </p>
      ) : null}

      {error ? (
        <p className="rounded-2xl border border-destructive/20 bg-destructive/5 px-4 py-3 text-sm text-destructive">
          {error}
        </p>
      ) : null}

      <div className="flex flex-col-reverse gap-3 sm:flex-row sm:justify-end">
        <button
          type="button"
          onClick={onClose}
          className="rounded-2xl bg-muted px-4 py-3 text-sm font-semibold text-muted-foreground transition hover:text-foreground"
        >
          Cancel
        </button>
        <button
          type="submit"
          data-track={isEditing ? "claims.save-changes" : "claims.submit"}
          disabled={saving || !canSubmit}
          className="inline-flex items-center justify-center gap-2 rounded-2xl bg-primary px-5 py-3 text-sm font-semibold text-primary-foreground shadow-[0_12px_30px_rgba(76,26,134,0.18)] transition hover:bg-primary/90 disabled:pointer-events-none disabled:opacity-50"
        >
          {saving ? <LoaderCircle className="h-4 w-4 animate-spin" /> : null}
          {isEditing ? "Save changes" : "Submit claim"}
        </button>
      </div>
    </form>
  );
}

// Where a mileage form's values came from. Like the receipt note, it's there
// because the employee signs the claim, not the model — and a screenshot shows
// the route planned, so it asks them to check it's the one they drove.
function RouteReadNote({ route }: { route: MileageExtraction }) {
  if (!route.isRoute) {
    return (
      <p className="flex items-start gap-2 rounded-2xl border border-amber-300/60 bg-amber-50 px-4 py-3 text-sm text-amber-700">
        <TriangleAlert className="mt-0.5 h-4 w-4 shrink-0" />
        <span>
          This doesn't look like a route screenshot, so nothing was filled in. Enter the trip below; the
          screenshot stays attached.
        </span>
      </p>
    );
  }

  const unit = (u: "KM" | "MILE") => (u === "MILE" ? "miles" : "km");
  const notes = [
    route.via ? `Route via ${route.via.replace(/^via\s+/i, "")}.` : null,
    route.detectedDistance != null && route.detectedUnit && route.detectedUnit !== route.unit
      ? `The screenshot showed ${route.detectedDistance} ${unit(route.detectedUnit)}, converted to ${unit(route.unit)}.`
      : null,
    route.distance == null ? "The distance couldn't be read, so enter it yourself." : null,
    route.otherRoutesShown ? "It showed more than one route; the highlighted one was read." : null,
    !route.origin ? "The start wasn't an address (e.g. \"Your location\"), so enter where you set off from." : null,
  ].filter(Boolean);

  return (
    <div className="flex gap-3 rounded-2xl border border-primary/25 bg-primary/5 px-4 py-3">
      <Sparkles className="mt-0.5 h-4 w-4 shrink-0 text-primary" />
      <div className="min-w-0 text-xs">
        <p className="font-bold text-primary">Filled in from your route screenshot</p>
        <p className="mt-0.5 text-muted-foreground">
          Check the distance, and that this is the route you actually drove. {notes.join(" ")}
        </p>
        {route.travelMode ? (
          <p className="mt-1 font-semibold text-amber-700">
            This route is for {route.travelMode.toLowerCase()}, not driving. Mileage is normally claimed for a
            driving route.
          </p>
        ) : null}
      </div>
    </div>
  );
}

// A readable name for a stored document: the file name when it's kept here,
// a numbered label when it lives in Xero Files (its url carries only an id).
function storedDocumentName(url: string, index: number) {
  if (url.includes("/xero/")) return `Supporting document ${index + 1}`;
  return url.split("/").pop() || `Supporting document ${index + 1}`;
}

// Opens a file the employee picked but hasn't sent yet, in a new tab — PDFs
// and images show in the browser's own viewer.
function openLocalFile(file: File) {
  const url = URL.createObjectURL(file);
  window.open(url, "_blank", "noopener,noreferrer");
  window.setTimeout(() => URL.revokeObjectURL(url), 60_000);
}

// The server keeps at most this many per claim (ClaimsService), counting the
// ones already on a claim being edited.
const MAX_SUPPORTING_DOCUMENTS = 10;

// Each pick ADDS to the list — choosing files a second time must not drop the
// first batch. Every file is listed with its own remove button.
function SupportingDocumentsField({
  label,
  hint,
  files,
  onChange,
  attached,
  existing = [],
}: {
  label: string;
  hint: string;
  files: File[];
  onChange: (files: File[]) => void;
  /** Already on the claim being edited — they count towards the limit. */
  attached: number;
  /** Their stored urls, listed so they can be opened (kept as they are). */
  existing?: string[];
}) {
  const max = Math.max(0, MAX_SUPPORTING_DOCUMENTS - attached);
  const inputRef = useRef<HTMLInputElement | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const full = files.length >= max;

  function add(picked: File[]) {
    // The same file picked twice is attached once.
    const key = (f: File) => `${f.name}|${f.size}|${f.lastModified}`;
    const seen = new Set(files.map(key));
    const fresh = picked.filter((f) => !seen.has(key(f)) && seen.add(key(f)));
    const room = Math.max(0, max - files.length);
    onChange([...files, ...fresh.slice(0, room)]);
    setNotice(
      fresh.length > room
        ? `A claim can have ${MAX_SUPPORTING_DOCUMENTS} supporting documents${
            attached > 0 ? ` (${attached} already attached)` : ""
          } — ${fresh.length - room} not added.`
        : null,
    );
  }

  return (
    <div className="space-y-2 sm:col-span-2">
      <div>
        <p className={LABEL}>{label}</p>
        <p className="mt-1 text-xs text-muted-foreground">{hint}</p>
      </div>
      <button
        type="button"
        onClick={() => inputRef.current?.click()}
        disabled={full}
        className="flex h-12 w-full items-center gap-3 rounded-2xl border border-border bg-white/80 px-4 text-left text-sm shadow-sm transition hover:border-primary/50 hover:bg-card disabled:pointer-events-none disabled:opacity-50"
      >
        <Upload className="h-4 w-4 shrink-0 text-primary" />
        <span className="min-w-0 flex-1 truncate text-muted-foreground">
          {full
            ? `${MAX_SUPPORTING_DOCUMENTS} of ${MAX_SUPPORTING_DOCUMENTS} attached — the most a claim can have`
            : files.length + existing.length > 0
              ? "Tap to add more"
              : "Tap to add supporting documents"}
        </span>
      </button>
      {notice ? <p className="text-xs font-medium text-warning-foreground">{notice}</p> : null}
      {existing.length > 0 ? (
        <ul className="space-y-1.5">
          {existing.map((url, i) => (
            <li key={url}>
              <button
                type="button"
                onClick={() => {
                  setNotice(null);
                  openClaimReceipt(url).catch(() =>
                    setNotice("Couldn't open that document just now. Please try again later."),
                  );
                }}
                title="Open this document"
                className="flex w-full items-center gap-3 rounded-2xl border border-border/70 bg-surface-low/50 px-4 py-2.5 text-left text-sm font-semibold text-foreground transition hover:border-primary/50 hover:text-primary"
              >
                <FileText className="h-4 w-4 shrink-0 text-primary" />
                <span className="min-w-0 flex-1 truncate">{storedDocumentName(url, i)}</span>
                <span className="shrink-0 text-xs font-medium text-muted-foreground">Attached</span>
              </button>
            </li>
          ))}
        </ul>
      ) : null}
      {files.length > 0 ? (
        <ul className="space-y-1.5">
          {files.map((file, i) => (
            <li
              key={`${file.name}|${file.size}|${file.lastModified}`}
              className="flex items-center gap-3 rounded-2xl border border-border/70 bg-surface-low/50 px-4 py-2.5"
            >
              <button
                type="button"
                onClick={() => openLocalFile(file)}
                title={`Open ${file.name}`}
                className="flex min-w-0 flex-1 items-center gap-3 text-left text-sm font-semibold text-foreground hover:text-primary"
              >
                <FileText className="h-4 w-4 shrink-0 text-primary" />
                <span className="min-w-0 flex-1 truncate">{file.name}</span>
              </button>
              <button
                type="button"
                onClick={() => {
                  onChange(files.filter((_, j) => j !== i));
                  setNotice(null);
                }}
                aria-label={`Remove ${file.name}`}
                className="grid h-7 w-7 shrink-0 place-items-center rounded-full text-muted-foreground transition hover:bg-muted hover:text-foreground"
              >
                <X className="h-3.5 w-3.5" />
              </button>
            </li>
          ))}
        </ul>
      ) : null}
      <input
        ref={inputRef}
        type="file"
        accept="image/jpeg,image/png,image/webp,image/heic,image/heif,application/pdf"
        multiple
        tabIndex={-1}
        className="hidden"
        onChange={(event) => {
          add(Array.from(event.target.files ?? []));
          event.currentTarget.value = "";
          event.currentTarget.blur();
        }}
      />
    </div>
  );
}

function StepIntro({
  eyebrow,
  title,
  description,
}: {
  eyebrow: string;
  title: string;
  description?: string;
}) {
  return (
    <div>
      <p className="text-xs font-semibold uppercase tracking-[0.18em] text-muted-foreground">
        {eyebrow}
      </p>
      <h3 className="mt-2 text-xl font-black text-foreground sm:text-2xl">{title}</h3>
      {description ? <p className="mt-1 text-sm leading-6 text-muted-foreground">{description}</p> : null}
    </div>
  );
}

function StepWithBack({
  eyebrow,
  title,
  onBack,
}: {
  eyebrow: string;
  title: string;
  onBack?: () => void;
}) {
  return (
    <div className="flex items-start justify-between gap-3">
      <StepIntro eyebrow={eyebrow} title={title} />
      {onBack ? (
        <button
          type="button"
          onClick={onBack}
          className="inline-flex items-center gap-1.5 rounded-full px-3 py-2 text-sm font-semibold text-muted-foreground transition hover:bg-muted hover:text-foreground"
        >
          <ArrowLeft className="h-4 w-4" />
          Back
        </button>
      ) : null}
    </div>
  );
}

function ChoiceCard({
  icon,
  title,
  description,
  onClick,
}: {
  icon: React.ReactNode;
  title: string;
  description: string;
  onClick: () => void;
}) {
  return (
    <button
      type="button"
      onClick={onClick}
      className="group flex min-h-40 flex-col items-start gap-3 rounded-2xl border border-border/70 bg-card/94 p-5 text-left shadow-ambient transition hover:border-primary/60"
    >
      <div className="rounded-xl bg-primary/10 p-2 text-primary transition group-hover:bg-primary group-hover:text-primary-foreground">
        {icon}
      </div>
      <div>
        <p className="font-bold text-foreground">{title}</p>
        <p className="mt-1 text-sm leading-6 text-muted-foreground">{description}</p>
      </div>
    </button>
  );
}

// The receipt the claim is being written from, kept on screen while the form is
// filled in. Without it the details step asks for a supplier and an amount with
// the thing they're copied off two taps away, behind Back.
//
// Read-only on purpose: the file is chosen on the previous step, and a second
// picker here would be a second way to disagree about which receipt this is.
function MainReceiptField({
  label,
  file,
  storedUrl,
  required,
  onPick,
}: {
  label: string;
  file: File | null;
  storedUrl: string | null;
  required: boolean;
  onPick: (file: File) => void;
}) {
  const inputRef = useRef<HTMLInputElement | null>(null);
  const has = Boolean(file || storedUrl);

  // Picking here is the same as on the receipt step, minus the AI read — so
  // someone who skipped can still attach it, and a wrong file can be swapped
  // without going back a step.
  const picker = (
    <input
      ref={inputRef}
      type="file"
      accept="image/jpeg,image/png,image/webp,image/heic,image/heif,application/pdf"
      tabIndex={-1}
      className="hidden"
      onChange={(event) => {
        const picked = event.target.files?.[0];
        if (picked) onPick(picked);
        event.currentTarget.value = "";
      }}
    />
  );

  if (!has) {
    return (
      <div className="space-y-2">
        <span className={LABEL}>{label}</span>
        <button
          type="button"
          onClick={() => inputRef.current?.click()}
          className="flex h-12 w-full items-center gap-3 rounded-2xl border border-dashed border-border/80 bg-white/80 px-4 text-left text-sm text-muted-foreground shadow-sm transition hover:border-primary/50 hover:bg-card"
        >
          <Upload className="h-4 w-4 shrink-0 text-primary" />
          Tap to add the {label.toLowerCase()} {required ? "(required)" : "(optional)"}
        </button>
        {picker}
      </div>
    );
  }

  return (
    <div className="space-y-2">
      <div className="flex items-center justify-between">
        <span className={LABEL}>{label}</span>
        <button
          type="button"
          onClick={() => inputRef.current?.click()}
          className="rounded-full px-3 py-1 text-xs font-semibold text-primary transition hover:bg-primary/10"
        >
          Replace
        </button>
      </div>
      <MainReceiptPreview file={file} storedUrl={storedUrl} />
      {picker}
    </div>
  );
}

function MainReceiptPreview({ file, storedUrl }: { file: File | null; storedUrl: string | null }) {
  const [previewUrl, setPreviewUrl] = useState<string | null>(null);
  const [broken, setBroken] = useState(false);
  const [openError, setOpenError] = useState<string | null>(null);

  // A local File needs no round trip; a stored one is behind auth and has to be
  // fetched as a blob. Either way the object URL is ours to revoke.
  useEffect(() => {
    setBroken(false);

    if (file) {
      if (!file.type.startsWith("image/")) {
        setPreviewUrl(null);
        return;
      }
      const url = URL.createObjectURL(file);
      setPreviewUrl(url);
      return () => URL.revokeObjectURL(url);
    }

    if (!storedUrl) {
      setPreviewUrl(null);
      return;
    }

    let url: string | null = null;
    let live = true;
    void loadClaimReceiptObjectUrl(storedUrl)
      .then((loaded) => {
        // Unmounted while it was in flight — revoke rather than leak.
        if (!live) {
          URL.revokeObjectURL(loaded.objectUrl);
          return;
        }
        if (!loaded.contentType.startsWith("image/")) {
          URL.revokeObjectURL(loaded.objectUrl);
          setPreviewUrl(null);
          return;
        }
        url = loaded.objectUrl;
        setPreviewUrl(loaded.objectUrl);
      })
      // A receipt that won't load is not a reason to block the claim.
      .catch(() => setBroken(true));

    return () => {
      live = false;
      if (url) URL.revokeObjectURL(url);
    };
  }, [file, storedUrl]);

  if (!file && !storedUrl) return null;

  const name = file?.name ?? "Attached receipt";

  function open() {
    setOpenError(null);
    if (file) openLocalFile(file);
    else if (storedUrl)
      openClaimReceipt(storedUrl).catch(() =>
        setOpenError("Couldn't open the receipt just now. Please try again later."),
      );
  }

  return (
    <div>
      {previewUrl && !broken ? (
        <button
          type="button"
          onClick={open}
          title="Open the receipt"
          className="block w-full rounded-[28px] border border-border/70 bg-surface-low/50 p-4 text-center transition hover:border-primary/50"
        >
          <img
            src={previewUrl}
            alt={`Main receipt: ${name}`}
            onError={() => setBroken(true)}
            // Capped for the same reason as the upload step's preview: a
            // portrait phone photo would otherwise push Submit off the screen.
            className="mx-auto max-h-64 w-auto max-w-full rounded-2xl border border-border/60 bg-background object-contain shadow-sm"
          />
          <p className="mt-3 max-w-full truncate text-xs font-medium text-muted-foreground">{name}</p>
          <p className="mt-1 text-xs font-semibold text-primary">Tap to open</p>
        </button>
      ) : (
        <button
          type="button"
          onClick={open}
          title="Open the receipt"
          className="flex w-full items-center gap-3 rounded-[28px] border border-border/70 bg-surface-low/50 px-4 py-3 text-left transition hover:border-primary/50"
        >
          <div className="grid h-10 w-10 shrink-0 place-items-center rounded-2xl bg-primary/10 text-primary">
            <FileText className="h-4 w-4" />
          </div>
          <div className="min-w-0">
            <p className="truncate text-sm font-semibold text-foreground">{name}</p>
            <p className="text-xs text-muted-foreground">
              {broken && !file ? "Attached, but it couldn't be loaded here." : "Attached. Tap to open it."}
            </p>
          </div>
        </button>
      )}
      {openError ? <p className="mt-2 text-xs font-medium text-destructive">{openError}</p> : null}
    </div>
  );
}

function SelectField({
  label,
  placeholder,
  value,
  onValueChange,
  options,
  optional = false,
  emptyMessage,
  loading = false,
}: {
  label: string;
  placeholder: string;
  value: string;
  onValueChange: (value: string) => void;
  options: Array<{ value: string; label: string }>;
  optional?: boolean;
  emptyMessage?: string;
  /** The options haven't arrived yet, so "none" isn't an answer — it's a wait. */
  loading?: boolean;
}) {
  // Not-loaded-yet and genuinely-empty look identical from an options array,
  // and treating them the same put an amber "No selectable claim account
  // enabled yet." on screen for every claim, then swapped it for a dropdown a
  // round trip later. The two are different heights, so the whole form jumped
  // with it.
  if (loading) {
    return (
      <div className="space-y-3">
        <span className={LABEL}>{label}</span>
        <Skeleton className="h-12 w-full rounded-2xl" />
      </div>
    );
  }

  if (options.length === 0) {
    return (
      <div className="space-y-3">
        <span className={LABEL}>{label}</span>
        <div className="rounded-2xl border border-amber-300/50 bg-amber-50/70 px-4 py-3 text-sm text-amber-900">
          {emptyMessage ?? "No options available."}
        </div>
      </div>
    );
  }

  return (
    <div className="space-y-3">
      <span className={LABEL}>
        {label}{" "}
        {optional ? <span className="font-normal text-muted-foreground">(optional)</span> : null}
      </span>
      <Select value={value || undefined} onValueChange={onValueChange}>
        <SelectTrigger>
          <SelectValue placeholder={placeholder} />
        </SelectTrigger>
        <SelectContent searchPlaceholder={`Search ${label.toLowerCase()}...`}>
          {options.map((option) => (
            <SelectItem key={option.value} value={option.value}>
              {option.label}
            </SelectItem>
          ))}
        </SelectContent>
      </Select>
    </div>
  );
}

function InfoBox({ children }: { children: React.ReactNode }) {
  return (
    <div className="rounded-2xl border border-border/70 bg-surface-low/50 px-4 py-3 text-sm font-medium text-muted-foreground">
      {children}
    </div>
  );
}

function toClaimType(value: string): ClaimType {
  return value === "MILEAGE" ? "MILEAGE" : "EXPENSE";
}

function toPaymentType(value: string): PaymentType {
  return value === "COMPANY" ? "COMPANY" : "PERSONAL";
}
