// A transient IdP failure during refresh (5xx / 429 from the token endpoint, 5xx from the discovery
// re-fetch) must not end the session; only a rejected refresh token (400 invalid_grant) should.
// Real RefreshCoordinator + real OidcClient from dist/, globalThis.fetch stubbed. No network.
import { test } from 'node:test';
import assert from 'node:assert/strict';

import { RefreshCoordinator } from '../dist/refresh.js';
import { OidcClient } from '../dist/oidc.js';

const AUTH = 'https://auth.example';
const DISCOVERY = {
  issuer: AUTH,
  authorization_endpoint: `${AUTH}/connect/authorize`,
  token_endpoint: `${AUTH}/connect/token`,
  jwks_uri: `${AUTH}/.well-known/jwks`,
};

class NaiveStore {
  constructor() { this.sessions = new Map(); }
  async get(id) { return this.sessions.get(id) ?? null; }
  async set(s) { this.sessions.set(s.sessionId, s); }
  async remove(id) { this.sessions.delete(id); }
  async removeBySid() { return 0; }
  async removeBySubject() { return 0; }
}

const tenantResolver = { resolve: async () => ({ authority: AUTH, clientId: 'c', clientSecret: 's' }) };
const options = { refreshThresholdSeconds: 60, sessionLifetimeSeconds: 8 * 60 * 60 };

function nearExpirySession() {
  return {
    sessionId: 's1', subject: 'u1', idToken: 'id', accessToken: 'at', refreshToken: 'rt',
    accessTokenExpiresAt: Date.now() + 30 * 1000, // inside the 60s refresh threshold
    expiresAt: Date.now() + 10 * 60 * 60 * 1000,
    claims: {},
  };
}

const json = (status, body) => new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });

/** Stubs fetch; `handler(url, init)` returns a Response. Records every call. */
function stubFetch(handler) {
  const real = globalThis.fetch;
  const calls = [];
  globalThis.fetch = async (url, init) => { calls.push(String(url)); return handler(String(url), init); };
  return { calls, restore: () => { globalThis.fetch = real; } };
}

async function arrange() {
  const store = new NaiveStore();
  const session = nearExpirySession();
  await store.set(session);
  const oidc = new OidcClient(AUTH);
  const coordinator = new RefreshCoordinator(tenantResolver, () => oidc, store, options);
  return { store, session, coordinator };
}

for (const status of [503, 500, 429]) {
  test(`token endpoint ${status} during refresh keeps the session`, async () => {
    const f = stubFetch((url) =>
      url.endsWith('/.well-known/openid-configuration') ? json(200, DISCOVERY)
        : url === DISCOVERY.token_endpoint ? json(status, { error: 'temporarily_unavailable' })
        : json(404, {}));
    try {
      const { store, session, coordinator } = await arrange();
      await coordinator.ensureFresh(session);
      assert.ok(f.calls.includes(DISCOVERY.token_endpoint), 'the refresh must have reached the token endpoint');
      assert.notEqual(await store.get('s1'), null, 'session was deleted although the refresh token was never rejected');
    } finally { f.restore(); }
  });
}

test('discovery 503 on the first fetch during refresh keeps the session', async () => {
  const f = stubFetch(() => json(503, { error: 'unavailable' }));
  try {
    const { store, session, coordinator } = await arrange();
    await coordinator.ensureFresh(session);
    assert.ok(f.calls.some((u) => u.endsWith('/.well-known/openid-configuration')));
    assert.notEqual(await store.get('s1'), null, 'session was deleted on a discovery 5xx');
  } finally { f.restore(); }
});

test('discovery 503 on the TTL re-fetch is served from the cached metadata, and keeps the session', async () => {
  // Warm the metadata cache with one good refresh, then move the clock past the 1h metadata TTL and
  // make discovery fail. The cached document is served, so the token call is still reached.
  let discoveryUp = true;
  let tokenCalls = 0;
  const f = stubFetch((url) => {
    if (url.endsWith('/.well-known/openid-configuration')) return discoveryUp ? json(200, DISCOVERY) : json(503, {});
    if (url === DISCOVERY.token_endpoint) { tokenCalls++; return json(200, { access_token: 'at2', refresh_token: 'rt2', expires_in: 1 }); }
    return json(404, {});
  });
  const realNow = Date.now;
  try {
    const { store, session, coordinator } = await arrange();
    assert.ok(await coordinator.ensureFresh(session), 'warm-up refresh should succeed');
    assert.equal(tokenCalls, 1);

    const offset = 2 * 60 * 60 * 1000;
    Date.now = () => realNow() + offset; // past TTL_MS (1h); session cap (10h) still ahead
    discoveryUp = false;
    const s = await store.get('s1'); // expires_in: 1 => already due again
    await coordinator.ensureFresh(s);

    assert.equal(tokenCalls, 2, 'the cached metadata is used to reach the token endpoint');
    assert.notEqual(await store.get('s1'), null, 'session was deleted on a discovery re-fetch 5xx');
  } finally { Date.now = realNow; f.restore(); }
});

test('control: 400 invalid_grant removes the session', async () => {
  const f = stubFetch((url) =>
    url.endsWith('/.well-known/openid-configuration') ? json(200, DISCOVERY)
      : url === DISCOVERY.token_endpoint ? json(400, { error: 'invalid_grant' })
      : json(404, {}));
  try {
    const { store, session, coordinator } = await arrange();
    assert.equal(await coordinator.ensureFresh(session), null);
    assert.equal(await store.get('s1'), null);
  } finally { f.restore(); }
});
