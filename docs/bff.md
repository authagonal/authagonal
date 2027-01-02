---
layout: default
title: Backend-for-Frontend (BFF)
---

# Backend-for-Frontend (BFF)

A browser SPA that holds an access or refresh token in JavaScript-reachable storage exposes both to XSS. The BFF is a **confidential OIDC client you host on your own backend**. It runs the authorization-code + PKCE flow server-side, keeps the tokens in a server-side session, and gives the browser nothing but an httpOnly session cookie. Calls from the SPA to your APIs go through the BFF's proxy, which attaches the session's access token on the way out.

It ships twice, speaking the same protocol:

| Package | For | Source |
|---|---|---|
| `Authagonal.Bff` (NuGet) | ASP.NET Core hosts | `src/Authagonal.Bff/` |
| `@authagonal/bff` (npm) | Express and Next.js (App Router) | `bff-lib/` |

The BFF is an ordinary confidential client of the auth host: it uses OIDC discovery and the authorize, token, revocation and end-session endpoints, so all it needs from the auth host is a registered client.

## 1. Register a BFF client

The client must be **confidential** (it has a secret), require PKCE, and be allowed `offline_access` if you want server-side refresh. Register:

- redirect URI `https://app.example.com/bff/callback`
- post-logout redirect URI `https://app.example.com/` (and `https://app.example.com/bff/logout-callback` if you use `returnUrl` on logout, see [Logout](#logout))

For subject-wide "log out everywhere" via [back-channel logout](index#key-features), register the client with `BackChannelLogoutSessionRequired = false`. The BFF accepts logout tokens carrying `sid` or only `sub`.

## 2. Wire it up (.NET)

```csharp
builder.Services.AddAuthagonalBff(o =>
{
    o.Authority    = "https://auth.example.com";
    o.ClientId     = builder.Configuration["Bff:ClientId"]!;
    o.ClientSecret = builder.Configuration["Bff:ClientSecret"]!;
    o.Scope        = ["openid", "profile", "email", "offline_access"];
    o.PostLogoutRedirectUri = "https://app.example.com/";
});

var app = builder.Build();
app.UseForwardedHeaders();   // required behind a reverse proxy or ingress
app.MapAuthagonalBff();
app.MapFallbackToFile("index.html");
app.Run();
```

`UseForwardedHeaders` matters: behind a TLS-terminating proxy the BFF sees plain http, so without it the `__Host-` session cookie is written without `Secure` and browsers drop it. See [Installation](installation#production-security-checklist) for declaring the proxy.

### Node (Express)

```ts
import { authagonalBff } from '@authagonal/bff/express';

app.set('trust proxy', 1);
app.use(authagonalBff({
  authority: 'https://auth.example.com',
  clientId: process.env.BFF_CLIENT_ID!,
  clientSecret: process.env.BFF_CLIENT_SECRET!,
  scope: ['openid', 'profile', 'email', 'offline_access'],
  cookieSecret: process.env.BFF_COOKIE_SECRET!,   // encrypts the session cookie
  postLogoutRedirectUri: 'https://app.example.com/',
}));
```

For Next.js use `createBffRoute` from `@authagonal/bff/next` in `app/bff/[...bff]/route.ts`. See `bff-lib/README.md` for both.

## Endpoints

Mounted under `BasePath` (default `/bff`).

| Route | Purpose |
|---|---|
| `GET /bff/login?returnUrl=/` | Starts login: sets a per-login correlation cookie and redirects to `/connect/authorize` with PKCE (`S256`), `state` and `nonce`. |
| `GET /bff/callback` | The OIDC redirect URI (`CallbackPath`). Exchanges the code and creates the session. |
| `GET /bff/user` | `{ isAuthenticated, claims, sessionExpiresAt }`. Needs the anti-forgery header. Always `Cache-Control: no-store`. |
| `GET\|POST /bff/logout` | Ends the session locally and at the auth host. A `POST` needs the anti-forgery header; a `GET` is a plain navigation. |
| `GET /bff/logout-callback` | Landing for the end-session round trip when logout was given a `returnUrl`. |
| `POST /bff/backchannel-logout` | Server-to-server consumer for OIDC back-channel logout. Authenticated by the signed logout token, so it takes no CSRF header. |
| `GET /bff/ws-ticket` | Opt-in (`WsTicketsEnabled`), .NET only. See [WebSocket Auth](websocket-auth). |
| `GET /bff/token?resource=...` | Opt-in (`TokenEndpointEnabled`), .NET only. See [Exchanged tokens for another origin](#exchanged-tokens-for-another-origin). |
| `ANY /bff/api/**` | The token-injecting proxy. Mapped only when `Upstreams` is non-empty. |

`claims` on `/bff/user` is a flat string map of the id_token's claims, minus protocol machinery (`iss`, `aud`, `exp`, `iat`, `nbf`, `nonce`, `at_hash`, `c_hash`, `s_hash`, `azp`, `jti`, `sid`, `auth_time`, `acr`, `amr`, `typ`). Array claims such as `roles` and `groups` are space-joined. The claims are re-read from every refreshed id_token, so a role granted after login reaches the SPA at the next refresh rather than the next login.

## From the browser

Every non-navigation call carries a static header, which defends against CSRF alongside `SameSite=Lax`. Any value is accepted; only its presence is checked.

```js
const me = await fetch('/bff/user', { headers: { 'X-Authagonal-Bff': '1' } }).then(r => r.json());
if (!me.isAuthenticated) location.href = '/bff/login?returnUrl=' + encodeURIComponent(location.pathname);
```

Log in and out by **navigating** (`location.href = '/bff/login'`), not by `fetch`. The header name is `AntiForgeryHeader`.

## The proxy

Configure upstreams and the SPA calls `/bff/api/<prefix>/...`:

```csharp
o.Upstreams.Add(new BffUpstream
{
    Prefix = "/orders",
    TargetBaseUrl = "https://api.internal.example.com",
});
```

The proxy requires the anti-forgery header and a live session, refreshes the access token if it is within `RefreshThresholdSeconds` of expiry, forwards the request with `Authorization: Bearer`, and streams the response back. The session cookie is never forwarded. Inbound `X-Forwarded-*`, `Forwarded` and `X-Real-IP` headers are stripped and re-asserted from the BFF's own state, so a script in the SPA cannot vouch for a client IP or scheme. Redirects from the upstream are relayed to the browser rather than followed.

Per upstream (`BffUpstream`):

| Property | Meaning |
|---|---|
| `Prefix` | Path after `/bff/api` that selects this upstream. |
| `TargetBaseUrl` | Where matched requests are forwarded. |
| `StripPrefix` | Drop the matched prefix before appending to the target. Lets one BFF fan out to several backends sharing a path namespace. |
| `RequiredAuthority` | `"type:action"` pairs. The proxy checks the outgoing token's RFC 9396 `authorization_details` and returns 403 unless every pair is permitted. See [Agentic Auth](agentic-auth). |
| `AuthorityLocation` | The `locations` root this upstream is known by, when it differs from `TargetBaseUrl`. |
| `StrictAuthority` | Refuse the call when a grant carries a constraint the proxy cannot evaluate, instead of passing it through. |

Related options: `AllowAnonymousProxyRequests` forwards a request with no session (or one whose refresh was rejected) without an `Authorization` header instead of answering 401, for APIs that decide for themselves. A route gated by `RequiredAuthority` is never anonymous. `ExchangeRoutes` binds proxy routes to an [RFC 8693 exchange](agentic-auth), so the upstream receives a downscoped, context-bound token instead of the session's primary one: each route has a `PathPattern` with exactly one placeholder (the only supported constraint is `:guid`), the captured segment is sent as the exchange parameter, and a denied exchange is a 403 (one that [could not be completed](#exchange-failures) is a 503). An unknown constraint fails at startup rather than silently forwarding the broader token.

## When the identity provider is unavailable

A session ends on refresh only when the token endpoint answers a 4xx whose OAuth `error` is `invalid_grant` ([RFC 6749 §5.2](https://www.rfc-editor.org/rfc/rfc6749#section-5.2)). Anything else (a 5xx, 408, 429 or other 4xx, `invalid_client` and `unauthorized_client` included, a network, DNS or TLS failure, a timeout, a body that is not JSON) keeps the session, and a refusal that names an `error` is logged as a warning with that code. A disabled client's sessions staying signed in this way, although it gets no new logins, is intended. Refresh starts `RefreshThresholdSeconds` before expiry, so the current access token goes on being used until it actually expires. After that:

| Path | Answer |
| --- | --- |
| `/bff/user` | 200, `isAuthenticated: true`, the claims held on the session. No token leaves by this route. |
| `/bff/api/**` | 503 with `Retry-After`, also with `AllowAnonymousProxyRequests`. The expired token is never forwarded. |
| `/bff/ws-ticket`, `/bff/token` (.NET) | 503 with `Retry-After`. |
| `/bff/logout` | Signs out as usual: the session is removed and the cookie cleared. Revocation is tried twice, and the sign-out waits at most 2 seconds for it. If the `end_session_endpoint` cannot be looked up, the answer is the one for a provider that has none, so the provider's own session stays. |

Apart from logout, the session cookie is left alone in every case, and the session's own lifetime cap still applies: an expired session is signed out whether or not the provider is up. After a failure, one process does not retry the same session for 5 seconds, or, when a 429 or 503 carries `Retry-After`, until that time, up to 60 seconds. A 503 that names less than 5 seconds is followed, down to 1 second, so that a retry still inside the server's reuse grace window is not held past it; a 429 that names less still waits 5.

A cached discovery document stays in use when fetching it again fails, or returns a document that does not pass the issuer and https checks. After a failed fetch the next attempt waits 5 seconds. After a refused document Node waits 5 seconds too; .NET asks again at once, then at most every 5 minutes until a document passes. One case is different in .NET: a re-fetched document with an `http` `jwks_uri` under an `https` authority counts as a failed fetch, not as a refused document. A non-`https` `revocation_endpoint` under an `https` authority does not get the document refused: that endpoint alone is ignored, with a warning naming it, and logout then revokes nothing at the provider.

A custom `ITokenClient` chooses which side a failure falls on: throw `BffTokenException(message, statusCode, error)`. The message-only constructor is read as a rejected grant and ends the session. A Node host that calls `RefreshCoordinator.ensureFresh` itself must handle `BffRefreshUnavailableError`.

## When a refresh is interrupted

A refresh token is rotated: redeeming it spends it. So once the BFF has sent one, the result is carried through to the session store:

- The refresh does not stop when the request that started it is aborted.
- Requests wait 10 seconds for the token call. After that they get the current access token while it is still valid, else 503 with `Retry-After`, and the call carries on without them: its answer is stored like a prompt one, and the instance starts no second redemption for the session meanwhile.
- The token call itself is given up after 60 seconds, even if the `HttpClient` allows longer (a shorter `HttpClient` or `fetch` timeout still applies). A custom `ITokenClient.RefreshAsync` should honour its cancellation token: a result that arrives after the 60 seconds is discarded.
- Stopping the process can still lose a refresh. A .NET host that stops drains the requests still waiting, but does not wait for a token call whose requests have all been answered. In Node, a process that exits loses the call; `server.close()` without `process.exit` lets it finish. On a host that suspends or stops a function once its response is sent (serverless hosting of the Next.js adapter), a token call that outlives its requests may not finish or be stored. After a lost refresh, the next one presents a spent token.
- A failed session write is retried. If it still fails, the new tokens are held in memory (at most 1000 sessions, for at most 10 minutes) and written by a later request that reaches the same instance. Another instance cannot see them, and an instance that stops loses them; either way the next refresh presents a spent token.
- A session signed out through `/bff/logout` on the same instance while its refresh was running is not written back. Other removals are covered below.

`IBffSessionStore.SetAsync` creates as well as replaces, so the BFF reads the session immediately before writing it. Between those two calls, a removal made by another instance can still be overwritten. A cross-replica lock makes that less likely for `/bff/logout`, but does not rule it out: the sign-out waits 5 seconds for the lock and then removes the session anyway, so a session write in progress at that moment can bring the session back, and so can one that stalls for longer than 3 seconds and lands after the lock was released. Back-channel logout does not take the lock, so its removal can be overwritten by any instance; the .NET default store's kill markers cover it. Only a store that refuses a write for a removed session rules all of this out; one that honours the cancellation token (.NET) or cancels a write itself within 3 seconds makes it less likely.

## Logout

`/bff/logout` revokes the session's refresh token (best effort), removes the session, clears the cookie, and redirects to the auth host's end-session endpoint with the session's `id_token_hint`. With no session there is nothing to end at the auth host, so it redirects straight to `PostLogoutRedirectUri`. With a `returnUrl`, the auth host redirects back to `/bff/logout-callback`, which re-validates the target against `ReturnUrlAllowlist` and redirects there. Register that callback as a post-logout redirect URI for the client. A revocation the auth host answers with a 5xx or a 429, or does not answer, is tried once more; if that fails too, a warning without the token is logged. The second attempt comes 500 ms after the first, or after the `Retry-After` of a 429 or 503 where that is longer; where `Retry-After` asks for longer than what is left of the 2 seconds below, there is no second attempt and the warning is logged at once. Any other refusal (a 400 or 401, for a wrong client secret say) is not sent again: a warning with the status code is logged, and the token is not revoked. The sign-out waits at most 2 seconds for the revocation, so a second attempt still outstanding then carries on after the response.

Back-channel logout removes sessions server-side: by `sid` when the logout token has one, otherwise every session for the `sub`. Removals are scoped to the tenant whose issuer signed the token, because `sub` is unique only within an issuer. The logout token must carry `iat` and be recent.

## Options reference (.NET)

| Option | Default | Notes |
|---|---|---|
| `Authority`, `ClientId`, `ClientSecret` | required | Not required when `TenantQueryParam` is set. |
| `Scope` | `openid profile offline_access` | `offline_access` enables refresh. |
| `BasePath` | `/bff` | |
| `CallbackPath` | `/bff/callback` | Must equal the registered redirect URI. |
| `CookieName` | `__Host-agbff` | The `__Host-` prefix forces Secure, `Path=/` and no Domain, so it needs https. Override for local http development. |
| `SessionLifetime` | 8 hours | Absolute cap regardless of refreshes. |
| `PersistentCookie` | `false` | When true the cookie gets a `Max-Age` bounded to `SessionLifetime` and survives a browser restart ("stay signed in"). Back-channel logout still ends the session. |
| `CorrelationLifetime` | 30 minutes | How long a login may take between `/bff/login` and the callback. Covers sign-up, verification email, sign-in. |
| `RefreshThresholdSeconds` | 60 | |
| `ReturnUrlAllowlist` | empty | Origins a non-relative `returnUrl` may target. Relative paths are always allowed; anything else becomes `/`. |
| `LoginPassthroughParams` | empty | Query parameter names copied from `/bff/login` to `/connect/authorize` (for example `idp_hint`). The standard parameters always win. |
| `AntiForgeryHeader` | `X-Authagonal-Bff` | |
| `PostLogoutRedirectUri` | none | |
| `WsTicketsEnabled`, `WsTicketLifetime`, `TicketExchangeParams` | off, 30 s, empty | See [WebSocket Auth](websocket-auth). |
| `TokenEndpointEnabled`, `TokenEndpointResources`, `TokenEndpointExchangeParams` | off, empty, empty | Enabling it with no resources fails at startup. |
| `Upstreams`, `ExchangeRoutes`, `AllowAnonymousProxyRequests` | empty, empty, `false` | See [The proxy](#the-proxy). |
| `TenantQueryParam` | none | Multi-tenant mode, below. |

`SessionMode` has only `Store` implemented; `Stateless` is reserved and fails at startup.

The Node package takes the camelCase equivalents of `authority`, `clientId`, `clientSecret`, `scope`, `basePath`, `callbackPath`, `cookieName`, `refreshThresholdSeconds`, `returnUrlAllowlist`, `postLogoutRedirectUri`, `antiForgeryHeader`, `sessionLifetimeSeconds`, `upstreams` and `tenantQueryParam`, plus `cookieSecret`, `sessionStore`, `cookieProtector`, `tenantResolver` and `clientIp`. It does not have the websocket-ticket or token endpoints.

## Sessions and running more than one instance

Sessions are stored through `IBffSessionStore`. The default is `IDistributedCache`, in memory unless you register a real cache (Redis, for example) **before** `AddAuthagonalBff`.

A shared cache is not enough on its own. The refresh single-flight is per process, while the session and its rotating refresh token live in the shared cache. Two replicas can read the same session, both find it needs refreshing, and both redeem the same refresh token. The auth host reads the second redemption as a stolen-token replay and revokes the whole grant family, signing the user out everywhere. Supply a cross-replica lock one of two ways:

- **Register an `ILeaseProvider`** (any backend). The Azure, AWS and SQL providers ship one through `AddAuthagonalClustering`. See [Scaling](scaling).
- **Implement `IBffRefreshLockStore` on your session store** (`TryAcquireRefreshLockAsync(sessionId, ttl)` and `ReleaseRefreshLockAsync`). It is a conditional write with a TTL, for example `SET NX PX` on Redis. The default store cannot offer it because `IDistributedCache` has no set-if-absent. The Node session store carries the equivalent `acquireRefreshLock` / `releaseRefreshLock`.

The lock is held for the whole refresh. An `ILeaseProvider` lease is taken for 30 seconds and renewed every 10. `IBffRefreshLockStore` and the Node lock cannot be extended, so they are asked for 90 seconds (30 for a logout). A lock that is left behind, by an instance that dies holding it or by a release that fails, delays that session's next refresh by up to 30 seconds with a lease and 90 with the other two, on an instance whose release failed as much as on the others; requests get the current access token meanwhile, or 503 once it has expired. An instance holding new tokens it could not write goes on serving them while their access token lasts, without waiting for the lock. A lock granted to a request that had already been given up on is released when the answer arrives.

With neither, the deployment relies on the auth host's `Auth:RefreshTokenReuseGraceSeconds`, which defaults to 0 (strict) in the Server host. The BFF logs a warning at startup when the session store looks shared and no lock is present.

An `ILeaseProvider` lease is named after the tenant and the SHA-256 of the session id (`bff-refresh:<tenant>:<sha256>`); earlier releases used the session id itself. During a rolling upgrade, old and new instances therefore take different leases and do not exclude each other. If one of each refreshes the same session at once, both redeem the same refresh token. With `Auth:RefreshTokenReuseGraceSeconds` at 0 (the Server default), the auth host reads the second redemption as a replay: it revokes the tokens it issued to that client for that user, and the BFF signs the session out. With a grace window set, the second request is given the tokens the first one was issued. Set one for the length of the upgrade, or stop the old instances before starting the new ones. `IBffRefreshLockStore` and the Node lock are unchanged. Once no old instance is running, the leases under the old names can be deleted; those names contain session ids.

A custom `IBffSessionStore` must honour the `tenantKey` argument on `RemoveBySidAsync` and `RemoveBySubjectAsync`. The other seams are `ICookieProtector` (default: ASP.NET Data Protection) and `ITokenClient`.

## Many tenants from one BFF

Set `TenantQueryParam` (for example `"slug"`) and register an `IBffTenantResolver`. `/bff/login?slug=acme` resolves the tenant's `BffTenantConfig` (authority, client id, secret, scope), the key is stored on the session so later requests re-resolve it, and back-channel logout resolves the tenant from the token's `iss` through `ResolveByIssuerAsync`. With `TenantQueryParam` unset the BFF is single-tenant and the static options are used.

## Exchanged tokens for another origin

The cookie model cannot reach a resource server on a different origin (an iframe app the SPA embeds, say). `TokenEndpointEnabled` adds `GET /bff/token?resource=<audience>`, which returns `{ accessToken, expiresInSeconds }` for an RFC 8693 **exchanged** token: addressed to one resource from `TokenEndpointResources` (anything else is a 400 `resource_not_allowed`), bound to any `TokenEndpointExchangeParams` values on the query, and short-lived. The browser never receives the session's primary token, and should keep the exchanged one in memory only. The tenant client needs the token-exchange grant and must declare the resources as its audiences. A denied exchange is a 403.

### Exchange failures

This applies to the proxy's `ExchangeRoutes`, `/bff/ws-ticket` and `/bff/token`. A 5xx, 408 or 429 from the token endpoint, a network failure, a timeout, or a 2xx body that cannot be read is answered 503 with `Retry-After`, and the session is kept. Every other answer (any other 4xx, whatever its `error`, and the message-only `BffTokenException` from a custom `ITokenClient`) is a 403, logged at Warning with the status and error code. Neither is cached.
