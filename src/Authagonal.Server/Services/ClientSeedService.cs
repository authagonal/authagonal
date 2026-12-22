using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Core.Services;

namespace Authagonal.Server.Services;

public sealed class ClientSeedService(
    IClientStore clientStore,
    PasswordHasher passwordHasher,
    IConfiguration configuration,
    ILogger<ClientSeedService> logger,
    IServiceScopeFactory? scopeFactory = null) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        var clients = configuration.GetSection("Clients").Get<List<ClientSeedConfig>>() ?? [];

        // Also support a single "SeedClient" section for simple demos
        var singleClient = configuration.GetSection("SeedClient").Get<ClientSeedConfig>();
        if (singleClient is not null && !string.IsNullOrWhiteSpace(singleClient.EffectiveId))
        {
            clients.Add(singleClient);
        }

        if (clients.Count == 0)
        {
            logger.LogDebug("No client seed configuration found");
            return;
        }

        // A null clears as "" does, and binding leaves the property unset for a null as it does for a key
        // that was never written, so it is read off the entries themselves.
        var nullBrandingSet = configuration.GetSection("Clients").GetChildren()
            .Append(configuration.GetSection("SeedClient"))
            .Where(entry => entry.GetChildren().Any(c =>
                c.Key.Equals("BrandingSet", StringComparison.OrdinalIgnoreCase) && c.Value is null && !c.GetChildren().Any()))
            .Select(entry => entry["ClientId"] ?? entry["Id"])
            .ToHashSet(StringComparer.Ordinal);

        foreach (var seed in clients)
        {
            var clientId = seed.EffectiveId;
            if (string.IsNullOrWhiteSpace(clientId))
            {
                logger.LogWarning("Skipping client seed entry with missing Id");
                continue;
            }

            // Read-merge-write, matching ScopeSeedService ("a field omitted from the seed preserves
            // the stored value") and RoleSeedService ("deliberately additive… an operator granting a
            // role through the admin API must not have it taken away by the next restart").
            //
            // This seeder alone built a fresh OAuthClient and Replace-d the row, so every property the
            // seed does not state reverted to the MODEL DEFAULT on each pod start — silently undoing
            // admin hardening applied through PUT /api/v1/clients/{id}. Enabled is the sharpest: the
            // seeder never sets it and the model defaults it to true, so restarting re-enabled a client
            // an operator had deliberately disabled. RequireConsent, RequirePushedAuthorizationRequests,
            // Audiences, JwksJson/JwksUri (which kills private_key_jwt for an agent client) and any
            // secret rotated through the admin API went the same way.
            var existing = await clientStore.GetAsync(clientId, ct);

            // A seed silent about scopes preserves the stored list rather than clearing it, like every
            // other field below. The reserved-scope checks run on the list that will actually be
            // written, so a preserved list is checked on every boot too.
            var seededScopes = seed.Scopes ?? seed.AllowedScopes ?? existing?.AllowedScopes ?? [];

            // One policy, shared with Authagonal.Protocol's ProtocolSeedService — see ClientSeedPolicy for
            // why the classes stay two and the rule becomes one. Both the scope rules and the audience rules
            // live there now; this seeder had none of the audience half, and configuration was therefore the
            // one write path that could still put an unbounded or non-absolute value into a signed `aud`.
            //
            // The administrative scope is NOT among those rules: this is the documented way to bootstrap the
            // first admin token, and refusing it here left a fresh deployment unable to reach /api/v1/* at
            // all. See ClientSeedPolicy.Reject.
            var seededAudiences = seed.Audiences ?? existing?.Audiences;
            if (ClientSeedPolicy.Reject(seededScopes, seededAudiences) is { } refusal)
            {
                logger.LogError("Refusing to seed client {Id}: {Reason}.", clientId, refusal);
                continue;
            }

            // Build secret hashes: use explicit hashes if provided, otherwise hash plaintext secret
            var secretHashes = seed.SecretHashes ?? [];
            if (secretHashes.Count == 0 && !string.IsNullOrWhiteSpace(seed.ClientSecret))
            {
                secretHashes = [passwordHasher.HashPassword(seed.ClientSecret)];
            }

            var client = existing is null
                ? new OAuthClient { ClientId = clientId }
                : existing;

            client.ClientId = clientId;
            client.ClientName = seed.Name ?? seed.ClientName ?? existing?.ClientName ?? clientId;
            // Only overwritten when the seed actually supplies one, so a rotation through the admin
            // API survives the next restart.
            if (secretHashes.Count > 0) client.ClientSecretHashes = secretHashes;
            client.AllowedGrantTypes = seed.GrantTypes ?? seed.AllowedGrantTypes ?? existing?.AllowedGrantTypes ?? [];
            client.RedirectUris = seed.RedirectUris ?? existing?.RedirectUris ?? [];
            client.PostLogoutRedirectUris = seed.PostLogoutRedirectUris ?? existing?.PostLogoutRedirectUris ?? [];
            client.AllowedScopes = seededScopes;
            client.AllowedCorsOrigins = seed.CorsOrigins ?? seed.AllowedCorsOrigins ?? existing?.AllowedCorsOrigins ?? [];

            // Audiences: this seeder had NO field for them, so the one thing the authorize path's own
            // justification claims about seed configuration — that "every surface that creates a client
            // (dynamic registration, the admin API, seed configuration) does accept audiences" — was not
            // true of the Server host at all. An operator could not declare a client's audiences in
            // configuration, only through the admin API, which meant a config-seeded client kept the legacy
            // permissive "may name any absolute URI" reading with no way to tighten it.
            //
            // Validated on the list that will actually be written, and only overwritten when the seed states
            // one, matching every other field here. Declaring by naming, as the admin API does.
            // Validated already, by ClientSeedPolicy above. Only overwritten when the seed states one, like
            // every other field here — so an admin PUT survives the next restart.
            if (ClientSeedPolicy.Declares(seed.Audiences))
            {
                client.Audiences = seed.Audiences!;
                client.AudiencesDeclared = true;
            }
            client.RequirePkce = seed.RequirePkce ?? existing?.RequirePkce ?? true;
            client.AllowOfflineAccess = seed.AllowOfflineAccess ?? existing?.AllowOfflineAccess ?? false;
            client.RequireClientSecret = seed.RequireSecret ?? seed.RequireClientSecret ?? existing?.RequireClientSecret ?? true;
            client.AlwaysIncludeUserClaimsInIdToken = seed.AlwaysIncludeUserClaimsInIdToken ?? existing?.AlwaysIncludeUserClaimsInIdToken ?? false;
            client.AccessTokenLifetimeSeconds = seed.AccessTokenLifetimeSeconds ?? existing?.AccessTokenLifetimeSeconds ?? 1800;
            client.IdentityTokenLifetimeSeconds = seed.IdentityTokenLifetimeSeconds ?? existing?.IdentityTokenLifetimeSeconds ?? 300;
            client.AuthorizationCodeLifetimeSeconds = seed.AuthorizationCodeLifetimeSeconds ?? existing?.AuthorizationCodeLifetimeSeconds ?? 300;
            client.AbsoluteRefreshTokenLifetimeSeconds = seed.AbsoluteRefreshTokenLifetimeSeconds ?? existing?.AbsoluteRefreshTokenLifetimeSeconds ?? 2592000;
            client.SlidingRefreshTokenLifetimeSeconds = seed.SlidingRefreshTokenLifetimeSeconds ?? existing?.SlidingRefreshTokenLifetimeSeconds ?? 1296000;
            client.RefreshTokenUsage = seed.RefreshTokenUsage ?? existing?.RefreshTokenUsage ?? RefreshTokenUsage.OneTime;
            client.MfaPolicy = seed.MfaPolicy ?? existing?.MfaPolicy ?? MfaPolicy.Disabled;
            // Seeded config is how a per-customer deployment names the organization its client serves,
            // and a single entry also SELECTS it, so a relying party there never sends the parameter.
            client.RestrictedToOrganizationIds =
                seed.RestrictedToOrganizationIds ?? existing?.RestrictedToOrganizationIds ?? [];
            client.BackChannelLogoutUri = seed.BackChannelLogoutUri ?? existing?.BackChannelLogoutUri;
            // Omitted preserves the stored name; null or "" clears it.
            var brandingSet = seed.BrandingSet ?? (nullBrandingSet.Contains(clientId) ? "" : null);
            if (brandingSet is not null)
                client.BrandingSet = brandingSet.Length == 0 ? null : brandingSet;
            if (!string.IsNullOrEmpty(brandingSet))
                await WarnIfNoSuchSetAsync(clientId, brandingSet, ct);
            // Continue-to-app affordances: without these bound, config-seeded tenants have an
            // empty /apps and every post-auth continuation collapses to '/' on the auth host.
            client.InitiateLoginUri = seed.InitiateLoginUri ?? existing?.InitiateLoginUri;
            client.ClientUri = seed.ClientUri ?? existing?.ClientUri;
            client.IsDefaultApplication = seed.IsDefaultApplication ?? existing?.IsDefaultApplication ?? false;

            await clientStore.UpsertAsync(client, ct);
            logger.LogInformation("Seeded client {Id} ({Name})", client.ClientId, client.ClientName);
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// A name no set has is stored all the same, since the set may be made later. It is only said, so a
    /// store that cannot answer must not stop the client being seeded.
    /// </summary>
    private async Task WarnIfNoSuchSetAsync(string clientId, string name, CancellationToken ct)
    {
        if (scopeFactory is null) return;

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IBrandingSetStore>() is not { } sets) return;
            if (await sets.GetAsync(name, ct) is null)
                logger.LogWarning("Client {Id} names branding set '{Set}', which does not exist", clientId, name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not check branding set '{Set}', named by client {Id}", name, clientId);
        }
    }

    public sealed class ClientSeedConfig
    {
        // Client identity — supports both "Id" (compact) and "ClientId" (demo-friendly)
        public string? Id { get; set; }
        public string? ClientId { get; set; }
        internal string? EffectiveId => ClientId ?? Id;

        public string? Name { get; set; }
        public string? ClientName { get; set; }

        // Secrets — either pre-hashed or plaintext (auto-hashed on startup)
        /// <summary>
        /// Resource identifiers this client may name as a <c>resource</c>, and what its tokens' <c>aud</c>
        /// may be narrowed to. Absent preserves the stored list; naming any marks the client as having
        /// DECLARED its audiences, which is what makes <c>ResourceAudiencePolicy</c> stop reading it as a
        /// legacy client that may name anything absolute.
        /// </summary>
        public List<string>? Audiences { get; set; }

        public List<string>? SecretHashes { get; set; }
        public string? ClientSecret { get; set; }

        // Grant types — "GrantTypes" (compact) or "AllowedGrantTypes" (demo-friendly)
        public List<string>? GrantTypes { get; set; }
        public List<string>? AllowedGrantTypes { get; set; }

        public List<string>? RedirectUris { get; set; }
        public List<string>? PostLogoutRedirectUris { get; set; }

        // Scopes — "Scopes" (compact) or "AllowedScopes" (demo-friendly)
        public List<string>? Scopes { get; set; }
        public List<string>? AllowedScopes { get; set; }

        // CORS — "CorsOrigins" (compact) or "AllowedCorsOrigins" (demo-friendly)
        public List<string>? CorsOrigins { get; set; }
        public List<string>? AllowedCorsOrigins { get; set; }

        public bool? RequirePkce { get; set; }
        public bool? AllowOfflineAccess { get; set; }
        public bool? RequireSecret { get; set; }
        public bool? RequireClientSecret { get; set; }
        public bool? AlwaysIncludeUserClaimsInIdToken { get; set; }
        public int? AccessTokenLifetimeSeconds { get; set; }
        public int? IdentityTokenLifetimeSeconds { get; set; }
        public int? AuthorizationCodeLifetimeSeconds { get; set; }
        public int? AbsoluteRefreshTokenLifetimeSeconds { get; set; }
        public int? SlidingRefreshTokenLifetimeSeconds { get; set; }
        public RefreshTokenUsage? RefreshTokenUsage { get; set; }
        public MfaPolicy? MfaPolicy { get; set; }

        /// <summary>Organization ids this client may be used with. Empty or absent = unrestricted; a
        /// single entry also selects that organization for a request that names none.</summary>
        public List<string>? RestrictedToOrganizationIds { get; set; }

        // Continue-to-app affordances (the /apps allow-list + the login SPA's continue button).
        public string? InitiateLoginUri { get; set; }
        public string? ClientUri { get; set; }
        public bool? IsDefaultApplication { get; set; }
        /// <summary>Where OIDC back-channel logout tokens for this client are POSTed
        /// (e.g. a BFF's <c>/bff/backchannel-logout</c>).</summary>
        public string? BackChannelLogoutUri { get; set; }

        /// <summary>The branding set this client's login pages wear. Omitted preserves the stored name;
        /// null or "" clears it.</summary>
        public string? BrandingSet { get; set; }
    }
}
