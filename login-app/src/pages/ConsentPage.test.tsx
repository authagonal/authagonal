import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import i18n from '../i18n';
import ConsentPage from './ConsentPage';
import { getApps } from '../api';

// Where the consent page goes with the server's answer. A denial is answered with the client's registered
// redirect_uri, or "/", and the page follows it wherever the client is: no home URL is needed. Allow is answered with
// a path on this server.

vi.mock('../api', () => ({ getApps: vi.fn() }));

const originalLocation = window.location;
const here = originalLocation.origin;
let assigned: string[] = [];
let posted: Record<string, unknown>[] = [];

beforeEach(async () => {
  await i18n.changeLanguage('en');
  assigned = [];
  posted = [];
  // The page navigates by assigning location.href, which jsdom does not perform; record it.
  vi.stubGlobal('location', {
    origin: here,
    set href(v: string) { assigned.push(v); },
    get href() { return originalLocation.href; },
  });
});

afterEach(() => {
  vi.unstubAllGlobals();
});

const requests: [string, string][] = [
  ['not pushed', '/connect/authorize?client_id=spa&redirect_uri=https%3A%2F%2Fclient.example%2Fcallback&state=s1'],
  ['pushed', '/connect/authorize?client_id=spa&request_uri=urn%3Aietf%3Aparams%3Aoauth%3Arequest_uri%3Aabc'],
];

/** Opens the page on a pending request, presses a button, and returns where the page went. */
async function decide(button: 'Allow' | 'Deny', returnUrl: string, redirect: string, homeUris: string[]) {
  vi.mocked(getApps).mockResolvedValue(
    homeUris.map((homeUri) => ({ clientId: 'spa', clientName: 'Spa', homeUri, isDefault: true })));
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (url.startsWith('/consent/info')) {
      return new Response(JSON.stringify({ clientId: 'spa', clientName: 'Spa', scopes: ['openid'] }));
    }
    posted.push(JSON.parse(init!.body as string));
    return new Response(JSON.stringify({ redirect }));
  }));
  render(
    <MemoryRouter initialEntries={[`/consent?client_id=spa&returnUrl=${encodeURIComponent(returnUrl)}`]}>
      <ConsentPage />
    </MemoryRouter>,
  );
  fireEvent.click(await screen.findByRole('button', { name: button }));
  await waitFor(() => expect(assigned).toHaveLength(1));
  expect(posted).toEqual([expect.objectContaining({ decision: button.toLowerCase(), returnUrl })]);
  return assigned[0];
}

const answer = '?error=access_denied&error_description=User+denied+consent&state=s1&iss=https%3a%2f%2fauth.example';

describe.each(requests)('ConsentPage on Deny, request %s', (_how, returnUrl) => {
  it.each<[string, string, string[]]>([
    ['no home URL', `https://client.example:443/callback${answer}`, []],
    ['a home URL on another origin', `https://client.example:443/callback${answer}`, ['https://www.client.example/']],
    ['a home URL on the same origin', `https://client.example:443/callback${answer}`, ['https://client.example/']],
    ['a redirect_uri on this origin', `${here}/client/callback${answer}`, []],
    ['a loopback redirect_uri', `http://127.0.0.1:51234/callback${answer}`, []],
    ['a localhost redirect_uri', `http://localhost:8080/callback${answer}`, []],
    ['a custom scheme', `com.example.app:/callback${answer}`, ['https://client.example/']],
    ['a custom scheme with a host', `myapp://callback${answer}`, []],
  ])('follows the redirect with %s', async (_case, redirect, homeUris) => {
    expect(await decide('Deny', returnUrl, redirect, homeUris)).toBe(redirect);
  });

  it('goes to / when the server answers /', async () => {
    expect(await decide('Deny', returnUrl, '/', [])).toBe('/');
  });

  it.each<[string, string]>([
    ['javascript:', 'javascript:alert(1)'],
    ['javascript: in mixed case', 'JaVaScRiPt:alert(1)'],
    ['javascript: after spaces', '   javascript:alert(1)'],
    ['javascript: after control characters', '\u0000\u0001\u001f javascript:alert(1)'],
    ['javascript: split by tab and line breaks', 'java\tscr\r\nipt:alert(1)'],
    ['javascript: after a tab and a line break', '\t\njavascript:alert(1)'],
    ['javascript: after a no-break space', ' javascript:alert(1)'],
    ['data:', 'data:text/html,<script>alert(1)</script>'],
    ['data: in upper case after a space', ' DATA:text/html,x'],
    ['vbscript:', 'vbscript:msgbox(1)'],
    ['vbscript: split by a tab', 'vb\tscript:msgbox(1)'],
    ['blob:', `blob:${here}/0f6b0c1e-0000-4000-8000-000000000000`],
    ['blob: after a control character', '\u0002Blob:https://client.example/x'],
    ['a value that is no URL', 'http://['],
    ['a value with no scheme', 'callback?error=access_denied'],
    ['a scheme-relative value', '//other.example/callback'],
  ])('goes to / for %s', async (_case, redirect) => {
    // Even where a home URL would match, as for blob: on a registered origin.
    expect(await decide('Deny', returnUrl, redirect, [`${here}/`, 'https://client.example/'])).toBe('/');
  });
});

describe.each(requests)('ConsentPage on Allow, request %s', (_how, returnUrl) => {
  it('returns to the authorize request', async () => {
    expect(await decide('Allow', returnUrl, returnUrl, [])).toBe(returnUrl);
  });

  it('keeps to registered home URLs for an absolute answer', async () => {
    expect(await decide('Allow', returnUrl, 'https://client.example/callback', [])).toBe('/');
  });
});
