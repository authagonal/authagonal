# @authagonal/bff

Backend-for-Frontend (BFF) for SPAs that authenticate with **Authagonal**, for Node — Express and
Next.js.

Your React/Vue/Svelte app should never hold access or refresh tokens: anything in JS-reachable storage
is exposed to XSS. This package is a confidential OIDC client you run on your own backend. It runs the
authorization-code + PKCE flow server-side, keeps the tokens in a server-side session, and gives the
browser nothing but an httpOnly session cookie — the pattern the IETF *OAuth 2.0 for Browser-Based
Apps* BCP recommends. It's the Node twin of the .NET `Authagonal.Bff` package and speaks the same
protocol.

```
npm install @authagonal/bff
```

## Express

```ts
import express from 'express';
import { authagonalBff } from '@authagonal/bff/express';

const app = express();
app.set('trust proxy', 1); // if behind a reverse proxy / ingress

app.use(authagonalBff({
  authority:     'https://acme.authagonal.io',   // your tenant auth host
  clientId:      process.env.BFF_CLIENT_ID!,
  clientSecret:  process.env.BFF_CLIENT_SECRET!,
  scope:         ['openid', 'profile', 'email', 'offline_access'], // offline_access enables refresh
  cookieSecret:  process.env.BFF_COOKIE_SECRET!, // used to encrypt the session cookie
  postLogoutRedirectUri: 'https://app.acme.com/',
}));

app.use(express.static('dist')); // your SPA
app.listen(3000);
```

## Next.js (App Router)

`app/bff/[...bff]/route.ts`:

```ts
import { createBffRoute } from '@authagonal/bff/next';

export const { GET, POST } = createBffRoute({
  authority:    'https://acme.authagonal.io',
  clientId:     process.env.BFF_CLIENT_ID!,
  clientSecret: process.env.BFF_CLIENT_SECRET!,
  scope:        ['openid', 'profile', 'email', 'offline_access'],
  cookieSecret: process.env.BFF_COOKIE_SECRET!,
  postLogoutRedirectUri: 'https://app.acme.com/',
});

export const runtime = 'nodejs'; // server-side session + client secret
export const PUT = POST, PATCH = POST, DELETE = POST; // needed to proxy these methods under /bff/api
```

## Endpoints (mounted under `/bff`)

| Route | Purpose |
|---|---|
| `GET /bff/login?returnUrl=/` | Start login; redirects to Authagonal. |
| `GET /bff/callback` | OIDC redirect URI (handled for you). |
| `GET /bff/user` | `{ isAuthenticated, claims, sessionExpiresAt }`. Requires the anti-forgery header. |
| `GET\|POST /bff/logout` | Ends the session locally + at Authagonal. |
| `POST /bff/backchannel-logout` | OIDC back-channel logout consumer (kills sessions). |

Register a **BFF client** in the Authagonal portal (confidential + PKCE + `offline_access`) with
redirect URI `https://app.acme.com/bff/callback` and post-logout redirect `https://app.acme.com/`.
For subject-wide "log out everywhere", register it with `BackChannelLogoutSessionRequired=false`.

## When the identity provider is unavailable

A session ends on refresh only when the token endpoint answers a 4xx whose OAuth `error` is
`invalid_grant`. A 5xx, 408, 429, other 4xx (`invalid_client` included: it refuses the BFF's own
credentials), network failure, timeout or unreadable body keeps it, and the current access token is
used until it actually expires. After that:

- `/bff/user` answers 200 and `isAuthenticated: true` with the claims held on the session.
- `/bff/api/**` answers 503 with `Retry-After`. The expired token is never forwarded.
- `/bff/logout` removes the session and clears the cookie as usual, waits at most 2 seconds for
  revocation, and answers as for a provider with no `end_session_endpoint` if that endpoint cannot be
  looked up. A revocation answered with a 5xx or a 429, or not at all, is tried once more, then logged
  without the token. The second attempt comes 500 ms after the first, or after the `Retry-After` of a
  429 or 503 where that is longer; where that asks for longer than what is left of the 2 seconds, there
  is no second attempt. Any other refusal (a 400 or 401, for a wrong client secret say) is not sent
  again: its status code is logged, and the token is not revoked. A platform that stops the process
  once it has responded may drop a second attempt that is still outstanding.

Apart from logout, the session cookie is left alone, and `sessionLifetimeSeconds` still applies. The
same session is not retried for 5 seconds, or for as long as a 429 or 503 asked in `Retry-After`, up
to 60 seconds; a 503 that asks for less than 5 is followed, down to 1 second. A cached discovery document stays in use when fetching it
again fails or returns a document that is refused. A non-`https` `revocation_endpoint` under an
`https` authority is ignored with a warning, and nothing is sent to it. If you call
`RefreshCoordinator.ensureFresh` yourself, handle `BffRefreshUnavailableError`.

## When a refresh is interrupted

A refresh token is rotated, so once one has been sent the result is carried through to the session
store. Requests wait 10 seconds for the token call, then get the current access token while it is
valid, else 503 with `Retry-After`; the call carries on without them for up to 60 seconds and its
answer is stored like a prompt one. On a host that suspends or stops a function once its response is
sent (serverless hosting of the Next.js adapter), a token call that outlives its requests may not
finish or be stored, and the next refresh then presents a spent token. A failed `set` is retried; if
it still fails, the new tokens are held in memory (at most 1000 sessions, for at most 10 minutes) and
written by a later request that reaches the same instance. Another instance cannot see them. A session
signed out through `/bff/logout` on the same instance while its refresh was running is not written
back. Other removals are covered next.

`set` creates as well as replaces, so the session is read immediately before it is written. Between
those two calls, a removal made by another instance can still be overwritten. A store that implements
`acquireRefreshLock` makes that less likely for `/bff/logout`, but does not rule it out: the sign-out
waits 5 seconds for the lock and then removes the session anyway, so a `set` in progress at that
moment can bring the session back, and so can one that stalls for longer than 3 seconds and lands
after the lock was released. Back-channel logout does not take the lock, so its removal can be
overwritten by any instance. Only a store that refuses a write for a removed session rules all of
this out; one that cancels a write itself within 3 seconds makes it less likely.

`acquireRefreshLock` is asked for 90 seconds (30 for a logout) and cannot be extended, so a lock left
behind, by an instance that dies holding it or by a release that fails, delays that session's next
refresh by up to that long. An instance holding new tokens it could not write goes on serving them
while their access token lasts, without waiting for the lock. A lock granted to a request that had
already been given up on is released when the answer arrives.

## The proxy and forwarding metadata

`{basePath}/api/**` forwards to a configured `upstreams` entry with the session's access token
attached. Inbound `x-forwarded-*` / `forwarded` / `x-real-ip` headers are **stripped** — copied through
verbatim they would let any script on the SPA's origin tell the upstream that this BFF, a trusted
reverse proxy, had vouched for whatever client IP, host and scheme the caller chose.

They are then **re-asserted** from the proxy's own state, because a missing `X-Forwarded-For` is not a
neutral outcome: the upstream falls back to the TCP peer, so every user of the SPA is attributed to the
BFF's own address, one user's failed attempts against a per-IP-limited endpoint buy a 429 for everyone,
and every audit row names the pod instead of the actor.

- `X-Forwarded-Proto` / `X-Forwarded-Host` — from the same values the BFF derives its own origin from.
- `X-Forwarded-For` — Express uses `req.ip`, which honours the host app's own `app.set('trust proxy')`
  setting; the trust boundary stays the host's to declare. A Web `Request` (the Next adapter) has no
  socket to read, so supply it there:

```ts
createBffRoute({ /* … */ clientIp: (req) => req.getHeader('x-real-ip') })
```

  With nothing to assert the header is simply absent — the inbound one is never re-emitted, since that
  is the pass-through the strip exists to prevent.

## From the browser

Every non-navigation call must carry a static anti-forgery header (defends against CSRF alongside
`SameSite=Lax`):

```js
const me = await fetch('/bff/user', { headers: { 'X-Authagonal-Bff': '1' } }).then(r => r.json());
if (!me.isAuthenticated) location.href = '/bff/login?returnUrl=' + encodeURIComponent(location.pathname);
```

Log in / out by navigating (not fetching): `location.href = '/bff/login'` / `'/bff/logout'`.

## Sessions & scaling

Sessions default to an in-memory store, fine for a single instance. Pass a shared `sessionStore`
(implement `IBffSessionStore`, e.g. over Redis) to run more than one instance.

A custom store must honour the `tenantKey` argument on `removeBySid` / `removeBySubject`: `sub` and
`sid` are unique only within an issuer, and back-channel logout accepts a validly signed token from
any tenant this BFF serves. A store that indexes on the bare value lets one tenant's IdP log out
another tenant's users.

**Running more than one instance? Implement `acquireRefreshLock` / `releaseRefreshLock` too.** The
refresh single-flight is otherwise per-process — a `Map` on one instance — while the session and its
rotating refresh token live in the store every replica shares. Two replicas can read the same session,
both see it needs refreshing, and both redeem the same refresh token. That is indistinguishable from a
stolen-token replay, and an IdP's answer to replay is to revoke the whole grant family — so this
deployment can sign a user out everywhere under nothing more than concurrent load. `SET NX PX` on Redis
is enough; all the coordinator needs is "at most one holder for a short time". Without it you are
relying on the IdP's refresh-reuse grace window, which in Authagonal's own server host defaults to **0
— strict**.

**`sessionLifetimeSeconds` is enforced by the library, not by your store.** The absolute cap is checked
on every `ensureFresh`, so a store that does not evict expired rows cannot extend a session — it should
still evict them, for retention, but the policy does not depend on it.

## Extension points (the hosted seam)

`sessionStore` (`IBffSessionStore`), `cookieProtector` (`ICookieProtector`), and the core `OidcClient`
are all replaceable. See [the BFF guide](https://authagonal.github.io/authagonal/bff) for the full protocol contract.
