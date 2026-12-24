// A host whose clock is a little behind the provider's still accepts the provider's tokens, as Authagonal.Bff does.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import { SignJWT, exportJWK, generateKeyPair } from 'jose';

import { OidcClient } from '../dist/oidc.js';

let server, base, keys;

before(async () => {
  keys = await generateKeyPair('RS256');
  const jwk = { ...(await exportJWK(keys.publicKey)), kid: 'k1', use: 'sig', alg: 'RS256' };
  server = http.createServer((req, res) => {
    const reply = (body) => { res.writeHead(200, { 'content-type': 'application/json' }); res.end(JSON.stringify(body)); };
    if (req.url === '/jwks') return reply({ keys: [jwk] });
    reply({ issuer: base, authorization_endpoint: `${base}/authorize`, token_endpoint: `${base}/token`, jwks_uri: `${base}/jwks` });
  });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  base = `http://127.0.0.1:${server.address().port}`;
});

after(() => { server.closeAllConnections(); server.close(); });

/** The provider's clock, `ahead` seconds ahead of this host's. */
const at = (ahead) => Math.floor(Date.now() / 1000) + ahead;

const sign = (claims) => new SignJWT(JSON.parse(JSON.stringify({ iss: base, aud: 'c', sub: 'u1', ...claims })))
  .setProtectedHeader({ alg: 'RS256', kid: 'k1' }).sign(keys.privateKey);

// The time claims Authagonal puts on each: an id_token, and a logout token that expires two minutes after issue.
const idToken = (issued, change = {}) => sign({ iat: issued, nbf: issued, exp: issued + 300, ...change });
const logoutToken = (issued, change = {}) => sign({ iat: issued, nbf: issued, exp: issued + 120, ...change });

const login = async (token) => new OidcClient(base).verifyIdToken(await token, 'c');
const logout = async (token) => new OidcClient(base).verifyLogoutToken(await token, 'c');

test('login accepts an id_token issued a few seconds ahead of this clock', async () => {
  assert.equal((await login(idToken(at(5)))).sub, 'u1');
});

test('login allows five minutes of clock skew on expiry, and no more', async () => {
  assert.equal((await login(idToken(at(-360)))).sub, 'u1');
  await assert.rejects(login(idToken(at(-960))), /"exp"/);
});

test('login refuses an id_token with no expiry', async () => {
  await assert.rejects(login(idToken(at(0), { exp: undefined })), /"exp"/);
});

test('login refuses an id_token not yet valid past the skew', async () => {
  await assert.rejects(login(idToken(at(600))), /"nbf"/);
});

test('a logout token issued a few seconds ahead of this clock is accepted', async () => {
  assert.equal((await logout(logoutToken(at(5)))).sub, 'u1');
});

test('a logout token is accepted for five minutes after issue, and no longer', async () => {
  assert.equal((await logout(logoutToken(at(-290)))).sub, 'u1');
  await assert.rejects(logout(logoutToken(at(-310))), /freshness window/);
  await assert.rejects(logout(sign({ iat: at(-310), exp: at(3600) })), /freshness window/);
});
