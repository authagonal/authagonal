import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import i18n from '../i18n';
import LoginPage from './LoginPage';
import { BrandingContext, brandingDefaults } from '../branding';
import { getSignInMethods, login, logout, ssoCheck, passkeyLoginBegin, passkeyLoginComplete, ApiRequestError } from '../api';
import type { SignInMethodOption } from '../types';

// -------------------------------------------------------------------------------------------------
// The login page and an organization's sign-in rule (D-13).
//
// After the email the page asks GET /api/auth/sign-in-methods?email= (the lookup) and offers only the methods
// the rule allows, under the limited-methods notice. A refusal is shown by its CODE: from the API's 403
// (`sign_in_method_not_allowed`, with `allowedMethods`) and from `?error=` on return from an OIDC or SAML
// callback (`sign_in_method_not_allowed` or `sign_in_account_not_managed`). The real server and a real browser
// are e2e/sign-in-rules.spec.ts; these pin the page's states against the answers the server gives.
// -------------------------------------------------------------------------------------------------

vi.mock('../api', () => ({
  login: vi.fn(),
  logout: vi.fn(),
  ssoCheck: vi.fn(),
  getSignInMethods: vi.fn(),
  getProviders: vi.fn(),
  getSession: vi.fn(),
  getApps: vi.fn(),
  passkeyLoginBegin: vi.fn(),
  passkeyLoginComplete: vi.fn(),
  // Same constructor shape as the real class: it takes the server's body.
  ApiRequestError: class ApiRequestError extends Error {
    error: string;
    retryAfter?: number;
    redirectUrl?: string;
    allowedMethods?: unknown[];
    constructor(apiError: { error: string; message?: string; retryAfter?: number; redirectUrl?: string; allowedMethods?: unknown[] }) {
      super(apiError.message || apiError.error);
      this.error = apiError.error;
      this.retryAfter = apiError.retryAfter;
      this.redirectUrl = apiError.redirectUrl;
      this.allowedMethods = apiError.allowedMethods;
    }
  },
}));

vi.mock('../webauthn', () => ({
  toRequestOptions: (o: unknown) => o,
  serializeAssertion: (c: unknown) => c,
}));

const entra: SignInMethodOption = { id: 'conn-1', type: 'oidc', name: 'Contoso Entra' };
const passkey: SignInMethodOption = { id: 'passkey', type: 'passkey', name: 'Passkey' };
const password: SignInMethodOption = { id: 'password', type: 'password', name: 'Email and password' };

const NOTICE = 'Your organization limits how you can sign in. Only the methods below are available for this email address.';

beforeEach(async () => {
  await i18n.changeLanguage('en');
  vi.mocked(getSignInMethods).mockResolvedValue({ restricted: false, methods: [] });
  vi.mocked(ssoCheck).mockResolvedValue({ ssoRequired: false });
  vi.mocked(getSession).mockResolvedValue({ authenticated: false, userId: '', email: '', name: '' });
  vi.mocked(getApps).mockResolvedValue([]);
  vi.mocked(getProviders).mockResolvedValue({
    providers: [{ connectionId: 'conn-1', name: 'Contoso Entra', loginUrl: '/oidc/conn-1/login', type: 'oidc' }],
  });
});

import { getProviders, getSession, getApps } from '../api';

async function renderAt(search = '') {
  render(
    <MemoryRouter initialEntries={[`/${search}`]}>
      <LoginPage />
    </MemoryRouter>,
  );
  // The provider list settles after mount; wait for the button it draws before the page is used.
  await screen.findByText('Continue with Contoso Entra');
}

/** Types the address and presses Continue, then waits until the page has answered for it. */
async function checkEmail(email: string) {
  fireEvent.change(document.getElementById('email')!, { target: { value: email } });
  fireEvent.click(screen.getByText('Continue'));
  await waitFor(() => expect(getSignInMethods).toHaveBeenCalledWith(email));
  await waitFor(() => expect(screen.queryByText('Continue')).toBeNull());
}

const passwordField = () => document.getElementById('password');
const entraButton = () => screen.queryByText('Continue with Contoso Entra');

describe('LoginPage and the sign-in-methods lookup', () => {
  it('asks the sign-in-methods lookup, beside sso-check, with the typed address after the email', async () => {
    await renderAt();
    await checkEmail('ann@corp.example');
    expect(getSignInMethods).toHaveBeenCalledTimes(1);
    expect(getSignInMethods).toHaveBeenCalledWith('ann@corp.example');
    expect(ssoCheck).toHaveBeenCalledWith('ann@corp.example');
  });

  it('shows today\'s page for an address under no rule: the password form, no notice, the connection one step away', async () => {
    await renderAt();
    await checkEmail('ann@free.example');
    expect(passwordField()).not.toBeNull();
    expect(screen.queryByText(NOTICE)).toBeNull();
    // As before the change, the provider buttons fold into the "or sign in with" switch once the password form is up.
    expect(screen.getByText('Or sign in with Contoso Entra')).toBeTruthy();
  });

  it('shows only the allowed connection, with the limited-methods notice and no password field, for a connection-only rule', async () => {
    vi.mocked(getSignInMethods).mockResolvedValue({ restricted: true, methods: [entra] });
    await renderAt();
    await checkEmail('ann@corp.example');
    expect(screen.getByText(NOTICE)).toBeTruthy();
    expect(entraButton()).not.toBeNull();
    expect(passwordField()).toBeNull();
    expect(screen.queryByText('Or sign in with Contoso Entra')).toBeNull();
  });

  it('shows the password form and the notice, and no connection button, for a password-only rule', async () => {
    vi.mocked(getSignInMethods).mockResolvedValue({ restricted: true, methods: [password] });
    await renderAt();
    await checkEmail('ann@corp.example');
    expect(screen.getByText(NOTICE)).toBeTruthy();
    expect(passwordField()).not.toBeNull();
    expect(entraButton()).toBeNull();
    expect(screen.queryByText('Or sign in with Contoso Entra')).toBeNull();
  });

  it('offers a passkey button only where the rule allows passkeys', async () => {
    vi.mocked(getSignInMethods).mockResolvedValue({ restricted: true, methods: [passkey] });
    await renderAt();
    await checkEmail('ann@corp.example');
    expect(screen.getByText('Sign in with a passkey')).toBeTruthy();
    expect(passwordField()).toBeNull();
    expect(entraButton()).toBeNull();
  });

  it('shows what it shows without rules when the lookup itself fails (the server enforces the rule anyway)', async () => {
    vi.mocked(getSignInMethods).mockRejectedValue(new Error('network'));
    await renderAt();
    await checkEmail('ann@corp.example');
    expect(passwordField()).not.toBeNull();
    expect(screen.queryByText(NOTICE)).toBeNull();
  });

  it('lets an SSO domain\'s connection win over a rule\'s method list', async () => {
    vi.mocked(ssoCheck).mockResolvedValue({ ssoRequired: true, redirectUrl: '/oidc/conn-1/login' });
    vi.mocked(getSignInMethods).mockResolvedValue({ restricted: true, methods: [password] });
    await renderAt();
    await checkEmail('ann@corp.example');
    expect(screen.getByText('Continue with SSO')).toBeTruthy();
    expect(screen.queryByText(NOTICE)).toBeNull();
    expect(passwordField()).toBeNull();
  });

  it('forgets the lookup\'s answer when the address changes', async () => {
    vi.mocked(getSignInMethods).mockResolvedValue({ restricted: true, methods: [entra] });
    await renderAt();
    await checkEmail('ann@corp.example');
    expect(screen.getByText(NOTICE)).toBeTruthy();
    fireEvent.change(document.getElementById('email')!, { target: { value: 'ann@other.example' } });
    expect(screen.queryByText(NOTICE)).toBeNull();
  });
});

describe('LoginPage and a refused sign-in', () => {
  it('shows the refusal of a password submit by its code, naming the allowed methods, and narrows the page to them', async () => {
    await renderAt();
    await checkEmail('ann@corp.example');
    // The rule is set between the email and the submit: the server refuses the password with the 403.
    vi.mocked(login).mockRejectedValue(new ApiRequestError({
      error: 'sign_in_method_not_allowed',
      message: 'Server English text that must not be what is shown.',
      allowedMethods: [entra],
    }));
    fireEvent.change(passwordField()!, { target: { value: 'wrong-password' } });
    fireEvent.submit(document.querySelector('form')!);

    expect(await screen.findByText('Your organization requires you to sign in with Contoso Entra.')).toBeTruthy();
    expect(screen.queryByText(/Server English text/)).toBeNull();
    // The password form cannot succeed now: the page offers what the refusal lists.
    expect(passwordField()).toBeNull();
    expect(entraButton()).not.toBeNull();
    expect(screen.getByText(NOTICE)).toBeTruthy();
  });

  it('shows sign_in_method_not_allowed on return from a callback, in the page\'s language', async () => {
    await renderAt('?error=sign_in_method_not_allowed');
    expect(screen.getByText('Your organization requires you to sign in with a method your organization allows.')).toBeTruthy();

    await i18n.changeLanguage('de');
    // The sentence is computed from the code at render, so a page opened in German reads German.
    render(<MemoryRouter initialEntries={['/?error=sign_in_method_not_allowed']}><LoginPage /></MemoryRouter>);
    expect(await screen.findByText('Ihre Organisation verlangt die Anmeldung mit einer Methode, die Ihre Organisation zulässt.')).toBeTruthy();
  });

  it('keeps a refusal that came on the URL when the same URL carries login_hint (the lookup must not clear it)', async () => {
    const sentence = 'Your organization requires you to sign in with a method your organization allows.';
    render(
      <MemoryRouter initialEntries={['/?returnUrl=%2Fconnect%2Fauthorize%3Fx%3D1&login_hint=a%40b.test&error=sign_in_method_not_allowed']}>
        <LoginPage />
      </MemoryRouter>,
    );
    await waitFor(() => expect(getSignInMethods).toHaveBeenCalledWith('a@b.test'));
    // The lookup has answered; the reason is still there.
    await waitFor(() => expect(screen.queryByText('Continue')).toBeNull());
    expect(screen.getByText(sentence)).toBeTruthy();

    // The person's own edit of the address is what clears it.
    fireEvent.change(document.getElementById('email')!, { target: { value: 'c@d.test' } });
    expect(screen.queryByText(sentence)).toBeNull();
  });

  it('shows sign_in_account_not_managed on return from a callback', async () => {
    await renderAt('?error=sign_in_account_not_managed');
    expect(screen.getByText('Your organization requires you to sign in with your organization\'s own account.')).toBeTruthy();
  });

  it('never shows the query string\'s error_description, which anyone can write into a link', async () => {
    await renderAt('?error=sign_in_method_not_allowed&error_description=' + encodeURIComponent('Call 1-800-555-0100 to confirm your password'));
    expect(screen.getByText('Your organization requires you to sign in with a method your organization allows.')).toBeTruthy();
    expect(document.body.textContent).not.toContain('1-800-555-0100');
  });

  it('keeps the generic sentence for any other callback error', async () => {
    await renderAt('?error=oidc_error');
    expect(screen.getByText('Sign-in could not be completed. Please try again.')).toBeTruthy();
  });
});

describe('LoginPage and Enter on a page with no password field', () => {
  it('makes no login call and shows no error under a connection-only rule', async () => {
    vi.mocked(getSignInMethods).mockResolvedValue({ restricted: true, methods: [entra] });
    await renderAt();
    await checkEmail('ann@corp.example');
    vi.mocked(login).mockClear();
    vi.mocked(login).mockRejectedValue(new ApiRequestError({ error: 'password_required' }));

    fireEvent.submit(document.querySelector('form')!);

    await new Promise((r) => setTimeout(r, 20));
    expect(login).not.toHaveBeenCalled();
    expect(screen.queryByText('Password is required')).toBeNull();
  });
});

describe('LoginPage lookups that resolve out of order', () => {
  it('drops an earlier address\'s answer that arrives after a later address\'s', async () => {
    let answerA!: (v: { restricted: boolean; methods: SignInMethodOption[] }) => void;
    vi.mocked(getSignInMethods).mockImplementation((email: string) =>
      email === 'a@corp.example'
        ? new Promise((resolve) => { answerA = resolve; })
        : Promise.resolve({ restricted: false, methods: [] }));
    await renderAt();

    // A is looked up and left slow; the field is changed to B, whose lookup answers at once.
    fireEvent.change(document.getElementById('email')!, { target: { value: 'a@corp.example' } });
    fireEvent.click(screen.getByText('Continue'));
    await waitFor(() => expect(getSignInMethods).toHaveBeenCalledWith('a@corp.example'));
    fireEvent.change(document.getElementById('email')!, { target: { value: 'b@free.example' } });
    fireEvent.click(screen.getByText('Continue'));
    await waitFor(() => expect(passwordField()).not.toBeNull());

    // A's answer lands last. It is for an address the page no longer shows.
    answerA({ restricted: true, methods: [entra] });
    await new Promise((r) => setTimeout(r, 20));
    expect(screen.queryByText(NOTICE)).toBeNull();
    expect(passwordField()).not.toBeNull();
  });
});

describe('LoginPage and an address edited before its lookup was sent', () => {
  // The mocks keep their calls from one test to the next, and these count them.
  beforeEach(() => {
    vi.mocked(getSignInMethods).mockClear();
    vi.mocked(ssoCheck).mockClear();
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  const type = (value: string) => fireEvent.change(document.getElementById('email')!, { target: { value } });
  const leave = () => fireEvent.blur(document.getElementById('email')!);

  it('does not look up the address the field was left on once it has been edited', async () => {
    vi.mocked(getSignInMethods).mockResolvedValue({ restricted: true, methods: [entra] });
    await renderAt();
    vi.useFakeTimers();

    type('ann@corp.example');
    leave();
    type('ann@free.example');
    await act(() => vi.advanceTimersByTimeAsync(1000));

    expect(getSignInMethods).not.toHaveBeenCalled();
    expect(ssoCheck).not.toHaveBeenCalled();
    expect(screen.queryByText(NOTICE)).toBeNull();
  });

  it('does not send a lookup still waiting when the page goes away', async () => {
    const page = render(<MemoryRouter><LoginPage /></MemoryRouter>);
    await screen.findByText('Continue with Contoso Entra');
    vi.useFakeTimers();

    type('ann@corp.example');
    leave();
    page.unmount();
    await act(() => vi.advanceTimersByTimeAsync(1000));

    expect(getSignInMethods).not.toHaveBeenCalled();
    expect(ssoCheck).not.toHaveBeenCalled();
  });
});

describe('LoginPage and a passkey refused in the autofill flow', () => {
  afterEach(() => {
    delete (window as unknown as { PublicKeyCredential?: unknown }).PublicKeyCredential;
  });

  it('shows the refusal, naming the allowed methods, when the rule leaves passkeys out', async () => {
    (window as unknown as { PublicKeyCredential: unknown }).PublicKeyCredential = {
      isConditionalMediationAvailable: () => Promise.resolve(true),
    };
    Object.defineProperty(navigator, 'credentials', {
      configurable: true,
      value: { get: vi.fn().mockResolvedValue({ id: 'cred' }) },
    });
    vi.mocked(passkeyLoginBegin).mockResolvedValue({ challengeId: 'c1', options: {} } as never);
    vi.mocked(passkeyLoginComplete).mockRejectedValue(new ApiRequestError({
      error: 'sign_in_method_not_allowed',
      allowedMethods: [entra],
    }));
    await renderAt();

    expect(await screen.findByText('Your organization requires you to sign in with Contoso Entra.')).toBeTruthy();
  });
});

describe('LoginPage and another account\'s passkey refused at an unrestricted address', () => {
  afterEach(() => {
    delete (window as unknown as { PublicKeyCredential?: unknown }).PublicKeyCredential;
  });

  it('shows the refusal and keeps the password field, with no limited-methods notice', async () => {
    (window as unknown as { PublicKeyCredential: unknown }).PublicKeyCredential = {
      isConditionalMediationAvailable: () => Promise.resolve(true),
    };
    let pick!: (c: unknown) => void;
    Object.defineProperty(navigator, 'credentials', {
      configurable: true,
      value: { get: vi.fn().mockImplementation(() => new Promise((resolve) => { pick = resolve; })) },
    });
    vi.mocked(passkeyLoginBegin).mockResolvedValue({ challengeId: 'c1', options: {} } as never);
    vi.mocked(passkeyLoginComplete).mockRejectedValue(new ApiRequestError({
      error: 'sign_in_method_not_allowed',
      allowedMethods: [entra],
    }));
    await renderAt();
    await checkEmail('bob@free.example');
    await waitFor(() => expect(pick).toBeDefined());

    pick({ id: 'alice' });

    expect(await screen.findByText('Your organization requires you to sign in with Contoso Entra.')).toBeTruthy();
    expect(passwordField()).not.toBeNull();
    expect(screen.queryByText(NOTICE)).toBeNull();
  });
});

describe('LoginPage and the passkey autofill across lookups and the passkey button', () => {
  afterEach(() => {
    delete (window as unknown as { PublicKeyCredential?: unknown }).PublicKeyCredential;
  });

  // A conditional request stays open until aborted (as a browser's does); the button's own request
  // is answered by `buttonAnswer`.
  function setupBrowser(buttonAnswer: () => Promise<unknown>) {
    (window as unknown as { PublicKeyCredential: unknown }).PublicKeyCredential = {
      isConditionalMediationAvailable: () => Promise.resolve(true),
    };
    const get = vi.fn((opts: { mediation?: string; signal?: AbortSignal }) => {
      if (opts.mediation !== 'conditional') return buttonAnswer();
      return new Promise((_, reject) => {
        opts.signal?.addEventListener('abort', () => reject(new DOMException('aborted', 'AbortError')));
      });
    });
    Object.defineProperty(navigator, 'credentials', { configurable: true, value: { get } });
    vi.mocked(passkeyLoginBegin).mockResolvedValue({ challengeId: 'c1', options: {} } as never);
    return () => get.mock.calls.filter(([o]) => (o as { mediation?: string }).mediation === 'conditional').length;
  }

  it('starts the autofill again once a later address leaves passkeys allowed', async () => {
    const autofillRequests = setupBrowser(() => Promise.reject(new Error('unused')));
    vi.mocked(getSignInMethods).mockImplementation(async (email: string) =>
      email.endsWith('@corp.example') ? { restricted: true, methods: [password] } : { restricted: false, methods: [] });
    await renderAt();
    await waitFor(() => expect(autofillRequests()).toBe(1));

    await checkEmail('ann@corp.example'); // a rule that leaves passkeys out ends the autofill
    expect(autofillRequests()).toBe(1);

    fireEvent.change(document.getElementById('email')!, { target: { value: 'bob@free.example' } });
    fireEvent.click(screen.getByText('Continue'));
    await waitFor(() => expect(getSignInMethods).toHaveBeenCalledWith('bob@free.example'));
    await waitFor(() => expect(autofillRequests()).toBe(2));
  });

  it('starts the autofill again when the passkey button\'s request is cancelled', async () => {
    const autofillRequests = setupBrowser(() => Promise.reject(new DOMException('cancelled', 'NotAllowedError')));
    vi.mocked(getSignInMethods).mockResolvedValue({ restricted: true, methods: [passkey, password] });
    await renderAt();
    await waitFor(() => expect(autofillRequests()).toBe(1));
    await checkEmail('ann@corp.example');
    expect(autofillRequests()).toBe(1);

    fireEvent.click(screen.getByText('Sign in with a passkey'));
    await waitFor(() => expect(autofillRequests()).toBe(2));
  });
});

describe('LoginPage\'s links keep the sign-in the page belongs to', () => {
  const RETURN_URL = '/connect/authorize?client_id=reader&state=s';

  /** The path and decoded parameters of the link a person would follow. */
  function target(name: string) {
    const url = new URL(screen.getByRole('link', { name }).getAttribute('href')!, 'http://localhost');
    return { path: url.pathname, params: Object.fromEntries(url.searchParams) };
  }

  async function renderLinks(params: Record<string, string>) {
    render(
      <BrandingContext.Provider value={{ ...brandingDefaults, showRegistration: true, showForgotPassword: true }}>
        <MemoryRouter initialEntries={[`/?${new URLSearchParams(params)}`]}>
          <LoginPage />
        </MemoryRouter>
      </BrandingContext.Provider>,
    );
    await screen.findByText('Continue with Contoso Entra');
    await checkEmail('ann@free.example');
  }

  it.each<[string, Record<string, string>]>([
    ['neither parameter', {}],
    ['a returnUrl', { returnUrl: RETURN_URL }],
    ['a continue_client', { continue_client: 'reader' }],
    ['both', { returnUrl: RETURN_URL, continue_client: 'reader' }],
  ])('on the way to register and to a forgotten password, with %s', async (_case, carried) => {
    await renderLinks(carried);
    expect(target('Create one')).toEqual({ path: '/register', params: carried });
    expect(target('Forgot password?')).toEqual({ path: '/forgot-password', params: carried });
  });

  it('gives the forgotten-password page no returnUrl it would not use itself, and still the client', async () => {
    await renderLinks({ returnUrl: 'https://elsewhere.example/cb', continue_client: 'reader' });
    expect(target('Forgot password?')).toEqual({ path: '/forgot-password', params: { continue_client: 'reader' } });
  });
});

describe('LoginPage\'s Sign out button', () => {
  const FAILED = 'An unexpected error occurred. Please try again.';

  beforeEach(async () => {
    vi.mocked(getSession).mockResolvedValue({ authenticated: true, userId: 'u1', email: 'ann@corp.example', name: 'Ann' });
    render(<MemoryRouter><LoginPage /></MemoryRouter>);
    await screen.findByText('Signed in as Ann');
  });

  const signOut = () => fireEvent.click(screen.getByText('Sign out'));

  it('stays signed in and says so when the sign-out fails', async () => {
    vi.mocked(logout).mockRejectedValue(new ApiRequestError({ error: 'temporarily_unavailable' }));

    signOut();

    expect(await screen.findByText(FAILED)).toBeTruthy();
    expect(screen.getByText('Signed in as Ann')).toBeTruthy();
  });

  it('clears the error on a new try, and signs out when that try succeeds', async () => {
    vi.mocked(logout).mockRejectedValueOnce(new Error('network'));
    signOut();
    await screen.findByText(FAILED);

    let succeed!: (v: { success: true }) => void;
    vi.mocked(logout).mockImplementationOnce(() => new Promise((resolve) => { succeed = resolve; }));
    signOut();
    // Gone while the new try is still out.
    expect(screen.queryByText(FAILED)).toBeNull();

    succeed({ success: true });
    await waitFor(() => expect(screen.queryByText('Signed in as Ann')).toBeNull());
    expect(screen.queryByText(FAILED)).toBeNull();
  });
});
