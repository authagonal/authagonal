// Between redeeming a refresh token and storing what it returned: the store may fail, the user may sign out, the
// token endpoint may not answer. None of those may lose the new token or bring the session back.
import { test } from 'node:test';
import assert from 'node:assert/strict';

import { BffRefreshUnavailableError, RefreshCoordinator } from '../dist/refresh.js';
import { BffTokenError, OidcClient } from '../dist/oidc.js';

const AUTH = 'https://auth.example';
const tenant = { authority: AUTH, clientId: 'c', clientSecret: 's' };
const tenants = { resolve: async () => tenant };
const options = { refreshThresholdSeconds: 60, sessionLifetimeSeconds: 8 * 3600 };
const seed = (id = 's1') => ({
  sessionId: id, tenantKey: 't', sid: 'sid', subject: 'u1', idToken: 'id', accessToken: 'at1', refreshToken: 'rt1',
  accessTokenExpiresAt: Date.now() + 30_000, expiresAt: Date.now() + 3600_000, claims: { role: 'admin' },
});

/** Hands out copies, as a store over a cache does. `broken` fails every write. */
function memory() {
  const rows = new Map();
  const store = {
    broken: false,
    failedWrites: 0,
    get: async (id) => (rows.has(id) ? structuredClone(rows.get(id)) : null),
    set: async (s) => {
      if (store.broken) { store.failedWrites++; throw new Error('store down'); }
      rows.set(s.sessionId, structuredClone(s));
    },
    remove: async (id) => { rows.delete(id); },
  };
  return store;
}

/** Strict rotation: rtN is good once. With `hold`, a redemption waits for release(). */
function idp({ hold = false, expiresIn = 3600 } = {}) {
  let issued = 1;
  let release;
  let entered;
  const gate = new Promise((r) => { release = r; });
  const fake = {
    presented: [],
    revoked: [],
    entered: new Promise((r) => { entered = r; }),
    release: () => release(),
    async refresh(_id, _secret, refreshToken) {
      const spent = fake.presented.includes(refreshToken);
      fake.presented.push(refreshToken);
      entered();
      if (hold) await gate;
      assert.ok(!spent, `replayed ${refreshToken}`);
      issued++;
      return { accessToken: `at${issued}`, refreshToken: `rt${issued}`, expiresIn };
    },
    async revoke(_id, _secret, refreshToken) { fake.revoked.push(refreshToken); },
  };
  return fake;
}

const coordinator = (store, oidc) => new RefreshCoordinator(tenants, () => oidc, store, options);

async function seeded(store, id) {
  const s = seed(id);
  await store.set(s);
  return s;
}

async function until(condition) {
  const deadline = Date.now() + 5_000;
  while (!(await condition())) {
    assert.ok(Date.now() < deadline, 'condition not met in time');
    await new Promise((r) => setTimeout(r, 10));
  }
}

/** Runs `body` with private limits of RefreshCoordinator replaced. */
async function withLimits(limits, body) {
  const before = Object.fromEntries(Object.keys(limits).map((k) => [k, RefreshCoordinator[k]]));
  Object.assign(RefreshCoordinator, limits);
  try { await body(); } finally { Object.assign(RefreshCoordinator, before); }
}

test('everything done under the refresh lock fits inside it', () => {
  const c = RefreshCoordinator;
  const worst = c.PREPARE_TIMEOUT_MS + c.REDEMPTION_TIMEOUT_MS + c.CLAIMS_TIMEOUT_MS + c.SAVE_TIMEOUT_MS * (c.SAVE_BACKOFF_MS.length + 1)
    + c.SAVE_BACKOFF_MS.reduce((a, b) => a + b, 0) + c.REVOKE_TIMEOUT_MS;
  assert.equal(c.REDEMPTION_TIMEOUT_MS, 60_000);
  assert.ok(worst < c.LOCK_TTL_MS, `${worst} ms does not fit in ${c.LOCK_TTL_MS} ms`);
});

test('a token call that is not answered is given up on, even by a client that ignores the signal', async () => {
  await withLimits({ CALLER_WAIT_MS: 20, REDEMPTION_TIMEOUT_MS: 200 }, async () => {
    const store = memory();
    let signal;
    const silent = { refresh: (_i, _s, _r, given) => { signal = given; return new Promise(() => {}); } };
    const c = coordinator(store, silent);
    const result = await c.ensureFresh(await seeded(store));
    assert.equal(result?.accessToken, 'at1');
    assert.ok(!signal.aborted); // the caller has stopped waiting; the redemption has not been abandoned
    await until(() => c.inflight.size === 0);
    assert.ok(signal.aborted);
    assert.ok(await store.get('s1'));
  });
});

test('a late answer is stored, and the token is not presented again', async () => {
  await withLimits({ CALLER_WAIT_MS: 50 }, async () => {
    const store = memory();
    const oidc = idp({ hold: true });
    const c = coordinator(store, oidc);
    const session = await seeded(store);

    assert.equal((await c.ensureFresh(session)).accessToken, 'at1');
    assert.equal((await c.ensureFresh(session)).accessToken, 'at1');
    oidc.release();
    await until(async () => (await store.get('s1')).refreshToken === 'rt2');

    assert.equal((await c.ensureFresh(session)).accessToken, 'at2');
    assert.deepEqual(oidc.presented, ['rt1']);
  });
});

test('while a late answer is awaited, an expired session is told it cannot be refreshed yet', async () => {
  await withLimits({ CALLER_WAIT_MS: 50 }, async () => {
    const store = memory();
    const oidc = idp({ hold: true });
    const c = coordinator(store, oidc);
    const session = { ...seed(), accessTokenExpiresAt: Date.now() - 1_000 };
    await store.set(session);

    for (let i = 0; i < 2; i++) await assert.rejects(c.ensureFresh(session), BffRefreshUnavailableError);
    oidc.release();
    await until(async () => (await store.get('s1')).refreshToken === 'rt2');

    assert.equal((await c.ensureFresh(session)).accessToken, 'at2');
    assert.deepEqual(oidc.presented, ['rt1']);
  });
});

test('a late answer the store will not take is held', async () => {
  await withLimits({ CALLER_WAIT_MS: 50 }, async () => {
    const store = memory();
    const oidc = idp({ hold: true });
    const c = coordinator(store, oidc);
    const session = await seeded(store);

    await c.ensureFresh(session);
    store.broken = true;
    oidc.release();
    await until(() => c.held.size === 1);
    store.broken = false;

    assert.equal((await c.ensureFresh(session)).accessToken, 'at2');
    assert.equal((await store.get('s1')).refreshToken, 'rt2');
    assert.deepEqual(oidc.presented, ['rt1']);
  });
});

test('signing out while a late answer is awaited revokes it', async () => {
  await withLimits({ CALLER_WAIT_MS: 50 }, async () => {
    const store = memory();
    const oidc = idp({ hold: true });
    const c = coordinator(store, oidc);
    const session = await seeded(store);

    await c.ensureFresh(session);
    await c.endSession(session, tenant);
    assert.equal(await c.ensureFresh(session), null); // not the session as it was
    oidc.release();
    await until(() => oidc.revoked.length === 2);

    assert.deepEqual(oidc.revoked, ['rt1', 'rt2']);
    assert.equal(await store.get('s1'), null);
  });
});

test('a redemption that fails after every caller has left is not an unhandled rejection', async () => {
  await withLimits({ CALLER_WAIT_MS: 20, REDEMPTION_TIMEOUT_MS: 100 }, async () => {
    const store = memory();
    const c = coordinator(store, { refresh: () => new Promise(() => {}) });
    const session = { ...seed(), accessTokenExpiresAt: Date.now() - 1_000 };
    await store.set(session);

    await assert.rejects(c.ensureFresh(session), BffRefreshUnavailableError);
    await until(() => c.inflight.size === 0);
    await new Promise((r) => setTimeout(r, 50));
  });
});

test('the discovery and token requests carry an abort signal', async () => {
  const realFetch = globalThis.fetch;
  const signals = [];
  globalThis.fetch = async (url, init) => {
    signals.push(init?.signal);
    return String(url).endsWith('/.well-known/openid-configuration')
      ? Response.json({ issuer: AUTH, token_endpoint: `${AUTH}/token`, jwks_uri: `${AUTH}/jwks`, authorization_endpoint: `${AUTH}/a` })
      : Response.json({ access_token: 'a' });
  };
  try {
    await new OidcClient(AUTH).refresh('c', 's', 'rt', AbortSignal.timeout(1_000));
    assert.equal(signals.length, 2);
    assert.ok(signals.every((s) => s instanceof AbortSignal));
  } finally {
    globalThis.fetch = realFetch;
  }
});

test('a failed write is retried, held, used by the next request, and written when the store is back', async () => {
  const store = memory();
  const oidc = idp();
  const c = coordinator(store, oidc);
  const session = await seeded(store);
  store.broken = true;

  assert.equal((await c.ensureFresh(session)).accessToken, 'at2');
  assert.equal(store.failedWrites, 3);

  const stale = await store.get('s1');
  assert.equal(stale.refreshToken, 'rt1');
  assert.equal((await c.ensureFresh(stale)).accessToken, 'at2');

  store.broken = false;
  assert.equal((await c.ensureFresh(stale)).accessToken, 'at2');
  assert.equal((await store.get('s1')).refreshToken, 'rt2');
  assert.deepEqual(oidc.presented, ['rt1']);
  assert.equal(c.held.size, 0);
});

test('a held result that has fallen due is redeemed with its own token', async () => {
  const store = memory();
  const oidc = idp({ expiresIn: 30 });
  const c = coordinator(store, oidc);
  const session = await seeded(store);
  store.broken = true;
  await c.ensureFresh(session);

  const second = await c.ensureFresh(session);
  store.broken = false;
  const third = await c.ensureFresh(session);

  assert.equal(second.accessToken, 'at3');
  assert.equal(third.accessToken, 'at4');
  assert.deepEqual(oidc.presented, ['rt1', 'rt2', 'rt3']);
  assert.equal((await store.get('s1')).refreshToken, 'rt4');
});

test('what is held is bounded in number and in time', async () => {
  await withLimits({ MAX_HELD: 2, HELD_LIFETIME_MS: 2_000 }, async () => {
    const store = memory();
    const c = coordinator(store, { refresh: async () => ({ accessToken: 'n', refreshToken: 'r', expiresIn: 3600 }) });
    const sessions = [await seeded(store, 'a'), await seeded(store, 'b'), await seeded(store, 'c')];
    store.broken = true;

    for (const s of sessions) await c.ensureFresh(s);
    assert.deepEqual([...c.held.keys()], ['b', 'c']);

    await new Promise((r) => setTimeout(r, 2_100));
    c.purgeHeld();
    assert.equal(c.held.size, 0);
  });
});

test('signing out during a refresh revokes both tokens, and the session stays gone', async () => {
  const store = memory();
  const oidc = idp({ hold: true });
  const c = coordinator(store, oidc);
  const session = await seeded(store);

  const refresh = c.ensureFresh(session);
  await oidc.entered;
  await c.endSession(session, tenant);
  oidc.release();

  assert.equal(await refresh, null);
  assert.equal(await store.get('s1'), null);
  assert.deepEqual(oidc.revoked, ['rt1', 'rt2']);
});

test('signing out with a result held revokes the held token, and it is never written', async () => {
  const store = memory();
  const oidc = idp();
  const c = coordinator(store, oidc);
  const session = await seeded(store);
  store.broken = true;
  await c.ensureFresh(session);
  store.broken = false;

  await c.endSession(session, tenant);

  assert.deepEqual(oidc.revoked, ['rt2']);
  assert.equal(c.held.size, 0);
  assert.equal(await c.ensureFresh(session), null);
  assert.equal(await store.get('s1'), null);
});

for (const whileHeld of [true, false]) {
  test(`a session removed elsewhere ${whileHeld ? 'while its result is held' : 'during the redemption'} is not brought back`, async () => {
    // As a back-channel logout does it: straight to the store, the coordinator not told.
    const store = memory();
    const oidc = idp({ hold: !whileHeld });
    const c = coordinator(store, oidc);
    const session = await seeded(store);

    let refresh;
    if (whileHeld) {
      store.broken = true;
      await c.ensureFresh(session);
      await store.remove('s1');
      store.broken = false;
      refresh = c.ensureFresh(session);
    } else {
      refresh = c.ensureFresh(session);
      await oidc.entered;
      await store.remove('s1');
      oidc.release();
    }

    assert.equal(await refresh, null);
    assert.equal(await store.get('s1'), null);
    assert.equal(c.held.size, 0);
  });
}

test('signing out on another replica waits for the refresh holding the lock', async () => {
  const store = memory();
  const locks = new Set();
  store.acquireRefreshLock = async (id) => !locks.has(id) && !!locks.add(id);
  store.releaseRefreshLock = async (id) => { locks.delete(id); };
  const oidc = idp({ hold: true });
  const session = await seeded(store);

  const refresh = coordinator(store, oidc).ensureFresh(session);
  await oidc.entered;
  let signedOut = false;
  const signOut = coordinator(store, oidc).endSession(session, tenant).then(() => { signedOut = true; });
  await new Promise((r) => setTimeout(r, 300));
  assert.equal(signedOut, false);
  oidc.release();
  await Promise.all([refresh, signOut]);

  assert.equal(await store.get('s1'), null);
  assert.deepEqual(oidc.revoked, ['rt2']);
});

/** Replaces the store's `set` with `write`, which is given the call's number and the real one. */
function onSet(store, write) {
  const real = store.set;
  let calls = 0;
  store.set = (s) => write(++calls, () => real(s));
}

for (const whileHeld of [false, true]) {
  test(`signing out during the last failing write ${whileHeld ? 'of a held result ' : ''}revokes the new token and returns nothing`, async () => {
    const store = memory();
    const oidc = idp();
    const c = coordinator(store, oidc);
    const session = await seeded(store);
    let failing = false;
    onSet(store, async (n, write) => {
      if (!failing) return write();
      if (n % 3 === 0) await c.endSession(session, tenant);
      throw new Error('store down');
    });
    failing = true;
    if (whileHeld) {
      onSet(store, async () => { throw new Error('store down'); });
      await c.ensureFresh(session);
      assert.equal(c.held.size, 1);
      onSet(store, async (n) => {
        if (n === 3) await c.endSession(session, tenant);
        throw new Error('store down');
      });
    }

    assert.equal(await c.ensureFresh(session), null);
    assert.ok(oidc.revoked.includes('rt2'), `revoked ${oidc.revoked}`);
    assert.equal(c.held.size, 0);
    assert.equal(await store.get('s1'), null);
    assert.deepEqual(oidc.presented, ['rt1']);
  });
}

test('a write reported as failed but applied does not bring a signed-out session back', async () => {
  const store = memory();
  const oidc = idp();
  const c = coordinator(store, oidc);
  const session = await seeded(store);
  onSet(store, async (n, write) => {
    await c.endSession(session, tenant);
    await write();
    throw new Error('the answer was lost');
  });

  assert.equal(await c.ensureFresh(session), null);
  assert.equal(await store.get('s1'), null);
  assert.ok(oidc.revoked.includes('rt2'), `revoked ${oidc.revoked}`);
});

test('a write applied after a sign-out is removed on the retry when the store would not take the removal', async () => {
  const store = memory();
  const oidc = idp();
  const c = coordinator(store, oidc);
  const session = await seeded(store);
  const remove = store.remove;
  onSet(store, async (n, write) => {
    await c.endSession(session, tenant);
    await write();
    store.remove = async () => { store.remove = remove; throw new Error('store down'); };
    throw new Error('the answer was lost');
  });

  assert.equal(await c.ensureFresh(session), null);
  assert.equal(await store.get('s1'), null);
});

test('a session written by someone else during the redemption is not overwritten', async () => {
  const store = memory();
  const oidc = idp({ hold: true });
  const c = coordinator(store, oidc);
  const session = await seeded(store);

  const refresh = c.ensureFresh(session);
  await oidc.entered;
  await store.set({ ...session, refreshToken: 'rt9', accessToken: 'at9' });
  oidc.release();

  assert.equal((await refresh).refreshToken, 'rt9');
  assert.equal((await store.get('s1')).refreshToken, 'rt9');
});

test('nothing is redeemed when too little of the refresh lock is left', async () => {
  const store = memory();
  store.acquireRefreshLock = async () => true;
  store.releaseRefreshLock = async () => {};
  const oidc = idp();
  const session = await seeded(store);
  const real = Date.now;
  let ahead = 0;
  Date.now = () => real() + ahead;
  try {
    const slow = { resolve: async () => { ahead = 6_000; return tenant; } };
    const c = new RefreshCoordinator(slow, () => oidc, store, options);
    assert.equal((await c.ensureFresh(session)).accessToken, 'at1');
  } finally { Date.now = real; }
  assert.deepEqual(oidc.presented, []);
});

test('a result is not held past the session\'s own expiry', async () => {
  const store = memory();
  const c = coordinator(store, idp());
  const session = { ...seed(), expiresAt: Date.now() + 1_500 };
  await store.set(session);
  store.broken = true;

  await c.ensureFresh(session);
  assert.equal(c.held.size, 1);
  await new Promise((r) => setTimeout(r, Math.max(0, session.expiresAt - Date.now()) + 50));
  c.purgeHeld();
  assert.equal(c.held.size, 0);
});

test('nothing is written for a session while its sign-out is under way', async () => {
  const store = memory();
  const oidc = idp({ hold: true });
  const revocations = [];
  oidc.revoke = () => new Promise((r) => { revocations.push(r); });
  const c = coordinator(store, oidc);
  const session = await seeded(store);
  let writes = 0;
  onSet(store, (_n, write) => { writes++; return write(); });

  const refresh = c.ensureFresh(session);
  await oidc.entered;
  const signOut = c.endSession(session, tenant);
  await until(() => revocations.length === 1);
  oidc.release();
  await until(() => revocations.length === 2); // the refresh asks for its own token once it is done with the store
  assert.equal(writes, 0);

  revocations.forEach((r) => r());
  await signOut;
  assert.equal(await refresh, null);
});

test('a write that lands after a sign-out has finished is removed', async () => {
  const store = memory();
  const oidc = idp();
  const c = coordinator(store, oidc);
  const session = await seeded(store);
  onSet(store, async (_n, write) => {
    await c.endSession(session, tenant);
    await write();
  });

  assert.equal(await c.ensureFresh(session), null);
  assert.equal(await store.get('s1'), null);
  assert.deepEqual(oidc.revoked, ['rt1', 'rt2']);
});

test('nothing is redeemed for a session whose sign-out is under way', async () => {
  const store = memory();
  const oidc = idp();
  let finishRevoking;
  oidc.revoke = () => new Promise((r) => { finishRevoking = r; });
  const c = coordinator(store, oidc);
  const session = await seeded(store);

  const signOut = c.endSession(session, tenant);
  await until(() => finishRevoking);
  assert.equal(await c.ensureFresh(session), null);
  assert.deepEqual(oidc.presented, []);

  finishRevoking();
  await signOut;
});

test('a result held for a session the store has since moved on is dropped, not used or revoked', async () => {
  for (const signingOut of [false, true]) {
    const store = memory();
    const oidc = idp();
    const c = coordinator(store, oidc);
    const session = await seeded(store);
    store.broken = true;
    await c.ensureFresh(session);
    store.broken = false;
    // Another instance has refreshed since.
    await store.set({ ...session, refreshToken: 'rt9', accessToken: 'at9', accessTokenExpiresAt: Date.now() + 3600_000 });

    if (signingOut) {
      await c.endSession(session, tenant);
      assert.deepEqual(oidc.revoked, ['rt9']);
    } else {
      assert.equal((await c.ensureFresh(session)).accessToken, 'at9');
      assert.equal(c.held.size, 0);
    }
  }
});

test('a held result whose token the provider rejects is dropped with the session', async () => {
  const store = memory();
  let calls = 0;
  const c = coordinator(store, {
    refresh: async () => {
      if (++calls > 1) throw new BffTokenError('rejected', 400, 'invalid_grant');
      return { accessToken: 'at2', refreshToken: 'rt2', expiresIn: 30 };
    },
  });
  const session = await seeded(store);
  store.broken = true;
  await c.ensureFresh(session);
  assert.equal(c.held.size, 1);

  assert.equal(await c.ensureFresh(session), null);
  assert.equal(c.held.size, 0);
});

test('a session already refreshed is read again and not redeemed', async () => {
  const store = memory();
  const oidc = idp();
  const loadedEarlier = await seeded(store);
  await store.set({ ...loadedEarlier, refreshToken: 'rt9', accessTokenExpiresAt: Date.now() + 3600_000 });

  assert.equal((await coordinator(store, oidc).ensureFresh(loadedEarlier)).refreshToken, 'rt9');
  assert.deepEqual(oidc.presented, []);
});

test('the stored session keeps everything the refresh does not change', async () => {
  const store = memory();
  const session = await seeded(store);
  await coordinator(store, idp()).ensureFresh(session);

  const { accessToken, refreshToken, accessTokenExpiresAt, ...kept } = await store.get('s1');
  const { accessToken: _a, refreshToken: _r, accessTokenExpiresAt: _e, ...before } = session;
  assert.deepEqual(kept, before);
  assert.deepEqual([accessToken, refreshToken], ['at2', 'rt2']);
});

/** Gives `store` a refresh lock. */
function withLock(store) {
  const locks = new Set();
  store.acquireRefreshLock = async (id) => !locks.has(id) && !!locks.add(id);
  store.releaseRefreshLock = async (id) => { locks.delete(id); };
  return store;
}

/** Makes the next call of the store's `method` wait for release(); `entered` resolves when it is made. */
function stall(store, method) {
  const real = store[method];
  let release;
  let entered;
  const gate = new Promise((r) => { release = r; });
  const made = new Promise((r) => { entered = r; });
  store[method] = async (arg) => {
    store[method] = real;
    entered();
    await gate;
    return real(arg);
  };
  return { entered: made, release };
}

for (const [doing, method] of [['reading the store', 'get'], ['writing the held session', 'set']]) {
  test(`signing out while a refresh holds the lock and is ${doing} revokes the held token`, async () => {
    const store = withLock(memory());
    const oidc = idp();
    const c = coordinator(store, oidc);
    const session = await seeded(store);
    store.broken = true;
    await c.ensureFresh(session);
    store.broken = false;

    const stalled = stall(store, method);
    const refresh = c.ensureFresh(session);
    await stalled.entered;
    const signOut = c.endSession(session, tenant);
    stalled.release();

    assert.equal(await refresh, null);
    await signOut;
    assert.deepEqual(oidc.revoked, ['rt2']);
    assert.equal(c.held.size, 0);
    assert.equal(await store.get('s1'), null);
  });
}

test('a sign-out that could not read the store still has the held token to revoke the next time', async () => {
  const store = withLock(memory());
  const oidc = idp();
  const c = coordinator(store, oidc);
  const session = await seeded(store);
  store.broken = true;
  await c.ensureFresh(session);
  store.broken = false;

  const get = store.get;
  store.get = async () => { store.get = get; throw new Error('store down'); };
  await assert.rejects(c.endSession(session, tenant), /store down/);
  await c.endSession(session, tenant);

  assert.deepEqual(oidc.revoked, ['rt2']);
  assert.equal(c.held.size, 0);
  assert.equal(await store.get('s1'), null);
});

for (const during of ['between requests', 'while the held session is being written']) {
  test(`a request ${during} after a failed sign-out leaves the held token for the next one`, async () => {
    const store = memory();
    const oidc = idp();
    const c = coordinator(store, oidc);
    const session = await seeded(store);
    store.broken = true;
    await c.ensureFresh(session);
    store.broken = false;

    const failingSignOut = async () => {
      const { get } = store;
      store.get = async () => { store.get = get; throw new Error('store down'); };
      await assert.rejects(c.endSession(session, tenant), /store down/);
    };
    if (during === 'between requests') {
      await failingSignOut();
      assert.equal(await c.ensureFresh(session), null);
    } else {
      const stalled = stall(store, 'set');
      const refresh = c.ensureFresh(session);
      await stalled.entered;
      await failingSignOut();
      stalled.release();
      assert.equal(await refresh, null);
    }
    await c.endSession(session, tenant);

    assert.deepEqual(oidc.revoked, ['rt2']);
  });
}

test('a refused grant is answered as one even when removing the session outlasts the callers\' wait', async () => {
  await withLimits({ CALLER_WAIT_MS: 50 }, async () => {
    const store = memory();
    const c = coordinator(store, { refresh: async () => { throw new BffTokenError('rejected', 400, 'invalid_grant'); } });
    const session = await seeded(store);
    const remove = store.remove;
    store.remove = async (id) => { await new Promise((r) => setTimeout(r, 200)); return remove(id); };

    assert.equal(await c.ensureFresh(session), null);
    assert.equal(await store.get('s1'), null);
  });
});

test('a sign-out whose held token loses its place while the store is read still revokes it', async () => {
  await withLimits({ MAX_HELD: 1 }, async () => {
    const store = memory();
    const oidc = idp();
    const c = coordinator(store, oidc);
    const a = await seeded(store, 'a');
    const b = { ...seed('b'), refreshToken: 'rt-b' };
    await store.set(b);
    store.broken = true;
    await c.ensureFresh(a); // rt2 is held

    const stalled = stall(store, 'get');
    const signOut = c.endSession(a, tenant);
    await stalled.entered;
    await c.ensureFresh(b); // held in place of a's
    stalled.release();
    await signOut;

    assert.deepEqual(oidc.revoked, ['rt2']);
    assert.deepEqual([...c.held.keys()], ['b']);
  });
});

test('a sign-out that could not remove the session still has the held token to revoke the next time', async () => {
  const store = memory();
  const oidc = idp();
  const c = coordinator(store, oidc);
  const session = await seeded(store);
  store.broken = true;
  await c.ensureFresh(session);
  store.broken = false;

  const { remove } = store;
  const { revoke } = oidc;
  store.remove = async () => { throw new Error('store down'); };
  oidc.revoke = async () => { throw new Error('provider down'); };
  await assert.rejects(c.endSession(session, tenant), /store down/);
  store.remove = remove;
  oidc.revoke = revoke;
  oidc.revoked.length = 0;
  await c.endSession(session, tenant);

  assert.deepEqual(oidc.revoked, ['rt2']);
  assert.equal(c.held.size, 0);
});

const rejecting = { refresh: async () => { throw new BffTokenError('rejected', 400, 'invalid_grant'); } };

const LONG_ID = 'session-0000000001'; // long enough to be taken out of a logged error
for (const [how, remove] of [['fails', async (id) => { throw new Error(`store down for ${id}`); }], ['never settles', () => new Promise(() => {})]]) {
  test(`a dead session whose removal ${how} is still answered as dead, and the failure is logged`, async () => {
    await withLimits({ SAVE_TIMEOUT_MS: 100 }, async () => {
      for (const left of [30_000, -1_000]) {
        const store = memory();
        store.remove = remove;
        const logged = [];
        const session = { ...seed(), sessionId: LONG_ID, accessTokenExpiresAt: Date.now() + left };
        await store.set(session);
        const c = new RefreshCoordinator(tenants, () => rejecting, store, options, (...args) => logged.push(args));

        assert.equal(await c.ensureFresh(session), null);
        assert.equal(logged.length, 1);
        assert.match(logged[0][0], /could not be removed/);
        assert.ok(!logged[0][1].includes(LONG_ID), logged[0][1]);
      }
    });
  });
}

/** A world in which rt2 is held, due again, and the last attempt to write it is applied but reported as failed.
 * `after` is given the writes that follow. */
async function heldWriteReportedFailed(after = (write) => write()) {
  const store = memory();
  const oidc = idp({ expiresIn: 30 });
  const c = coordinator(store, oidc);
  const session = await seeded(store);
  store.broken = true;
  await c.ensureFresh(session);
  store.broken = false;
  const healthy = store.set;
  onSet(store, async (n, write) => {
    if (n > 3) return after(write);
    if (n === 3) await write();
    throw new Error('store down');
  });
  return { store, oidc, c, session, heal: () => { store.set = healthy; } };
}

test('a redemption after a held write that landed but was reported as failed is stored', async () => {
  const { store, oidc, c, session } = await heldWriteReportedFailed();

  assert.equal((await c.ensureFresh(session)).accessToken, 'at3');
  assert.equal((await store.get('s1')).refreshToken, 'rt3');
  assert.deepEqual(oidc.presented, ['rt1', 'rt2']);
  assert.equal(c.held.size, 0);
});

for (const then of ['written by the next request', 'revoked by a sign-out']) {
  test(`a result held over a held write that landed but was reported as failed is ${then}`, async () => {
    const { store, oidc, c, session, heal } = await heldWriteReportedFailed(async () => { throw new Error('store down'); });

    assert.equal((await c.ensureFresh(session)).accessToken, 'at3');
    assert.equal((await store.get('s1')).refreshToken, 'rt2');
    heal();

    if (then === 'revoked by a sign-out') {
      await c.endSession(session, tenant);
      assert.deepEqual(oidc.revoked, ['rt3']);
    } else {
      assert.equal((await c.ensureFresh(session)).accessToken, 'at4');
      assert.equal((await store.get('s1')).refreshToken, 'rt4');
      assert.deepEqual(oidc.presented, ['rt1', 'rt2', 'rt3']);
    }
    assert.equal(c.held.size, 0);
  });
}

for (const meanwhile of ['written by another instance', 'removed']) {
  test(`after a held write reported as failed, a session ${meanwhile} during the redemption is left so`, async () => {
    const { store, oidc, c, session, heal } = await heldWriteReportedFailed();
    const { refresh } = oidc;
    oidc.refresh = async (...args) => {
      heal();
      if (meanwhile === 'removed') await store.remove('s1');
      else await store.set({ ...session, refreshToken: 'rt9', accessToken: 'at9' });
      return refresh(...args);
    };

    const result = await c.ensureFresh(session);

    assert.equal(result?.refreshToken, meanwhile === 'removed' ? undefined : 'rt9');
    assert.equal((await store.get('s1'))?.refreshToken, meanwhile === 'removed' ? undefined : 'rt9');
    assert.equal(c.held.size, 0);
  });
}

test('a lock release that never settles keeps neither a refresh nor a sign-out waiting, and is logged', async () => {
  await withLimits({ SAVE_TIMEOUT_MS: 100 }, async () => {
    const store = memory();
    store.acquireRefreshLock = async () => true;
    store.releaseRefreshLock = () => new Promise(() => {});
    const logged = [];
    const c = new RefreshCoordinator(tenants, () => idp(), store, options, (msg) => logged.push(msg));
    const session = await seeded(store);
    const within = (work) => Promise.race([work, new Promise((_, no) => setTimeout(() => no(new Error('still waiting')), 2_000).unref())]);

    assert.equal((await within(c.ensureFresh(session))).accessToken, 'at2');
    await within(c.endSession(session, tenant));
    assert.equal(await store.get('s1'), null);
    assert.equal(logged.filter((m) => /lock could not be released/.test(m)).length, 2);
  });
});

/** Makes the store's get number `nth` from here answer only when told to, with what answer() is given or else with the
 * row there was when it was made. */
function lateRead(store, nth) {
  const real = store.get;
  let calls = 0;
  let resolve;
  const gate = new Promise((r) => { resolve = r; });
  store.get = async (id) => {
    if (++calls !== nth) return real(id);
    const row = await real(id);
    return (await gate) ?? row;
  };
  return { answer: async (row) => { resolve(row); await new Promise((r) => setImmediate(r)); } };
}

test('a write that timed out is not given the tokens of later attempts', async () => {
  await withLimits({ SAVE_TIMEOUT_MS: 100 }, async () => {
    const store = memory();
    const oidc = idp({ expiresIn: 30 });
    const c = coordinator(store, oidc);
    const session = await seeded(store);
    store.broken = true;
    await c.ensureFresh(session); // rt2 is held; the store has rt1
    store.broken = false;
    const rt2 = structuredClone(c.held.get('s1').session);

    const given = [];
    const save = c.save.bind(c);
    c.save = (redeemed, storedTokens, ...rest) => {
      given.push({ storedTokens, was: [...storedTokens] });
      return save(redeemed, storedTokens, ...rest);
    };
    // The held write: its first read is not answered in time, its second write fails, and its third lands but is
    // reported as failed. The redemption that follows is stored.
    const late = lateRead(store, 2);
    onSet(store, async (n, write) => {
      if (n === 1) throw new Error('store down');
      await write();
      if (n === 2) throw new Error('store down');
    });

    assert.equal((await c.ensureFresh(session)).accessToken, 'at3');
    assert.equal((await store.get('s1')).refreshToken, 'rt3');
    await late.answer(rt2); // the server ran the read once rt2 had landed

    assert.equal((await store.get('s1')).refreshToken, 'rt3');
    for (const { storedTokens, was } of given) assert.deepEqual(storedTokens, was);
  });
});

test('a write that timed out while reading the store does not put a spent token back', async () => {
  await withLimits({ SAVE_TIMEOUT_MS: 100 }, async () => {
    const store = memory();
    const oidc = idp({ expiresIn: 30 });
    const c = coordinator(store, oidc);
    const session = await seeded(store);
    const late = lateRead(store, 2); // the first write's read, which sees rt1

    await c.ensureFresh(session); // rt2, written by the second attempt
    await c.ensureFresh(session); // rt3
    assert.equal((await store.get('s1')).refreshToken, 'rt3');
    await late.answer();

    assert.equal((await store.get('s1')).refreshToken, 'rt3');
    assert.deepEqual(oidc.presented, ['rt1', 'rt2']);
  });
});

test('a held refresh is served while the lock it could not release stands in its way', async () => {
  const store = memory();
  const locks = new Set();
  store.acquireRefreshLock = async (id) => !locks.has(id) && !!locks.add(id);
  store.releaseRefreshLock = async () => { throw new Error('lock down'); };
  const oidc = idp();
  const c = coordinator(store, oidc);
  const session = { ...seed(), accessTokenExpiresAt: Date.now() - 1_000 };
  await store.set(session);
  store.broken = true;
  assert.equal((await c.ensureFresh(session)).accessToken, 'at2');
  store.broken = false;

  await withLimits({ LOCK_WAIT_MS: 200 }, async () => {
    assert.equal((await c.ensureFresh(session)).accessToken, 'at2');
  });
  assert.equal((await store.get('s1')).refreshToken, 'rt1'); // nothing written without the lock

  locks.clear();
  assert.equal((await c.ensureFresh(session)).accessToken, 'at2');
  assert.equal((await store.get('s1')).refreshToken, 'rt2');
  assert.deepEqual(oidc.presented, ['rt1']);
});

test('a held refresh is not served over one another instance has stored since', async () => {
  const store = memory();
  const locks = new Set();
  store.acquireRefreshLock = async (id) => !locks.has(id) && !!locks.add(id);
  store.releaseRefreshLock = async () => {};
  const oidc = idp();
  const c = coordinator(store, oidc);
  const session = { ...seed(), accessTokenExpiresAt: Date.now() - 1_000 };
  await store.set(session);
  store.broken = true;
  await c.ensureFresh(session);
  store.broken = false;
  await store.set({ ...session, refreshToken: 'rt9' });

  await withLimits({ LOCK_WAIT_MS: 200 }, async () => {
    await assert.rejects(c.ensureFresh(session), BffRefreshUnavailableError);
  });
  assert.equal((await store.get('s1')).refreshToken, 'rt9');
  assert.deepEqual(oidc.presented, ['rt1']);
});

/** Gives `store` a lock whose first request is answered only when `answer` is called. */
function lateLock(store) {
  const locks = new Set();
  let answer;
  const answered = new Promise((r) => { answer = r; });
  const lock = { locks, released: 0, answer };
  let first = true;
  store.acquireRefreshLock = async (id) => {
    if (first) { first = false; await answered; }
    return !locks.has(id) && !!locks.add(id);
  };
  store.releaseRefreshLock = async (id) => { lock.released++; locks.delete(id); };
  return lock;
}

for (const asking of ['a refresh', 'a sign-out']) {
  test(`a lock taken by a request that ${asking} had given up on is released`, async () => {
    await withLimits({ PREPARE_TIMEOUT_MS: 50, LOCK_WAIT_MS: 50 }, async () => {
      const store = memory();
      const lock = lateLock(store);
      const c = coordinator(store, idp());
      const session = await seeded(store);

      if (asking === 'a refresh') await assert.rejects(c.ensureFresh(session), /timed out/);
      else await c.endSession(session, tenant);
      lock.answer();

      await until(() => lock.released === 1 && lock.locks.size === 0);
    });
  });
}

test('a late answer from longer ago than the lock lasts releases nothing', async () => {
  await withLimits({ PREPARE_TIMEOUT_MS: 50, LOCK_TTL_MS: 20 }, async () => {
    const store = memory();
    const lock = lateLock(store);
    const c = coordinator(store, idp());
    await assert.rejects(c.ensureFresh(await seeded(store)), /timed out/);
    lock.answer();
    await until(() => lock.locks.size === 1);
    await new Promise((r) => setTimeout(r, 50));
    assert.equal(lock.released, 0); // whoever holds it by now is not this refresh
  });
});
