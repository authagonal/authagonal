import { describe, expect, it, vi, afterEach, beforeAll, afterAll } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import i18n from '../i18n';
import DevicePage from './DevicePage';

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });

function stubFetch({ userId = 'u1' as string | null, info = 200 } = {}) {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    const u = String(url);
    if (u.includes('/api/auth/session')) return json({ authenticated: !!userId, userId });
    if (u.includes('/api/auth/device/info'))
      return info === 200
        ? json({ clientId: 'tv', clientName: 'TV', scopes: ['openid'] })
        : json({ error: 'invalid_user_code' }, info);
    return json({});
  }));
}

const renderPage = () =>
  render(<MemoryRouter initialEntries={['/device?user_code=ABCD2345']}><DevicePage /></MemoryRouter>);

beforeAll(async () => { await i18n.changeLanguage('de'); });
afterAll(async () => { await i18n.changeLanguage('en'); });
afterEach(() => { vi.unstubAllGlobals(); });

describe('DevicePage in German', () => {
  it('translates the sign-in gate', async () => {
    stubFetch({ userId: null });
    renderPage();
    await screen.findByText('Zum Fortfahren anmelden');
    expect(screen.getByText('Melden Sie sich an, um den Zugriff für Ihr Gerät zu genehmigen.')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Anmelden' })).toBeTruthy();
  });

  it.each([
    ['Genehmigen', 'TV genehmigen', 'Gerät genehmigt', 'Sie können dieses Fenster schließen. Ihr Gerät sollte in Kürze angemeldet sein.'],
    ['Ablehnen', 'Ablehnen', 'Anfrage abgelehnt', 'Das Gerät wurde über Ihre Ablehnung informiert. Sie können dieses Fenster schließen.'],
  ])('translates the code form, the request and the outcome (%s)', async (_, button, title, message) => {
    stubFetch();
    renderPage();
    await screen.findByText('Gerät autorisieren');
    expect(screen.getByText('Geben Sie den Code ein, der auf Ihrem Gerät angezeigt wird.')).toBeTruthy();
    expect(screen.getByLabelText('Gerätecode')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Weiter' }));
    await screen.findByText('Diese Anwendung fordert Zugriff auf Folgendes an:');
    expect(screen.getByText(/Genehmigen Sie dies nur/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: button }));
    await screen.findByText(title);
    expect(screen.getByText(message)).toBeTruthy();
  });

  it('translates a refused code', async () => {
    stubFetch({ info: 400 });
    renderPage();
    fireEvent.click(await screen.findByRole('button', { name: 'Weiter' }));
    await screen.findByText('Ungültiger oder abgelaufener Code. Prüfen Sie den Code auf Ihrem Gerät und versuchen Sie es erneut.');
  });
});
