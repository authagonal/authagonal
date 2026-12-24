import { describe, expect, it, vi, afterEach } from 'vitest';

import { exportMyData, getProfile, getSignInMethods, login, logout, revokeSession, mfaTotpSetup, ApiRequestError } from './api';

/**
 * The GDPR data export's content-type guard.
 *
 * `exportMyData` checked `response.ok` and nothing else. `Authagonal.Server` ends its pipeline with
 * `MapFallbackToFile("index.html")`, so a deployment that has not implemented
 * `GET /api/v1/account/export` — every self-hosted one, since the endpoint is served by Authagonal Cloud —
 * answered that request with **HTTP 200 and this SPA's own HTML**. The client accepted it, returned it as a
 * blob, and the browser saved it as `authagonal-data-export.json`. Someone exercising their Art. 15 right to a
 * copy of their personal data received a page of markup, with no error anywhere in the flow.
 *
 * This is the control that turns that silent success into a refusal, and it is the reason the login app needed a
 * test runner at all: it had none, so a security-relevant client control shipped with nowhere to assert on it.
 */
describe('exportMyData', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  const respondWith = (body: string, init: ResponseInit) =>
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(body, init)));

  it('returns the blob when the response is JSON', async () => {
    respondWith('{"email":"a@x.example"}', {
      status: 200,
      headers: { 'content-type': 'application/json' },
    });

    const blob = await exportMyData();
    expect(await blob.text()).toBe('{"email":"a@x.example"}');
  });

  it('accepts a JSON content type carrying a charset', async () => {
    respondWith('{}', { status: 200, headers: { 'content-type': 'application/json; charset=utf-8' } });

    expect(await (await exportMyData()).text()).toBe('{}');
  });

  /** The defect: the SPA shell, 200, text/html — saved as the user's data. */
  it('refuses a 200 that is the SPA fallback rather than JSON', async () => {
    respondWith('<!doctype html><title>Sign in</title>', {
      status: 200,
      headers: { 'content-type': 'text/html; charset=utf-8' },
    });

    await expect(exportMyData()).rejects.toThrow(ApiRequestError);
    await expect(exportMyData()).rejects.toThrow(/not available on this deployment/);
  });

  it('refuses a 200 with no content type at all', async () => {
    respondWith('whatever', { status: 200 });

    await expect(exportMyData()).rejects.toThrow(ApiRequestError);
  });

  it('surfaces a structured API error on a non-2xx JSON response', async () => {
    respondWith('{"error":"forbidden","message":"nope"}', {
      status: 403,
      headers: { 'content-type': 'application/json' },
    });

    await expect(exportMyData()).rejects.toThrow(/nope/);
  });

  it('surfaces the status when a non-2xx response is not JSON', async () => {
    respondWith('<html>502</html>', { status: 502, headers: { 'content-type': 'text/html' } });

    await expect(exportMyData()).rejects.toThrow(/502/);
  });

  it('asks for JSON, so a content-negotiating host has no excuse for returning HTML', async () => {
    const fetchMock = vi.fn().mockResolvedValue(
      new Response('{}', { status: 200, headers: { 'content-type': 'application/json' } }),
    );
    vi.stubGlobal('fetch', fetchMock);

    await exportMyData();

    const init = fetchMock.mock.calls[0][1] as RequestInit;
    expect((init.headers as Record<string, string>).accept).toBe('application/json');
    expect(init.credentials).toBe('include');
  });
});

/**
 * The sign-in-methods lookup and the sign-in rule's refusal shape (D-8, D-4, D-16).
 *
 * `GET /api/auth/sign-in-methods?email=` is the anonymous lookup the login page asks after the email; a
 * refusal is a 403 `{ error, error_description, allowedMethods }` whose list the page shows. The client has to
 * encode the address into the query and keep `allowedMethods` on the error it throws.
 */
describe('getSignInMethods', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('asks GET /api/auth/sign-in-methods with the address encoded, and returns the answer', async () => {
    const answer = { restricted: true, methods: [{ id: 'password', type: 'password', name: 'Email and password' }] };
    const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify(answer), { status: 200 }));
    vi.stubGlobal('fetch', fetchMock);

    await expect(getSignInMethods('a+b@corp.example')).resolves.toEqual(answer);
    expect(fetchMock.mock.calls[0][0]).toBe('/api/auth/sign-in-methods?email=a%2Bb%40corp.example');
  });

  it('keeps allowedMethods on the ApiRequestError of a sign_in_method_not_allowed refusal', async () => {
    const refusal = {
      error: 'sign_in_method_not_allowed',
      error_description: 'Your organization requires you to sign in with Contoso Entra.',
      allowedMethods: [{ id: 'conn-1', type: 'oidc', name: 'Contoso Entra' }],
    };
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(JSON.stringify(refusal), { status: 403 })));

    const err = await login('a@corp.example', 'pw').catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ApiRequestError);
    expect((err as ApiRequestError).error).toBe('sign_in_method_not_allowed');
    expect((err as ApiRequestError).allowedMethods).toEqual(refusal.allowedMethods);
  });
});

/**
 * `POST /api/auth/logout` requires the session cookie, so a caller with no session is not answered by the
 * handler but by the cookie handler's challenge: a 302 to `/login?ReturnUrl=...`, which `fetch` follows to the
 * login page's HTML. That is "already signed out" and must not read as a failure. A 503 (the session could not
 * be read, and was kept) must.
 */
describe('logout', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  /** `redirected` and `url` are what `fetch` sets after following a redirect; the constructor cannot. */
  const respondWith = (body: string, init: ResponseInit, redirectedTo?: string) => {
    const response = new Response(body, init);
    if (redirectedTo) {
      Object.defineProperty(response, 'redirected', { value: true });
      Object.defineProperty(response, 'url', { value: redirectedTo });
    }
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(response));
  };

  const html = { status: 200, headers: { 'content-type': 'text/html' } };

  it('POSTs the logout with the cookie and resolves on success', async () => {
    respondWith('{"success":true,"frontchannel_logout_uris":[]}', { status: 200 });

    await expect(logout()).resolves.toMatchObject({ success: true });
    expect(fetch).toHaveBeenCalledWith('/api/auth/logout', expect.objectContaining({ method: 'POST', credentials: 'include' }));
  });

  it('rejects the 503 of a session that could not be read', async () => {
    respondWith('{"error":"temporarily_unavailable"}', { status: 503, headers: { 'Retry-After': '30' } });

    await expect(logout()).rejects.toMatchObject({ error: 'temporarily_unavailable' });
  });

  it('resolves when the server redirects to the login page because there is no session', async () => {
    respondWith('<!doctype html>', html, 'http://localhost/login?ReturnUrl=%2Fapi%2Fauth%2Flogout');

    await expect(logout()).resolves.toEqual({ success: true });
  });

  it('resolves on a 401', async () => {
    respondWith('', { status: 401 });

    await expect(logout()).resolves.toEqual({ success: true });
  });

  it('rejects a redirect that is not the sign-in challenge for this request', async () => {
    respondWith('<!doctype html>', html, 'http://localhost/maintenance');

    await expect(logout()).rejects.toThrow();
  });
});

describe('a call that finds the session gone', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  const answer = (status: number, body: string, contentType: string, redirectedTo?: string) => {
    const response = new Response(body, { status, headers: { 'content-type': contentType } });
    if (redirectedTo) Object.defineProperties(response, { redirected: { value: true }, url: { value: redirectedTo } });
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(response));
  };

  const loginPage = 'https://id.example/login?ReturnUrl=%2Fapi%2Fauth%2Fprofile';

  it('is not authenticated when redirected to the login page', async () => {
    answer(200, '<!doctype html>', 'text/html', loginPage);
    await expect(getProfile()).rejects.toMatchObject({ error: 'not_authenticated', status: 401 });
  });

  it('is not authenticated when a redirected DELETE finds no route', async () => {
    answer(405, '', 'text/plain', loginPage);
    await expect(revokeSession('s')).rejects.toMatchObject({ error: 'not_authenticated' });
  });

  it.each([
    ['', 'text/plain'],
    ['{"title":"Unauthorized","status":401}', 'application/problem+json'],
  ])('is not authenticated on a 401 that names no error (%s)', async (body, type) => {
    answer(401, body, type);
    // The message is what a page shows for an error it has no text for, so it stays the one it was.
    await expect(mfaTotpSetup('expired')).rejects.toMatchObject(
      { error: 'not_authenticated', message: 'Request failed with status 401' });
  });

  it('keeps the error a 401 names', async () => {
    answer(401, '{"error":"invalid_credentials"}', 'application/json');
    const refused = await login('a@b.c', 'wrong').catch((e: unknown) => e);
    expect(refused).toBeInstanceOf(ApiRequestError);
    expect(refused).toMatchObject({ error: 'invalid_credentials', status: 401 });
  });

  it('keeps the error a 401 names on the export too', async () => {
    answer(401, '{"error":"account_disabled"}', 'application/json');
    await expect(exportMyData()).rejects.toMatchObject({ error: 'account_disabled' });
  });
});
