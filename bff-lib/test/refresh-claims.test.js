// A session's claims follow the refreshed id_token, which is checked the way Authagonal.Bff checks it.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import { SignJWT, UnsecuredJWT, exportJWK, generateKeyPair } from 'jose';

import { RefreshCoordinator } from '../dist/refresh.js';
import { OidcClient } from '../dist/oidc.js';
import { MemorySessionStore } from '../dist/session.js';

let server, base, keys, otherKeys;
let idToken;
let jwksAnswers = true;

before(async () => {
  keys = await generateKeyPair('RS256');
  otherKeys = await generateKeyPair('RS256');
  const jwk = { ...(await exportJWK(keys.publicKey)), kid: 'k1', use: 'sig', alg: 'RS256' };
  server = http.createServer((req, res) => {
    const reply = (body) => { res.writeHead(200, { 'content-type': 'application/json' }); res.end(JSON.stringify(body)); };
    if (req.url === '/.well-known/openid-configuration')
      return reply({ issuer: base, authorization_endpoint: `${base}/authorize`, token_endpoint: `${base}/token`, jwks_uri: `${base}/jwks` });
    if (req.url === '/jwks') return jwksAnswers ? reply({ keys: [jwk] }) : undefined;
    reply({ access_token: 'at2', refresh_token: 'rt2', expires_in: 3600, ...(idToken ? { id_token: idToken } : {}) });
  });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  base = `http://127.0.0.1:${server.address().port}`;
});

after(() => { server.closeAllConnections(); server.close(); });

const now = () => Math.floor(Date.now() / 1000);

/** A refreshed id_token; `change` overrides claims, and a claim set to undefined is left out. */
function sign(change = {}, key = keys.privateKey, alg = 'RS256') {
  const claims = { iss: base, aud: 'c', sub: 'u1', iat: now(), exp: now() + 3600, roles: ['ca:admin', 'ca:tier2'], ...change };
  return new SignJWT(JSON.parse(JSON.stringify(claims))).setProtectedHeader({ alg, kid: 'k1' }).sign(key);
}

const held = () => ({ sub: 'u1', roles: 'ca:admin' });

async function refresh() {
  const store = new MemorySessionStore();
  const session = {
    sessionId: 's1', subject: 'u1', idToken: 'id', accessToken: 'at', refreshToken: 'rt',
    accessTokenExpiresAt: Date.now() + 30_000, expiresAt: Date.now() + 3600_000, claims: held(),
  };
  await store.set(session);
  const oidc = new OidcClient(base);
  const coordinator = new RefreshCoordinator(
    { resolve: async () => ({ authority: base, clientId: 'c', clientSecret: 's' }) },
    () => oidc, store, { refreshThresholdSeconds: 60 });
  return { fresh: await coordinator.ensureFresh(session), stored: await store.get('s1') };
}

test('a role granted since login arrives with the refresh', async () => {
  idToken = await sign({ email: 'sam@example' });
  const { fresh, stored } = await refresh();
  assert.equal(fresh.claims.roles, 'ca:admin ca:tier2');
  assert.equal(fresh.claims.email, 'sam@example');
  assert.equal(stored.claims.roles, 'ca:admin ca:tier2');
});

test('a token that expired within the allowed clock skew is still read', async () => {
  idToken = await sign({ exp: now() - 60 });
  assert.equal((await refresh()).stored.claims.roles, 'ca:admin ca:tier2');
});

const refused = {
  'another subject': () => sign({ sub: 'u2' }),
  'no subject': () => sign({ sub: undefined }),
  'another audience': () => sign({ aud: 'someone-else' }),
  'another issuer': () => sign({ iss: 'https://evil.example' }),
  'an expiry past the skew': () => sign({ exp: now() - 600 }),
  'no expiry': () => sign({ exp: undefined }),
  'a not-before still ahead': () => sign({ nbf: now() + 600 }),
  'a not-before after its expiry': () => sign({ nbf: now() + 100, exp: now() - 100 }),
  'a signature from another key': () => sign({}, otherKeys.privateKey),
  'a symmetric algorithm': () => sign({}, new TextEncoder().encode('x'.repeat(32)), 'HS256'),
  'no signature': async () => new UnsecuredJWT({ iss: base, aud: 'c', sub: 'u1', exp: now() + 60, roles: ['x'] }).encode(),
  'something that is not a JWT': async () => 'not-a-token',
};

for (const [name, make] of Object.entries(refused)) {
  test(`an id_token with ${name} changes no claim and keeps the rotated token`, async () => {
    idToken = await make();
    const { fresh, stored } = await refresh();
    assert.deepEqual(fresh.claims, held());
    assert.deepEqual(stored.claims, held());
    assert.equal(stored.accessToken, 'at2');
    assert.equal(stored.refreshToken, 'rt2');
  });
}

test('signing keys that cannot be fetched cost the claims, not the rotated token, and not for long', async () => {
  idToken = await sign();
  const saved = RefreshCoordinator.CLAIMS_TIMEOUT_MS;
  RefreshCoordinator.CLAIMS_TIMEOUT_MS = 100;
  jwksAnswers = false;
  try {
    const started = performance.now();
    const { stored } = await refresh();
    assert.ok(performance.now() - started < 3_000);
    assert.deepEqual(stored.claims, held());
    assert.equal(stored.refreshToken, 'rt2');
  } finally { jwksAnswers = true; RefreshCoordinator.CLAIMS_TIMEOUT_MS = saved; }
});

test('a refresh that returns no id_token leaves the claims alone', async () => {
  idToken = undefined;
  assert.deepEqual((await refresh()).stored.claims, held());
});

test('claim values are written as Authagonal.Bff writes them', async () => {
  idToken = await sign({
    iss: base, roles: ['a', 'b'], empty: [], flag: true, off: false, n: 42, d: 1.5, nil: null, s: '',
    obj: { k: 'v' }, mixed: ['a', 1, true, null, { k: 1 }, ['z']],
  });
  const claims = (await refresh()).stored.claims;
  assert.deepEqual(claims, {
    sub: 'u1', roles: 'a b', flag: 'true', off: 'false', n: '42', d: '1.5', nil: '', s: '',
    obj: '{"k":"v"}', mixed: 'a 1 true  {"k":1} ["z"]',
  });
});
