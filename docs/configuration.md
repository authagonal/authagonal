---
layout: default
title: Configuration
---

# Configuration

Authagonal is configured via `appsettings.json` or environment variables. Environment variables use `__` as the section separator (e.g., `Storage__ConnectionString`).

## Required Settings

Storage can be configured one of two ways, supply **either** `Storage:ConnectionString` **or** `Storage:TableServiceUri` (the managed-identity path, preferred in production).

| Setting | Env Variable | Description |
|---|---|---|
| `Storage:ConnectionString` | `Storage__ConnectionString` | Azure Table Storage connection string with an account key. Suitable for dev / Azurite. |
| `Storage:TableServiceUri` | `Storage__TableServiceUri` | Managed-identity Table Storage endpoint, e.g. `https://{account}.table.core.windows.net/`. Alternative to `Storage:ConnectionString` and **preferred in production**: authenticates via `DefaultAzureCredential` so no access key ever lands in a secret. The host must grant the workload identity the **Storage Table Data Contributor** role. |
| `Issuer` | `Issuer` | The public base URL of this server (e.g., `https://auth.example.com`) |
| `IssuerAliases` | `IssuerAliases` | List of absolute issuer URLs (`IssuerAliases:0`, `IssuerAliases:1`, ...; `IssuerAliases__0` in the environment), e.g. `https://sso.example.org`. Optional; off unless set. A request whose host matches an alias's host (exact host, case-insensitive, port ignored, no wildcards) is answered as that alias's own issuer: discovery `issuer`, every endpoint and `jwks_uri`, the `iss` of every token minted there, and the host's own API bearer scheme; the `Issuer` host is unchanged and signing keys are shared. Startup is refused, naming the entry, if an entry is not an absolute http(s) URL, has a query or fragment, has the `Issuer` host, or repeats another entry's host, or if `IssuerAliases` is a single value instead of a list. A browser signs in once per host: with `Authentication:CookieDomain` set, a cookie set at an alias host outside that domain carries no `Domain` attribute. An alias needs a relative `LoginAppUrl`. External sign-in at an alias returns to `{alias}/oidc/callback`, which must be registered with the provider upstream. Each SAML connection's identity provider must also accept `{alias}/saml/{connectionId}/acs` as a reply address. The proxy in front of the alias host must preserve the original `Host` header: aliases are matched on the raw request host, and `X-Forwarded-Host` is not read, and any cache in front of discovery must key on the host. |

## Storage

| Setting | Env Variable | Default | Description |
|---|---|---|---|
| `Storage:ConnectionString` | `Storage__ConnectionString` | *(none)* | Connection string with account key (see Required Settings). |
| `Storage:TableServiceUri` | `Storage__TableServiceUri` | *(none)* | Managed-identity Table Storage URI (see Required Settings). Takes precedence over `Storage:ConnectionString` when both are set. |
| `Storage:NameIndexesEnabled` | `Storage__NameIndexesEnabled` | `true` | Whether to maintain the `UserFirstNames` / `UserLastNames` prefix-search index tables that back admin name-prefix search. Set `false` on hosts that don't expose admin name search to skip those writes. **Scaling note:** these indexes use a single hot partition and cap throughput at roughly 2,000 ops/sec at scale, disable them if you don't need name search. |
| `LoginAppUrl` | `LoginAppUrl` | `/login` | Base URL the `/connect/authorize` endpoint redirects to for the login SPA (login, step-up, and consent screens). Set this when the login UI is served from a different origin than the server; defaults to the relative `/login` path served by the bundled SPA. |

## Authentication

| Setting | Default | Description |
|---|---|---|
| `Authentication:CookieLifetimeHours` | `48` | Cookie session lifetime (sliding) |
| `Authentication:AllowInsecureCookie` | `false` | Let the session cookie be sent over plain http (`SameAsRequest` instead of `Always`). **Development only.** The cookie IS the session, and `SameAsRequest` only looks equivalent behind a TLS-terminating proxy: it depends on `X-Forwarded-Proto` arriving and being trusted, so a misconfigured ingress, a health probe on plain HTTP, or a proxy that drops the header yields a non-Secure cookie that then rides any plaintext request to the same host. The failure is silent. |
| `Authentication:CookieDomain` | *(unset)* | Scope the session cookie to a parent domain, so it is sent to sibling subdomains (`app.example.com` as well as `auth.example.com`). **This costs origin binding:** the cookie can no longer carry the `__Host-` prefix, which is what makes the browser refuse it unless it is Secure, `Path=/` and has no `Domain`, so any subdomain that can set cookies on the parent, and anything that can take over one, is in scope. Leave it unset unless a sibling origin genuinely needs the session. |
| `Auth:AllowInsecureHttp` | `false` | Let the OAuth endpoints (`/connect/*`) answer plain http requests. **Development only.** RFC 6749 §3.1/§3.2 require TLS at the authorization and token endpoints, so by default a non-https request to any of them is refused with `invalid_request`. The scheme is evaluated *after* forwarded-header processing, so a proxy that terminates TLS and forwards `X-Forwarded-Proto: https` passes the gate with this left off, provided that proxy is declared in [`ForwardedHeaders:KnownNetworks` / `KnownProxies`](#the-two-headers-are-not-trusted-on-the-same-terms), without which the header is ignored. Only a genuinely plaintext deployment (the shipped `docker-compose.yml`, the custom-server demo) needs it, and the server logs a warning at startup whenever it is on. Propagated to `AuthagonalProtocolOptions.AllowInsecureHttp`, so it also governs the endpoints owned by `Authagonal.Protocol` (see [Extensibility](extensibility#embedding-authagonalprotocol-alone)). |
| `Auth:RequireMinimumRuntime` | `false` | Refuse to start when the .NET or the ASP.NET Core shared framework is older than the security floor Authagonal requires (**9.0.23 / 10.0.16**). Both are checked, because one host can run them at different patches; the XML, PKCS and CBOR assemblies are ASP.NET Core's and the JSON one is .NET's. 10.0.16 is the first release with the `System.Text.Json` / `System.Formats.Cbor` fix for CVE-2026-128145. .NET 9 is out of support: 9.0.23 is its last release, and no 9.0 runtime has that fix. On .NET 9 the server references `System.Text.Json` 10.0.16, which has it, and `System.Formats.Cbor` 9.0.24; the advisory lists no 9.0 release of the CBOR package. The floor exists because the fixes for GHSA-37gx-xxp4-5rgx and GHSA-w3x6-4m5h-cxqf (an infinite loop and an XXE / resource-exhaustion pair in `System.Security.Cryptography.Xml`, both reachable from the **anonymous** SAML ACS endpoint) ship in the shared frameworks, not in a package this library can pin, so no dependency of yours can guarantee them. Left `false`, an old runtime is a `Critical` log and the server starts: refusing by default would turn a version bump of Authagonal into an outage on a fleet whose runtime is one patch behind. Set it `true` where not starting is preferable to serving unauthenticated XML on an unpatched runtime. |
| `Auth:MaxFailedAttempts` | `5` | Failed login attempts before account lockout |
| `Auth:LockoutDurationMinutes` | `10` | Account lockout duration after max failed attempts |
| `Auth:MaxLoginAttemptsPerIp` | `30` | Password attempts allowed per source address per `Auth:LoginWindowMinutes`, and (separately) per submitted email in the same window, spellings the account lookup treats as one address counting together. Per-account lockout cannot bound a spray (one attempt each against thousands of accounts), and every unauthenticated attempt pays a full PBKDF2, so this bounds both. Exceeding it answers `429 too_many_attempts` (`AuthEndpoints.cs:105-120`). |
| `Auth:LoginWindowMinutes` | `5` | Window for `Auth:MaxLoginAttemptsPerIp` |
| `Auth:MaxRegistrationsPerIp` | `5` | Maximum registrations per IP address within the window |
| `Auth:RegistrationWindowMinutes` | `60` | Registration rate limiting window |
| `Auth:MaxPasswordResetsPerEmail` | `3` | Maximum password-reset emails per target address within the window (keyed on the email, not the caller IP, so one address can't be email-bombed) |
| `Auth:MaxPasswordResetsPerIp` | `15` | Maximum forgot-password requests per source IP within the window. The per-email cap bounds mail to one victim; this bounds a caller working through an address list, which is otherwise unbounded anonymous mail from your verified sending domain plus a store read per address. |
| `Auth:PasswordResetWindowMinutes` | `60` | Password-reset rate limiting window |
| `Auth:DurableRateLimiting` | `false` | Keep rate-limit counters in the configured store so every replica shares one budget, instead of each node keeping its own. Costs a store round trip per check; a single-node deployment gains nothing. Requires a provider that supplies `IRateLimitCounterStore` (Azure, SQL, AWS). The host refuses to start otherwise rather than silently reverting to per-node limits. See [Cluster-wide limits](#cluster-wide-limits-authdurableratelimiting). |
| `Auth:AutoConfirmEmailDomains` | *(empty)* | Email domains (string array) whose self-service registrations are auto-confirmed, they skip the verification email. Empty (the default) means every registration must verify. Intended only for dev/test; never list a domain that can receive real mail. |
| `Auth:AllowPasswordlessAccountClaim` | `false` | Registering an email that belongs to an existing account with **no local credential** (federated or JIT-provisioned) stages a claim on it instead of returning the enumeration-neutral duplicate response. Any attributes stay inert until the claimant clicks a fresh verification email, and the click leads to choosing a password (forgot password mails another link to somebody who closed that page): the one typed at registration is never installed, so knowing a federated account's email is not enough to take it over. Neither that password nor the first and last name are taken from the registration. The custom attributes that `Auth:ClaimAllowedAttributeKeys` allows are taken from the registration. Treat their values as typed by whoever filled in the form, not by the owner of the address. An account that already has a password is never affected. See [User Upgrade](user-upgrade). |
| `Auth:ClaimAllowedAttributeKeys` | *(empty)* | Custom-attribute keys a passwordless claim may carry from the register request onto the claimed account. Empty allows every key (back-compat); list keys to restrict what a claim can inject into downstream provisioning and tokens. |
| `Auth:EmailVerificationExpiryHours` | `24` | Email verification link lifetime |
| `Auth:PasswordResetExpiryMinutes` | `60` | Password reset link lifetime |
| `Auth:MfaChallengeExpiryMinutes` | `5` | MFA challenge token lifetime |
| `Auth:MfaSetupTokenExpiryMinutes` | `15` | MFA setup token lifetime (for forced enrollment) |
| `Auth:WebAuthnAllowedHosts` | *(empty)* | Hosts permitted to act as a WebAuthn relying party. Empty accepts any host (existing deployments keep working) and is a gap: the RP ID and expected origin are otherwise derived from the request being validated. On a multi-tenant deployment list every tenant host. See [MFA](mfa). |
| `Auth:ShowAccountExport` | *(follows the routes)* | Whether the account page offers **Download my data**. Unset, the button is shown only when the server maps `GET /api/v1/account/export` under exactly that path; this library does not, a host implements it. The page reads the answer from `GET /api/auth/profile`. `true` shows it regardless, for a deployment where a gateway in front of the server answers the route, or the host maps it with another template. `false` hides it. |
| `Auth:ShowAccountErasure` | *(follows the routes)* | The same for **Delete my account** and `POST /api/v1/account/erasure`. With both buttons hidden the account page has no "Your data" block. |
| `Auth:Pbkdf2Iterations` | `100000` | PBKDF2 iteration count for password hashing |
| `Auth:FailedLoginMinimumMilliseconds` | `250` | Wall-clock floor a failed login is held to before `invalid_credentials` is returned, measured from the start of the request. Closes the user-enumeration timing oracle: a missing account is verified against a dummy hash in the native PBKDF2 format, but a real account may still hold an imported bcrypt, Scrypt.NET, or ASP.NET Identity V3 hash at a different cost, so equal work is impossible and equal elapsed time is what's enforced. Raise it above the slowest hash the deployment holds, e.g. if you imported bcrypt above cost 11, a Scrypt.NET `$s2$` hash at a high `N`, or raised `Pbkdf2Iterations` well past the default. A single warning is logged the first time a failed login overruns it. `0` disables the pad and re-opens the oracle. |
| `Auth:RefreshTokenReuseGraceSeconds` | `0` | Opt-in grace window (seconds) for concurrent refresh token reuse. `0` (default) keeps the strict posture: any reuse of a consumed refresh token revokes all tokens for that user+client. Set `> 0` to treat a reuse within the window as an idempotent retry (re-delivers the successor tokens), useful for mobile clients with connectivity flaps. |
| `Auth:DynamicClientRegistrationEnabled` | `false` | Enable the `POST /connect/register` dynamic client registration endpoint (RFC 7591). Off by default because open registration can be abused in multi-tenant deployments. See [Dynamic Client Registration](client-registration). |
| `Auth:DynamicClientRegistrationScopes` | *(empty)* | Scopes an anonymous registrant may assign to itself, on top of the always-registrable OIDC built-ins (`openid`, `profile`, `email`, `phone`, `offline_access`). Empty means the built-ins and nothing else: a scope existing in the store is not permission for a self-registered client to declare it. Role-gated scopes are never registrable regardless. See [Dynamic Client Registration](client-registration). |
| `Auth:SigningKeyLifetimeDays` | `90` | Signing key lifetime before automatic rotation (keys are ES256 / P-256) |
| `Auth:SigningKeyCacheRefreshMinutes` | `60` | How often signing keys are reloaded from storage. They are also reloaded as the cached key reaches its expiry |
| `Auth:KeyRotationEnabled` | `false` | Enable automatic signing key rotation |
| `Auth:KeyRotationCheckIntervalMinutes` | `360` | How often to check if the active key needs rotation |
| `Auth:KeyRotationLeadTimeDays` | `14` | Rotate when the active key expires within this many days |
| `Auth:SecurityStampRevalidationMinutes` | `30` | Interval between cookie security stamp checks |
| `Auth:AllowedInternalTargets` | *(empty)* | Internal destinations Authagonal may fetch from on the paths where **you** supplied the URL: upstream SAML metadata, upstream OIDC discovery, provisioning callbacks. Empty means every internal address is refused. See [Outbound fetches](#outbound-fetches-ssrf-guard). |
| `Auth:AllowOutboundProxy` | `false` | Send those same operator-configured fetches through the ambient HTTP proxy, accepting that the address check cannot see through it. Never applies to a client-registered `jwks_uri` or back-channel logout URI. See [Outbound fetches](#outbound-fetches-ssrf-guard). |
| `Auth:AtRestBackfillEnabled` | `false` | Run the at-rest backfill once at startup, on the cluster leader. It rewrites every existing user row and its profile-derived index rows to the current at-rest scheme, which is the migration path for enabling `IFieldCipher` / `IIndexTokenizer` on a deployment that already has data (see [Extensibility](extensibility#pii-field-encryption-ifieldcipher)). Registering a cipher alone encrypts only rows written afterwards. It is real write volume, idempotent, and runs once per process, so turn it off once the log reports a complete run. |
| `Auth:MaxScimGroupsPerClient` | `5000` | Most SCIM groups one provisioning client, or one organization under [organization-scoped SCIM](scim#organization-scoped-scim), may own; the create is refused past it. Group storage is unindexed, so an unbounded table would make every token mint pay for it. |
| `Auth:MaxScimGroupMembers` | `10000` | Most members one SCIM group may carry; create, replace and patch are refused past it. |

## Data Protection

ASP.NET Core Data Protection keys (which encrypt the session cookie) must be shared across instances, see [Scaling](scaling#cookie-encryption-data-protection). Persistence options, in precedence order:

| Setting | Default | Description |
|---|---|---|
| `DataProtection:BlobUri` | *(none)* | Explicit Azure Blob URI for the key ring (e.g. `https://{account}.blob.core.windows.net/dataprotection/keys.xml`). Authenticates via `DefaultAzureCredential`, the preferred production path alongside `Storage:TableServiceUri`. |
| *(fallback)* | *(none)* | When `DataProtection:BlobUri` is unset, the key ring is persisted automatically: to a `dataprotection` container in the account named by `Storage:ConnectionString` (unless that is Azurite), or, on the managed-identity path, to the blob endpoint derived from `Storage:TableServiceUri` (`https://{account}.table.…` → `https://{account}.blob.…/dataprotection/keys.xml`), which needs Storage Blob Data Contributor on the same account. Only an unrecognised table endpoint (Azurite, path-style emulators) falls back to the per-machine file store, which is ephemeral and per-pod; `KeyRingStartupCheck` logs Critical when it does. |

On the AWS backend, pass an S3 client + bucket to `AddAuthagonalAwsStorage` to persist the key ring to S3, see [Installation → AWS backend](installation#aws-backend). On the SQL backend the key ring is persisted by `AddAuthagonalPostgres` / `AddAuthagonalSqlite`, see [Installation → SQL backend](installation#sql-backend).

Persisting is not encrypting. Whichever backend holds the ring, it is written as plaintext XML (master key included) unless one of these is set. That ring protects the authentication cookie, so a store read is the ability to forge a session for any user:

| Setting | Default | Description |
|---|---|---|
| `DataProtection:KeyVaultKeyId` | *(none)* | Azure Key Vault key URI used to wrap the key ring. Authenticates via `DefaultAzureCredential`. |
| `DataProtection:CertificateThumbprint` | *(none)* | Thumbprint of a certificate in the machine store used to wrap the key ring. |
| `DataProtection:AllowUnencryptedKeyRing` | `false` | Accepts a plaintext key ring deliberately. Restated at `Critical` on every start so it shows up in an audit rather than only in a config file. |

Startup enforces this from the *resolved* key-ring options, so it applies identically to the Azure, AWS, SQL and any host-registered repository. A deployment that persists the ring with no encryption and **no keys yet** is refused, so the insecure state is never created; one whose ring **already has keys** starts and logs at `Critical`, because refusing there would take a running deployment down on a version bump. Development never refuses.

## Cache and Timeouts

| Setting | Default | Description |
|---|---|---|
| `Cache:CorsCacheMinutes` | `5` | Oldest a cached list of CORS origins may be when it is served |
| `Cache:OidcDiscoveryCacheMinutes` | `60` | How long an upstream IdP's discovery document and JWKS are cached; for these a value below 1 is read as 1. An id_token the cached keys do not verify refetches them sooner, and if a fetch fails the last copy is used for up to 24 hours more ([details](oidc-federation#upstream-metadata-and-key-rotation)). It is also how long the signing keys of [SCIM external issuers](scim#external-issuers) are cached |
| `Cache:SamlMetadataCacheMinutes` | `60` | SAML IdP metadata cache duration |
| `Cache:OidcStateLifetimeMinutes` | `10` | OIDC authorization state parameter lifetime |
| `Cache:SamlReplayLifetimeMinutes` | `10` | SAML AuthnRequest ID lifetime (replay prevention) |
| `Cache:HealthCheckTimeoutSeconds` | `5` | Table Storage health check timeout |
| `Cache:HealthCheckCacheSeconds` | `5` | How long the `/health` answer is reused before storage is queried again (matches the `Cache-Control: max-age` the endpoint advertises). `0` probes on every request, which re-opens the anonymous amplification the cache closes. |
| `Cache:SignInRulesCacheSeconds` | `30` | How long this process reuses its snapshot of the organizations' sign-in rules and verified domains before it lists the organizations again. A write this process makes to an organization drops the snapshot at once; another instance's change shows within this many seconds. `0` lists the organizations on every sign-in. See [Sign-in rules](organizations#sign-in-rules). |

## Background Services

| Setting | Default | Description |
|---|---|---|
| `BackgroundServices:TokenCleanupDelayMinutes` | `5` | Initial delay before first expired token cleanup |
| `BackgroundServices:TokenCleanupIntervalMinutes` | `60` | Expired token cleanup interval |
| `BackgroundServices:GrantReconciliationDelayMinutes` | `10` | Initial delay before first grant reconciliation |
| `BackgroundServices:GrantReconciliationIntervalMinutes` | `30` | Grant reconciliation interval |

### Verified domain re-check

The record of every verified organization domain is looked up again about once a day, on the cluster leader ([Re-checking a verified domain](organizations#re-checking-a-verified-domain)).

| Setting | Default | Description |
|---|---|---|
| `Organizations:DomainRecheck:Enabled` | `true` | `false` stops the re-check. A domain that has already lapsed stays lapsed until it is verified again |
| `Organizations:DomainRecheck:IntervalHours` | `24` | How often each domain is looked up, give or take a tenth. 1 to 8760 |
| `Organizations:DomainRecheck:GraceDays` | `7` | How long a record has to be missing, over at least three checks, before the domain lapses, counted across checks no further apart than this, or than twice `IntervalHours` where that is longer. 0 to 365 |
| `Organizations:DomainRecheck:DelayMinutes` | `10` | Initial delay before the first run. 0 to 43200 |
| `Organizations:DomainRecheck:SweepIntervalMinutes` | `60` | How often the service looks for domains that are due. 1 to 43200 |
| `Organizations:DomainRecheck:MaxLookupsPerRun` | `500` | Lookups after which a run takes no further page of organizations; the next run carries on from there. At least 1 |
| `Organizations:DomainRecheck:ControlName` | `example.com` | A name no claimant controls, looked up when the lookup of a domain's record fails. If it is answered, the failure counts as a miss; if it fails too, nothing changes. Change it only to a name that fails whenever the server cannot reach the DNS its claimed domains live in, or an outage there lapses all of them. A value that is not a DNS name (an internationalised one goes in its `xn--` form) stops the server at startup |

A value outside its range stops the server at startup.

A record that is found costs no write of its own: an organization whose domains are healthy is written to once a day, however many it has, to set its `DomainsCheckedAt`. A miss, a lapse and a recovery are each written for the domain concerned.

A run takes no further page of organizations once it has made `MaxLookupsPerRun` lookups, so with the defaults (a run every hour, 500 lookups) about 12,000 domains are looked up a day. With more verified domains than that, each is looked up less often than `IntervalHours` asks, and once the checks of a domain come further apart than `GraceDays`, and than twice `IntervalHours`, it can no longer lapse: raise `MaxLookupsPerRun`, or lower `SweepIntervalMinutes`, before the number of domains gets there. Where a run got to is held in memory and lost on a restart, after which the next run starts from the first organization again rather than from the domain checked longest ago; where the server restarts more often than it takes to get through all of them, domains late in the listing are not looked up.

### Expiry sweeps (Azure Table)

Azure Table Storage has no TTL, so on the Azure backend the server runs a `TableExpirySweepService` per table (every 15 minutes, on the cluster leader only) over `MfaChallenges`, `RevokedTokens` and `UpstreamRefreshTokens`, deleting rows whose expiry has passed. It is retention only: every one of those rows is already refused on read by its own expiry check. A row with no stated expiry (possible on `UpstreamRefreshTokens`) is deliberately never swept. DynamoDB and SQL collect the same three tables natively. Nothing to configure. A DynamoDB table that already has TTL enabled on an attribute other than `ttl` is left as it is, and the server logs a warning at startup naming the table and both attributes.

`SamlReplayCache` is swept too: a SAML request row once it is older than `Cache:SamlReplayLifetimeMinutes`, and an assertion replay id once the expiry it states has passed. A replay id written by an earlier version states none and is kept. With server-side sessions (`AddAuthagonalServerSideSessions`), expired rows in `Sessions` and `SessionsByUser` are swept as well (a sign-in over a session leaves a row in `Sessions` for ten minutes, so that a sign-out sent with the old cookie does not delete the new one), while the upstream refresh token stored for a session is left to its own expiry. These sweeps allow five minutes for clock differences between nodes. SQL collects the SAML rows natively, and DynamoDB does so by TTL; rows a DynamoDB deployment wrote before this version carry no TTL and remain.

## Bot Protection (Cloudflare Turnstile)

Opt-in. When a secret key is set, login, registration, forgot-password and reset-password verify a `turnstileToken` against Cloudflare before doing any work; with no secret key, nothing changes and no widget renders.

| Setting | Default | Description |
|---|---|---|
| `Turnstile:SiteKey` | *(unset)* | Public sitekey, surfaced to the login UI (`turnstileSiteKey` on `GET /api/auth/providers`) so it can render the widget |
| `Turnstile:SecretKey` | *(unset)* | Secret for server-side verification. Unset or empty disables Turnstile entirely |

A host serving customer-supplied domains cannot use one key pair (Cloudflare caps a widget's hostnames); it replaces [`ITurnstileKeyProvider`](extensibility#iturnstilekeyprovider). See [Auth API](auth-api#providers) for the `captcha_failed` error.

## Roles

Roles are defined in the `Roles` array and seeded on startup, alongside clients, scopes and
providers. Seeding them matters most when a scope is gated with
[`AllowedRoles`](scopes#role-gated-scopes): a scope gated on a role that nothing creates is gated
against everybody, including the operator who configured it, and it fails silently: the scope is
simply never granted.

```json
{
  "Roles": [
    {
      "Name": "staff-admin",
      "Description": "Internal staff console",
      "Members": [ "ada@example.com", "grace@example.com" ]
    }
  ]
}
```

| Field | Description |
|---|---|
| `Name` | The role name, as used in `Scope.AllowedRoles` and on the `roles` token claim |
| `Description` | Human-readable; updated on later boots when the seed states one |
| `Members` | Emails placed in the role on every boot. An address with no user yet is skipped with a warning and retried next boot, so startup never depends on an account someone has not created |

Seeding is **additive and idempotent**. It never removes a role or revokes a membership: config is
not the system of record for who holds what, so a role granted through the admin API survives the
next restart.

## Branding Sets

Define [branding sets](branding#branding-sets) in the `BrandingSets` array. A client names one with `BrandingSet`.

```json
{
  "BrandingSets": [
    {
      "Name": "reader",
      "Branding": {
        "appName": "Reader",
        "logoUrl": "/branding/reader.svg",
        "primaryColor": "#0f766e",
        "showRegistration": true
      }
    }
  ],
  "Clients": [
    { "ClientId": "reader-web", "BrandingSet": "reader" }
  ]
}
```

| Field | Description |
|---|---|
| `Name` | 1 to 64 ASCII letters, digits, `-`, `_` and `.`, starting with a letter or digit. Case-sensitive |
| `Branding` | The set's branding, in [`branding.json`'s shape](branding#options). A value in quotes, such as `"true"`, is read as the kind its key takes. At most 32,000 characters of JSON as stored; a longer document is refused |

In environment variables:

```bash
BrandingSets__0__Name=reader
BrandingSets__0__Branding__appName=Reader
BrandingSets__0__Branding__showRegistration=true
Clients__0__ClientId=reader-web
Clients__0__BrandingSet=reader
```

Sets are stored at start, before clients are.

- A set the section names has its document replaced, so an edit made through the admin API to that set lasts until the next start.
- A set the section does not name is left alone. Removing an entry does not delete the stored set.
- On .NET 9, whose configuration cannot tell `null` from an empty string, an empty string given as a field's own value in `Branding` is read as `null`, and so is an empty list, so a field given either inherits. Inside a localized object or a language item an empty string is kept as written. To override a field with nothing there, use the admin API. On .NET 10, `""` and `[]` are stored as written.
- An entry with a bad name, no `Branding`, or a value of the wrong kind is logged as an error and skipped. The server starts.
- A client that names a set which does not exist is stored with a warning. The set can be made later.
- A host that registers no `IBrandingSetStore` ignores the section, with a warning.

## Clients

Clients are defined in the `Clients` array and seeded on startup. Each client can have:

```json
{
  "Clients": [
    {
      "ClientId": "my-app",
      "ClientName": "My Application",
      "SecretHashes": ["pbkdf2-hash-here"],
      "AllowedGrantTypes": ["authorization_code"],
      "RedirectUris": ["https://app.example.com/callback"],
      "PostLogoutRedirectUris": ["https://app.example.com"],
      "AllowedScopes": ["openid", "profile", "email", "custom-scope"],
      "Audiences": ["https://api.example.com"],
      "AllowedCorsOrigins": ["https://app.example.com"],
      "RequirePkce": true,
      "RequireClientSecret": false,
      "AllowOfflineAccess": true,
      "AlwaysIncludeUserClaimsInIdToken": false,
      "AccessTokenLifetimeSeconds": 1800,
      "IdentityTokenLifetimeSeconds": 300,
      "AuthorizationCodeLifetimeSeconds": 300,
      "AbsoluteRefreshTokenLifetimeSeconds": 2592000,
      "SlidingRefreshTokenLifetimeSeconds": 1296000,
      "RefreshTokenUsage": "OneTime",
      "MfaPolicy": "Enabled",
      "BackChannelLogoutUri": "https://app.example.com/logout-callback",
      "RestrictedToOrganizationIds": [],
      "InitiateLoginUri": "https://app.example.com/login",
      "ClientUri": "https://app.example.com",
      "IsDefaultApplication": false
    }
  ]
}
```

Seeding is **read-merge-write**: a field the seed does not state keeps the stored value, so a restart never undoes a change made through the admin API (a disabled client stays disabled, a rotated secret survives, `Audiences` and client JWKS are preserved). A field the seed does state is overwritten on every boot.

Notes on the fields (from `ClientSeedService.ClientSeedConfig`):

- **Aliases.** `ClientId`/`Id`, `ClientName`/`Name`, `AllowedGrantTypes`/`GrantTypes`, `AllowedScopes`/`Scopes`, `AllowedCorsOrigins`/`CorsOrigins` and `RequireClientSecret`/`RequireSecret` are interchangeable. A single `SeedClient` object is also read as one more entry.
- **Secrets.** Give either `SecretHashes` (already hashed) or `ClientSecret` (plaintext, hashed on startup, used only when no hashes are given). The seed is applied only when it supplies one, so a secret rotated through the admin API survives the next restart. There is no `ClientSecretHashes` key in the seed shape.
- **`BackChannelLogoutUri`**: where back-channel logout tokens are POSTed; see [Back-Channel Logout](#back-channel-logout).
- **`RestrictedToOrganizationIds`**: organisation ids the client may be used with. Empty means unrestricted; a single entry also selects that organisation for a request that names none (see [Organizations](organizations)).
- **`InitiateLoginUri`, `ClientUri`, `IsDefaultApplication`**: feed the `/api/auth/apps` list and the login screen's continue-to-app button.
- **`BrandingSet`**: the name of the [branding set](#branding-sets) this client's login pages wear. Leaving the key out keeps the stored value; `null` or `""` clears it.
- **Not seedable.** `RequireConsent`, `ProvisioningApps`, `RequirePushedAuthorizationRequests`, client JWKS and the front-channel logout fields have no key in the seed shape, so config cannot set them. Unknown keys are ignored without a warning.
- A seed whose scopes or audiences break the reserved-scope or audience rules is refused with an error log and skipped.

### Audiences and resource indicators (RFC 8707)

`Audiences` is the client's allowlist for the `resource` parameter (RFC 8707) and the `audience` parameter of a token exchange (RFC 8693). Whatever survives that check becomes the `aud` claim of the issued access token; with no `resource` on the request, `aud` falls back to `Audiences`, and with neither it is the `client_id`.

An empty `Audiences` list means **"none"** for any client that actually answered the question: one whose creating request carried the `audiences` field, whether through dynamic registration (where the field is an Authagonal extension to RFC 7591), the admin API, or seed configuration. Such a client may not name a `resource` at all, on any path: authorize, `client_credentials` and token exchange agree.

A dynamic registration that **omits** `audiences` (every stock RFC 7591 client, which is to say every MCP client) was never asked. Its list is "unset" and it may name any absolute URI as `resource`; the MCP authorization spec depends on this. The same reading applies to clients stored before `AudiencesDeclared` existed, because tightening every stored client on upgrade would break flows that work today.

| Client | Empty `Audiences` means |
|---|---|
| Creating request carried `audiences` (DCR extension field, admin API, seed) | **deny**: no `resource` may be named |
| DCR registration that omitted `audiences` | **"unset"**: any absolute URI is accepted as `resource` |
| Stored before `AudiencesDeclared` existed | **"unset"**: any absolute URI is accepted as `resource` |

**Retrofitting a legacy client** is a `PUT` to the admin client API with `audiencesDeclared: true` (and whatever `audiences` it should be pinned to). The flag only ever tightens: an update can set it and cannot clear it, so an unrelated edit will never silently return a client to the permissive reading.

The consequence for the legacy rows is worth stating plainly rather than burying:

> A pre-existing client with no configured `Audiences` may name **any** absolute URI as `resource` at the authorization endpoint or under `client_credentials`, and receive an access token whose `aud` is that value, signed by this tenant's key, carrying the requesting user's `sub` and whatever scopes the client is allowed.

A declared `audiences` list is validated where it is written: at most 20 entries of at most 512 characters, each an absolute URI with an explicit scheme and no fragment. `resource` values are held to the same shape; note that a bare path such as `/admin` is **not** accepted, even though .NET's `Uri` parser will call it an absolute `file:` URI on Linux.

Naming a resource is not access to it. But it does mean the authorization server cannot be the only thing standing between a client and an API it was never meant to call, so:

- **Resource servers MUST authorize on `scope`** (or their own model), not on `iss` + `aud` + `sub` alone. A token that names your API in `aud` proves the client asked for your API. It does not prove the client is allowed to call it, and this server cannot make it prove that.
- **Resource servers MUST validate `aud` against their own identifier**, not merely against "some value is present".
- **Set `Audiences` on every client that should be pinned to a fixed set of APIs.** With it configured, an unlisted `resource` is refused with `invalid_target` at the authorization endpoint and on `client_credentials`. This is the only place the restriction can be enforced.
- **Retrofit `audiencesDeclared: true` onto clients created before it existed**, so their empty audience list means "none" rather than "anything".
- **A self-registered client may declare `audiences`** at registration and is held to what it declares, including to an empty list. `Auth:DynamicClientRegistrationEnabled` is still off by default; see [Dynamic Client Registration](client-registration).

### Grant Types

| Grant Type | Use Case |
|---|---|
| `authorization_code` | Interactive user login (web apps, SPAs, mobile) |
| `client_credentials` | Service-to-service communication |
| `refresh_token` | Token renewal (requires `AllowOfflineAccess: true`) |
| `urn:ietf:params:oauth:grant-type:device_code` | Device authorization grant (RFC 8628) for input-constrained devices |

### Refresh Token Usage

| Value | Behavior |
|---|---|
| `OneTime` (default) | Each refresh issues a new refresh token and invalidates the old one. By default (`Auth:RefreshTokenReuseGraceSeconds = 0`) any reuse of a consumed token immediately revokes all tokens for that user+client, there is **no** grace window on by default. Set `Auth:RefreshTokenReuseGraceSeconds` to a positive value to opt into a retry-tolerance window. Revoking an already-rotated token at `/connect/revocation` is narrower: it ends that token's own chain (the live token descended from it, with its access tokens) and leaves the user's other sign-ins at the client alone. |
| `ReUse` | Same refresh token is reused until expiry. |

Requests that use one token at the same moment (a `ReUse` token, or a retry inside the reuse grace window) each record their access token on its grant, one write at a time. One that still cannot after 5 seconds answers `503` `temporarily_unavailable` with `Retry-After`: no access token is issued and the refresh token stays good, so send the request again after `Retry-After`. A retry inside the grace window is answered that way only while sending it again then still falls inside the window, and gives up sooner than 5 seconds to leave that time. Where no such retry would fit, because less than 6 seconds of the window are left when it arrives, or a slow write has left no more than 4, it keeps trying until the 5 seconds have passed and then answers `400` `invalid_grant`, revoking nothing: the successor token and the user's other sign-ins stay. If the successor token is used while it is still trying after a slow write has used that time up, the retry is refused in the same way and is not read as replay.

A node with no usable signing key answers `503` with `Retry-After: 30`. A retry inside the grace window is given that wait only if the window will still be open after it, and 2 seconds if only that fits. Where neither fits, it is still told to come back in 2 seconds, and the window of that one spent token is extended far enough for it to: to 6 seconds from then, written on the successor token, once. That is done only for a retry that would otherwise have been served. The window is extended only once. A later retry that still finds no key, with 4 seconds or less of the extended window left, answers `400` `invalid_grant`. So does a retry for which the longer window cannot be saved. Neither answer revokes anything. One that arrives after the new end is read as replay, as after any window.

Whether a retry is inside the window is judged on when it arrived (once the client has authenticated, and before the grant is read), so a slow grant store does not make a retry late. One that reaches the server after the window has closed is still read as replay, so a window of a few seconds leaves a retry little room on a heavily loaded server.

A retry inside the grace window is checked as a refresh is: it gets only the scopes the client is still allowed and the user's roles still allow (with none left either way it answers `invalid_grant` and revokes nothing), and it is put to the host's issuance gate (`IAuthHook.OnTokenIssuingAsync`), whose refusal ends nothing. A retry for a deleted or deactivated account is different: it is treated as replay, which answers `invalid_grant` and revokes the user's tokens for that client.

Revoking a refresh token at `/connect/revocation` revokes the access tokens issued from it, with two exceptions. One issued by a `ReUse` refresh, or by a retry inside the grace window, that is running at the same moment as the revocation can stay valid until it expires. And a grant tracks only its newest 50 unexpired access tokens: an older one, left by a client that refreshes more than 50 times within an access token's lifetime, is not revoked and stays valid until it expires. A revocation that cannot finish is not answered `200`: a refresh token whose grant cannot be claimed within 5 seconds, or an access token presented while the server has read no signing key, answers `503` `temporarily_unavailable` with `Retry-After`, and an access token whose revocation the store refuses answers a server error. Send the request again. One that the host's own request timeout (`UseRequestTimeouts`) ends gets the answer the host configured for a timeout.

### Provisioning Apps

A client's `provisioningApps` array (read at authorize time) names the apps its users are provisioned into, via TCC, when they authorize through it. Set it with the client [admin API](admin-api) (`POST /api/v1/clients` or `PUT /api/v1/clients/{clientId}`). The `Clients` seed configuration does not carry this field. The app IDs are those of the [provisioning apps](#provisioning-apps-1): from the app store where one is registered, otherwise from the `ProvisioningApps` configuration section. See [Provisioning](provisioning#2-assign-apps-to-clients) for details.

## Scopes

Custom [OAuth scopes](scopes) can be seeded from the `Scopes` array. Each entry is upserted by `Name` at startup (an entry with no `Name` is skipped with a warning):

```json
{
  "Scopes": [
    {
      "Name": "billing.read",
      "DisplayName": "Billing (read-only)",
      "Description": "View invoices and payment history",
      "UserClaims": ["billing_plan"],
      "ShowInDiscoveryDocument": true,
      "Emphasize": false,
      "Group": "Billing",
      "Required": false,
      "AllowedRoles": ["finance"]
    }
  ]
}
```

A field you set wins over the stored value on every start; a field you omit preserves the stored value. Config can therefore add or change `UserClaims` and `AllowedRoles` but cannot empty them (use `PUT /api/v1/scopes/{name}` for that). Field meanings are in [Scope model](scopes#scope-model).

## Provisioning Apps

Define downstream applications that users should be provisioned into. The `ProvisioningApps` section is only read when no `IProvisioningAppStore` is registered. The Azure Table, AWS and SQL providers each register one, so with a persistent provider define apps through the [admin API](admin-api#provisioning-apps) instead of in `appsettings.json` (see [Custom App Resolution](provisioning#custom-app-resolution)).

```json
{
  "ProvisioningApps": {
    "my-backend": {
      "CallbackUrl": "https://api.example.com/provisioning",
      "ApiKey": "secret-api-key"
    },
    "analytics": {
      "CallbackUrl": "https://analytics.example.com/provisioning",
      "ApiKey": "another-key"
    }
  }
}
```

`ReceiveGroups` (default `false`) also sends an app [group callbacks](provisioning#group-callbacks).

See [Provisioning](provisioning) for the full TCC protocol specification.

## SCIM

Settings of the [SCIM](scim) endpoints. All are off or empty by default.

| Setting | Default | Description |
|---|---|---|
| `Scim:ExternalIssuers` | *(empty)* | Identity providers whose own access tokens are accepted, as a list of entries with `Name`, `MetadataAddress`, `Issuer`, `Audiences`, `TenantClaim`, `RequiredClaims` and `AllowDelegatedTokens`. See [External issuers](scim#external-issuers). |
| `Scim:DeactivateAccounts` | `false` | Organization-scoped SCIM also closes and opens the accounts an organization manages. See [Accounts and `active`](scim#accounts-and-active). |
| `Scim:RoleMap` | *(empty)* | The directory's role names, each with the organization roles it gives. An organization's own `roleMap` replaces it. See [Roles](scim#roles). |
| `Scim:DefaultRole` | `Member` | The role of a member whose directory names no other. |

## MFA Policy

Multi-factor authentication is enforced per-client via the `MfaPolicy` property:

| Value | Behavior |
|---|---|
| `Disabled` (default) | No MFA challenge, even if the user has MFA enrolled |
| `Enabled` | Challenge users who have MFA enrolled; don't force enrollment |
| `Required` | Challenge enrolled users; force enrollment for users without MFA |

```json
{
  "Clients": [
    {
      "ClientId": "secure-app",
      "MfaPolicy": "Required"
    }
  ]
}
```

When `MfaPolicy` is `Required` and the user hasn't enrolled MFA, login returns `{ mfaSetupRequired: true, setupToken: "..." }`. The setup token authenticates the user to the MFA setup endpoints (via `X-MFA-Setup-Token` header) so they can enroll before getting a cookie session.

Federated logins (SAML/OIDC) honour the MFA policy too: an MFA-enrolled user is routed through the MFA challenge after the external IdP authenticates them, and `Required` forces enrollment for federated users without MFA.

### IAuthHook Override

The `IAuthHook.ResolveMfaPolicyAsync` method can override the client policy per-user:

```csharp
public Task<MfaPolicy> ResolveMfaPolicyAsync(
    string userId, string email, MfaPolicy clientPolicy,
    string clientId, CancellationToken ct)
{
    // Force MFA for admin users regardless of client setting
    if (email.EndsWith("@admin.example.com"))
        return Task.FromResult(MfaPolicy.Required);

    return Task.FromResult(clientPolicy);
}
```

## Password Policy

Customize password strength requirements:

```json
{
  "PasswordPolicy": {
    "MinLength": 10,
    "MinUniqueChars": 3,
    "RequireUppercase": true,
    "RequireLowercase": true,
    "RequireDigit": true,
    "RequireSpecialChar": false
  }
}
```

| Property | Default | Description |
|---|---|---|
| `MinLength` | `8` | Minimum password length |
| `MinUniqueChars` | `2` | Minimum number of distinct characters |
| `RequireUppercase` | `true` | Require at least one uppercase letter |
| `RequireLowercase` | `true` | Require at least one lowercase letter |
| `RequireDigit` | `true` | Require at least one digit |
| `RequireSpecialChar` | `true` | Require at least one non-alphanumeric character |

The policy is enforced on password reset and admin user registration. The login UI fetches the active policy from `GET /api/auth/password-policy` to display requirements dynamically.

## SAML Providers

Define SAML identity providers in configuration. These are seeded on startup:

```json
{
  "SamlProviders": [
    {
      "ConnectionId": "azure-ad",
      "ConnectionName": "Azure AD",
      "EntityId": "https://auth.example.com",
      "MetadataLocation": "https://login.microsoftonline.com/{tenant}/FederationMetadata/2007-06/FederationMetadata.xml",
      "AllowedDomains": ["example.com", "example.org"]
    }
  ]
}
```

| Property | Required | Description |
|---|---|---|
| `ConnectionId` | Yes | Stable identifier (used in URLs like `/saml/{connectionId}/login`) |
| `ConnectionName` | No | Display name (defaults to ConnectionId) |
| `EntityId` | Yes | **This server's** SP entity ID, the identifier you register at the IdP, not the IdP's own entity ID |
| `MetadataLocation` | Yes | URL to the IdP's SAML metadata XML. Must be https, and publicly routable unless the host is named in [`Auth:AllowedInternalTargets`](#outbound-fetches-ssrf-guard): this document carries the certificates every assertion is validated against. If your IdP publishes no https metadata endpoint, set `metadataXml` through the [Admin API](admin-api) instead; the config seed has no key for it. |
| `AllowedDomains` | No | Email domains routed to this provider via SSO |
| `OrganizationId` | No | Scope this connection to one [organisation](organizations). Null (the default) makes it a tenant-level connection; only tenant-level connections register their `AllowedDomains` as SSO domain routes |
| `JitProvisioningEnabled` | No | Create a user on first sign-in. Default `false` |
| `AllowUninvitedJit` | No | Let JIT create a user into an organisation they were not invited to. Default `false` |
| `ChallengeMfaAfterLogin` | No | Challenge for the app's MFA policy after the IdP sign-in. Default `true` |
| `ProvisioningAttributeParams` | No | Assertion attributes passed to downstream provisioning |
| `AllowUnsolicitedResponses` | No | Accept IdP-initiated (unsolicited) responses on this connection. Default `false` |
| `AllowUnstatedAuthTime` | No | Accept an assertion with no `AuthnInstant` from a request that asked for `prompt=login` or `max_age`, see [a provider that does not say when it authenticated the user](auth-api#a-provider-that-does-not-say-when-it-authenticated-the-user). Default `false` |

The booleans are written from the seed on every boot, default included, so a seeded connection that an operator changed through the Admin API reverts them on the next restart. Fields the seed has no key for (`SpCertificate`, `SignAuthnRequests`, `NameIdFormat`, `MetadataXml`, `IconUrl`) are preserved.

## OIDC Providers

Define OIDC identity providers in configuration. These are seeded on startup:

```json
{
  "OidcProviders": [
    {
      "ConnectionId": "google",
      "ConnectionName": "Google",
      "MetadataLocation": "https://accounts.google.com/.well-known/openid-configuration",
      "ClientId": "your-client-id",
      "ClientSecret": "your-client-secret",
      "RedirectUrl": "https://auth.example.com/oidc/callback",
      "AllowedDomains": ["example.com"]
    }
  ]
}
```

| Property | Required | Description |
|---|---|---|
| `ConnectionId` | Yes | Stable identifier (used in URLs like `/oidc/{connectionId}/login`) |
| `ConnectionName` | No | Display name (defaults to ConnectionId) |
| `MetadataLocation` | Yes | URL to the IdP's OpenID Connect discovery document |
| `ClientId` | Yes | OAuth2 client ID registered with the IdP |
| `ClientSecret` | Yes | OAuth2 client secret (protected via `ISecretProvider` at startup) |
| `RedirectUrl` | No | **Ignored.** The redirect URI is derived per request as `{Issuer}/oidc/callback`: register *that* with the IdP. A value here has no effect and is logged as ignored. |
| `AllowedDomains` | No | Email domains routed to this provider via SSO |
| `OrganizationId` | No | Scope this connection to one [organisation](organizations); null means tenant-level |
| `JitProvisioningEnabled` | No | Create a user on first sign-in. Default `false` |
| `AllowUninvitedJit` | No | Let JIT create a user into an organisation they were not invited to. Default `false` |
| `UseUpstreamSubjectAsUserId` | No | Use the upstream `sub` as the local user id. Default `false` |
| `ShowOnLogin` | No | Show a button for this connection on the login screen. Default `true`; domain-routed connections are reached email-first regardless |
| `ChallengeMfaAfterLogin` | No | Challenge for the app's MFA policy after the IdP sign-in. Default `true` |
| `AutoLinkExistingByEmail` | No | Link a first-time sign-in to an existing local account with the same email. Default `false` |
| `AllowUnstatedAuthTime` | No | Accept an id_token with no `auth_time` from a request that asked for `prompt=login` or `max_age`, see [a provider that does not say when it authenticated the user](auth-api#a-provider-that-does-not-say-when-it-authenticated-the-user). Default `false` |
| `PassthroughParams`, `ProvisioningAttributeParams` | No | Parameters passed through to the IdP / on to downstream provisioning |
| `RevalidateOnRefresh` | No | Re-check the upstream session when a refresh token is redeemed. Default `false` |
| `IsExternalConnection`, `SessionExpClaim` | No | Federated-session settings; see [Federated Sessions](federated-sessions) |
| `InteractionPath` | No | Login-app path (for example `/guest`) shown before an unauthenticated `idp_hint` request is federated through this connection. Empty federates directly |

The OIDC seed overwrites more than the SAML one does, on every boot. The booleans are written from the seed, default included, so a seeded connection that an operator changed through the Admin API reverts them on the next restart. The same applies to `AllowedDomains`, `PassthroughParams`, `ProvisioningAttributeParams`, `SessionExpClaim` and `InteractionPath`: a key the seed omits resets to empty or its default rather than keeping the stored value. Only `IconUrl` and `CreatedAt` are always preserved, and `ConnectionName` and `OrganizationId` are preserved when the seed omits them.

> **Note:** Providers can also be managed at runtime via the [Admin API](admin-api). Config-seeded providers are upserted on every startup, so config changes take effect on restart.

## Secret Provider

Upstream OIDC client secrets and TOTP / MFA seeds can be stored in Azure Key Vault instead of in plaintext:

| Setting | Description |
|---|---|
| `SecretProvider:VaultUri` | Key Vault URI (e.g., `https://my-vault.vault.azure.net/`). If not set, the **plaintext** provider is used and secrets are stored as-is in Table Storage. |
| `SecretProvider:RequireVaultReferences` | `false` by default. When `true`, a stored reference without a vault prefix (`kv:` for Key Vault, `sm:` for AWS Secrets Manager) is an **error** instead of being honoured as a plaintext value. Set it once a migration into the vault has finished. |

When configured, secret values that look like Key Vault references are resolved at runtime. Uses `DefaultAzureCredential` for authentication.

### Migrating into a vault, and closing the door afterwards

Both vault-backed providers return an unprefixed reference verbatim, treating it as a plaintext value written before the deployment had a vault. That is what lets a running system be migrated a secret at a time rather than all at once, but left open it is a permanent downgrade path: anything that can write one configuration column (a half-finished migration, an admin path that stores a raw value where a reference belongs, an attacker with storage access but none to the vault) replaces a vault-protected secret with a value of its own choosing, and it verifies perfectly, because for an unprefixed reference the reference *is* the value.

Set `SecretProvider:RequireVaultReferences` when the migration is done. Resolving an unprefixed reference then throws instead of quietly returning cleartext. Setting it while the resolved provider is the plaintext one is refused at startup, since that combination has no working state: every reference the plaintext provider writes is unprefixed.

The server also logs a startup warning whenever the plaintext provider is what a non-Development host ends up with.

> ⚠️ **Production: set `SecretProvider:VaultUri`.** The default secret provider is **plaintext**. When `SecretProvider:VaultUri` is unset, upstream OIDC client secrets and TOTP / MFA seeds are written to Azure Table Storage in cleartext, and therefore appear in cleartext in any [backup](backup-restore). For any production deployment, configure `SecretProvider:VaultUri` so these secrets are stored in Key Vault.

## Admin API

| Setting | Default | Description |
|---|---|---|
| `AdminApi:Enabled` | `true` | **Enabled by default.** Set to `false` to disable all admin endpoints (they won't be registered). |
| `AdminApi:Scope` | `authagonal-admin` | JWT scope required to access admin endpoints. Change this to match your existing scope name (e.g., `projects-identity-admin` for IdentityServer migrations). |

> ⚠️ **The admin API is enabled by default and is highly privileged.** The admin scope grants full management and user impersonation, anyone holding a token with `AdminApi:Scope` can mint tokens for any user, manage clients, and read/write all configuration. Network-restrict the admin endpoints (the `/api/v1/*` admin routes), and tightly control who can be issued the admin scope. As a defence-in-depth measure the scope is *reserved*: it can never be granted to an OAuth client (see [Admin API](admin-api)) and cannot be issued through the impersonation endpoint. Set `AdminApi:Enabled = false` entirely if the admin API is not used.

## Consent

Per-client consent can be enabled with the `RequireConsent` property:

| Value | Behavior |
|---|---|
| `false` (default) | Authorization proceeds immediately after authentication |
| `true` | User is shown a consent screen listing requested scopes. Consent is persisted for 5 years and re-prompted only when new scopes are requested. |

Users can view and revoke their consent grants at `GET /consent/grants` and `DELETE /consent/grants/{clientId}`.

## Back-Channel Logout

Register a `BackChannelLogoutUri` on a client to receive OIDC Back-Channel Logout 1.0 notifications. When a user logs out, Authagonal sends a signed logout token (JWT) to each client's registered URI.

```json
{
  "Clients": [
    {
      "ClientId": "my-app",
      "BackChannelLogoutUri": "https://app.example.com/logout-callback"
    }
  ]
}
```

## Email

The built-in email sender uses [Resend](https://resend.com) and **activates automatically** when `Email:ResendApiKey` is configured, no service registration needed. To use a different provider, register your own `IEmailService` implementation before calling `AddAuthagonal()` (it takes precedence regardless of the `Email:*` keys).

| Setting | Description |
|---|---|
| `Email:ResendApiKey` | Resend API key. When set, the built-in Resend sender is used. |
| `Email:ResendApiUrl` | The endpoint the built-in Resend sender posts to. Defaults to `https://api.resend.com/emails`. Set it to send through a relay of your own. It is read from configuration only, never from an admin API or a request. |
| `Email:SenderEmail` | Sender email address |
| `Email:SenderName` | Sender display name (defaults to `"Authagonal"`) |

> ⚠️ **Without any email sender, self-registration is broken.** When `Email:ResendApiKey` is unset and no custom `IEmailService` is registered, a no-op service silently discards all mail, verification and password-reset emails never arrive, and because login requires a confirmed email by default, self-registered users can never sign in. `UseAuthagonal` logs a warning at startup in this state. Escape hatch for dev/test: `Auth:AutoConfirmEmailDomains` auto-confirms registrations for the listed domains.

Emails to `@example.com` addresses are silently skipped (useful for testing).

## Cluster

The clustering layer provides **leader election** (so leader-gated jobs like signing key rotation run on exactly one node) and a **cross-node event bus**, behind pluggable backends. The default is in-process: a single node is always its own leader, the right setting for single-node and local development, with zero configuration.

| Setting | Env Variable | Default | Description |
|---|---|---|---|
| `Cluster:Enabled` | `Cluster__Enabled` | `true` | Master switch. When `false` the node runs standalone (always leader, in-process event bus). |
| `Cluster:Secret` | `Cluster__Secret` | *(none)* | Shared secret required on the internal-only `/_internal/backchannel-logout` endpoint. When set, callers must present it in the `X-Cluster-Secret` header (compared in constant time). When **unset the endpoint authorizes nobody** and answers 404: a source address is not a credential, and loopback is exactly what a same-host reverse proxy presents for every request it forwards, internet-originated ones included. |
| `Cluster:AllowLoopbackWithoutSecret` | `Cluster__AllowLoopbackWithoutSecret` | `false` | Development opt-in: with no `Cluster:Secret`, accept a caller whose **pre-forwarding peer address** is loopback. Private ranges are still refused: in a shared cluster network that would trust every neighbouring workload. Do not set it on a host behind a reverse proxy. |
| `Cluster:RunLeaderElection` | `Cluster__RunLeaderElection` | `true` | Whether this node runs the lease-renewal loop and can become leader. `false` still joins the cluster and consumes the event bus; it just never contends for the lease. It suits a node that must receive cluster events but must never hold leadership. |
| `Cluster:LeaseTtlSeconds` | `Cluster__LeaseTtlSeconds` | `30` | Leadership lease duration. Renewed at roughly half this interval. |
| `Cluster:PollIntervalSeconds` | `Cluster__PollIntervalSeconds` | `3` | How often the event-bus backend polls for messages published by other nodes. |

**Multi-node deployments** swap in a real backend via the `configureClustering` callback on `AddAuthagonal` / `AddAuthagonalCore`:

```csharp
// Azure: leadership via a blob lease, event bus via a table log (Authagonal.AzureProvider)
builder.Services.AddAuthagonal(builder.Configuration,
    cluster => cluster.UseAzureStorage(blobServiceClient, tableServiceClient));

// AWS equivalent (Authagonal.AwsProvider)
builder.Services.AddAuthagonal(builder.Configuration,
    cluster => cluster.UseAwsDynamo(dynamoDb));

// Self-hosted PostgreSQL (Authagonal.SqlProvider)
builder.Services.AddAuthagonal(builder.Configuration,
    cluster => cluster.UseSql(sqlDataSource));
```

`UseAzureStorageBus` / `UseAwsDynamoBus` / `UseSqlBus` register the event bus only, keeping the in-process lease, for nodes that must receive cluster events but must never contend for leadership.

See [Scaling](scaling) for how leadership and the event bus behave across instances.

## Forwarded Headers (trusted proxy)

Authagonal keys rate limiting and account lockout on the client IP, and only emits HSTS on HTTPS requests. Behind a reverse proxy / ingress, the real client IP and scheme arrive in the `X-Forwarded-For` / `X-Forwarded-Proto` headers. These settings control **which proxy hops are trusted** to set those values, so a caller can't spoof `X-Forwarded-For` to forge the client IP.

| Setting | Env Variable | Default | Description |
|---|---|---|---|
| `ForwardedHeaders:ForwardLimit` | `ForwardedHeaders__ForwardLimit` | `1` | Number of proxy hops to honour from the right of the `X-Forwarded-For` chain. The default of `1` trusts only the single hop your ingress appends and ignores anything further left in the chain. |
| `ForwardedHeaders:KnownNetworks` | `ForwardedHeaders__KnownNetworks__0` (array) | *(empty)* | CIDR ranges (string array, e.g. `"10.0.0.0/8"`) permitted to set forwarded headers. Set this to your proxy / ingress / pod CIDR. Declaring it is what allows `X-Forwarded-Proto` to be honoured at all; see below. |
| `ForwardedHeaders:KnownProxies` | `ForwardedHeaders__KnownProxies__0` (array) | *(empty)* | Individual proxy IP addresses (string array) permitted to set forwarded headers. Use alongside or instead of `KnownNetworks`. |

```json
{
  "ForwardedHeaders": {
    "ForwardLimit": 1,
    "KnownNetworks": ["10.244.0.0/16"],
    "KnownProxies": []
  }
}
```

### The two headers are not trusted on the same terms

`X-Forwarded-For` adjusts the **client IP**, the key rate limiting, lockout and the `/_internal` guard hang off. With nothing declared, Authagonal honours it from the loopback and RFC1918 ranges and logs a warning. That is a best-effort default, and it beats the framework's behaviour with an empty trust set, which is to honour the header from *any* caller alive.

`X-Forwarded-Proto` changes the **scheme**, and the scheme decides whether `/connect/*` answers at all (RFC 6749 §3.1/§3.2), whether cookies are marked `Secure`, and whether generated absolute URLs are https. It is honoured **only** from a proxy you have declared in `KnownNetworks` / `KnownProxies`. A private address is not a declaration: Authagonal ships as a library and cannot see the network it was deployed onto, so "the peer holds a private address" is a guess about topology. On a flat LAN, a shared VPC or a shared container bridge, every neighbouring workload is inside those ranges and could assert `https` over a request that arrived in cleartext.

**If your proxy has no fixed address** (a Kubernetes ingress, a rotating load balancer, a platform that will not tell you the hop's CIDR), declare every peer a proxy:

```json
{
  "ForwardedHeaders": {
    "KnownNetworks": ["0.0.0.0/0", "::/0"]
  }
}
```

That is safe exactly when nothing but the proxy can reach the process, which is the assumption such a deployment is already relying on. Writing it down puts it somewhere it can be reviewed, rather than leaving the library to infer it. If other workloads *can* reach Kestrel directly, they can spoof the scheme and the client IP under this setting, so pin the real CIDR instead.

### Undeclared proxy: every per-source quota is shared

Rate limits keyed on the caller's address (login, registration, forgot-password, dynamic client registration, OIDC and SAML sign-in, the SAML ACS and SAML logout) need to know which client made the request. Behind a reverse proxy that is the forwarded client IP, and the forwarded client IP is only evidence if you declared the proxy that wrote it. With nothing declared, Authagonal keys those quotas on the peer it actually observes, which behind a proxy is the proxy: **every client shares one budget, and any single caller can spend it for everybody** (the login default is 30 attempts per 5 minutes).

That is deliberate rather than a bug, and it cannot be fixed in the server. The alternative, keying on the forwarded value anyway, hands a caller a fresh budget per request by varying one header, because behind an L4 load balancer the rightmost forwarded hop *is* the caller's own header. Which of the two situations you are in is exactly what the declaration tells the server and nothing else can. Declare the proxy and the quotas become per-client.

> ⚠️ **TLS-terminating proxy required, and it must be declared.** Authagonal must run behind a TLS-terminating reverse proxy (or terminate TLS itself). HSTS (`Strict-Transport-Security`) is only emitted on HTTPS requests, and the OAuth endpoints refuse plaintext requests outright unless `Auth:AllowInsecureHttp` is set, so the proxy must forward `X-Forwarded-Proto: https` **and** be named in `ForwardedHeaders:KnownNetworks` / `ForwardedHeaders:KnownProxies` for HSTS to be sent and `/connect/*` to answer at all. Declaring nothing is the common upgrade failure: the header arrives, nothing is entitled to act on it, and every `/connect/*` request answers 400 on a deployment that genuinely is on TLS. The startup log says so, and so does the refusal body.

## Outbound fetches (SSRF guard)

Authagonal makes server-initiated HTTP requests to URLs it did not choose: an upstream IdP's SAML metadata or OIDC discovery document, a client's `jwks_uri` during `private_key_jwt` authentication, a back-channel logout URI, a provisioning callback. Some of those URLs are supplied by whoever registered a client, and a URL naming `169.254.169.254` or a host inside your cluster is then a request Authagonal makes on an attacker's behalf.

Every one is also bounded in time. The fetching client's timeout (10 seconds on the clients Authagonal registers) covers the whole exchange, redirect hops and response body included. A provisioning call has a timeout of its own, covering the whole exchange in the same way: a try may be allowed longer than 10 seconds (see `TryTimeoutSeconds` in [Provisioning](provisioning)). A response larger than 1 MiB is refused for SAML metadata, OIDC discovery documents and key sets, a client's `jwks_uri`, a provisioning try and `/groups/try`. Where only the status is used (provisioning confirm, cancel and user removal, and back-channel logout), the body of a successful answer is not read. The 1 MiB limit does not apply to the admin API's provisioning test call, or to the token, userinfo and refresh requests made to an upstream OIDC provider.

Every one of those fetches is guarded twice. The **URL check** refuses non-http(s) schemes, literal internal addresses, and `localhost` / `.local` / `.internal` names, at the point the URL is accepted (an admin write, a dynamic client registration), where the error is attributable to whoever typed it. The **address check** runs at the socket: it resolves the host, refuses every returned address that is internal, and connects to an address it actually checked rather than handing the name back to the OS. That second one is what a text check cannot do, because a hostname is not text the attacker has to be honest about: `logout.attacker.test` passes every suffix and literal rule and then answers with the cloud metadata address. Because a redirect is a new connection, the address check re-runs on every hop.

Both are on by default and most deployments never notice them. Two things make them visible.

### Reaching an internal destination on purpose

Federating with an IdP that is only reachable over your private network, or provisioning an app that runs in the same cluster, is refused by exactly the same rule that stops the attack. Name those destinations:

```json
{
  "Auth": {
    "AllowedInternalTargets": ["idp.corp.internal", "*.svc.corp.internal", "10.4.0.0/16"]
  }
}
```

| Entry form | Permits |
|---|---|
| `idp.corp.internal` | That exact host, and every address it resolves to |
| `*.corp.internal` | Any host under the suffix, and every address those resolve to |
| `10.4.0.0/16`, `fd00:1234::/48` | That network, under any name |
| `10.4.1.7` | That single address, under any name |

Env-variable form is `Auth__AllowedInternalTargets__0`, `__1`, and so on. A malformed CIDR entry fails at startup rather than silently permitting nothing.

**This list only reaches the URLs you supplied.** The upstream SAML metadata fetch, upstream OIDC discovery (including the `token_endpoint`, `userinfo_endpoint` and `jwks_uri` that document names) and provisioning callbacks. It deliberately does **not** reach a client-registered `jwks_uri` or back-channel logout URI, where an internal host is never a deployment, so opening a federation target cannot also open the metadata service to an anonymous `/connect/token` request. There is no global "off".

Note that https is still required on both federation metadata URLs regardless of this list. That document carries the keys and certificates every upstream assertion is validated against, and a private network is not a secure channel.

> ⚠️ **Multi-tenant hosts: check who writes the metadata URL before you list anything.** This list is scoped to targets *you* configured, and in a single-tenant deployment the connection admin is you. If you run Authagonal for other people (a SaaS where tenant admins configure their own SAML/OIDC connections through the portal or admin API), then `MetadataLocation` is **customer**-supplied, and every entry you add here is reachable by any tenant who points a connection at it. Leave it empty on such a host (the default), and if one tenant genuinely needs an on-premises IdP, give them an egress path that terminates outside your network rather than opening one from inside it.

### If your egress requires an HTTP proxy

The address check is attached to `SocketsHttpHandler.ConnectCallback`, and with a proxy in effect .NET invokes that callback with the **proxy's** endpoint and never the target's, so the check would inspect the proxy, find it perfectly routable, and permit everything. It would fail open in precisely the networks most likely to have a proxy. So the guarded clients set `UseProxy = false`, and in a proxy-only network their fetches fail.

`Auth:AllowOutboundProxy` sends the operator-configured fetches (SAML metadata, OIDC discovery, provisioning callbacks) back through the proxy. You keep the URL check and lose the address check for them: a hostname resolving to an internal address is no longer caught. It does **not** reach the client `jwks_uri` fetch or back-channel logout delivery: those targets are registrant-chosen and reachable from anonymous requests, so there is no switch for them. A network that must proxy those needs an SSRF-filtering egress gateway in front of them.

`UseAuthagonal()` logs a warning at startup when it finds `HTTPS_PROXY`, `HTTP_PROXY` or `ALL_PROXY` set, naming which clients bypass it; otherwise the symptom is "SSO stopped working" with nothing pointing at the cause.

### What is not guarded

The BFF's outbound clients and email delivery. `AuthagonalBffOptions.Upstreams[].TargetBaseUrl` is your own configuration whose documented example is an internal address, the BFF's token client talks to the authority you configured, and the proxy already refuses any composed target that left the configured upstream authority, so a caller cannot steer those requests. `Resend` posts to a compile-time constant. All three use the ambient proxy normally.

## Rate Limiting

Built-in rate limits protect the abuse-prone endpoints:

| Endpoint | Limit | Window | Keyed on |
|---|---|---|---|
| `POST /api/auth/login` | 30 (`Auth:MaxLoginAttemptsPerIp`) | 5 minutes (`Auth:LoginWindowMinutes`) | Source address, and separately the submitted email |
| `POST /api/auth/register` | 5 (`Auth:MaxRegistrationsPerIp`) | 1 hour (`Auth:RegistrationWindowMinutes`) | Client IP |
| `POST /api/auth/forgot-password` | 3 (`Auth:MaxPasswordResetsPerEmail`) | 1 hour (`Auth:PasswordResetWindowMinutes`) | Target email |
| `POST /api/auth/forgot-password` | 15 (`Auth:MaxPasswordResetsPerIp`) | 1 hour (`Auth:PasswordResetWindowMinutes`) | Client IP |
| `POST /connect/register` (when enabled) | 10 | 1 hour | Client IP |
| SCIM endpoints | 200 | 1 minute | SCIM client, or organization for an organization-scoped credential |
| `GET /oidc/{connectionId}/login` | 60 | 1 minute | Connection and source address; a budget of its own |
| `GET /saml/{connectionId}/login` | 60 | 1 minute | Connection and source address; a budget of its own, the same size as the one on `/saml/{connectionId}/acs` |
| `GET` and `POST /saml/{connectionId}/slo`, together | 60 | 1 minute | Connection and source address; a budget of its own |

Limits are enforced **in-process per node** by default (behind the `IRateLimiter` seam), so with N instances the effective ceiling is N× the configured value. Treat these as a backstop and enforce the authoritative global limit at the edge (WAF / ingress / CDN). See [Scaling](scaling#rate-limiting).

### Cluster-wide limits (`Auth:DurableRateLimiting`)

Set `Auth:DurableRateLimiting` to `true` to move the counters into the store the deployment already
runs, so every replica shares one budget and the ceiling stops multiplying by instance count.

| | in-process (default) | durable |
|---|---|---|
| Ceiling on N replicas | N× the configured value | the configured value |
| Cost per check | none | one store round trip |
| Survives a pod restart | no | yes |
| Backends | any | Azure Table, SQL, DynamoDB |

Worth turning on when a budget guards something guessable, the device-flow `user_code` above all, where
the attempt limit is the only thing between an attacker and a code that grants a live session, and a
budget that scales with replica count is the wrong shape. Less useful for the volume limits, where the
edge is the authoritative bound anyway.

Details that matter in production:

- **It is not free.** Every rate-limit check becomes a store round trip, including on the login, token
  and SCIM paths. A single-node deployment gains nothing (there, per-node *is* cluster-wide) and should
  leave it off.
- **Fixed windows, so bursts can straddle a boundary.** A budget of N is "N per window, and up to 2N
  across a boundary", and the shipped budgets have that headroom. This is what lets the counter be a single
  atomic increment on every backend, which is the property the correctness rests on.
- **A store fault leaves per-instance limiting.** If the store throws, or does not answer within 2 seconds, the
  request is counted in the instance that received it, against a budget of the same size kept apart from the
  store's count, so an instance whose store fails only some calls can allow two to three times the budget in a
  window. The outage is logged once. A counter that other callers are still writing to when the 2 seconds run out is counted the same way. The store call is not waited on past them, even one that cannot be cancelled: it finishes on its own, may still add to the store's count, and the first such failure of an outage is logged. On SQLite, which has one writer, all the checks waiting are written together in one transaction, so a long queue is not taken for a store that cannot be reached, and a check holds no thread while it waits. A database that stays locked by another writer is different: after about 1.5 seconds the write fails with `database is locked` and the checks it was for are counted in the instance. That time holds for a WAL database, which the provider sets; on a rollback-journal database under an exclusive lock one write can run 15 to 30 seconds, though its callers are still answered after 2. Each
  instance then bounds only what it sees, so the limiter never takes the login path down and never stops limiting.
  Keep the edge rule in place.
- **Spent retries refuse the request.** On Azure Table Storage an increment is a read and a conditional write. If all 25
  attempts lose to other writers within the 2 seconds, the request is refused, not counted.
- **The host will not start** if you set this without a provider that supplies `IRateLimitCounterStore`.
  It refuses rather than quietly falling back to the per-node limiting you just turned off.
- **Counter rows are collected automatically**: DynamoDB by native TTL, SQL by `SqlExpiryReaper`, Azure
  Table by a leader-only sweep (Table Storage has neither TTL nor server-side arithmetic, so it is also
  the backend where an increment costs a read plus a conditional write).

## CORS

CORS is configured dynamically, and **scoped by path**: the previous one-line description ("origins from all
registered clients are automatically allowed") described considerably more than the provider does.

- **Client-registered origins** (`AllowedCorsOrigins` on a client) are honoured only under `/connect/` and
  `/.well-known/`. They do **not** open `/api/auth/`, `/api/v1/` or `/scim/`. A disabled client contributes
  nothing, and a malformed origin is dropped.
- **Credentials are never allowed** under `/api/auth/`, `/api/v1/`, `/scim/`, `/consent` or `/approvals`, for
  any origin, operator-configured or client-registered. A browser client calling those with
  `credentials: 'include'` from another origin will fail regardless of configuration; use a
  backend-for-frontend (see the `@authagonal/bff` package) rather than credentialed cross-origin calls.
- The client-registered origins are cached on each node and are never served once `Cache:CorsCacheMinutes` old (5 minutes by
  default). A client written through the admin API or dynamic registration drops the list held by the node that took the
  write and announces the change, so it applies at once there and on the nodes the announcement reaches; the limit covers
  the others. Each refresh reads the whole client table and starts shortly before the limit: meanwhile other requests are
  served the list the node has, and a failed read is not repeated for 5 seconds. Past the limit requests wait for the
  read, and if it fails only the configured `AllowedCorsOrigins` apply.

So an origin added to a client's `AllowedCorsOrigins` makes `/connect/*` work and does not make `/api/v1/*`
work. That is deliberate: those paths carry the session cookie and the admin surface.

## HashiCorp Vault Transit

`VaultTransitClient` talks to Vault's Transit secrets engine: sign, verify, encrypt, decrypt and keyed HMAC.
It is the building block for a Vault-backed `IFieldCipher` or `IIndexTokenizer`, which you register yourself.

**JWT signing is not delegated to Vault.** `ProtocolKeyManager` always signs with the key in
`ISigningKeyStore`, and there is no seam that substitutes a Vault key for it. See
[Extensibility](extensibility) for what that would require.

This is configured programmatically when hosting as a library.

## Full Example

```json
{
  "Storage": {
    "TableServiceUri": "https://myaccount.table.core.windows.net/",
    "NameIndexesEnabled": true
  },
  "Issuer": "https://auth.example.com",
  "LoginAppUrl": "/login",
  "Auth": {
    "MaxFailedAttempts": 5,
    "LockoutDurationMinutes": 10,
    "MaxRegistrationsPerIp": 5,
    "RegistrationWindowMinutes": 60,
    "EmailVerificationExpiryHours": 24,
    "PasswordResetExpiryMinutes": 60,
    "Pbkdf2Iterations": 100000,
    "RefreshTokenReuseGraceSeconds": 0,
    "DynamicClientRegistrationEnabled": false,
    "SigningKeyLifetimeDays": 90
  },
  "SecretProvider": {
    "VaultUri": "https://my-vault.vault.azure.net/"
  },
  "ForwardedHeaders": {
    "ForwardLimit": 1,
    "KnownNetworks": ["10.244.0.0/16"]
  },
  "Cluster": {
    "Enabled": true,
    "Secret": "shared-secret-here"
  },
  "AdminApi": {
    "Enabled": true,
    "Scope": "authagonal-admin"
  },
  "Authentication": {
    "CookieLifetimeHours": 48
  },
  "PasswordPolicy": {
    "MinLength": 8,
    "RequireUppercase": true,
    "RequireLowercase": true,
    "RequireDigit": true,
    "RequireSpecialChar": true
  },
  "Email": {
    "ResendApiKey": "re_xxx",
    "SenderEmail": "noreply@example.com",
    "SenderName": "Example Auth"
  },
  "SamlProviders": [
    {
      "ConnectionId": "azure-ad",
      "ConnectionName": "Azure AD",
      "EntityId": "https://auth.example.com",
      "MetadataLocation": "https://login.microsoftonline.com/{tenant}/FederationMetadata/2007-06/FederationMetadata.xml",
      "AllowedDomains": ["example.com"]
    }
  ],
  "OidcProviders": [
    {
      "ConnectionId": "google",
      "ConnectionName": "Google",
      "MetadataLocation": "https://accounts.google.com/.well-known/openid-configuration",
      "ClientId": "...",
      "ClientSecret": "...",
      "RedirectUrl": "https://auth.example.com/oidc/callback",
      "AllowedDomains": ["gmail.com"]
    }
  ],
  "ProvisioningApps": {
    "backend": {
      "CallbackUrl": "https://api.example.com/provisioning",
      "ApiKey": "secret"
    }
  },
  "Clients": [
    {
      "ClientId": "web",
      "ClientName": "Web App",
      "AllowedGrantTypes": ["authorization_code"],
      "RedirectUris": ["https://app.example.com/callback"],
      "PostLogoutRedirectUris": ["https://app.example.com"],
      "AllowedScopes": ["openid", "profile", "email"],
      "AllowedCorsOrigins": ["https://app.example.com"],
      "RequirePkce": true,
      "RequireClientSecret": false,
      "AllowOfflineAccess": true,
      "MfaPolicy": "Enabled",
      "BackChannelLogoutUri": "https://app.example.com/logout-callback"
    }
  ]
}
```
