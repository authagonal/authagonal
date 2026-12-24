import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes } from 'react-router';
import MfaSetupPage from './MfaSetupPage';
import * as api from '../api';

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

async function expectSignIn(href = '/login') {
  expect(await screen.findByText('mfaSetupSignInRequired')).toBeTruthy();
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
