using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Protocol.Services;
using Authagonal.Server;
using Authagonal.Server.Endpoints;
using Authagonal.Server.Endpoints.Scim;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Cluster;
using Authagonal.Server.Services.Oidc;
using Authagonal.Server.Services.Saml;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// Test server that CALLS the real registration — <c>AddAuthagonalCore</c>, <c>UseAuthagonal</c>,
/// <c>MapAuthagonalEndpoints</c> — with in-memory stores and test doubles pre-registered ahead of it.
/// </summary>
/// <remarks>
/// It used to MIRROR <c>AddAuthagonal</c>: some three hundred lines restating the options, the
/// authentication schemes, the authorization policies, the rate limiter, the named outbound clients and the
/// CORS wiring. That made every hardening added to the real registration invisible here until someone
/// thought to repeat it — so a fix could land in production, the suite could stay green, and these tests
/// were exercising the unfixed configuration. It is how a <c>typ</c>-validation test came to pass against
/// unfixed code, how the tenant-scoping rate-limit decorator came to be exercised by nothing, and how five
/// further divergences reached a pushed branch.
/// <para>
/// The measure of the difference: changing <c>ValidAlgorithms</c> in <c>AddAuthagonalCore</c> now fails 168
/// tests. Against the mirrored factory it failed one — the comparison test that existed to notice, because
/// the factory declared its own <c>ES256</c> and the test host kept validating exactly as before.
/// </para>
/// <para>
/// <b>The contract, if you are adding to this file.</b> Registrations that replace a production default go
/// ABOVE the <c>AddAuthagonalCore</c> call: it reaches its extensibility points through <c>TryAdd</c> and
/// <c>if (!services.Any(T))</c>, so whatever lands first wins and the production default never appears.
/// Anything placed below the call silently loses to that default instead. Only a deliberate deviation —
/// something a test host cannot have — belongs below, and each one there says why.
/// </para>
/// </remarks>
public sealed class AuthagonalTestFactory : IAsyncDisposable
{
    public const string TestIssuer = "https://test.authagonal.local";
    public const string TestClientId = "test-client";
    public const string TestClientSecret = "test-secret-123";
    public const string AdminClientId = "admin-client";
    public const string AdminClientSecret = "admin-secret-456";
    public const string AdminScope = "authagonal-admin";

    public InMemoryUserStore UserStore { get; } = new();

    /// <summary>Set before the host starts to run the endpoints against a real user store.</summary>
    public IUserStore? UserStoreOverride { get; set; }

    public InMemoryClientStore ClientStore { get; } = new();
    public InMemoryGrantStore GrantStore { get; } = new();

    /// <summary>
    /// Wraps the grant store before registration, for tests that need one operation to lose a race.
    /// </summary>
    /// <remarks>
    /// Set before the first <c>CreateClient()</c>. Reads and writes still land in <see cref="GrantStore"/>, so
    /// a test can assert on it directly while the host sees the decorated instance.
    /// </remarks>
    public Func<IGrantStore, IGrantStore>? GrantStoreDecorator { get; set; }
    /// <summary>
    /// Wraps the MFA store before registration, for tests that need one operation to fail. Set before the
    /// first <c>CreateClient()</c>; reads and writes still land in <see cref="MfaStore"/>.
    /// </summary>
    public Func<IMfaStore, IMfaStore>? MfaStoreDecorator { get; set; }

    public InMemorySigningKeyStore SigningKeyStore { get; } = new();
    public InMemorySsoDomainStore SsoDomainStore { get; } = new();
    public InMemorySamlProviderStore SamlProviderStore { get; } = new();
    internal InMemoryProvisioningAppStore ProvisioningAppStore { get; } = new();
    public InMemoryOidcProviderStore OidcProviderStore { get; } = new();
    public InMemoryUserProvisionStore UserProvisionStore { get; } = new();
    public InMemoryOwedCompensationStore OwedCompensationStore { get; } = new();
    public InMemoryMfaStore MfaStore { get; } = new();
    public InMemoryScimTokenStore ScimTokenStore { get; } = new();
    public InMemoryScimGroupStore ScimGroupStore { get; } = new();
    public WritableScimGroupRoleMappingStore ScimGroupRoleMappingStore { get; } = new();
    public InMemoryRoleStore RoleStore { get; } = new();
    public InMemoryScopeStore ScopeStore { get; } = new();
    public InMemoryBrandingSetStore BrandingSetStore { get; } = new();
    public InMemoryRevokedTokenStore RevokedTokenStore { get; } = new();
    public InMemoryAgentProfileStore AgentProfileStore { get; } = new();
    public WritableOrganizationStore OrganizationStore { get; } = new();

    /// <summary>
    /// The host's tenant context. Mutable so a test can set <see cref="TestTenantContext.OrganizationId"/>
    /// — the per-request organisation pin a multi-tenant host resolves from the hostname — before the
    /// first <c>CreateClient()</c>.
    /// </summary>
    public TestTenantContext TenantContext { get; } = new(TestIssuer);
    public WritableOrganizationMembershipStore OrganizationMembershipStore { get; } = new();
    public TestEmailService EmailService { get; } = new();
    public TestAuthHook AuthHook { get; } = new();
    public RecordingAuditLogger AuditLog { get; } = new();

    /// <summary>The DNS the organisation domain verification reads: no network, whatever a test publishes.</summary>
    public FakeTxtResolver TxtResolver { get; } = new();

    /// <summary>Every log record the host wrote — for asserting that a secret is absent from it.</summary>
    public RecordingLoggerProvider LogSink { get; } = new();
    public TestTokenExchangeSubjectTransformer ExchangeTransformer { get; } = new();
    public TestClientCredentialsClaimsTransformer ClientCredentialsTransformer { get; } = new();
    public TestProvisioningOrchestrator Provisioning { get; } = new();

    /// <summary>Set before starting the factory to inject a mock HTTP handler for OIDC/SAML metadata.</summary>
    public HttpMessageHandler? OidcHttpHandler { get; set; }
    public HttpMessageHandler? SamlHttpHandler { get; set; }

    /// <summary>Backs the "AuthagonalJwks" named client — the client jwks_uri fetch on the private_key_jwt path.</summary>
    public HttpMessageHandler? JwksHttpHandler { get; set; }

    /// <summary>
    /// Set before starting the factory to intercept the logout-token fan-out instead of doing real
    /// socket I/O. Needed because the sender now applies the outbound SSRF guard, so a loopback capture
    /// listener — the only address a test can bind — is refused before any request is made.
    /// </summary>
    public HttpMessageHandler? BackChannelLogoutHttpHandler { get; set; }

    /// <summary>
    /// Set before starting the factory, together with <c>Configuration["Email:ResendApiUrl"]</c>, to answer the
    /// real sender's request in process instead of over a socket, so a test reads exactly what the library
    /// put on the wire.
    /// </summary>
    public HttpMessageHandler? ResendHttpHandler { get; set; }

    /// <summary>Set to an Azurite connection string to enable SAML/OIDC state storage.</summary>
    public string? AzuriteConnectionString { get; set; }

    /// <summary>Set before starting the factory to serve a fault in place of the OIDC state store's answer.</summary>
    public Func<Authagonal.Core.Services.IOidcStateStore, Authagonal.Core.Services.IOidcStateStore>? WrapOidcStateStore { get; set; }

    /// <summary>The counter store behind <c>Auth:DurableRateLimiting</c>; set before the host starts.</summary>
    public Authagonal.Core.Services.IRateLimitCounterStore? RateLimitCounterStore { get; set; }

    /// <summary>
    /// Extra registrations, run after the library's own: a test can replace what that configured, or turn on an
    /// opt-in feature as a host would.
    /// </summary>
    public Action<IServiceCollection>? ConfigureServices { get; set; }

    /// <summary>Optional mutator applied to AuthOptions at DI configuration time.</summary>
    public Action<AuthOptions>? ConfigureAuthOptions { get; set; }

    /// <summary>Runs just before <c>AddAuthagonalCore</c>, for a registration the host's TryAdds must see
    /// first (an <c>ITicketStore</c>, say).</summary>
    public Action<IServiceCollection>? ConfigureServicesBeforeCore { get; set; }

    /// <summary>
    /// Registrations applied right after <c>AddAuthagonalCore</c>, where a host calls what has to come
    /// after it: the organisation stores above are already registered, so a test turns organisation
    /// events on here (<c>s =&gt; s.AddAuthagonalOrganizationEvents&lt;TSink&gt;(...)</c>). Set it before the
    /// host starts.
    /// </summary>
    public Action<IServiceCollection>? AfterAuthagonalCore { get; set; }

    /// <summary>
    /// Configuration keys applied to the host before it starts, for settings read straight from
    /// <c>IConfiguration</c> rather than from an options class — <c>ForwardedHeaders:*</c>, for one,
    /// which <c>UseAuthagonal</c> reads at pipeline-composition time.
    /// </summary>
    public Dictionary<string, string?> Configuration { get; } = [];

    /// <summary>Routes the embedding host maps of its own, after <c>MapAuthagonalEndpoints</c>.</summary>
    public Action<Microsoft.AspNetCore.Routing.IEndpointRouteBuilder>? MapHostEndpoints { get; set; }

    /// <summary>
    /// Leave <see cref="Authagonal.Core.Services.ITenantContext"/> to the production registration
    /// (<c>DefaultTenantContext</c>, which pins hosts from <c>Organizations:PinnedHosts</c>) instead of
    /// registering <see cref="TenantContext"/>. Set it before the host starts; set the pins through
    /// <see cref="Configuration"/>.
    /// </summary>
    public bool UseDefaultTenantContext { get; set; }

    /// <summary>
    /// Register no <see cref="IUserProvisionStore"/>, as a host that composes with <c>AddAuthagonalCore</c> and its own
    /// stores, with no provisioning app, does. Set it before the host starts.
    /// </summary>
    public bool OmitUserProvisionStore { get; set; }

    /// <summary>
    /// Register no <see cref="IBrandingSetStore"/>, as a host whose own storage provider was written before
    /// there were branding sets does. Set it before the host starts.
    /// </summary>
    public bool OmitBrandingSetStore { get; set; }

    /// <summary>
    /// Runs after the in-memory stores are registered and before the real registration, so a test can put a
    /// real provider store (against Azurite) behind the HTTP surface. Set it before the host starts.
    /// </summary>
    public Action<IServiceCollection>? OverrideStores { get; set; }

    private WebApplication? _app;
    private bool _started;

    public IServiceProvider Services => EnsureStarted()._app!.Services;

    public HttpClient CreateClient(WebApplicationFactoryClientOptions? options = null)
    {
        EnsureStarted();
        var testServer = _app!.Services.GetRequiredService<IServer>() as TestServer
            ?? throw new InvalidOperationException("TestServer not found");

        if (options is { AllowAutoRedirect: false })
        {
            // No redirect following but still maintain cookies between requests
            var handler = testServer.CreateHandler();
            var cookieHandler = new CookieHandler(handler);
            return new HttpClient(cookieHandler) { BaseAddress = testServer.BaseAddress };
        }

        // Default: use TestServer's built-in client which follows redirects and maintains cookies
        return testServer.CreateClient();
    }

    /// <summary>Seed test data: a PKCE client and an admin client with a known secret.</summary>
    public async Task SeedTestDataAsync()
    {
        EnsureStarted();
        var passwordHasher = Services.GetRequiredService<PasswordHasher>();

        await ClientStore.UpsertAsync(new OAuthClient
        {
            ClientId = TestClientId,
            ClientName = "Test SPA",
            RequireClientSecret = false,
            RequirePkce = true,
            AllowedGrantTypes = ["authorization_code", "refresh_token"],
            RedirectUris = ["https://app.test/callback"],
            PostLogoutRedirectUris = ["https://app.test"],
            AllowedScopes = ["openid", "profile", "email", "offline_access"],
            AllowOfflineAccess = true,
            AccessTokenLifetimeSeconds = 3600,
            Audiences = ["https://api.test/v1", "https://api.test/v2"],
        });

        await ClientStore.UpsertAsync(new OAuthClient
        {
            ClientId = AdminClientId,
            ClientName = "Admin Client",
            RequireClientSecret = true,
            RequirePkce = false,
            ClientSecretHashes = [passwordHasher.HashPassword(AdminClientSecret)],
            AllowedGrantTypes = ["client_credentials"],
            AllowedScopes = ["openid", AdminScope],
            AccessTokenLifetimeSeconds = 3600,
        });
    }

    /// <summary>Create a confirmed test user and return their ID.</summary>
    public async Task<AuthUser> SeedTestUserAsync(
        string email = "test@example.com",
        string password = "Test1234!",
        bool emailConfirmed = true)
    {
        EnsureStarted();
        var passwordHasher = Services.GetRequiredService<PasswordHasher>();
        var user = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            PasswordHash = passwordHasher.HashPassword(password),
            EmailConfirmed = emailConfirmed,
            FirstName = "Test",
            LastName = "User",
            LockoutEnabled = true,
            SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            CreatedAt = DateTimeOffset.UtcNow
        };
        await UserStore.CreateAsync(user);
        return user;
    }

    /// <summary>Seed a SCIM client and return the raw Bearer token.</summary>
    public async Task<(string ClientId, string RawToken)> SeedScimClientAsync(
        string clientId = "scim-client",
        string? orgId = null,
        IEnumerable<string>? allowedEmailDomains = null,
        bool organizationScoped = false)
    {
        EnsureStarted();

        // Create the client
        await ClientStore.UpsertAsync(new OAuthClient
        {
            ClientId = clientId,
            ClientName = "SCIM Client",
            RequireClientSecret = false,
            AllowedGrantTypes = [],
            AllowedScopes = [],
        });

        // Generate and store a SCIM token
        var rawToken = ScimTokenValue.Create(organizationScoped);
        var tokenHash = ScimTokenValue.Hash(rawToken);

        var scimToken = new ScimToken
        {
            TokenId = Guid.NewGuid().ToString("N"),
            ClientId = clientId,
            TokenHash = tokenHash,
            Description = "Test SCIM token",
            CreatedAt = DateTimeOffset.UtcNow,
            AllowedEmailDomains = [.. allowedEmailDomains ?? []],
            // Was accepted and silently dropped; it now binds the credential to an organization, which is
            // what every user it provisions gets tagged with.
            OrganizationId = orgId,
            OrganizationScoped = organizationScoped,
        };

        await ScimTokenStore.StoreAsync(scimToken);

        return (clientId, rawToken);
    }

    /// <summary>Get an admin bearer token via client_credentials grant.</summary>
    public async Task<string> GetAdminTokenAsync(HttpClient? client = null)
    {
        client ??= CreateClient();
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["scope"] = AdminScope
        });
        var basicAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{AdminClientId}:{AdminClientSecret}"));
        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/token") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basicAuth);

        var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("access_token").GetString()!;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private AuthagonalTestFactory EnsureStarted()
    {
        if (_started) return this;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["Issuer"] = TestIssuer;
        builder.Configuration["Oidc:Issuer"] = TestIssuer;
        builder.Configuration["AdminApi:Enabled"] = "true";
        builder.Configuration["Cluster:Enabled"] = "false";

        // Two of the four deliberate deviations from production are already CONFIGURATION on the real
        // registration, so they need no divergent code at all — which is the whole point of calling
        // AddAuthagonalCore instead of reimplementing it.
        //
        // TestServer speaks plain http (BaseAddress is http://localhost), so without these the TLS gate
        // over /connect/* would refuse every protocol request and CookieContainer would refuse to send a
        // Secure __Host- cookie over http, breaking every cookie-dependent test. Set as configuration keys
        // rather than by post-configuring options, because that is how an operator sets them and because
        // Auth:AllowInsecureHttp has to reach AuthagonalProtocolOptions too — AddAuthagonalCore propagates
        // it, and a test host that set the options object directly would leave /connect/par answering
        // differently from the rest of the surface.
        builder.Configuration["Auth:AllowInsecureHttp"] = "true";
        builder.Configuration["Authentication:AllowInsecureCookie"] = "true";

        builder.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(LogSink);

        // Applied last so a test can override any of the above.
        foreach (var (key, value) in Configuration)
            builder.Configuration[key] = value;

        var services = builder.Services;

        // ---------------------------------------------------------------------------
        // Everything below, up to the AddAuthagonalCore call, exists to be registered BEFORE it.
        //
        // AddAuthagonalCore reaches its extensibility points through TryAdd and through
        // `if (!services.Any(T))` gates, so a registration that lands first WINS and the production default
        // never appears. That is the documented contract ("register your implementations before calling
        // this method"), and it is what lets this factory swap storage and doubles without reimplementing
        // the container. Anything moved below the call silently loses to production's default instead.
        // ---------------------------------------------------------------------------

        // In-memory stores (replacing Azure Table Storage). These also skip AddAuthagonal's storage block
        // entirely — it is gated on `!services.Any(IUserStore)` — which is why this host needs no
        // connection string and no Azurite.
        services.AddSingleton<IUserStore>(UserStoreOverride ?? UserStore);
        services.AddSingleton<IClientStore>(ClientStore);
        // Wrappable, so a test can make one grant-store operation fail the way a concurrent writer would.
        // The refresh grace window's conditional write is a TOCTOU that sequential HTTP calls cannot produce.
        services.AddSingleton<IGrantStore>(GrantStoreDecorator is null ? GrantStore : GrantStoreDecorator(GrantStore));
        services.AddSingleton<ISigningKeyStore>(SigningKeyStore);
        services.AddSingleton<ISsoDomainStore>(SsoDomainStore);
        services.AddSingleton<ISamlProviderStore>(SamlProviderStore);
        services.AddSingleton<IOidcProviderStore>(OidcProviderStore);
        if (!OmitUserProvisionStore)
            services.AddSingleton<IUserProvisionStore>(UserProvisionStore);
        services.AddSingleton<IOwedCompensationStore>(OwedCompensationStore);
        // Every provider package registers one, and without it the admin provisioning endpoints cannot be
        // reached at all — minimal-API binding treats the unregistered interface parameter as an inferred
        // body parameter and 400s before the handler. Its absence here is also why the store-backed
        // IProvisioningAppProvider was never exercised by this host.
        services.AddSingleton<IProvisioningAppStore>(ProvisioningAppStore);
        services.AddSingleton<IMfaStore>(MfaStoreDecorator is null ? MfaStore : MfaStoreDecorator(MfaStore));
        services.AddSingleton<IScimTokenStore>(ScimTokenStore);
        services.AddSingleton<IScimGroupStore>(ScimGroupStore);
        services.AddSingleton<IScimGroupRoleMappingStore>(ScimGroupRoleMappingStore);
        services.AddSingleton<IRoleStore>(RoleStore);
        services.AddSingleton<IScopeStore>(ScopeStore);
        if (!OmitBrandingSetStore)
            services.AddSingleton<IBrandingSetStore>(BrandingSetStore);
        services.AddSingleton<IRevokedTokenStore>(RevokedTokenStore);
        services.AddSingleton<IAgentProfileStore>(AgentProfileStore);
        if (RateLimitCounterStore is not null)
            services.AddSingleton(RateLimitCounterStore);
        // Writable, unlike the shipped in-memory defaults, so a test can create organizations and
        // memberships. Empty by default, which is what makes every pre-existing test see exactly the
        // pre-organizations behaviour.
        services.AddSingleton<IOrganizationStore>(OrganizationStore);
        services.AddSingleton<IOrganizationMembershipStore>(OrganizationMembershipStore);

        // Tenant context. Left to AddAuthagonalCore's TryAdd when the test wants the production one.
        if (!UseDefaultTenantContext)
            services.AddSingleton<Authagonal.Core.Services.ITenantContext>(TenantContext);

        // Extensibility test doubles. Every one of these is a TryAdd or a gate in the real registration.
        // The recorder, unless a test names a Resend endpoint of its own (Email:ResendApiUrl): then the real
        // sender runs against that endpoint, through AddAuthagonalCore's own `Email:ResendApiKey` branch, so
        // what reaches the wire (From, To, Subject, Html, the Bearer header) is the library's, not a double's.
        if (string.IsNullOrWhiteSpace(builder.Configuration["Email:ResendApiUrl"]))
        {
            services.AddSingleton<IEmailService>(EmailService);
        }
        else
        {
            // `??=` is not enough: appsettings may carry the keys as empty strings.
            if (string.IsNullOrWhiteSpace(builder.Configuration["Email:ResendApiKey"]))
                builder.Configuration["Email:ResendApiKey"] = "re_test_key";
            if (string.IsNullOrWhiteSpace(builder.Configuration["Email:SenderEmail"]))
                builder.Configuration["Email:SenderEmail"] = "noreply@authagonal.test";
        }
        services.AddSingleton<IAuthHook>(AuthHook);
        // AddAuthagonalCore TryAddSingletons NullAuditLogger; the suite records instead, so an admin write
        // can be asserted to leave an attributable trail.
        services.AddSingleton<IAuditLogger>(AuditLog);
        // AddAuthagonalCore TryAdds the DnsClient-backed resolver; a test host has no DNS to ask.
        services.AddSingleton<Authagonal.Core.Services.ITxtResolver>(TxtResolver);
        services.AddSingleton<Authagonal.Protocol.ITokenExchangeSubjectTransformer>(ExchangeTransformer);
        services.AddSingleton<Authagonal.Protocol.IClientCredentialsClaimsTransformer>(ClientCredentialsTransformer);
        services.AddSingleton<IProvisioningOrchestrator>(Provisioning);
        services.AddSingleton<ISecretProvider>(new PlaintextSecretProvider());

        // DataProtection: AddAuthagonal attaches a durable, encrypted key ring keyed off the storage
        // configuration this host does not have, so the ephemeral default is what a test host gets. Called
        // here rather than left implicit because the cookie handler needs it.
        services.AddDataProtection();

        // Last registration wins on resolve, and the real registration's TryAdds see one already there.
        OverrideStores?.Invoke(services);

        // ---------------------------------------------------------------------------
        // THE REAL REGISTRATION.
        //
        // This factory used to MIRROR it — around 300 lines restating the options, the authentication
        // schemes, the authorization policies, the rate limiter, the named outbound clients and the CORS
        // wiring. Anything hardened in the real registration was then invisible to every test using this
        // factory until someone thought to repeat it here, so a fix could land in production, the suite
        // could stay green, and the tests were exercising the unfixed configuration. That is not
        // hypothetical: it is how a `typ`-validation test came to pass against unfixed code, how the
        // tenant-scoping rate-limit decorator came to be exercised by nothing, and how five more
        // divergences reached a pushed branch.
        //
        // AddAuthagonalCore and not AddAuthagonal, deliberately. What AddAuthagonal adds on top is storage
        // (replaced above), the DataProtection key ring (no store here), background/seed hosted services
        // (a test host wants no timers), and the four registrations restated after this call. Every
        // divergence that has actually caused a miss — the bearer scheme, the cookie policy, the rate
        // limiter, the named clients, the outbound allowlist — lives in Core. TestFactoryMirrorsProduction
        // Tests asserts the remainder against a container built from the full AddAuthagonal.
        // ---------------------------------------------------------------------------
        ConfigureServicesBeforeCore?.Invoke(services);
        services.AddAuthagonalCore(builder.Configuration);

        // A test's own post-Core registrations (organisation events). Null for every other test.
        AfterAuthagonalCore?.Invoke(services);

        // ---------------------------------------------------------------------------
        // Deliberate deviations, applied AFTER the real registration so they override it. Each one is
        // here because a test host cannot have what production has; nothing else belongs in this section.
        // ---------------------------------------------------------------------------

        // 1. PBKDF2 cost.
        //
        // Production refuses to start below AuthOptions.MinimumPbkdf2Iterations (100,000) and validates it
        // on start, which is right: a deployment quietly writing weaker hashes than its operator believes
        // is worth failing for. But at any conforming cost the thousands of sign-ins in this suite spend
        // minutes in the KDF and measure nothing but the KDF, so the floor's VALIDATOR is removed and the
        // cost set below it. Removing the validator is the honest way to do that — the alternative is
        // configuring 1,000 and having the host refuse to start, or leaving the suite unusably slow.
        // Tests that care about the cost (format, recorded iterations, rehash-on-login) set it explicitly.
        services.RemoveAll<IValidateOptions<AuthOptions>>();
        services.PostConfigure<AuthOptions>(o =>
        {
            o.Pbkdf2Iterations = 1_000;
            ConfigureAuthOptions?.Invoke(o);
        });

        // Keeps the protocol surface in step with a test that turns AllowInsecureHttp back OFF through
        // ConfigureAuthOptions rather than through configuration. AddAuthagonalCore propagates the
        // CONFIGURATION value to AuthagonalProtocolOptions, which cannot see a later mutation of
        // AuthOptions — and /connect/par carries the protocol's own TLS filter, so without this bridge that
        // one endpoint would answer differently from the rest of the surface.
        services.AddSingleton<IPostConfigureOptions<AuthagonalProtocolOptions>>(sp =>
            new PostConfigureOptions<AuthagonalProtocolOptions>(Options.DefaultName, o =>
                o.AllowInsecureHttp = sp.GetRequiredService<IOptions<AuthOptions>>().Value.AllowInsecureHttp));

        // 2. Test handlers on the named outbound clients.
        //
        // ConfigurePrimaryHttpMessageHandler LAST wins, so this replaces only the primary handler and keeps
        // the production timeout and redirect policy for the name. Registering the whole client here
        // instead would restate that policy and drift from it, which is what findings #52 / #62 / #66 /
        // #346 exist to enforce and what this factory previously got wrong.
        foreach (var (name, handler) in new (string, HttpMessageHandler?)[]
                 {
                     ("SamlMetadata", SamlHttpHandler),
                     ("OidcDiscovery", OidcHttpHandler),
                     ("AuthagonalJwks", JwksHttpHandler),
                     ("BackChannelLogout", BackChannelLogoutHttpHandler),
                     ("Resend", ResendHttpHandler),
                 })
        {
            if (handler is not null)
                services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => handler);
        }

        // 3. The four things AddAuthagonal adds that this host still needs, restated because the rest of
        // that method is storage and hosted services.

        // The bearer scheme's signing-key resolver.
        services.AddSingleton<IPostConfigureOptions<JwtBearerOptions>>(sp =>
            new JwtBearerKeyResolverPostConfigure(sp));

        // SAML replay cache + OIDC state store. Production wires these from the Azure keyed TableClients;
        // registered here AFTER AddAuthagonalCore on purpose, so nothing gates on their presence — in
        // particular OidcStateSweepService, a background timer this host does not want.
        var stateConnStr = AzuriteConnectionString ?? "UseDevelopmentStorage=true";
        var samlTable = new TableClient(stateConnStr, $"SamlReplay{Guid.NewGuid():N}"[..20]);
        var oidcTable = new TableClient(stateConnStr, $"OidcState{Guid.NewGuid():N}"[..20]);
        if (AzuriteConnectionString is not null)
        {
            samlTable.CreateIfNotExists();
            oidcTable.CreateIfNotExists();
        }
        services.AddKeyedSingleton("SamlReplayCache", samlTable);
        services.AddKeyedSingleton("OidcStateStore", oidcTable);
        services.AddSingleton<SamlReplayCache>(sp =>
            new SamlReplayCache(sp.GetRequiredKeyedService<TableClient>("SamlReplayCache"), sp.GetRequiredService<IOptions<CacheOptions>>()));
        services.AddSingleton<OidcStateStore>(sp =>
            new OidcStateStore(sp.GetRequiredKeyedService<TableClient>("OidcStateStore"), sp.GetRequiredService<IOptions<CacheOptions>>()));
        services.AddSingleton<Authagonal.Core.Services.ISamlReplayCache>(sp => sp.GetRequiredService<SamlReplayCache>());
        services.AddSingleton<Authagonal.Core.Services.IOidcStateStore>(sp =>
            WrapOidcStateStore?.Invoke(sp.GetRequiredService<OidcStateStore>()) ?? sp.GetRequiredService<OidcStateStore>());

        // The storage health check.
        services.TryAddSingleton<TableStorageHealthCheck>();
        services.AddHealthChecks().AddCheck<TableStorageHealthCheck>("table_storage");

        ConfigureServices?.Invoke(services);

        _app = builder.Build();

        // Pipeline (mirrors UseAuthagonal + MapAuthagonalEndpoints)
        _app.UseAuthagonal();
        _app.MapAuthagonalEndpoints();

        // SCIM endpoints are wired via MapAuthagonalEndpoints already
        MapHostEndpoints?.Invoke(_app);

        _app.StartAsync().GetAwaiter().GetResult();
        _started = true;

        return this;
    }

    /// <summary>Handler that maintains cookies between requests but does NOT follow redirects.</summary>
    private sealed class CookieHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly CookieContainer _cookies = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Add stored cookies to the request
            var cookieHeader = _cookies.GetCookieHeader(request.RequestUri!);
            if (!string.IsNullOrEmpty(cookieHeader))
                request.Headers.Add("Cookie", cookieHeader);

            var response = await base.SendAsync(request, cancellationToken);

            // Store cookies from the response
            if (response.Headers.TryGetValues("Set-Cookie", out var setCookieHeaders))
            {
                foreach (var setCookie in setCookieHeaders)
                    _cookies.SetCookies(request.RequestUri!, setCookie);
            }

            return response;
        }
    }
}

/// <summary>Client options for test factory.</summary>
public sealed class WebApplicationFactoryClientOptions
{
    public bool AllowAutoRedirect { get; set; } = true;
}
