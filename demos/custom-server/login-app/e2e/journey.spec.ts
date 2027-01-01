import { createHash, createHmac, randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { expect, test, type Page } from '@playwright/test';

const serverLog = process.env.DEMO_SERVER_LOG ?? '';

// The sample-app client from appsettings.json, which requires MFA and PKCE.
const client = { id: 'sample-app', redirectUri: 'http://localhost:3000/callback' };

test('register, confirm, reset the password and enrol in MFA through an OIDC sign-in', async ({ page, request }) => {
  expect(serverLog, 'set DEMO_SERVER_LOG to the file holding the server output').not.toBe('');

  // Not under a domain the demo confirms by itself, so the confirmation email is part of the journey.
  const email = `jane.${Date.now()}@acme.test`;
  const password = 'Sup3r-Secret-Pw!';
  const newPassword = 'N3w-Secret-Pw!';

  await page.goto('/register');
  await page.fill('#firstName', 'Jane');
  await page.fill('#lastName', 'Doe');
  await page.fill('#email', email);
  await page.fill('#password', password);
  await page.getByRole('checkbox').check();
  await page.getByRole('button', { name: /^create account$/i }).click();
  await expect(page.getByText('Please check your email to verify your account')).toBeVisible();

  await page.goto(await emailedLink('Verify your email address', email));
  await page.locator('form button[type=submit]').click();
  await expect(page.getByText('Email verified')).toBeVisible();

  await signIn(page, email, password);
  await expect(page.getByText('Signed in as Jane Doe')).toBeVisible();
  await page.getByRole('button', { name: 'Sign out' }).click();

  await page.fill('#email', email);
  await page.getByRole('button', { name: 'Continue', exact: true }).click();
  await page.getByRole('link', { name: 'Forgot password?' }).click();
  // Both pages have an #email box: wait for the reset page's button before typing into it.
  await expect(page.getByRole('button', { name: 'Send reset link' })).toBeVisible();
  await page.fill('#email', email);
  await page.getByRole('button', { name: 'Send reset link' }).click();

  // Exactly the address the server printed.
  await page.goto(await emailedLink('Reset your password', email));
  await page.fill('#newPassword', newPassword);
  await page.fill('#confirmPassword', newPassword);
  await page.locator('form button[type=submit]').click();
  await expect(page.getByText('Password reset successfully')).toBeVisible();

  const verifier = randomBytes(32).toString('base64url');
  const authorize = new URLSearchParams({
    client_id: client.id,
    redirect_uri: client.redirectUri,
    response_type: 'code',
    scope: 'openid profile email offline_access',
    state: 'demo',
    code_challenge: createHash('sha256').update(verifier).digest('base64url'),
    code_challenge_method: 'S256',
  });
  await page.goto(`/connect/authorize?${authorize}`);
  await signIn(page, email, newPassword);

  await page.getByRole('button', { name: 'Set up authenticator app' }).click();
  const key = await page.locator('code').innerText();
  await page.fill('#totp-confirm', totp(key));
  // Nothing listens on the redirect URI; the request for it is what carries the code.
  const callback = page.waitForRequest((request) => request.url().startsWith(client.redirectUri));
  await page.getByRole('button', { name: 'Confirm', exact: true }).click();
  const code = new URL((await callback).url()).searchParams.get('code');
  expect(code).toBeTruthy();

  const tokens = await request.post('/connect/token', {
    form: {
      grant_type: 'authorization_code',
      client_id: client.id,
      redirect_uri: client.redirectUri,
      code: code!,
      code_verifier: verifier,
    },
  });
  expect(tokens.status()).toBe(200);
  const { refresh_token: refreshToken } = await tokens.json();
  expect(refreshToken, 'offline_access was asked for').toBeTruthy();

  const refreshed = await request.post('/connect/token', {
    form: { grant_type: 'refresh_token', client_id: client.id, refresh_token: refreshToken },
  });
  expect(refreshed.status()).toBe(200);
});

async function signIn(page: Page, email: string, password: string) {
  await page.fill('#email', email);
  await page.getByRole('button', { name: 'Continue', exact: true }).click();
  await page.fill('#password', password);
  await page.getByRole('button', { name: 'Sign in', exact: true }).click();
}

/** The link in the newest email the demo printed to this address under this subject. */
async function emailedLink(subject: string, to: string): Promise<string> {
  const emails = /EMAIL: (.+?)\s*║[\s\S]*?To:\s+(\S+)[\s\S]*?Link:\s+(\S+)/g;
  let link: string | undefined;
  await expect
    .poll(
      () => {
        const printed = [...readFileSync(serverLog, 'utf8').matchAll(emails)];
        link = printed.findLast((m) => m[1] === subject && m[2] === to)?.[3];
        return link;
      },
      { message: `no "${subject}" email to ${to} in ${serverLog}` },
    )
    .toBeTruthy();
  return link!;
}

/** The current six-digit code for an authenticator's base32 key. */
function totp(base32Key: string): string {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  const bits = [...base32Key.replace(/[\s=]/g, '').toUpperCase()]
    .map((char) => alphabet.indexOf(char).toString(2).padStart(5, '0'))
    .join('');
  const key = Buffer.from(bits.match(/.{8}/g)!.map((byte) => parseInt(byte, 2)));
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30_000)));
  const mac = createHmac('sha1', key).update(counter).digest();
  const offset = mac[mac.length - 1] & 15;
  return String((mac.readUInt32BE(offset) & 0x7fffffff) % 1_000_000).padStart(6, '0');
}
