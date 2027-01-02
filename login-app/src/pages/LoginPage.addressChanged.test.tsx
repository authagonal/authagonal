import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import i18n from '../i18n';
import LoginPage from './LoginPage';
import { getSignInMethods, getProviders, getSession, getApps, ssoCheck, login, passkeyLoginBegin, passkeyLoginComplete, ApiRequestError } from '../api';

// A directory changed the account's email address and the new one is not proven yet. The server answers 403
// `address_changed` to a password and to a passkey, and `?error=address_changed` after a company sign-in. The page
// says so in its own language and links to the forgotten-password page from the alert itself.
// Where a password cannot sign in at the new address, the code is `address_changed_contact_admin`: the sentence
// says to contact the administrator, and there is no reset link.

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
  ApiRequestError: class ApiRequestError extends Error {
    error: string;
    constructor(apiError: { error: string; message?: string }) {
      super(apiError.message || apiError.error);
      this.error = apiError.error;
    }
  },
}));

vi.mock('../webauthn', () => ({
  toRequestOptions: (o: unknown) => o,
  serializeAssertion: (c: unknown) => c,
}));

const TEXT = 'The email address of this account has changed. To sign in, reset your password: the link is sent to the new address.';
const EXTERNAL = 'The email address of this account has changed, and this sign-in did not confirm the new one. Contact your administrator, or reset your password with a link sent to the new address. Resetting the password ends this company sign-in.';
const CONTACT_ADMIN =
  'The email address of this account has changed, and this sign-in did not confirm the new one. Contact your administrator.';
const SERVER_TEXT = 'Server English text that must not be what is shown.';

beforeEach(async () => {
  await i18n.changeLanguage('en');
  vi.mocked(getSignInMethods).mockResolvedValue({ restricted: false, methods: [] });
  vi.mocked(ssoCheck).mockResolvedValue({ ssoRequired: false });
  vi.mocked(getSession).mockResolvedValue({ authenticated: false, userId: '', email: '', name: '' });
  vi.mocked(getApps).mockResolvedValue([]);
  vi.mocked(getProviders).mockResolvedValue({ providers: [] });
  vi.mocked(passkeyLoginBegin).mockResolvedValue({ challengeId: 'c1', options: {} } as never);
  vi.mocked(passkeyLoginComplete).mockRejectedValue(new ApiRequestError({ error: 'address_changed', message: SERVER_TEXT }));
});

afterEach(() => {
  delete (window as unknown as { PublicKeyCredential?: unknown }).PublicKeyCredential;
});

function renderAt(search = '') {
  render(
    <MemoryRouter initialEntries={[`/${search}`]}>
      <LoginPage />
    </MemoryRouter>,
  );
}

async function checkEmail(email: string) {
  fireEvent.change(document.getElementById('email')!, { target: { value: email } });
  fireEvent.click(screen.getByText('Continue'));
  await waitFor(() => expect(screen.queryByText('Continue')).toBeNull());
}

/** The alert holding `text`, and the address of the reset link inside it. */
async function resetLinkIn(text: string) {
  const alert = (await screen.findByText(text, { exact: false })).closest('.border') as HTMLElement;
  expect(alert.textContent).toContain(text);
  const link = alert.querySelector('a')!;
  expect(link).not.toBeNull();
  return link.getAttribute('href');
}

describe('LoginPage and address_changed', () => {
  it('shows it after a password, with a reset link, and drops both when the address is edited', async () => {
    vi.mocked(login).mockRejectedValue(new ApiRequestError({ error: 'address_changed', message: SERVER_TEXT }));
    renderAt('?continue_client=reader');
    await checkEmail('grace@corp.example');
    fireEvent.change(document.getElementById('password')!, { target: { value: 'pw' } });
    fireEvent.submit(document.querySelector('form')!);

    expect(await resetLinkIn(TEXT)).toBe('/forgot-password?continue_client=reader');
    expect(screen.queryByText(SERVER_TEXT)).toBeNull();

    fireEvent.change(document.getElementById('email')!, { target: { value: 'ann@corp.example' } });
    expect(screen.queryByText(TEXT, { exact: false })).toBeNull();
    expect(screen.queryByRole('link', { name: 'Reset password' })).toBeNull();
  });

  it('shows it after the passkey button', async () => {
    vi.mocked(getSignInMethods).mockResolvedValue({ restricted: true, methods: [{ id: 'passkey', type: 'passkey', name: 'Passkey' }] });
    Object.defineProperty(navigator, 'credentials', { configurable: true, value: { get: vi.fn().mockResolvedValue({ id: 'cred' }) } });
    renderAt();
    await checkEmail('grace@corp.example');
    fireEvent.click(screen.getByText('Sign in with a passkey'));

    expect(await resetLinkIn(TEXT)).toBe('/forgot-password');
    expect(screen.queryByText('Passkey sign-in could not be completed. Please try again.')).toBeNull();
  });

  it('shows it after a passkey picked from the email field\'s autofill', async () => {
    (window as unknown as { PublicKeyCredential: unknown }).PublicKeyCredential = {
      isConditionalMediationAvailable: () => Promise.resolve(true),
    };
    Object.defineProperty(navigator, 'credentials', { configurable: true, value: { get: vi.fn().mockResolvedValue({ id: 'cred' }) } });
    renderAt();

    expect(await resetLinkIn(TEXT)).toBe('/forgot-password');
    expect(screen.queryByText(SERVER_TEXT)).toBeNull();
  });

  it('shows the company sign-in\'s own sentence for ?error=address_changed, and never error_description', async () => {
    renderAt('?error=address_changed&error_description=' + encodeURIComponent(SERVER_TEXT));

    expect(await resetLinkIn(EXTERNAL)).toBe('/forgot-password');
    expect(screen.queryByText(SERVER_TEXT, { exact: false })).toBeNull();
  });

  it('puts no reset link in any other error', async () => {
    renderAt('?error=oidc_error');

    expect(await screen.findByText('Sign-in could not be completed. Please try again.')).toBeTruthy();
    expect(screen.queryByRole('link', { name: 'Reset password' })).toBeNull();
  });
});

describe('LoginPage and address_changed_contact_admin', () => {
  const refusal = () => new ApiRequestError({ error: 'address_changed_contact_admin', message: SERVER_TEXT });

  /** The alert says to contact the administrator, and neither it nor the page offers a reset. */
  async function expectContactAdmin() {
    const alert = (await screen.findByText(CONTACT_ADMIN)).closest('.border') as HTMLElement;
    expect(alert.querySelector('a')).toBeNull();
    expect(screen.queryByRole('link', { name: 'Reset password' })).toBeNull();
    expect(screen.queryByText(SERVER_TEXT, { exact: false })).toBeNull();
  }

  it('shows it after a password', async () => {
    vi.mocked(login).mockRejectedValue(refusal());
    renderAt();
    await checkEmail('grace@corp.example');
    fireEvent.change(document.getElementById('password')!, { target: { value: 'pw' } });
    fireEvent.submit(document.querySelector('form')!);

    await expectContactAdmin();
  });

  it('shows it after the passkey button', async () => {
    vi.mocked(passkeyLoginComplete).mockRejectedValue(refusal());
    vi.mocked(getSignInMethods).mockResolvedValue({ restricted: true, methods: [{ id: 'passkey', type: 'passkey', name: 'Passkey' }] });
    Object.defineProperty(navigator, 'credentials', { configurable: true, value: { get: vi.fn().mockResolvedValue({ id: 'cred' }) } });
    renderAt();
    await checkEmail('grace@corp.example');
    fireEvent.click(screen.getByText('Sign in with a passkey'));

    await expectContactAdmin();
  });

  it('shows it after a passkey picked from the email field\'s autofill', async () => {
    vi.mocked(passkeyLoginComplete).mockRejectedValue(refusal());
    (window as unknown as { PublicKeyCredential: unknown }).PublicKeyCredential = {
      isConditionalMediationAvailable: () => Promise.resolve(true),
    };
    Object.defineProperty(navigator, 'credentials', { configurable: true, value: { get: vi.fn().mockResolvedValue({ id: 'cred' }) } });
    renderAt();

    await expectContactAdmin();
  });

  it('shows it for ?error=, and never error_description', async () => {
    renderAt('?error=address_changed_contact_admin&error_description=' + encodeURIComponent(SERVER_TEXT));

    await expectContactAdmin();
  });
});
