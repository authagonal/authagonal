---
layout: default
title: Extensibility
---

# Extensibility

Authagonal can be hosted as a library in your own ASP.NET Core project, with full control over service implementations.

## Extension Methods

Three methods compose Authagonal into any ASP.NET Core app:

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAuthagonal(builder.Configuration);  // Services + auth + storage

var app = builder.Build();
app.UseAuthagonal();              // Middleware pipeline
app.MapAuthagonalEndpoints();     // All endpoints
app.MapFallbackToFile("index.html");
app.Run();
```

A custom host can call `app.MapAuthagonalLoginFallback()` instead of `app.MapFallbackToFile("index.html")` to inline the organization boot payload into the login pages, as the standalone server does. The bare `/` is still served as the plain `index.html`.

### Multi-Tenant Hosting

For multi-tenant deployments, use `AddAuthagonalCore()` instead. It registers endpoints, middleware, and core services but skips storage and background services; you provide those per-tenant. Signing-key management defaults to `Authagonal.Protocol`'s `ProtocolKeyManager` singleton, and a host that registers its own `IKeyManager` before `AddAuthagonalCore()` keeps it:

```csharp
builder.Services.AddScoped<ITenantContext, MyTenantContext>();
builder.Services.AddScoped<IKeyManager, MyPerTenantKeyManager>();
builder.Services.AddAuthagonalCore(builder.Configuration);
```

`IKeyManager` and store interfaces (`IClientStore`, `IScimTokenStore`, etc.) are resolved from `HttpContext.RequestServices` at request time, so scoped registrations work correctly for per-tenant isolation.

### Embedding `Authagonal.Protocol` alone

A host that wants only the OIDC protocol surface (its own authentication, its own pipeline, drop-in `/connect/*` endpoints) calls `AddAuthagonalProtocol()` + `MapAuthagonalProtocolEndpoints()` without any of `Authagonal.Server`.

`/connect/authorize`, `/connect/token`, `/connect/userinfo` and `/connect/par` refuse plaintext http in that shape too, per RFC 6749 §3.1/§3.2. Because the package is mapped into a pipeline it does not own, the requirement rides on the endpoints as a filter rather than as middleware, so it holds however you compose your pipeline and whether you map the whole surface or one endpoint at a time. Two consequences worth knowing before you upgrade:

- **Behind a TLS-terminating proxy, call `UseForwardedHeaders` with the proxy declared.** The filter reads the scheme after routing, so a forwarded `X-Forwarded-Proto: https` satisfies it. Without that middleware your host sees plaintext, which also means your cookies are not being marked `Secure` and your generated absolute URLs are wrong, so this is worth fixing rather than working around. Populate `KnownProxies` / `KnownNetworks` when you register it: ASP.NET Core reads an empty trust set as "every caller is a trusted proxy", which hands the scheme to anyone who can reach your host. If the refusal body mentions an unapplied `X-Forwarded-Proto`, this is the middleware it is asking for.
- **A host that genuinely serves the protocol surface over http sets the opt-in**, the same way the server does:

```csharp
builder.Services.AddAuthagonalProtocol(o =>
{
    o.AuthenticationScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    o.AllowInsecureHttp = builder.Environment.IsDevelopment();   // never in production
});
```

Discovery and JWKS are deliberately not gated: they are public metadata, and a client that cannot read them cannot learn it needs https in the first place.

When you use `AddAuthagonal()` (the full server) you do not set this separately: `Auth:AllowInsecureHttp` is propagated into the protocol options for you, so one switch governs the whole surface.

## Overriding Services

Register your custom implementations **before** calling `AddAuthagonal()`. Authagonal uses `TryAdd` internally, so your registrations take precedence:

```csharp
// Custom implementations, registered first so they won't be overwritten
builder.Services.AddSingleton<IAuthHook, AuditAuthHook>();
builder.Services.AddSingleton<IEmailService, SmtpEmailService>();
builder.Services.AddSingleton<ISecretProvider, AwsSecretsProvider>();

// Authagonal setup skips services that are already registered
builder.Services.AddAuthagonal(builder.Configuration);
```

`IAuthHook` is special: it is a multi-registration pipeline. Register as many hooks as you like (any lifetime, `AddScoped` included) and all of them run in registration order. The no-op `NullAuthHook` is added only when no hook has been registered by the time `AddAuthagonal()` / `AddAuthagonalCore()` runs, so always register your hooks first.

### Extensibility Points

| Interface | Default | Purpose |
|---|---|---|
| `IAuthHook` | `NullAuthHook` (no-op, added only when no hook is registered) | Lifecycle hooks for auth events: audit logging, custom validation, webhooks. Multiple hooks can be registered; all run in order |
| `IEmailService` | `NullEmailService` (no-op), or the built-in Resend sender when `Email:ResendApiKey` is configured | Email delivery for verification, password reset, and account-exists notices |
| `IProvisioningOrchestrator` | `TccProvisioningOrchestrator` (scoped) | User provisioning into downstream apps |
| `ISecretProvider` | `PlaintextSecretProvider`, or the built-in `KeyVaultSecretProvider` when `SecretProvider:VaultUri` is configured | Reversible secret storage (Key Vault, AWS Secrets Manager, Vault Transit, etc.) |
| `ITenantContext` | `DefaultTenantContext` (reads from `IConfiguration`) | Tenant resolution for multi-tenant deployments |
| `IKeyManager` | `ProtocolKeyManager` (singleton, from `Authagonal.Protocol`) | Signing key management; override for per-tenant key isolation |
| `IProvisioningAppProvider` | `ConfigProvisioningAppProvider` (scoped) | Resolves available provisioning apps; override for dynamic or per-tenant app resolution |
| `IAuditLogger` | `NullAuditLogger` (no-op) | Audit trail for configuration changes and security-relevant events; `LogAsync(AuditEntry)` carries the organization a row is about as `OrganizationId` |
| `IOrganizationEventSink` | none; registered with `AddAuthagonalOrganizationEvents<TSink>()` (scoped), and nothing runs without it | Receives every change to organizations, memberships and domains, recorded durably first and delivered at least once, in order |
| `IClientCredentialsClaimsTransformer` | `NullClientCredentialsClaimsTransformer` (singleton, from `Authagonal.Protocol`) | Validate caller-supplied context on a `client_credentials` mint and force claims onto the token, or refuse it |
| `ITokenExchangeSubjectTransformer` | `NullTokenExchangeSubjectTransformer` (singleton, from `Authagonal.Protocol`) | Subject mapping for RFC 8693 token exchange; see [Agentic Auth](agentic-auth) |
| `ITurnstileKeyProvider` | `OptionsTurnstileKeyProvider` (scoped, reads `TurnstileOptions`) | Which Turnstile sitekey and secret apply to this request |
| `IInteractiveCorsOriginPolicy` | `DenyInteractiveCorsOriginPolicy` (singleton, denies every origin) | Origins allowed to make credentialed cross-origin calls to `/api/auth/*` |

Three further seams live at the **store level** rather than in DI: `IFieldCipher`, `IIndexTokenizer`, and `IChangeWriter` (all in `Authagonal.Core.Services`). The storage providers accept them as optional constructor parameters; see their sections below.

## IAuthHook

The `IAuthHook` interface provides hooks into the authentication lifecycle. Methods on the critical path (authentication, user creation, token issuance) can throw an exception to abort the operation; the newer methods are after-the-fact notifications. Multiple `IAuthHook` implementations can be registered and all run in registration order.

```csharp
public interface IAuthHook
{
    // Core lifecycle: implement these
    Task OnUserAuthenticatedAsync(string userId, string email, string method,
        string? clientId = null, CancellationToken ct = default);
    Task OnUserCreatedAsync(string userId, string email, string createdVia,
        CancellationToken ct = default);
    Task OnLoginFailedAsync(string email, string reason,
        CancellationToken ct = default);
    Task OnTokenIssuedAsync(string? subjectId, string clientId, string grantType,
        CancellationToken ct = default);
    Task<MfaPolicy> ResolveMfaPolicyAsync(string userId, string email,
        MfaPolicy clientPolicy, string clientId, CancellationToken ct = default);
    Task OnMfaVerifiedAsync(string userId, string email, string mfaMethod,
        CancellationToken ct = default);
    Task OnUserUpdatedAsync(string userId, string email, string updatedVia,
        CancellationToken ct = default);
    Task OnUserDeletedAsync(string userId, string email, string deletedVia,
        CancellationToken ct = default);

    // Additive notifications: default no-op implementations, so existing
    // hooks keep compiling as the interface grows
    Task OnMfaVerifyFailedAsync(string userId, string email, string mfaMethod,
        CancellationToken ct = default) => Task.CompletedTask;
    Task OnEmailConfirmedAsync(string userId, string email,
        CancellationToken ct = default) => Task.CompletedTask;
    Task OnMfaEnrolledAsync(string userId, string email, string mfaMethod,
        CancellationToken ct = default) => Task.CompletedTask;
    Task OnMfaCredentialRemovedAsync(string userId, string email, string mfaMethod,
        bool mfaDisabled, CancellationToken ct = default) => Task.CompletedTask;
    Task OnRecoveryCodesRegeneratedAsync(string userId, string email,
        CancellationToken ct = default) => Task.CompletedTask;
    Task OnPasswordChangedAsync(string userId, string email, string changedVia,
        CancellationToken ct = default) => Task.CompletedTask;

    // Token gate and agentic / consent notifications (also default no-ops)
    Task OnTokenIssuingAsync(TokenIssuanceContext context,
        CancellationToken ct = default) => Task.CompletedTask;
    Task OnDelegationMintedAsync(DelegationAudit audit,
        CancellationToken ct = default) => Task.CompletedTask;
    Task OnApprovalRequestedAsync(ApprovalAudit audit,
        CancellationToken ct = default) => Task.CompletedTask;
    Task OnApprovalResolvedAsync(ApprovalAudit audit,
        CancellationToken ct = default) => Task.CompletedTask;
    Task OnAgentConsentChangedAsync(string subjectId, string clientId, string change,
        CancellationToken ct = default) => Task.CompletedTask;
    Task OnConsentRevokedAsync(string subjectId, string clientId, int grantsRemoved,
        CancellationToken ct = default) => Task.CompletedTask;
    Task OnCapabilityTicketRedeemedAsync(string ticketId, string? subjectId, string clientId,
        CancellationToken ct = default) => Task.CompletedTask;
}
```

### Parameters

| Method | Notes and `method` / `via` values |
|---|---|
| `OnUserAuthenticatedAsync` | `"password"`, `"passkey"`, `"saml"`, `"oidc"` |
| `OnUserCreatedAsync` | `"admin"`, `"saml"`, `"oidc"` |
| `OnUserUpdatedAsync` | `"admin"`, `"self"` (hosts may pass their own, e.g. a SCIM origin) |
| `OnUserDeletedAsync` | `"admin"`; notification only, the record may no longer be readable |
| `OnLoginFailedAsync` | `"user_not_found"`, `"invalid_password"`, etc. |
| `OnTokenIssuedAsync` | Grant types: `"authorization_code"`, `"refresh_token"`, `"client_credentials"` |
| `ResolveMfaPolicyAsync` | Called after password verification; returns the effective MFA policy for the user. Default: return `clientPolicy` unchanged. |
| `OnMfaVerifiedAsync` | `"totp"`, `"webauthn"`, `"recovery"` |
| `OnMfaVerifyFailedAsync` | Same methods as `OnMfaVerifiedAsync`. Fires only after valid first-factor credentials, so bursts are a strong MFA-bypass-attempt signal (distinct from `OnLoginFailedAsync`, the password stage) |
| `OnEmailConfirmedAsync` | User confirmed their email via the verification link; already persisted |
| `OnMfaEnrolledAsync` | `"totp"`, `"webauthn"`; the credential is already active |
| `OnMfaCredentialRemovedAsync` | `"totp"`, `"webauthn"`, `"recoverycode"`; `mfaDisabled` is true when the removal left no primary factor |
| `OnRecoveryCodesRegeneratedAsync` | The previous recovery-code set is invalidated |
| `OnPasswordChangedAsync` | e.g. `"reset"`; the change is persisted and existing sessions invalidated |
| `OnTokenIssuingAsync` | Pre-mint gate, unlike `OnTokenIssuedAsync`. Fires on `authorization_code`, `refresh_token` and `device_code`, and on the two agentic mints (delegated token exchange, and `client_credentials` for a client with an agent profile). Throw to refuse: a plain exception becomes `access_denied` carrying its message; throw `ProtocolTokenException` to name your own OAuth error. On refresh it runs before rotation, so a refusal leaves the presented refresh token usable. The context carries `ClientId`, `SubjectId`, `GrantType`, `Scopes`, `RequestedAuthorityJson`, and `OrganizationId` / `OrganizationSlug` when the request selected an organisation |
| `OnDelegationMintedAsync` | A delegated (composite-identity) token was minted via token exchange; notification only |
| `OnApprovalRequestedAsync` | A delegated exchange parked on an ask-policy action and a pending approval was created |
| `OnApprovalResolvedAsync` | A pending approval was approved or denied by the user |
| `OnAgentConsentChangedAsync` | `change` is `"granted"` or `"revoked"` (standing agent consent) |
| `OnConsentRevokedAsync` | A user revoked an authorized app; the consent and the client's session-bound grants are already gone. `grantsRemoved` is how many were removed (0 means none) |
| `OnCapabilityTicketRedeemedAsync` | A capability ticket was redeemed for its bound token |

### Example: Audit Logger

```csharp
public sealed class AuditAuthHook(ILogger<AuditAuthHook> logger) : IAuthHook
{
    public Task OnUserAuthenticatedAsync(string userId, string email,
        string method, string? clientId, CancellationToken ct)
    {
        logger.LogInformation("[AUDIT] Login: {Email} via {Method}", email, method);
        return Task.CompletedTask;
    }

    public Task OnUserCreatedAsync(string userId, string email,
        string createdVia, CancellationToken ct)
    {
        logger.LogInformation("[AUDIT] User created: {Email} via {Via}", email, createdVia);
        return Task.CompletedTask;
    }

    public Task OnLoginFailedAsync(string email, string reason, CancellationToken ct)
    {
        logger.LogWarning("[AUDIT] Login failed: {Email} ({Reason})", email, reason);
        return Task.CompletedTask;
    }

    public Task OnTokenIssuedAsync(string? subjectId, string clientId,
        string grantType, CancellationToken ct)
    {
        logger.LogInformation("[AUDIT] Token issued: {ClientId} ({GrantType})",
            clientId, grantType);
        return Task.CompletedTask;
    }

    // ... remaining required methods return Task.CompletedTask
}
```

### Example: Domain Restriction

```csharp
public sealed class DomainRestrictionHook : IAuthHook
{
    private static readonly HashSet<string> BlockedDomains = ["competitor.com"];

    public Task OnUserAuthenticatedAsync(string userId, string email,
        string method, string? clientId, CancellationToken ct)
    {
        var domain = email.Split('@').Last();
        if (BlockedDomains.Contains(domain))
            throw new InvalidOperationException($"Domain {domain} is not allowed");

        return Task.CompletedTask;
    }

    // ... other methods return Task.CompletedTask
}
```

## IAuditLogger and AuditEntry

`IAuditLogger` records the audit rows the library writes for configuration changes and security-relevant events. The library stores none itself: the rows go wherever your logger sends them.

```csharp
public interface IAuditLogger
{
    Task LogAsync(string actor, string action, string entityType,
        string? entityId = null, string? detail = null, CancellationToken ct = default);

    // Default member: forwards to the method above unchanged
    Task LogAsync(AuditEntry entry, CancellationToken ct = default);
}

public sealed record AuditEntry(string Actor, string Action, string EntityType,
    string? EntityId = null, string? Detail = null, string? OrganizationId = null);
```

`AuditEntry` adds one field, `OrganizationId`, set on every row the library writes about one organization (the `organization.*` actions, the organization-scoped SCIM rows, `user.invite_resent` for an invitation into one organization, and the SSO connection and SCIM token rows of a connection or token bound to an organization; [Audit rows by organization](organizations#audit-rows-by-organization) has the full list). A logger that implements only the six-parameter method keeps compiling and sees every row exactly as before. To store and read rows by organization, override the `AuditEntry` member:

```csharp
public sealed class SqlAuditLogger(AuditDb db) : IAuditLogger
{
    public Task LogAsync(string actor, string action, string entityType,
        string? entityId = null, string? detail = null, CancellationToken ct = default)
        => LogAsync(new AuditEntry(actor, action, entityType, entityId, detail), ct);

    public Task LogAsync(AuditEntry entry, CancellationToken ct = default)
        => db.InsertAsync(entry.Actor, entry.Action, entry.EntityType, entry.EntityId,
                          entry.Detail, entry.OrganizationId, ct);   // index OrganizationId
}
```

The rows and which of them carry `OrganizationId` are listed under [Organizations → Audit actions](organizations#audit-actions).

## IOrganizationEventSink

`IOrganizationEventSink` (`Authagonal.Core.Services`) is how a host hears of every change to an organization, one of its memberships or one of its domains: the ten event types `organization.created`, `organization.updated`, `organization.deleted`, `organization.member.invited`, `organization.member.joined`, `organization.member.suspended`, `organization.member.removed`, `organization.member.roles_changed`, `organization.domain.verified` and `organization.domain.removed`. Unlike an `IAuthHook` notification, an event is recorded in the host's own store before it is delivered, so a crash or a failing handler does not lose it.

```csharp
public interface IOrganizationEventSink
{
    Task DeliverAsync(OrganizationEvent evt, CancellationToken ct);
}
```

Turn it on by registering the sink with `AddAuthagonalOrganizationEvents<TSink>(Action<OrganizationEventOptions>? configure = null)`. Unlike the other extension points here it is called **after** `AddAuthagonal()` and after the storage provider's registration, because it decorates the organization stores already registered; it throws `InvalidOperationException` when they are not. Without the call nothing is recorded or dispatched and no table is created.

The sink is resolved from a new scope for each dispatch pass and receives events one at a time in commit order. Return to acknowledge an event; throw to have the same event offered again after a backoff, with later events waiting behind it. Delivery is at least once, so apply each event idempotently by `Id` and, per subject, keep the state from the highest `Version`. `OrganizationEventOptions` (`PendingTimeout`, `PollInterval`, `RetryInitialDelay`, `RetryMaxDelay`, `Retention`), the event's fields and the rest of the delivery guarantees are in [Organizations → Organization events](organizations#organization-events). A provider's own storage implements `IOrganizationEventStore` (`Authagonal.Core.Stores`), registered as a singleton before the call.

## IClientCredentialsClaimsTransformer

A `client_credentials` token has no subject, so the token-exchange seam cannot reach it. This seam is for a first-party service caller whose token must name the context it acts in (an organisation, a tenant) without a user. It runs after the client, its scopes and any RFC 8707 resources are validated, and before the token is minted.

```csharp
public interface IClientCredentialsClaimsTransformer
{
    Task<ClientCredentialsClaimsResult> TransformAsync(
        OAuthClient client,
        IReadOnlyList<string> grantedScopes,
        IReadOnlyDictionary<string, string> extraParameters,
        CancellationToken ct = default);
}
```

- `extraParameters` holds the non-protocol form parameters of the token request (single-valued, first wins), for example an `organization_id` the caller sent.
- Return `ClientCredentialsClaimsResult.Allow(claims)` to force `claims` onto the token (null or empty leaves it unchanged), or `ClientCredentialsClaimsResult.Reject(error, description)` to refuse the issuance with that OAuth error.
- Reserved protocol claim names are still blocked at mint.
- Validate the caller-supplied binding against your own authority; do not copy it onto the token unchecked.
- The default `NullClientCredentialsClaimsTransformer` is registered with `TryAddSingleton`, so register yours first to replace it.

## ITurnstileKeyProvider

Both Turnstile keys come from one object so the widget the browser renders and the secret the server verifies against can never disagree. The default `OptionsTurnstileKeyProvider` reads `SiteKey` and `SecretKey` from `TurnstileOptions`, which suits a host serving one domain. A host serving customer-supplied domains, where Cloudflare caps a widget's hostnames, registers its own scoped implementation that returns the key pair of the widget allocated to the requesting host.

```csharp
public interface ITurnstileKeyProvider
{
    string? SiteKey { get; }     // null when disabled
    string? SecretKey { get; }   // null or empty disables enforcement
}
```

Registered with `TryAddScoped`, so a registration made before `AddAuthagonal` wins.

## IInteractiveCorsOriginPolicy

The interactive auth API (`/api/auth/*`) refuses credentialed cross-origin calls by default, because it is driven by the login app served from the same origin. A host that lets a tenant build its own login screen on another origin implements this to vouch for specific origins.

```csharp
public interface IInteractiveCorsOriginPolicy
{
    ValueTask<bool> IsAllowedAsync(HttpContext context, string origin, string path);
}
```

- Consulted per request and per origin; tenant resolution has already run when it is called.
- Returning true lets that origin read authenticated responses from the account, session, profile and MFA-setup endpoints for whoever is signed in. Answer only for origins the host controls or has verified, never for one taken from the request.
- The default (`DenyInteractiveCorsOriginPolicy`, `TryAddSingleton`) returns false for every origin.

## ISecretProvider

`ISecretProvider` (in `Authagonal.Core.Services`) is the reversible-encryption seam for stored secrets such as SSO client secrets, SMTP passwords, and TOTP seeds. `ProtectAsync` turns a plaintext into a reference the store persists; `ResolveAsync` turns the reference back into the plaintext. The default `PlaintextSecretProvider` stores values as-is (the reference IS the value).

```csharp
public interface ISecretProvider
{
    Task<string> ResolveAsync(string secretReference, CancellationToken ct = default);
    Task<string> ProtectAsync(string name, string plaintext, CancellationToken ct = default);
}
```

Setting `SecretProvider:VaultUri` auto-wires the built-in `KeyVaultSecretProvider` (Azure Key Vault via `DefaultAzureCredential`). For anything else, register your own implementation before `AddAuthagonal()`.

## PII Field Encryption: IFieldCipher

`IFieldCipher` encrypts individual user PII field values (phone, company, custom attributes, email and names on the profile row) at rest. It is a store-level seam: the storage providers take it as an optional constructor parameter (e.g. `TableUserStore`), and when absent the passthrough `NullFieldCipher` applies, so encryption is strictly opt-in and unconfigured hosts keep storing plaintext.

```csharp
public interface IFieldCipher
{
    Task<string> ProtectAsync(string plaintext, CancellationToken ct = default);
    Task<string> ResolveAsync(string stored, CancellationToken ct = default);

    // Batch variants have default loop implementations; override for backends
    // with a one-round-trip batch primitive (e.g. Vault Transit)
    Task<IReadOnlyList<string>> ProtectManyAsync(IReadOnlyList<string> plaintexts,
        CancellationToken ct = default);
    Task<IReadOnlyList<string>> ResolveManyAsync(IReadOnlyList<string> stored,
        CancellationToken ct = default);
}
```

Two contract points matter. `ProtectAsync` must return a self-describing ciphertext token (e.g. Vault Transit's `vault:v{n}:...`), and `ResolveAsync` must pass a value it does not recognize as its own ciphertext through unchanged. The passthrough rule is what lets encryption roll out lazily over existing rows: a read of an un-migrated row returns the legacy plaintext, and the next write re-protects it.

## Blind-Index Search: IIndexTokenizer

`IIndexTokenizer` keeps encrypted fields searchable. It turns a normalized plaintext value into a deterministic, table-key-safe blind-index token, typically a keyed HMAC where the key lives outside the database. Determinism means an equality lookup still works ("email = x" becomes "token = HMAC(x)"), while a database dump can neither recompute nor reverse a token. Prefix search is layered on top by tokenizing each prefix of a value separately, since a keyed HMAC destroys ordering and range scans.

> **What a dump still reveals.** "Neither recompute nor reverse" is true of a single token and not of
> the index as a whole. Three residues survive, and they are worth knowing before you rely on this:
>
>   *(Fixed.)* ~~**Structure.** The prefix index writes one row per prefix, so a record's row count
>   equals the length of the indexed field.~~ Every indexed value now writes a fixed number of rows,
>   padded with decoys that no query can produce and that a dump cannot tell from real prefixes.
> - **Equality and frequency.** Tokens are deterministic by construction, which is what makes lookup
>   work, so a dump shows which records share a value and how common each value is. The domain index
>   buckets your population by employer, which often identifies people without recovering an address.
> - **Chosen plaintext.** An attacker who can both read the store *and* cause values to be indexed
>   (register an account, be provisioned over SCIM) can submit a candidate and look for its token.
>   That recovers any guessable value (common domains, common first names) no matter where the key
>   lives, because the oracle is the write path rather than the cipher.
>
> Tokenization defends against the case it was built for: someone holding a dump and nothing else,
> trying to read addresses. The two residues that remain are exactly what a registration oracle gives
> away anyway. If they are unacceptable, leave the prefix and domain index tables unconfigured
> (exact-match lookup carries neither) rather than assuming the HMAC covers them.

```csharp
public interface IIndexTokenizer
{
    Task<string> TokenizeAsync(string value, CancellationToken ct = default);
    Task<IReadOnlyList<string>> TokenizeBatchAsync(IReadOnlyList<string> values,
        CancellationToken ct = default);
}
```

Like `IFieldCipher`, it is an optional store constructor parameter with a passthrough default (`NullIndexTokenizer`), so index rows stay keyed on plaintext until you opt in. Returned tokens must be safe as Azure Table PartitionKey/RowKey values (none of `/ \ # ?` or control characters).

## Change-Log Capture: IChangeWriter

`IChangeWriter` (renamed from `ITombstoneWriter` in 0.6.0) records the key of every changed row to a dedicated change-log table, so incremental backups can find what changed without scanning the unindexed `Timestamp` column of the live tables. Deletes are captured for every table (a live-row scan cannot see a row that is gone); upserts are captured for the tables the backup reads from the log instead of scanning. Built-in implementations: `TableChangeWriter` (Azure Table Storage), `DynamoChangeWriter` (DynamoDB), and `SqlChangeWriter` (PostgreSQL / SQLite).

```csharp
public interface IChangeWriter
{
    // Deletes
    Task WriteAsync(string tableName, string partitionKey, string rowKey,
        CancellationToken ct = default);
    Task WriteBatchAsync(string tableName,
        IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default);

    // Upserts
    Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey,
        CancellationToken ct = default);
    Task WriteUpsertBatchAsync(string tableName,
        IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default);
}
```

Ordering contract for implementors and callers: write the delete tombstone BEFORE deleting the data row. A crash in the other order loses the delete from every future backup, since deletes are the one mutation class a re-scan cannot self-heal. The reverse crash is safe: a later write to the key re-stamps a newer timestamp, and merge/restore keep rows written after the tombstone.

## Custom Endpoints

Add your own endpoints alongside Authagonal's:

```csharp
app.UseAuthagonal();
app.MapAuthagonalEndpoints();

// Your custom endpoints
app.MapGet("/api/custom", () => "custom endpoint");
app.MapGet("/custom/health", () => new { status = "healthy" });

app.MapFallbackToFile("index.html");
```

A custom host can call `app.MapAuthagonalLoginFallback()` instead of `app.MapFallbackToFile("index.html")` to inline the organization boot payload into the login pages, as the standalone server does. The bare `/` is still served as the plain `index.html`.

## HashiCorp Vault Transit Integration

> **JWT signing is not delegated to Vault.** This section previously showed a DI snippet that appeared to
> enable it. Registering `VaultTransitCryptoProvider` has **no effect on token signing**:
> `ProtocolKeyManager` calls `ProtocolSigningKeyOps.BuildSigningCredentials`, which builds an
> `ECDsaSecurityKey` from the material in `ISigningKeyStore`, and nothing substitutes a
> `VaultTransitSecurityKey` for it. A host that followed the old snippet saw ES256 tokens verify against JWKS
> and reasonably concluded Vault was signing them, while the private key was generated locally on first boot
> and persisted to the primary data store, in plaintext unless an `IFieldCipher` happened to be registered.
> Read access to that store is complete impersonation of the issuer. If you have a compliance requirement that
> signing keys never leave an HSM, this does not satisfy it.
>
> The server now logs an error at startup if it finds `VaultTransitCryptoProvider` registered, so the
> misconception cannot persist silently.
>
> Making it real needs more than a DI registration: `ISigningKeyStore` would have to represent a key that has
> no local material (a Transit key *name* rather than a private scalar), `BuildSigningCredentials` would need a
> seam to return a `VaultTransitSecurityKey`, `BuildJwksAsync` would have to publish the public key read back
> from Vault, and rotation and publish-ahead would have to create and promote Transit key versions instead of
> generating locally. `VaultTransitClient`, `VaultTransitSecurityKey`, `VaultTransitSignatureProvider` and
> `VaultTransitCryptoProvider` are kept because they are the pieces that work; the wiring is what is absent.

What `VaultTransitClient` **is** good for today is the encryption and HMAC seams: a Vault-backed
`IFieldCipher` for PII at rest, or an `IIndexTokenizer` for keyed blind indexes:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpClient("Vault", client =>
{
    client.BaseAddress = new Uri("https://vault.example.com");
    client.DefaultRequestHeaders.Add("X-Vault-Token", "hvs.xxx");
});

builder.Services.AddSingleton<VaultTransitClient>();

// Your own adapters over the client. These are the seams Authagonal actually consumes.
builder.Services.AddSingleton<IFieldCipher, MyVaultFieldCipher>();
builder.Services.AddSingleton<IIndexTokenizer, MyVaultIndexTokenizer>();

builder.Services.AddAuthagonal(builder.Configuration);
```

Registering an `IFieldCipher` is also what silences `PlaintextSigningKeyWarning`, because the signing key
stores route their key material through that same seam, which is the closest thing to the original claim
that is available today: the private key still exists locally, but not in the clear.

The `VaultTransitClient` provides these operations:

| Method | Description |
|---|---|
| `SignAsync(keyName, data)` | Sign data using a Vault Transit key |
| `VerifyAsync(keyName, data, signature)` | Verify a JWS-marshaled signature via the Transit verify endpoint |
| `EncryptAsync` / `DecryptAsync` (+ `EncryptBatchAsync` / `DecryptBatchAsync`) | Symmetric encryption under an `aes256-gcm96` key; returns `vault:v{n}:...` tokens to store verbatim |
| `HmacAsync` / `HmacBatchAsync` | Keyed HMAC under an `hmac` key (blind-index tokens) |
| `CreateKeyAsync(keyName, type)` | Create a new Transit key (default: `ecdsa-p256`) |
| `EnsureKeyTypeAsync(keyName, type)` | Idempotently ensure a key exists with the desired type (recreates on type mismatch; Transit keys cannot be retyped in place) |
| `RotateKeyAsync(keyName)` | Rotate a key to a new version |
| `DeleteKeyAsync(keyName)` | Delete a key (enables `deletion_allowed` first) |
| `ReadKeyAsync(keyName)` | Read key metadata, versions, and public keys |
| `KeyExistsAsync(keyName)` | Check if a key exists |

The `VaultTransitCryptoProvider` integrates with .NET's `JsonWebTokenHandler` so that JWT signing transparently uses Vault. The `VaultTransitSecurityKey` and `VaultTransitSignatureProvider` handle the low-level integration.

## Email

The built-in Resend sender activates automatically when `Email:ResendApiKey` is configured (set `Email:SenderEmail` too). Without any `IEmailService`, mail is discarded via `NullEmailService`, and because the confirmed-email login gate defaults to on, self-registered users could never log in; `UseAuthagonal()` logs a loud startup warning in that state.

To use another provider, register your own `IEmailService` before `AddAuthagonal()`:

```csharp
public sealed class SmtpEmailService(SmtpClient smtp) : IEmailService
{
    public async Task SendVerificationEmailAsync(string email, string callbackUrl,
        CancellationToken ct = default)
    {
        var message = new MailMessage("noreply@example.com", email,
            "Verify your email", $"Click here: {callbackUrl}");
        await smtp.SendMailAsync(message, ct);
    }

    public async Task SendPasswordResetEmailAsync(string email, string callbackUrl,
        CancellationToken ct = default)
    {
        var message = new MailMessage("noreply@example.com", email,
            "Reset your password", $"Click here: {callbackUrl}");
        await smtp.SendMailAsync(message, ct);
    }
}
```

`IEmailService` also declares `SendAccountExistsEmailAsync` (sent when someone tries to register an already-registered email, keeping the registration response neutral against account enumeration). It has a default no-op implementation, so existing implementations keep compiling.

## See Also

- [demos/custom-server/](https://github.com/authagonal/authagonal/tree/master/demos/custom-server): complete working example
- [demos/sample-app/](https://github.com/authagonal/authagonal/tree/master/demos/sample-app): client app example
