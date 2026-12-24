import { describe, expect, it, vi, beforeEach } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import '../i18n'; // the real i18next instance with the shipped en.json, as in the browser
import AccountPage from './AccountPage';

// The real api.ts runs; only fetch is stubbed, to answer as a host with no /api/v1/account/* routes does:
// the GET-only SPA fallback serves its HTML to the export and nothing to the erasure POST.
function stubFetch(erasureStatus: number, erasureBody = '', erasureType = 'text/plain') {
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const u = String(url);
    if (u.includes('/api/auth/profile') && (!init || !init.method || init.method === 'GET'))
      return new Response(JSON.stringify({ email: 'a@b.c', firstName: 'A', lastName: 'B', locale: 'en' }),
        { status: 200, headers: { 'content-type': 'application/json' } });
    if (u.includes('/api/v1/account/export'))   // MapFallbackToFile: 200 + the SPA's own HTML
      return new Response('<!doctype html><html></html>', { status: 200, headers: { 'content-type': 'text/html' } });
    if (u.includes('/api/v1/account/erasure'))  // POST: no route, fallback is GET/HEAD only
      return new Response(erasureBody, { status: erasureStatus, headers: { 'content-type': erasureType } });
    return new Response('{}', { status: 404 });
  }));
}

const UNAVAILABLE = /not available|unavailable|not supported|isn't available|does not support|not offered/i;

async function renderPage() {
  render(<MemoryRouter><AccountPage /></MemoryRouter>);
  await screen.findByText('Download my data');
}

beforeEach(() => { vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: vi.fn(() => 'blob:x'), revokeObjectURL: vi.fn() })); });

describe('AccountPage on a deployment without /api/v1/account/*', () => {
  it('shows both buttons when the host sends no boot payload', async () => {
    stubFetch(404);
    await renderPage();
    expect(screen.getByText('Download my data')).toBeTruthy();
    expect(screen.getByText('Delete my account')).toBeTruthy();
  });

  it('export: the user is told the feature is unavailable', async () => {
    stubFetch(404);
    await renderPage();
    fireEvent.click(screen.getByText('Download my data'));
    await waitFor(() => expect(document.body.textContent).toMatch(/Could not export|not available/));
    expect(document.body.textContent).toMatch(UNAVAILABLE);
  });

  it('erasure (404): the user is told the feature is unavailable', async () => {
    stubFetch(404);
    await renderPage();
    fireEvent.click(screen.getByText('Delete my account'));
    fireEvent.click(screen.getAllByText('Delete my account').pop()!);
    await waitFor(() => expect(document.body.textContent).toMatch(/Could not schedule|not available/));
    expect(document.body.textContent).toMatch(UNAVAILABLE);
  });

  it.each([404, 405])('erasure (%i with a JSON answer): the route is there, so the user is asked to try again', async (status) => {
    stubFetch(status, '{"error":"user_not_found"}', 'application/json');
    await renderPage();
    fireEvent.click(screen.getByText('Delete my account'));
    fireEvent.click(screen.getAllByText('Delete my account').pop()!);
    await screen.findByText('Could not schedule deletion. Please try again.');
  });
});
