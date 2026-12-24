// A plaintext revocation_endpoint under an https authority is left unused; the rest of the document stands.
import { test } from 'node:test';
import assert from 'node:assert/strict';

import { OidcClient } from '../dist/oidc.js';

const AUTH = 'https://auth.example';
const DISCOVERY = {
  issuer: AUTH, authorization_endpoint: `${AUTH}/connect/authorize`, token_endpoint: `${AUTH}/connect/token`,
  jwks_uri: `${AUTH}/.well-known/jwks`, revocation_endpoint: 'http://auth.example/revoke',
};

test('only the plaintext revocation endpoint is dropped, with one warning naming it', async () => {
  const real = { fetch: globalThis.fetch, warn: console.warn };
  const posts = [];
  const warnings = [];
  console.warn = (...args) => warnings.push(args.join(' '));
  globalThis.fetch = async (url, init) => {
    if (init?.method === 'POST') posts.push(String(url));
    const body = String(url).endsWith('/openid-configuration') ? DISCOVERY : { access_token: 'at2', expires_in: 3600 };
    return new Response(JSON.stringify(body));
  };
  try {
    const oidc = new OidcClient(AUTH);
    assert.equal(await oidc.authorizationEndpoint(), `${AUTH}/connect/authorize`);
    assert.equal((await oidc.refresh('c', 's', 'rt')).accessToken, 'at2');
    await oidc.revoke('c', 's', 'rt');

    assert.deepEqual(posts, [`${AUTH}/connect/token`], 'no token may be sent to the plaintext endpoint');
    assert.equal(warnings.length, 1);
    assert.match(warnings[0], /revocation_endpoint/);
    assert.match(warnings[0], /http:\/\/auth\.example\/revoke/);
  } finally {
    globalThis.fetch = real.fetch;
    console.warn = real.warn;
  }
});
