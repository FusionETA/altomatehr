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

// Registers the service worker (idempotent — the browser no-ops a re-register
// of the same script), asks for permission if needed, subscribes via the
// Push API, and tells the backend about the new device. Throws on refusal or
// failure; the caller decides how to surface that.
export async function enablePush(): Promise<void> {
  if (!isPushSupported()) throw new Error("Push notifications aren't supported in this browser.");

  const permission = await Notification.requestPermission();
  if (permission !== "granted") throw new Error("Notification permission was not granted.");

  const registration = await navigator.serviceWorker.register("/sw.js");
  await navigator.serviceWorker.ready;

  const { publicKey } = await getVapidPublicKey();
  if (!publicKey) throw new Error("Push notifications aren't configured on the server yet.");

  const subscription =
    (await registration.pushManager.getSubscription()) ??
    (await registration.pushManager.subscribe({
      userVisibleOnly: true,
      applicationServerKey: urlBase64ToUint8Array(publicKey),
    }));

  await subscribeToPush(subscription.toJSON());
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
