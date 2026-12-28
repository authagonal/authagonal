import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import App from './App';
import { BrandingContext, brandingDefaults } from './branding';
import i18n from './i18n';

// The server serves the app at `/login` under whatever path base the host is mounted at, so the router's basename
// is read from the address.

beforeEach(async () => {
  await i18n.changeLanguage('en');
  const answers: Record<string, unknown> = {
    '/api/auth/session': { authenticated: false },
    '/api/auth/providers': { providers: [] },
    '/api/auth/password-policy': { rules: [] },
  };
  vi.stubGlobal('fetch', vi.fn(async (input: string) => {
    const path = new URL(input, window.location.origin).pathname;
    const found = path in answers;
    return { ok: found, status: found ? 200 : 404, json: async () => answers[path] ?? { error: 'not_found' } };
  }));
});

afterEach(() => {
  vi.unstubAllGlobals();
  window.history.replaceState(null, '', '/');
});

function open(address: string) {
  window.history.replaceState(null, '', address);
  render(
    <BrandingContext.Provider value={{ ...brandingDefaults, showRegistration: true }}>
      <App />
    </BrandingContext.Provider>,
  );
}

describe('the app\'s basename', () => {
  it.each<[string, string, string]>([
    ['/login', '/login', '/login/register'],
    ['/login/x', '/login', '/login/register'],
    ['/auth/login', '/auth/login', '/auth/login/register'],
    ['/tenants/acme/login/x', '/tenants/acme/login', '/tenants/acme/login/register'],
    ['/Login', '/Login', '/Login/register'],
  ])('shows sign-in at %s, and keeps its links under it', async (address, signIn, register) => {
    open(address);

    expect(await screen.findByRole('button', { name: 'Continue' })).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Create one' }).getAttribute('href')).toBe(register);
    expect(window.location.pathname).toBe(signIn);
  });

  it('routes a page under a path base', async () => {
    open('/auth/login/register');

    expect(await screen.findByRole('button', { name: 'Create account' })).toBeTruthy();
    expect(window.location.pathname).toBe('/auth/login/register');
  });
});
