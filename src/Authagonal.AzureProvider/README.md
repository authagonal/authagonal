# Authagonal.AzureProvider

Azure Table Storage implementation for Authagonal. Provides production-ready, serverless storage for users, clients, tokens, and SSO provider configurations.

## What's included

All `Authagonal.Core` store interfaces are implemented using Azure Table Storage:

| Store | Tables | Description |
|-------|--------|-------------|
| `TableUserStore` | Users, UserEmails, UserLogins, UserExternalIds, UserFirstNames, UserLastNames, UserRoles | User accounts with email index and external login associations |
| `TableClientStore` | Clients | OAuth/OIDC client registrations |
| `TableGrantStore` | Grants, GrantsBySubject, GrantsByExpiry | Tokens with optimized indexes for lookup and cleanup |
| `TableSigningKeyStore` | SigningKeys | EC P-256 key pairs for ES256 JWT signing |
| `TableOidcProviderStore` | OidcProviders | External OIDC identity provider configs |
| `TableSamlProviderStore` | SamlProviders | SAML 2.0 identity provider configs |
| `TableSsoDomainStore` | SsoDomains | Email domain-to-SSO provider routing |
| `TableUserProvisionStore` | UserProvisions | Downstream app provisioning state |
| `TableMfaStore` | MfaCredentials, MfaChallenges, MfaWebAuthnIndex | MFA credentials and challenges |
| `TableRoleStore` | Roles | Role definitions and user-role assignments |
| `TableScimTokenStore` | ScimTokens | SCIM Bearer tokens (hashed) |
| `TableScimGroupStore` | ScimGroups, ScimGroupExternalIds | SCIM-provisioned groups |
| `TableChangeWriter` | Tombstones | Change-log capture (upserts + delete tombstones) for incremental backups |
| `TableScopeStore` | Scopes | Custom scope definitions |
| `TableRevokedTokenStore` | RevokedTokens | Revoked token ids |
| `TableProvisioningAppStore` | ProvisioningApps | Downstream app registrations |
| `TableOrganizationStore` | Organizations, OrganizationSlugs | Organizations |
| `TableOrganizationMembershipStore` | OrganizationMembers, UserMemberships | Memberships |
| `TableOrganizationEventStore` | OrganizationEvents | Organization event log (table created on first use) |
| `TableBrandingSetStore` | BrandingSets | Branding sets |
| `TableAgentProfileStore` | AgentProfiles | Agent profiles |
| `TableUpstreamRefreshTokenStore` | UpstreamRefreshTokens | Federated session refresh tokens |
| `TableOwedCompensationStore` | OwedCompensations | Owed provisioning deletes |
| `TableScimGroupRoleMappingStore` | ScimGroupRoleMappings | SCIM group roles |
| `TableRateLimitCounterStore` | RateLimitCounters | Rate-limit counters |

## Usage

If you're using `Authagonal.Server`, storage is registered automatically. For standalone use:

```csharp
builder.Services.AddTableStorage(builder.Configuration["Storage:ConnectionString"]!);
```

Tables are auto-created on first run. Retry policies (5 retries, exponential backoff) are configured by default.

## Custom storage

To use a different backend (SQL, MongoDB, Cosmos DB, etc.), implement the interfaces in `Authagonal.Core` instead of referencing this package.

## Packages

| Package | Description |
|---------|-------------|
| [Authagonal.Core](https://www.nuget.org/packages/Authagonal.Core) | Core models, interfaces, and abstractions |
| [Authagonal.Protocol](https://www.nuget.org/packages/Authagonal.Protocol) | Embeddable OIDC/OAuth 2.0 protocol surface (no UI, no user store) |
| **Authagonal.AzureProvider** | Azure Table Storage backend |
| [Authagonal.AwsProvider](https://www.nuget.org/packages/Authagonal.AwsProvider) | AWS backend, DynamoDB / S3 / Secrets Manager |
| [Authagonal.Backup](https://www.nuget.org/packages/Authagonal.Backup) | Backup, restore, merge, and rollup for Azure Table Storage |
| [Authagonal.Server](https://www.nuget.org/packages/Authagonal.Server) | Full auth server, endpoints, middleware, services |

## Links

- [GitHub](https://github.com/authagonal/authagonal)
- [Documentation](https://authagonal.github.io/authagonal)
