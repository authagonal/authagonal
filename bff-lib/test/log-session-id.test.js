// The session id is the session cookie's value, so nothing the library logs may carry it. The fake store's errors name
// the key they were given, in their text and their properties, as a Redis client's can.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { inspect } from 'node:util';

import { authorizeProxy, buildDeps, routeBff } from '../dist/core.js';
import { BffRefreshUnavailableError } from '../dist/refresh.js';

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

test('a store error at sign-out is thrown and logged without the session id', async () => {
  const written = [];
  const real = { ...console };
  for (const level of ['warn', 'info'])
    console[level] = (...args) => written.push(args.map((a) => (typeof a === 'string' ? a : inspect(a, { depth: Infinity }))).join(' '));
  const failing = (command) => async (id) => { throw storeError(command, `sess:${id}`); };
  const deps = (sessionStore) =>
    buildDeps({ authority: AUTH, clientId: 'c', clientSecret: 's', cookieSecret: 'x'.repeat(32), sessionStore });
  const logout = {
    method: 'GET', path: '/bff/logout', query: new URLSearchParams(),
    getHeader: () => undefined, getCookie: () => ID, deleteCookie: () => assert.fail('the cookie is kept'), setHeader: () => {},
  };

  const thrown = [];
  try {
    const cases = [
      // the endpoint's own read, then the sign-out's read and its removal
      async () => routeBff(logout, deps({ ...store(), get: failing('get') })),
      async () => { const d = deps({ ...store(), get: failing('get') }); await d.refresher.endSession(session(), null); },
      async () => { const d = deps({ ...store(), remove: failing('del') }); await d.refresher.endSession(session(), null); },
    ];
    for (const run of cases) await assert.rejects(run, (e) => { thrown.push(e); return true; });
  } finally {
    Object.assign(console, { warn: real.warn, info: real.info });
  }

  for (const [i, command] of ['get', 'get', 'del'].entries()) {
    const seen = inspect(thrown[i], { depth: Infinity });
    assert.ok(!seen.includes(ID), `error ${i} carries the session id`);
    assert.match(seen, new RegExp(`${command} sess:\\[session id\\] timed out`));
  }
  assert.equal(written.length, 3);
  assert.deepEqual(written.filter((line) => line.includes(ID)), []);
});

const newDeps = (sessionStore) =>
  buildDeps({ authority: AUTH, clientId: 'c', clientSecret: 's', cookieSecret: 'x'.repeat(32), sessionStore });
const request = (path) => ({
  method: 'GET', path, query: new URLSearchParams(), origin: 'https://app.test',
  getHeader: () => '1', getCookie: () => ID, deleteCookie: () => {}, setCookie: () => {}, setHeader: () => {},
  json: () => {}, text: () => {}, redirect: () => {},
});

/** Runs `what` and returns what it threw and what was logged meanwhile. */
async function failure(what) {
  const written = [];
  const real = { ...console };
  for (const level of ['error', 'warn', 'info', 'log', 'debug']) console[level] = (...args) => written.push(args);
  let thrown;
  try {
    await assert.rejects(what, (e) => { thrown = e; return true; });
  } finally {
    Object.assign(console, { error: real.error, warn: real.warn, info: real.info, log: real.log, debug: real.debug });
  }
  return { thrown, written };
}

function assertNamedByReference(error, command) {
  const seen = inspect(error, { depth: Infinity });
  assert.ok(!seen.includes(ID), 'the error carries the session id');
  assert.match(seen, new RegExp(`${command} \\w+:\\[session id\\] timed out`));
}

const fails = (command, prefix = 'sess') => async (id) => { throw storeError(command, `${prefix}:${id}`); };
const locked = { acquireRefreshLock: async () => false, releaseRefreshLock: async () => {} };
/** A store whose first read answers and whose later ones fail. */
const thenFails = () => {
  let reads = 0;
  return async (id) => { if (reads++) throw storeError('get', `sess:${id}`); return session(); };
};

const requests = [
  ['/bff/user', 'get', (d) => routeBff(request('/bff/user'), d), () => ({ get: fails('get') })],
  ['the proxy', 'get', (d) => authorizeProxy(request('/bff/api/x'), d), () => ({ get: fails('get') })],
  ["the refresh's read", 'get', (d) => d.refresher.ensureFresh(session()), () => ({ get: fails('get') })],
  ['the read while another holds the lock', 'get', (d) => d.refresher.ensureFresh(session()),
    () => ({ ...locked, get: fails('get') })],
  ['the lock', 'set', (d) => d.refresher.ensureFresh(session()),
    () => ({ ...locked, acquireRefreshLock: fails('set', 'lock') })],
  ['the removal of an expired session', 'del', (d) => d.refresher.ensureFresh({ ...session(), expiresAt: 0 }),
    () => ({ remove: fails('del') })],
  ["a request's refresh", 'get', (d) => routeBff(request('/bff/user'), d), () => ({ get: thenFails() })],
];

for (const [name, command, run, faults] of requests) {
  test(`a store error at ${name} is thrown on without the session id`, async () => {
    const { thrown, written } = await failure(() => run(newDeps({ ...store(), ...faults() })));
    assertNamedByReference(thrown, command);
    assert.deepEqual(written, []); // the library adds no line of its own
  });
}

test('a store error at login is thrown on without the new session id', async () => {
  let id;
  const d = newDeps({ ...store(), set: async (s) => { id = s.sessionId; throw storeError('set', `sess:${s.sessionId}`); } });
  d.oidcFor = () => ({
    exchangeCode: async () => ({ accessToken: 'at', refreshToken: 'rt', idToken: 'id', expiresIn: 3600 }),
    verifyIdToken: async () => ({ sub: 'u1', nonce: 'nonce-1' }),
  });
  const correlation = await d.protector.protect(
    JSON.stringify({ state: 'state-1', verifier: 'v', nonce: 'nonce-1', returnUrl: '/' }), 'agbff-correlation-v1');
  const callback = {
    ...request(d.o.callbackPath), getCookie: () => correlation,
    query: new URLSearchParams({ state: 'state-1', code: 'code-1' }),
  };

  const { thrown } = await failure(() => routeBff(callback, d));

  const seen = inspect(thrown, { depth: Infinity });
  assert.ok(!seen.includes(id), 'the error carries the session id');
  assert.match(seen, /set sess:\[session id\] timed out/);
});

test('a store error keeps its name and code, unless they carry the session id', async () => {
  const thrownFor = async (props) => {
    const get = async (id) => { throw Object.assign(new Error(`get sess:${id} timed out`), props); };
    return (await failure(() => routeBff(request('/bff/user'), newDeps({ ...store(), get })))).thrown;
  };

  const named = await thrownFor({ name: 'StoreTimeoutError', code: 'ETIMEDOUT', key: `sess:${ID}` });
  assert.equal(named.name, 'StoreTimeoutError');
  assert.equal(named.code, 'ETIMEDOUT');
  assert.equal(named.message, 'get sess:[session id] timed out');
  assert.equal(named.key, undefined);

  assert.equal((await thrownFor({ code: 42 })).code, 42);

  const carrying = await thrownFor({ name: `Error at ${ID}`, code: `E:${ID}` });
  assert.equal(carrying.name, 'Error');
  assert.equal(carrying.code, undefined);
  assert.equal((await thrownFor({ code: { key: ID } })).code, undefined);
});

test("a cancellation that does not name the session, and the library's own error, pass through untouched", async () => {
  for (const error of [
    new DOMException('the read was aborted', 'AbortError'),
    new DOMException('the read timed out', 'TimeoutError'),
    Object.assign(new Error('the read was aborted'), { name: 'AbortError' }),
    new BffRefreshUnavailableError(5),
  ]) {
    const get = async () => { throw error; };
    const { thrown } = await failure(() => routeBff(request('/bff/user'), newDeps({ ...store(), get })));
    assert.equal(thrown, error);
  }
});

const readError = async (error, id = ID) => {
  const get = async () => { throw error; };
  const ctx = { ...request('/bff/user'), getCookie: () => id };
  return (await failure(() => routeBff(ctx, newDeps({ ...store(), get })))).thrown;
};

test('a cancellation that names the session keeps its name and loses the id', async () => {
  const cancelled = [
    // as a Redis client's: the key only in the command's arguments
    Object.assign(new Error('the command was aborted'), { name: 'AbortError', command: { args: [`sess:${ID}`] } }),
    Object.assign(new Error('the command was aborted'), { name: 'AbortError', cause: new Error(`get sess:${ID}`) }),
    new DOMException(`get sess:${ID} aborted`, 'AbortError'),
    new DOMException(`get sess:${ID} timed out`, 'TimeoutError'),
  ];
  for (const error of cancelled) {
    const thrown = await readError(error);
    assert.notEqual(thrown, error);
    assert.equal(thrown.name, error.name);
    assert.equal(thrown instanceof DOMException, error instanceof DOMException);
    assert.ok(!inspect(thrown, { depth: Infinity }).includes(ID), `${error.name} carries the session id`);
  }
});

test("a store's AggregateError keeps its inner errors, without the session id", async () => {
  const error = new AggregateError(
    [storeError('get', `sess:${ID}`), Object.assign(new Error('connect ECONNREFUSED'), { code: 'ECONNREFUSED' })],
    'every node failed');

  const thrown = await readError(error);

  assert.ok(thrown instanceof AggregateError);
  assert.equal(thrown.message, 'every node failed');
  assert.deepEqual(thrown.errors.map((e) => e.message), ['get sess:[session id] timed out', 'connect ECONNREFUSED']);
  assert.equal(thrown.errors[1].code, 'ECONNREFUSED');
  assert.ok(!inspect(thrown, { depth: Infinity }).includes(ID), 'the error carries the session id');
  // and they are in the text a log gets
  assert.match(thrown.stack, /get sess:\[session id\] timed out/);
});

test('a session id shorter than 16 characters is not replaced', async () => {
  for (const id of ['e', '123456789012345'])
    assert.equal((await readError(new Error(`the store timed out on ${id}`), id)).message, `the store timed out on ${id}`);
  assert.equal((await readError(new Error('get 1234567890123456'), '1234567890123456')).message, 'get [session id]');
});

/** A back-channel logout whose store fails with `error`; returns what is thrown. */
async function backChannelFailure(claim, error) {
  const fail = async () => { throw error; };
  const d = newDeps({ ...store(), removeBySid: fail, removeBySubject: fail });
  d.oidcFor = () => ({
    verifyLogoutToken: async () => ({
      [claim]: 's-1', events: { 'http://schemas.openid.net/event/backchannel-logout': {} },
    }),
  });
  const part = (o) => Buffer.from(JSON.stringify(o)).toString('base64url');
  const ctx = {
    ...request('/bff/backchannel-logout'), method: 'POST',
    readForm: async () => new URLSearchParams({ logout_token: `${part({ alg: 'none' })}.${part({ iss: AUTH })}.` }),
  };
  return (await failure(() => routeBff(ctx, d))).thrown;
}

// The session a back-channel logout meets is not the request's, so no text of the store's error can be trusted.
const OTHER_ID = 'Zt5Lm8QwE2rY7uIoP4aSdF6gHjK1lZxC9vBnM3qWeRt';

for (const claim of ['sid', 'sub']) {
  test(`a store error at back-channel logout by ${claim} passes none of its text on`, async () => {
    class StoreTimeout extends Error {}
    const error = Object.assign(new StoreTimeout(`del sess:${OTHER_ID} timed out`),
      { name: `at ${OTHER_ID}`, code: OTHER_ID, command: { args: [OTHER_ID] }, cause: new Error(OTHER_ID) });

    const thrown = await backChannelFailure(claim, error);

    assert.ok(!inspect(thrown, { depth: Infinity, showHidden: true }).includes(OTHER_ID), 'the error carries an id');
    assert.match(thrown.message, /StoreTimeout/);
  });
}

test('a cancelled back-channel logout stays a cancellation', async () => {
  for (const name of ['AbortError', 'TimeoutError']) {
    const thrown = await backChannelFailure('sid', new DOMException(`del sess:${OTHER_ID} stopped`, name));
    assert.equal(thrown.name, name);
    assert.ok(!inspect(thrown, { depth: Infinity, showHidden: true }).includes(OTHER_ID), 'the error carries an id');
  }
});
