---
layout: default
title: Installation
---

# Installation

## Docker (recommended)

Pull and run the pre-built image:

```bash
docker run -p 8080:8080 \
  -e Storage__ConnectionString="your-connection-string" \
  -e Issuer="https://auth.example.com" \
  drawboardci/authagonal
```

A new deployment also has to say how its DataProtection key ring is protected: outside `Development`, a ring that is persisted, not encrypted and still empty is refused at startup. A ring that is not encrypted and still cannot be read after several reads over a few seconds is refused too. Set `DataProtection:KeyVaultKeyId` or `DataProtection:CertificateThumbprint`, or accept a plaintext ring with `DataProtection:AllowUnencryptedKeyRing=true` (see [Configuration](configuration)).

## Docker Compose

For local development with Azurite (Azure Storage emulator):

```yaml
services:
  azurite:
    image: mcr.microsoft.com/azure-storage/azurite
    ports:
      - "10000:10000"
      - "10001:10001"
      - "10002:10002"

  authagonal:
    build: .
    ports:
      - "8080:8080"
    environment:
      - Storage__ConnectionString=DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;TableEndpoint=http://azurite:10002/devstoreaccount1;
      - Issuer=http://localhost:8080
      # Local development only: the OAuth endpoints answer plain http. See below.
      - Auth__AllowInsecureHttp=true
    depends_on:
      - azurite
```

```bash
docker compose up
```

> ⚠️ **`Auth:AllowInsecureHttp` is a development setting.** RFC 6749 §3.1/§3.2 require TLS at the authorization and token endpoints, so Authagonal refuses non-https requests to `/connect/*` unless this is set. The scheme is read after forwarded-header processing, so a proxy that terminates TLS and forwards `X-Forwarded-Proto: https` satisfies the requirement with the setting left off, which is what every deployment reachable by anyone but you should do. With it on, an on-path observer reads the authorization code, the client secret in the `Authorization: Basic` header, and the access and refresh tokens. See [Configuration](configuration#authentication).

## Building from Source

### Prerequisites

- .NET 10 SDK
- Node.js 24+

Authagonal targets `net9.0` and `net10.0`, and requires a **patched** shared framework at runtime: **9.0.23 or 10.0.16 at minimum**. That goes for both shared frameworks, `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App`, which one host can have at different patches. 10.0.16 is the first release with the `System.Text.Json` / `System.Formats.Cbor` fix for CVE-2026-128145. .NET 9 is out of support: 9.0.23 is its last release, and no 9.0 runtime has that fix. On .NET 9 the server references `System.Text.Json` 10.0.16, which has it, and `System.Formats.Cbor` 9.0.24; the advisory lists no 9.0 release of the CBOR package. See the [production security checklist](#production-security-checklist) for why, and `Auth:RequireMinimumRuntime` for turning the startup check into a refusal.

### Build

```bash
# Build everything
dotnet build

# Build the login SPA
cd login-app
npm ci
npm run build

# Run the server
dotnet run --project src/Authagonal.Server
```

### Docker Build

```bash
# Server image (multi-stage: builds SPA + .NET in one image)
docker build -t authagonal .

# Migration tool
docker build -f Dockerfile.migration -t authagonal-migration .
```

## As a Library (NuGet)

Reference the Authagonal packages in your own ASP.NET Core project. They hold no login UI files: build the login SPA into your `wwwroot` (see [Custom Server](custom-server#part-2-custom-login-ui)).

```xml
<PackageReference Include="Authagonal.Server" Version="x.y.z" />
<PackageReference Include="Authagonal.AzureProvider" Version="x.y.z" />
```

The storage provider package is pluggable: `Authagonal.AzureProvider` for Azure Table Storage (the default `AddAuthagonal()` wiring), `Authagonal.SqlProvider` for self-hosted PostgreSQL or SQLite (see [SQL backend](#sql-backend)), or `Authagonal.AwsProvider` for DynamoDB / S3 / Secrets Manager (see [AWS backend](#aws-backend)).

> **Registration order matters.** A storage provider must be registered **before** `AddAuthagonal()`. That existing `IUserStore` registration is what makes `AddAuthagonal()` skip its built-in Azure Table Storage wiring; a provider registered afterwards loses every interface `AddAuthagonal()` has already filled, silently, because those registrations use `TryAdd`.
>
> Three interfaces (`IOrganizationStore`, `IOrganizationMembershipStore` and `IScimGroupRoleMappingStore`) have empty, read-only in-memory fallbacks so DI resolves on a host that wires no store for them at all. `AddAuthagonal()` lifts those fallbacks out of the way before the storage provider registers and restores them by `TryAdd` afterwards, so a provider's durable store always wins and the fallback still covers a host without one. If you register your own implementation of any of the three, register it before `AddAuthagonal()` like any other store.

Then compose it into your `Program.cs`:

```csharp
builder.Services.AddSingleton<IAuthHook, MyAuditHook>();   // Custom hook
builder.Services.AddSingleton<IEmailService, MyEmailService>(); // Custom email
builder.Services.AddAuthagonal(builder.Configuration);

var app = builder.Build();
app.UseAuthagonal();
app.MapAuthagonalEndpoints();
app.MapFallbackToFile("index.html");
app.Run();
```

See [Extensibility](extensibility) for all override points and [demos/custom-server/](https://github.com/authagonal/authagonal/tree/master/demos/custom-server) for a complete example.

### Email

The built-in [Resend](https://resend.com) sender activates automatically when `Email:ResendApiKey` and `Email:SenderEmail` are configured, no service registration needed. Without any `IEmailService`, verification and password-reset emails are **silently discarded**, and because login requires a confirmed email by default, self-registered users can never sign in (`UseAuthagonal` logs a warning at startup). Either set the `Email:*` keys, register your own `IEmailService` before `AddAuthagonal()`, or list your domains in `Auth:AutoConfirmEmailDomains` to skip verification (dev/test only). See [Configuration → Email](configuration#email).

### Organizations and invitations

`AddAuthagonal()` registers everything the organization admin API needs, so a host that changes nothing gets it with the rest of the admin API (`AdminApi:Enabled`): `/api/v1/organizations` and the invite routes `/api/v1/profile/invite` and `/api/v1/profile/{userId}/resend-invite`. Organizations and memberships need a durable store; every provider ships one, and on Azure Table Storage nothing else is required. See [Organizations](organizations).

- **The invitation link opens `/accept-invite` on the issuer.** The standalone server's SPA fallback serves it. A host that mounts the login SPA itself must serve the app at the host root so `/accept-invite` reaches it outside the `/login` basename, or import `AcceptInvite` from `@authagonal/login` and route to it. To point the link somewhere else, register your own `IInviteLinkBuilder` before `AddAuthagonal()`.
- **Invitations need an email sender.** The built-in Resend sender sends them once `Email:ResendApiKey` and `Email:SenderEmail` are set. A host with its own `IEmailService` overrides `SendUserInviteEmailAsync`; without an override the invitee is sent the password-reset email carrying the accept link.
- **Domain proof reads DNS** through `ITxtResolver`; register your own before `AddAuthagonal()` to use another resolver.

## SQL backend

To run on your own database instead of a cloud service, reference `Authagonal.SqlProvider` and register it **before** `AddAuthagonal()`, those registrations are what make `AddAuthagonal()` skip its Azure Table Storage wiring:

```csharp
using Authagonal.SqlProvider;

// PostgreSQL: the production self-hosted backend
builder.Services.AddAuthagonalPostgres(
    "Host=db;Database=authagonal;Username=auth;Password=…;SSL Mode=VerifyFull;Root Certificate=/etc/ssl/certs/db-ca.pem");

// or SQLite: one file, no server. Suits embedded hosts, CI and small single-node deployments
builder.Services.AddAuthagonalSqlite("Data Source=authagonal.db");

builder.Services.AddAuthagonal(builder.Configuration);
```

Tables are created on startup if absent (every statement is `IF NOT EXISTS`, so it is safe to race across pods and a no-op against a schema you provisioned yourself). Their names match the DynamoDB layout. The Azure layout differs in having `UserRoles` and no `UserEmailDomains` or `UserEmailLocalPrefixes`. No `Storage:*` configuration is needed. The DataProtection key ring is persisted to the same database, so cookies and antiforgery tokens survive restarts and work across pods with no extra service.

SQLite serializes writers, so it is a single-node backend: the in-process lease and cluster event bus registered by default are the correct pairing there. A multi-pod PostgreSQL deployment wants `clustering.UseSql(dataSource)` for leader election.

> **Collation.** On PostgreSQL the key columns are pinned to `COLLATE "C"`. The key scheme is byte-ordinal throughout (prefix bounds, env-partition ranges, the grant expiry sweep, keyset paging), and a database created with a linguistic collation (`en_US.UTF-8` and ICU locales are the common defaults) would order punctuation and case differently and silently return the wrong rows. The pin makes the layout independent of how the database was created; you do not need to create it any particular way.

> ⚠️ **Key material lives in that database.** On Azure the token-signing key is in Table Storage and the DataProtection ring in a Blob container, each with independently grantable RBAC; on AWS, DynamoDB and S3. On SQL both are tables behind the same connection string as everything else, so treat the connection string as equivalent to the signing key: a `pg_dump`, a read replica, an analytics role with `SELECT`, or a restored backup otherwise yields both the ability to mint tokens for any subject and the keys behind every auth cookie. Register an `IFieldCipher` before `AddAuthagonalPostgres()` to encrypt `SigningKeys.keyMaterialJson` at rest, and set `DataProtection:KeyVaultKeyId` or `DataProtection:CertificateThumbprint` so the key ring is not stored with a bare `<masterKey>`: a new deployment that persists the ring without one is refused at startup, and an existing one is warned at `Critical` on every start. See the [package README](https://github.com/authagonal/authagonal/tree/master/src/Authagonal.SqlProvider#dataprotection-keys) for both, and for pointing the key ring at a separate schema with its own role.

See the [package README](https://github.com/authagonal/authagonal/tree/master/src/Authagonal.SqlProvider) for the table layout, the concurrency primitives behind each single-use guarantee, and how to add a dialect for another engine.

## AWS backend

To run on AWS instead of Azure, reference `Authagonal.AwsProvider` and register the AWS bundle **before** `AddAuthagonal()`, those registrations are what make `AddAuthagonal()` skip its Azure Table Storage wiring:

```csharp
using Authagonal.AwsProvider;

builder.Services.AddAuthagonalAwsStorage(
    dynamoDb,                // IAmazonDynamoDB: required
    secretsManager,          // IAmazonSecretsManager: optional; replaces the plaintext ISecretProvider
    s3,                      // IAmazonS3: optional; used for DataProtection keys
    "my-auth-keys-bucket");  // S3 bucket for the DataProtection key ring
builder.Services.AddAuthagonal(builder.Configuration);
```

The DynamoDB tables follow the Azure layout, except that there is no `UserRoles` table and there are two more, `UserEmailDomains` and `UserEmailLocalPrefixes`. They are ensured on startup (idempotent, a no-op when they're already provisioned by Terraform). Credentials resolve via the standard AWS chain (env / EC2 instance role / IRSA), so there is no connection-string-vs-managed-identity split, no `Storage:*` configuration is needed. Three tables are not made at startup: `BrandingSets`, made when the first [branding set](branding#branding-sets) is written; `OrganizationEvents`, made the first time [organization events](organizations#organization-events) are used; and `OwedCompensations`, made when the first owed compensating delete is recorded. A host that uses none of these needs neither the tables nor permission to make them. A host that provisions its tables itself creates `BrandingSets` before it defines a set, `OrganizationEvents` before it turns organization events on, and `OwedCompensations` before it provisions users into downstream apps. All three have the partition key `pk` and the sort key `sk`, both strings.

> ⚠️ **S3 DataProtection keys.** Without an S3 client + bucket, the ASP.NET Core Data Protection key ring is held in memory, fine for a single node in dev, but cookies and antiforgery tokens break on restart and across nodes in production. Always pass the S3 client and bucket for a production AWS deployment.

## Login SPA (npm)

The login UI is published as an npm package for customization:

```bash
npm install @authagonal/login react react-dom react-router
```

The package ships compiled JS and CSS, import components and styles directly in your own React app. See [Custom Server](custom-server) for a full walkthrough.

`react`, `react-dom` and `react-router` are **peer** dependencies: the build externalizes them, so the components use your application's copies rather than their own. That is what lets the exported pages call `useNavigate` inside your `<BrowserRouter>` and run their hooks against the React instance that renders them. Install them alongside the package, don't let it bring its own.

## Backend-for-Frontend (BFF)

If your SPA calls APIs with a bearer token, host the token in a BFF instead of the browser. The BFF is published as a NuGet package (`Authagonal.Bff`) and an npm package (`@authagonal/bff`); neither is part of the server image. See [Backend-for-Frontend](bff).

## Pinning a Host to an Organization

To serve a different organization on each domain, map host names to organization **ids** with `Organizations:PinnedHosts`:

```json
{
  "Organizations": {
    "PinnedHosts": {
      "login.acme.example": "org_7f3a"
    }
  }
}
```

```bash
# environment
Organizations__PinnedHosts__login.acme.example=org_7f3a

# command line
--Organizations:PinnedHosts:login.acme.example=org_7f3a
```

The host is compared case-insensitively and the port is ignored. A pinned host is held to its organization on `/connect/authorize` and `/connect/par`, and its login routes (for example `/login`, but not the bare `/`, which is served as the plain `index.html`) show that organization's name and branding. See [Organizations](organizations#pinning-a-host-to-an-organization).

## Production security checklist

Before exposing Authagonal to real traffic, confirm the following. Each item is detailed on the [Configuration](configuration) page.

- **Run on a patched .NET runtime: 9.0.23 or 10.0.16 at minimum, for both the .NET and the ASP.NET Core shared framework.** 10.0.16 is the first release with the `System.Text.Json` / `System.Formats.Cbor` fix for CVE-2026-128145. .NET 9 is out of support: 9.0.23 is its last release, and no 9.0 runtime has that fix. On .NET 9 the server references `System.Text.Json` 10.0.16, which has it, and `System.Formats.Cbor` 9.0.24; the advisory lists no 9.0 release of the CBOR package. The fixes for GHSA-37gx-xxp4-5rgx and GHSA-w3x6-4m5h-cxqf (an infinite loop and an XXE / resource-exhaustion pair in `System.Security.Cryptography.Xml`, both reachable from the **anonymous** SAML ACS endpoint) ship in the shared framework, not in any package Authagonal can reference, so nothing in your dependency graph can guarantee them. Authagonal logs `Critical` at startup when the running runtime is below the floor; set `Auth:RequireMinimumRuntime = true` to make it refuse to start instead. The published container images are already on a runtime at or above the floor.
- **Run behind a TLS-terminating proxy, and declare it.** Authagonal must sit behind a reverse proxy / ingress that terminates TLS (or terminate TLS itself). HSTS is only emitted on HTTPS and `/connect/*` refuses plaintext, so the proxy must forward `X-Forwarded-Proto: https`, and that header is ignored unless you set `ForwardedHeaders:KnownNetworks` (or `KnownProxies`) to your proxy's CIDR / address. Use `["0.0.0.0/0", "::/0"]` if the proxy has no fixed address and nothing else can reach the process. `ForwardedHeaders:ForwardLimit` defaults to `1` (trust only the last hop).
- **Set `SecretProvider:VaultUri`.** The default secret provider is **plaintext**: without Key Vault, upstream OIDC client secrets and TOTP / MFA seeds are stored in cleartext in Table Storage (and in backups). Configure Key Vault for any production deployment.
- **Lock down the admin API.** `AdminApi:Enabled` defaults to **true**. The admin scope (`AdminApi:Scope`, default `authagonal-admin`) grants full management and user impersonation. Network-restrict the `/api/v1/*` admin routes and tightly control who is issued the admin scope, or set `AdminApi:Enabled = false` if unused.
- **Protect internal endpoints.** Set `Cluster:Secret` so the internal `/_internal/backchannel-logout` endpoint requires the `X-Cluster-Secret` header (compared in constant time). With no secret the endpoint authorizes **nobody** and answers 404: a source address is not a credential, and loopback is what a same-host reverse proxy presents for every request it forwards. `Cluster:AllowLoopbackWithoutSecret` re-admits a loopback pre-forwarding peer for local development only. Nothing in the shipped product calls the endpoint, so failing closed breaks no first-party flow, so set the secret if you build your own pod-to-pod fan-out onto it.
- **Encrypt backups.** With the plaintext secret provider, backups contain secrets. The `SigningKeys` table is excluded from backups by default; if you opt in via `Backup:IncludeSigningKeys`, the backup target must be encrypted at rest. See [Backup & Restore](backup-restore).

## Migration Tool

For migrating from Duende IdentityServer + SQL Server:

```bash
docker run authagonal-migration \
  --Source:ConnectionString "Server=...;Database=...;" \
  --Target:ConnectionString "DefaultEndpointsProtocol=https;..." \
  [--DryRun true] \
  [--MigrateRefreshTokens true]
```

See [Migration](migration) for details.
