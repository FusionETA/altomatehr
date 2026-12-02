import { useEffect, useMemo, useState } from "react";
import { LoaderCircle } from "lucide-react";
import { useConfirm } from "@/shared/components/ConfirmDialog";
import {
  clearWhatsAppGroup,
  getWhatsAppStatus,
  setWhatsAppGroup,
  testWhatsAppGroup,
  type SupportOrganization,
} from "../api";

const inputClass =
  "w-full rounded-2xl border border-border bg-background px-3 py-2 text-sm text-foreground outline-none transition focus:border-primary";

// A company's notifications also sent to one WhatsApp group, through Wazzup:
// payroll approved, leave and claims decided, attendance rejected, and its own
// part of the 6pm daily summary. Only ids are typed (the Wazzup channel and the
// group chat), never a phone number, so nobody but that group is messaged.
export function WhatsAppGroupsCard({
  companies,
  onChanged,
}: {
  companies: SupportOrganization[];
  onChanged: () => void;
}) {
  const [configured, setConfigured] = useState<boolean | null>(null);
  const [orgId, setOrgId] = useState("");
  const [channelId, setChannelId] = useState("");
  const [groupChatId, setGroupChatId] = useState("");
  const [busy, setBusy] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [confirm, confirmDialog] = useConfirm();

  useEffect(() => {
    getWhatsAppStatus()
      .then((s) => setConfigured(s.configured))
      .catch(() => setConfigured(null));
  }, []);

  const sorted = useMemo(() => [...companies].sort((a, b) => a.name.localeCompare(b.name)), [companies]);
  const withGroup = useMemo(
    () => sorted.filter((o) => o.whatsAppChannelId && o.whatsAppGroupChatId),
    [sorted],
  );

  function pick(id: string) {
    setOrgId(id);
    const org = companies.find((o) => o.id === id);
    setChannelId(org?.whatsAppChannelId ?? "");
    setGroupChatId(org?.whatsAppGroupChatId ?? "");
    setNotice(null);
    setError(null);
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

  function save() {
    const org = companies.find((o) => o.id === orgId);
    if (!org) return;
    void run("save", async () => {
      await setWhatsAppGroup(org.id, channelId.trim(), groupChatId.trim());
      onChanged();
      return `${org.name}'s notifications now also go to the WhatsApp group.`;
    });
  }

  async function remove(org: SupportOrganization) {
    const ok = await confirm({
      title: `Stop sending ${org.name}'s notifications to WhatsApp?`,
      message: "The group gets nothing more from AltomateHR. The Bitrix team chats are not affected.",
      confirmLabel: "Stop sending",
    });
    if (!ok) return;
    void run(`remove:${org.id}`, async () => {
      await clearWhatsAppGroup(org.id);
      if (orgId === org.id) pick("");
      onChanged();
      return `${org.name}'s notifications no longer go to WhatsApp.`;
    });
  }

  async function test(org: SupportOrganization) {
    const ok = await confirm({
      title: "Send a test message?",
      message: `A real WhatsApp message goes to ${org.name}'s group now, from the Wazzup number.`,
      confirmLabel: "Send test",
    });
    if (!ok) return;
    void run(`test:${org.id}`, async () => {
      await testWhatsAppGroup(org.id);
      return `Test message sent to ${org.name}'s group.`;
    });
  }

  const canSave = orgId !== "" && channelId.trim() !== "" && groupChatId.trim() !== "" && busy === null;

  return (
    <section className="rounded-[28px] border border-border/60 bg-card p-5 shadow-ambient sm:p-6">
      <h2 className="text-lg font-black text-foreground">WhatsApp groups</h2>
      <p className="mt-1 text-sm text-muted-foreground">
        Send a company's notifications to one WhatsApp group too, through Wazzup: payroll approved, leave
        and claims decided, attendance rejected, and the company's part of the 6pm daily summary. Messages
        go only to the group set here, never to anyone else on the number.
      </p>

      {configured === false ? (
        <p className="mt-3 rounded-2xl bg-muted px-3 py-2 text-sm text-muted-foreground">
          Wazzup isn't set up on this server (no API key), so nothing is sent yet. You can still save groups.
        </p>
      ) : null}

      <div className="mt-5 grid gap-3 sm:grid-cols-3">
        <label className="block space-y-1.5">
          <span className="text-sm font-semibold text-foreground">Company</span>
          <select value={orgId} onChange={(e) => pick(e.target.value)} className={inputClass}>
            <option value="">Choose a company…</option>
            {sorted.map((o) => (
              <option key={o.id} value={o.id}>
                {o.name}
              </option>
            ))}
          </select>
        </label>
        <label className="block space-y-1.5">
          <span className="text-sm font-semibold text-foreground">Wazzup channel id</span>
          <input
            value={channelId}
            onChange={(e) => setChannelId(e.target.value)}
            placeholder="e.g. 3fa85f64-5717-4562-b3fc-2c963f66afa6"
            className={inputClass}
          />
        </label>
        <label className="block space-y-1.5">
          <span className="text-sm font-semibold text-foreground">Group chat id</span>
          <input
            value={groupChatId}
            onChange={(e) => setGroupChatId(e.target.value)}
            placeholder="Wazzup's id for the group"
            className={inputClass}
          />
        </label>
      </div>
      <div className="mt-3 flex justify-end">
        <button
          type="button"
          onClick={save}
          disabled={!canSave}
          className="inline-flex items-center gap-2 rounded-2xl bg-primary px-4 py-2 text-sm font-semibold text-primary-foreground transition hover:bg-primary/90 disabled:opacity-50"
        >
          {busy === "save" ? <LoaderCircle className="h-4 w-4 animate-spin" /> : null}
          Save
        </button>
      </div>

      {notice ? <p className="mt-3 text-sm font-medium text-foreground">{notice}</p> : null}
      {error ? <p className="mt-3 text-sm font-medium text-destructive">{error}</p> : null}

      {withGroup.length === 0 ? (
        <p className="py-8 text-center text-sm text-muted-foreground">No company has a WhatsApp group yet.</p>
      ) : (
        <div className="mt-4 overflow-x-auto rounded-2xl border border-border/50">
          <table className="w-full min-w-[720px] text-sm">
            <thead>
              <tr className="border-b border-border/60 text-left text-[11px] uppercase tracking-wider text-muted-foreground">
                <th className="px-4 py-2.5 font-semibold">Company</th>
                <th className="px-4 py-2.5 font-semibold">Channel</th>
                <th className="px-4 py-2.5 font-semibold">Group chat</th>
                <th className="px-4 py-2.5 text-right font-semibold">Action</th>
              </tr>
            </thead>
            <tbody>
              {withGroup.map((org) => (
                <tr key={org.id} className="border-b border-border/30 last:border-0">
                  <td className="px-4 py-3">
                    <span className="block font-semibold text-foreground">{org.name}</span>
                    {org.deactivatedAt ? (
                      <span className="mt-1 block text-xs text-muted-foreground">Deactivated: nothing is sent</span>
                    ) : null}
                  </td>
                  <td className="px-4 py-3 font-mono text-xs text-muted-foreground">{org.whatsAppChannelId}</td>
                  <td className="px-4 py-3 font-mono text-xs text-muted-foreground">{org.whatsAppGroupChatId}</td>
                  <td className="px-4 py-3">
                    <div className="flex justify-end gap-2">
                      <button
                        type="button"
                        onClick={() => pick(org.id)}
                        disabled={busy !== null}
                        className="whitespace-nowrap rounded-full border border-border/70 px-3 py-1.5 text-xs font-semibold text-foreground transition hover:bg-muted disabled:opacity-60"
                      >
                        Edit
                      </button>
                      <button
                        type="button"
                        onClick={() => void test(org)}
                        disabled={busy !== null || configured === false || org.deactivatedAt !== null}
                        className="inline-flex items-center gap-1.5 whitespace-nowrap rounded-full border border-border/70 px-3 py-1.5 text-xs font-semibold text-foreground transition hover:bg-muted disabled:opacity-60"
                      >
                        {busy === `test:${org.id}` ? <LoaderCircle className="h-3.5 w-3.5 animate-spin" /> : null}
                        Send test
                      </button>
                      <button
                        type="button"
                        onClick={() => void remove(org)}
                        disabled={busy !== null}
                        className="inline-flex items-center gap-1.5 whitespace-nowrap rounded-full border border-destructive/40 px-3 py-1.5 text-xs font-semibold text-destructive transition hover:bg-destructive/10 disabled:opacity-60"
                      >
                        {busy === `remove:${org.id}` ? <LoaderCircle className="h-3.5 w-3.5 animate-spin" /> : null}
                        Remove
                      </button>
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {confirmDialog}
    </section>
  );
}
