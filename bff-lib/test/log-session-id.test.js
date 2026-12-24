// The session id is the session cookie's value, so nothing the library logs may carry it. The fake store's errors name
// the key they were given, in their text and their properties, as a Redis client's can.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { inspect } from 'node:util';

import { buildDeps } from '../dist/core.js';

const AUTH = 'https://auth.example';
const ID = 'q3Jx0b7mTnYw5cVf8sKd2hLp9aZe4uRgXoCiB1yNtMs';
const json = (body, status = 200) => new Response(JSON.stringify(body), { status });
const session = () => ({
  sessionId: ID, subject: 'u1', idToken: 'id', accessToken: 'at1', refreshToken: 'rt1',
  accessTokenExpiresAt: Date.now() + 30_000, expiresAt: Date.now() + 3600_000, claims: {},
});

/** An error as a store's client raises it: the command in the message and, again, in a property. */
const storeError = (command, key) =>
  Object.assign(new Error(`${command} ${key} timed out`), { command: { name: command, args: [key] } });

function store({ failWrites = false, failLock = false } = {}) {
  let row = session();
  return {
    get: async () => row && structuredClone(row),
    set: async (s) => { if (failWrites) throw storeError('set', `sess:${s.sessionId}`); row = s; },
    remove: async () => { row = null; },
    ...(failLock && {
      acquireRefreshLock: async (id) => { throw storeError('set', `lock:${id}`); },
      releaseRefreshLock: async () => {},
    }),
  };
}

test('nothing logged carries the session id', async () => {
  const written = [];
  const real = { fetch: globalThis.fetch, ...console };
  for (const level of ['error', 'warn', 'info', 'log', 'debug'])
    console[level] = (...args) => written.push(args.map((a) => (typeof a === 'string' ? a : inspect(a, { depth: Infinity }))).join(' '));

  let token = () => json({ access_token: 'at2', refresh_token: 'rt2', expires_in: 3600 });
  let down = false;
  globalThis.fetch = async (url) => {
    if (String(url).endsWith('/openid-configuration'))
      return json({ issuer: AUTH, authorization_endpoint: `${AUTH}/a`, token_endpoint: `${AUTH}/token`, jwks_uri: `${AUTH}/jwks`, revocation_endpoint: `${AUTH}/revoke` });
    if (down) throw new TypeError('fetch failed');
    return token();
  };

  const run = async (sessionStore, what) => {
    const d = buildDeps({ authority: AUTH, clientId: 'c', clientSecret: 's', cookieSecret: 'x'.repeat(32), sessionStore });
    await what(d, await d.tenants.resolve());
  };
  const refresh = (d) => d.refresher.ensureFresh(session());
  const signOut = (d, tenant) => d.refresher.endSession(session(), tenant);

  try {
    await run(store(), refresh);
    token = () => json({ error: 'invalid_grant' }, 400);
    await run(store(), refresh);
    token = () => json({}, 503);
    await run(store(), refresh);
    token = () => json({ access_token: 'at2', refresh_token: 'rt2', expires_in: 3600 });
    await run(store({ failWrites: true }), refresh);
    down = true;
    await run(store({ failLock: true }), signOut);
  } finally {
    globalThis.fetch = real.fetch;
    Object.assign(console, { error: real.error, warn: real.warn, info: real.info, log: real.log, debug: real.debug });
  }

  const leaks = written.filter((line) => line.includes(ID)).map((line) => line.split('\n')[0]);
  assert.deepEqual(leaks, []);
  // What the store said is still there to read.
  for (const text of ['could not be written', 'sess:[session id] timed out', 'lock could not be taken', 'lock:[session id] timed out'])
    assert.ok(written.some((line) => line.includes(text)), `nothing logged says "${text}"`);
});
