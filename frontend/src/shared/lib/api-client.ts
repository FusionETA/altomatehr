// Generic HTTP layer — knows HOW to call the backend, nothing feature-specific.
//
// Default to the SAME-ORIGIN "/api" prefix, which is correct in every
// environment: in production nginx proxies /api/ -> :8080 with the prefix
// stripped, and in dev the vite.config.ts server.proxy does the same to :5001.
// Do NOT restore an absolute "http://localhost:5001" default — Vite inlines
// this at BUILD time, so that value ships to browsers and makes every request
// hit port 5001 on the VIEWER'S machine, which looks exactly like a dead
// database while the API and DB are perfectly healthy.
const API_URL = import.meta.env.VITE_API_URL ?? "/api";

// A backend URL for a full-page navigation rather than a fetch — the SSO
// hand-off below, where the browser itself has to arrive at the API.
export function apiUrl(path: string): string {
  return `${API_URL}${path}`;
}

import * as cache from "./api-cache";

// The ACCESS token, held in memory. Set after login; attached below.
let authToken: string | null = null;
export function setAuthToken(token: string | null) {
  const changed = token !== authToken;
  authToken = token;
  // Cached responses belong to the identity that fetched them. Sign out, sign
  // in as somebody else, and a surviving entry would hand the new user the old
  // one's rows — so the cache goes whenever the identity does.
  if (changed) cache.clear();
}

// The access token lives fifteen minutes; the refresh cookie lives far
// longer. Without this, a tab left open over lunch answers the next click
// with a bare "failed: 401" — which reads as a broken page, not an expired
// session. So one 401 buys one silent refresh and one retry.
//
// Single-flight: a screen that fires six requests at once must not fire six
// refreshes, because each rotates the cookie and the losers would be left
// holding a revoked one.
let refreshing: Promise<boolean> | null = null;

function refreshAccessToken(): Promise<boolean> {
  refreshing ??= (async () => {
    try {
      const res = await fetch(`${API_URL}/auth/refresh`, {
        method: "POST",
        credentials: "include",
        headers: { "Content-Type": "application/json" },
      });
      if (!res.ok) return false;

      const data = (await res.json()) as { token?: string };
      if (!data.token) return false;

      authToken = data.token;
      return true;
    } catch {
      // Offline, or the refresh cookie is gone. Either way the original 401
      // stands and the caller sees it.
      return false;
    } finally {
      refreshing = null;
    }
  })();

  return refreshing;
}

// The Payroll Vault's unlocked keys survive a server restart, but only come
// back with the next /auth/refresh (which carries their cookie) — and after a
// deploy the access token is often still good, so nothing would refresh.
// When the vault says "locked", one silent refresh is tried before anyone is
// asked for a password. At most once a minute: if the keys really ran out
// (idle, signed out elsewhere), the refresh can't help and mustn't repeat.
const VAULT_LOCK_CODES = ["payroll_vault_locked", "payroll_vault_employee_locked"];
let lastVaultRefresh = 0;

export async function refreshVaultKeys(): Promise<boolean> {
  if (Date.now() - lastVaultRefresh < 60_000) return false;
  lastVaultRefresh = Date.now();
  const ok = await refreshAccessToken();
  if (ok) cache.clear();   // anything read while locked was read as locked
  return ok;
}

async function isVaultLock(res: Response): Promise<boolean> {
  if (res.status !== 423) return false;
  try {
    const body = (await res.clone().json()) as { code?: unknown };
    return typeof body.code === "string" && VAULT_LOCK_CODES.includes(body.code);
  } catch {
    return false;
  }
}

// The /auth calls that run WITHOUT a session are exempt: retrying a failed
// login or a failed refresh through the refresh path is how you get an
// infinite loop. The signed-in ones (change password, switch company, support
// mode…) get the same single refresh-and-retry as everything else — an access
// token that expired a minute ago must not surface as "failed: 401".
const ANONYMOUS_AUTH_PATHS = [
  "/auth/login",
  "/auth/refresh",
  "/auth/logout",
  "/auth/forgot-password",
  "/auth/reset-password",
];
const isAuthPath = (path: string) =>
  ANONYMOUS_AUTH_PATHS.some((p) => path === p || path.startsWith(`${p}?`));

// Thrown on any non-2xx response. Carries the parsed body so callers can branch
// on a server `code` (e.g. the off-site attendance case) — not just the message.
export class ApiError extends Error {
  readonly status: number;
  readonly code?: string;
  // Only the off-site attendance refusal sets this — how far outside the
  // geofence the clock was, so the UI can say "about 240m away".
  readonly distanceMeters?: number;
  readonly body?: unknown;

  constructor(message: string, status: number, body?: unknown) {
    super(message);
    this.name = "ApiError";
    this.status = status;
    this.body = body;
    if (body && typeof body === "object" && "code" in body) {
      const c = (body as { code?: unknown }).code;
      if (typeof c === "string") this.code = c;
    }
    if (body && typeof body === "object" && "distanceMeters" in body) {
      const d = (body as { distanceMeters?: unknown }).distanceMeters;
      if (typeof d === "number") this.distanceMeters = d;
    }
  }
}

function getErrorMessage(data: unknown, fallback: string) {
  if (!data || typeof data !== "object") return fallback;

  const body = data as Record<string, unknown>;

  if (typeof body.message === "string") return body.message;
  // `error` is the other shape the API uses for a refusal the caller can act
  // on — a payroll run that is stale, a claim already synced. Without it those
  // land here as "failed: 409" and the written reason is thrown away.
  if (typeof body.error === "string") return body.error;
  // The access gates' 403 ({ error: { status, message } }) — "your admin
  // access doesn't include …" — which otherwise reads as "failed: 403".
  if (body.error && typeof body.error === "object") {
    const nested = (body.error as Record<string, unknown>).message;
    if (typeof nested === "string") return nested;
  }
  if (typeof body.detail === "string") return body.detail;

  // ASP.NET's ValidationProblemDetails: `title` is always the same sentence
  // ("One or more validation errors occurred.") and the reason is in `errors`,
  // keyed by field. Reading title first threw away the only part that said
  // what was actually wrong — a bad query value looked identical to every
  // other rejected request.
  const fieldErrors = validationMessages(body.errors);
  if (fieldErrors.length > 0) return fieldErrors.join(" ");

  if (typeof body.title === "string") return body.title;

  return fallback;
}

// { field: ["message", …] } → ["field: message", …]. Named because a message
// that doesn't say which field it is about is barely better than the title.
function validationMessages(errors: unknown): string[] {
  if (!errors || typeof errors !== "object") return [];

  return Object.entries(errors as Record<string, unknown>).flatMap(([field, messages]) =>
    Array.isArray(messages)
      ? messages
          .filter((m): m is string => typeof m === "string")
          .map((m) => (field.startsWith("$") ? m : `${field}: ${m}`))
      : [],
  );
}

// The server can close a session outright — a 401 carrying one of these
// codes (a company deactivated by support) — which no refresh would fix.
// The app listens, and signs the person out or moves them on, with the message.
const SESSION_CLOSED_CODES = ["company_deactivated"];
type SessionClosedListener = (message: string) => void;
const sessionClosedListeners = new Set<SessionClosedListener>();

export function onSessionClosed(listener: SessionClosedListener): () => void {
  sessionClosedListeners.add(listener);
  return () => sessionClosedListeners.delete(listener);
}

async function sessionClosedMessage(res: Response): Promise<string | null> {
  try {
    const body = (await res.clone().json()) as { code?: unknown; error?: unknown };
    if (typeof body.code !== "string" || !SESSION_CLOSED_CODES.includes(body.code)) return null;
    return typeof body.error === "string" ? body.error : "Your session has ended.";
  } catch {
    return null;
  }
}

// Sends, and on a 401 refreshes once and sends again. `send` is a thunk so
// the retry rebuilds its headers with the NEW token rather than replaying
// the expired one.
async function withRefresh(path: string, send: () => Promise<Response>): Promise<Response> {
  let first = await send();
  // Locked by the vault: perhaps only because the server restarted — one
  // silent refresh may bring the keys back, then ask again.
  if (!isAuthPath(path) && (await isVaultLock(first)) && (await refreshVaultKeys())) first = await send();
  const res = notifyIfLocked(first);
  if (res.status !== 401 || isAuthPath(path)) return res;

  const closed = await sessionClosedMessage(res);
  if (closed !== null) {
    sessionClosedListeners.forEach((listener) => listener(closed));
    return res;
  }

  return (await refreshAccessToken()) ? notifyIfLocked(await send()) : res;
}

// A 423: what was asked for is locked until the person does something —
// today, a company's Payroll Vault waiting to be unlocked with a password
// (code "payroll_vault_locked"). The request still fails as usual; listeners
// only get the chance to show the way back in, wherever the 423 came from.
type LockedListener = (code: string | null) => void;
const lockedListeners = new Set<LockedListener>();

export function onLocked(listener: LockedListener): () => void {
  lockedListeners.add(listener);
  return () => lockedListeners.delete(listener);
}

function notifyIfLocked(res: Response): Response {
  if (res.status !== 423 || lockedListeners.size === 0) return res;
  res
    .clone()
    .json()
    .then((body: { code?: unknown }) => (typeof body.code === "string" ? body.code : null))
    .catch(() => null)
    .then((code) => lockedListeners.forEach((listener) => listener(code)));
  return res;
}

async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
  const send = () =>
    fetch(`${API_URL}${path}`, {
      method,
      credentials: "include", // send/receive cookies (the refresh cookie) cross-origin
      headers: {
        "Content-Type": "application/json",
        ...(authToken ? { Authorization: `Bearer ${authToken}` } : {}),
      },
      body: body !== undefined ? JSON.stringify(body) : undefined,
    });

  const res = await withRefresh(path, send);

  if (!res.ok) {
    let data: unknown;
    let msg = `${method} ${path} failed: ${res.status}`;
    try {
      data = await res.json();
      msg = getErrorMessage(data, msg);
    } catch {
      /* body wasn't JSON */
    }
    throw new ApiError(msg, res.status, data);
  }

  if (res.status === 204) return undefined as T;
  return (await res.json()) as T;
}

async function requestForm<T>(method: string, path: string, body: FormData): Promise<T> {
  const res = await withRefresh(path, () =>
    fetch(`${API_URL}${path}`, {
      method,
      credentials: "include",
      headers: {
        ...(authToken ? { Authorization: `Bearer ${authToken}` } : {}),
      },
      body,
    }),
  );

  if (!res.ok) {
    let data: unknown;
    let msg = `${method} ${path} failed: ${res.status}`;
    try {
      data = await res.json();
      msg = getErrorMessage(data, msg);
    } catch {
      /* body wasn't JSON */
    }
    throw new ApiError(msg, res.status, data);
  }

  return (await res.json()) as T;
}

async function requestBlob(path: string): Promise<Blob> {
  const res = await withRefresh(path, () =>
    fetch(`${API_URL}${path}`, {
      method: "GET",
      credentials: "include",
      headers: {
        ...(authToken ? { Authorization: `Bearer ${authToken}` } : {}),
      },
    }),
  );

  if (!res.ok) {
    let msg = `GET ${path} failed: ${res.status}`;
    try {
      const data = await res.json();
      msg = getErrorMessage(data, msg);
    } catch {
      /* body wasn't JSON */
    }
    throw new Error(msg);
  }

  return res.blob();
}

// A download: the bytes plus the filename the server chose. Kept separate from
// apiGetBlob because a file the user saves needs a name, and only the
// Content-Disposition header knows it.
// `headers` is there for the few downloads that report more than the file
// (a zip naming what it left out); saving ignores it.
export type ApiFile = { blob: Blob; fileName: string; headers?: Headers };

// `body` turns this into a POST: some downloads are built from input too large
// or too structured for a query string (the CP8D converter posts a whole table
// of hand-entered rows), and they still come back as a file, not JSON.
async function requestFile(
  path: string,
  fallbackName: string,
  body?: unknown,
): Promise<ApiFile> {
  const method = body === undefined ? "GET" : "POST";
  const res = await withRefresh(path, () =>
    fetch(`${API_URL}${path}`, {
      method,
      credentials: "include",
      headers: {
        ...(authToken ? { Authorization: `Bearer ${authToken}` } : {}),
        ...(body === undefined ? {} : { "Content-Type": "application/json" }),
      },
      ...(body === undefined ? {} : { body: JSON.stringify(body) }),
    }),
  );

  if (!res.ok) {
    let data: unknown;
    let msg = `${method} ${path} failed: ${res.status}`;
    try {
      data = await res.json();
      msg = getErrorMessage(data, msg);
    } catch {
      /* body wasn't JSON */
    }
    throw new ApiError(msg, res.status, data);
  }

  return {
    blob: await res.blob(),
    fileName: parseFileName(res.headers.get("Content-Disposition")) ?? fallbackName,
    headers: res.headers,
  };
}

// Pulls the filename out of `attachment; filename="x.csv"`, preferring the
// RFC 5987 `filename*=UTF-8''…` form when the server sends both.
function parseFileName(header: string | null): string | null {
  if (!header) return null;

  const encoded = /filename\*=UTF-8''([^;]+)/i.exec(header);
  if (encoded) {
    try {
      return decodeURIComponent(encoded[1]);
    } catch {
      /* fall through to the plain form */
    }
  }

  const plain = /filename="?([^";]+)"?/i.exec(header);
  return plain ? plain[1].trim() : null;
}

// Hands a downloaded file to the browser's save flow.
export function saveFile({ blob, fileName }: ApiFile) {
  const url = URL.createObjectURL(blob);
  const link = document.createElement("a");
  link.href = url;
  link.download = fileName;
  document.body.appendChild(link);
  link.click();
  link.remove();
  window.setTimeout(() => URL.revokeObjectURL(url), 60_000);
}

// Opens a streaming (e.g. SSE) response. Kept here rather than in the caller
// because only this module holds `authToken` — EventSource can't attach it as
// a header, so any long-lived stream has to go through `fetch` like every
// other request.
export async function apiOpenStream(path: string, signal: AbortSignal): Promise<Response> {
  const res = await fetch(`${API_URL}${path}`, {
    method: "GET",
    credentials: "include",
    headers: {
      ...(authToken ? { Authorization: `Bearer ${authToken}` } : {}),
    },
    signal,
  });

  if (!res.ok || !res.body) {
    throw new ApiError(`GET ${path} failed: ${res.status}`, res.status);
  }

  return res;
}

// POSTs a JSON body and opens the streamed (SSE) answer — for a request whose
// response arrives in parts. Same token, refresh-and-retry and error handling
// as apiPost; reading the stream is the caller's.
export async function apiPostStream(path: string, body: unknown): Promise<Response> {
  const res = await withRefresh(path, () =>
    fetch(`${API_URL}${path}`, {
      method: "POST",
      credentials: "include",
      headers: {
        "Content-Type": "application/json",
        Accept: "text/event-stream",
        ...(authToken ? { Authorization: `Bearer ${authToken}` } : {}),
      },
      body: JSON.stringify(body),
    }),
  );

  if (!res.ok || !res.body) {
    let data: unknown;
    let msg = `POST ${path} failed: ${res.status}`;
    try {
      data = await res.json();
      msg = getErrorMessage(data, msg);
    } catch {
      /* body wasn't JSON */
    }
    throw new ApiError(msg, res.status, data);
  }

  return res;
}

// GETs are de-duplicated and their answers cached; see api-cache. Callers get
// the same promise contract as before — the cache only changes how fast it
// settles, and useCachedQuery is what turns that into "no spinner".
export const apiGet = <T>(path: string) =>
  cache.dedupe(path, async () => {
    const data = await request<T>("GET", path);
    cache.put(path, data);
    return data;
  });

/** Bypass the cache for one read — for a poll that must see the server's truth. */
export const apiGetFresh = <T>(path: string) => request<T>("GET", path);

export const apiPost = <T>(path: string, body?: unknown) =>
  request<T>("POST", path, body).then((r) => {
    cache.invalidateFor(path);
    return r;
  });
export const apiPostForm = <T>(path: string, body: FormData) =>
  requestForm<T>("POST", path, body).then((r) => {
    cache.invalidateFor(path);
    return r;
  });
export const apiPutForm = <T>(path: string, body: FormData) =>
  requestForm<T>("PUT", path, body).then((r) => {
    cache.invalidateFor(path);
    return r;
  });
export const apiGetBlob = (path: string) => requestBlob(path);
export const apiPostFile = (path: string, fallbackName: string, body: unknown) =>
  requestFile(path, fallbackName, body);

export const apiGetFile = (path: string, fallbackName: string) =>
  requestFile(path, fallbackName);
export const apiPut = <T>(path: string, body?: unknown) =>
  request<T>("PUT", path, body).then((r) => {
    cache.invalidateFor(path);
    return r;
  });
export const apiPatch = <T>(path: string, body?: unknown) =>
  request<T>("PATCH", path, body).then((r) => {
    cache.invalidateFor(path);
    return r;
  });
export const apiDelete = <T>(path: string) =>
  request<T>("DELETE", path).then((r) => {
    cache.invalidateFor(path);
    return r;
  });

// Fire-and-forget POST that survives the page being hidden or closed
// (`keepalive`), for the last few bytes a tab sends on its way out. No refresh
// on a 401, no cache, no error: by the time it settles nobody is listening.
// Browsers cap keepalive bodies at about 64 KB, so keep them small.
export function apiPostKeepalive(path: string, body: unknown): void {
  try {
    void fetch(`${API_URL}${path}`, {
      method: "POST",
      credentials: "include",
      keepalive: true,
      headers: {
        "Content-Type": "application/json",
        ...(authToken ? { Authorization: `Bearer ${authToken}` } : {}),
      },
      body: JSON.stringify(body),
    }).catch(() => {});
  } catch {
    /* a browser without keepalive: the events are lost, nothing else is */
  }
}
