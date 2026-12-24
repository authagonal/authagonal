// A refresh that fails must not raise an unhandledRejection, which ends a Node process.
// Drives the real RefreshCoordinator + the real OidcClient; only global fetch is stubbed (no network).
import { test } from 'node:test';
import assert from 'node:assert/strict';

import { RefreshCoordinator } from '../dist/refresh.js';
import { OidcClient } from '../dist/oidc.js';
import { MemorySessionStore } from '../dist/session.js';

const AUTH = 'https://auth.example';
const tenantResolver = { resolve: async () => ({ authority: AUTH, clientId: 'c', clientSecret: 's' }) };
const options = { refreshThresholdSeconds: 60, sessionLifetimeSeconds: 8 * 3600 };
// Expired, so that a refresh which cannot be done reaches the caller as a rejection.
const stale = () => ({
  sessionId: 's1', subject: 'u1', idToken: 'id', accessToken: 'at', refreshToken: 'rt',
  accessTokenExpiresAt: Date.now() - 1_000, expiresAt: Date.now() + 3600_000, claims: {},
});
const discovery = {
  issuer: AUTH, authorization_endpoint: `${AUTH}/connect/authorize`,
  token_endpoint: `${AUTH}/connect/token`, jwks_uri: `${AUTH}/.well-known/jwks`,
};

/** Runs one refresh through the real entry point; returns { callerError, unhandled }. */
async function refreshWith(tokenEndpoint, { failStoreGet = false } = {}) {
  const realFetch = globalThis.fetch;
  globalThis.fetch = async (url, init) => {
    if (String(url).endsWith('/.well-known/openid-configuration'))
      return new Response(JSON.stringify(discovery), { status: 200, headers: { 'content-type': 'application/json' } });
    return tokenEndpoint(url, init);
  };
  const unhandled = [];
  const onUnhandled = (reason) => unhandled.push(reason);
  process.on('unhandledRejection', onUnhandled);
  try {
    const store = new MemorySessionStore();
    const s = stale();
    await store.set(s);
    if (failStoreGet) store.get = async () => { throw new Error('store down'); };
    const oidc = new OidcClient(AUTH);
    const coordinator = new RefreshCoordinator(tenantResolver, () => oidc, store, options);

    // The caller handles the rejection exactly as an application would.
    let callerError = null;
    try { await coordinator.ensureFresh(s); } catch (e) { callerError = e; }

    // unhandledRejection is emitted after the microtask queue drains; give it two turns.
    await new Promise((r) => setImmediate(r));
    await new Promise((r) => setImmediate(r));
    return { callerError, unhandled };
  } finally {
    process.off('unhandledRejection', onUnhandled);
    globalThis.fetch = realFetch;
  }
}

test('network failure (fetch rejects TypeError): caller sees the error, no unhandled rejection', async () => {
  const { callerError, unhandled } = await refreshWith(async () => { throw new TypeError('fetch failed'); });
  assert.ok(callerError?.cause instanceof TypeError, 'caller must still receive the rejection');
  assert.deepEqual(unhandled.map((e) => e.message), [], 'unhandledRejection raised');
});

test('200 with a non-JSON body: caller sees the error, no unhandled rejection', async () => {
  const { callerError, unhandled } = await refreshWith(async () => new Response('<html>gateway</html>', { status: 200 }));
  assert.ok(callerError?.cause instanceof SyntaxError, 'caller must still receive the rejection');
  assert.deepEqual(unhandled.map((e) => e.message), [], 'unhandledRejection raised');
});

test('session store failure: caller sees the error, no unhandled rejection', async () => {
  const ok = async () => new Response(JSON.stringify({ access_token: 'new', expires_in: 3600 }), { status: 200 });
  const { callerError, unhandled } = await refreshWith(ok, { failStoreGet: true });
  assert.equal(callerError?.message, 'store down', 'caller must still receive the rejection');
  assert.deepEqual(unhandled.map((e) => e.message), [], 'unhandledRejection raised');
});

test('CONTROL: BffTokenError (token endpoint answers 400) resolves null and raises nothing', async () => {
  const { callerError, unhandled } = await refreshWith(async () => new Response('{"error":"invalid_grant"}', { status: 400 }));
  assert.equal(callerError, null);
  assert.deepEqual(unhandled.map((e) => e.message), []);
});
