import { useCallback, useEffect, useState } from "react";
import { BellRing, KeyRound, LoaderCircle, Pencil, Plus, Send, Trash2 } from "lucide-react";
import { useConfirm } from "@/shared/components/ConfirmDialog";
import {
  deleteWhatsAppGroup,
  getWhatsAppGroups,
  getWhatsAppStatus,
  testWhatsAppGroup,
  type SupportOrganization,
  type WhatsAppGroup,
} from "../api";
import { notificationLabel } from "../lib/whatsapp-notifications";
import { WhatsAppGroupDialog, WhatsAppNotificationsDialog } from "./WhatsAppGroupDialogs";

const PILL =
  "inline-flex items-center gap-1.5 whitespace-nowrap rounded-full border border-border/70 px-3 py-1.5 text-xs font-semibold text-foreground transition hover:bg-muted disabled:opacity-60";

// WhatsApp groups that hear AltomateHR notifications through Wazzup. A group is
// set up once — its Wazzup key, channel and group chat — and serves one or
// more companies (Globe's three share one). What it's sent is ticked per group.
// Only ids are typed, never a phone number, so nobody but that group is messaged.
export function WhatsAppGroupsCard({ companies }: { companies: SupportOrganization[] }) {
  const [groups, setGroups] = useState<WhatsAppGroup[] | null>(null);
  const [sendingOn, setSendingOn] = useState(true);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [editing, setEditing] = useState<WhatsAppGroup | "new" | null>(null);
  const [choosing, setChoosing] = useState<WhatsAppGroup | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [confirm, confirmDialog] = useConfirm();

  const load = useCallback(() => {
    getWhatsAppGroups()
      .then((g) => {
        setGroups(g);
        setLoadError(null);
      })
      .catch((err) => setLoadError(err instanceof Error ? err.message : "Could not load the groups."));
  }, []);

  useEffect(load, [load]);
  useEffect(() => {
    getWhatsAppStatus()
      .then((s) => setSendingOn(s.enabled))
      .catch(() => undefined);
  }, []);

  function saved(group: WhatsAppGroup, verb: string) {
    setEditing(null);
    setChoosing(null);
    setError(null);
    setNotice(`${group.name} ${verb}.`);
    load();
  }

  async function run(key: string, action: () => Promise<string>) {
    setBusy(key);
    setNotice(null);
    setError(null);
    try {
      setNotice(await action());
    } catch (err) {
      setError(err instanceof Error ? err.message : "That did not go through.");
    } finally {
      setBusy(null);
    }
  }

  async function remove(group: WhatsAppGroup) {
    const ok = await confirm({
      title: `Delete ${group.name}?`,
      message:
        group.companies.length > 0
          ? `${group.companies.map((c) => c.name).join(", ")} stop sending to WhatsApp. The Bitrix team chats are not affected.`
          : "The group gets nothing more from AltomateHR.",
      confirmLabel: "Delete group",
    });
    if (!ok) return;
    void run(`delete:${group.id}`, async () => {
      await deleteWhatsAppGroup(group.id);
      load();
      return `${group.name} deleted.`;
    });
  }

  async function test(group: WhatsAppGroup) {
    const ok = await confirm({
      title: "Send a test message?",
      message: `A real WhatsApp message goes to ${group.name} now, from the Wazzup number.`,
      confirmLabel: "Send test",
    });
    if (!ok) return;
    void run(`test:${group.id}`, async () => {
      await testWhatsAppGroup(group.id);
      return `Test message sent to ${group.name}.`;
    });
  }

  return (
    <section className="rounded-[28px] border border-border/60 bg-card p-5 shadow-ambient sm:p-6">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="min-w-0 max-w-2xl">
          <h2 className="text-lg font-black text-foreground">WhatsApp groups</h2>
          <p className="mt-1 text-sm text-muted-foreground">
            Send companies' notifications to a WhatsApp group through Wazzup. Set a group up once — its API key,
            channel and group chat — then tick the companies it's for and what it gets. Messages go only to that
            group, never to anyone else on the number.
          </p>
        </div>
        <button
          type="button"
          onClick={() => setEditing("new")}
          className="inline-flex shrink-0 items-center gap-1.5 rounded-full bg-primary px-4 py-2 text-sm font-semibold text-primary-foreground transition hover:opacity-90"
        >
          <Plus className="h-4 w-4" /> New group
        </button>
      </div>

      {!sendingOn ? (
        <p className="mt-3 rounded-2xl bg-muted px-3 py-2 text-sm text-muted-foreground">
          Sending to WhatsApp is switched off on this server (Wazzup:Enabled), so nothing is sent. You can still set
          groups up.
        </p>
      ) : null}
      {notice ? <p className="mt-3 text-sm font-medium text-foreground">{notice}</p> : null}
      {error ? <p className="mt-3 text-sm font-medium text-destructive">{error}</p> : null}

      {loadError ? (
        <p className="mt-4 text-sm font-medium text-destructive">{loadError}</p>
      ) : groups === null ? (
        <div className="flex justify-center py-10">
          <LoaderCircle className="h-5 w-5 animate-spin text-muted-foreground" />
        </div>
      ) : groups.length === 0 ? (
        <p className="py-10 text-center text-sm text-muted-foreground">No WhatsApp group yet.</p>
      ) : (
        <div className="mt-5 space-y-3">
          {groups.map((group) => (
            <article key={group.id} className="rounded-2xl border border-border/60 p-4">
              <div className="flex flex-wrap items-start justify-between gap-3">
                <div className="min-w-0">
                  <p className="text-base font-black text-foreground">{group.name}</p>
                  <p className="mt-0.5 flex flex-wrap items-center gap-x-2 gap-y-1 text-xs text-muted-foreground">
                    <span className="inline-flex items-center gap-1">
                      <KeyRound className="h-3.5 w-3.5" />
                      {group.hasApiKey
                        ? `Key ending ${group.apiKeyHint ?? "…"}`
                        : group.usesServerKey
                          ? "Using the server's key"
                          : null}
                    </span>
                    {group.apiKeyUnreadable ? (
                      <span className="font-semibold text-destructive">
                        The stored key can't be read any more — nothing is sent. Edit it and paste the key again.
                      </span>
                    ) : !group.canSend && sendingOn ? (
                      <span className="font-semibold text-destructive">No API key — nothing is sent. Edit it to add one.</span>
                    ) : null}
                    <span className="font-mono">{group.groupChatId}</span>
                  </p>
                </div>
                <div className="flex flex-wrap gap-2">
                  <button type="button" onClick={() => setEditing(group)} disabled={busy !== null} className={PILL}>
                    <Pencil className="h-3.5 w-3.5" /> Edit
                  </button>
                  <button type="button" onClick={() => setChoosing(group)} disabled={busy !== null} className={PILL}>
                    <BellRing className="h-3.5 w-3.5" /> Notifications
                  </button>
                  <button
                    type="button"
                    onClick={() => void test(group)}
                    disabled={busy !== null || !group.canSend}
                    className={PILL}
                  >
                    {busy === `test:${group.id}` ? (
                      <LoaderCircle className="h-3.5 w-3.5 animate-spin" />
                    ) : (
                      <Send className="h-3.5 w-3.5" />
                    )}
                    Send test
                  </button>
                  <button
                    type="button"
                    onClick={() => void remove(group)}
                    disabled={busy !== null}
                    className="inline-flex items-center gap-1.5 whitespace-nowrap rounded-full border border-destructive/40 px-3 py-1.5 text-xs font-semibold text-destructive transition hover:bg-destructive/10 disabled:opacity-60"
                  >
                    {busy === `delete:${group.id}` ? (
                      <LoaderCircle className="h-3.5 w-3.5 animate-spin" />
                    ) : (
                      <Trash2 className="h-3.5 w-3.5" />
                    )}
                    Delete
                  </button>
                </div>
              </div>

              <div className="mt-3">
                <p className="text-[11px] font-bold uppercase tracking-wider text-muted-foreground">Companies</p>
                <div className="mt-1.5 flex flex-wrap gap-1.5">
                  {group.companies.length === 0 ? (
                    <span className="text-sm text-muted-foreground">None yet — edit the group to add some.</span>
                  ) : (
                    group.companies.map((c) => (
                      <span
                        key={c.id}
                        className={`rounded-full px-2.5 py-1 text-xs font-semibold ${
                          c.deactivated ? "bg-muted text-muted-foreground line-through" : "bg-primary/10 text-primary"
                        }`}
                        title={c.deactivated ? "Deactivated: nothing is sent for it" : undefined}
                      >
                        {c.name}
                      </span>
                    ))
                  )}
                </div>
              </div>

              <div className="mt-3">
                <p className="text-[11px] font-bold uppercase tracking-wider text-muted-foreground">Sends</p>
                <p className="mt-1 text-sm text-foreground">{group.notifications.map(notificationLabel).join(" · ")}</p>
              </div>
            </article>
          ))}
        </div>
      )}

      {editing ? (
        <WhatsAppGroupDialog
          group={editing === "new" ? null : editing}
          groups={groups ?? []}
          companies={companies}
          onClose={() => setEditing(null)}
          onSaved={(g) => saved(g, editing === "new" ? "created" : "saved")}
        />
      ) : null}
      {choosing ? (
        <WhatsAppNotificationsDialog
          group={choosing}
          onClose={() => setChoosing(null)}
          onSaved={(g) => saved(g, "notifications saved")}
        />
      ) : null}
      {confirmDialog}
    </section>
  );
}
