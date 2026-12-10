import { getVapidPublicKey, subscribeToPush, unsubscribeFromPush } from "../api";

// The Push API wants the VAPID key as a raw Uint8Array, but the server hands
// it over as the URL-safe base64 string browsers actually exchange — this is
// the standard conversion every web-push integration needs.
function urlBase64ToUint8Array(base64: string): Uint8Array<ArrayBuffer> {
  const padding = "=".repeat((4 - (base64.length % 4)) % 4);
  const normalized = (base64 + padding).replace(/-/g, "+").replace(/_/g, "/");
  const raw = atob(normalized);
  const output = new Uint8Array(raw.length);
  for (let i = 0; i < raw.length; i++) output[i] = raw.charCodeAt(i);
  return output;
}

export function isPushSupported(): boolean {
  return "serviceWorker" in navigator && "PushManager" in window && "Notification" in window;
}

export type PushStatus = "unsupported" | "denied" | "subscribed" | "unsubscribed";

export async function getPushStatus(): Promise<PushStatus> {
  if (!isPushSupported()) return "unsupported";
  if (Notification.permission === "denied") return "denied";

  const registration = await navigator.serviceWorker.getRegistration();
  const existing = await registration?.pushManager.getSubscription();
  return existing ? "subscribed" : "unsubscribed";
}

// Why turning push on failed, in words the person can act on (or pass to
// whoever runs AltomateHR). The caller shows it; "declined" is the person's
// own choice and isn't worth an alert.
export class PushSetupError extends Error {
  readonly declined: boolean;

  constructor(message: string, declined = false) {
    super(message);
    this.name = "PushSetupError";
    this.declined = declined;
  }
}

function reason(err: unknown): string {
  return err instanceof Error && err.message ? err.message : String(err);
}

// Registers the service worker (idempotent — the browser no-ops a re-register
// of the same script), asks for permission if needed, subscribes via the
// Push API, and tells the backend about the new device. Throws a
// PushSetupError saying which step failed; the caller decides how to show it.
export async function enablePush(): Promise<void> {
  if (!isPushSupported()) throw new PushSetupError("Push notifications aren't supported in this browser.");

  const permission = await Notification.requestPermission();
  if (permission !== "granted")
    throw new PushSetupError(
      "Notifications aren't allowed for AltomateHR on this device. Allow them in the device's settings, then try again.",
      true,
    );

  let registration: ServiceWorkerRegistration;
  try {
    registration = await navigator.serviceWorker.register("/sw.js");
    await navigator.serviceWorker.ready;
  } catch (err) {
    throw new PushSetupError(`This browser couldn't start AltomateHR's background worker (${reason(err)}).`);
  }

  let publicKey: string;
  try {
    ({ publicKey } = await getVapidPublicKey());
  } catch (err) {
    throw new PushSetupError(`Couldn't reach AltomateHR to set up push (${reason(err)}). Check the connection and try again.`);
  }
  if (!publicKey)
    throw new PushSetupError(
      "Push notifications aren't set up on the AltomateHR server yet (it has no VAPID key), so they can't be turned on. The bell still shows everything.",
    );

  let subscription: PushSubscription;
  try {
    const existing = await registration.pushManager.getSubscription();
    if (existing) {
      subscription = existing;
    } else {
      // A key that won't decode is the server's fault, not the device's.
      let applicationServerKey: ReturnType<typeof urlBase64ToUint8Array>;
      try {
        applicationServerKey = urlBase64ToUint8Array(publicKey);
      } catch {
        throw new PushSetupError(
          "The push key on the AltomateHR server isn't valid (check Vapid:PublicKey), so push can't be turned on. The bell still shows everything.",
        );
      }
      subscription = await registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey });
    }
  } catch (err) {
    if (err instanceof PushSetupError) throw err;
    throw new PushSetupError(`This device refused to set up push notifications (${reason(err)}).`);
  }

  try {
    await subscribeToPush(subscription.toJSON());
  } catch (err) {
    throw new PushSetupError(`AltomateHR couldn't save this device for push notifications (${reason(err)}).`);
  }
}

// The browser's push subscription belongs to the DEVICE; the server files it
// under one account. So it has to follow whoever signs in here: on every
// sign-in and session restore, hand the existing subscription to the server
// again, which moves it to the caller (WebPushSubscriptionRepository.UpsertAsync).
// Without this, a second account on the same browser got nothing, and the
// first kept getting its pushes here after signing out. Quiet: a failure only
// means no push on this device until the next sign-in.
export async function linkPushToSignedInUser(): Promise<void> {
  try {
    if (!isPushSupported() || Notification.permission !== "granted") return;
    const registration = await navigator.serviceWorker.getRegistration();
    const subscription = await registration?.pushManager.getSubscription();
    if (subscription) await subscribeToPush(subscription.toJSON());
  } catch {
    /* offline, or push unconfigured on the server */
  }
}

// On sign-out, while the session is still valid: stop sending this account's
// notifications to this device. The browser keeps its subscription (push stays
// "on" for the device), so the next person to sign in here is linked instead.
export async function unlinkPushFromSignedInUser(): Promise<void> {
  try {
    if (!isPushSupported()) return;
    const registration = await navigator.serviceWorker.getRegistration();
    const subscription = await registration?.pushManager.getSubscription();
    if (subscription) await unsubscribeFromPush(subscription.endpoint);
  } catch {
    /* signing out still goes ahead */
  }
}

export async function disablePush(): Promise<void> {
  const registration = await navigator.serviceWorker.getRegistration();
  const subscription = await registration?.pushManager.getSubscription();
  if (!subscription) return;

  const endpoint = subscription.endpoint;
  await subscription.unsubscribe();
  await unsubscribeFromPush(endpoint);
}
