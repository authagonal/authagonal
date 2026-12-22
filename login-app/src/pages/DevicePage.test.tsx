import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router';
import DevicePage from './DevicePage';

// A signed-out person on the device page is sent to sign in with a returnUrl back to it. The returnUrl keeps the
// code and the client the device's link named, so the sign-in page and the page after it are that client's.

vi.mock('../api', () => ({
  getSession: vi.fn().mockResolvedValue({ authenticated: false }),
}));

function Where() {
  const location = useLocation();
  return <div data-testid="where">{location.search}</div>;
}

/** Opens the device page under the app's /login basename, presses Sign In and returns the returnUrl it sent. */
async function returnUrlSentFrom(search: string): Promise<URL> {
  render(
    <MemoryRouter basename="/login" initialEntries={[`/login/device${search}`]}>
      <Routes>
        <Route path="/device" element={<DevicePage />} />
        <Route path="/" element={<Where />} />
      </Routes>
    </MemoryRouter>,
  );
  fireEvent.click(await screen.findByRole('button', { name: 'Sign In' }));
  const query = new URLSearchParams((await screen.findByTestId('where')).textContent!);
  return new URL(query.get('returnUrl')!, 'http://localhost');
}

describe('DevicePage\'s way to sign in', () => {
  it.each<[string, string, Record<string, string>]>([
    ['neither a code nor a client', '', {}],
    ['a code', '?user_code=ABCD-EFGH', { user_code: 'ABCD-EFGH' }],
    ['a client', '?client_id=reader', { client_id: 'reader' }],
    ['a code and a client', '?user_code=ABCD-EFGH&client_id=reader', { user_code: 'ABCD-EFGH', client_id: 'reader' }],
    ['a client id that needs encoding', '?client_id=reader%20%26%20co', { client_id: 'reader & co' }],
  ])('comes back to the device page with %s', async (_case, search, carried) => {
    const returnUrl = await returnUrlSentFrom(search);
    expect(returnUrl.pathname).toBe('/login/device');
    expect(Object.fromEntries(returnUrl.searchParams)).toEqual(carried);
  });
});
