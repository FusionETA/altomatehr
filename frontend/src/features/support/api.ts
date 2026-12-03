import { apiDelete, apiGet, apiPost, apiPut } from "@/shared/lib/api-client";

// Fusioneta support — superadmins only (SUPERADMIN_EMAILS on the server).
// Entering a company is `enterSupport` in features/auth/api.ts: it re-mints
// the session, so it lives with the rest of auth.

export type SupportOrganization = {
  id: string;
  name: string;
  plan: string;
  tier: string | null;
  addons: string[];
  ownerName: string | null;
  ownerEmail: string | null;
  employeeCount: number;
  createdAt: string;
  // Set while a superadmin has it deactivated: when, why and who.
  deactivatedAt: string | null;
  // Payroll Vault on: support can't open this company's payroll.
  payrollVault: boolean;
  payrollVaultTurningOff: boolean;
  deactivatedReason: string | null;
  deactivatedBy: string | null;
};

export const SUPPORT_ORGS_PATH = "/support/organizations";

// Every company. Searched in the browser: the list is small and a keystroke
// should not be a round trip.
export const getSupportOrganizations = () => apiGet<SupportOrganization[]>(SUPPORT_ORGS_PATH);

// Closes a company to everyone in it (its data is kept); a reason is required.
export const deactivateOrganization = (id: string, reason: string) =>
  apiPost<SupportOrganization>(`${SUPPORT_ORGS_PATH}/${encodeURIComponent(id)}/deactivate`, { reason });

export const reactivateOrganization = (id: string) =>
  apiPost<SupportOrganization>(`${SUPPORT_ORGS_PATH}/${encodeURIComponent(id)}/reactivate`);

export type CreateSupportCompany = {
  orgName: string;
  ownerName: string;
  ownerEmail: string;
  // Only for an email with no account yet; an existing account keeps its own.
  password?: string;
  plan: Plan;
  tier: Tier | null;
  claims: boolean;
  attendance: boolean;
};

export type CreateSupportCompanyResult = {
  organizationId: string;
  organizationName: string;
  // False when the email already had an account — its own password applies.
  ownerCreated: boolean;
};

export const createSupportCompany = (body: CreateSupportCompany) =>
  apiPost<CreateSupportCompanyResult>(SUPPORT_ORGS_PATH, body);

export type Plan = "DIY" | "EXPERT";
export type Tier = "FREE" | "PAID";

// The paid add-ons and the modules they unlock (OrgModules.AddonToModules).
export const ADDONS = [
  { key: "expense_claim", label: "Claims" },
  { key: "clock", label: "Attendance" },
] as const;

// A company's package: plan, tier (DIY only) and add-ons. DIY Free never
// unlocks an add-on, whatever is ticked.
export const updateOrganizationPlan = (
  organizationId: string,
  body: { plan: Plan; tier: Tier | null; addons: string[] },
) => apiPut<unknown>(`/organizations/${organizationId}/plan`, body);

// ---- Xero apps (superadmin) ----
// Which Xero app each owner's companies connect through. A secret is sent in
// and never comes back; a client id only by its last 4 characters.

/** "None": the owner's companies don't use Xero — Connect is hidden. */
export type XeroAppChoice = "Shared" | "Original" | "Standalone" | "None";

export type XeroAppCompany = {
  id: string;
  name: string;
  owners: { userId: string; name: string }[];
  connectedTenantName: string | null;
  /** "original" or an app id. Null when not connected. */
  connectedVia: string | null;
  needsReconnect: boolean;
  reconnectToMoveApp: boolean;
};

export type XeroOwnerGroup = {
  userId: string;
  name: string;
  email: string;
  choice: XeroAppChoice;
  xeroAppId: string | null;
  companies: XeroAppCompany[];
};

export type XeroAppSummary = {
  id: string;
  name: string;
  clientIdEnding: string;
  isShared: boolean;
  /** Also serves another product: AltomateHR never removes it from a Xero organisation. */
  usedByAnotherProduct: boolean;
  owners: number;
  connections: number;
  updatedAt: string;
};

export type XeroAppsOverview = {
  redirectUri: string;
  originalApp: {
    configured: boolean;
    clientIdEnding: string | null;
    isShared: boolean;
    connections: number;
    /** Set once it's been moved into the apps list: the app that took it over. */
    movedToAppId: string | null;
  };
  apps: XeroAppSummary[];
  owners: XeroOwnerGroup[];
  companiesWithoutOwner: XeroAppCompany[];
};

/** On an edit, a blank client id or secret keeps the saved one. */
export type SaveXeroApp = {
  name: string;
  clientId?: string;
  clientSecret?: string;
  isShared: boolean;
  usedByAnotherProduct: boolean;
};

export const XERO_APPS_PATH = "/support/xero";
export const getXeroAppsOverview = () => apiGet<XeroAppsOverview>(XERO_APPS_PATH);
export const addXeroApp = (body: SaveXeroApp) => apiPost<XeroAppSummary>(`${XERO_APPS_PATH}/apps`, body);
export const updateXeroApp = (id: string, body: SaveXeroApp) =>
  apiPut<XeroAppSummary>(`${XERO_APPS_PATH}/apps/${id}`, body);
/** The original app (server settings) becomes a normal, editable app; its connections move with it. */
export const adoptOriginalXeroApp = (name: string) =>
  apiPost<XeroAppSummary>(`${XERO_APPS_PATH}/apps/adopt-original`, { name });
export const deleteXeroApp = (id: string) => apiDelete<unknown>(`${XERO_APPS_PATH}/apps/${id}`);
export const setXeroOwnerChoice = (userId: string, body: { choice: XeroAppChoice; xeroAppId: string | null }) =>
  apiPut<unknown>(`${XERO_APPS_PATH}/owners/${userId}`, body);
export const setXeroCompanyOwner = (organizationId: string, ownerUserId: string) =>
  apiPut<unknown>(`${XERO_APPS_PATH}/companies/${organizationId}/owner`, { ownerUserId });

// ---- Blocked sign-ins (superadmin) ----
// Accounts locked after 5 wrong passwords, and networks blocked after 10.
// Held in the server's memory, so this is what's in force right now.

export type LoginBlock = {
  kind: "ACCOUNT" | "IP";
  // Handed back to unblock; opaque here.
  key: string;
  // ACCOUNT: the address typed, and the person when it's a real account
  // (no name: no AltomateHR account has that email). IP: the address.
  email: string | null;
  name: string | null;
  company: string | null;
  ip: string | null;
  untilUtc: string;
  // IP: whose passwords were being tried.
  emailsTried: string[];
};

export const LOGIN_BLOCKS_PATH = "/support/login-blocks";

export const getLoginBlocks = () => apiGet<LoginBlock[]>(LOGIN_BLOCKS_PATH);

// 404 when it had already run out — the caller just re-reads the list.
export const unblockLogin = (block: Pick<LoginBlock, "kind" | "key">) =>
  apiPost<void>(`${LOGIN_BLOCKS_PATH}/unblock`, { kind: block.kind, key: block.key });

// ---- WhatsApp groups: notifications sent to a WhatsApp group (Wazzup) ----
// One group serves one or more companies, so its key and ids are typed once.

export const WHATSAPP_GROUPS_PATH = "/support/whatsapp-groups";

export type WhatsAppGroup = {
  id: string;
  name: string;
  channelId: string;
  groupChatId: string;
  /** A key is stored with the group (never sent back — only its last 4). */
  hasApiKey: boolean;
  apiKeyHint: string | null;
  /** No key of its own; sends with the server's fallback key. */
  usesServerKey: boolean;
  /** Has a key to send with, one way or the other (and sending is on). */
  canSend: boolean;
  /** The stored key won't decrypt any more — paste it again. */
  apiKeyUnreadable: boolean;
  notifications: string[];
  companies: { id: string; name: string; deactivated: boolean }[];
};

export type SaveWhatsAppGroup = {
  name: string;
  /** Required for a new group; blank on an edit keeps the stored key. */
  apiKey: string;
  channelId: string;
  groupChatId: string;
  notifications: string[];
  /** null leaves the group's companies as they are. */
  organizationIds: string[] | null;
};

// Whether the server has a fallback Wazzup key (for groups without their own),
// and whether it sends to WhatsApp at all.
export const getWhatsAppStatus = () => apiGet<{ configured: boolean; enabled: boolean }>("/support/whatsapp");

export const getWhatsAppGroups = () => apiGet<WhatsAppGroup[]>(WHATSAPP_GROUPS_PATH);

export const createWhatsAppGroup = (body: SaveWhatsAppGroup) => apiPost<WhatsAppGroup>(WHATSAPP_GROUPS_PATH, body);

export const updateWhatsAppGroup = (id: string, body: SaveWhatsAppGroup) =>
  apiPut<WhatsAppGroup>(`${WHATSAPP_GROUPS_PATH}/${encodeURIComponent(id)}`, body);

export const deleteWhatsAppGroup = (id: string) =>
  apiDelete<void>(`${WHATSAPP_GROUPS_PATH}/${encodeURIComponent(id)}`);

// Sends a real message to the group, now.
export const testWhatsAppGroup = (id: string) =>
  apiPost<void>(`${WHATSAPP_GROUPS_PATH}/${encodeURIComponent(id)}/test`);
