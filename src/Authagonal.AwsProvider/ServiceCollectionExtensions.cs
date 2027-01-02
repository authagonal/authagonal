using Amazon.DynamoDBv2;
using Amazon.SecretsManager;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Secrets;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Authagonal.AwsProvider;

/// <summary>
/// DI entry points for the AWS backend — the counterpart to <c>Authagonal.AzureProvider.AddTableStorage</c>.
/// The DynamoDB client resolves credentials via the standard AWS chain (env / EC2 instance role / IRSA),
/// so there is no managed-identity-vs-connection-string split like Azure's: pass a configured
/// <see cref="IAmazonDynamoDB"/> (or <see cref="IAmazonSecretsManager"/>) and go.
/// </summary>
public static class ServiceCollectionExtensions
{
    // The table names of the Azure layout, without UserRoles and with UserEmailDomains and UserEmailLocalPrefixes.
    private const string ClientsTable = "Clients";
    private const string GrantsTable = "Grants";
    private const string UpstreamRefreshTokensTable = "UpstreamRefreshTokens";
    private const string GrantsBySubjectTable = "GrantsBySubject";
    private const string GrantsByExpiryTable = "GrantsByExpiry";
    private const string SigningKeysTable = "SigningKeys";
    private const string TombstonesTable = "Tombstones";
    private const string UsersTable = "Users";
    private const string UserEmailsTable = "UserEmails";
    private const string UserLoginsTable = "UserLogins";
    private const string UserExternalIdsTable = "UserExternalIds";
    private const string UserFirstNamesTable = "UserFirstNames";
    private const string UserLastNamesTable = "UserLastNames";
    private const string UserEmailDomainsTable = "UserEmailDomains";
    private const string UserEmailLocalPrefixesTable = "UserEmailLocalPrefixes";
    private const string RolesTable = "Roles";
    private const string ScopesTable = "Scopes";
    private const string BrandingSetsTable = "BrandingSets";
    private const string RevokedTokensTable = "RevokedTokens";
    private const string ProvisioningAppsTable = "ProvisioningApps";
    private const string AgentProfilesTable = "AgentProfiles";
    private const string UserProvisionsTable = "UserProvisions";
    private const string OwedCompensationsTable = "OwedCompensations";
    private const string OidcProvidersTable = "OidcProviders";
    private const string SamlProvidersTable = "SamlProviders";
    private const string SsoDomainsTable = "SsoDomains";
    private const string ScimTokensTable = "ScimTokens";
    private const string ScimGroupsTable = "ScimGroups";
    private const string RateLimitCountersTable = "RateLimitCounters";
    private const string ScimGroupExternalIdsTable = "ScimGroupExternalIds";
    private const string ScimGroupRoleMappingsTable = "ScimGroupRoleMappings";
    private const string MfaCredentialsTable = "MfaCredentials";
    private const string MfaChallengesTable = "MfaChallenges";
    private const string MfaWebAuthnIndexTable = "MfaWebAuthnIndex";
    private const string SamlReplayCacheTable = "SamlReplayCache";
    private const string OidcStateStoreTable = "OidcStateStore";
    private const string OrganizationsTable = "Organizations";
    private const string OrganizationSlugsTable = "OrganizationSlugs";
    private const string OrganizationMembersTable = "OrganizationMembers";
    private const string UserMembershipsTable = "UserMemberships";
    private const string OrganizationEventsTable = "OrganizationEvents";

    // Default TTLs for the transient SAML-replay / OIDC-state caches (the Azure path reads these from
    // CacheOptions, which lives in Authagonal.Server; for the single-tenant AWS host these defaults match).
    private static readonly TimeSpan SamlReplayTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan OidcStateTtl = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Registers the DynamoDB-backed stores. Eagerly ensures the tables exist (idempotent — a no-op when
    /// they're already provisioned by Terraform). Single-env hosts use the live partitioner.
    /// </summary>
    /// <param name="nameIndexesEnabled">
    /// When false, the UserFirstNames / UserLastNames tables are neither provisioned nor written, and
    /// <see cref="IUserStore.SearchAsync"/> degrades from "email + name prefix" to "email prefix only"
    /// — mirroring the Azure overload.
    /// </param>
    /// <remarks>
    /// Implements the full <c>Authagonal.Core.Stores</c> surface: tombstone writer, client,
    /// signing-key, grant, user, role, scope, branding-set, revoked-token, provisioning-app, user-provision,
    /// OIDC/SAML provider, SSO-domain, SCIM token/group/role-mapping, organization/organization-membership,
    /// and MFA stores.
    /// </remarks>
    public static IServiceCollection AddDynamoStorage(this IServiceCollection services, IAmazonDynamoDB db, bool nameIndexesEnabled = true)
    {
        var tables = new List<string>
        {
            ClientsTable, GrantsTable, GrantsBySubjectTable, GrantsByExpiryTable, SigningKeysTable, TombstonesTable,
            UsersTable, UserEmailsTable, UserLoginsTable, UserExternalIdsTable,
            UserEmailDomainsTable, UserEmailLocalPrefixesTable,
            RolesTable, ScopesTable, RevokedTokensTable, ProvisioningAppsTable, AgentProfilesTable, UserProvisionsTable,
            OidcProvidersTable, SamlProvidersTable, SsoDomainsTable, UpstreamRefreshTokensTable,
            ScimTokensTable, ScimGroupsTable, ScimGroupExternalIdsTable, ScimGroupRoleMappingsTable,
            MfaCredentialsTable, MfaChallengesTable, MfaWebAuthnIndexTable,
            SamlReplayCacheTable, OidcStateStoreTable, RateLimitCountersTable,
            OrganizationsTable, OrganizationSlugsTable, OrganizationMembersTable, UserMembershipsTable,
        };
        if (nameIndexesEnabled) tables.AddRange([UserFirstNamesTable, UserLastNamesTable]);

        // Tables whose rows are transient by construction get DynamoDB TTL. Everything here is
        // written by a flow that either completes in minutes or expires on its own, and every one of
        // them was previously retained forever — including UpstreamRefreshTokens, which holds live
        // credentials for another IdP.
        //
        // SamlReplayCache rows carry their own expiry: an assertion id's TTL is set from the assertion's
        // acceptance deadline, so it is never reclaimed while the assertion could still be presented.
        var expiring = new HashSet<string>(StringComparer.Ordinal)
        {
            OidcStateStoreTable, MfaChallengesTable, RevokedTokensTable, UpstreamRefreshTokensTable,
            SamlReplayCacheTable,
            // A rate-limit bucket is dead the moment its window passes and is never addressed again, so
            // TTL is exactly right here — and necessary, since keys embed caller-supplied values and an
            // anonymous endpoint would otherwise leave one permanent row per attempt.
            RateLimitCountersTable,
        };

        var ttlProblems = new List<(string Table, DynamoTableProvisioner.TtlProblem Problem)>();
        foreach (var table in tables)
        {
            var problem = DynamoTableProvisioner.EnsureReportingTtlAsync(db, table, expiring.Contains(table))
                .GetAwaiter().GetResult();
            if (problem is not null) ttlProblems.Add((table, problem));
        }
        // Nothing here can log yet, so it is said when the host starts.
        if (ttlProblems.Count > 0)
            services.AddHostedService(sp => new DynamoTtlWarning(
                ttlProblems, sp.GetRequiredService<ILogger<DynamoTtlWarning>>()));

        var live = EnvPartitioner.Live;
        var tombstones = new DynamoChangeWriter(new DynamoTable(db, TombstonesTable));
        services.TryAddSingleton<IChangeWriter>(tombstones);

        services.TryAddSingleton<IClientStore>(new DynamoClientStore(new DynamoTable(db, ClientsTable), live, tombstones));
        services.TryAddSingleton<ISigningKeyStore>(sp =>
            new DynamoSigningKeyStore(new DynamoTable(db, SigningKeysTable), live, tombstones, sp.GetService<IFieldCipher>()));
        // The crypto seams (IFieldCipher / IIndexTokenizer) resolve lazily from the container so a
        // host that registers them BEFORE AddDynamoStorage gets PII encryption + blind-index keys —
        // the Null passthroughs apply otherwise (plaintext, the historical layout).
        services.TryAddSingleton<IGrantStore>(sp => new DynamoGrantStore(
            new DynamoTable(db, GrantsTable),
            new DynamoTable(db, GrantsBySubjectTable),
            new DynamoTable(db, GrantsByExpiryTable),
            live,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<DynamoGrantStore>(),
            tombstones,
            sp.GetService<IFieldCipher>()));
        services.TryAddSingleton<IUserStore>(sp => new DynamoUserStore(
            new DynamoTable(db, UsersTable),
            new DynamoTable(db, UserEmailsTable),
            new DynamoTable(db, UserLoginsTable),
            new DynamoTable(db, UserExternalIdsTable),
            nameIndexesEnabled ? new DynamoTable(db, UserFirstNamesTable) : null,
            nameIndexesEnabled ? new DynamoTable(db, UserLastNamesTable) : null,
            live,
            tombstones,
            new DynamoTable(db, UserEmailDomainsTable),
            new DynamoTable(db, UserEmailLocalPrefixesTable),
            sp.GetService<IFieldCipher>(),
            sp.GetService<IIndexTokenizer>()) { Logger = sp.GetService<ILoggerFactory>()?.CreateLogger<DynamoUserStore>() });
        services.TryAddSingleton<IRoleStore>(new DynamoRoleStore(new DynamoTable(db, RolesTable), live, tombstones));
        services.TryAddSingleton<IScopeStore>(new DynamoScopeStore(new DynamoTable(db, ScopesTable), live, tombstones));
        // Its table is NOT in the provisioning list above either: the first set written creates it, so a host
        // with no sets needs no new table and no permission to make one.
        services.TryAddSingleton<IBrandingSetStore>(new DynamoBrandingSetStore(new DynamoTable(db, BrandingSetsTable), live, tombstones));
        services.TryAddSingleton<IOrganizationStore>(sp => new DynamoOrganizationStore(
            new DynamoTable(db, OrganizationsTable), new DynamoTable(db, OrganizationSlugsTable), live, tombstones,
            sp.GetService<ILogger<DynamoOrganizationStore>>()));
        services.TryAddSingleton<IOrganizationMembershipStore>(new DynamoOrganizationMembershipStore(
            new DynamoTable(db, OrganizationMembersTable), new DynamoTable(db, UserMembershipsTable), live, tombstones));
        // Registered unconditionally, as the rate-limit counters are, but its table is NOT in the provisioning
        // list above: the store creates it on first use, so a host that never turns organisation events on
        // gets no new table.
        services.TryAddSingleton<IOrganizationEventStore>(
            new DynamoOrganizationEventStore(new DynamoTable(db, OrganizationEventsTable), live));
        services.TryAddSingleton<IRevokedTokenStore>(new DynamoRevokedTokenStore(new DynamoTable(db, RevokedTokensTable), live));
        services.TryAddSingleton<IProvisioningAppStore>(sp => new DynamoProvisioningAppStore(
            new DynamoTable(db, ProvisioningAppsTable), live, tombstones, sp.GetService<IFieldCipher>()));
        services.TryAddSingleton<IAgentProfileStore>(new DynamoAgentProfileStore(
            new DynamoTable(db, AgentProfilesTable), live, tombstones));
        services.TryAddSingleton<IUserProvisionStore>(new DynamoUserProvisionStore(new DynamoTable(db, UserProvisionsTable), live, tombstones));
        // Not in the provisioning list above, like the branding sets: the first debt creates the table.
        services.TryAddSingleton<IOwedCompensationStore>(new DynamoOwedCompensationStore(new DynamoTable(db, OwedCompensationsTable), live, tombstones));
        services.TryAddSingleton<IOidcProviderStore>(new DynamoOidcProviderStore(new DynamoTable(db, OidcProvidersTable), live, tombstones));
        services.TryAddSingleton<IUpstreamRefreshTokenStore>(sp => new DynamoUpstreamRefreshTokenStore(new DynamoTable(db, UpstreamRefreshTokensTable), live, sp.GetService<IFieldCipher>()));
        services.TryAddSingleton<ISamlProviderStore>(new DynamoSamlProviderStore(new DynamoTable(db, SamlProvidersTable), live, tombstones));
        services.TryAddSingleton<ISsoDomainStore>(new DynamoSsoDomainStore(new DynamoTable(db, SsoDomainsTable), live, tombstones));
        services.TryAddSingleton<IScimTokenStore>(new DynamoScimTokenStore(new DynamoTable(db, ScimTokensTable), live, tombstones));
        services.TryAddSingleton<IScimGroupStore>(new DynamoScimGroupStore(new DynamoTable(db, ScimGroupsTable), new DynamoTable(db, ScimGroupExternalIdsTable), live, tombstones));
        services.TryAddSingleton<IScimGroupRoleMappingStore>(new DynamoScimGroupRoleMappingStore(new DynamoTable(db, ScimGroupRoleMappingsTable), live, tombstones));
        services.TryAddSingleton<IMfaStore>(new DynamoMfaStore(
            new DynamoTable(db, MfaCredentialsTable),
            new DynamoTable(db, MfaChallengesTable),
            new DynamoTable(db, MfaWebAuthnIndexTable),
            live,
            tombstones));

        // Transient replay/state caches (the SAML + OIDC-federation seams). Registered behind the Core
        // interfaces so Authagonal.Server's endpoints resolve them regardless of backend.
        services.TryAddSingleton<ISamlReplayCache>(new DynamoSamlReplayCache(new DynamoTable(db, SamlReplayCacheTable), SamlReplayTtl));
        services.TryAddSingleton<IOidcStateStore>(new DynamoOidcStateStore(new DynamoTable(db, OidcStateStoreTable), OidcStateTtl));

        // Counters for the cluster-wide rate limiter. The store is registered unconditionally; whether
        // anything uses it is decided in AddAuthagonal, where durable limiting is opt-in.
        services.TryAddSingleton<IRateLimitCounterStore>(
            new DynamoRateLimitCounterStore(new DynamoTable(db, RateLimitCountersTable), live));

        return services;
    }

    /// <summary>
    /// Registers AWS Secrets Manager as the <see cref="ISecretProvider"/> (substitute for Azure Key
    /// Vault). Replaces any existing provider (e.g. the plaintext default).
    /// </summary>
    public static IServiceCollection AddSecretsManager(this IServiceCollection services, IAmazonSecretsManager client)
    {
        services.TryAddSingleton(client);
        services.Replace(ServiceDescriptor.Singleton<ISecretProvider, SecretsManagerSecretProvider>());
        return services;
    }

    /// <summary>
    /// One-call AWS composition: DynamoDB stores + (optionally) Secrets Manager secrets +
    /// (optionally) S3-persisted DataProtection keys. Call BEFORE <c>AddAuthagonal</c> — the
    /// registrations here are what make <c>AddAuthagonal</c> skip its Azure Table wiring.
    /// <code>
    /// builder.Services.AddAuthagonalAwsStorage(dynamo, secretsManager, s3, "my-auth-keys-bucket");
    /// builder.Services.AddAuthagonal(builder.Configuration);
    /// </code>
    /// Without an S3 client/bucket the DataProtection key ring is in-memory — fine for a single
    /// node in dev, but cookies/antiforgery break on restart and across nodes in production.
    /// </summary>
    public static IServiceCollection AddAuthagonalAwsStorage(
        this IServiceCollection services,
        IAmazonDynamoDB dynamoDb,
        IAmazonSecretsManager? secretsManager = null,
        Amazon.S3.IAmazonS3? s3 = null,
        string? dataProtectionBucket = null,
        bool nameIndexesEnabled = true)
    {
        services.AddDynamoStorage(dynamoDb, nameIndexesEnabled);
        if (secretsManager is not null)
            services.AddSecretsManager(secretsManager);
        if (s3 is not null && !string.IsNullOrWhiteSpace(dataProtectionBucket))
            services.PersistDataProtectionKeysToS3(s3, dataProtectionBucket);
        return services;
    }
}
