import type { BffSession, IBffSessionStore } from './session.js';
import type { OidcClient, TokenResult } from './oidc.js';
import { BffTokenError } from './oidc.js';
import { extractClaims } from './claims.js';
import type { ResolvedBffOptions } from './options.js';
import type { BffTenantConfig, IBffTenantResolver } from './tenant.js';

/** A session's access token has expired and could not be renewed for now. The session is still valid, so this
 * is answered with a retryable failure rather than a sign-out. */
export class BffRefreshUnavailableError extends Error {
  constructor(readonly retryAfterSeconds: number, cause?: unknown) {
    super('The access token has expired and could not be refreshed yet.', { cause });
    this.name = 'BffRefreshUnavailableError';
  }
}

/** True when the failure says the grant is dead, which is the only kind that ends a session. */
function rejectsGrant(e: unknown): boolean {
  if (!(e instanceof BffTokenError)) return false;
  if (e.status === undefined && e.error === undefined) return true;
  return e.status !== undefined && e.status >= 400 && e.status < 500
    && e.error === 'invalid_grant';
}

/** What the log says of a refresh that failed without ending the session. A refusal is named by its status and
 * OAuth code, so that a wrong client secret is easy to find. */
function keptMessage(e: unknown): string {
  return e instanceof BffTokenError && e.status !== undefined && e.status < 500 && e.error !== undefined
    ? `refresh was refused with ${e.status} ${e.error}; the session is kept`
    : 'refresh could not be completed; the session is kept';
}

/** The answer when a refresh could not be done but the session stands: carry on with an access token that has
 * not expired, otherwise report the refresh as unavailable. */
function unrefreshed(s: BffSession, retryAfterMs: number, cause?: unknown): BffSession {
  if (s.accessTokenExpiresAt > Date.now()) return s;
  throw new BffRefreshUnavailableError(Math.max(1, Math.ceil(retryAfterMs / 1000)), cause);
}

/** Settles with `work`, or rejects after `ms` whether or not `work` can be stopped. */
function within<T>(ms: number, work: Promise<T>): Promise<T> {
  return new Promise<T>((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error(`timed out after ${ms} ms`)), ms);
    work.then(resolve, reject).finally(() => clearTimeout(timer));
  });
}

const sleep = (ms: number) => new Promise<void>((r) => setTimeout(r, ms));

/** A shorter session id is left alone: replacing it would mangle the text around it. */
const MIN_ID_LENGTH = 16;

function namesId(text: string, sessionId: string): boolean {
  return sessionId.length >= MIN_ID_LENGTH && text.includes(sessionId);
}

function withoutId(text: string, sessionId: string): string {
  return namesId(text, sessionId) ? text.replaceAll(sessionId, '[session id]') : text;
}

/** True when the id is anywhere in `value` that a log or a handler may read. */
function holdsId(value: unknown, sessionId: string, seen = new Set<unknown>()): boolean {
  if (typeof value === 'string') return namesId(value, sessionId);
  if (typeof value !== 'object' || value === null || seen.has(value)) return false;
  seen.add(value);
  if (ArrayBuffer.isView(value)) return namesId(new TextDecoder().decode(value), sessionId);
  const { message, stack, cause } = value as Error; // a DOMException inherits these
  const inside: unknown[] = [message, stack, cause,
    ...Object.getOwnPropertyNames(value).map((k) => (value as Record<string, unknown>)[k]),
    ...(value instanceof Map || value instanceof Set ? [...value].flat() : [])];
  return inside.some((v) => holdsId(v, sessionId, seen));
}

/** A store's error as it may be logged. It can name the key it was given, in its text or its properties, and that
 * key holds the session id, so only the text is logged, with the id taken out. */
function errorText(error: unknown, sessionId: string): string {
  const parts: string[] = [];
  const queue: [string, unknown][] = [['', error]];
  while (queue.length && parts.length < 5) {
    const [link, e] = queue.shift()!;
    if (e === undefined || e === null) continue;
    parts.push(link + (e instanceof Error && e.stack?.includes(e.message) ? e.stack : String(e)));
    const { cause, errors } = e as { cause?: unknown; errors?: unknown };
    queue.push(['caused by ', cause]);
    if (Array.isArray(errors)) queue.push(...errors.map((x): [string, unknown] => ['including ', x]));
  }
  return withoutId(parts.join('\n'), sessionId);
}

/** True for an abort or a timeout signal's error. */
export function isCancellation(e: unknown): e is Error {
  return (e as Error | undefined)?.name === 'AbortError' || (e instanceof DOMException && e.name === 'TimeoutError');
}

/** A new error in place of a store's, with the id taken out of all of it: the message, the whole text (causes
 * included) as the `stack`, and the `name` and `code` where those do not carry the id. An AggregateError keeps its
 * inner errors, each replaced the same way, and a DOMException stays one. */
function replacement(e: unknown, sessionId: string, depth = 0): Error {
  const text = errorText(e, sessionId);
  const message = e instanceof Error ? withoutId(e.message, sessionId) : text;
  const { name, code, errors } = (e ?? {}) as { name?: unknown; code?: unknown; errors?: unknown };
  const safe = (v: unknown): v is string | number =>
    (typeof v === 'string' || typeof v === 'number') && !namesId(String(v), sessionId);

  if (e instanceof DOMException) {
    const cancelled = new DOMException(message, safe(name) ? String(name) : 'Error');
    Object.defineProperty(cancelled, 'stack', { value: text, configurable: true, writable: true });
    return cancelled;
  }
  const error: Error & { code?: string | number } = e instanceof AggregateError && Array.isArray(errors)
    ? new AggregateError(depth < 3 ? errors.map((x) => replacement(x, sessionId, depth + 1)) : [], message)
    : new Error(message);
  error.stack = text;
  if (typeof name === 'string' && name !== error.name && safe(name)) error.name = name;
  if (safe(code)) error.code = code;
  return error;
}

/** Makes a call to the session store that is given the session id. A failure is thrown on as a new error with the id
 * taken out (see `replacement`), and `failed` is handed its text. A cancellation that does not carry the id, and
 * {@link BffRefreshUnavailableError}, pass through untouched; one that does is replaced and keeps its name. */
export async function atStore<T>(
  sessionId: string, call: () => Promise<T>, failed?: (text: string) => void,
): Promise<T> {
  try {
    return await call();
  } catch (e) {
    const cancelled = isCancellation(e);
    if (e instanceof BffRefreshUnavailableError || (cancelled && !holdsId(e, sessionId))) throw e;
    if (!cancelled) failed?.(errorText(e, sessionId));
    throw replacement(e, sessionId);
  }
}

/** The refresh under way for a session. `overdue` resolves, with the session as it was, once its redemption has
 * been out longer than callers wait. */
interface Flight {
  done: Promise<BffSession | null>;
  overdue: Promise<BffSession>;
}

/** A redeemed session the store would not take. `storedTokens` are the refresh tokens the store may have held
 * at the time. */
interface Held {
  session: BffSession;
  storedTokens: string[];
  until: number;
}

/** Keeps a session's access token fresh, refreshing single-flight per session so concurrent requests never
 * each spend the (rotating) refresh token. Re-resolves the session's tenant so each refresh hits the right
 * auth host + confidential client.
 *
 * A redemption spends the token it presents, so from the moment it is sent the result has to reach the store:
 * a failed write is retried, and a result that still could not be written is held in memory for the next
 * request on this process. Another replica cannot see what is held here. */
export class RefreshCoordinator {
  private readonly inflight = new Map<string, Flight>();
  /** Sessions waiting out {@link RefreshCoordinator.RETRY_DELAY_MS}, by id. Per process. */
  private readonly notBefore = new Map<string, number>();

  /** How long a session waits after a refresh failed without ending it, so that an identity provider which is
   * down is not asked again by every request. */
  private static readonly RETRY_DELAY_MS = 5_000;
  /** The shortest wait after a 503, whatever shorter its `Retry-After` names. */
  private static readonly MIN_RETRY_DELAY_MS = 1_000;
  /** The longest a `Retry-After` is taken at its word. */
  private static readonly MAX_RETRY_DELAY_MS = 60_000;
  private static readonly MAX_DEFERRED_SESSIONS = 10_000;
  /** How long to wait for another replica's result before giving up on its lock. */
  private static readonly LOCK_WAIT_MS = 5_000;

  /** How long a replica may hold a session's refresh lock, which it cannot extend. Everything done under it, each
   * step at its own limit below, has to fit inside it, or a second replica can redeem a token the first is still
   * redeeming. A replica that dies holding it parks the session for this long. */
  private static readonly LOCK_TTL_MS = 90_000;
  /** The same for a sign-out, which redeems nothing. */
  private static readonly SIGN_OUT_LOCK_TTL_MS = 30_000;
  /** The longest the lock may already have been held when the redemption is sent. */
  private static readonly PREPARE_TIMEOUT_MS = 5_000;
  /** How long callers wait for a redemption. It carries on without them: abandoning it could lose the token it
   * has already spent. */
  private static readonly CALLER_WAIT_MS = 10_000;
  /** When the redemption itself is given up. */
  private static readonly REDEMPTION_TIMEOUT_MS = 60_000;
  private static readonly CLAIMS_TIMEOUT_MS = 2_000;
  private static readonly SAVE_TIMEOUT_MS = 3_000;
  private static readonly REVOKE_TIMEOUT_MS = 2_000;
  private static readonly REVOKE_RETRY_DELAY_MS = 500;
  /** The waits between attempts to write a redeemed session. */
  private static readonly SAVE_BACKOFF_MS = [100, 400];

  /** Redeemed sessions the store would not take, by id, oldest first. Per process. */
  private readonly held = new Map<string, Held>();
  /** How many are held at once; the oldest makes room. */
  private static readonly MAX_HELD = 1_000;
  /** How long one is held, and never past the session's own expiry. */
  private static readonly HELD_LIFETIME_MS = 10 * 60_000;

  /** Sessions signed out here, which a refresh still running must not write back. By id, until. */
  private readonly ended = new Map<string, number>();
  /** Longer than any refresh can still be running. */
  private static readonly ENDED_RETENTION_MS = 2 * 60_000;
  private static readonly MAX_ENDED = 10_000;

  constructor(
    private readonly tenants: IBffTenantResolver,
    private readonly oidcFor: (authority: string) => OidcClient,
    private readonly store: IBffSessionStore,
    private readonly o: ResolvedBffOptions,
    private readonly log: (msg: string, err?: unknown) => void = () => {},
  ) {}

  /** Returns the session with a valid access token, refreshing if near expiry; null if it can no longer be
   * kept valid (treat as logged out). A refresh still waiting for the identity provider after ten seconds is left
   * running, and the session is returned as it was while its access token is valid. Throws {@link BffRefreshUnavailableError} when the access token has
   * expired and cannot be renewed for now; the session is kept. */
  async ensureFresh(session: BffSession): Promise<BffSession | null> {
    // The ABSOLUTE session cap, enforced here rather than trusted to the store.
    //
    // `sessionLifetimeSeconds` (8 hours by default) is written onto the session as `expiresAt` and was
    // checked only by MemorySessionStore.get. The README tells a host running more than one instance to
    // implement IBffSessionStore "e.g. over Redis", and the obvious implementation —
    // `const j = await redis.get(k); return j ? JSON.parse(j) : null` — satisfies every documented
    // requirement while enforcing no expiry at all. In that deployment the 8-hour cap did not exist: a
    // session cookie captured, or left behind on a shared machine, authenticated /bff/user and the
    // token-injecting proxy indefinitely, because the coordinator kept the access token fresh forever.
    //
    // A store may still evict expired rows — it should, for retention — but the policy cannot depend on it.
    if (session.expiresAt <= Date.now()) {
      await atStore(session.sessionId, () => this.store.remove(session.sessionId));
      return null;
    }

    if (!this.needsRefresh(session)) return session;
    if (!session.refreshToken) return session.accessTokenExpiresAt > Date.now() ? session : null;

    const sessionId = session.sessionId;
    let flight = this.inflight.get(sessionId);
    if (!flight) {
      let becomeOverdue!: (asItWas: BffSession) => void;
      const overdue = new Promise<BffSession>((r) => { becomeOverdue = r; });
      flight = { done: this.doRefresh(sessionId, becomeOverdue), overdue };
      this.inflight.set(sessionId, flight);
      // `finally` returns a second promise that rejects along with `done`. Callers handle `done`; this one needs a
      // handler of its own, or a failed refresh is an unhandled rejection and Node ends the process.
      flight.done.finally(() => this.inflight.delete(sessionId)).catch(() => {});
    }
    return Promise.race([
      flight.done,
      flight.overdue.then((asItWas) =>
        this.isEnded(sessionId) ? null : unrefreshed(asItWas, RefreshCoordinator.RETRY_DELAY_MS)),
    ]);
  }

  /** Signs a session out: revokes its refresh token and removes it, without letting a refresh that is still
   * running, or a result held in memory, write it back. */
  async endSession(session: BffSession, tenant: BffTenantConfig | null): Promise<void> {
    const sessionId = session.sessionId;
    this.markEnded(sessionId);
    // Noted before the waits below: while they last, another session's failed write can take its place.
    const heldAtStart = this.held.get(sessionId);

    // Another replica's refresh is waited for, so that its write lands before the removal and not after.
    const locked = typeof this.store.acquireRefreshLock === 'function' && (await this.tryWaitForLock(sessionId));
    const failed = (text: string) => this.log('the session store failed during a sign-out', text);
    try {
      const stored = await atStore(sessionId, () => this.store.get(sessionId), failed);
      const held = this.held.get(sessionId) ?? heldAtStart;
      const refreshToken = held && (!stored || held.storedTokens.includes(stored.refreshToken!))
        ? held.session.refreshToken
        : (stored?.refreshToken ?? session.refreshToken);
      // Best-effort and bounded: the removal below must happen whatever the identity provider does.
      if (tenant && refreshToken) {
        await this.revokeQuietly(tenant, refreshToken, 'refresh-token revocation failed on sign-out');
      }
      await atStore(sessionId, () => this.store.remove(sessionId), failed);
      // Forgotten only once the session is removed: a sign-out that fails is tried again, and must find it.
      this.held.delete(sessionId);
    } finally {
      if (locked) await this.releaseLock(sessionId);
    }
  }

  /** Revokes, trying once more if the first attempt fails. The caller waits at most REVOKE_TIMEOUT_MS; what is still
   * outstanding then carries on without it. A `Retry-After` longer than what is left of that ends it after the first
   * attempt. Never rejects. */
  private async revokeQuietly(tenant: BffTenantConfig, refreshToken: string, failed: string): Promise<void> {
    const attempt = () => within(
      RefreshCoordinator.REVOKE_TIMEOUT_MS,
      this.oidcFor(tenant.authority).revoke(tenant.clientId, tenant.clientSecret, refreshToken),
    );
    const started = Date.now();
    const revocation = attempt()
      .catch((e) => {
        const asked = ((e instanceof BffTokenError ? e.retryAfterSeconds : undefined) ?? 0) * 1000;
        if (asked > 0 && asked > RefreshCoordinator.REVOKE_TIMEOUT_MS - (Date.now() - started)) throw e;
        return sleep(Math.max(asked, RefreshCoordinator.REVOKE_RETRY_DELAY_MS)).then(attempt);
      })
      .catch((e) => this.log(failed, e));
    await within(RefreshCoordinator.REVOKE_TIMEOUT_MS, revocation).catch(() => {});
  }

  /** Takes the lock within LOCK_WAIT_MS, or says no. Never fails a sign-out. */
  private async tryWaitForLock(sessionId: string): Promise<boolean> {
    const deadline = Date.now() + RefreshCoordinator.LOCK_WAIT_MS;
    try {
      while (!(await this.takeLock(sessionId, RefreshCoordinator.SIGN_OUT_LOCK_TTL_MS, RefreshCoordinator.LOCK_WAIT_MS))) {
        if (Date.now() >= deadline) return false;
        await sleep(100);
      }
      return true;
    } catch (e) {
      this.log('the refresh lock could not be taken for a sign-out', errorText(e, sessionId));
      return false;
    }
  }

  /** Asks for the lock and waits `ms` for the answer. A request given up on may still be granted, and a lock
   * nobody knows it holds would stand until it ran out: it is released when the answer comes. The release names no
   * holder, so not once `ttlMs` is up. */
  private async takeLock(sessionId: string, ttlMs: number, ms: number): Promise<boolean> {
    const askedAt = Date.now();
    const taking = atStore(sessionId, () => this.store.acquireRefreshLock!(sessionId, ttlMs));
    try {
      return await within(ms, taking);
    } catch (e) {
      taking
        .then((taken) => (taken && Date.now() - askedAt < ttlMs ? this.releaseLock(sessionId) : undefined))
        .catch(() => {}); // the caller has been told that the request failed
      throw e;
    }
  }

  private async releaseLock(sessionId: string): Promise<void> {
    if (typeof this.store.releaseRefreshLock !== 'function') return;
    // Bounded: the caller is waiting, and a lock that is not released expires on its own.
    try {
      await within(RefreshCoordinator.SAVE_TIMEOUT_MS, this.store.releaseRefreshLock(sessionId));
    } catch (e) {
      this.log('the refresh lock could not be released; it expires on its own', errorText(e, sessionId));
    }
  }

  private async doRefresh(sessionId: string, becomeOverdue: (asItWas: BffSession) => void): Promise<BffSession | null> {
    // Cross-replica gate, when the store offers one. The in-process Map above stops one instance from
    // redeeming twice; only this stops two instances from doing it. See IBffSessionStore.acquireRefreshLock.
    const locking = typeof this.store.acquireRefreshLock === 'function';
    let lockTakenAt: number | undefined;
    if (locking) {
      const deadline = Date.now() + RefreshCoordinator.LOCK_WAIT_MS;
      for (;;) {
        const askedAt = Date.now();
        if (await this.takeLock(sessionId, RefreshCoordinator.LOCK_TTL_MS, RefreshCoordinator.PREPARE_TIMEOUT_MS)) {
          lockTakenAt = askedAt;
          break;
        }
        // Another replica is redeeming. Wait for its result and use the session IT stored, rather than
        // redeeming the same token — which the IdP would read as a replay.
        const stored = await within(RefreshCoordinator.PREPARE_TIMEOUT_MS,
          atStore(sessionId, () => this.store.get(sessionId)));
        if (!stored) return null;
        if (!this.needsRefresh(stored)) return stored;
        // What this process holds could not be written, and the lock in the way may be one it could not release:
        // served without the lock, and written by the request that next takes it.
        const held = this.heldFor(stored);
        if (held && held.accessTokenExpiresAt > Date.now()) return this.isEnded(sessionId) ? null : held;
        // A holder that is alive but stuck. Never redeem alongside it.
        if (Date.now() >= deadline) return unrefreshed(stored, RefreshCoordinator.RETRY_DELAY_MS);
        await sleep(100);
      }
    }

    try {
      return await this.redeemAsync(sessionId, becomeOverdue, lockTakenAt);
    } finally {
      if (locking) await this.releaseLock(sessionId);
    }
  }

  private async redeemAsync(
    sessionId: string,
    becomeOverdue: (asItWas: BffSession) => void,
    lockTakenAt?: number,
  ): Promise<BffSession | null> {
    let current = await within(RefreshCoordinator.PREPARE_TIMEOUT_MS,
      atStore(sessionId, () => this.store.get(sessionId)));
    if (!current || this.isEnded(sessionId)) {
      // After a sign-out here, what is held is the sign-out's to revoke.
      if (!this.isEnded(sessionId)) this.held.delete(sessionId);
      return null;
    }

    // What the store may hold, which a write is checked against: what was just read, and, once a write of a held
    // session has been reported as failed, that session's token too, since the write may have landed.
    let storedTokens = [current.refreshToken!];
    const held = this.heldFor(current);
    if (held) {
      const saved = await this.trySave(held, storedTokens);
      if (saved.written) {
        if (!this.isEnded(sessionId)) this.held.delete(sessionId);
        if (!saved.session) return null;
        current = saved.session;
        storedTokens = [current.refreshToken!];
      } else {
        // Signed out during the last attempt: what is held is for the sign-out to revoke, not to be used.
        if (this.isEnded(sessionId)) return null;
        current = held;
        // A new array: a write that timed out may still be checking against the old one.
        storedTokens = [...storedTokens, held.refreshToken!];
      }
    }

    if (!this.needsRefresh(current)) return current;
    if (!current.refreshToken) return current.accessTokenExpiresAt > Date.now() ? current : null;

    const notBefore = this.notBefore.get(sessionId) ?? 0;
    if (notBefore > Date.now()) return unrefreshed(current, notBefore - Date.now());

    const tenant = await within(RefreshCoordinator.PREPARE_TIMEOUT_MS, this.tenants.resolve(current.tenantKey));
    if (!tenant) {
      // Tenant no longer resolvable (deprovisioned / config changed); can't refresh without its client creds.
      await this.removeDead(sessionId);
      return null;
    }

    if (lockTakenAt !== undefined && Date.now() - lockTakenAt > RefreshCoordinator.PREPARE_TIMEOUT_MS) {
      this.log('too little of the refresh lock is left; not redeeming');
      return unrefreshed(current, RefreshCoordinator.RETRY_DELAY_MS);
    }

    let r: TokenResult;
    const asItWas = current;
    const callersWait = setTimeout(() => becomeOverdue(asItWas), RefreshCoordinator.CALLER_WAIT_MS);
    try {
      const signal = AbortSignal.timeout(RefreshCoordinator.REDEMPTION_TIMEOUT_MS);
      r = await within(
        RefreshCoordinator.REDEMPTION_TIMEOUT_MS,
        this.oidcFor(tenant.authority).refresh(tenant.clientId, tenant.clientSecret, current.refreshToken, signal),
      );
    } catch (e) {
      // Answered: a removal that takes a while must not tell callers that the session still stands.
      clearTimeout(callersWait);
      if (rejectsGrant(e)) {
        await this.removeDead(sessionId);
        return null;
      }
      this.log(keptMessage(e), e);
      return unrefreshed(current, this.deferRetry(sessionId, e), e);
    } finally {
      clearTimeout(callersWait);
    }

    // The token presented is spent from here on: nothing may fail on the way to the write. A new object, because
    // the one the store handed out may be the one it holds, and changing that would pass for a write.
    this.notBefore.delete(sessionId);
    const redeemed: BffSession = {
      ...current,
      claims: { ...current.claims },
      accessToken: r.accessToken,
      refreshToken: r.refreshToken || current.refreshToken,
      idToken: r.idToken || current.idToken,
      accessTokenExpiresAt: Date.now() + r.expiresIn * 1000,
    };
    if (r.idToken) await this.refreshClaims(tenant, redeemed, r.idToken);

    const saved = await this.trySave(redeemed, storedTokens);
    // A sign-out during the last failing attempt is no different from one during a write that succeeds.
    if (!saved.written && !this.isEnded(sessionId)) {
      this.hold(redeemed, storedTokens);
      return redeemed;
    }

    this.held.delete(sessionId);
    if (!saved.session) {
      // Signed out while the redemption was in the air: nobody else knows the token it returned.
      await this.revokeQuietly(tenant, redeemed.refreshToken!, 'refresh-token revocation failed after a sign-out');
    }
    return saved.session;
  }

  /** Takes the session's claims from the refreshed id_token, if it verifies and is the session's own subject's;
   * on any failure the claims held stand. Never throws: the redeemed tokens still have to be saved. */
  private async refreshClaims(tenant: BffTenantConfig, session: BffSession, idToken: string): Promise<void> {
    try {
      const payload = await within(
        RefreshCoordinator.CLAIMS_TIMEOUT_MS,
        this.oidcFor(tenant.authority).verifyIdToken(idToken, tenant.clientId),
      );
      if ((typeof payload.sub === 'string' ? payload.sub : '') === session.subject) session.claims = extractClaims(payload);
      else this.log('the refreshed id_token is not for the session subject; claims kept');
    } catch (e) {
      this.log('the refreshed id_token could not be verified; claims kept', e);
    }
  }

  /** Writes a redeemed session, retrying. `written: false` means the store would not take it; otherwise
   * `session` is what the session now is, or null if it was signed out or removed meanwhile. */
  private async trySave(redeemed: BffSession, storedTokens: string[]): Promise<{ written: boolean; session: BffSession | null }> {
    for (let attempt = 0; ; attempt++) {
      let abandoned = false;
      try {
        const session = await within(RefreshCoordinator.SAVE_TIMEOUT_MS,
          this.save(redeemed, storedTokens, attempt > 0, () => abandoned));
        return { written: true, session };
      } catch (e) {
        abandoned = true;
        if (attempt >= RefreshCoordinator.SAVE_BACKOFF_MS.length) {
          this.log('the refreshed session could not be written; its tokens are held in memory until it can be',
            errorText(e, redeemed.sessionId));
          return { written: false, session: null };
        }
        await sleep(RefreshCoordinator.SAVE_BACKOFF_MS[attempt]!);
      }
    }
  }

  private async save(
    redeemed: BffSession, storedTokens: string[], retrying: boolean, abandoned: () => boolean,
  ): Promise<BffSession | null> {
    const sessionId = redeemed.sessionId;
    if (this.isEnded(sessionId)) {
      // A write reported as failed may have landed all the same.
      if (retrying) await this.store.remove(sessionId);
      return null;
    }

    // set() creates as well as replaces, so a session that has gone must not be written.
    const stored = await this.store.get(sessionId);
    // A read answered past the time limit may be older than what has been stored since, so nothing is written on it.
    if (!stored || abandoned()) return null;
    if (!storedTokens.includes(stored.refreshToken!)) return stored; // moved on since it was read; newer than this

    try {
      await this.store.set(redeemed);
    } finally {
      // Checked again after the write, reported as failed or not: a sign-out marks the session before removing
      // it, so either this sees the mark or the removal comes after the write.
      if (this.isEnded(sessionId)) await this.store.remove(sessionId);
    }
    return this.isEnded(sessionId) ? null : redeemed;
  }

  private async removeDead(sessionId: string): Promise<void> {
    this.held.delete(sessionId);
    // The session is dead whether or not the store can remove it, so the request is answered as signed out.
    try {
      await within(RefreshCoordinator.SAVE_TIMEOUT_MS, this.store.remove(sessionId));
    } catch (e) {
      this.log('a session that has ended could not be removed', errorText(e, sessionId));
    }
  }

  private heldFor(stored: BffSession): BffSession | undefined {
    this.purgeHeld();
    const held = this.held.get(stored.sessionId);
    if (!held) return undefined;
    if (held.storedTokens.includes(stored.refreshToken!)) return held.session;
    // The store has moved on, so what is held is older than what it has.
    this.held.delete(stored.sessionId);
    return undefined;
  }

  private hold(redeemed: BffSession, storedTokens: string[]): void {
    this.purgeHeld();
    this.held.delete(redeemed.sessionId); // re-inserted, so that it is the newest
    this.held.set(redeemed.sessionId, {
      session: redeemed,
      storedTokens,
      until: Math.min(Date.now() + RefreshCoordinator.HELD_LIFETIME_MS, redeemed.expiresAt),
    });
    while (this.held.size > RefreshCoordinator.MAX_HELD) this.held.delete(this.held.keys().next().value!);
  }

  private purgeHeld(): void {
    const now = Date.now();
    for (const [id, held] of this.held) if (held.until <= now) this.held.delete(id);
  }

  private markEnded(sessionId: string): void {
    const now = Date.now();
    if (this.ended.size >= RefreshCoordinator.MAX_ENDED) {
      for (const [id, until] of this.ended) if (until <= now) this.ended.delete(id);
      if (this.ended.size >= RefreshCoordinator.MAX_ENDED) this.ended.delete(this.ended.keys().next().value!);
    }
    this.ended.set(sessionId, now + RefreshCoordinator.ENDED_RETENTION_MS);
  }

  private isEnded(sessionId: string): boolean {
    return (this.ended.get(sessionId) ?? 0) > Date.now();
  }

  /** Puts off the session's next attempt, by longer if the provider asked for it, and returns by how long. */
  private deferRetry(sessionId: string, failure: unknown): number {
    const refusal = failure instanceof BffTokenError ? failure : undefined;
    const asked = refusal?.retryAfterSeconds;
    // A 503 naming a shorter wait is taken at its word: the provider may be holding the refresh token open to a
    // retry for only a few more seconds.
    const floor = refusal?.status === 503 && asked !== undefined
      ? RefreshCoordinator.MIN_RETRY_DELAY_MS
      : RefreshCoordinator.RETRY_DELAY_MS;
    const delay = Math.min(Math.max((asked ?? 0) * 1000, floor), RefreshCoordinator.MAX_RETRY_DELAY_MS);
    const now = Date.now();
    if (this.notBefore.size >= RefreshCoordinator.MAX_DEFERRED_SESSIONS) {
      for (const [id, until] of this.notBefore) if (until <= now) this.notBefore.delete(id);
    }
    if (this.notBefore.size < RefreshCoordinator.MAX_DEFERRED_SESSIONS)
      this.notBefore.set(sessionId, now + delay);
    return delay;
  }

  private needsRefresh(s: BffSession): boolean {
    return s.accessTokenExpiresAt - Date.now() <= this.o.refreshThresholdSeconds * 1000;
  }
}
