import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import App from './App';
import { BrandingContext, loadBranding, type AuthagonalBoot } from './branding';
import i18n from './i18n';

// -------------------------------------------------------------------------------------------------
// A client's branding set reaches the login app as the branding of its boot payload: the server lays the set
// over the tenant's before it serves the page. These start the app as main.tsx does, on a payload carrying a
// set's name, colour and switches, and read each page the set has to be seen on. Every request the pages make
// is answered here; the branding is never one of them.
// -------------------------------------------------------------------------------------------------

const AUTHORIZE = '/connect/authorize?client_id=reader&state=s';
const RETURN = `returnUrl=${encodeURIComponent(AUTHORIZE)}`;

const SET: AuthagonalBoot = {
  branding: {
    appName: 'Reader',
    primaryColor: '#aa1166',
    showRegistration: true,
    showForgotPassword: true,
    supportEmail: null,
    logoUrl: null,
    customCssUrl: null,
  },
  providers: { providers: [] },
  organization: null,
};

/** What the server answers each of the pages' requests with; a test adds to it or replaces an answer. */
let answers: Record<string, unknown>;

beforeEach(async () => {
  await i18n.changeLanguage('en');
  answers = {
    '/api/auth/session': { authenticated: false },
    '/api/auth/password-policy': { rules: [] },
    '/api/auth/sso-check': { ssoRequired: false },
    '/api/auth/sign-in-methods': { restricted: false, methods: [] },
  };
  vi.stubGlobal('fetch', vi.fn(async (input: string) => {
    const path = new URL(input, window.location.origin).pathname;
    const found = path in answers;
    return { ok: found, status: found ? 200 : 404, json: async () => answers[path] ?? { error: 'not_found' } };
  }));
});

afterEach(() => {
  vi.unstubAllGlobals();
  document.head.innerHTML = '';
  window.history.replaceState(null, '', '/');
});

async function open(address: string, boot: AuthagonalBoot = SET) {
  const script = document.createElement('script');
  script.type = 'application/json';
  script.id = 'authagonal-boot';
  script.textContent = JSON.stringify(boot);
  document.head.appendChild(script);
  window.history.replaceState(null, '', address);
  const branding = await loadBranding();
  render(
    <BrandingContext.Provider value={branding}>
      <App />
    </BrandingContext.Provider>,
  );
}

/** The set is what the page shows: its name in the header, its colour as the primary colour, on every theme. */
function expectTheSet() {
  expect(document.querySelector('[data-auth="app-name"]')?.textContent).toBe('Reader');
  expect(document.getElementById('branding-theme-vars')?.textContent).toContain(':root{--brand-primary:#aa1166}');
  expect(fetch).not.toHaveBeenCalledWith('/branding.json');
}

const button = (name: string) => screen.findByRole('button', { name });

describe('a boot payload carrying a set\'s branding', () => {
  it('brands sign-in, and its showRegistration draws the way to register', async () => {
    await open(`/login?${RETURN}`);
    expect(await screen.findByRole('link', { name: 'Create one' })).toBeTruthy();
    expectTheSet();
  });

  it('with showRegistration off draws no way to register', async () => {
    await open(`/login?${RETURN}`, { ...SET, branding: { ...SET.branding, showRegistration: false } });
    expect(await button('Continue')).toBeTruthy();
    expect(screen.queryByRole('link', { name: 'Create one' })).toBeNull();
    expectTheSet();
  });

  it.each<[string, string, string]>([
    ['register', `/login/register?${RETURN}`, 'Create account'],
    ['forgotten password', `/login/forgot-password?${RETURN}`, 'Send reset link'],
    ['password reset', `/login/reset-password?p=token&${RETURN}`, 'Reset password'],
    ['MFA challenge', `/login/mfa-challenge?challengeId=c&methods=totp&${RETURN}`, 'Verify'],
    ['device', '/login/device?user_code=ABCD-EFGH&client_id=reader', 'Sign In'],
  ])('brands the %s page', async (_page, address, action) => {
    await open(address);
    expect(await button(action)).toBeTruthy();
    expectTheSet();
  });

  it('brands the MFA set-up page', async () => {
    answers['/api/auth/mfa/status'] = { enabled: false, methods: [], offered: true, forced: true };
    await open(`/login/mfa-setup?${RETURN}`);
    expect(await button('Set up authenticator app')).toBeTruthy();
    expectTheSet();
  });

  it('brands the consent page', async () => {
    answers['/consent/info'] = { clientId: 'reader', clientName: 'Reader client', scopes: ['openid'] };
    await open(`/login/consent?client_id=reader&${RETURN}`);
    expect(await button('Allow')).toBeTruthy();
    expectTheSet();
  });

  it('brands the page showing the sign-in-methods notice', async () => {
    answers['/api/auth/sign-in-methods'] = { restricted: true, methods: [{ id: 'password', type: 'password', name: 'Password' }] };
    await open(`/login?${RETURN}`);
    fireEvent.change(document.getElementById('email')!, { target: { value: 'ann@corp.example' } });
    fireEvent.click(screen.getByRole('button', { name: 'Continue' }));
    await waitFor(() => expect(document.querySelector('[data-auth="sign-in-methods-notice"]')).not.toBeNull());
    expectTheSet();
  });

  it.each<[string, string]>([
    ['sign_in_method_not_allowed', 'Your organization requires you to sign in with a method your organization allows.'],
    ['sign_in_account_not_managed', 'Your organization requires you to sign in with your organization\'s own account.'],
  ])('brands the page showing the %s refusal', async (error, message) => {
    await open(`/login?error=${error}&${RETURN}`);
    expect(await screen.findByText(message)).toBeTruthy();
    expectTheSet();
  });
});
