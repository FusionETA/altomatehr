import { useEffect, useState } from "react";
import { BellRing, X } from "lucide-react";
import { PushSetupError, enablePush, getPushStatus, isPushSupported } from "../lib/push";

// Once someone enables or dismisses this, don't ask them again on every app
// open — they can still turn push on/off later from the account menu. Kept
// per person (a hash of their login, not the login itself), so on a shared
// browser one person's answer doesn't silence the prompt for the next.
const DISMISSED_KEY = "altomatehr-push-prompt-dismissed";

function hash(text: string): string {
  let h = 0x811c9dc5; // FNV-1a
  for (let i = 0; i < text.length; i++) {
    h ^= text.charCodeAt(i);
    h = Math.imul(h, 0x01000193);
  }
  return (h >>> 0).toString(16);
}

function read(key: string): string | null {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}

function write(key: string, value: string | null) {
  try {
    if (value === null) localStorage.removeItem(key);
    else localStorage.setItem(key, value);
  } catch {
    /* private mode: they may be asked again */
  }
}

export function EnableNotificationsPrompt({ login }: { login: string }) {
  const [visible, setVisible] = useState(false);
  const [busy, setBusy] = useState(false);
  const key = `${DISMISSED_KEY}:${hash(login.trim().toLowerCase())}`;

  useEffect(() => {
    if (!isPushSupported()) return;
    // The old browser-wide answer counts as the first person's to sign in after it.
    if (read(DISMISSED_KEY)) {
      write(key, "1");
      write(DISMISSED_KEY, null);
    }
    if (read(key)) return;
    getPushStatus().then((status) => {
      if (status === "unsubscribed") setVisible(true);
    });
  }, [key]);

  function dismiss() {
    write(key, "1");
    setVisible(false);
  }

  async function handleEnable() {
    setBusy(true);
    try {
      await enablePush();
    } catch (err) {
      // Not asked again either way. Saying no to the browser's question is
      // their choice; anything else is a fault worth naming once.
      if (!(err instanceof PushSetupError && err.declined))
        window.alert(err instanceof Error && err.message ? err.message : "Couldn't turn on push notifications.");
    } finally {
      write(key, "1");
      setBusy(false);
      setVisible(false);
    }
  }

  if (!visible) return null;

  return (
    <div className="fixed inset-x-4 bottom-32 z-[60] mx-auto max-w-sm rounded-2xl border border-border/70 bg-card/98 p-4 shadow-[0_18px_48px_rgba(76,26,134,0.18)] backdrop-blur-xl sm:inset-x-auto sm:right-6 sm:bottom-6">
      <div className="flex items-start gap-3">
        <div className="flex h-9 w-9 shrink-0 items-center justify-center rounded-full bg-primary/10 text-primary">
          <BellRing className="h-4 w-4" />
        </div>
        <div className="min-w-0 flex-1">
          <p className="text-sm font-bold text-foreground">Turn on notifications</p>
          <p className="mt-0.5 text-xs text-muted-foreground">
            Get notified about approvals, claims and leave updates as they happen.
          </p>
          <div className="mt-3 flex items-center gap-2">
            <button
              type="button"
              onClick={handleEnable}
              disabled={busy}
              className="rounded-full bg-primary px-3.5 py-1.5 text-xs font-semibold text-primary-foreground transition hover:opacity-90 disabled:opacity-60"
            >
              {busy ? "Enabling…" : "Enable"}
            </button>
            <button
              type="button"
              onClick={dismiss}
              className="rounded-full px-3.5 py-1.5 text-xs font-semibold text-muted-foreground transition hover:bg-muted"
            >
              Not now
            </button>
          </div>
        </div>
        <button
          type="button"
          aria-label="Dismiss"
          onClick={dismiss}
          className="shrink-0 rounded-full p-1 text-muted-foreground transition hover:bg-muted hover:text-foreground"
        >
          <X className="h-3.5 w-3.5" />
        </button>
      </div>
    </div>
  );
}
