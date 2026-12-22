import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router';
import i18n from '../i18n';
import RegisterPage from './RegisterPage';
import ForgotPasswordPage from './ForgotPasswordPage';
import { register, forgotPassword, ApiRequestError } from '../api';

// -------------------------------------------------------------------------------------------------
// Registration and forgot password under an organization's sign-in rule (D-7, D-9, D-13).
//
// Registration: where the rule leaves exactly one connection and no password (or the address is in a
// connection's registration domains), the server answers login's own 409 `sso_required` with that
// connection's sign-in route, and the page goes there. Where it leaves no way a registration could use, it
// answers the 403 `sign_in_method_not_allowed`, and the page says so. Forgot password gets the same 403 for an
// address whose rule leaves password out: no reset mail is sent, and the page must not claim one was.
// -------------------------------------------------------------------------------------------------

vi.mock('../api', () => ({
  register: vi.fn(),
  forgotPassword: vi.fn(),
  getProviders: vi.fn().mockResolvedValue({}),
  getPasswordPolicy: vi.fn().mockResolvedValue({ rules: [] }),
  getApps: vi.fn().mockResolvedValue([]),
  ApiRequestError: class ApiRequestError extends Error {
    error: string;
    redirectUrl?: string;
    allowedMethods?: unknown[];
    constructor(apiError: { error: string; message?: string; redirectUrl?: string; allowedMethods?: unknown[] }) {
      super(apiError.message || apiError.error);
      this.error = apiError.error;
      this.redirectUrl = apiError.redirectUrl;
      this.allowedMethods = apiError.allowedMethods;
    }
  },
}));

const originalLocation = window.location;
let assigned: string[] = [];

beforeEach(async () => {
  await i18n.changeLanguage('en');
  assigned = [];
  // The page navigates by assigning location.href, which jsdom does not perform; record it.
  vi.stubGlobal('location', {
    origin: originalLocation.origin,
    set href(v: string) { assigned.push(v); },
    get href() { return originalLocation.href; },
  });
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function fillAndSubmit(fields: Record<string, string>) {
  for (const [id, value] of Object.entries(fields)) {
    fireEvent.change(document.getElementById(id)!, { target: { value } });
  }
  fireEvent.submit(document.querySelector('form')!);
}

describe('RegisterPage and sign_in_method_not_allowed / sso_required', () => {
  it('goes to the connection\'s sign-in route when registration answers sso_required, with the address as its login hint', async () => {
    vi.mocked(register).mockRejectedValue(new ApiRequestError({
      error: 'sso_required',
      redirectUrl: '/oidc/conn-1/login?loginHint=new%40corp.example',
    }));
    render(<MemoryRouter initialEntries={['/register']}><RegisterPage /></MemoryRouter>);
    fillAndSubmit({ email: 'new@corp.example', password: 'Passw0rd!x1' });

    await waitFor(() => expect(assigned).toHaveLength(1));
    const url = new URL(assigned[0]);
    expect(url.pathname).toBe('/oidc/conn-1/login');
    expect(url.searchParams.get('loginHint')).toBe('new@corp.example');
  });

  it('keeps the returnUrl when it goes to the connection', async () => {
    vi.mocked(register).mockRejectedValue(new ApiRequestError({ error: 'sso_required', redirectUrl: '/saml/c2/login?loginHint=a%40b.example' }));
    render(<MemoryRouter initialEntries={['/register?returnUrl=%2Fconnect%2Fauthorize%3Fx%3D1']}><RegisterPage /></MemoryRouter>);
    fillAndSubmit({ email: 'a@b.example', password: 'Passw0rd!x1' });

    await waitFor(() => expect(assigned).toHaveLength(1));
    const url = new URL(assigned[0]);
    expect(url.pathname).toBe('/saml/c2/login');
    expect(url.searchParams.get('returnUrl')).toBe('/connect/authorize?x=1');
  });

  it('shows the refusal for sign_in_method_not_allowed from its code, naming the allowed methods', async () => {
    vi.mocked(register).mockRejectedValue(new ApiRequestError({
      error: 'sign_in_method_not_allowed',
      message: 'English text from the server',
      allowedMethods: [{ id: 'passkey', type: 'passkey', name: 'Passkey' }],
    }));
    render(<MemoryRouter initialEntries={['/register']}><RegisterPage /></MemoryRouter>);
    fillAndSubmit({ email: 'new@corp.example', password: 'Passw0rd!x1' });

    expect(await screen.findByText('Your organization requires you to sign in with a passkey.')).toBeTruthy();
    expect(assigned).toHaveLength(0);
  });
});

describe('ForgotPasswordPage and sign_in_method_not_allowed', () => {
  it('shows the refusal and never the "email sent" page when the address\'s rule leaves password out', async () => {
    vi.mocked(forgotPassword).mockRejectedValue(new ApiRequestError({
      error: 'sign_in_method_not_allowed',
      allowedMethods: [{ id: 'conn-1', type: 'oidc', name: 'Contoso Entra' }],
    }));
    render(<MemoryRouter initialEntries={['/forgot-password']}><ForgotPasswordPage /></MemoryRouter>);
    fillAndSubmit({ email: 'ann@corp.example' });

    expect(await screen.findByText('Your organization requires you to sign in with Contoso Entra.')).toBeTruthy();
    expect(screen.queryByText('Check your email')).toBeNull();
    expect(document.getElementById('email')).not.toBeNull();
  });

  it('still shows the "email sent" page for an address no rule holds', async () => {
    vi.mocked(forgotPassword).mockResolvedValue({ success: true });
    render(<MemoryRouter initialEntries={['/forgot-password']}><ForgotPasswordPage /></MemoryRouter>);
    fillAndSubmit({ email: 'ann@free.example' });

    expect(await screen.findByText('Check your email')).toBeTruthy();
  });
});

describe('RegisterPage\'s and ForgotPasswordPage\'s ways back to sign in keep the sign-in they came from', () => {
  const RETURN_URL = '/connect/authorize?client_id=reader&state=s';
  const CASES: [string, Record<string, string>][] = [
    ['neither parameter', {}],
    ['a returnUrl', { returnUrl: RETURN_URL }],
    ['a continue_client', { continue_client: 'reader' }],
    ['both', { returnUrl: RETURN_URL, continue_client: 'reader' }],
  ];

  function paramsOf(href: string) {
    return Object.fromEntries(new URL(href, 'http://localhost').searchParams);
  }

  const backLink = (name: string) => screen.getByRole('link', { name }).getAttribute('href')!;

  it.each(CASES)('from the register page, with %s', (_case, carried) => {
    render(<MemoryRouter initialEntries={[`/register?${new URLSearchParams(carried)}`]}><RegisterPage /></MemoryRouter>);
    expect(paramsOf(backLink('Sign in'))).toEqual(carried);
  });

  it.each(CASES)('after registering, with %s', async (_case, carried) => {
    vi.mocked(register).mockResolvedValue({ emailVerified: false } as never);
    function Where() {
      return <div data-testid="where">{useLocation().search}</div>;
    }
    render(
      <MemoryRouter initialEntries={[`/register?${new URLSearchParams(carried)}`]}>
        <Routes>
          <Route path="/register" element={<RegisterPage />} />
          <Route path="/" element={<Where />} />
        </Routes>
      </MemoryRouter>,
    );
    fillAndSubmit({ email: 'new@free.example', password: 'Passw0rd!x1' });

    const search = (await screen.findByTestId('where')).textContent!;
    expect(paramsOf(`/${search}`)).toEqual({ ...carried, login_hint: 'new@free.example', message: 'registration_success' });
  });

  it.each(CASES)('from the forgotten-password page, before and after the mail is sent, with %s', async (_case, carried) => {
    vi.mocked(forgotPassword).mockResolvedValue({ success: true });
    render(<MemoryRouter initialEntries={[`/forgot-password?${new URLSearchParams(carried)}`]}><ForgotPasswordPage /></MemoryRouter>);
    expect(paramsOf(backLink('Back to sign in'))).toEqual(carried);

    fillAndSubmit({ email: 'ann@free.example' });
    await screen.findByText('Check your email');
    expect(paramsOf(backLink('Back to sign in'))).toEqual(carried);
  });
});
