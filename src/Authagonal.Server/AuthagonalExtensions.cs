using Microsoft.AspNetCore.Http;
using System.Net.Http;
using Authagonal.Core.Clustering;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Protocol.Endpoints;
using Authagonal.Protocol.Services;
using Authagonal.Server.Endpoints;
using Authagonal.Server.Endpoints.Admin;
using Authagonal.Server.Endpoints.Scim;
using Authagonal.Server.Middleware;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Cluster;
using Authagonal.Server.Services.Oidc;
using Authagonal.Server.Services.Saml;
using Authagonal.AzureProvider;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using System.Security.Claims;

namespace Authagonal.Server;

/// <summary>
/// Extension methods for composing Authagonal into any ASP.NET Core application.
/// This is the primary integration point for hosting Authagonal as a library.
/// </summary>
public static class AuthagonalExtensions
{
    /// <summary>
    /// Registers all Authagonal services: storage, authentication, authorization, CORS,
    /// rate limiting, health checks, and background tasks.
    /// <para>
    /// Override extensibility points by registering your implementations <b>before</b> calling this method:
    /// <c>IEmailService</c>, <c>IAuthHook</c>, <c>IProvisioningOrchestrator</c>, <c>ISecretProvider</c>.
    /// </para>
    /// </summary>
    /// <summary>
    /// Full single-tenant registration. Calls <see cref="AddAuthagonalCore"/> and adds
    /// singleton stores, KeyManager, background services, and other single-tenant infrastructure.
    /// </summary>
    /// <remarks>
    /// <b>Registration order: a storage provider goes BEFORE this call.</b> Registering
    /// <c>AddAuthagonalPostgres</c>, <c>AddDynamoStorage</c> or your own <c>IUserStore</c> first is what
    /// makes this method skip its built-in Azure Table Storage wiring — the check is for an existing
    /// <c>IUserStore</c> registration. A provider registered afterwards loses every interface this
    /// method has already filled, silently, because those use <c>TryAdd</c>.
    /// <para>
    /// Three interfaces are special-cased, and the reason is worth knowing if you are adding a fourth.
    /// <c>IOrganizationStore</c>, <c>IOrganizationMembershipStore</c> and
    /// <c>IScimGroupRoleMappingStore</c> have empty, read-only in-memory fallbacks in
    /// <see cref="AddAuthagonalCore"/> so that DI resolves on a host wiring no store at all. Those
    /// fallbacks are lifted out of the way before the storage provider registers and restored by
    /// <c>TryAdd</c> afterwards, so the provider's durable store wins and the fallback still covers a
    /// host with no provider. Without that dance <c>TryAdd</c> keeps the FIRST registration rather than
    /// the best one, and the provider's never happens: the host resolves a store that answers empty
    /// forever and refuses every write, with nothing logged.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Interfaces whose only registration in <see cref="AddAuthagonalCore"/> is an empty, read-only
    /// in-memory fallback: the last resort for a host that wires no durable store at all.
    /// </summary>
    /// <remarks>
    /// They have to be lifted out of the way before a storage provider registers, and put back after.
    /// Both sides use <c>TryAdd</c>, and <c>TryAdd</c> keeps the FIRST registration rather than the
    /// best one — so with the fallback already in the collection the provider's own registration was
    /// not merely losing, it never happened, and no amount of inspecting the collection afterwards
    /// could tell that a durable store had been available. The effect on a batteries-included host was
    /// that organizations could never be created and a SCIM group→role mapping could never be read:
    /// the store resolved, answered empty forever and refused every write, with nothing logged.
    /// </remarks>
    private static readonly Type[] InMemoryFallbackServices =
    [
        typeof(IOrganizationStore),
        typeof(IOrganizationMembershipStore),
        typeof(IScimGroupRoleMappingStore),
    ];

    /// <summary>
    /// Removes the fallback registrations so a storage provider's <c>TryAdd</c> actually takes effect.
    /// Only removes a descriptor whose implementation is the known fallback type, so a host's own
    /// deliberate store — registered before this call — is left exactly where it is.
    /// </summary>
    private static void LiftInMemoryFallbacks(IServiceCollection services)
    {
        foreach (var descriptor in services
            .Where(d => InMemoryFallbackServices.Contains(d.ServiceType) && IsInMemoryFallback(d))
            .ToList())
        {
            services.Remove(descriptor);
        }

        static bool IsInMemoryFallback(ServiceDescriptor d) =>
            d.ImplementationType == typeof(InMemoryOrganizationStore)
            || d.ImplementationType == typeof(InMemoryOrganizationMembershipStore)
            || d.ImplementationType == typeof(InMemoryScimGroupRoleMappingStore);
    }

    /// <summary>
    /// Puts the fallbacks back, by <c>TryAdd</c>, so they apply only where the provider supplied
    /// nothing.
    /// </summary>
    private static void RestoreInMemoryFallbacks(IServiceCollection services)
    {
        services.TryAddSingleton<IOrganizationStore, InMemoryOrganizationStore>();
        services.TryAddSingleton<IOrganizationMembershipStore, InMemoryOrganizationMembershipStore>();
        services.TryAddSingleton<IScimGroupRoleMappingStore, InMemoryScimGroupRoleMappingStore>();
    }

    public static IServiceCollection AddAuthagonal(this IServiceCollection services, IConfiguration configuration, Action<ClusteringBuilder>? configureClustering = null)
    {
        services.AddAuthagonalCore(configuration, configureClustering);

        // ---------------------------------------------------------------------------
        // Single-tenant storage. Two configuration paths:
        //   - Storage:ConnectionString — connection string with AccountKey (dev / Azurite)
        //   - Storage:TableServiceUri  — managed-identity URI like
        //     https://{account}.table.core.windows.net/. The host is responsible for
        //     granting the workload's identity Storage Table Data Contributor.
        // The MI path is preferred in production; access keys never need to land in
        // a K8s secret.
        // ---------------------------------------------------------------------------
        var storageConnectionString = configuration["Storage:ConnectionString"];
        var tableServiceUri = configuration["Storage:TableServiceUri"];
        // Default true to keep existing config-driven deployments working unchanged.
        // Set false on hosts that don't expose admin name-prefix search to skip
        // the UserFirstNames / UserLastNames index writes (which use a single hot
        // partition and cap throughput at ~2k ops/sec at scale).
        var nameIndexesEnabled = configuration.GetValue("Storage:NameIndexesEnabled", true);
        // Out of the way before the provider registers — see LiftInMemoryFallbacks for why "after"
        // cannot work.
        LiftInMemoryFallbacks(services);
        if (!services.Any(d => d.ServiceType == typeof(Authagonal.Core.Stores.IUserStore)))
        {
            if (!string.IsNullOrWhiteSpace(tableServiceUri))
            {
                services.AddTableStorage(new Uri(tableServiceUri), new Azure.Identity.DefaultAzureCredential(), nameIndexesEnabled);
            }
            else if (!string.IsNullOrWhiteSpace(storageConnectionString))
            {
                services.AddTableStorage(storageConnectionString, nameIndexesEnabled);
            }
            else
            {
                throw new InvalidOperationException("Either Storage:ConnectionString or Storage:TableServiceUri must be configured");
            }
        }

        // …and back afterwards, by TryAdd, so they apply only where the provider supplied nothing.
        RestoreInMemoryFallbacks(services);

        // Data protection
        var dataProtection = services.AddDataProtection()
            .SetApplicationName("Authagonal");
        var dpBlobUri = configuration["DataProtection:BlobUri"];
        if (!string.IsNullOrWhiteSpace(dpBlobUri))
        {
            dataProtection.PersistKeysToAzureBlobStorage(new Uri(dpBlobUri), new Azure.Identity.DefaultAzureCredential());
        }
        else if (!string.IsNullOrWhiteSpace(storageConnectionString) &&
                 !storageConnectionString.Contains("devstoreaccount1", StringComparison.OrdinalIgnoreCase))
        {
            var blobServiceClient = new BlobServiceClient(storageConnectionString);
            var container = blobServiceClient.GetBlobContainerClient(DataProtectionBlobUri.ContainerName);
            container.CreateIfNotExists();
            var blobClient = container.GetBlobClient(DataProtectionBlobUri.BlobName);
            dataProtection.PersistKeysToAzureBlobStorage(blobClient);
        }
        else if (DataProtectionBlobUri.BlobServiceUriFor(tableServiceUri) is { } derivedBlobService)
        {
            // The managed-identity path — the one production is told to use — attached NO repository at
            // all, because persistence keyed off DataProtection:BlobUri or a connection string and this
            // configuration supplies neither. The result was the per-machine file store: a key ring
            // destroyed on every restart and never shared between pods, so restarts signed everyone out
            // and two replicas could not read each other's cookies. The blob endpoint is the table
            // endpoint's sibling on the same account, so the URI follows from what is already configured
            // rather than needing a second setting nobody knew to set.
            var derivedContainer = new BlobServiceClient(derivedBlobService, new Azure.Identity.DefaultAzureCredential())
                .GetBlobContainerClient(DataProtectionBlobUri.ContainerName);

            // Best-effort, exactly as on the connection-string branch. An identity granted Blob Data
            // Contributor but not Blob Container Contributor cannot create it and does not need to once
            // it exists; a container that genuinely is not there surfaces as a hard failure on the first
            // key write rather than as silence, which is the right way round for a key ring.
            try { derivedContainer.CreateIfNotExists(); } catch (Azure.RequestFailedException) { }

            dataProtection.PersistKeysToAzureBlobStorage(
                derivedContainer.GetBlobClient(DataProtectionBlobUri.BlobName));
        }

        // Encrypt the key ring at rest when the operator supplies a key. Without this the ring is
        // persisted as PLAINTEXT XML on every backend — no IXmlEncryptor is configured by default —
        // and that ring protects the auth cookie, so anyone who can read the store can mint a valid
        // session for any user. ASP.NET Core does warn about it, at Information level, which the
        // shipped log configuration (Microsoft.AspNetCore: Warning) discards.
        var dpKeyVaultKeyId = configuration["DataProtection:KeyVaultKeyId"];
        var dpCertificateThumbprint = configuration["DataProtection:CertificateThumbprint"];
        if (!string.IsNullOrWhiteSpace(dpKeyVaultKeyId))
        {
            dataProtection.ProtectKeysWithAzureKeyVault(
                new Uri(dpKeyVaultKeyId), new Azure.Identity.DefaultAzureCredential());
        }
        else if (!string.IsNullOrWhiteSpace(dpCertificateThumbprint))
        {
            dataProtection.ProtectKeysWithCertificate(dpCertificateThumbprint);
        }

        // Neither "is the ring durable" nor "is it encrypted" is decided here. A SQL or S3 host
        // attaches its own repository — and could attach its own encryptor — before or after this
        // call, which this code cannot see in either ordering. Both questions are therefore answered
        // once, at startup, from the resolved options. That is also what fixes the encryption check
        // having been a registration-time throw guarded on the two Azure settings: correct for Azure,
        // and silent for every other persistent backend.
        services.AddSingleton<IHostedService>(sp => new KeyRingStartupCheck(
            sp.GetRequiredService<IOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>>(),
            sp.GetRequiredService<IHostEnvironment>(),
            sp.GetRequiredService<ILogger<KeyRingStartupCheck>>(),
            configuration.GetValue("DataProtection:AllowUnencryptedKeyRing", false)));

        // Signing-key management is provided by Authagonal.Protocol's ProtocolKeyManager
        // (registered via AddAuthagonalCore → AddAuthagonalProtocol). Single-tenant hosts
        // get it as an IKeyManager singleton; multi-tenant hosts that registered their own
        // IKeyManager before AddAuthagonalCore keep theirs.

        // JWT key resolver (uses root provider, fine for singleton ProtocolKeyManager)
        services.AddSingleton<IPostConfigureOptions<JwtBearerOptions>>(sp =>
            new JwtBearerKeyResolverPostConfigure(sp));

        // Background services that depend on keyed TableClient or singleton stores
        services.AddHostedService<TokenCleanupService>();
        // Pays the compensating DELETEs a failed provisioning transaction could not make (D-9). Resolves the
        // provider's IOwedCompensationStore from a scope of its own and stops at once when there is none; with
        // nothing owed it reads one partition every few minutes and calls nothing.
        services.AddHostedService<OwedCompensationRetrier>();
        // Grant reconciliation scans the raw grant index tables directly (keyed TableClients), so it's
        // Azure-only; register it only when the Azure backend provided those clients. On other backends,
        // expiry cleanup is handled by TokenCleanupService via IGrantStore.RemoveExpiredAsync.
        // It takes its EnvPartitioner from the container; AddAuthagonalCore registers Live.
        if (services.Any(d => d.IsKeyedService && (d.ServiceKey as string) == "Grants"))
            services.AddHostedService<GrantReconciliationService>();
        services.AddHostedService<SigningKeyRotationService>();
        // Before the client seeder, which checks the set a client names.
        services.AddHostedService<BrandingSetSeedService>();
        // Looks verified organization domains up again. Here and not in AddAuthagonalCore, like the services
        // above: a multi-tenant host calls OrganizationOperations.RevalidateDomainsAsync per tenant itself.
        services.AddHostedService<OrganizationDomainRecheckService>();
        services.AddHostedService<ClientSeedService>();
        services.AddHostedService<ProviderSeedService>();
        services.AddHostedService<ScopeSeedService>();
        // After the scope seeder, so a scope gated on a role (Scope.AllowedRoles) and the role it
        // names come up in that order on a fresh environment.
        services.AddHostedService<RoleSeedService>();

        // SAML replay cache + OIDC state store live behind the ISamlReplayCache / IOidcStateStore seams.
        // The Azure backend exposes keyed TableClients; when present, wire the Table-backed impls. An AWS
        // host pre-registers the DynamoDB impls (AddDynamoStorage), so these gated TryAdds are no-ops there.
        if (services.Any(d => d.IsKeyedService && (d.ServiceKey as string) == "SamlReplayCache"))
        {
            services.TryAddSingleton<ISamlReplayCache>(sp =>
                new SamlReplayCache(sp.GetRequiredKeyedService<TableClient>("SamlReplayCache"), sp.GetRequiredService<IOptions<CacheOptions>>()));

            // A SAML login writes a request row. A request row is dead
            // once it is older than SamlReplayLifetimeMinutes, which is how the read path judges it, so it
            // is collected by CreatedAt. An assertion row lives as long as the assertion can be accepted
            // and states that in ExpiresAt; one that states nothing is kept.
            services.AddSingleton<IHostedService>(sp => new TableExpirySweepService(
                sp.GetRequiredKeyedService<TableClient>("SamlReplayCache"),
                "CreatedAt",
                "SAML request",
                sp.GetRequiredService<Core.Clustering.ILeaderElection>(),
                sp.GetRequiredService<ILogger<TableExpirySweepService>>(),
                age: TimeSpan.FromMinutes(sp.GetRequiredService<IOptions<CacheOptions>>().Value.SamlReplayLifetimeMinutes)
                    + TableExpirySweepService.ClockSkewMargin,
                rowKey: SamlReplayCache.RequestRowKey));
            services.AddSingleton<IHostedService>(sp => new TableExpirySweepService(
                sp.GetRequiredKeyedService<TableClient>("SamlReplayCache"),
                "ExpiresAt",
                "SAML replay id",
                sp.GetRequiredService<Core.Clustering.ILeaderElection>(),
                sp.GetRequiredService<ILogger<TableExpirySweepService>>(),
                age: TableExpirySweepService.ClockSkewMargin));
        }
        if (services.Any(d => d.IsKeyedService && (d.ServiceKey as string) == "OidcStateStore"))
        {
            services.TryAddSingleton<IOidcStateStore>(sp =>
                new OidcStateStore(sp.GetRequiredKeyedService<TableClient>("OidcStateStore"), sp.GetRequiredService<IOptions<CacheOptions>>()));

            // Azure Table has no TTL, and the anonymous federation-login endpoint writes one of these
            // rows on every hit. Without a sweep every abandoned attempt left a permanent row holding
            // a code verifier and a nonce.
            services.AddSingleton<IHostedService, Authagonal.Server.Services.Oidc.OidcStateSweepService>();
        }

        // Azure Table has no TTL, so three tables that every other backend collects automatically were
        // accumulating forever on the DEFAULT backend: abandoned MFA challenges (user id, client id, return
        // URL, WebAuthn challenge), upstream IdP refresh tokens (a live credential for another provider), and
        // revoked-token entries whose own comment says the expiry reapers keep the list bounded. DynamoDB
        // expires all three natively; SqlExpiryReaper's table list covers all three. See
        // TableExpirySweepService.
        //
        // Registered only when the Azure backend supplied these keyed clients, the same guard
        // GrantReconciliationService uses.
        foreach (var (key, expiryProperty, description) in new[]
                 {
                     ("MfaChallenges", "ExpiresAt", "MFA challenge"),
                     ("RevokedTokens", "ExpiresAt", "revoked token"),
                     // Nullable on this one: a row with no stated expiry is deliberately never swept, because
                     // it holds an upstream credential and a sweep must not invent an expiry for it.
                     ("UpstreamRefreshTokens", "ExpiresUtc", "upstream refresh token"),
                 })
        {
            if (!services.Any(d => d.IsKeyedService && (d.ServiceKey as string) == key)) continue;

            var sweptKey = key;
            var sweptProperty = expiryProperty;
            var sweptDescription = description;
            services.AddSingleton<IHostedService>(sp => new TableExpirySweepService(
                sp.GetRequiredKeyedService<TableClient>(sweptKey),
                sweptProperty,
                sweptDescription,
                sp.GetRequiredService<Core.Clustering.ILeaderElection>(),
                sp.GetRequiredService<ILogger<TableExpirySweepService>>()));
        }

        // Health check (depends on ISigningKeyStore singleton).
        //
        // Registered as a SINGLETON on purpose: the check caches its own answer for a few seconds so an
        // anonymous caller cannot drive one storage query (and one private-key unwrap) per request, and
        // AddCheck<T> would otherwise construct a fresh instance per probe — a cache that never hits.
        services.TryAddSingleton<TableStorageHealthCheck>();
        services.AddHealthChecks()
            .AddCheck<TableStorageHealthCheck>("table_storage");

        return services;
    }

    /// <summary>
    /// Registers core Authagonal services that are safe for both single-tenant and multi-tenant hosts.
    /// Does NOT register stores, KeyManager, background services, or anything that depends on
    /// singleton store resolution. Multi-tenant hosts call this and register their own equivalents.
    /// </summary>
    public static IServiceCollection AddAuthagonalCore(this IServiceCollection services, IConfiguration configuration, Action<ClusteringBuilder>? configureClustering = null)
    {
        // ---------------------------------------------------------------------------
        // Localization
        // ---------------------------------------------------------------------------
        services.AddLocalization();
        services.AddHttpContextAccessor();

        // ---------------------------------------------------------------------------
        // Tenant context — default single-tenant reads from IConfiguration.
        // Multi-tenant hosts (e.g. Cloud) register their own scoped ITenantContext
        // before calling AddAuthagonal; TryAdd ensures it is not overwritten.
        // ---------------------------------------------------------------------------
        //
        // IssuerAliases (extra hosts this instance answers at, each as its own issuer) is read and checked
        // here, once: an entry that is wrong stops the host from starting, naming the entry. DefaultTenantContext
        // answers an alias host as that alias's issuer; the bearer scheme and the session cookie below follow.
        // Absent or empty, the set is empty and nothing below consults it.
        var issuerAliases = IssuerAliasSet.Read(configuration);
        services.TryAddSingleton<Authagonal.Core.Services.ITenantContext>(
            sp => new DefaultTenantContext(
                sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IHttpContextAccessor>(), issuerAliases));

        // ---------------------------------------------------------------------------
        // Password policy
        // ---------------------------------------------------------------------------
        var passwordPolicy = new PasswordPolicy();
        configuration.GetSection("PasswordPolicy").Bind(passwordPolicy);
        services.AddSingleton(passwordPolicy);

        // ---------------------------------------------------------------------------
        // Auth / Cache / BackgroundService options
        // ---------------------------------------------------------------------------
        services.Configure<AuthOptions>(configuration.GetSection("Auth"));

        // Refused rather than clamped: a deployment configured below the floor should fail to start
        // instead of quietly writing weaker password and client-secret hashes than its operator
        // believes it is writing, and clamping would hide the typo that caused it.
        services.AddOptions<AuthOptions>()
            .Validate(
                o => o.Pbkdf2Iterations >= AuthOptions.MinimumPbkdf2Iterations,
                $"Auth:Pbkdf2Iterations must be at least {AuthOptions.MinimumPbkdf2Iterations}. " +
                "Raising it is safe: each hash records the cost it was derived at, so existing hashes " +
                "keep verifying and are re-written on their owner's next successful login.")
            // And a CEILING, because only a floor was validated: the write path was uncapped while the verify
            // path refuses a recorded cost above this, so a value past it produced hashes this server rejects
            // the moment it reads them back — silently, from a host that started healthy, and irreversibly,
            // because the cost lives in each stored blob. See AuthOptions.MaximumPbkdf2Iterations.
            .Validate(
                o => o.Pbkdf2Iterations <= AuthOptions.MaximumPbkdf2Iterations,
                $"Auth:Pbkdf2Iterations must be at most {AuthOptions.MaximumPbkdf2Iterations}, which is the " +
                "highest cost this server will verify. A higher value writes password and client-secret hashes " +
                "that fail verification immediately — every affected credential would have to be reset, since " +
                "the cost is recorded in the stored hash.")
            .ValidateOnStart();
        services.Configure<CacheOptions>(configuration.GetSection("Cache"));
        // External SCIM issuers. Refused at startup when half-written, and an unknown key is refused too: a
        // misspelled RequiredClaims would otherwise accept tokens the operator meant to keep out.
        services.AddOptions<ScimOptions>()
            .Configure(o => configuration.GetSection("Scim:ExternalIssuers")
                .Bind(o.ExternalIssuers, binder => binder.ErrorOnUnknownConfiguration = true))
            .Configure(o => o.DeactivateAccounts = configuration.GetValue("Scim:DeactivateAccounts", false))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ScimOptions>, ScimOptionsValidator>());
        services.TryAddSingleton<ScimExternalTokenValidator>();
        services.Configure<BackgroundServiceOptions>(configuration.GetSection("BackgroundServices"));
        services.AddOptions<OrganizationDomainRecheckOptions>()
            .Bind(configuration.GetSection(OrganizationDomainRecheckOptions.SectionName))
            // The maxima too: PeriodicTimer and Task.Delay throw on a period of more than 49 days, which would
            // otherwise happen while the host starts or after it had.
            .Validate(
                o => o is
                {
                    IntervalHours: >= 1 and <= OrganizationDomainRecheckOptions.MaximumIntervalHours,
                    GraceDays: >= 0 and <= OrganizationDomainRecheckOptions.MaximumGraceDays,
                    DelayMinutes: >= 0 and <= OrganizationDomainRecheckOptions.MaximumDelayMinutes,
                    SweepIntervalMinutes: >= 1 and <= OrganizationDomainRecheckOptions.MaximumSweepIntervalMinutes,
                    MaxLookupsPerRun: >= 1,
                },
                "Organizations:DomainRecheck needs IntervalHours from 1 to "
                + $"{OrganizationDomainRecheckOptions.MaximumIntervalHours}, GraceDays from 0 to "
                + $"{OrganizationDomainRecheckOptions.MaximumGraceDays}, DelayMinutes from 0 to "
                + $"{OrganizationDomainRecheckOptions.MaximumDelayMinutes}, SweepIntervalMinutes from 1 to "
                + $"{OrganizationDomainRecheckOptions.MaximumSweepIntervalMinutes}, and MaxLookupsPerRun of at least 1.")
            .Validate(
                o => OrganizationDomainRecheckOptions.IsDnsName(o.ControlName),
                "Organizations:DomainRecheck:ControlName must be a DNS name that no claimant controls, example.com "
                + "by default: labels of 1 to 63 ASCII letters, digits, hyphens or underscores with dots between "
                + "them, 253 characters at most. Write an internationalised name in its xn-- form.")
            .ValidateOnStart();
        // Cloudflare Turnstile — opt-in: verification on /login and /register is enforced
        // only when Turnstile:SecretKey is configured; otherwise the flow is unchanged.
        services.Configure<TurnstileOptions>(configuration.GetSection("Turnstile"));
        // Scoped + TryAdd: a multi-tenant host whose widget depends on the requesting hostname registers
        // its own before this runs and keeps it. See ITurnstileKeyProvider.
        services.TryAddScoped<ITurnstileKeyProvider, OptionsTurnstileKeyProvider>();
        // The same handler policy as every other outbound client, which this one was missing: it took the
        // framework default — 100-second timeout and up to 50 automatic redirects. VerifyAsync runs on
        // anonymous POST /login and /register and fails CLOSED, so a stalled connection to Cloudflare held a
        // request slot for 100 seconds AND rejected the login: precisely the request-slot amplifier the
        // 10-second timeouts on the neighbouring registrations were added to remove. No ConnectCallback,
        // for the reason Resend has none — the target is a compile-time constant.
        services.AddHttpClient<TurnstileVerifier>()
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        // ---------------------------------------------------------------------------
        // Application services
        // ---------------------------------------------------------------------------
        services.AddSingleton<PasswordHasher>();
        services.AddSingleton<PasswordValidator>();

        // The operator's list of internal destinations this server may reach on the paths where the target
        // came from configuration or an admin API. Built once from Auth:AllowedInternalTargets — a
        // malformed CIDR entry throws here, at startup, rather than quietly permitting nothing.
        services.TryAddSingleton(sp => new Authagonal.Core.Services.OutboundAllowlist(
            sp.GetRequiredService<IOptions<AuthOptions>>().Value.AllowedInternalTargets));

        // A provisioning callback is admin-API- or configuration-supplied, and a provisioning target inside
        // the operator's own network is an ordinary deployment — so this one consults the allowlist. It is
        // still refused by default: an empty allowlist leaves the guard at full strength.
        services.AddHttpClient("Provisioning")
            // No automatic redirect following. The SSRF guard only ever inspected the URL the caller supplied,
            // so an automatic 302 reached a host it never saw — see SafeOutboundHttp, which resolves hops
            // manually and re-validates each one. The client has no timeout of its own, which would cut /try
            // off before the app's TryTimeoutSeconds: every call on it carries its own deadline (see
            // ProvisioningCallbacks, and the admin test route), so none is left unbounded.
            .ConfigureHttpClient(c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(OperatorConfiguredOutboundHandler);

        // The two clients that were named at their call sites and registered nowhere, so the factory
        // handed each one the default handler — 100-second timeout, up to 50 redirects followed.
        //
        // BackChannelLogout POSTs a signed logout_token to a client-registered URI, and Resend carries
        // the mail API key in an Authorization header. A redirect on either sends a credential to a host
        // nothing validated: for back-channel logout that host is chosen by whoever registered the
        // client, and .NET only strips Authorization when the redirect crosses origins — a same-origin
        // path change keeps it.
        // Back-channel logout delivers to a URI whoever registered the client chose, so it is strict with no
        // opt-out: no allowlist, and no proxy that could hide the target from the address check.
        services.AddHttpClient("BackChannelLogout")
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(RegistrantSuppliedOutboundHandler);
        // Resend posts to Email:ResendApiUrl, api.resend.com unless the deployment sets another (a relay or
        // proxy of its own). That URL comes only from the deployment's own configuration — never from an admin
        // API, a registrant or a request — so it is the operator's choice and there is nothing for an address
        // check to decide. So no ConnectCallback, and the ambient proxy is left alone: a guard here would need
        // UseProxy = false to mean anything, and a deployment that egresses through a mandatory proxy would
        // lose all its email.
        // The redirect refusal is what matters on this client and it stays — the request carries the mail
        // API key in an Authorization header, and .NET only strips that when a redirect crosses origins.
        services.AddHttpClient("Resend")
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        // Protocol — token service, key manager (when not pre-registered), auth-code
        // service. Server maps AuthOptions into AuthagonalProtocolOptions so there's one
        // source of truth for key lifetime / rotation / grace window.
        services.AddSingleton<IConfigureOptions<AuthagonalProtocolOptions>>(sp =>
        {
            var auth = sp.GetRequiredService<IOptions<AuthOptions>>().Value;
            return new ConfigureNamedOptions<AuthagonalProtocolOptions>(Options.DefaultName, o =>
            {
                o.SigningKeyLifetimeDays = auth.SigningKeyLifetimeDays;
                o.SigningKeyCacheRefreshMinutes = auth.SigningKeyCacheRefreshMinutes;

                // Only meaningful when SigningKeyRotationService is actually running: it is the service
                // that retires a key early, and it returns immediately when KeyRotationEnabled is false.
                // Mirroring the lead time unconditionally would make publish-ahead fire 15 days before
                // expiry on a host where nothing retires the key until it expires.
                o.KeyRotationLeadTimeDays = auth.KeyRotationEnabled ? auth.KeyRotationLeadTimeDays : 0;
                o.RefreshTokenReuseGraceSeconds = auth.RefreshTokenReuseGraceSeconds;
                o.AuthenticationScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            });
        });

        // Server-specific client-secret verifier — uses PasswordHasher so legacy
        // PBKDF2v1, ASP.NET Identity V3, and BCrypt client-secret hashes all verify
        // through the same path as user passwords. Must TryAdd before AddAuthagonalProtocol.
        services.TryAddSingleton<IClientSecretVerifier, PasswordHasherClientSecretVerifier>();

        // Names any client still on a bare unsalted digest. The verifier upgrades the hash on first
        // successful authentication, so this only ever reports clients that are not being used —
        // which are precisely the ones the automatic upgrade cannot reach.
        services.AddSingleton<IHostedService, LegacySecretHashWarning>();

        // The shared frameworks' security fixes come from the runtime, not from a package this library
        // can pin — so the floor is asserted rather than assumed. Auth:RequireMinimumRuntime turns the
        // Critical log into a refusal to start, for the deployment that would rather be down than serve
        // the anonymous SAML ACS endpoint on an unpatched runtime.
        services.AddSingleton<IHostedService>(sp => new RuntimeVersionFloor(
            sp.GetRequiredService<ILogger<RuntimeVersionFloor>>(),
            configuration.GetValue("Auth:RequireMinimumRuntime", false)));

        // The private signing key is the one secret whose exposure is total, and its at-rest
        // protection is opt-in through IFieldCipher — so its absence is stated rather than assumed.
        services.AddSingleton<IHostedService, PlaintextSigningKeyWarning>();

        // Resolved at StartAsync, not registration: the clustering extensions Replace ILeaseProvider and may
        // run either side of AddAuthagonal, so only the built container knows which provider won.
        services.AddSingleton<IHostedService, SigningKeyPublishAheadWarning>();

        // Resolved at StartAsync so a host that registers the provider either side of AddAuthagonal is caught.
        services.AddSingleton<IHostedService, VaultTransitSigningWarning>();

        // The driver for ReindexUserAsync / EnumerateUserIdsAsync / MigrateProvisioningAppsAsync, which were
        // implemented on every provider and called by nothing — so the documented way to turn on at-rest
        // encryption never rewrote an existing row. Opt-in via Auth:AtRestBackfillEnabled.
        services.AddSingleton<IHostedService, AtRestBackfillService>();
        services.AddSingleton<IHostedService, Services.Cluster.InternalEndpointAccessWarning>();
        services.AddSingleton<IHostedService, NullAuditLoggerWarning>();

        // A configured provisioning app that no call could be made to stops the start, not every sign-up.
        services.AddSingleton<IHostedService, ProvisioningTimeoutCheck>();

        // Rate limiting is in-process per node; the authoritative global limit is enforced at the edge.
        // The concrete limiter, plus a decorator that scopes every key to the current tenant. Without the
        // decorator all tenants share one budget per logical key, so one tenant can exhaust another's.
        //
        // Registered BEFORE AddAuthagonalProtocol, like IClientSecretVerifier above and for the same
        // reason: the protocol package now TryAdds a plain untenanted InProcessRateLimiter of its own, so
        // that a Protocol-only embedder gets the client-secret throttle and the PAR bound at all. A
        // TryAdd that ran first would shadow this tenant-scoping decorator — turning a per-tenant budget
        // back into one shared budget, with nothing failing to say so. The ORDER IS LOAD-BEARING; do not
        // move this below the AddAuthagonalProtocol call.
        //
        // Auth:DurableRateLimiting moves the counters into the deployment's own store so every replica
        // shares one budget. Opt-in, and in-process stays the default: it costs a store round trip on
        // every rate-limit check — the login, token and SCIM paths included — and a single-node
        // deployment gains nothing from it, since there per-node IS cluster-wide. What it buys a
        // multi-replica deployment is a bound that does not multiply by replica count, which matters for
        // the budgets guarding a guessable secret (a device user_code above all).
        var durableRateLimiting = configuration.GetValue("Auth:DurableRateLimiting", false);

        services.TryAddSingleton<InProcessRateLimiter>();
        services.TryAddSingleton<IRateLimiter>(sp =>
        {
            IRateLimiter inner = durableRateLimiting
                ? new DurableRateLimiter(
                    sp.GetService<IRateLimitCounterStore>()
                        ?? throw new InvalidOperationException(
                            "Auth:DurableRateLimiting is true but no IRateLimitCounterStore is registered. " +
                            "It comes with the Azure, SQL and AWS providers — a host composing its own " +
                            "container must register one, or set Auth:DurableRateLimiting to false. Refusing " +
                            "to start rather than falling back to per-node limiting, which is what was " +
                            "deliberately turned off."),
                    sp.GetRequiredService<ILogger<DurableRateLimiter>>())
                : sp.GetRequiredService<InProcessRateLimiter>();

            return new TenantScopedRateLimiter(inner, sp.GetRequiredService<IHttpContextAccessor>());
        });

        if (durableRateLimiting)
        {
            // Resolve the limiter at boot so a missing counter store fails the host rather than the
            // first login that happens to hit a throttle.
            services.AddSingleton<IHostedService>(sp => new RateLimiterStartupCheck(
                sp.GetRequiredService<IRateLimiter>()));

            // Azure Table has neither server-side arithmetic nor TTL. DynamoDB expires buckets itself and
            // SqlExpiryReaper collects the SQL rows, so this sweep is the Azure path's alone.
            if (services.Any(d => d.IsKeyedService && (d.ServiceKey as string) == "RateLimitCounters"))
                services.AddSingleton<IHostedService, RateLimitCounterSweepService>();
        }

        // Auth:AllowInsecureHttp has to reach the protocol options too, not just the pipeline gate.
        // MapAuthagonalEndpoints maps Protocol's PAR endpoint directly, and that endpoint carries its own
        // RFC 6749 §3.1/§3.2 filter (Authagonal.Protocol cannot rely on middleware it does not own). Two
        // switches for one decision would mean a plaintext dev host answering everything except /connect/par
        // — so the server's switch is the one an operator sets, and it is propagated here.
        var allowInsecureHttp = configuration.GetValue("Auth:AllowInsecureHttp", false);
        services.AddAuthagonalProtocol(o => o.AllowInsecureHttp = allowInsecureHttp);

        // Which organization a request is for, and whether the user and client may have it. Scoped
        // because the stores it reads are (the cloud resolves them per tenant, per request).
        services.AddScoped<OrganizationSelector>();
        // Organisation and membership administration (the admin API's /api/v1/organizations and any host
        // surface doing the same job). Scoped for the same reason; TryAdd so a host may substitute it.
        services.TryAddScoped<OrganizationOperations>();
        // Reading, setting and clearing an organisation's sign-in rules, the same way.
        services.TryAddScoped<OrganizationSignInRulesOperations>();
        // Reading, setting and clearing an organisation's SCIM settings, the same way.
        services.TryAddScoped<OrganizationScimOperations>();
        // What an organisation-scoped SCIM credential writes: the members, and what of a request reaches an account.
        services.TryAddScoped<Services.Scim.OrganizationScimWriter>();
        // And the organisation's groups: the write, the host's apps' say in it, and the roles the groups give.
        services.TryAddScoped<Services.Scim.OrganizationScimGroupWriter>();
        services.TryAddScoped<Services.Scim.OrganizationGroupCallbacks>();
        services.TryAddScoped<OrganizationGroupRoles>();
        // Finding the rule that holds an email and judging a sign-in against it: every way in asks it, and the
        // anonymous /api/auth/sign-in-methods lookup answers from it. Scoped for the stores; it reads the
        // organisations through a per-process, per-tenant snapshot, a singleton the organisation operations
        // drop on each write.
        services.TryAddSingleton<SignInRuleSnapshots>();
        services.TryAddScoped<SignInRuleService>();
        // What userinfo lately disowned, so that a later sign-in does not ask again. In this process only.
        services.TryAddSingleton<DisownedAddresses>();
        // Inviting someone by email and resending the invite, the same way: scoped, TryAdd so a host may
        // substitute it. The link the email carries is built by IInviteLinkBuilder, whose default is the
        // issuer's own /accept-invite page; a host serving the accept page elsewhere registers its own.
        services.TryAddScoped<UserInviteOperations>();
        services.TryAddScoped<IInviteLinkBuilder, DefaultInviteLinkBuilder>();
        // How the organisation email-domain proof reads DNS TXT records. Singleton: DnsClient's LookupClient is
        // thread-safe and meant to be shared. TryAdd so a host's own resolver wins (and the tests' fake).
        services.TryAddSingleton<ITxtResolver, DnsTxtResolver>();
        // The env partitioning, for services that take it from the container (GrantReconciliationService).
        // Nothing registered one, so a standalone host on the Azure backend failed to start ("Unable to
        // resolve service for type EnvPartitioner"). Live is the single-env partitioning a self-hosted host
        // runs on, the one every provider and AddServerSideSessions already use. Here rather than in
        // AddAuthagonal, which calls this first, so a host built on Core (the test factory) has it too;
        // TryAdd so a multi-env host's own registration wins.
        services.TryAddSingleton(EnvPartitioner.Live);
        // The same question asked BEFORE anyone has signed in — home-realm discovery, the login page's
        // provider list and /sso-check. Scoped for the same reason, and because it reads ITenantContext.
        services.AddScoped<PreAuthOrganizationResolver>();
        // The login document's boot payload: branding, providers and organisation from one resolution of
        // the question above. Registered here with the resolver, not in AddAuthagonal, so a host that calls
        // AddAuthagonalCore alone (the multi-tenant host does) can serve the same payload.
        services.AddScoped<LoginBootPayloadBuilder>();
        // Subject resolver — maps ClaimsPrincipal / OidcSubject back to AuthUser via the user store.
        services.AddScoped<UserStoreOidcSubjectResolver>();
        services.AddScoped<IOidcSubjectResolver>(sp => sp.GetRequiredService<UserStoreOidcSubjectResolver>());
        services.AddSingleton<TotpService>();
        services.AddSingleton<RecoveryCodeService>();
        // WebAuthn (FIDO2): the relying-party config (rp id + origin) is resolved PER REQUEST from the
        // request host inside WebAuthnService — a single startup value can't be right on a multi-tenant
        // server where each tenant is on its own host. So there's no AddFido2 singleton here.
        services.AddScoped<WebAuthnService>();

        // Extensibility points — TryAdd so custom registrations take precedence
        // Email: the built-in Resend sender activates when Email:ResendApiKey is configured.
        // Without any IEmailService, mail is discarded — and because RequireConfirmedEmailForLogin
        // defaults to true, self-registered users could never log in (UseAuthagonal warns at startup).
        if (!string.IsNullOrWhiteSpace(configuration["Email:ResendApiKey"]))
            services.TryAddSingleton<IEmailService, EmailService>();
        else
            services.TryAddSingleton<IEmailService, NullEmailService>();
        services.TryAddSingleton<IAuditLogger, NullAuditLogger>();
        services.TryAddSingleton<IClientScopeGuard, AllowAllClientScopeGuard>();
        // Capability tickets: durable, atomically single-use handles over the grant store —
        // the generalized ws-ticket primitive for hosts embedding the broker.
        services.TryAddSingleton<Authagonal.Core.Authority.ICapabilityTicketService,
            Authagonal.Core.Authority.GrantStoreCapabilityTicketService>();
        services.TryAddSingleton<IProvisioningAppQuota, UnlimitedProvisioningAppQuota>();
        // SCIM group → role mappings (empty default; the cloud registers a per-tenant store).
        services.TryAddSingleton<IScimGroupRoleMappingStore, InMemoryScimGroupRoleMappingStore>();
        // Organizations (empty defaults; the cloud registers per-tenant stores). Empty here IS the
        // pre-organizations behaviour and not a degraded one: nothing can select an organization, so
        // no membership gate engages, and a legacy AuthUser.OrganizationId keeps emitting org_id from
        // the user record exactly as before. Registered rather than left unresolvable because the
        // subject resolver takes both and every host builds one.
        services.TryAddSingleton<IOrganizationStore, InMemoryOrganizationStore>();
        services.TryAddSingleton<IOrganizationMembershipStore, InMemoryOrganizationMembershipStore>();
        // The store wins when there is one, because the ADMIN API writes to the store.
        //
        // This was TryAddScoped<IProvisioningAppProvider, ConfigProvisioningAppProvider>() and nothing else,
        // and ConfigProvisioningAppProvider reads the ProvisioningApps:* configuration section. Meanwhile
        // /api/v1/provisioning/apps (list/create/update/delete/test) reads and writes IProvisioningAppStore,
        // and TccProvisioningOrchestrator resolves apps ONLY through IProvisioningAppProvider. So every app an
        // operator created or edited through the admin API was persisted and then never consulted by anything
        // — provisioning ran against config alone. StoreProvisioningAppProvider exists precisely to bridge
        // the two and was registered nowhere in the repository.
        //
        // Registered per-request rather than by TryAdd-ing a concrete type, so a host that registers its own
        // IProvisioningAppProvider still wins (TryAdd), and so the choice is made against the store actually
        // present in the container rather than at composition time.
        services.TryAddScoped<IProvisioningAppProvider>(sp =>
            sp.GetService<IProvisioningAppStore>() is { } store
                ? new StoreProvisioningAppProvider(store)
                : new ConfigProvisioningAppProvider(sp.GetRequiredService<IConfiguration>()));
        services.TryAddScoped<IProvisioningOrchestrator, TccProvisioningOrchestrator>();
        // Auth hooks — multiple IAuthHook implementations can be registered and all will run.
        // NullAuthHook is only added if no hooks are registered by the host.
        if (!services.Any(s => s.ServiceType == typeof(IAuthHook)))
            services.AddSingleton<IAuthHook, NullAuthHook>();
        // After the check above, so it keeps its meaning (a host with no hooks of its own gets NullAuthHook):
        // the library's own hook that activates a user's invited organisation memberships when their address
        // is confirmed, which is what accepting an invite does. Appended, so it runs after the host's hooks.
        services.AddSingleton<IAuthHook, OrganizationInviteActivationHook>();

        // Secret provider: defaults to plaintext; set SecretProvider:VaultUri to use Key Vault.
        // UseAuthagonal warns at startup when the plaintext default is what a non-Development host
        // ends up with, because "documented in one line of installation.md" is not a diagnostic.
        var secretProviderOptions = new SecretProviderOptions();
        configuration.GetSection("SecretProvider").Bind(secretProviderOptions);
        services.TryAddSingleton(secretProviderOptions);

        var vaultUri = configuration["SecretProvider:VaultUri"];
        if (!string.IsNullOrWhiteSpace(vaultUri))
        {
            var secretClient = new Azure.Security.KeyVault.Secrets.SecretClient(
                new Uri(vaultUri), new Azure.Identity.DefaultAzureCredential());
            services.AddSingleton(secretClient);
            services.AddSingleton<ISecretProvider, KeyVaultSecretProvider>();
        }
        else
        {
            services.TryAddSingleton<ISecretProvider, PlaintextSecretProvider>();
        }

        // ---------------------------------------------------------------------------
        // SAML services
        // ---------------------------------------------------------------------------
        // An upstream IdP's metadata URL is operator/admin-configured, and an IdP reachable only over a
        // private network is a first-class deployment for an auth product — so the allowlist applies here.
        // Empty by default, which leaves this exactly as strict as it was.
        services.AddHttpClient("SamlMetadata")
            // No automatic redirect following, and a bounded timeout. The SSRF guard only ever inspected the
            // URL the caller supplied, so an automatic 302 reached a host it never saw — see
            // SafeOutboundHttp, which resolves hops manually and re-validates each one. The timeout matches
            // every other outbound client in the codebase; these two were left at the 100-second default,
            // which made a slow remote host a request-slot amplifier on anonymous endpoints.
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(OperatorConfiguredOutboundHandler);
        services.AddMemoryCache();
        services.AddSingleton<SamlMetadataParser>();
        services.AddSingleton<SamlResponseParser>();
        // ---------------------------------------------------------------------------
        // OIDC services
        // ---------------------------------------------------------------------------
        // As SamlMetadata, and this client carries more than the discovery fetch: the token, userinfo and
        // JWKS requests for an upstream connection all go through it, so an on-premises upstream needs the
        // allowlist to cover the whole exchange rather than only the first hop.
        services.AddHttpClient("OidcDiscovery")
            // No automatic redirect following, and a bounded timeout. The SSRF guard only ever inspected the
            // URL the caller supplied, so an automatic 302 reached a host it never saw — see
            // SafeOutboundHttp, which resolves hops manually and re-validates each one. The timeout matches
            // every other outbound client in the codebase; these two were left at the 100-second default,
            // which made a slow remote host a request-slot amplifier on anonymous endpoints.
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(OperatorConfiguredOutboundHandler);
        services.AddSingleton<OidcDiscoveryClient>();

        // The client jwks_uri fetch on the private_key_jwt path (ClientAuthentication). It asked the
        // factory for this name and the name was registered nowhere, so it got a default handler: 100
        // second timeout, and 50 automatic redirects that carried the request past the SSRF guard to a
        // host the guard never saw. That fetch is reachable from an anonymous /connect/token request.
        // jwks_uri is registrant-settable and the fetch is reachable anonymously, so this is the strict
        // handler: no allowlist, and no proxy. Naming an internal host here is never a deployment.
        services.AddHttpClient("AuthagonalJwks")
            .ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(RegistrantSuppliedOutboundHandler);

        // ---------------------------------------------------------------------------
        // Authentication
        // ---------------------------------------------------------------------------
        var cookieLifetimeHours = configuration.GetValue("Authentication:CookieLifetimeHours", 48);

        // Server-side session storage (opt-in seam). If the host registers an ITicketStore, the cookie
        // auth ticket is persisted server-side and the cookie carries only a session key — giving instant
        // per-session revocation and the ability to enumerate a user's active sessions. Registered as a
        // PostConfigure so it runs after AddCookie's own Configure and can resolve the (optional) store
        // from DI. With no store the self-contained cookie below is used, unchanged (the security-stamp
        // revalidation in OnValidatePrincipal still applies in both modes).
        services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .PostConfigure<IServiceProvider>((options, sp) =>
            {
                if (sp.GetService<ITicketStore>() is not { } ticketStore)
                    return;

                options.SessionStore = ticketStore;

                // TableTicketStore lets a failed write pass for the handler's own renewal only. These two marks
                // tell it from a sign-in: every SignInAsync raises SigningIn before it writes, a renewal does not.
                // An events class of the host's own might not call these, so it gets neither mark.
                if (options.EventsType is not null || options.Events.GetType() != typeof(CookieAuthenticationEvents))
                    return;

                var validatePrincipal = options.Events.OnValidatePrincipal;
                options.Events.OnValidatePrincipal = context =>
                {
                    context.HttpContext.Items[TableTicketStore.AuthenticatedItem] = true;
                    return validatePrincipal(context);
                };

                var signingIn = options.Events.OnSigningIn;
                options.Events.OnSigningIn = context =>
                {
                    context.HttpContext.Items[TableTicketStore.SigningInItem] = true;
                    return signingIn(context);
                };
            });

        services.AddAuthentication(options =>
        {
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        })
        .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
        {
            options.LoginPath = "/login";
            options.ExpireTimeSpan = TimeSpan.FromHours(cookieLifetimeHours);
            options.SlidingExpiration = true;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            // Secure by default.
            //
            // SameAsRequest looks equivalent behind a TLS-terminating proxy, but it depends on
            // X-Forwarded-Proto arriving and being trusted: a misconfigured ingress, a health probe on
            // plain HTTP, or a proxy that drops the header yields a NON-Secure session cookie, which
            // then rides any plaintext request to the same host. The failure is silent and the cookie
            // is the whole session. Hosts that genuinely serve over HTTP — local development — set
            // Authentication:AllowInsecureCookie.
            var allowInsecureCookie = configuration.GetValue("Authentication:AllowInsecureCookie", false);
            var cookieDomain = configuration["Authentication:CookieDomain"];

            options.Cookie.SecurePolicy = allowInsecureCookie
                ? CookieSecurePolicy.SameAsRequest
                : CookieSecurePolicy.Always;

            // Authentication:CookieDomain was previously read only to suppress the __Host- prefix and
            // was never applied, so setting it cost the operator origin binding and bought them the
            // domain-scoped cookie they had asked for — strictly worse than leaving it unset.
            if (!string.IsNullOrEmpty(cookieDomain))
            {
                options.Cookie.Domain = cookieDomain;

                // An alias host outside the cookie domain gets a cookie of its own, with no Domain: a browser
                // refuses one whose Domain does not cover the host that set it, and the sign-in would never
                // stick there. Inside the domain the cookie is as it always was.
                if (issuerAliases.Count > 0)
                    options.CookieManager = new CookieDomainScopedCookieManager(new ChunkingCookieManager());
            }

            // __Host- binds the cookie to this exact origin: the browser refuses it unless it is
            // Secure, Path=/ and has no Domain attribute, which means a sibling subdomain — or anything
            // that manages to set cookies for the registrable domain — cannot overwrite the session
            // cookie. Without the prefix that overwrite is a session-fixation primitive the server
            // cannot detect. Skipped when the operator has opted into insecure cookies, since every
            // prefix requires Secure and the browser would otherwise reject the cookie outright.
            if (!allowInsecureCookie)
            {
                if (string.IsNullOrEmpty(cookieDomain))
                {
                    options.Cookie.Name = "__Host-" + options.Cookie.Name;
                    options.Cookie.Path = "/";
                }
                else
                {
                    // A cookie domain rules out __Host-, which forbids Domain outright. __Secure- is
                    // the strongest prefix left: it drops the origin binding but still guarantees the
                    // cookie was set over HTTPS, which is what stops a sibling subdomain reached over
                    // plain HTTP from overwriting the session cookie.
                    options.Cookie.Name = "__Secure-" + options.Cookie.Name;
                }
            }

            // Every sign-in carries the session-start stamp, whoever performs it.
            //
            // CookieSignInHelper wrote it, and the two federated sign-ins did not go through
            // CookieSignInHelper: the OIDC callback called SignInAsync with no AuthenticationProperties at
            // all and the SAML ACS built its own bag holding only ExpiresUtc/IsPersistent. Both therefore
            // read back as "no stamp", the absolute-lifetime branch below is written `is { } started &&`,
            // and the cap was skipped entirely — on precisely the sessions where it matters most, because
            // a session established by an upstream IdP is the one a stolen cookie rides longest.
            //
            // Stamping here rather than at each call site is the point: this event is the single funnel
            // every SignInAsync on this scheme passes through, including a host's own, so the next sign-in
            // path added cannot reintroduce the gap. Sliding renewal does not raise SigningIn, so the
            // value is written once and stays put.
            options.Events.OnSigningIn = context =>
            {
                CookieSignInHelper.MarkSessionStart(context.Properties);
                return Task.CompletedTask;
            };

            // /api/auth/logout requires authentication, so a session that cannot be read ends here and never
            // reaches its handler.
            var redirectToLogin = options.Events.OnRedirectToLogin;
            options.Events.OnRedirectToLogin = async context =>
            {
                var http = context.HttpContext;
                if (http.GetEndpoint()?.Metadata.GetMetadata<SessionReadState.SignOutRoute>() is not null)
                {
                    if (SessionReadState.RefuseSignOut(http) is { } refusal)
                    {
                        await refusal.ExecuteAsync(http);
                        return;
                    }

                    if (SessionReadState.UndecodableKey(http) is not null && InteractiveOriginGuard.Check(http) is null)
                    {
                        // The handler does not run, so the relying parties are told here. A redirect has nowhere to
                        // put the front-channel URIs.
                        var services = http.RequestServices;
                        await SessionTermination.NotifyAndRevokeAsync(
                            http, subjectId: null, sessionId: null,
                            services.GetRequiredService<IClientStore>(), services.GetRequiredService<IGrantStore>(),
                            services.GetRequiredService<Authagonal.Core.Services.IKeyManager>(),
                            services.GetRequiredService<Authagonal.Core.Services.ITenantContext>(),
                            services.GetRequiredService<IHttpClientFactory>(), http.RequestAborted);
                        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    }
                }

                await redirectToLogin(context);
            };

            // The handler removes only a session it could read, so a row it could not decode is removed here.
            options.Events.OnSigningOut = async context =>
            {
                if (SessionReadState.UndecodableKey(context.HttpContext) is { } key
                    && context.Options.SessionStore is { } sessionStore)
                    await sessionStore.RemoveAsync(key, context.HttpContext, context.HttpContext.RequestAborted);
            };

            options.Events.OnValidatePrincipal = async context =>
            {
                var stampClaim = context.Principal?.FindFirst("security_stamp")?.Value;
                var userId = context.Principal?.FindFirst("sub")?.Value
                    ?? context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;

                if (userId is null || stampClaim is null)
                    return;

                // Absolute session expiration — reject sessions older than 7 days regardless of
                // sliding renewal, to prevent indefinite session extension.
                //
                // Measured against a stamp that renewal does not touch. It used to read
                // Properties.IssuedUtc, which sliding renewal rewrites: the cookie handler sets
                // _refreshIssuedUtc = now on every refresh and persists it as the ticket's new
                // IssuedUtc, and the handler below sets ShouldRenew = true after every security-stamp
                // revalidation — so the clock was reset at least every SecurityStampRevalidationMinutes
                // of activity. IssuedUtc could therefore never reach 7 days on a session that was used
                // at all, and this branch was dead code.
                if (CookieSignInHelper.SessionStartedAt(context.Properties) is { } sessionStarted)
                {
                    if (DateTimeOffset.UtcNow - sessionStarted > TimeSpan.FromDays(7))
                    {
                        context.RejectPrincipal();
                        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                        return;
                    }
                }
                else
                {
                    // A cookie issued before the stamp existed has no start to measure from, and "no start"
                    // read as "exempt" — so every session live at upgrade time kept its unbounded lifetime
                    // forever. Adopt it instead: the deadline runs from first sight, which bounds it
                    // without signing the whole user base out on deploy.
                    CookieSignInHelper.MarkSessionStart(context.Properties);
                    context.ShouldRenew = true;
                }

                var authOpts = context.HttpContext.RequestServices.GetRequiredService<IOptions<AuthOptions>>().Value;
                var lastValidated = context.Properties.GetString("stamp_validated");
                if (lastValidated is not null &&
                    DateTimeOffset.TryParse(lastValidated, out var lastTime) &&
                    DateTimeOffset.UtcNow - lastTime < TimeSpan.FromMinutes(authOpts.SecurityStampRevalidationMinutes))
                {
                    return;
                }

                var userStore = context.HttpContext.RequestServices.GetRequiredService<IUserStore>();
                var user = await userStore.GetAsync(userId);

                if (user is null || !user.IsActive || !string.Equals(user.SecurityStamp ?? "", stampClaim ?? "", StringComparison.Ordinal))
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    return;
                }

                context.Properties.SetString("stamp_validated", DateTimeOffset.UtcNow.ToString("O"));
                context.ShouldRenew = true;
            };
        })
        .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            var issuer = configuration["Issuer"]!;

            // Expected audience(s) for resources protected by this scheme. When configured (Audience
            // and/or an Audiences array), tokens MUST carry a matching aud — so a token minted for a
            // different client in the same tenant can't be replayed against this resource. When unset,
            // fall back to "any audience present" (backward-compatible — but resource servers should
            // set Audience to close cross-client audience confusion).
            var expectedAudiences = new List<string>();
            if (configuration["Audience"] is { Length: > 0 } aud) expectedAudiences.Add(aud);
            expectedAudiences.AddRange(configuration.GetSection("Audiences").Get<string[]>() ?? []);

            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidIssuer = issuer,
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidAlgorithms = ["ES256"], // pin the signing alg (defence-in-depth vs alg confusion)
                // RFC 9068 §4: a resource server MUST reject a JWT whose typ is anything other than
                // at+jwt. Every token this issuer mints shares one key and one issuer, so without this
                // an id_token — minted for a browser, handed to the front end, and not a credential for
                // any API — passes issuer, audience, lifetime and algorithm validation on this scheme
                // and authenticates as its subject. The token-exchange path has pinned this since the
                // typ header was introduced; the host's own resource-server scheme had not, and it is
                // the one every consumer of this library gets by calling AddAuthagonal.
                ValidTypes = [Authagonal.Core.Constants.TokenTypes.AccessTokenJwt],
                ClockSkew = TimeSpan.FromSeconds(60),
                ValidateIssuerSigningKey = true
            };

            if (expectedAudiences.Count > 0)
                options.TokenValidationParameters.ValidAudiences = expectedAudiences;
            else
                options.TokenValidationParameters.AudienceValidator = (audiences, _, _) => audiences?.Any() == true;

            // Enforce access-token revocation: a token whose jti is in the revoked store is rejected
            // even though it is still cryptographically valid and unexpired.
            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = async ctx =>
                {
                    var jti = ctx.Principal?.FindFirst("jti")?.Value;
                    if (!string.IsNullOrEmpty(jti))
                    {
                        var revoked = ctx.HttpContext.RequestServices.GetRequiredService<IRevokedTokenStore>();
                        if (await revoked.IsRevokedAsync(jti, ctx.HttpContext.RequestAborted))
                            ctx.Fail("Token has been revoked");
                    }
                }
            };
        })
        .AddScheme<AuthenticationSchemeOptions, ScimBearerAuthenticationHandler>("ScimBearer", null);

        // With IssuerAliases configured, the bearer scheme accepts the issuer of the host the request arrived
        // at — ITenantContext.Issuer, as userinfo, introspection and revocation already do — rather than the
        // one Issuer read above at startup: a token minted at an alias host carries the alias's iss and is
        // accepted there, and a token minted at one host is refused at another, as another issuer's. Every
        // other rule of the issuer check is the library's own, run against that one expected issuer. With no
        // aliases nothing here is registered and the scheme is exactly as above.
        if (issuerAliases.Count > 0)
        {
            services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
                .Configure<IHttpContextAccessor>((options, httpContextAccessor) =>
                {
                    options.TokenValidationParameters.IssuerValidator = (tokenIssuer, securityToken, parameters) =>
                    {
                        var expected = httpContextAccessor.HttpContext?.RequestServices
                            .GetService<Authagonal.Core.Services.ITenantContext>()?.Issuer
                            ?? parameters.ValidIssuer;

                        var forThisHost = parameters.Clone();
                        forThisHost.IssuerValidator = null;
                        forThisHost.ValidIssuer = expected;
                        forThisHost.ValidIssuers = null;
                        return Validators.ValidateIssuer(tokenIssuer, securityToken, forThisHost);
                    };
                });
        }

        // Server-side sessions have to see the cookie being written: a login over a session gives it a new id,
        // which the cookie handler cannot be told, and a renewal can find its session gone, when no cookie is to be
        // sent. Done as a validation, which the options factory runs after every PostConfigure, so that whatever
        // format and cookie manager the scheme ends up with are wrapped, including a host's own set in a
        // PostConfigure registered after this one. It validates nothing.
        services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .Validate<IServiceProvider>((options, sp) =>
            {
                if (sp.GetService<TableTicketStore>() is null)
                    return true;

                if (options.TicketDataFormat is not SessionKeyTicketFormat)
                    options.TicketDataFormat = new SessionKeyTicketFormat(
                        options.TicketDataFormat, sp.GetRequiredService<IHttpContextAccessor>());
                if (options.CookieManager is not SessionCookieManager)
                    options.CookieManager = new SessionCookieManager(options.CookieManager);
                return true;
            });

        // ---------------------------------------------------------------------------
        // Authorization
        // ---------------------------------------------------------------------------
        var adminScope = configuration["AdminApi:Scope"] ?? "authagonal-admin";

        services.AddAuthorization(options =>
        {
            options.AddPolicy("IdentityAdmin", policy =>
            {
                policy.AuthenticationSchemes.Add(JwtBearerDefaults.AuthenticationScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context =>
                {
                    var scopeClaim = context.User.FindFirst("scope")
                        ?? context.User.FindFirst("scp");

                    if (scopeClaim is null)
                        return false;

                    var scopes = scopeClaim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    return scopes.Contains(adminScope, StringComparer.OrdinalIgnoreCase);
                });
            });

            options.AddPolicy("ScimProvisioning", policy =>
            {
                policy.AuthenticationSchemes.Add("ScimBearer");
                policy.RequireAuthenticatedUser();
                // A library token names its client; an external issuer's token names only its organisation.
                policy.RequireAssertion(context =>
                    context.User.HasClaim(c => c.Type == "client_id")
                    || ScimClaims.ScopedOrganizationId(context.User) is not null);
            });
        });

        // ---------------------------------------------------------------------------
        // CORS
        // ---------------------------------------------------------------------------
        services.AddCors();
        services.AddSingleton<ICorsPolicyProvider, DynamicCorsPolicyProvider>();
        // TryAdd: a host that lets tenants serve their own login screens registers its own before this runs.
        services.TryAddSingleton<IInteractiveCorsOriginPolicy, DenyInteractiveCorsOriginPolicy>();

        // ---------------------------------------------------------------------------
        // Cluster — leader election + cross-node event bus (pluggable backend).
        // Defaults to single-node in-process; the cloud swaps in the Azure-storage backend
        // via configureClustering (UseAzureStorage / UseAzureStorageBus).
        // ---------------------------------------------------------------------------
        services.AddAuthagonalClustering(configuration, configureClustering);

        return services;
    }

    /// <summary>
    /// The primary handler for an outbound client whose target came from OPERATOR configuration or an
    /// admin API: upstream SAML metadata, upstream OIDC discovery, provisioning callbacks.
    /// </summary>
    /// <remarks>
    /// The address guard applies, and <c>Auth:AllowedInternalTargets</c> is how an operator names the
    /// internal destinations that are theirs — an on-premises IdP, a provisioning app in the same cluster.
    /// Empty by default, so the default posture is identical to the strict handler; the difference is that
    /// there IS a way to say otherwise, which is what an operator-configured target needs and a
    /// registrant-supplied one must not have.
    /// <para>
    /// <c>UseProxy</c> follows <c>Auth:AllowOutboundProxy</c>, default false, because a proxied connection
    /// never shows <c>ConnectCallback</c> the real target — the callback is handed the PROXY's endpoint, so
    /// the guard would inspect the proxy, find it routable, and permit everything. Leaving the ambient proxy
    /// on would make this guard fail open in exactly the networks most likely to have one. An operator whose
    /// egress requires a proxy can accept that trade explicitly; nobody gets it by accident.
    /// </para>
    /// </remarks>
    private static SocketsHttpHandler OperatorConfiguredOutboundHandler(IServiceProvider sp)
    {
        var auth = sp.GetRequiredService<IOptions<AuthOptions>>().Value;
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = auth.AllowOutboundProxy,
            // Refuses an internal address at the socket, per connection and therefore per redirect hop,
            // whatever the hostname resolved to — except for the destinations the operator named.
            ConnectCallback = Authagonal.Core.Services.SafeOutboundConnect.Callback(
                allowlist: sp.GetRequiredService<Authagonal.Core.Services.OutboundAllowlist>()),
        };
    }

    /// <summary>
    /// The primary handler for an outbound client whose target was chosen by a REGISTRANT or a client: a
    /// <c>jwks_uri</c>, a back-channel logout URI.
    /// </summary>
    /// <remarks>
    /// No allowlist and no proxy, neither configurable. These fetches are reachable from anonymous requests
    /// and the target is picked by whoever registered the client, so an internal address is never the
    /// deployment — it is the probe. The address check is the only thing between those requests and the
    /// internal network, and a switch that turned it off would be the first thing an operator flipped while
    /// debugging something else. A deployment that must egress through a proxy needs an SSRF-filtering
    /// gateway on these paths, not a bypass here.
    /// </remarks>
    private static SocketsHttpHandler RegistrantSuppliedOutboundHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectCallback = Authagonal.Core.Services.SafeOutboundConnect.Callback(),
    };

    /// <summary>
    /// Adds Authagonal middleware to the pipeline: exception handling, security headers,
    /// CORS, rate limiting, authentication, authorization, and static file serving.
    /// Call this before <see cref="MapAuthagonalEndpoints"/>.
    /// </summary>
    /// <summary>
    /// Fallback trusted-proxy ranges used for <c>X-Forwarded-For</c> only, when
    /// <c>ForwardedHeaders:KnownProxies</c> and <c>:KnownNetworks</c> are both unset.
    /// </summary>
    /// <remarks>
    /// Loopback plus the RFC1918 / link-local / ULA ranges a co-located proxy usually occupies. This is a
    /// guess about topology, and it is deliberately confined to the client IP: it beats the framework's
    /// empty-set behaviour (which honours the header from any caller at all) without ever being load
    /// bearing for a security decision. <c>X-Forwarded-Proto</c> is NOT honoured on the strength of it —
    /// see <c>UseAuthagonal</c> — because the scheme gates the OAuth endpoints, and on a flat network
    /// every neighbour is inside these ranges. Operators should declare their actual proxy.
    /// </remarks>
    private static readonly string[] DefaultTrustedProxyNetworks =
    [
        "127.0.0.0/8",     // loopback
        "::1/128",         // loopback (v6)
        "10.0.0.0/8",      // RFC1918
        "172.16.0.0/12",   // RFC1918
        "192.168.0.0/16",  // RFC1918
        "169.254.0.0/16",  // link-local
        "fc00::/7",        // unique local (v6)
        "fe80::/10",       // link-local (v6)
    ];

    public static WebApplication UseAuthagonal(this WebApplication app)
    {
        // The most common integrator trap: no email sender + the confirmed-email login gate
        // (default true) means self-registered users can never sign in. Warn loudly once. Resolve inside
        // a scope and swallow any failure: a tenant-scoped IEmailService (e.g. one whose dependencies are
        // resolved from a per-request tenant context) cannot be constructed at startup outside a request,
        // and this diagnostic must never crash the host.
        try
        {
            using var scope = app.Services.CreateScope();
            if (scope.ServiceProvider.GetService<IEmailService>() is NullEmailService)
                app.Logger.LogWarning(
                    "No email sender is configured: verification and password-reset emails will be DISCARDED, " +
                    "and self-registered users cannot log in while the confirmed-email login gate is on (the default). " +
                    "Set Email:ResendApiKey + Email:SenderEmail, register your own IEmailService before AddAuthagonal, " +
                    "or set Auth:AutoConfirmEmailDomains for your domain.");
        }
        catch
        {
            // IEmailService is tenant-scoped and not resolvable at startup — skip the diagnostic.
        }

        // The same trap one seam over, and until now without the warning. With no
        // SecretProvider:VaultUri the plaintext provider is registered and every secret it is handed
        // — upstream OIDC client secrets, SAML SP private keys, TOTP seeds, recovery codes — is
        // stored verbatim, so it is in the store in cleartext and in every backup taken of it. A
        // read-only storage credential or a leaked SAS is then enough to impersonate this tenant to
        // its upstream IdPs. That is the right default for development and it is documented, but the
        // operator who never read that line is exactly the one who needs telling.
        var secretProviderOptions = app.Services.GetService<SecretProviderOptions>() ?? new SecretProviderOptions();
        if (app.Services.GetService<ISecretProvider>() is PlaintextSecretProvider)
        {
            // Asking for vault references while the resolved provider has no vault behind it is not a
            // stricter posture, it is a dead deployment: every reference the plaintext provider stores
            // is unprefixed, so every resolve would throw at the first login that needed a secret.
            // Say so at startup rather than at 3am.
            if (secretProviderOptions.RequireVaultReferences)
                throw new InvalidOperationException(
                    "SecretProvider:RequireVaultReferences is set but the resolved ISecretProvider is " +
                    "PlaintextSecretProvider, which stores no vault references at all — every secret " +
                    "resolve would fail. Set SecretProvider:VaultUri (or register a vault-backed " +
                    "ISecretProvider before AddAuthagonal), or clear RequireVaultReferences.");

            if (!app.Environment.IsDevelopment())
                app.Logger.LogWarning(
                    "No secret provider is configured: secrets are stored in CLEARTEXT (the reference IS " +
                    "the value). Upstream OIDC client secrets, SAML SP private keys, TOTP seeds and recovery " +
                    "codes are readable by anyone who can read the store or a backup of it. Set " +
                    "SecretProvider:VaultUri for Azure Key Vault, call AddSecretsManager for AWS Secrets " +
                    "Manager, or register your own ISecretProvider before AddAuthagonal.");
        }

        // Outbound guard vs. an egress proxy. The named outbound clients set UseProxy = false, because a
        // proxied connection hands ConnectCallback the PROXY's endpoint and the address guard would inspect
        // that instead of the target — the guard would pass on the proxy every time and permit everything.
        // The consequence is that in a network where egress REQUIRES a proxy, those fetches now fail, and
        // the symptom (SAML federation stopped working; back-channel logout times out) points nowhere near
        // the cause. Say it at startup instead, once, naming the escape hatches.
        var ambientProxy = new[] { "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy", "ALL_PROXY", "all_proxy" }
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v)));
        if (ambientProxy is not null)
        {
            var authOptions = app.Services.GetService<IOptions<AuthOptions>>()?.Value ?? new AuthOptions();
            app.Logger.LogWarning(
                "{ProxyVariable} is set, but Authagonal's outbound clients bypass it: a proxied connection " +
                "hides the real target from the SSRF address guard, which would then permit every internal " +
                "address. Upstream SAML metadata, OIDC discovery and provisioning callbacks {OperatorState}. " +
                "The client jwks_uri fetch and back-channel logout delivery never use a proxy — put an " +
                "SSRF-filtering egress gateway in front of those if your network requires one. Internal " +
                "destinations you deploy on purpose belong in Auth:AllowedInternalTargets, which is the " +
                "per-destination alternative to turning the guard off.",
                ambientProxy,
                authOptions.AllowOutboundProxy
                    ? "DO use it (Auth:AllowOutboundProxy is set), so their address guard is inactive"
                    : "also bypass it; set Auth:AllowOutboundProxy to send them through it instead");
        }

        // Forwarded-header trust. Two different questions ride on these headers, and they do not
        // deserve the same answer.
        //
        // X-Forwarded-For adjusts the CLIENT IP: the key that rate limiting, lockout and the /_internal
        // guard hang off. Taking it from something that turns out not to be a proxy degrades those
        // controls — but taking it from nobody degrades them too, and the framework's behaviour with an
        // empty trust set is worse than either, because an empty set means every caller is a trusted
        // proxy. A best-effort default earns its place on this header.
        //
        // X-Forwarded-Proto changes the SCHEME, and the scheme is what the RFC 6749 §3.1/§3.2 TLS gate
        // below rests on. A security control must not rest on an inference. This package ships on
        // nuget.org and cannot see the network it was deployed onto, so "the peer holds a private
        // address" is a guess about topology rather than knowledge of one: on a flat corporate LAN, a
        // shared VPC, or a shared container bridge, every neighbouring workload sits inside those ranges
        // and could assert https over a request that arrived in cleartext.
        //
        // Hence the split below. The fallback ranges may adjust the client IP, but only a trust set the
        // operator has DECLARED may change the scheme. A deployment whose proxy has no fixed address
        // declares ForwardedHeaders:KnownNetworks: ["0.0.0.0/0", "::/0"], which asserts the thing that
        // is actually true of it — nothing but the proxy can reach this process — rather than leaving
        // the library to infer that from an address range it cannot verify. That declaration is one
        // line, it is auditable in review, and it reads the same whatever the deployment stands on.
        var declaredProxies = new List<System.Net.IPAddress>();
        var declaredNetworks = new List<(System.Net.IPAddress Prefix, int Length)>();

        foreach (var proxy in app.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
        {
            if (System.Net.IPAddress.TryParse(proxy, out var ip))
                declaredProxies.Add(ip);
        }
        foreach (var network in app.Configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [])
        {
            var parts = network.Split('/');
            if (parts.Length == 2 && System.Net.IPAddress.TryParse(parts[0], out var prefix) &&
                int.TryParse(parts[1], out var prefixLength))
                declaredNetworks.Add((prefix, prefixLength));
        }

        var proxyTrustDeclared = declaredProxies.Count > 0 || declaredNetworks.Count > 0;

        var fhOptions = new ForwardedHeadersOptions
        {
            // The scheme is only ever taken from a proxy the operator named. With nothing declared this
            // reduces to XForwardedFor, and Request.Scheme is then whatever the connection actually was.
            ForwardedHeaders = proxyTrustDeclared
                ? Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
                  | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
                : Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor,
            // Honour only the single hop the nearest proxy appends; ignore anything further left in the
            // chain, which the client controls.
            ForwardLimit = app.Configuration.GetValue("ForwardedHeaders:ForwardLimit", 1),
        };

        // Start from an empty trust set — the framework default of loopback-only would ignore forwarded
        // headers entirely behind a non-loopback ingress — and then populate it. Never leave it empty.
        fhOptions.KnownProxies.Clear();
#if NET10_0_OR_GREATER
        fhOptions.KnownIPNetworks.Clear();
#else
        fhOptions.KnownNetworks.Clear();
#endif

        void TrustNetwork(System.Net.IPAddress prefix, int length)
        {
#if NET10_0_OR_GREATER
            fhOptions.KnownIPNetworks.Add(new System.Net.IPNetwork(prefix, length));
#else
            fhOptions.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(prefix, length));
#endif
        }

        if (proxyTrustDeclared)
        {
            foreach (var ip in declaredProxies)
                fhOptions.KnownProxies.Add(ip);
            foreach (var (prefix, length) in declaredNetworks)
                TrustNetwork(prefix, length);
        }
        else
        {
            foreach (var cidr in DefaultTrustedProxyNetworks)
            {
                var parts = cidr.Split('/');
                TrustNetwork(System.Net.IPAddress.Parse(parts[0]), int.Parse(parts[1]));
            }

            app.Services.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Authagonal.ForwardedHeaders")
                .LogWarning(
                    "ForwardedHeaders:KnownProxies/KnownNetworks is not configured. X-Forwarded-For will be " +
                    "honoured from the loopback and private ranges ({Networks}) so a public caller cannot forge " +
                    "the client IP — but X-Forwarded-Proto will be honoured from NOBODY, because the scheme " +
                    "decides whether /connect/* answers at all (RFC 6749 §3.1/§3.2), whether cookies are marked " +
                    "Secure, and whether the absolute URLs this server generates are https. AND EVERY " +
                    "PER-SOURCE QUOTA IS SHARED: with no declared proxy this server cannot tell whether the " +
                    "forwarded client IP was written by a proxy or by the caller, so it keys login, " +
                    "registration, forgot-password, dynamic client registration and the SAML ACS on the peer " +
                    "it actually observes — which behind a reverse proxy is that proxy, for everyone. One " +
                    "caller can then spend the whole budget for every user (the login default is 30 attempts " +
                    "per 5 minutes). Declaring the proxy makes those quotas per-client, and is the only thing " +
                    "that can. Declare the proxy that terminates TLS in ForwardedHeaders:KnownNetworks (its " +
                    "CIDR) or ForwardedHeaders:KnownProxies (its address) — or [\"0.0.0.0/0\", \"::/0\"] if " +
                    "nothing but that proxy can reach this process, which states the assumption instead of " +
                    "inferring it.",
                    string.Join(", ", DefaultTrustedProxyNetworks));
        }

        // Record the untampered peer address BEFORE forwarded headers can overwrite it, so an
        // authorization decision can be made on the real peer rather than a client-supplied header.
        // The declaration travels with the request too: a per-source quota keyed on the rewritten
        // RemoteIpAddress is only meaningful when a named proxy put the value there.
        app.UseRawPeerAddressCapture(proxyTrustDeclared);
        app.UseForwardedHeaders(fhOptions);

        // RFC 6749 §3.1 and §3.2: the authorization server MUST require TLS at the authorization and
        // the token endpoint, and §10.3 / RFC 6750 §5.3 say the same of everything a token then rides
        // in. Nothing in this pipeline enforced it. HSTS is emitted below but only on a request that
        // already arrived over TLS — which is what RFC 6797 §7.2 requires, a browser ignores the header
        // over plaintext — so it protects the NEXT request and does nothing for the one carrying the
        // authorization code, the client secret in a Basic header, or the tokens coming back.
        //
        // It stops being theoretical for a self-hoster who exposes a compose-style deployment directly,
        // or whose proxy also answers on :80: the whole code exchange completes in cleartext and the
        // server neither refuses nor says anything.
        //
        // Two placement facts this depends on. It runs AFTER the forwarded-headers registration above,
        // so Request.IsHttps is true in exactly two cases and no others: the connection to this process
        // was itself TLS, or a proxy the operator declared said the client's was. Those are the only two
        // ways a server can know, and the block above is what makes the second one a statement rather
        // than a guess. And it gates /connect/* specifically — authorize, token, par, revocation,
        // introspect, userinfo, deviceauthorization, endsession, register — which is the protocol
        // surface the RFCs name. /health and the internal endpoints stay open, because they are reached
        // over plain http by a load balancer or a sibling process before anything is in front of them,
        // and gating those trades a theoretical exposure for a real outage.
        //
        // Auth:AllowInsecureHttp turns it off for the deployments that genuinely speak http: the
        // docker-compose quickstart on http://localhost:8080, the custom-server demo, and the test
        // harness's TestServer. All three set it explicitly. It is never a default and never inferred
        // from the environment name — running plaintext is something an operator has to say out loud.
        var allowInsecureHttp = app.Services.GetService<IOptions<AuthOptions>>()?.Value.AllowInsecureHttp ?? false;
        if (allowInsecureHttp)
        {
            app.Logger.LogWarning(
                "Auth:AllowInsecureHttp is set: the OAuth endpoints will answer plaintext http requests. " +
                "Authorization codes, client secrets and access/refresh tokens are readable by anyone on " +
                "the network path. This is a development setting — never set it in production.");
        }
        else
        {
            var issuer = app.Configuration["Issuer"];
            if (Uri.TryCreate(issuer, UriKind.Absolute, out var issuerUri)
                && string.Equals(issuerUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                app.Logger.LogWarning(
                    "Issuer '{Issuer}' uses the http scheme and Auth:AllowInsecureHttp is not set, so every " +
                    "plaintext request to /connect/* will be refused. Serve the issuer over https — terminating " +
                    "TLS at a proxy declared in ForwardedHeaders:KnownNetworks/KnownProxies satisfies this — or " +
                    "set Auth:AllowInsecureHttp if this deployment is deliberately plaintext.",
                    issuer);
            }
            else if (!proxyTrustDeclared)
            {
                // The shape that bites hardest on upgrade: TLS terminates at a proxy, the proxy sends
                // X-Forwarded-Proto: https, and nothing has declared that proxy — so the scheme stays
                // http and every /connect/* request is refused with a message about TLS on a deployment
                // the operator believes is already on TLS. Name the cause at startup rather than leaving
                // it to be inferred from a 400.
                app.Logger.LogWarning(
                    "No forwarded-proxy trust is declared, so X-Forwarded-Proto is ignored and /connect/* will " +
                    "answer 400 for any request that did not reach this process over TLS directly. If TLS " +
                    "terminates at a proxy in front of this server, declare it in " +
                    "ForwardedHeaders:KnownNetworks / ForwardedHeaders:KnownProxies.");
            }
            else if (app.Environment.IsDevelopment())
            {
                // The http-Issuer warning above catches a deployment configured for plaintext. It does NOT
                // catch the shape that actually bites a developer: an https Issuer (the shipped default is
                // https://localhost:5001) while the process is listening on a plain http port, because
                // `dotnet run` picks whichever launch profile comes first. Everything then looks correct and
                // /connect/* answers 400 with nothing in the log to connect it to. Say it here — Development
                // only, so it costs a production host nothing.
                app.Logger.LogInformation(
                    "TLS is required at /connect/* (RFC 6749 §3.1/§3.2). If you are serving this host over " +
                    "plain http locally, those endpoints will answer 400 — run the https launch profile, or " +
                    "set Auth:AllowInsecureHttp for local development.");
            }
        }

        app.UseExceptionHandlingMiddleware();

        // The TLS gate itself — see the RFC 6749 §3.1/§3.2 note above for why it exists and why it
        // sits exactly here: forwarded headers have just run, so Request.IsHttps reflects the scheme
        // the CLIENT used rather than the hop between the proxy and Kestrel.
        if (!allowInsecureHttp)
        {
            app.Use(async (context, next) =>
            {
                if (!context.Request.IsHttps
                    && context.Request.Path.StartsWithSegments("/connect", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    context.Response.ContentType = "application/json";

                    // A request that arrived in cleartext but carries X-Forwarded-Proto: https is the
                    // deployment saying "there IS a proxy in front of me and it did terminate TLS" while
                    // this server has no declaration that would let it believe that. Say so, because the
                    // remedy is a config line and the generic message sends the operator hunting for TLS
                    // they have already configured.
                    var claimedHttps = context.Request.Headers["X-Forwarded-Proto"]
                        .Any(v => string.Equals(v, "https", StringComparison.OrdinalIgnoreCase));

                    await context.Response.WriteAsync(claimedHttps
                        ? "{\"error\":\"invalid_request\",\"error_description\":\"TLS is required at the OAuth " +
                          "endpoints (RFC 6749 sections 3.1 and 3.2). This request carried X-Forwarded-Proto: " +
                          "https, but no proxy is declared as trusted to set it, so the claim was ignored. " +
                          "Declare the terminating proxy in ForwardedHeaders:KnownNetworks or " +
                          "ForwardedHeaders:KnownProxies, or set Auth:AllowInsecureHttp for a development " +
                          "deployment.\"}"
                        : "{\"error\":\"invalid_request\",\"error_description\":\"TLS is required at the OAuth " +
                          "endpoints (RFC 6749 sections 3.1 and 3.2). Use https, or set Auth:AllowInsecureHttp " +
                          "for a development deployment.\"}");
                    return;
                }

                await next();
            });
        }

        // Request localization
        var supportedCultures = SupportedLocales.All;
        app.UseRequestLocalization(options =>
        {
            options.SetDefaultCulture("en");
            options.AddSupportedCultures(supportedCultures);
            options.AddSupportedUICultures(supportedCultures);
            options.ApplyCurrentCultureToResponseHeaders = true;
        });

        // Security headers. When Cloudflare Turnstile is configured, the CSP must allow its
        // script and challenge iframe (challenges.cloudflare.com); otherwise the widget is
        // blocked and Turnstile-gated forms (login/register/forgot/reset) can never produce a
        // token, leaving their submit buttons permanently disabled. Tight default otherwise.
        var turnstileConfigured = !string.IsNullOrWhiteSpace(
            app.Services.GetService<IOptions<TurnstileOptions>>()?.Value.SiteKey);
        // base-uri and form-action are both present because neither falls back to default-src.
        //
        // Without base-uri, an injected <base> tag re-points every relative URL on the page — which on
        // the login app means the form posts, the script src and the API calls — while the CSP still
        // reads as locked down. Without form-action, an injected form posts credentials to any origin
        // the attacker chooses; script-src does not constrain a form target. These are the two
        // directives that matter most on a page whose whole job is to collect a password.
        const string cspTail = "; img-src 'self' data: https:; font-src 'self' data:; " +
            "style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; object-src 'none'; " +
            "base-uri 'self'; form-action 'self'";

        var csp = turnstileConfigured
            ? "default-src 'self'; script-src 'self' https://challenges.cloudflare.com; " +
              "frame-src https://challenges.cloudflare.com" + cspTail
            : "default-src 'self'" + cspTail;

        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            context.Response.Headers["Content-Security-Policy"] = csp;
            if (context.Request.IsHttps)
            {
                context.Response.Headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
            }
            await next();
        });

        app.UseCors();

        // An authoritative organisation pin (ITenantContext.OrganizationIdIsAuthoritative) governs
        // /connect/authorize and POST /connect/par. After anything the host registered before this call
        // (a multi-tenant host's own resolution middleware sets the pin), and before the endpoints.
        app.UseOrganizationPin();

        app.UseAuthentication();
        app.UseAuthorization();

        app.UseDefaultFiles();
        app.UseStaticFiles();

        return app;
    }

    /// <summary>
    /// Maps all Authagonal endpoints: OAuth/OIDC, SAML, authentication, and admin APIs.
    /// Call after <see cref="UseAuthagonal"/>.
    /// </summary>
    public static WebApplication MapAuthagonalEndpoints(this WebApplication app)
    {
        // Anonymous, but no longer a free storage query per request.
        //
        // Each call ran a live store probe, so an unauthenticated caller could drive database load with
        // a trivially cheap request. The bound is server-side, in TableStorageHealthCheck: it reuses its
        // answer for CacheOptions.HealthCheckCacheSeconds. The header below only tells intermediaries
        // they may do the same — a client that ignores it still reaches the endpoint, which is why the
        // header alone was never the fix.
        app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
        {
            ResultStatusCodes =
            {
                [Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy] = StatusCodes.Status200OK,
                [Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded] = StatusCodes.Status200OK,
                [Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable,
            },
        })
        .AllowAnonymous()
        .AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "public, max-age=5";
            return await next(context);
        });

        app.MapDiscoveryEndpoints();
        app.MapJwksEndpoint();
        app.MapAuthorizeEndpoint();
        app.MapConsentEndpoints();
        app.MapAgentConsentEndpoints();
        app.MapApprovalEndpoints();
        app.MapTokenEndpoint();
        app.MapRevocationEndpoint();
        app.MapIntrospectionEndpoint();
        app.MapBackChannelLogoutEndpoints();
        app.MapDeviceAuthorizationEndpoints();
        app.MapEndSessionEndpoint();
        app.MapUserinfoEndpoint();
        app.MapClientRegistrationEndpoint();
        app.MapProtocolPushedAuthorizationEndpoint();

        if (app.Configuration.GetValue("AdminApi:Enabled", true))
        {
            app.MapUserAdminEndpoints();
            app.MapRoleAdminEndpoints();
            app.MapScopeAdminEndpoints();
            app.MapClientAdminEndpoints();
            app.MapBrandingSetAdminEndpoints();
            app.MapProvisioningAdminEndpoints();
            app.MapSsoAdminEndpoints();
            app.MapTokenAdminEndpoints();
            app.MapMfaAdminEndpoints();
            app.MapScimTokenAdminEndpoints();
            app.MapAgentAdminEndpoints();
            app.MapOrganizationAdminEndpoints();
            app.MapUserInviteAdminEndpoints();
        }

        app.MapScimUserEndpoints();
        app.MapScimGroupEndpoints();
        app.MapScimDiscoveryEndpoints();

        app.MapAuthEndpoints();
        app.MapMfaEndpoints();
        app.MapMfaSetupEndpoints();
        app.MapSamlEndpoints();
        app.MapOidcEndpoints();

        return app;
    }
}

/// <summary>
/// Wires IKeyManager into JWT bearer token validation at runtime.
/// Resolves IKeyManager per-request via IHttpContextAccessor to support scoped (multi-tenant) lifetimes.
/// </summary>
public sealed class JwtBearerKeyResolverPostConfigure(IServiceProvider rootProvider) : IPostConfigureOptions<JwtBearerOptions>
{
    public void PostConfigure(string? name, JwtBearerOptions options)
    {
        if (name != JwtBearerDefaults.AuthenticationScheme)
            return;

        options.TokenValidationParameters.IssuerSigningKeyResolver = (_, securityToken, _, _) =>
        {
            var httpContextAccessor = rootProvider.GetRequiredService<IHttpContextAccessor>();
            var sp = httpContextAccessor.HttpContext?.RequestServices ?? rootProvider;
            var keyManager = sp.GetRequiredService<Authagonal.Core.Services.IKeyManager>();
            return keyManager.GetSecurityKeys()
                .Select(Authagonal.Protocol.Services.ProtocolSigningKeyOps.JwkToSecurityKey)
                .ToList();
        };
    }
}
