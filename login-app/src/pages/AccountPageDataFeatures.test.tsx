import { describe, expect, it, vi, beforeEach, afterEach } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import '../i18n';
import AccountPage from './AccountPage';

const UNAVAILABLE = /not available here; please contact your administrator/;

function stubFetch(answers: { profile?: Record<string, boolean>; export?: () => Response; erasure?: () => Response } = {}) {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    const u = String(url);
    if (u.includes('/api/auth/profile'))
      return new Response(JSON.stringify({ email: 'a@b.c', firstName: 'A', lastName: 'B', locale: 'en', ...answers.profile }),
        { status: 200, headers: { 'content-type': 'application/json' } });
    if (u.includes('/api/v1/account/export') && answers.export) return answers.export();
    if (u.includes('/api/v1/account/erasure') && answers.erasure) return answers.erasure();
    return new Response('{}', { status: 404 });
  }));
}

const respond = (status: number, body: string, contentType: string) => () =>
  new Response(body, { status, headers: { 'content-type': contentType } });

/** What fetch hands back after following the cookie scheme's 302 to the login page. */
const toLoginPage = () => Object.defineProperties(
  new Response('<!doctype html>', { status: 200, headers: { 'content-type': 'text/html' } }),
  { redirected: { value: true }, url: { value: 'https://id.example/login?ReturnUrl=%2Fapi%2Fv1%2Faccount%2Fexport' } },
);

async function renderPage() {
  render(<MemoryRouter><AccountPage /></MemoryRouter>);
  await screen.findByText('Save changes');
}

const exportButton = () => screen.queryByRole('button', { name: 'Download my data' });
const deleteButton = () => screen.queryByRole('button', { name: 'Delete my account' });

function confirmDeletion() {
  fireEvent.click(screen.getByRole('button', { name: 'Delete my account' }));
  fireEvent.click(screen.getByRole('button', { name: 'Delete my account' }));
}

beforeEach(() => { stubFetch(); });
afterEach(() => { vi.unstubAllGlobals(); });

describe('AccountPage data export and deletion', () => {
  it('offers both when the profile says both are served', async () => {
    stubFetch({ profile: { accountExport: true, accountErasure: true } });
    await renderPage();
    expect(exportButton()).toBeTruthy();
    expect(deleteButton()).toBeTruthy();
    expect(screen.getByText('Download a copy of your personal data, or delete your account.')).toBeTruthy();
  });

  it('offers both when the profile does not say', async () => {
    await renderPage();
    expect(exportButton()).toBeTruthy();
    expect(deleteButton()).toBeTruthy();
  });

  it('hides the whole block when neither is served', async () => {
    stubFetch({ profile: { accountExport: false, accountErasure: false } });
    await renderPage();
    expect(screen.queryByText('Your data')).toBeNull();
    expect(exportButton()).toBeNull();
    expect(deleteButton()).toBeNull();
  });

  it('hides only the export, and stops advising a download before deleting', async () => {
    stubFetch({ profile: { accountExport: false, accountErasure: true } });
    await renderPage();
    expect(screen.getByText('Your data')).toBeTruthy();
    expect(exportButton()).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Delete my account' }));
    expect(screen.getByText(/emailed a cancellation link/)).toBeTruthy();
    expect(screen.queryByText(/Download your data first/)).toBeNull();
  });

  it('offers neither until the profile has loaded', () => {
    vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(() => {})));
    render(<MemoryRouter><AccountPage /></MemoryRouter>);
    expect(exportButton()).toBeNull();
    expect(deleteButton()).toBeNull();
  });

  it('offers neither when the profile cannot be loaded', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('{"error":"server_error"}', { status: 500 })));
    render(<MemoryRouter><AccountPage /></MemoryRouter>);
    await screen.findByText('Save changes');
    expect(exportButton()).toBeNull();
    expect(deleteButton()).toBeNull();
  });

  it('hides only the deletion', async () => {
    stubFetch({ profile: { accountExport: true, accountErasure: false } });
    await renderPage();
    expect(exportButton()).toBeTruthy();
    expect(deleteButton()).toBeNull();
    expect(screen.queryByText(/or delete your account/)).toBeNull();
  });

  it('says erasure is unavailable on a 405', async () => {
    stubFetch({ erasure: respond(405, '', 'text/plain') });
    await renderPage();
    confirmDeletion();
    await waitFor(() => expect(document.body.textContent).toMatch(UNAVAILABLE));
  });

  it.each([
    [404, '<!doctype html>', 'text/html'],
    [405, '<!doctype html>', 'text/html'],
    [404, '', 'text/plain'],
    [405, '', 'text/plain'],
  ])('says the export is unavailable on a %i that is not JSON (%s %s)', async (status, body, type) => {
    stubFetch({ export: respond(status, body, type) });
    await renderPage();
    fireEvent.click(screen.getByRole('button', { name: 'Download my data' }));
    await waitFor(() => expect(document.body.textContent).toMatch(UNAVAILABLE));
  });

  it.each([
    ['is redirected to the login page', toLoginPage],
    ['answers 401', respond(401, '', 'text/plain')],
  ])('asks the user to sign in when the export %s', async (_, answer) => {
    stubFetch({ export: answer });
    await renderPage();
    fireEvent.click(screen.getByRole('button', { name: 'Download my data' }));
    await screen.findByText('Sign in to manage your account.');
    expect(screen.getByRole('link', { name: 'Sign in' })).toBeTruthy();
  });

  it.each([
    ['a server error', respond(500, '{"error":"server_error"}', 'application/json')],
    ['a gateway error page', respond(502, '<html>Bad gateway</html>', 'text/html')],
  ])('asks to try the export again after %s', async (_, answer) => {
    stubFetch({ export: answer });
    await renderPage();
    fireEvent.click(screen.getByRole('button', { name: 'Download my data' }));
    await screen.findByText('Could not export your data. Please try again.');
  });

  it('asks to try the deletion again after a server error', async () => {
    stubFetch({ erasure: respond(503, '', 'text/plain') });
    await renderPage();
    confirmDeletion();
    await screen.findByText('Could not schedule deletion. Please try again.');
  });
});
