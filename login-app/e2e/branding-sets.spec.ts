// Client branding sets, driven in a real browser against a live Authagonal.Server: one test per flow, titled
// with its flow id and a colon (BS-1: .. BS-13:). The suite makes one branding set, a client mapped to it for
// each kind of sign-in and one client mapped to none through the admin API, and each test makes the users and
// organisations it needs; all of it is removed again. What is asserted is what a person sees: the set's app
// name in the page's heading and the set's primary colour on a button or a link of that page.
// See playwright.config.ts for the environment.
import { createHash, randomBytes } from 'node:crypto';
import { test, expect, type APIRequestContext, type Locator, type Page } from '@playwright/test';
import {
  admin, BASE, CAPTURE, cleanup, createUser, GOOD_PASSWORD, makeConnection, makeOrganizationWithDomain,
  NEW_PASSWORD, PREFIX, REDIRECT_URI, setSignInRule, totpCode, unique, type TestUser,
} from './support';

const RUN = unique();
const SET = {
  name: `bs-${RUN}`,
  appName: `Reader ${RUN}`,
  color: '#aa1166',
  rgb: 'rgb(170, 17, 102)',
};

const client = {
  web: `bs-${RUN}-web`,
  mfa: `bs-${RUN}-mfa`,
  consent: `bs-${RUN}-consent`,
  device: `bs-${RUN}-device`,
  unmapped: `bs-${RUN}-unmapped`,
};

async function made(path: string, body: unknown): Promise<void> {
  const r = await admin('POST', path, body);
  if (r.status !== 201) throw new Error(`POST ${path}: ${r.status} ${JSON.stringify(r.json)}`);
}

test.beforeAll(async () => {
  await made('/api/v1/branding-sets', {
    name: SET.name,
    branding: {
      appName: SET.appName,
      primaryColor: SET.color,
      darkPrimaryColor: SET.color,
      showRegistration: true,
      showForgotPassword: true,
    },
  });
  const kinds: [string, object][] = [
    [client.web, { brandingSet: SET.name }],
    // mfaPolicy 2 is Required: the admin API takes the enum as a number.
    [client.mfa, { brandingSet: SET.name, mfaPolicy: 2 }],
    [client.consent, { brandingSet: SET.name, requireConsent: true }],
    [client.device, { brandingSet: SET.name, allowedGrantTypes: ['urn:ietf:params:oauth:grant-type:device_code'] }],
    [client.unmapped, {}],
  ];
  for (const [clientId, extra] of kinds) {
    await made('/api/v1/clients', {
      clientId,
      clientName: clientId,
      requireClientSecret: false,
      requirePkce: true,
      allowedGrantTypes: ['authorization_code'],
      redirectUris: [REDIRECT_URI],
      allowedScopes: ['openid', 'profile', 'email'],
      ...extra,
    });
  }
});

test.afterAll(async () => {
  for (const id of Object.values(client)) await admin('DELETE', `/api/v1/clients/${id}`);
  await admin('DELETE', `/api/v1/branding-sets/${SET.name}`);
});

test.afterEach(cleanup);

// ---- what a person sees ---------------------------------------------------------------------------

const appName = (page: Page) => page.locator('[data-auth="app-name"]');
const submit = (page: Page) => page.locator('[data-auth="content"] button[type="submit"]');
const button = (page: Page, name: string) => page.getByRole('button', { name, exact: true });
const link = (page: Page, name: string) => page.getByRole('link', { name, exact: true });

/** The page shows the set's app name, and `painted` (a button's background or a link's text) is its colour. */
async function wearsTheSet(page: Page, painted: Locator, property: 'background-color' | 'color' = 'background-color') {
  // A button under the pointer is painted in its hover shade.
  await page.mouse.move(0, 0);
  await expect(appName(page)).toBeVisible();
  await expect(appName(page)).toHaveText(SET.appName);
  await expect(painted).toBeVisible();
  await expect(painted).toHaveCSS(property, SET.rgb);
}

// ---- the sign-in ----------------------------------------------------------------------------------

function authorize(clientId: string): string {
  const challenge = createHash('sha256').update(randomBytes(32).toString('base64url')).digest('base64url');
  return `${BASE}/connect/authorize?` + new URLSearchParams({
    client_id: clientId,
    redirect_uri: REDIRECT_URI,
    response_type: 'code',
    scope: 'openid',
    state: randomBytes(8).toString('hex'),
    code_challenge: challenge,
    code_challenge_method: 'S256',
  });
}

/** Types the address on the sign-in page and presses Continue, which brings the password field. */
async function typeEmail(page: Page, email: string) {
  await page.fill('#email', email);
  await button(page, 'Continue').click();
  await expect(page.locator('#password')).toBeVisible();
}

async function typePassword(page: Page, password: string) {
  await page.fill('#password', password);
  await page.locator('[data-auth="submit-button"]').click();
}

async function signIn(page: Page, user: TestUser) {
  await typeEmail(page, user.email);
  await typePassword(page, user.password);
}

/** The first captured link to `to` whose address holds `marker`, as the person receives it. */
async function mailLink(to: string, marker: string): Promise<string> {
  for (let n = 0; n < 60; n++) {
    const got = (await (await fetch(`${CAPTURE}/captured?to=${encodeURIComponent(to)}`)).json()) as { html?: string }[];
    for (const mail of got) {
      for (const href of (mail.html ?? '').matchAll(/href="([^"]*)"/g)) {
        if (href[1].includes(marker)) return href[1].replace(/&amp;/g, '&').replace(/&#43;/g, '+');
      }
    }
    await new Promise((r) => setTimeout(r, 250));
  }
  throw new Error(`no mail holding ${marker} captured for ${to}`);
}

/** Asks for a password reset from the mapped client's sign-in and returns the link the mail carries. */
async function requestReset(page: Page, user: TestUser): Promise<string> {
  await page.goto(authorize(client.web));
  await typeEmail(page, user.email);
  await link(page, 'Forgot password?').click();
  // The sign-in page has an #email of its own: wait for the next page before typing into its field.
  await expect(button(page, 'Send reset link')).toBeVisible();
  await page.fill('#email', user.email);
  await button(page, 'Send reset link').click();
  return mailLink(user.email, '/reset-password?');
}

/** Gives the user an authenticator app through the API, in a cookie jar of its own. */
async function enrolTotp(request: APIRequestContext, user: TestUser) {
  const signedIn = await request.post('/api/auth/login', { data: { email: user.email, password: user.password } });
  expect(signedIn.status()).toBe(200);
  const setup = await request.post('/api/auth/mfa/totp/setup');
  expect(setup.status()).toBe(200);
  const { setupToken, manualKey } = (await setup.json()) as { setupToken: string; manualKey: string };
  const confirmed = await request.post('/api/auth/mfa/totp/confirm', { data: { setupToken, code: totpCode(manualKey) } });
  expect(confirmed.status()).toBe(200);
}

// ---- the flows ------------------------------------------------------------------------------------

test('BS-1: the sign-in page of a mapped client, reached from /connect/authorize, wears its set', async ({ page }) => {
  await page.goto(authorize(client.web));
  await expect(page.locator('#email')).toBeVisible();
  await wearsTheSet(page, button(page, 'Continue'));
});

test('BS-2: the register page reached from that sign-in wears the set', async ({ page }) => {
  await page.goto(authorize(client.web));
  await link(page, 'Create one').click();
  await expect(page.locator('#firstName')).toBeVisible();
  await wearsTheSet(page, submit(page));
  // Reopened from its address, the page is the same.
  await page.reload();
  await wearsTheSet(page, submit(page));
});

test('BS-3: the forgotten-password page reached from that sign-in wears the set', async ({ page }) => {
  await page.goto(authorize(client.web));
  await typeEmail(page, `${PREFIX}bs3-${RUN}@authagonal-org-to-library-01.test`);
  await link(page, 'Forgot password?').click();
  await wearsTheSet(page, button(page, 'Send reset link'));
  await page.reload();
  await wearsTheSet(page, button(page, 'Send reset link'));
});

test('BS-4: the reset-password page reached from the mailed link wears the set, and so do its links to sign in and to ask again', async ({ page }) => {
  const user = await createUser('bs4');
  const mailed = await requestReset(page, user);

  await page.goto(mailed);
  await expect(page.locator('#newPassword')).toBeVisible();
  await wearsTheSet(page, link(page, 'Back to sign in'), 'color');
  await link(page, 'Back to sign in').click();
  await expect(page.locator('#email')).toBeVisible();
  await wearsTheSet(page, button(page, 'Continue'));
  await page.reload();
  await wearsTheSet(page, button(page, 'Continue'));

  // The same link with its token lost offers a new one.
  const tokenless = new URL(mailed);
  tokenless.searchParams.delete('p');
  await page.goto(tokenless.toString());
  await wearsTheSet(page, link(page, 'Request a new reset link'), 'color');
  await link(page, 'Request a new reset link').click();
  await wearsTheSet(page, button(page, 'Send reset link'));
  await page.reload();
  await wearsTheSet(page, button(page, 'Send reset link'));

  // And the link used as it was sent: the page that says it worked leads back to the sign-in.
  await page.goto(mailed);
  await page.fill('#newPassword', NEW_PASSWORD);
  await page.fill('#confirmPassword', NEW_PASSWORD);
  await submit(page).click();
  await expect(page.getByText('Password reset successfully')).toBeVisible();
  await wearsTheSet(page, link(page, 'Sign in'), 'color');
  await link(page, 'Sign in').click();
  await expect(page.locator('#email')).toBeVisible();
  await wearsTheSet(page, button(page, 'Continue'));
  await page.reload();
  await wearsTheSet(page, button(page, 'Continue'));
});

test('BS-5: the MFA challenge page of a mapped client wears the set', async ({ page, request }) => {
  const user = await createUser('bs5');
  await enrolTotp(request, user);

  await page.goto(authorize(client.mfa));
  await signIn(page, user);
  await expect(page.locator('#mfa-code')).toBeVisible();
  await wearsTheSet(page, submit(page));
  await page.reload();
  await wearsTheSet(page, submit(page));
});

test('BS-6: the MFA set-up page of a mapped client wears the set', async ({ page }) => {
  const user = await createUser('bs6');
  await page.goto(authorize(client.mfa));
  await signIn(page, user);
  await wearsTheSet(page, button(page, 'Set up authenticator app'));
  await page.reload();
  await wearsTheSet(page, button(page, 'Set up authenticator app'));
});

test('BS-7: the consent page of a mapped client wears the set', async ({ page }) => {
  const user = await createUser('bs7');
  await page.goto(authorize(client.consent));
  await signIn(page, user);
  await wearsTheSet(page, button(page, 'Allow'));
});

test('BS-8: a return from an external sign-in that failed or was refused lands on a page that wears the set', async ({ page }) => {
  // Refused: the server sends a refused sign-in back through /connect/authorize, which carries the code on.
  await page.goto(`${authorize(client.web)}&error=sign_in_account_not_managed&error_description=ignored`);
  await expect(page.getByText('Your organization requires you to sign in with your organization\'s own account.')).toBeVisible();
  await wearsTheSet(page, button(page, 'Continue'));

  // Failed: a provider's error returns to the sign-in page with the request it came from. The page shows a
  // sentence of its own for the code, never the address's description.
  const request = new URL(authorize(client.web));
  await page.goto('/login?' + new URLSearchParams({
    error: 'access_denied',
    error_description: 'ignored',
    returnUrl: request.pathname + request.search,
  }));
  await expect(page.getByText('Sign-in could not be completed. Please try again.')).toBeVisible();
  await wearsTheSet(page, button(page, 'Continue'));
});

test('BS-9: the device page opened from verification_uri_complete, and the sign-in it leads to, wear the set', async ({ page }) => {
  const user = await createUser('bs9');
  const answered = await fetch(`${BASE}/connect/deviceauthorization`, {
    method: 'POST', body: new URLSearchParams({ client_id: client.device, scope: 'openid' }),
  });
  const { verification_uri_complete: link_ } = (await answered.json()) as { verification_uri_complete?: string };
  expect(link_, `deviceauthorization answered ${answered.status}`).toBeTruthy();

  await page.goto(link_!);
  await wearsTheSet(page, button(page, 'Sign In'));
  await button(page, 'Sign In').click();
  await expect(page.locator('#email')).toBeVisible();
  await wearsTheSet(page, button(page, 'Continue'));
  await page.reload();
  await wearsTheSet(page, button(page, 'Continue'));

  await signIn(page, user);
  await expect(page.locator('#user_code')).toBeVisible();
  await wearsTheSet(page, submit(page));
});

test('BS-10: the sign-in-methods notice and a refusal message are shown on a page that wears the set', async ({ page }) => {
  const connection = await makeConnection('bs10');
  const org = await makeOrganizationWithDomain('bs10');

  await page.goto(authorize(client.web));
  await typeEmail(page, org.email);
  // The rule is set after the page has asked about the address, so the server refuses the password.
  await setSignInRule(org.orgId, [connection.id]);
  await typePassword(page, GOOD_PASSWORD);

  await expect(page.getByText(`Your organization requires you to sign in with ${connection.name}.`)).toBeVisible();
  await expect(page.locator('[data-auth="sign-in-methods-notice"]')).toBeVisible();
  await expect(appName(page)).toHaveText(SET.appName);
  // The refusal leaves only the connection's button; the link to register is what the set paints.
  await wearsTheSet(page, link(page, 'Create one'), 'color');
});

test('BS-11: an unmapped client\'s sign-in shows the tenant\'s branding', async ({ page }) => {
  const mark = page.locator('[data-auth="app-name"], img[data-auth="logo"]');
  const name = () => mark.evaluate((e) => e.getAttribute('alt') ?? e.textContent);
  const color = () => button(page, 'Continue').evaluate((e) => getComputedStyle(e).backgroundColor);

  // The sign-in page that names no client is the tenant's own.
  await page.goto('/login');
  await expect(mark).toBeVisible();
  await expect(button(page, 'Continue')).toBeVisible();
  // The button fades into its colour, so the colour is read once it has stopped changing.
  await expect.poll(async () => {
    const before = await color();
    await page.waitForTimeout(400);
    return before === await color();
  }).toBe(true);
  const tenant = { name: await name(), color: await color() };
  expect(tenant.name).not.toBe(SET.appName);
  expect(tenant.color).not.toBe(SET.rgb);

  await page.goto(authorize(client.unmapped));
  await expect(mark).toBeVisible();
  expect(await name()).toBe(tenant.name);
  await expect(button(page, 'Continue')).toHaveCSS('background-color', tenant.color);
});

test('BS-12: the reset link opened in a fresh browser context wears the set', async ({ page, browser }) => {
  const user = await createUser('bs12');
  const mailed = await requestReset(page, user);

  const context = await browser.newContext();
  try {
    const fresh = await context.newPage();
    await fresh.goto(mailed);
    await expect(fresh.locator('#newPassword')).toBeVisible();
    await wearsTheSet(fresh, submit(fresh));
  } finally {
    await context.close();
  }
});

test('BS-13: the confirm-email link opened in a fresh browser context lands on a sign-in page that wears the set', async ({ page, browser }) => {
  const email = `${PREFIX}bs13-${RUN}@authagonal-org-to-library-01.test`;
  await page.goto(authorize(client.web));
  await link(page, 'Create one').click();
  await page.fill('#firstName', 'Bea');
  await page.fill('#lastName', 'Reader');
  await page.fill('#email', email);
  await page.fill('#password', GOOD_PASSWORD);
  await submit(page).click();
  const context = await browser.newContext();
  try {
    const mailed = await mailLink(email, '/api/auth/confirm-email?token=');
    const fresh = await context.newPage();
    // The mailed page asks for a click before it confirms the address.
    await fresh.goto(mailed);
    await fresh.locator('form button').click();
    await expect(fresh.locator('#email')).toBeVisible();
    await wearsTheSet(fresh, button(fresh, 'Continue'));
  } finally {
    await context.close();
    const registered = await admin('GET', `/api/v1/profile/by-email?email=${encodeURIComponent(email)}`);
    if (registered.status === 200) await admin('DELETE', `/api/v1/profile/${registered.json.id}`);
  }
});
