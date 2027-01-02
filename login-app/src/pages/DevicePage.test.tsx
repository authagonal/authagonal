import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router';
import DevicePage from './DevicePage';
import { getSession } from '../api';
import i18n from '../i18n';

// A signed-out person on the device page is sent to sign in with a returnUrl back to it. The returnUrl keeps the
// code and the client the device's link named, so the sign-in page and the page after it are that client's.

vi.mock('../api', () => ({
  getSession: vi.fn().mockResolvedValue({ authenticated: false }),
}));

function Where() {
  const location = useLocation();
  return <div data-testid="where">{location.search}</div>;
}

/** Opens the device page under the app's /login basename, presses Sign in and returns the returnUrl it sent. */
async function returnUrlSentFrom(search: string): Promise<URL> {
  render(
    <MemoryRouter basename="/login" initialEntries={[`/login/device${search}`]}>
      <Routes>
        <Route path="/device" element={<DevicePage />} />
        <Route path="/" element={<Where />} />
      </Routes>
    </MemoryRouter>,
  );
  fireEvent.click(await screen.findByRole('button', { name: 'Sign in' }));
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

describe('DevicePage when the session has ended at approve', () => {
  it('offers sign in again, carrying the code', async () => {
    vi.mocked(getSession).mockResolvedValueOnce({ authenticated: true, userId: 'u1' } as never);
    vi.stubGlobal('fetch', vi.fn(async (url: string) =>
      url.includes('/device/info')
        ? new Response(JSON.stringify({ clientId: 'tv', clientName: 'TV', scopes: ['openid'] }))
        : new Response(JSON.stringify({ error: 'not_authenticated' }), { status: 401 })));
    render(
      <MemoryRouter basename="/login" initialEntries={['/login/device']}>
        <Routes>
          <Route path="/device" element={<DevicePage />} />
          <Route path="/" element={<Where />} />
        </Routes>
      </MemoryRouter>,
    );
    fireEvent.change(await screen.findByRole('textbox'), { target: { value: 'ABCD-EFGH' } });
    fireEvent.submit(screen.getByRole('textbox').closest('form')!);
    fireEvent.click(await screen.findByRole('button', { name: /^Approve/ }));

    fireEvent.click(await screen.findByRole('button', { name: 'Sign in' }));
    const query = new URLSearchParams((await screen.findByTestId('where')).textContent!);
    const returnUrl = new URL(query.get('returnUrl')!, 'http://localhost');
    expect(returnUrl.searchParams.get('user_code')).toBe('ABCD-EFGH');
    vi.unstubAllGlobals();
  });
});

describe('DevicePage returned to by a refused sign-in', () => {
  async function open(search: string): Promise<string> {
    await i18n.changeLanguage('en');
    const { container } = render(
      <MemoryRouter basename="/login" initialEntries={[`/login/device${search}`]}>
        <Routes>
          <Route path="/device" element={<DevicePage />} />
        </Routes>
      </MemoryRouter>,
    );
    await screen.findByRole('button', { name: 'Sign in' });
    return container.textContent!;
  }

  it.each(['sign_in_method_not_allowed', 'sign_in_account_not_managed'])('says why for %s, in its own words', async (code) => {
    const shown = await open(`?user_code=ABCD-EFGH&error=${code}&error_description=Call%20555`);
    expect(shown).toContain(
      code === 'sign_in_account_not_managed'
        ? i18n.t('signInAccountNotManaged')
        : i18n.t('signInMethodNotAllowed', { methods: i18n.t('signInMethodAnyAllowed') }));
    expect(shown).not.toContain('555');
  });

  it.each([
    ['address_changed', 'addressChangedExternal'],
    ['address_changed_contact_admin', 'addressChangedContactAdmin'],
  ])('says why for %s, in its own words', async (code, key) => {
    const shown = await open(`?user_code=ABCD-EFGH&error=${code}&error_description=Call%20555`);
    expect(shown).toContain(i18n.t(key));
    expect(shown).not.toContain('555');
  });

  it('shows nothing for a code it does not know', async () => {
    const shown = await open('?user_code=ABCD-EFGH&error=made_up&error_description=Call%20555');
    expect(shown).toBe('Sign in to continueSign in to approve access for your device.Sign in');
    expect(shown).not.toContain('555');
  });
});
