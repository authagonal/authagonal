import { createRemoteJWKSet, jwtVerify, type JWTPayload, type JWTVerifyGetKey } from 'jose';

/** URL-safe base64 of raw bytes (no padding). Portable (no Buffer), so it runs at the edge too. */
export function base64url(bytes: Uint8Array): string {
  let s = '';
  for (const b of bytes) s += String.fromCharCode(b);
  return btoa(s).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

/** A random URL-safe token (default 32 bytes) for state / nonce / PKCE verifier / session ids. */
export function randomToken(bytes = 32): string {
  return base64url(crypto.getRandomValues(new Uint8Array(bytes)));
}

/** PKCE S256 code challenge for a verifier. */
export async function codeChallenge(verifier: string): Promise<string> {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(verifier));
  return base64url(new Uint8Array(digest));
}

/**
 * Signature algorithms accepted on inbound tokens, shared by the callback `id_token` and the
 * back-channel logout token so the two cannot drift — the .NET BFF pins the identical set in
 * `BffEndpoints.AsymmetricSigningAlgorithms`, and parity between the two implementations is the
 * standing rule for this package.
 *
 * Symmetric algorithms are excluded because they are what makes key confusion possible: an `HS256`
 * token verified against a public key treats that public value as a shared secret. jose's
 * `createLocalJWKSet`/`createRemoteJWKSet` refuse to resolve a key for `HS*` or `none` anyway, so
 * this pin adds no protection jose does not already give — it makes the accepted set a property of
 * this code rather than of a dependency's internals, which is what the finding asked for.
 */
const ASYMMETRIC_SIGNING_ALGORITHMS = [
  'RS256', 'RS384', 'RS512',
  'PS256', 'PS384', 'PS512',
  'ES256', 'ES384', 'ES512',
];

export interface OidcMetadata {
  issuer: string;
  authorization_endpoint: string;
  token_endpoint: string;
  jwks_uri: string;
  end_session_endpoint?: string;
  revocation_endpoint?: string;
}

export interface TokenResult {
  accessToken: string;
  refreshToken?: string;
  idToken?: string;
  expiresIn: number;
}

/**
 * A token, refresh or discovery request that failed.
 *
 * On refresh this decides whether the session ends. It ends for a 4xx {@link status} whose {@link error} is
 * `invalid_grant` (RFC 6749 §5.2), and for an error that carries neither value. Anything else keeps the session
 * and is tried again later, as is any other exception. `invalid_client` is among what keeps it: it refuses the
 * BFF's own credentials and says nothing of the user's grant.
 */
export class BffTokenError extends Error {
  /**
   * @param status The HTTP status of the response, when there was one.
   * @param error The OAuth `error` code from the response body, when it had one.
   *
   * @param retryAfterSeconds The wait a 429 or 503 asked for in `Retry-After`, when it did.
   *
   * With neither a status nor a code, the error is read as the identity provider rejecting the grant, and
   * **ends the session**.
   */
  constructor(
    message: string,
    readonly status?: number,
    readonly error?: string,
    readonly retryAfterSeconds?: number,
  ) {
    super(message);
  }
}

/** The seconds a `Retry-After` on a 429 or 503 asks for, given as a number or a date (RFC 9110 §10.2.3). */
function retryAfterSeconds(res: Response): number | undefined {
  const value = res.status === 429 || res.status === 503 ? res.headers.get('retry-after')?.trim() : undefined;
  if (!value) return undefined;
  if (/^\d+$/.test(value)) return Number(value);
  const until = Date.parse(value);
  return Number.isNaN(until) ? undefined : Math.max(0, Math.ceil((until - Date.now()) / 1000));
}

/** The `error` member of an OAuth error response; undefined for a body that is not one. */
function oauthError(body: string): string | undefined {
  try {
    const error = (JSON.parse(body) as { error?: unknown } | null)?.error;
    return typeof error === 'string' ? error : undefined;
  } catch {
    return undefined;
  }
}

/**
 * The two trust-anchor checks on a discovery document, before anything in it is believed.
 *
 * The document is the trust anchor for the whole connection: `issuer` becomes the `issuer` option passed to
 * `jwtVerify`, and `jwks_uri` supplies the keys that verification uses. Both halves of that comparison came
 * from the same document, so anyone able to answer the metadata URL could mint an id_token for any `sub` and
 * be issued a BFF session for that user. `requireHttps` in the .NET twin — and nothing at all here — bounded
 * only the metadata address.
 *
 * 1. **Issuer binding (OIDC Discovery §4.3).** The declared `issuer` MUST equal the authority the document was
 *    fetched from. This is the check that closes the bypass, and it holds whatever the scheme is.
 * 2. **No endpoint weaker than the authority.** For an https authority, every endpoint the document names must
 *    be https. An http authority is left alone on purpose: reaching an identity server on a private address is
 *    a supported topology, and that deployment has already accepted plaintext — what it has not accepted is
 *    being downgraded by a value the document chose. A plaintext `revocation_endpoint` is not refused here but
 *    removed from the document (`dropPlaintextRevocationEndpoint`), so nothing is sent to it.
 *
 * Mirrors `BffOidcConfig.Validate` in the .NET package. Exported so the check is testable on its own.
 */
export function assertTrustedMetadata(authority: string, m: OidcMetadata): void {
  const declared = (m.issuer ?? '').replace(/\/+$/, '');
  if (declared.toLowerCase() !== authority.toLowerCase()) {
    throw new BffTokenError(
      `OIDC discovery issuer mismatch: the document for authority '${authority}' declares issuer ` +
        `'${m.issuer}'. Per OIDC Discovery §4.3 they must match. Refusing rather than trusting an issuer ` +
        `the configured authority does not vouch for — the id_token is validated against this value, so ` +
        `accepting it would let whoever served the document authenticate as any user.`,
      200,
    );
  }

  if (!authority.toLowerCase().startsWith('https://')) return;

  const endpoints: [string, string | undefined][] = [
    ['jwks_uri', m.jwks_uri],
    ['token_endpoint', m.token_endpoint],
    ['authorization_endpoint', m.authorization_endpoint],
    ['end_session_endpoint', m.end_session_endpoint],
  ];

  for (const [name, endpoint] of endpoints) {
    if (!endpoint) continue;
    let parsed: URL;
    try {
      parsed = new URL(endpoint);
    } catch {
      throw new BffTokenError(`OIDC discovery document declared an unparseable ${name} ('${endpoint}').`, 200);
    }
    if (parsed.protocol !== 'https:') {
      throw new BffTokenError(
        `OIDC discovery document for https authority '${authority}' declared a non-https ${name} ` +
          `('${endpoint}'). That would move the signing keys, the client secret, the authorization code or ` +
          `the id_token over cleartext on a connection the operator configured as https.`,
        200,
      );
    }
  }
}

/** Talks to one tenant's OIDC endpoints: discovery + JWKS (cached, rotation-aware via jose), token exchange,
 * refresh, revocation, and id_token / logout_token verification. Bound to an authority only — the confidential
 * client credentials (and the expected audience) are passed per call, so a single-authority instance serves
 * whichever client a multi-tenant BFF resolves for it. Mirrors the .NET `BffOidcConfig` + `AuthagonalTokenClient`
 * split. Cache one per authority via {@link oidcClientCache}. */
export class OidcClient {
  private metadata?: OidcMetadata;
  private jwks?: JWTVerifyGetKey;
  private fetchedAt = 0;
  private static readonly TTL_MS = 60 * 60 * 1000;
  /** How long after a failed re-fetch before the next one, while the cached document is being served. */
  private static readonly REFETCH_PAUSE_MS = 5_000;
  private refetchNotBefore = 0;
  private static readonly DISCOVERY_TIMEOUT_MS = 10_000;
  private static readonly REVOKE_TIMEOUT_MS = 2_000;
  private warnedRevocationEndpoint?: string;

  constructor(private readonly authority: string) {}

  /** The discovery document. A re-fetch that fails, or returns a document that is refused, leaves the last
   * good one in use. */
  private async meta(): Promise<OidcMetadata> {
    const cached = this.metadata;
    const now = Date.now();
    if (cached && (now - this.fetchedAt < OidcClient.TTL_MS || now < this.refetchNotBefore)) return cached;
    try {
      return await this.fetchMetadata();
    } catch (e) {
      if (!cached) throw e;
      this.refetchNotBefore = Date.now() + OidcClient.REFETCH_PAUSE_MS;
      return cached;
    }
  }

  private async fetchMetadata(): Promise<OidcMetadata> {
    const res = await fetch(`${this.authority}/.well-known/openid-configuration`, {
      signal: AbortSignal.timeout(OidcClient.DISCOVERY_TIMEOUT_MS),
    });
    if (!res.ok) throw new BffTokenError(`OIDC discovery failed: ${res.status}`, res.status);
    const m = (await res.json()) as OidcMetadata;
    assertTrustedMetadata(this.authority.replace(/\/+$/, ''), m);
    this.dropPlaintextRevocationEndpoint(m);
    this.metadata = m;
    this.fetchedAt = Date.now();
    this.jwks = createRemoteJWKSet(new URL(m.jwks_uri));
    return m;
  }

  /** A plaintext `revocation_endpoint` under an https authority is removed from the document rather than
   * refusing all of it: revocation is best-effort, and nothing else depends on that endpoint. */
  private dropPlaintextRevocationEndpoint(m: OidcMetadata): void {
    const endpoint = m.revocation_endpoint;
    if (!endpoint || !this.authority.toLowerCase().startsWith('https://')) return;
    try {
      if (new URL(endpoint).protocol === 'https:') return;
    } catch { /* unparseable: dropped with the rest */ }

    delete m.revocation_endpoint;
    if (this.warnedRevocationEndpoint === endpoint) return;
    this.warnedRevocationEndpoint = endpoint;
    console.warn(
      `[authagonal-bff] OIDC discovery for https authority ${this.authority} names a non-https ` +
        `revocation_endpoint (${endpoint}). It is not used: refresh tokens are not revoked at logout.`,
    );
  }

  async authorizationEndpoint(): Promise<string> { return (await this.meta()).authorization_endpoint; }
  async endSessionEndpoint(): Promise<string | undefined> { return (await this.meta()).end_session_endpoint; }

  async exchangeCode(clientId: string, clientSecret: string, code: string, redirectUri: string, codeVerifier: string): Promise<TokenResult> {
    const m = await this.meta();
    return this.postToken(m.token_endpoint, {
      grant_type: 'authorization_code', code, redirect_uri: redirectUri, code_verifier: codeVerifier,
      client_id: clientId, client_secret: clientSecret,
    });
  }

  async refresh(clientId: string, clientSecret: string, refreshToken: string, signal?: AbortSignal): Promise<TokenResult> {
    const m = await this.meta();
    return this.postToken(m.token_endpoint, {
      grant_type: 'refresh_token', refresh_token: refreshToken,
      client_id: clientId, client_secret: clientSecret,
    }, signal);
  }

  /** Rejects when the provider answers 5xx or 429, or not at all, so that the caller can try again. Any other
   * refusal is final: it is logged, with the status only, and the promise resolves. */
  async revoke(clientId: string, clientSecret: string, refreshToken: string): Promise<void> {
    const m = await this.meta();
    if (!m.revocation_endpoint) return;
    const res = await fetch(m.revocation_endpoint, {
      signal: AbortSignal.timeout(OidcClient.REVOKE_TIMEOUT_MS),
      method: 'POST',
      headers: { 'content-type': 'application/x-www-form-urlencoded' },
      body: new URLSearchParams({ token: refreshToken, token_type_hint: 'refresh_token', client_id: clientId, client_secret: clientSecret }),
    });
    if (res.status >= 500 || res.status === 429) {
      throw new BffTokenError(`Revocation endpoint returned ${res.status}.`, res.status, undefined, retryAfterSeconds(res));
    }
    if (!res.ok) {
      console.warn(
        `[authagonal-bff] refresh-token revocation failed: the revocation endpoint returned ${res.status}. ` +
          'The token was not revoked.',
      );
    }
  }

  private async postToken(endpoint: string, form: Record<string, string>, signal?: AbortSignal): Promise<TokenResult> {
    const res = await fetch(endpoint, {
      signal,
      method: 'POST',
      headers: { 'content-type': 'application/x-www-form-urlencoded' },
      body: new URLSearchParams(form),
    });
    const text = await res.text();
    if (!res.ok) {
      throw new BffTokenError(
        `Token endpoint returned ${res.status}: ${text}`, res.status, oauthError(text), retryAfterSeconds(res));
    }
    const json = JSON.parse(text) as { access_token?: string; refresh_token?: string; id_token?: string; expires_in?: number };
    if (!json.access_token) throw new BffTokenError('Token response did not contain an access_token.', res.status);
    return { accessToken: json.access_token, refreshToken: json.refresh_token, idToken: json.id_token, expiresIn: json.expires_in ?? 3600 };
  }

  /** Verifies an id_token, from a login or a refresh, with the checks `Authagonal.Bff` makes on it: signature,
   * issuer, audience, `nbf`, and `exp` required, with five minutes of clock skew. The caller checks `nonce` at
   * login and that `sub` is the session's at refresh. */
  async verifyIdToken(idToken: string, clientId: string): Promise<JWTPayload> {
    const m = await this.meta();
    const { payload } = await jwtVerify(idToken, this.jwks!, {
      issuer: m.issuer,
      audience: clientId,
      algorithms: ASYMMETRIC_SIGNING_ALGORITHMS,
      requiredClaims: ['exp'],
      clockTolerance: CLOCK_SKEW_SECONDS,
    });
    if (payload.nbf !== undefined && payload.nbf > payload.exp!) throw new Error('id_token nbf is after its exp');
    return payload;
  }

  /**
   * Verifies a back-channel Logout Token. The caller checks `events` and the absence of `nonce`.
   *
   * A Logout Token carries no `exp` (OIDC Back-Channel Logout 1.0 §2.4 forbids relying on one), so
   * signature + issuer + audience alone made a captured token valid FOREVER: anyone who obtained one
   * could log the user out at will, indefinitely. The .NET BFF has bounded `iat` since 0.20.0; this
   * implementation did not, so a TypeScript host had a permanent denial-of-service primitive against
   * every session it had ever ended.
   *
   * `iat` is what bounds it. `nbf` and `exp`, when present, get the same five minutes of clock skew, so
   * a token is accepted for no longer than its `iat` allows.
   */
  async verifyLogoutToken(logoutToken: string, clientId: string): Promise<JWTPayload> {
    const m = await this.meta();
    const { payload } = await jwtVerify(logoutToken, this.jwks!, {
      issuer: m.issuer,
      audience: clientId,
      algorithms: ASYMMETRIC_SIGNING_ALGORITHMS,
      clockTolerance: CLOCK_SKEW_SECONDS,
    });

    const iat = payload.iat;
    if (typeof iat !== 'number') {
      throw new Error('logout token has no iat');
    }

    const ageSeconds = Math.abs(Date.now() / 1000 - iat);
    if (ageSeconds > LOGOUT_TOKEN_MAX_AGE_SECONDS) {
      throw new Error('logout token is outside its freshness window');
    }

    return payload;
  }
}

/**
 * How far a Logout Token's `iat` may be from now. Generous enough for ordinary clock skew between
 * the OP and this host, tight enough that a captured token stops working in minutes rather than
 * never.
 */
const LOGOUT_TOKEN_MAX_AGE_SECONDS = 300;

/** The .NET token validator's default. */
const CLOCK_SKEW_SECONDS = 300;

/** Returns a memoized {@link OidcClient} per authority, so a multi-tenant BFF discovers each tenant's auth host
 * once and reuses its cached metadata + JWKS. Mirrors the .NET `BffOidcConfig` per-authority dictionary. */
export function oidcClientCache(): (authority: string) => OidcClient {
  const byAuthority = new Map<string, OidcClient>();
  return (authority: string) => {
    const key = authority.replace(/\/+$/, '');
    let c = byAuthority.get(key);
    if (!c) byAuthority.set(key, (c = new OidcClient(key)));
    return c;
  };
}
