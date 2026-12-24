// What each path answers while the identity provider cannot be reached, and what stays cached.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';

import { RefreshCoordinator, BffRefreshUnavailableError } from '../dist/refresh.js';
import { OidcClient, BffTokenError } from '../dist/oidc.js';
import { MemorySessionStore } from '../dist/session.js';
import { createBffRoute } from '../dist/next.js';
import { authagonalBff } from '../dist/express.js';

const AUTH = 'https://auth.example';
const DISCOVERY = {
  issuer: AUTH, authorization_endpoint: `${AUTH}/connect/authorize`,
  token_endpoint: `${AUTH}/connect/token`, jwks_uri: `${AUTH}/.well-known/jwks`,
};
const tenantResolver = { resolve: async () => ({ authority: AUTH, clientId: 'c', clientSecret: 's' }) };
const options = { refreshThresholdSeconds: 60 };
const json = (status, body, headers) =>
  new Response(typeof body === 'string' ? body : JSON.stringify(body), { status, headers });
const session = (accessTokenIn = 30_000, sessionIn = 3600_000) => ({
  sessionId: 's1', subject: 'u1', idToken: 'id', accessToken: 'at', refreshToken: 'rt',
  accessTokenExpiresAt: Date.now() + accessTokenIn, expiresAt: Date.now() + sessionIn, claims: { name: 'Pat' },
});

/** Stubs the identity provider only; requests to anywhere else go through. */
function stubIdp(token, discovery = () => json(200, DISCOVERY)) {
  const real = globalThis.fetch;
  const count = { token: 0, discovery: 0 };
  globalThis.fetch = async (url, init) => {
    if (!String(url).startsWith(AUTH)) return real(url, init);
    if (String(url).endsWith('/.well-known/openid-configuration')) { count.discovery++; return discovery(); }
    count.token++;
    return token();
  };
  return { count, restore: () => { globalThis.fetch = real; } };
}

async function arrange(s = session()) {
  const store = new MemorySessionStore();
  await store.set(s);
  const oidc = new OidcClient(AUTH);
  return { store, s, oidc, coordinator: new RefreshCoordinator(tenantResolver, () => oidc, store, options) };
}

const kept = [
  ['408', () => json(408, { error: 'temporarily_unavailable' })],
  ['500 naming invalid_grant', () => json(500, { error: 'invalid_grant' })],
  ['400 invalid_request', () => json(400, { error: 'invalid_request' })],
  ['401 unauthorized_client', () => json(401, { error: 'unauthorized_client' })],
  ['400 invalid_client', () => json(400, { error: 'invalid_client' })],
  ['401 invalid_client', () => json(401, { error: 'invalid_client' })],
  ['403 that is not JSON', () => json(403, '<html>blocked</html>')],
  ['200 that is not JSON', () => json(200, '<html>portal</html>')],
  ['200 without an access token', () => json(200, {})],
  ['a connection failure', () => { throw new TypeError('fetch failed'); }],
  ['a timeout', () => { throw new DOMException('timed out', 'TimeoutError'); }],
];

for (const [name, token] of kept) {
  test(`${name} keeps the session and carries on with the live token`, async () => {
    const f = stubIdp(token);
    try {
      const { store, s, coordinator } = await arrange();
      assert.equal((await coordinator.ensureFresh(s))?.accessToken, 'at');
      assert.notEqual(await store.get('s1'), null);
    } finally { f.restore(); }
  });
}

test('the log of a refused refresh names the OAuth error code', async () => {
  const f = stubIdp(() => json(401, { error: 'invalid_client' }));
  try {
    const { store, s, oidc } = await arrange();
    const logged = [];
    await new RefreshCoordinator(tenantResolver, () => oidc, store, options, (msg, err) => logged.push([msg, err]))
      .ensureFresh(s);
    assert.equal(logged.length, 1);
    assert.match(logged[0][0], /401 invalid_client/);
    assert.ok(logged[0][1], 'logged with the error, which makes it a warning');
  } finally { f.restore(); }
});

/** Moves `Date.now` on, for as long as `body` runs. */
async function movingClock(body) {
  const real = Date.now;
  let ahead = 0;
  Date.now = () => real() + ahead;
  try { await body((ms) => { ahead = ms; }); } finally { Date.now = real; }
}

const waits = [
  ['429 with Retry-After in seconds', 429, () => '30', 30],
  ['503 with Retry-After as a date', 503, () => new Date(Date.now() + 40_000).toUTCString(), 40],
  ['429 asking for an hour', 429, () => '3600', 60],
  ['503 asking for two seconds, what a busy grant names', 503, () => '2', 2],
  ['503 asking for a second', 503, () => '1', 1],
  ['503 asking for no wait', 503, () => '0', 1],
  ['429 asking for two seconds', 429, () => '2', 5],
  ['503 with a Retry-After that is neither', 503, () => 'soon', 5],
  ['500 with Retry-After', 500, () => '30', 5],
];

for (const [name, status, retryAfter, seconds] of waits) {
  test(`${name}: the next attempt is ${seconds} s later`, async () => {
    const f = stubIdp(() => json(status, {}, { 'retry-after': retryAfter() }));
    try {
      await movingClock(async (advance) => {
        const { s, coordinator } = await arrange(session(-1_000));
        const first = await coordinator.ensureFresh(s).catch((e) => e);
        assert.ok(first instanceof BffRefreshUnavailableError);
        // A date has whole seconds, so it can name up to one less than was meant.
        assert.ok(first.retryAfterSeconds >= seconds - 1 && first.retryAfterSeconds <= seconds, `${first.retryAfterSeconds}`);

        advance((seconds - 2) * 1000);
        await assert.rejects(coordinator.ensureFresh(s), BffRefreshUnavailableError);
        assert.equal(f.count.token, 1);

        advance((seconds + 1) * 1000);
        await assert.rejects(coordinator.ensureFresh(s), BffRefreshUnavailableError);
        assert.equal(f.count.token, 2);
      });
    } finally { f.restore(); }
  });
}

test('BffTokenError carries the status and the OAuth error code', async () => {
  const f = stubIdp(() => json(429, { error: 'slow_down' }));
  try {
    const e = await new OidcClient(AUTH).refresh('c', 's', 'rt').catch((x) => x);
    assert.ok(e instanceof BffTokenError);
    assert.equal(e.status, 429);
    assert.equal(e.error, 'slow_down');
  } finally { f.restore(); }
});

test('an expired token is reported as retryable, and the provider is not asked again for a few seconds', async () => {
  const f = stubIdp(() => json(503, {}));
  const realNow = Date.now;
  try {
    const { s, coordinator } = await arrange(session(-1000));
    const first = await coordinator.ensureFresh(s).catch((x) => x);
    assert.ok(first instanceof BffRefreshUnavailableError);
    assert.equal(first.retryAfterSeconds, 5);
    await assert.rejects(coordinator.ensureFresh(s), BffRefreshUnavailableError);
    assert.equal(f.count.token, 1);

    Date.now = () => realNow() + 5_100;
    await assert.rejects(coordinator.ensureFresh(s), BffRefreshUnavailableError);
    assert.equal(f.count.token, 2);
  } finally { Date.now = realNow; f.restore(); }
});

test('a lock holder that never finishes: retryable rather than signed out', async () => {
  const realNow = Date.now;
  try {
    const { store, s, coordinator } = await arrange(session(-1000));
    let offset = 0;
    Date.now = () => realNow() + offset;
    store.acquireRefreshLock = async () => { offset += 2_000; return false; };
    await assert.rejects(coordinator.ensureFresh(s), BffRefreshUnavailableError);
    assert.notEqual(await store.get('s1'), null);
  } finally { Date.now = realNow; }
});

const cookie = { 'x-authagonal-bff': '1', cookie: '__Host-agbff=s1' };
async function routes(s) {
  const store = new MemorySessionStore();
  await store.set(s);
  const config = {
    authority: AUTH, clientId: 'c', clientSecret: 's', cookieSecret: 'x'.repeat(32), sessionStore: store,
    upstreams: [{ prefix: '/orders', targetBaseUrl: 'http://127.0.0.1:1' }],
  };
  return { store, config };
}

test('/bff/user answers as for a live session and leaves the cookie', async () => {
  const f = stubIdp(() => json(503, {}));
  try {
    const s = session(-1000);
    const { config } = await routes(s);
    const res = await createBffRoute(config).GET(new Request('http://app.test/bff/user', { headers: cookie }));
    assert.equal(res.status, 200);
    assert.deepEqual(await res.json(), { isAuthenticated: true, sessionExpiresAt: new Date(s.expiresAt).toISOString(), claims: { name: 'Pat' } });
    assert.equal(res.headers.get('set-cookie'), null);
  } finally { f.restore(); }
});

test('the proxy answers 503 with Retry-After on both adapters', async () => {
  const f = stubIdp(() => json(503, {}));
  try {
    const { store, config } = await routes(session(-1000));
    const next = await createBffRoute(config).GET(new Request('http://app.test/bff/api/orders', { headers: cookie }));
    assert.equal(next.status, 503);
    assert.equal(next.headers.get('retry-after'), '5');

    const express = authagonalBff(config);
    const server = http.createServer((req, res) => express(req, res, () => res.end()));
    await new Promise((r) => server.listen(0, '127.0.0.1', r));
    try {
      const res = await fetch(`http://127.0.0.1:${server.address().port}/bff/api/orders`, { headers: cookie });
      assert.equal(res.status, 503);
      assert.equal(res.headers.get('retry-after'), '5');
      assert.equal(res.headers.get('set-cookie'), null);
    } finally { server.close(); }
    assert.notEqual(await store.get('s1'), null);
  } finally { f.restore(); }
});

test('the session cap still applies during an outage', async () => {
  const f = stubIdp(() => json(503, {}));
  try {
    const { config } = await routes(session(-1000, -1));
    const route = createBffRoute(config);
    const user = await route.GET(new Request('http://app.test/bff/user', { headers: cookie }));
    assert.deepEqual(await user.json(), { isAuthenticated: false });
    assert.equal((await route.GET(new Request('http://app.test/bff/api/orders', { headers: cookie }))).status, 401);
  } finally { f.restore(); }
});

for (const [name, broken] of [
  ['503', () => json(503, {})],
  ['a document that is refused', () => json(200, {})],
  ['a body that is not JSON', () => json(200, '<html/>')],
]) {
  test(`a re-fetch of discovery answering ${name} leaves the cached document in use, and pauses`, async () => {
    let up = true;
    const f = stubIdp(() => json(200, {}), () => (up ? json(200, DISCOVERY) : broken()));
    const realNow = Date.now;
    try {
      const oidc = new OidcClient(AUTH);
      await oidc.authorizationEndpoint();
      up = false;
      let offset = 2 * 3600_000;
      Date.now = () => realNow() + offset;
      assert.equal(await oidc.authorizationEndpoint(), DISCOVERY.authorization_endpoint);
      assert.equal(await oidc.authorizationEndpoint(), DISCOVERY.authorization_endpoint);
      assert.equal(f.count.discovery, 2);
      offset += 5_100;
      assert.equal(await oidc.authorizationEndpoint(), DISCOVERY.authorization_endpoint);
      assert.equal(f.count.discovery, 3);
    } finally { Date.now = realNow; f.restore(); }
  });
}

test('a refused first discovery document is not held on to', async () => {
  let body = {};
  const f = stubIdp(() => json(200, {}), () => json(200, body));
  try {
    const oidc = new OidcClient(AUTH);
    await assert.rejects(oidc.authorizationEndpoint(), /issuer mismatch/);
    body = DISCOVERY;
    assert.equal(await oidc.authorizationEndpoint(), DISCOVERY.authorization_endpoint);
  } finally { f.restore(); }
});
