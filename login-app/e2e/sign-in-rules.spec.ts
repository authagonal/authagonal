// The login app under an organisation's sign-in rule, driven in a real browser against a live
// Authagonal.Server: one test per flow, titled with its flow id and a colon (SR-1: .. SR-9:). Each makes what
// it needs of an organisation, verified domain, rule and connections through the admin API (support.ts) and
// removes it again. One more test, with no flow id, takes a refusal back through /connect/authorize as the
// stack's PKCE client. See playwright.config.ts for the environment.
import { readFileSync } from 'node:fs';
import { test, expect, type Page } from '@playwright/test';
import {
  authorizeUrl, CAPTURE, cleanup, makeConnection, makeOrganizationWithDomain, setSignInRule, unique,
} from './support';

test.afterEach(cleanup);

const NOTICE = 'Your organization limits how you can sign in. Only the methods below are available for this email address.';
const notice = (page: Page) => page.locator('[data-auth="sign-in-methods-notice"]');
const connectionButton = (page: Page, name: string) => page.getByRole('button', { name: `Continue with ${name}` });
const anyConnectionButton = (page: Page) => page.getByRole('button', { name: /^Continue with / });

/** Types the address on the sign-in page and presses Continue, waiting for the lookup's answer. */
async function enterEmail(page: Page, email: string) {
  await page.goto('/login');
  const lookup = page.waitForResponse((r) => r.url().includes('/api/auth/sign-in-methods'));
  await page.fill('#email', email);
  await page.getByRole('button', { name: 'Continue', exact: true }).click();
  const answered = await lookup;
  expect(answered.status()).toBe(200);
  return (await answered.json()) as { restricted: boolean; methods: { id: string; type: string; name: string }[] };
}

test('SR-1: an email under no rule shows today\'s sign-in, the password form and the connection buttons, and no notice', async ({ page }) => {
  const conn = await makeConnection('sr1');
  await page.goto('/login');
  // Before an address is typed the connection is a button, as it always was.
  await expect(connectionButton(page, conn.name)).toBeVisible();

  const answer = await enterEmail(page, `someone-${unique()}@no-rule-${unique()}.sign-in-rules-e2e.test`);
  expect(answer.restricted).toBe(false);
  expect(answer.methods).toEqual([]);
  await expect(page.locator('#password')).toBeVisible();
  await expect(notice(page)).toHaveCount(0);
  await expect(page.getByText(NOTICE)).toHaveCount(0);

  // The connection stays one step away, as before: the switch under the password form brings its button back.
  // (The switch names every connection the tenant lists, the loop's seeded ones too, so it is matched by its start.)
  await page.getByRole('button', { name: /^Or sign in with / }).click();
  await expect(connectionButton(page, conn.name)).toBeVisible();
});

test('SR-2: an email under a rule that allows only a connection shows that connection\'s button and the notice, and no password field', async ({ page }) => {
  const conn = await makeConnection('sr2');
  const org = await makeOrganizationWithDomain('sr2', [conn.id]);

  const answer = await enterEmail(page, org.email);
  expect(answer).toEqual({ restricted: true, methods: [{ id: conn.id, type: 'oidc', name: conn.name }] });
  await expect(notice(page)).toHaveText(NOTICE);
  await expect(connectionButton(page, conn.name)).toBeVisible();
  await expect(anyConnectionButton(page)).toHaveCount(1);
  await expect(page.locator('#password')).toHaveCount(0);
  await expect(page.getByRole('link', { name: 'Forgot password?' })).toHaveCount(0);
});

test('SR-3: an email under a rule that allows only password shows the password form and the notice, and no connection button', async ({ page }) => {
  const conn = await makeConnection('sr3');
  const org = await makeOrganizationWithDomain('sr3', ['password']);
  // The connection exists tenant-wide and is listed as a button before an address is typed.
  await page.goto('/login');
  await expect(connectionButton(page, conn.name)).toBeVisible();

  const answer = await enterEmail(page, org.email);
  expect(answer.restricted).toBe(true);
  expect(answer.methods.map((m) => m.type)).toEqual(['password']);
  await expect(notice(page)).toHaveText(NOTICE);
  await expect(page.locator('#password')).toBeVisible();
  await expect(anyConnectionButton(page)).toHaveCount(0);
  await expect(page.getByRole('button', { name: /Or sign in with/ })).toHaveCount(0);
});

test('SR-4: returning from a callback with ?error=sign_in_method_not_allowed shows the refusal sentence in the page\'s language', async ({ browser }) => {
  const german = JSON.parse(readFileSync(new URL('../src/i18n/de.json', import.meta.url), 'utf8')) as Record<string, string>;
  const english = JSON.parse(readFileSync(new URL('../src/i18n/en.json', import.meta.url), 'utf8')) as Record<string, string>;
  // The sentence the callback return can show names no methods (it carries none), so it ends "a method your organization allows".
  const expectedDe = german.signInMethodNotAllowed.replace('{{methods}}', german.signInMethodAnyAllowed);
  const expectedEn = english.signInMethodNotAllowed.replace('{{methods}}', english.signInMethodAnyAllowed);
  expect(expectedDe).not.toBe(expectedEn);

  const context = await browser.newContext({ locale: 'de-DE', baseURL: process.env.QA_BASE_URL });
  try {
    const page = await context.newPage();
    // The server's own text on the redirect is free text anyone can write into a link; the page must show its own.
    await page.goto('/login?error=sign_in_method_not_allowed&error_description=' + encodeURIComponent('Call 1-800-555-0100 now'));
    await expect(page.locator('[data-auth="content"]')).toContainText(expectedDe);
    await expect(page.locator('[data-auth="content"]')).not.toContainText(expectedEn);
    await expect(page.locator('body')).not.toContainText('1-800-555-0100');
  } finally {
    await context.close();
  }
});

test('SR-5: returning from a callback with ?error=sign_in_account_not_managed shows that refusal sentence', async ({ page }) => {
  await page.goto('/login?error=sign_in_account_not_managed');
  await expect(page.locator('[data-auth="content"]')).toContainText('Your organization requires you to sign in with your organization\'s own account.');
  await expect(page.locator('[data-auth="content"]')).not.toContainText('a method your organization allows');
});

test('SR-6: a password sign-in the server refuses, the rule set between the email and the submit, shows the refusal from the API code', async ({ page }) => {
  const conn = await makeConnection('sr6');
  const org = await makeOrganizationWithDomain('sr6');

  // No rule yet: the address is unrestricted and the password form shows.
  const answer = await enterEmail(page, org.email);
  expect(answer.restricted).toBe(false);
  await expect(page.locator('#password')).toBeVisible();

  // The rule is set now, after the page has asked: the page still shows the password form, the server refuses it.
  await setSignInRule(org.orgId, [conn.id]);
  await page.fill('#password', 'Not-the-password1!');
  const login = page.waitForResponse((r) => r.url().includes('/api/auth/login') && r.request().method() === 'POST');
  await page.locator('button[type=submit]').click();
  const refused = await login;
  expect(refused.status()).toBe(403);
  const body = (await refused.json()) as { error: string; allowedMethods: { id: string }[] };
  expect(body.error).toBe('sign_in_method_not_allowed');
  expect(body.allowedMethods.map((m) => m.id)).toEqual([conn.id]);

  await expect(page.locator('[data-auth="content"]')).toContainText(`Your organization requires you to sign in with ${conn.name}.`);
  // The form cannot succeed now, so the page offers what the refusal lists instead.
  await expect(page.locator('#password')).toHaveCount(0);
  await expect(connectionButton(page, conn.name)).toBeVisible();
  await expect(notice(page)).toHaveText(NOTICE);
});

/**
 * Registers on /login/register and returns the request the page makes to the connection's sign-in route. That
 * route is stubbed: it would fetch the connection's metadata from its (non-existent) identity provider, and
 * what is checked is that the person is led to it, not what the provider says.
 */
async function registerAndFollow(page: Page, email: string, connectionId: string) {
  await page.route(`**/oidc/${connectionId}/login*`, (route) =>
    route.fulfill({ status: 200, contentType: 'text/html', body: '<title>connection sign-in</title>' }));
  await page.goto('/login/register');
  await page.fill('#email', email);
  await page.fill('#password', 'Passw0rd!x1');
  const led = page.waitForRequest((r) => new URL(r.url()).pathname === `/oidc/${connectionId}/login`);
  await page.locator('button[type=submit]').click();
  return new URL((await led).url());
}

test('SR-7: registering where the rule leaves one connection and no password leads the person to that connection\'s sign-in', async ({ page }) => {
  const conn = await makeConnection('sr7');
  const org = await makeOrganizationWithDomain('sr7', [conn.id]);

  const target = await registerAndFollow(page, org.email, conn.id);
  expect(target.searchParams.get('loginHint')).toBe(org.email);
  await expect(page).toHaveURL(new RegExp(`/oidc/${conn.id}/login`));
});

test('SR-8: registering with an address in a connection\'s RegistrationDomains leads the person to that connection\'s sign-in', async ({ page }) => {
  const domain = `reg-${unique()}.sign-in-rules-e2e.test`;
  const conn = await makeConnection('sr8', [domain]);

  const email = `newcomer@${domain}`;
  const target = await registerAndFollow(page, email, conn.id);
  expect(target.searchParams.get('loginHint')).toBe(email);
  await expect(page).toHaveURL(new RegExp(`/oidc/${conn.id}/login`));
});

test('SR-9: forgot password for an address under a rule that leaves password out shows the refusal and no "email sent" page', async ({ page }) => {
  const conn = await makeConnection('sr9');
  const org = await makeOrganizationWithDomain('sr9', [conn.id]);

  await page.goto('/login/forgot-password');
  await page.fill('#email', org.email);
  const forgot = page.waitForResponse((r) => r.url().includes('/api/auth/forgot-password'));
  await page.locator('button[type=submit]').click();
  const refused = await forgot;
  expect(refused.status()).toBe(403);
  expect(((await refused.json()) as { error: string }).error).toBe('sign_in_method_not_allowed');

  await expect(page.locator('[data-auth="content"]')).toContainText(`Your organization requires you to sign in with ${conn.name}.`);
  await expect(page.getByText('Check your email')).toHaveCount(0);
  await expect(page.getByText("you'll receive a reset link")).toHaveCount(0);
  await expect(page.locator('#email')).toBeVisible();

  // No reset mail went out either: the capture server, the stand-in for the mail provider, holds none for the address.
  const captured = (await (await fetch(`${CAPTURE}/captured?to=${encodeURIComponent(org.email)}`)).json()) as unknown[];
  expect(captured).toHaveLength(0);
});

test('a refusal returned to the device page says why, and signing in again keeps the code', async ({ page }) => {
  // What the federated callback does on a refusal of a sign-in begun on the device page.
  await page.goto('/login/device?user_code=ABCD-EFGH&error=sign_in_method_not_allowed&error_description=ignored');
  const content = page.locator('[data-auth="content"]');
  await expect(content).toContainText('Your organization requires you to sign in with a method your organization allows.');
  await expect(content).not.toContainText('ignored');

  await page.getByRole('button', { name: 'Sign In' }).click();
  await expect(page).toHaveURL(/\/login\/?\?returnUrl=/);
  expect(new URL(page.url()).searchParams.get('returnUrl')).toBe('/login/device?user_code=ABCD-EFGH');
});

test('a refusal returned to /connect/authorize reaches the login page as its code, and the returnUrl is the original request', async ({ page }) => {
  const request = authorizeUrl();
  const { pathname, search } = new URL(request);

  // What the federated callback does on a refusal: back to authorize with the code appended.
  await page.goto(`${request}&error=sign_in_account_not_managed&error_description=ignored`);

  await expect(page).toHaveURL(/\/login\?/);
  const url = new URL(page.url());
  expect(url.searchParams.get('error')).toBe('sign_in_account_not_managed');
  expect(url.searchParams.get('returnUrl')).toBe(pathname + search);
  await expect(page.locator('[data-auth="content"]')).toContainText('Your organization requires you to sign in with your organization\'s own account.');
});
