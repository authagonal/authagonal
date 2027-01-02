import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router';
import MfaSetupPage from './MfaSetupPage';
import * as api from '../api';
import { resolveRedirect } from '../lib/returnUrl';

// A set-up page left open after the account got its factor is refused every change. Trying again cannot work, so
// it has to send the user to sign in.

vi.mock('../api', () => ({
  mfaStatus: vi.fn(),
  mfaTotpSetup: vi.fn(),
  mfaTotpConfirm: vi.fn(),
  mfaWebAuthnSetup: vi.fn(),
  mfaWebAuthnConfirm: vi.fn(),
  mfaRecoveryGenerate: vi.fn(),
  mfaDeleteCredential: vi.fn(),
  ApiRequestError: class extends Error {
    error: string;
    constructor(apiError: { error: string; message?: string }) {
      super(apiError.message ?? apiError.error);
      this.error = apiError.error;
    }
  },
}));

vi.mock('react-i18next', () => ({
  useTranslation: () => ({ t: (key: string) => key, i18n: { language: 'en' } }),
}));

const refusal = () => new api.ApiRequestError({ error: 'mfa_required', message: 'Sign in again' });
const totp = { id: 't', type: 'totp', name: 'Authenticator app', createdAt: '2026-01-01T00:00:00Z' };

function open(methods: typeof totp[], search = '') {
  vi.mocked(api.mfaStatus).mockResolvedValue({ enabled: methods.length > 0, methods, forced: true } as never);
  render(
    <MemoryRouter basename="/login" initialEntries={[`/login/mfa-setup${search}`]}>
      <Routes>
        <Route path="/mfa-setup" element={<MfaSetupPage />} />
      </Routes>
    </MemoryRouter>,
  );
}

async function expectSignIn(href = '/login', sentence = 'mfaSetupSignInRequired') {
  expect(await screen.findByText(sentence)).toBeTruthy();
  expect(screen.getByRole('link', { name: 'signIn' }).getAttribute('href')).toBe(href);
  expect(screen.queryByText('errorUnexpected')).toBeNull();
}

describe('MFA setup: the account already has a sign-in method', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    Object.defineProperty(window, 'PublicKeyCredential', { value: class {}, configurable: true });
  });

  it('says so and links to sign-in, keeping the destination, when setting up an authenticator', async () => {
    vi.mocked(api.mfaTotpSetup).mockRejectedValue(refusal());
    open([], '?returnUrl=%2Fconnect%2Fauthorize%3Fa%3Db');

    fireEvent.click(await screen.findByText('mfaSetupTotp'));

    await expectSignIn('/login?returnUrl=%2Fconnect%2Fauthorize%3Fa%3Db');
  });

  it.each([
    ['only the client to continue to', '?continue_client=my%20app', '/login?continue_client=my%20app'],
    ['the destination and the client', '?returnUrl=%2Fhome&continue_client=my%20app', '/login?returnUrl=%2Fhome&continue_client=my%20app'],
  ])('keeps %s on the sign-in link', async (_, search, href) => {
    vi.mocked(api.mfaTotpSetup).mockRejectedValue(refusal());
    open([], search);

    fireEvent.click(await screen.findByText('mfaSetupTotp'));

    await expectSignIn(href);
  });

  it('does the same when the page is opened on a token another enrolment has overtaken', async () => {
    vi.mocked(api.mfaStatus).mockRejectedValue(refusal());
    render(
      <MemoryRouter basename="/login" initialEntries={['/login/mfa-setup?returnUrl=%2Fhome']}>
        <Routes>
          <Route path="/mfa-setup" element={<MfaSetupPage />} />
        </Routes>
      </MemoryRouter>,
    );

    await expectSignIn('/login?returnUrl=%2Fhome');
  });

  it.each([
    ['kept over a reload', () => sessionStorage.setItem('mfa-setup-token', 'dead'), undefined],
    ['carried from sign-in', () => {}, { setupToken: 'dead' }],
  ])('says the set-up is no longer valid when the page is opened on a dead set-up token, %s', async (_, keep, state) => {
    sessionStorage.clear();
    keep();
    vi.mocked(api.mfaStatus).mockRejectedValue(new api.ApiRequestError({ error: 'not_authenticated', message: 'x' }));
    render(
      <MemoryRouter basename="/login" initialEntries={[{ pathname: '/login/mfa-setup', search: '?returnUrl=%2Fhome', state }]}>
        <Routes>
          <Route path="/mfa-setup" element={<MfaSetupPage />} />
        </Routes>
      </MemoryRouter>,
    );

    await expectSignIn('/login?returnUrl=%2Fhome', 'mfaSetupNoLongerValid');
    expect(screen.queryByText('mfaSetupSignInRequired')).toBeNull();
    sessionStorage.clear();
  });

  // The token may be in an HttpOnly cookie, which the page cannot see.
  it('says so too when the page holds no set-up token', async () => {
    sessionStorage.clear();
    vi.mocked(api.mfaStatus).mockRejectedValue(new api.ApiRequestError({ error: 'not_authenticated', message: 'x' }));
    render(
      <MemoryRouter basename="/login" initialEntries={['/login/mfa-setup?returnUrl=%2Fhome']}>
        <Routes>
          <Route path="/mfa-setup" element={<MfaSetupPage />} />
        </Routes>
      </MemoryRouter>,
    );

    await expectSignIn('/login?returnUrl=%2Fhome', 'mfaSetupNoLongerValid');
  });

  it('does not tell anybody to sign in for another kind of error', async () => {
    sessionStorage.clear();
    vi.mocked(api.mfaStatus).mockRejectedValue(new api.ApiRequestError({ error: 'unknown_error', message: 'x' }));
    render(
      <MemoryRouter basename="/login" initialEntries={['/login/mfa-setup']}>
        <Routes>
          <Route path="/mfa-setup" element={<MfaSetupPage />} />
        </Routes>
      </MemoryRouter>,
    );

    expect(await screen.findByText('errorUnexpected')).toBeTruthy();
    expect(screen.queryByRole('link', { name: 'signIn' })).toBeNull();
  });

  it('says the set-up is no longer valid when a forced page has its set-up token refused outright', async () => {
    vi.mocked(api.mfaTotpSetup).mockRejectedValue(new api.ApiRequestError({ error: 'not_authenticated', message: 'x' }));
    open([]);

    fireEvent.click(await screen.findByText('mfaSetupTotp'));

    await expectSignIn('/login', 'mfaSetupNoLongerValid');
    expect(screen.queryByText('mfaSetupSignInRequired')).toBeNull();
  });

  it('does the same when confirming the code', async () => {
    vi.mocked(api.mfaTotpSetup).mockResolvedValue({ setupToken: 's', qrCodeDataUri: 'data:,', manualKey: 'K' });
    vi.mocked(api.mfaTotpConfirm).mockRejectedValue(refusal());
    open([]);

    fireEvent.click(await screen.findByText('mfaSetupTotp'));
    fireEvent.change(await screen.findByLabelText('mfaEnterCode'), { target: { value: '123456' } });
    fireEvent.click(screen.getByText('mfaConfirm'));

    await expectSignIn();
  });

  it.each([
    ['adding a passkey', 'mfaSetupPasskey', 'mfaWebAuthnSetup'],
    ['generating recovery codes', 'mfaGenerateRecoveryCodes', 'mfaRecoveryGenerate'],
    ['removing a method', 'mfaRemove', 'mfaDeleteCredential'],
  ] as const)('does the same when %s', async (_, button, call) => {
    vi.mocked(api[call]).mockRejectedValue(refusal());
    open([totp]);

    fireEvent.click(await screen.findByText(button));

    await expectSignIn();
  });

  it('does the same when the passkey is refused at confirmation', async () => {
    vi.mocked(api.mfaWebAuthnSetup).mockResolvedValue({
      setupToken: 's',
      options: { challenge: 'AA', rp: { name: 'r' }, user: { id: 'AA', name: 'n', displayName: 'n' }, pubKeyCredParams: [] },
    } as never);
    vi.mocked(api.mfaWebAuthnConfirm).mockRejectedValue(refusal());
    const buffer = new Uint8Array([1]).buffer;
    Object.defineProperty(navigator, 'credentials', {
      value: { create: vi.fn().mockResolvedValue({ id: 'c', rawId: buffer, type: 'public-key', response: { attestationObject: buffer, clientDataJSON: buffer } }) },
      configurable: true,
    });
    open([totp]);

    fireEvent.click(await screen.findByText('mfaSetupPasskey'));

    await expectSignIn();
  });
});

describe('MFA setup: another authenticator was confirmed first', () => {
  beforeEach(() => vi.resetAllMocks());

  it('says so when confirming the code, as when starting a set-up', async () => {
    vi.mocked(api.mfaTotpSetup).mockResolvedValue({ setupToken: 's', qrCodeDataUri: 'data:,', manualKey: 'K' });
    vi.mocked(api.mfaTotpConfirm).mockRejectedValue(new api.ApiRequestError({ error: 'totp_already_enrolled' }));
    open([]);

    fireEvent.click(await screen.findByText('mfaSetupTotp'));
    fireEvent.change(await screen.findByLabelText('mfaEnterCode'), { target: { value: '123456' } });
    fireEvent.click(screen.getByText('mfaConfirm'));

    expect(await screen.findByText('mfaTotpAlreadyEnrolled')).toBeTruthy();
    expect(screen.queryByText('errorUnexpected')).toBeNull();
  });
});

describe('MFA setup: the account is locked', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    Object.defineProperty(window, 'PublicKeyCredential', { value: class {}, configurable: true });
  });

  const locked = () => new api.ApiRequestError({ error: 'locked_out' });

  async function expectLockedInWords() {
    expect(await screen.findByText('errorLockedOutLater')).toBeTruthy();
    expect(screen.queryByText('errorUnexpected')).toBeNull();
    expect(screen.queryByText('locked_out')).toBeNull();
  }

  it('says so when confirming the code', async () => {
    vi.mocked(api.mfaTotpSetup).mockResolvedValue({ setupToken: 's', qrCodeDataUri: 'data:,', manualKey: 'K' });
    vi.mocked(api.mfaTotpConfirm).mockRejectedValue(locked());
    open([]);

    fireEvent.click(await screen.findByText('mfaSetupTotp'));
    fireEvent.change(await screen.findByLabelText('mfaEnterCode'), { target: { value: '123456' } });
    fireEvent.click(screen.getByText('mfaConfirm'));

    await expectLockedInWords();
  });

  it('says so when the passkey is confirmed', async () => {
    vi.mocked(api.mfaWebAuthnSetup).mockResolvedValue({
      setupToken: 's',
      options: { challenge: 'AA', rp: { name: 'r' }, user: { id: 'AA', name: 'n', displayName: 'n' }, pubKeyCredParams: [] },
    } as never);
    vi.mocked(api.mfaWebAuthnConfirm).mockRejectedValue(locked());
    const buffer = new Uint8Array([1]).buffer;
    Object.defineProperty(navigator, 'credentials', {
      value: { create: vi.fn().mockResolvedValue({ id: 'c', rawId: buffer, type: 'public-key', response: { attestationObject: buffer, clientDataJSON: buffer } }) },
      configurable: true,
    });
    open([totp]);

    fireEvent.click(await screen.findByText('mfaSetupPasskey'));

    await expectLockedInWords();
  });
});

// The factor could not be turned on because the account kept changing, and the server undid it.

describe('MFA setup: the enrolment was undone', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    Object.defineProperty(window, 'PublicKeyCredential', { value: class {}, configurable: true });
  });

  const undone = () => new api.ApiRequestError({ error: 'concurrent_update' });

  it('asks to try again and offers a new authenticator set-up, the old code being dead', async () => {
    vi.mocked(api.mfaTotpSetup).mockResolvedValue({ setupToken: 's', qrCodeDataUri: 'data:,', manualKey: 'K' });
    vi.mocked(api.mfaTotpConfirm).mockRejectedValue(undone());
    open([]);

    fireEvent.click(await screen.findByText('mfaSetupTotp'));
    fireEvent.change(await screen.findByLabelText('mfaEnterCode'), { target: { value: '123456' } });
    fireEvent.click(screen.getByText('mfaConfirm'));

    expect(await screen.findByText('errorUnexpected')).toBeTruthy();
    expect(screen.queryByLabelText('mfaEnterCode')).toBeNull();
    expect(screen.getByText('mfaSetupTotp')).toBeTruthy();
  });

  it('asks to try again in words when the passkey is confirmed', async () => {
    vi.mocked(api.mfaWebAuthnSetup).mockResolvedValue({
      setupToken: 's',
      options: { challenge: 'AA', rp: { name: 'r' }, user: { id: 'AA', name: 'n', displayName: 'n' }, pubKeyCredParams: [] },
    } as never);
    vi.mocked(api.mfaWebAuthnConfirm).mockRejectedValue(undone());
    const buffer = new Uint8Array([1]).buffer;
    Object.defineProperty(navigator, 'credentials', {
      value: { create: vi.fn().mockResolvedValue({ id: 'c', rawId: buffer, type: 'public-key', response: { attestationObject: buffer, clientDataJSON: buffer } }) },
      configurable: true,
    });
    open([totp]);

    fireEvent.click(await screen.findByText('mfaSetupPasskey'));

    expect(await screen.findByText('errorUnexpected')).toBeTruthy();
    expect(screen.queryByText('concurrent_update')).toBeNull();
  });
});

// A signed-in session that has not proved the factor can change sign-in methods once it has, so it comes back here.

function SignInProbe() {
  return <div>{`sign-in ${useLocation().search}`}</div>;
}

describe('MfaSetupPage', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    vi.mocked(api.mfaStatus).mockResolvedValue({ enabled: false, offered: true, forced: false, methods: [] } as never);
  });

  it('sends a session that has not proved the second factor to sign in again', async () => {
    vi.mocked(api.mfaTotpSetup).mockRejectedValue(refusal());
    render(
      <MemoryRouter basename="/login" initialEntries={['/login/mfa-setup']}>
        <Routes>
          <Route path="/" element={<SignInProbe />} />
          <Route path="/mfa-setup" element={<MfaSetupPage />} />
        </Routes>
      </MemoryRouter>,
    );

    fireEvent.click(await screen.findByRole('button', { name: 'mfaSetupTotp' }));

    expect(await screen.findByText('sign-in ?returnUrl=%2Flogin%2Fmfa-setup')).toBeTruthy();
  });

  it('comes back under the path base the app is served at', async () => {
    vi.mocked(api.mfaTotpSetup).mockRejectedValue(refusal());
    render(
      <MemoryRouter basename="/auth/login" initialEntries={['/auth/login/mfa-setup']}>
        <Routes>
          <Route path="/" element={<SignInProbe />} />
          <Route path="/mfa-setup" element={<MfaSetupPage />} />
        </Routes>
      </MemoryRouter>,
    );

    fireEvent.click(await screen.findByRole('button', { name: 'mfaSetupTotp' }));

    expect(await screen.findByText('sign-in ?returnUrl=%2Fauth%2Flogin%2Fmfa-setup')).toBeTruthy();
  });

  it("keeps the page's own returnUrl and backUrl on the way back from signing in", async () => {
    vi.mocked(api.mfaTotpSetup).mockRejectedValue(refusal());
    const query = `?returnUrl=${encodeURIComponent('/connect/authorize?client_id=app&state=a%26b')}&backUrl=%2Fsettings`;
    render(
      <MemoryRouter basename="/login" initialEntries={[`/login/mfa-setup${query}`]}>
        <Routes>
          <Route path="/" element={<SignInProbe />} />
          <Route path="/mfa-setup" element={<MfaSetupPage />} />
        </Routes>
      </MemoryRouter>,
    );

    fireEvent.click(await screen.findByRole('button', { name: 'mfaSetupTotp' }));

    const probe = await screen.findByText(/^sign-in /);
    const returnUrl = new URLSearchParams(probe.textContent!.slice('sign-in '.length)).get('returnUrl')!;
    expect(returnUrl).toBe(`/login/mfa-setup${query}`);
    // What the login page does with it once signed in.
    expect(await resolveRedirect(returnUrl, () => 'refused')).toBe(returnUrl);
  });
});
