import { createHash, createHmac, randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';

/** The environment the loop (or a developer) points the suite at; see playwright.config.ts. */
export const BASE = required('QA_BASE_URL');
export const CAPTURE = required('QA_CAPTURE_URL');
const CRED = JSON.parse(readFileSync(required('QA_ADMIN_CRED_FILE'), 'utf8')) as {
  client_id: string; client_secret: string; scope: string;
};

function required(name: string): string {
  const v = process.env[name];
  if (!v) throw new Error(`${name} is not set (see e2e/playwright.config.ts)`);
  return v;
}

/**
 * Prefix on everything the suite creates, so a leftover is recognisable: QA_USER_PREFIX when the loop
 * that started the stack sets one, else the prefix accept-invite.spec.ts has always run under.
 */
export const PREFIX = process.env.QA_USER_PREFIX || 'authagonal-org-to-library-01-';

// ---- admin API ---------------------------------------------------------------------------------

// One token serves every admin call until it is near its end: the server limits token requests per client,
// and a flow that makes an organisation, a domain, a rule and a connection and then removes them all makes
// many more calls than the invite flows do.
let cachedToken: { value: string; expiresAt: number } | undefined;

async function adminToken(): Promise<string> {
  if (cachedToken && Date.now() < cachedToken.expiresAt) return cachedToken.value;
  const r = await fetch(`${BASE}/connect/token`, {
    method: 'POST',
    headers: {
      Authorization: 'Basic ' + Buffer.from(`${CRED.client_id}:${CRED.client_secret}`).toString('base64'),
      'Content-Type': 'application/x-www-form-urlencoded',
    },
    body: new URLSearchParams({ grant_type: 'client_credentials', scope: CRED.scope }),
  });
  const j = (await r.json()) as { access_token?: string; expires_in?: number };
  if (!j.access_token) throw new Error(`admin token: ${r.status} ${JSON.stringify(j)}`);
  // Renewed a minute before it ends; a token answered without a lifetime is not kept.
  cachedToken = j.expires_in ? { value: j.access_token, expiresAt: Date.now() + (j.expires_in - 60) * 1000 } : undefined;
  return j.access_token;
}

// The admin API's bodies are read ad hoc by the flows (ids, member lists), so they stay loosely typed.
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export type AdminResponse = { status: number; json: any };

export async function admin(method: string, path: string, body?: unknown): Promise<AdminResponse> {
  const r = await fetch(BASE + path, {
    method,
    headers: { Authorization: 'Bearer ' + (await adminToken()), 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  return { status: r.status, json: await r.json().catch(() => null) };
}

// ---- invites, as the invitee receives them -----------------------------------------------------

export interface Invite {
  userId: string;
  orgId?: string;
  orgSlug?: string;
  /** The invite link's path and query, read from the captured email. */
  path: string;
  /** The `p` parameter of that link. */
  token: string;
}

/** What a test made on the server, removed again by `cleanup`. */
const made: { orgs: string[]; users: string[]; connections: string[] } = { orgs: [], users: [], connections: [] };

/**
 * Invites a new user through the admin API and returns the link the invitation email carries. The link
 * is read from the email the capture server holds (the stand-in for Resend), never composed here.
 */
export async function invite(tag: string, withOrganization: boolean, orgName?: string, address?: string): Promise<Invite> {
  let orgId: string | undefined;
  let orgSlug: string | undefined;
  if (withOrganization) {
    orgSlug = `${PREFIX}e2e-${tag}`;
    const o = await admin('POST', '/api/v1/organizations', { slug: orgSlug, name: orgName ?? orgSlug });
    if (o.status !== 201) throw new Error(`create organisation: ${o.status} ${JSON.stringify(o.json)}`);
    orgId = o.json.id as string;
    made.orgs.push(orgId);
  }
  const email = address ?? `${PREFIX}e2e-${tag}@authagonal-org-to-library-01.test`;
  const i = await admin('POST', '/api/v1/profile/invite', { email, organizationId: orgId });
  if (i.status !== 200) throw new Error(`invite: ${i.status} ${JSON.stringify(i.json)}`);
  made.users.push(i.json.userId as string);

  let href = '';
  for (let n = 0; n < 80 && !href; n++) {
    const got = (await (await fetch(`${CAPTURE}/captured?to=${encodeURIComponent(email)}`)).json()) as { html?: string }[];
    const m = got.length ? /href="([^"]*accept-invite[^"]*)"/.exec(got[got.length - 1].html ?? '') : null;
    if (m) href = m[1].replace(/&amp;/g, '&');
    else await new Promise((r) => setTimeout(r, 250));
  }
  if (!href) throw new Error(`no invite email captured for ${email}`);
  const u = new URL(href);
  return { userId: i.json.userId as string, orgId, orgSlug, path: u.pathname + u.search, token: u.searchParams.get('p')! };
}

/** Removes the organisations, users and connections the test made. */
export async function cleanup(): Promise<void> {
  for (const o of made.orgs.splice(0)) await admin('DELETE', `/api/v1/organizations/${o}`);
  for (const u of made.users.splice(0)) await admin('DELETE', `/api/v1/profile/${u}`);
  for (const c of made.connections.splice(0)) await admin('DELETE', `/api/v1/oidc/connections/${c}`);
}

// ---- organisations, verified domains, sign-in rules and connections ----------------------------------

/** A short suffix that is new on every call, so a domain or name left by an earlier run can never collide. */
export function unique(): string {
  return Date.now().toString(36) + Math.random().toString(36).slice(2, 6);
}

/**
 * Makes a tenant-level OIDC connection and returns its id and display name. The login page lists it as a
 * button. Its metadata host is never fetched until a sign-in with it starts, which these flows do not do.
 */
export async function makeConnection(tag: string, registrationDomains?: string[]): Promise<{ id: string; name: string }> {
  const name = `${PREFIX}${tag}-${unique()}`;
  const r = await admin('POST', '/api/v1/oidc/connections', {
    connectionName: name,
    metadataLocation: 'https://idp.sign-in-rules-e2e.test/.well-known/openid-configuration',
    clientId: 'e2e-client',
    clientSecret: 'e2e-secret',
    allowedDomains: [],
    jitProvisioningEnabled: true,
    registrationDomains,
  });
  if (r.status !== 201) throw new Error(`create OIDC connection: ${r.status} ${JSON.stringify(r.json)}`);
  made.connections.push(r.json.connectionId as string);
  return { id: r.json.connectionId as string, name };
}

/**
 * Makes an organisation that holds one verified domain, optionally with a sign-in rule that allows
 * `methods` (`password`, `passkey`, connection ids), and returns the organisation, the domain and an
 * address on it.
 */
export async function makeOrganizationWithDomain(tag: string, methods?: string[]): Promise<{ orgId: string; domain: string; email: string }> {
  const suffix = unique();
  const o = await admin('POST', '/api/v1/organizations', { slug: `${PREFIX}${tag}-${suffix}`, name: `${PREFIX}${tag}-${suffix}` });
  if (o.status !== 201) throw new Error(`create organisation: ${o.status} ${JSON.stringify(o.json)}`);
  const orgId = o.json.id as string;
  made.orgs.push(orgId);
  const domain = `${tag}-${suffix}.sign-in-rules-e2e.test`;
  const d = await admin('POST', `/api/v1/organizations/${orgId}/domains`, { domain, verified: true });
  if (d.status !== 201) throw new Error(`add verified domain: ${d.status} ${JSON.stringify(d.json)}`);
  if (methods) await setSignInRule(orgId, methods);
  return { orgId, domain, email: `someone@${domain}` };
}

/** Puts an organisation's sign-in rule: the methods it allows, with no tenant or hosted-domain pins. */
export async function setSignInRule(orgId: string, methods: string[]): Promise<void> {
  const r = await admin('PUT', `/api/v1/organizations/${orgId}/sign-in-rules`, { methods, tenantPins: {}, hostedDomainPins: [] });
  if (r.status !== 200) throw new Error(`put sign-in rule: ${r.status} ${JSON.stringify(r.json)}`);
}

// ---- expiring a real invite's grant ------------------------------------------------------------

// Azurite's published development account and key (docs: "Use the Azurite emulator for local Azure
// Storage development"), the storage the loop's server persists grants in.
const ACCOUNT = 'devstoreaccount1';
const KEY = 'Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==';
const TABLE_ENDPOINT = (process.env.QA_TABLE_ENDPOINT || `http://127.0.0.1:18473/${ACCOUNT}`).replace(/\/+$/, '');

async function table(method: string, resource: string, body?: unknown): Promise<Response> {
  const url = new URL(`${TABLE_ENDPOINT}/${resource}`);
  const date = new Date().toUTCString();
  // Shared Key Lite for the Table service: sign the date and the canonicalised resource, which for the
  // emulator's path-style endpoint is the account followed by the whole request path.
  const signature = createHmac('sha256', Buffer.from(KEY, 'base64'))
    .update(`${date}\n/${ACCOUNT}${url.pathname}`)
    .digest('base64');
  return fetch(url, {
    method,
    headers: {
      'x-ms-date': date,
      'x-ms-version': '2019-02-02',
      Authorization: `SharedKeyLite ${ACCOUNT}:${signature}`,
      Accept: 'application/json;odata=nometadata',
      'Content-Type': 'application/json',
      ...(method === 'MERGE' ? { 'If-Match': '*' } : {}),
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
}

/**
 * Makes the invite's persisted grant genuinely expired, by rewriting its `ExpiresAt` in the server's
 * `Grants` table to a day ago. The grant is the password_reset row the invite minted for its user; the
 * server reads `ExpiresAt` from that row on redeem, so nothing in the product is told the grant is
 * expired — it is.
 */
export async function expireGrant(userId: string): Promise<void> {
  const filter = `SubjectId eq '${userId}' and Type eq 'password_reset'`;
  const found = await table('GET', `Grants()?$filter=${encodeURIComponent(filter)}`);
  if (!found.ok) throw new Error(`Grants query: ${found.status} ${await found.text()}`);
  const rows = ((await found.json()) as { value: { PartitionKey: string; RowKey: string }[] }).value;
  if (rows.length !== 1) throw new Error(`expected one password_reset grant for ${userId}, found ${rows.length}`);
  const { PartitionKey, RowKey } = rows[0];
  const expired = new Date(Date.now() - 24 * 3600 * 1000).toISOString();
  const key = `Grants(PartitionKey='${encodeURIComponent(PartitionKey)}',RowKey='${encodeURIComponent(RowKey)}')`;
  const merged = await table('MERGE', key, { ExpiresAt: expired, 'ExpiresAt@odata.type': 'Edm.DateTime' });
  if (merged.status !== 204) throw new Error(`Grants merge: ${merged.status} ${await merged.text()}`);
}

// ---- users the flows sign in as ----------------------------------------------------------------

export const GOOD_PASSWORD = 'Passw0rd!x1';
export const NEW_PASSWORD = 'N3w-Passw0rd!y2';

export interface TestUser { id: string; email: string; password: string }

/**
 * Makes a confirmed user with a password through the admin API, under the suite's prefix, and removes it
 * again in `cleanup`. `skipProvisioning` because no provisioning app is configured to be called back.
 */
export async function createUser(tag: string): Promise<TestUser> {
  const email = `${PREFIX}${tag}-${Date.now().toString(36)}@authagonal-org-to-library-01.test`;
  const r = await admin('POST', '/api/v1/profile', {
    email, password: GOOD_PASSWORD, emailConfirmed: true, skipProvisioning: true,
  });
  if (r.status !== 201) throw new Error(`create user: ${r.status} ${JSON.stringify(r.json)}`);
  made.users.push(r.json.id as string);
  return { id: r.json.id as string, email, password: GOOD_PASSWORD };
}

function userRow(userId: string): string {
  return `Users(PartitionKey='${encodeURIComponent(userId)}',RowKey='profile')`;
}

/**
 * Flags the user, the way a migrated Duende `ChangePassword` does, by rewriting `PasswordChangeRequired`
 * on the user's row in the server's `Users` table. The server reads the flag from that row at sign-in,
 * so nothing in the product is told the user is flagged — it is.
 */
export async function setPasswordChangeRequired(userId: string, value = true): Promise<void> {
  const merged = await table('MERGE', userRow(userId), { PasswordChangeRequired: value });
  if (merged.status !== 204) throw new Error(`Users merge: ${merged.status} ${await merged.text()}`);
}

/** The flag as the user's row in the `Users` table holds it now. */
export async function passwordChangeRequired(userId: string): Promise<boolean> {
  const got = await table('GET', userRow(userId));
  if (!got.ok) throw new Error(`Users read: ${got.status} ${await got.text()}`);
  return ((await got.json()) as { PasswordChangeRequired?: boolean }).PasswordChangeRequired === true;
}

// ---- the authorization-code flow of the stack's PKCE client -------------------------------------

/** The stack's public PKCE client and its redirect URI (written by the loop's checks/e2e-stack.sh). */
export const CLIENT_ID = process.env.QA_CLIENT_ID || '';
export const REDIRECT_URI = process.env.QA_REDIRECT_URI || '';

/** An authorize URL for the stack's client, with a fresh PKCE challenge: the page it lands on is the login page. */
export function authorizeUrl(): string {
  if (!CLIENT_ID || !REDIRECT_URI) throw new Error('QA_CLIENT_ID and QA_REDIRECT_URI are not set (see e2e/playwright.config.ts)');
  const verifier = randomBytes(32).toString('base64url');
  const challenge = createHash('sha256').update(verifier).digest('base64url');
  const q = new URLSearchParams({
    client_id: CLIENT_ID,
    redirect_uri: REDIRECT_URI,
    response_type: 'code',
    scope: 'openid',
    state: randomBytes(8).toString('hex'),
    code_challenge: challenge,
    code_challenge_method: 'S256',
  });
  return `${BASE}/connect/authorize?${q.toString()}`;
}

// ---- an authenticator app ----------------------------------------------------------------------

function base32Decode(s: string): Buffer {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  let bits = '';
  for (const c of s.replace(/[=\s]/g, '').toUpperCase()) bits += alphabet.indexOf(c).toString(2).padStart(5, '0');
  const out: number[] = [];
  for (let i = 0; i + 8 <= bits.length; i += 8) out.push(parseInt(bits.slice(i, i + 8), 2));
  return Buffer.from(out);
}

/** The RFC 6238 code (SHA-1, 6 digits, 30 s) for the step `stepOffset` steps from now; the server accepts one either side. */
export function totpCode(base32Secret: string, stepOffset = 0): string {
  const step = BigInt(Math.floor(Date.now() / 30_000) + stepOffset);
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(step);
  const h = createHmac('sha1', base32Decode(base32Secret)).update(counter).digest();
  const o = h[h.length - 1] & 0x0f;
  const n = ((h[o] & 0x7f) << 24) | (h[o + 1] << 16) | (h[o + 2] << 8) | h[o + 3];
  return String(n % 1_000_000).padStart(6, '0');
}
