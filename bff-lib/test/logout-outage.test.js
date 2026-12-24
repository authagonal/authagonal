// A sign-out always ends the session here, whatever the identity provider does.
import { test } from 'node:test';
import assert from 'node:assert/strict';

import { OidcClient } from '../dist/oidc.js';
import { MemorySessionStore } from '../dist/session.js';
import { createBffRoute } from '../dist/next.js';

const AUTH = 'https://auth.example';
const DISCOVERY = {
  issuer: AUTH, authorization_endpoint: `${AUTH}/connect/authorize`, token_endpoint: `${AUTH}/connect/token`,
  jwks_uri: `${AUTH}/.well-known/jwks`, revocation_endpoint: `${AUTH}/connect/revoke`,
  end_session_endpoint: `${AUTH}/connect/endsession`,
};
const json = (body, status = 200) => new Response(JSON.stringify(body), { status });
/** Never answers; ends only when the caller's signal does. The timer holds the event loop open as a real request's
 * socket would (`AbortSignal.timeout` alone does not), and ends a request that carries no signal. */
const hang = (init) => new Promise((_, reject) => {
  const socket = setTimeout(() => reject(new Error('the request was never aborted')), 10_000);
  init?.signal?.addEventListener('abort', () => { clearTimeout(socket); reject(init.signal.reason); });
});

async function signOut(idp, extra = {}) {
  const real = globalThis.fetch;
  globalThis.fetch = idp;
  const store = new MemorySessionStore();
  await store.set({
    sessionId: 's1', subject: 'u1', idToken: 'id', accessToken: 'at', refreshToken: 'refresh-token-7Hq2',
    accessTokenExpiresAt: Date.now() + 3600_000, expiresAt: Date.now() + 3600_000, claims: {},
  });
  const route = createBffRoute({
    authority: AUTH, clientId: 'c', clientSecret: 's', cookieSecret: 'x'.repeat(32), sessionStore: store, ...extra,
  });
  try {
    const started = performance.now();
    const res = await route.POST(new Request('http://app.test/bff/logout', {
      method: 'POST', headers: { 'x-authagonal-bff': '1', cookie: '__Host-agbff=s1' },
    }));
    return { res, store, took: performance.now() - started };
  } finally { globalThis.fetch = real; }
}

/** The discovery and revocation limits, shortened so a hang ends within the test. */
async function quickly(run) {
  const saved = [OidcClient.DISCOVERY_TIMEOUT_MS, OidcClient.REVOKE_TIMEOUT_MS];
  OidcClient.DISCOVERY_TIMEOUT_MS = 300;
  OidcClient.REVOKE_TIMEOUT_MS = 100;
  try { return await run(); } finally {
    [OidcClient.DISCOVERY_TIMEOUT_MS, OidcClient.REVOKE_TIMEOUT_MS] = saved;
  }
}

async function assertSignedOut({ res, store }) {
  assert.equal(await store.get('s1'), null);
  assert.match(res.headers.get('set-cookie') ?? '', /__Host-agbff=;.*Max-Age=0|__Host-agbff=;.*1970/);
}

for (const [name, discovery] of [
  ['unreachable', () => { throw new TypeError('fetch failed'); }],
  ['answering 503', () => json({}, 503)],
  ['not answering', (init) => hang(init)],
]) {
  test(`discovery ${name} with nothing cached: signed out, and answered as for a provider without end_session`, async () => {
    await quickly(async () => {
      const idp = async (_url, init) => discovery(init);
      const plain = await signOut(idp);
      await assertSignedOut(plain);
      assert.equal(plain.res.status, 200);

      const redirected = await signOut(idp, { postLogoutRedirectUri: 'https://app.test/bye' });
      await assertSignedOut(redirected);
      assert.equal(redirected.res.headers.get('location'), 'https://app.test/bye');
    });
  });
}

test('a revocation that never answers is given up on, and the sign-out completes', async () => {
  let signal;
  const out = await signOut(async (url, init) => {
    if (String(url).endsWith('/openid-configuration')) return json(DISCOVERY);
    signal = init.signal;
    return hang(init);
  });
  await assertSignedOut(out);
  assert.match(out.res.headers.get('location'), /\/connect\/endsession\?/);
  assert.ok(out.took < 5_000, `sign-out took ${out.took} ms`);
  assert.ok(signal, 'the revocation request carries no timeout');
});

test('a revocation that fails outright does not stop the sign-out', async () => {
  const out = await signOut(async (url) => {
    if (String(url).endsWith('/openid-configuration')) return json(DISCOVERY);
    throw new TypeError('fetch failed');
  });
  await assertSignedOut(out);
  assert.match(out.res.headers.get('location'), /\/connect\/endsession\?/);
});

/** Signs out with a revocation endpoint that answers `answers` in turn: a status, or `null` for no answer. */
async function revoking(answers) {
  const real = console.warn;
  const warnings = [];
  const posts = [];
  console.warn = (...args) => warnings.push(args.map(String).join(' '));
  try {
    const out = await signOut(async (url, init) => {
      if (String(url).endsWith('/openid-configuration')) return json(DISCOVERY);
      posts.push(String(url));
      const status = answers[posts.length - 1];
      return status === null ? hang(init) : json({}, status);
    });
    await assertSignedOut(out);
    return { posts: posts.length, warnings: warnings.filter((w) => w.includes('revocation failed')), took: out.took };
  } finally { console.warn = real; }
}

for (const [name, answers, posts, warnings] of [
  ['answered 200 is not sent again', [200], 1, 0],
  ['answered 503 is tried once more', [503, 200], 2, 0],
  ['answered 5xx twice is logged without the token', [500, 503], 2, 1],
  ['never answered is tried once more, then logged', [null, null], 2, 1],
]) {
  test(`a revocation ${name}`, async () => {
    await quickly(async () => {
      const out = await revoking(answers);
      assert.equal(out.posts, posts);
      assert.equal(out.warnings.length, warnings);
      assert.doesNotMatch(out.warnings.join('\n'), /refresh-token-7Hq2/);
    });
  });
}

test('the sign-out waits two seconds for a revocation, and not for its second attempt', async () => {
  const out = await revoking([null, null]);
  assert.ok(out.took < 4_000, `sign-out took ${out.took} ms`);
});
