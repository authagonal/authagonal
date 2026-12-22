// A user flagged to change their password (a migrated Duende `ChangePassword`) gets no session from a
// correct password: the sign-in answers `password_change_required` with a reset token, and the login app
// takes the user to its reset page and says why. One test per flow, titled with its flow id and a colon
// (F1: .. F5:). Each makes its own user through the admin API, flags it on the user's row in the Users
// table (as a migration does), signs in through the real login page, and removes the user after.
// See playwright.config.ts for the environment.
import { test, expect, type APIRequestContext, type Page } from '@playwright/test';
import {
  authorizeUrl, cleanup, createUser, GOOD_PASSWORD, NEW_PASSWORD, passwordChangeRequired, REDIRECT_URI,
  setPasswordChangeRequired, totpCode, type TestUser,
} from './support';

// The reason the reset page gives, as the English locale words it (login-app/src/i18n/en.json).
const REASON = 'Your password must be changed before you can continue. Choose a new password below.';

test.afterEach(cleanup);

const content = (page: Page) => page.locator('[data-auth="content"]');

/**
 * Whether the browser (its cookies) holds a session, as the server itself answers: /api/auth/session
 * names the signed-in user, and without a session challenges (a redirect to the login page, or a 401).
 */
async function hasSession(page: Page): Promise<boolean> {
  const r = await page.request.get('/api/auth/session', { maxRedirects: 0 });
  if (r.status() === 200) return Boolean(((await r.json()) as { userId?: string }).userId);
  expect([301, 302, 303, 307, 401]).toContain(r.status());
  return false;
}

/** Starts the stack's authorization-code flow, which lands on the login page, and submits email and password. */
async function signIn(page: Page, user: { email: string }, password: string) {
  await page.goto(authorizeUrl());
  await page.fill('#email', user.email);
  // Exact: a connection the tenant lists is a "Continue with <name>" button on the same page.
  await page.getByRole('button', { name: 'Continue', exact: true }).click();
  await page.fill('#password', password);
  await page.click('[data-auth="submit-button"]');
}

/** A sign-in that was let through ends at the client's redirect URI carrying the authorization code. */
async function expectSignedIn(page: Page) {
  await page.waitForURL((u) => u.href.startsWith(REDIRECT_URI) && u.searchParams.has('code'));
  expect(await hasSession(page)).toBe(true);
}

async function expectResetPageWithReason(page: Page) {
  await page.waitForURL(/\/login\/reset-password\?/);
  const url = new URL(page.url());
  expect(url.searchParams.get('p')).toMatch(/^[A-Za-z0-9_-]{43}$/);
  await expect(page.getByTestId('password-change-required')).toHaveText(REASON);
  await expect(page.locator('#newPassword')).toBeVisible();
  expect(await hasSession(page)).toBe(false);
}

async function setNewPassword(page: Page, password: string) {
  await page.fill('#newPassword', password);
  await page.fill('#confirmPassword', password);
  await page.click('button[type=submit]');
  await expect(content(page)).toContainText('Your password has been reset');
}

/** Enrols an authenticator app for the user, over an authenticated session of its own, and returns its secret. */
async function enrolTotp(request: APIRequestContext, user: TestUser): Promise<string> {
  const login = await request.post('/api/auth/login', { data: { email: user.email, password: user.password } });
  expect(login.status()).toBe(200);
  const setup = await request.post('/api/auth/mfa/totp/setup');
  expect(setup.status()).toBe(200);
  const { setupToken, manualKey } = (await setup.json()) as { setupToken: string; manualKey: string };
  const confirm = await request.post('/api/auth/mfa/totp/confirm', {
    data: { setupToken, code: totpCode(manualKey) },
  });
  expect(confirm.status()).toBe(200);
  await request.post('/api/auth/logout');
  return manualKey;
}

test('F1: a flagged user who signs in with the right password gets no session and lands on the reset page with the reason', async ({ page }) => {
  const user = await createUser('f1');
  await setPasswordChangeRequired(user.id);

  const answered = page.waitForResponse((r) => r.url().includes('/api/auth/login') && r.request().method() === 'POST');
  await signIn(page, user, user.password);
  const answer = await answered;
  expect(answer.status()).toBe(403);
  expect(await answer.json()).toMatchObject({ error: 'password_change_required' });

  await expectResetPageWithReason(page);
  expect(await passwordChangeRequired(user.id)).toBe(true);
});

test('F2: that user sets a new password on the reset page, then signs in with it and gets a session', async ({ page }) => {
  const user = await createUser('f2');
  await setPasswordChangeRequired(user.id);

  await signIn(page, user, user.password);
  await expectResetPageWithReason(page);
  await setNewPassword(page, NEW_PASSWORD);
  expect(await hasSession(page)).toBe(false);

  await signIn(page, user, NEW_PASSWORD);
  await expectSignedIn(page);
});

test('F3: a second sign-in after the reset is not gated, because the flag is cleared', async ({ page }) => {
  const user = await createUser('f3');
  await setPasswordChangeRequired(user.id);

  await signIn(page, user, user.password);
  await expectResetPageWithReason(page);
  await setNewPassword(page, NEW_PASSWORD);
  expect(await passwordChangeRequired(user.id)).toBe(false);

  await signIn(page, user, NEW_PASSWORD);
  await expectSignedIn(page);

  // Signed out, a second sign-in goes straight through as well.
  await page.request.post('/api/auth/logout');
  expect(await hasSession(page)).toBe(false);
  await signIn(page, user, NEW_PASSWORD);
  await expectSignedIn(page);
});

test('F4: an unflagged user signs in as before', async ({ page }) => {
  const user = await createUser('f4');
  expect(await passwordChangeRequired(user.id)).toBe(false);

  await signIn(page, user, GOOD_PASSWORD);
  await expectSignedIn(page);
  expect(page.url()).not.toContain('reset-password');
});

test('F5: a flagged user with MFA enrolled is gated only after the MFA step', async ({ page, playwright, baseURL }) => {
  const user = await createUser('f5');
  const secret = await enrolTotp(await playwright.request.newContext({ baseURL }), user);
  await setPasswordChangeRequired(user.id);

  await signIn(page, user, user.password);
  // The right password alone leads to the MFA challenge, not to the reset page: the user has not yet
  // proved their second factor, and no reset token is handed to someone who has not.
  await page.waitForURL(/\/login\/mfa-challenge\?/);
  await expect(page.locator('#mfa-code')).toBeVisible();
  expect(page.url()).not.toContain('reset-password');
  expect(await hasSession(page)).toBe(false);

  // The code of the next step: the enrolment burned the current one, and the server accepts one step ahead.
  const verified = page.waitForResponse((r) => r.url().includes('/api/auth/mfa/verify'));
  await page.fill('#mfa-code', totpCode(secret, 1));
  expect((await verified).status()).toBe(403);

  await expectResetPageWithReason(page);
  expect(await passwordChangeRequired(user.id)).toBe(true);
});
