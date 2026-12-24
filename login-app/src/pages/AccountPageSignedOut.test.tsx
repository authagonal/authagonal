import { describe, expect, it, vi, afterEach } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import '../i18n';
import AccountPage from './AccountPage';

const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { 'content-type': 'application/json' } });

/** What fetch hands back after following the cookie scheme's 302 to the login page. */
const toLoginPage = () => Object.defineProperties(
  new Response('<!doctype html>', { status: 200, headers: { 'content-type': 'text/html' } }),
  { redirected: { value: true }, url: { value: 'https://id.example/login?ReturnUrl=%2Fapi' } },
);

const session = (sessionId: string, current: boolean) => ({ sessionId, current, lastSeenAt: '2026-01-01T00:00:00Z' });

/** A signed-in page, on which the one call named by `expired` finds the session gone. */
function stubFetch(expired: string) {
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const call = `${init?.method ?? 'GET'} ${String(url)}`;
    if (call === expired) return toLoginPage();
    if (call === 'GET /api/auth/profile') return json({ email: 'a@b.c', locale: 'en' });
    if (call === 'GET /api/auth/sessions') return json({ sessions: [session('here', true), session('there', false)] });
    return new Response('{}', { status: 404 });
  }));
}

const press = async (name: string) => { fireEvent.click(await screen.findByRole('button', { name })); };

afterEach(() => { vi.unstubAllGlobals(); });

describe('AccountPage once the session has gone', () => {
  it.each<[string, string, () => Promise<void>]>([
    ['loading the profile', 'GET /api/auth/profile', async () => {}],
    ['loading the sessions', 'GET /api/auth/sessions', async () => {}],
    ['saving', 'PATCH /api/auth/profile', () => press('Save changes')],
    ['ending a session', 'DELETE /api/auth/sessions/there', () => press('Log out')],
    ['ending the other sessions', 'POST /api/auth/sessions/revoke-others', () => press('Log out other devices')],
    ['deleting the account', 'POST /api/v1/account/erasure', async () => {
      await press('Delete my account');
      await press('Delete my account');
    }],
  ])('asks the user to sign in when %s finds that', async (_, call, act) => {
    stubFetch(call);
    render(<MemoryRouter><AccountPage /></MemoryRouter>);
    await act();
    await screen.findByText('Sign in to manage your account.');
    expect(screen.getByRole('link', { name: 'Sign in' })).toBeTruthy();
  });
});
