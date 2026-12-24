// A rotated refresh token must survive a failing store and a slow token call (twin of BffRefreshLossTests.cs).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { RefreshCoordinator } from '../dist/refresh.js';
import { BffTokenError } from '../dist/oidc.js';

const clone = (s) => (s ? structuredClone(s) : null);

/** Shared store: round-trips copies like a real one; the refresh lock expires on a controllable clock. */
class Store {
  constructor(clock) {
    this.sessions = new Map(); this.clock = clock; this.lock = null;
    this.throwOnNextSet = false; this.ttlsRequested = [];
  }
  async get(id) { return clone(this.sessions.get(id)); }
  async set(s) {
    if (this.throwOnNextSet && s.accessToken !== 'at') { this.throwOnNextSet = false; throw new Error('cache backend blipped'); }
    this.sessions.set(s.sessionId, clone(s));
  }
  async remove(id) { this.sessions.delete(id); }
  async removeBySid() { return 0; }
  async removeBySubject() { return 0; }
  async acquireRefreshLock(_id, ttlMs) {
    this.ttlsRequested.push(ttlMs);
    if (this.lock && this.lock.expires > this.clock.now) return false;
    this.lock = { expires: this.clock.now + ttlMs };
    return true;
  }
  async releaseRefreshLock() { this.lock = null; }
}

/** Strict-rotation IdP: a handle is spent on first presentation; a second presentation is replay. */
function idp({ hold = false } = {}) {
  const spent = new Set();
  let release; const gate = new Promise((r) => (release = r));
  const st = { presentations: 0, replays: 0, release, entered: null };
  let enteredResolve; st.entered = new Promise((r) => (enteredResolve = r));
  let n = 1;
  st.client = () => ({
    refresh: async (_c, _s, refreshToken) => {
      st.presentations++; enteredResolve();
      if (hold) await gate;
      if (spent.has(refreshToken)) { st.replays++; throw new BffTokenError('invalid_grant (replay)'); }
      spent.add(refreshToken);
      n++;
      return { accessToken: `at${n}`, refreshToken: `rt${n}`, expiresIn: 3600 };
    },
  });
  return st;
}

const tenants = { resolve: async () => ({ authority: 'https://auth.example', clientId: 'c', clientSecret: 's' }) };
const opts = { refreshThresholdSeconds: 60, sessionLifetimeSeconds: 8 * 3600 };
const seed = () => ({
  sessionId: 's1', subject: 'u1', idToken: 'id', accessToken: 'at', refreshToken: 'rt',
  accessTokenExpiresAt: Date.now() + 30_000, expiresAt: Date.now() + 8 * 3600_000, claims: {},
});

test('a store write that fails once after redemption: next refresh must not present the spent token', async () => {
  const store = new Store({ now: 0 });
  await store.set(seed());
  store.throwOnNextSet = true;
  const server = idp();
  const c = new RefreshCoordinator(tenants, server.client, store, opts);

  assert.equal((await c.ensureFresh(await store.get('s1')))?.accessToken, 'at2');   // the write is retried
  const again = await c.ensureFresh(await store.get('s1'));

  assert.equal(server.replays, 0, 'the spent refresh token was presented again');
  assert.ok(again, 'session was signed out');
  assert.ok(await store.get('s1'), 'session was deleted');
});

test('a slow token call: second replica must not redeem the same token', async () => {
  const clock = { now: 0 };
  const store = new Store(clock);
  await store.set(seed());
  const server = idp({ hold: true });
  const a = new RefreshCoordinator(tenants, server.client, store, opts);
  const b = new RefreshCoordinator(tenants, server.client, store, opts);

  const first = a.ensureFresh(await store.get('s1'));
  await server.entered;                  // A holds the lock, IdP is slow
  clock.now += 11_000;                   // longer than a token call may take; A never renews
  const second = b.ensureFresh(await store.get('s1'));
  await new Promise((r) => setTimeout(r, 300)); // vulnerable: B reaches the token call well inside this
  server.release();
  const [ra, rb] = await Promise.all([first, second]);

  assert.equal(server.presentations, 1, 'token endpoint was called more than once for one refresh token');
  assert.equal(server.replays, 0);
  assert.ok(ra && rb);
  assert.ok(await store.get('s1'));
});
