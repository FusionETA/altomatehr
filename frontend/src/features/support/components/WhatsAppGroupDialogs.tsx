import { useEffect, useMemo, useState } from "react";
import { createPortal } from "react-dom";
import { BellRing, LoaderCircle, MessageCircle, X } from "lucide-react";
import { useBodyScrollLock } from "@/shared/lib/use-body-scroll-lock";
import { SearchInput } from "@/shared/components/SearchInput";
import {
  createWhatsAppGroup,
  updateWhatsAppGroup,
  type SaveWhatsAppGroup,
  type SupportOrganization,
  type WhatsAppGroup,
} from "../api";
import {
  DEFAULT_WHATSAPP_NOTIFICATIONS,
  WHATSAPP_NOTIFICATION_SECTIONS,
} from "../lib/whatsapp-notifications";

const INPUT =
  "h-11 w-full rounded-2xl border border-border bg-card px-4 text-sm text-foreground shadow-sm placeholder:text-muted-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary disabled:opacity-60";
const LABEL = "text-sm font-semibold text-foreground";
const PRIMARY =
  "inline-flex items-center gap-2 rounded-full bg-primary px-5 py-2.5 text-sm font-bold text-primary-foreground transition hover:opacity-90 disabled:opacity-50";
const SECONDARY =
  "rounded-full border border-border bg-card px-5 py-2.5 text-sm font-bold text-foreground transition hover:bg-muted disabled:opacity-50";

// The modal frame both dialogs share. While saving, Escape, the backdrop and
// × don't close it.
function Shell({
  title,
  icon,
  busy,
  onClose,
  children,
  footer,
  wide = false,
}: {
  title: string;
  icon: React.ReactNode;
  busy: boolean;
  onClose: () => void;
  children: React.ReactNode;
  footer: React.ReactNode;
  wide?: boolean;
}) {
  useBodyScrollLock();
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape" && !busy) onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [busy, onClose]);

  return createPortal(
    <div
      className="fixed inset-0 z-[70] flex items-center justify-center bg-background/80 p-4 backdrop-blur-sm"
      onClick={() => {
        if (!busy) onClose();
      }}
    >
      <div
        role="dialog"
        aria-modal="true"
        aria-labelledby="whatsapp-dialog-title"
        className={`flex max-h-[92vh] w-full ${wide ? "max-w-2xl" : "max-w-lg"} flex-col overflow-hidden rounded-[28px] border border-border/70 bg-card shadow-2xl`}
        onClick={(e) => e.stopPropagation()}
      >
        <div className="flex items-start justify-between gap-3 border-b border-border/60 px-6 py-4">
          <div className="flex items-center gap-2">
            <span className="flex size-9 items-center justify-center rounded-full bg-primary/10 text-primary">{icon}</span>
            <h3 id="whatsapp-dialog-title" className="text-base font-black text-foreground">
              {title}
            </h3>
          </div>
          <button
            type="button"
            aria-label="Close"
            onClick={onClose}
            disabled={busy}
            className="rounded-full p-2 text-muted-foreground transition hover:bg-muted hover:text-foreground disabled:opacity-50"
          >
            <X className="h-4 w-4" />
          </button>
        </div>
        <div className="nice-scrollbar flex-1 space-y-5 overflow-y-auto px-6 py-5">{children}</div>
        <div className="flex justify-end gap-2 border-t border-border/60 px-6 py-4">{footer}</div>
      </div>
    </div>,
    document.body,
  );
}

// The ticks: what the group gets, in sections.
function NotificationChecklist({
  value,
  onChange,
  disabled,
}: {
  value: string[];
  onChange: (next: string[]) => void;
  disabled: boolean;
}) {
  const chosen = new Set(value);
  const toggle = (key: string, on: boolean) =>
    onChange(on ? [...value, key] : value.filter((k) => k !== key));

  return (
    <div className="space-y-4">
      {WHATSAPP_NOTIFICATION_SECTIONS.map((section) => (
        <div key={section.title}>
          <p className="text-[11px] font-bold uppercase tracking-wider text-muted-foreground">{section.title}</p>
          <div className="mt-2 space-y-1.5">
            {section.items.map((item) => (
              <label
                key={item.key}
                className="flex cursor-pointer items-start gap-3 rounded-2xl border border-border/60 px-3.5 py-2.5 transition hover:bg-muted/50"
              >
                <input
                  type="checkbox"
                  className="mt-0.5 h-4 w-4 shrink-0 rounded border-border accent-primary"
                  checked={chosen.has(item.key)}
                  disabled={disabled}
                  onChange={(e) => toggle(item.key, e.target.checked)}
                />
                <span className="min-w-0">
                  <span className="block text-sm font-semibold text-foreground">{item.label}</span>
                  <span className="block text-xs text-muted-foreground">{item.hint}</span>
                </span>
              </label>
            ))}
          </div>
        </div>
      ))}
    </div>
  );
}

// Which companies the group serves. A company in another group can be picked:
// saving moves it here (it says which group it's in now).
function CompanyPicker({
  companies,
  groups,
  editingId,
  value,
  onChange,
  disabled,
}: {
  companies: SupportOrganization[];
  groups: WhatsAppGroup[];
  editingId: string | null;
  value: string[];
  onChange: (next: string[]) => void;
  disabled: boolean;
}) {
  const [search, setSearch] = useState("");
  const chosen = new Set(value);
  // The group's companies first — as it was when the pop-up opened, so a
  // company doesn't jump to the top the moment it's ticked.
  const [initiallyChosen] = useState(() => new Set(value));
  const inOther = useMemo(() => {
    const map = new Map<string, string>();
    for (const g of groups) {
      if (g.id === editingId) continue;
      for (const c of g.companies) map.set(c.id, g.name);
    }
    return map;
  }, [groups, editingId]);

  const term = search.trim().toLowerCase();
  const shown = [...companies]
    .sort(
      (a, b) =>
        Number(initiallyChosen.has(b.id)) - Number(initiallyChosen.has(a.id)) || a.name.localeCompare(b.name),
    )
    .filter((c) => !term || c.name.toLowerCase().includes(term));

  return (
    <div>
      <SearchInput
        value={search}
        onChange={setSearch}
        placeholder="Search companies…"
        className="mb-2"
        inputClassName="h-10 rounded-xl"
        clearLabel="Clear company search"
      />
      <div className="nice-scrollbar max-h-56 space-y-1 overflow-y-auto rounded-2xl border border-border/60 p-1.5">
        {shown.length === 0 ? (
          <p className="px-3 py-4 text-center text-sm text-muted-foreground">No company matches.</p>
        ) : (
          shown.map((c) => (
            <label
              key={c.id}
              className="flex cursor-pointer items-center gap-3 rounded-xl px-2.5 py-2 transition hover:bg-muted/50"
            >
              <input
                type="checkbox"
                className="h-4 w-4 shrink-0 rounded border-border accent-primary"
                checked={chosen.has(c.id)}
                disabled={disabled}
                onChange={(e) => onChange(e.target.checked ? [...value, c.id] : value.filter((id) => id !== c.id))}
              />
              <span className="min-w-0 flex-1 truncate text-sm text-foreground">{c.name}</span>
              {c.deactivatedAt ? (
                <span className="shrink-0 text-[11px] text-muted-foreground">Deactivated</span>
              ) : inOther.has(c.id) ? (
                <span className="shrink-0 text-[11px] text-muted-foreground">
                  {chosen.has(c.id) ? "Moves from" : "In"} {inOther.get(c.id)}
                </span>
              ) : null}
            </label>
          ))
        )}
      </div>
      <p className="mt-1.5 text-xs text-muted-foreground">
        {value.length === 0 ? "No companies yet." : `${value.length} ${value.length === 1 ? "company" : "companies"} chosen.`}
      </p>
    </div>
  );
}

// New group, or edit one: the Wazzup key and ids (typed once for all its
// companies), which companies, and what it gets.
export function WhatsAppGroupDialog({
  group,
  groups,
  companies,
  onClose,
  onSaved,
}: {
  group: WhatsAppGroup | null;
  groups: WhatsAppGroup[];
  companies: SupportOrganization[];
  onClose: () => void;
  onSaved: (saved: WhatsAppGroup) => void;
}) {
  const [name, setName] = useState(group?.name ?? "");
  const [apiKey, setApiKey] = useState("");
  const [channelId, setChannelId] = useState(group?.channelId ?? "");
  const [groupChatId, setGroupChatId] = useState(group?.groupChatId ?? "");
  const [organizationIds, setOrganizationIds] = useState<string[]>(group?.companies.map((c) => c.id) ?? []);
  const [notifications, setNotifications] = useState<string[]>(
    group?.notifications ?? DEFAULT_WHATSAPP_NOTIFICATIONS,
  );
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const needsKey = group === null;
  const canSave =
    !busy &&
    name.trim() !== "" &&
    channelId.trim() !== "" &&
    groupChatId.trim() !== "" &&
    notifications.length > 0 &&
    (!needsKey || apiKey.trim() !== "");

  async function save() {
    setBusy(true);
    setError(null);
    const body: SaveWhatsAppGroup = {
      name: name.trim(),
      apiKey: apiKey.trim(),
      channelId: channelId.trim(),
      groupChatId: groupChatId.trim(),
      notifications,
      organizationIds,
    };
    try {
      onSaved(group ? await updateWhatsAppGroup(group.id, body) : await createWhatsAppGroup(body));
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not save the group.");
      setBusy(false);
    }
  }

  return (
    <Shell
      title={group ? `Edit ${group.name}` : "New WhatsApp group"}
      icon={<MessageCircle className="h-4 w-4" />}
      busy={busy}
      onClose={onClose}
      wide
      footer={
        <>
          <button type="button" onClick={onClose} disabled={busy} className={SECONDARY}>
            Cancel
          </button>
          <button type="button" onClick={() => void save()} disabled={!canSave} className={PRIMARY}>
            {busy ? <LoaderCircle className="h-4 w-4 animate-spin" /> : null}
            {group ? "Save" : "Create group"}
          </button>
        </>
      }
    >
      <label className="block space-y-1.5">
        <span className={LABEL}>Group name</span>
        <input
          value={name}
          onChange={(e) => setName(e.target.value)}
          maxLength={120}
          placeholder="e.g. Globe group"
          disabled={busy}
          className={INPUT}
        />
      </label>

      <div className="space-y-3 rounded-2xl border border-border/60 bg-muted/30 p-4">
        <p className="text-sm font-bold text-foreground">Wazzup details</p>
        <label className="block space-y-1.5">
          <span className={LABEL}>API key</span>
          <input
            type="password"
            autoComplete="off"
            value={apiKey}
            onChange={(e) => setApiKey(e.target.value)}
            placeholder={
              group?.hasApiKey
                ? `Stored (ends ${group.apiKeyHint ?? "…"}) — leave blank to keep it`
                : group?.usesServerKey
                  ? "Using the server's key — paste one to store it here"
                  : "From Wazzup: Settings → API"
            }
            disabled={busy}
            className={INPUT}
          />
          <span className="block text-xs text-muted-foreground">
            Stored encrypted and never shown again — only its last 4 characters.
          </span>
        </label>
        <div className="grid gap-3 sm:grid-cols-2">
          <label className="block space-y-1.5">
            <span className={LABEL}>Channel ID</span>
            <input
              value={channelId}
              onChange={(e) => setChannelId(e.target.value)}
              placeholder="e.g. 3fa85f64-5717-4562-b3fc-2c963f66afa6"
              disabled={busy}
              className={INPUT}
            />
          </label>
          <label className="block space-y-1.5">
            <span className={LABEL}>Group chat ID</span>
            <input
              value={groupChatId}
              onChange={(e) => setGroupChatId(e.target.value)}
              placeholder="Wazzup's id for the group"
              disabled={busy}
              className={INPUT}
            />
          </label>
        </div>
      </div>

      <div className="space-y-2">
        <p className={LABEL}>Companies</p>
        <p className="text-xs text-muted-foreground">
          Every company ticked sends to this one WhatsApp group. Each message names its company.
        </p>
        <CompanyPicker
          companies={companies}
          groups={groups}
          editingId={group?.id ?? null}
          value={organizationIds}
          onChange={setOrganizationIds}
          disabled={busy}
        />
      </div>

      <div className="space-y-2">
        <p className={LABEL}>What to send</p>
        <NotificationChecklist value={notifications} onChange={setNotifications} disabled={busy} />
        {notifications.length === 0 ? (
          <p className="text-xs font-medium text-destructive">Choose at least one.</p>
        ) : null}
      </div>

      {error ? <p className="text-sm font-semibold text-destructive">{error}</p> : null}
    </Shell>
  );
}

// Just the ticks, for changing what an existing group gets.
export function WhatsAppNotificationsDialog({
  group,
  onClose,
  onSaved,
}: {
  group: WhatsAppGroup;
  onClose: () => void;
  onSaved: (saved: WhatsAppGroup) => void;
}) {
  const [notifications, setNotifications] = useState<string[]>(group.notifications);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  async function save() {
    setBusy(true);
    setError(null);
    try {
      onSaved(
        await updateWhatsAppGroup(group.id, {
          name: group.name,
          apiKey: "",
          channelId: group.channelId,
          groupChatId: group.groupChatId,
          notifications,
          // Leave the companies alone: this list could be stale (a company
          // moved since the pop-up opened), and sending it would move it back.
          organizationIds: null,
        }),
      );
    } catch (err) {
      setError(err instanceof Error ? err.message : "Could not save.");
      setBusy(false);
    }
  }

  return (
    <Shell
      title={`What ${group.name} gets`}
      icon={<BellRing className="h-4 w-4" />}
      busy={busy}
      onClose={onClose}
      footer={
        <>
          <button type="button" onClick={onClose} disabled={busy} className={SECONDARY}>
            Cancel
          </button>
          <button
            type="button"
            onClick={() => void save()}
            disabled={busy || notifications.length === 0}
            className={PRIMARY}
          >
            {busy ? <LoaderCircle className="h-4 w-4 animate-spin" /> : null}
            Save
          </button>
        </>
      }
    >
      <p className="text-sm text-muted-foreground">
        For every company in this group
        {group.companies.length > 0 ? ` (${group.companies.map((c) => c.name).join(", ")})` : ""}.
      </p>
      <NotificationChecklist value={notifications} onChange={setNotifications} disabled={busy} />
      {notifications.length === 0 ? (
        <p className="text-xs font-medium text-destructive">Choose at least one.</p>
      ) : null}
      {error ? <p className="text-sm font-semibold text-destructive">{error}</p> : null}
    </Shell>
  );
}
