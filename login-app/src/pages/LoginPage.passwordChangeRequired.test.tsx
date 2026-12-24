import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router';
import LoginPage from './LoginPage';
import ResetPasswordPage from './ResetPasswordPage';
import en from '../i18n/en.json';
import { login } from '../api';

// A user whose password must be changed (a migrated user Duende flagged ChangePassword) gets no session
// from a correct password: the server answers 403 `password_change_required` with a single-use reset
// token. The login app takes that answer to the reset page with the token, and the page says why. Any
// other failure stays on the page it happened on.

vi.mock('../api', () => ({
  login: vi.fn(),
  logout: vi.fn(),
  ssoCheck: vi.fn().mockResolvedValue({ ssoRequired: false }),
  getSignInMethods: vi.fn().mockResolvedValue({ restricted: false, methods: [] }),
  getProviders: vi.fn().mockResolvedValue({ providers: [] }),
  getSession: vi.fn().mockResolvedValue({ authenticated: false }),
  getApps: vi.fn().mockResolvedValue([]),
  passkeyLoginBegin: vi.fn(),
  passkeyLoginComplete: vi.fn(),
  resetPassword: vi.fn(),
  // Same constructor shape as the real class: it takes the server's answer body.
  ApiRequestError: class ApiRequestError extends Error {
    error: string;
    resetToken?: string;
    constructor(apiError: { error: string; message?: string; resetToken?: string }) {
      super(apiError.message || apiError.error);
      this.error = apiError.error;
      this.resetToken = apiError.resetToken;
    }
  },
}));

// The real English strings, so the test reads what a person reads rather than a key.
vi.mock('react-i18next', () => ({
  useTranslation: () => ({
    t: (key: string) => (en as Record<string, string>)[key] ?? key,
    i18n: { language: 'en' },
  }),
}));

const TOKEN = 'dGhpcy1pcy1hLTQzLWNoYXJhY3Rlci1iYXNlNjR1cmwtdG9r';

function Where() {
  const loc = useLocation();
  return <div data-testid="where">{loc.pathname}{loc.search}</div>;
}

async function signIn(search = '') {
  render(
    <MemoryRouter initialEntries={[`/${search}`]}>
      <Routes>
        <Route path="/" element={<LoginPage />} />
        <Route path="/reset-password" element={<Where />} />
      </Routes>
    </MemoryRouter>,
  );
  fireEvent.change(document.getElementById('email')!, { target: { value: 'flagged@example.test' } });
  fireEvent.click(screen.getByText(en.continue));
  const password = await waitFor(() => {
    const el = document.getElementById('password');
    expect(el).not.toBeNull();
    return el as HTMLInputElement;
  });
  fireEvent.change(password, { target: { value: 'Passw0rd!x1' } });
  fireEvent.submit(document.querySelector('form[data-auth="login-form"]')!);
}

async function answerWith(error: string, extra: Record<string, unknown> = {}) {
  const { ApiRequestError } = await import('../api');
  vi.mocked(login).mockRejectedValue(new ApiRequestError({ error, ...extra }));
}

beforeEach(() => {
  vi.mocked(login).mockReset();
});

describe('a password_change_required answer', () => {
  it('sends a password_change_required answer to the reset page with its token', async () => {
    await answerWith('password_change_required', { resetToken: TOKEN });
    await signIn();

    const where = await screen.findByTestId('where');
    const url = new URL(where.textContent!, 'http://localhost');
    expect(url.pathname).toBe('/reset-password');
    expect(url.searchParams.get('p')).toBe(TOKEN);
    expect(url.searchParams.get('reason')).toBe('password_change_required');
  });

  it('takes the sign-in the user was making to the reset page', async () => {
    await answerWith('password_change_required', { resetToken: TOKEN });
    const returnUrl = '/connect/authorize?client_id=reader&state=s';
    await signIn(`?${new URLSearchParams({ returnUrl, continue_client: 'reader' })}`);

    const where = await screen.findByTestId('where');
    const url = new URL(where.textContent!, 'http://localhost');
    expect(Object.fromEntries(url.searchParams)).toEqual({
      p: TOKEN, reason: 'password_change_required', returnUrl, continue_client: 'reader',
    });
  });

  it('shows the reason in the reset page', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: false }));
    const at = (search: string) => (
      <MemoryRouter initialEntries={[`/reset-password${search}`]}>
        <ResetPasswordPage />
      </MemoryRouter>
    );

    const { unmount } = render(at(`?p=${TOKEN}&reason=password_change_required`));
    expect(await screen.findByText(en.passwordChangeRequired)).toBeTruthy();
    expect(document.getElementById('newPassword')).not.toBeNull();
    unmount();

    // A reset link from a forgot-password email carries no reason, and shows none.
    render(at(`?p=${TOKEN}`));
    await waitFor(() => expect(fetch).toHaveBeenCalled());
    expect(screen.queryByText(en.passwordChangeRequired)).toBeNull();
  });

  it('an ordinary invalid-credentials answer does not go to the reset page', async () => {
    await answerWith('invalid_credentials');
    await signIn();

    expect(await screen.findByText(en.errorInvalidCredentials)).toBeTruthy();
    expect(screen.queryByTestId('where')).toBeNull();
    expect(document.getElementById('password')).not.toBeNull();
  });
});
