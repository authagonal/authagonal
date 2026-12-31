import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import i18n from '../i18n';
import ResetPasswordPage from './ResetPasswordPage';
import { ApiRequestError, resetPassword } from '../api';

// The reset link from a mail names the sign-in it came from, as `returnUrl` or as `continue_client`. The page's
// ways on (back to sign in, sign in after a reset, ask for another link) keep it, so the page they lead to is
// still that sign-in's when it is reloaded or reopened.

vi.mock('../api', () => ({
  resetPassword: vi.fn(),
  getProviders: vi.fn().mockResolvedValue({}),
  ApiRequestError: class ApiRequestError extends Error {
    error: string;
    constructor(apiError: { error: string; message?: string }) {
      super(apiError.message || apiError.error);
      this.error = apiError.error;
    }
  },
}));

const RETURN_URL = '/connect/authorize?client_id=reader&redirect_uri=https%3A%2F%2Freader.example%2Fcb&state=a+b';

const CASES: [string, Record<string, string>][] = [
  ['neither parameter', {}],
  ['a returnUrl', { returnUrl: RETURN_URL }],
  ['a continue_client', { continue_client: 'reader & co' }],
  ['both', { returnUrl: RETURN_URL, continue_client: 'reader & co' }],
];

beforeEach(async () => {
  await i18n.changeLanguage('en');
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: false }));
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function renderReset(params: Record<string, string>) {
  render(
    <MemoryRouter initialEntries={[`/reset-password?${new URLSearchParams(params)}`]}>
      <ResetPasswordPage />
    </MemoryRouter>,
  );
}

/** The link's path, and its parameters decoded: exactly the ones that were carried, and no others. */
function target(name: string) {
  const url = new URL(screen.getByRole('link', { name }).getAttribute('href')!, 'http://localhost');
  return { path: url.pathname, params: Object.fromEntries(url.searchParams) };
}

describe.each(CASES)('ResetPasswordPage with %s', (_case, carried) => {
  it('keeps it on the way back to sign in from the form', () => {
    renderReset({ p: 'token', ...carried });
    expect(target('Back to sign in')).toEqual({ path: '/', params: carried });
  });

  it('keeps it on the way to ask for another link', () => {
    renderReset(carried);
    expect(target('Request a new reset link')).toEqual({ path: '/forgot-password', params: carried });
  });

  it('keeps it on the way to sign in once the password is reset', async () => {
    vi.mocked(resetPassword).mockResolvedValue({ success: true });
    renderReset({ p: 'token', ...carried });
    for (const id of ['newPassword', 'confirmPassword']) {
      fireEvent.change(document.getElementById(id)!, { target: { value: 'Passw0rd!x1' } });
    }
    fireEvent.submit(document.querySelector('form')!);

    await screen.findByText('Password reset successfully');
    expect(target('Sign in')).toEqual({ path: '/', params: carried });
  });
});

describe('ResetPasswordPage when the account keeps changing', () => {
  it('says so in words, and leaves the form to send again', async () => {
    vi.mocked(resetPassword).mockRejectedValue(new ApiRequestError({ error: 'concurrent_update' }, 409));
    renderReset({ p: 'token' });
    for (const id of ['newPassword', 'confirmPassword']) {
      fireEvent.change(document.getElementById(id)!, { target: { value: 'Passw0rd!x1' } });
    }
    fireEvent.submit(document.querySelector('form')!);

    await screen.findByText('An unexpected error occurred. Please try again.');
    expect(screen.queryByText('concurrent_update')).toBeNull();
    expect(document.querySelector('form')).not.toBeNull();
  });
});

describe('ResetPasswordPage when the address changed and a password cannot sign in there', () => {
  it('says to contact the administrator, in the page\'s words', async () => {
    const serverText = 'Server English text that must not be what is shown.';
    vi.mocked(resetPassword).mockRejectedValue(
      new ApiRequestError({ error: 'address_changed_contact_admin', message: serverText }, 403));
    renderReset({ p: 'token' });
    for (const id of ['newPassword', 'confirmPassword']) {
      fireEvent.change(document.getElementById(id)!, { target: { value: 'Passw0rd!x1' } });
    }
    fireEvent.submit(document.querySelector('form')!);

    await screen.findByText(
      'The email address of this account has changed, and this sign-in did not confirm the new one. Contact your administrator.');
    expect(screen.queryByText(serverText)).toBeNull();
  });
});
