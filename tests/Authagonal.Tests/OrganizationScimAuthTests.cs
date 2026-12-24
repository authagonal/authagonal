using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Tests;

/// <summary>
/// An identity provider of its own for the SCIM tests: a metadata document, a signing key set whose fetches
/// are counted, and the tokens signed with it.
/// </summary>
internal sealed class MockScimIssuer : HttpMessageHandler
{
    public const string MetadataAddress = "https://idp.test/common/.well-known/openid-configuration";
    private const string KeysAddress = "https://idp.test/common/discovery/keys";
    public const string Audience = "https://scim.example.test";

    private readonly RSA _rsa = RSA.Create(2048);

    public bool Down { get; set; }

    /// <summary>The path's end whose answer has its headers and then never a body.</summary>
    public string? StallsAt { get; set; }

    public int KeyFetches;

    public static void Configure(AuthagonalTestFactory factory, MockScimIssuer issuer)
    {
        factory.OidcHttpHandler = issuer;
        factory.Configuration["Scim:ExternalIssuers:0:Name"] = "entra";
        factory.Configuration["Scim:ExternalIssuers:0:MetadataAddress"] = MetadataAddress;
        factory.Configuration["Scim:ExternalIssuers:0:Issuer"] = "https://sts.idp.test/{tenantid}/";
        factory.Configuration["Scim:ExternalIssuers:0:Audiences:0"] = Audience;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Down) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

        if (StallsAt is not null && request.RequestUri!.AbsolutePath.EndsWith(StallsAt, StringComparison.Ordinal))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Silence()) });

        object? body = null;
        if (request.RequestUri!.AbsoluteUri == MetadataAddress)
        {
            body = new { jwks_uri = KeysAddress };
        }
        else if (request.RequestUri.AbsoluteUri == KeysAddress)
        {
            Interlocked.Increment(ref KeyFetches);
            var key = _rsa.ExportParameters(includePrivateParameters: false);
            body = new
            {
                keys = new[]
                {
                    new { kty = "RSA", use = "sig", kid = "k1", n = Base64UrlEncoder.Encode(key.Modulus), e = Base64UrlEncoder.Encode(key.Exponent) },
                },
            };
        }

        return Task.FromResult(body is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            });
    }

    public string Token(
        string? tenantId = "t1",
        string? issuerTenantId = null,
        string audience = Audience,
        string kid = "k1",
        bool expired = false,
        SigningCredentials? signedWith = null,
        bool ofAnApplication = true,
        string? alsoFor = null,
        params (string Type, string Value)[] claims)
    {
        var all = claims.ToDictionary(c => c.Type, c => (object)c.Value);
        if (tenantId is not null) all["tid"] = tenantId;
        // What an application's own token names itself by.
        if (ofAnApplication) all.TryAdd("appid", "the-provisioner");

        var now = DateTime.UtcNow;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = $"https://sts.idp.test/{issuerTenantId ?? tenantId ?? "t1"}/",
            Audience = audience,
            IssuedAt = now.AddHours(-2),
            NotBefore = now.AddHours(-2),
            Expires = expired ? now.AddHours(-1) : now.AddHours(1),
            Claims = all,
            SigningCredentials = signedWith
                ?? new SigningCredentials(new RsaSecurityKey(_rsa) { KeyId = kid }, SecurityAlgorithms.RsaSha256),
        };
        if (alsoFor is not null) descriptor.Audiences.Add(alsoFor);
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }
}

/// <summary>A body that sends nothing and never ends: only cancelling the read gets out of it.</summary>
internal sealed class Silence : MemoryStream
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
}

/// <summary>An organisation store that can be made to fail, over the factory's own.</summary>
internal sealed class FailableOrganizationStore(IOrganizationStore inner) : IOrganizationStore
{
    public bool Down { get; set; }

    private IOrganizationStore Inner => Down ? throw new IOException("the store is down") : inner;

    public Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) => Inner.GetAsync(organizationId, ct);
    public Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) => Inner.GetBySlugAsync(slug, ct);
    public Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) => Inner.ListAsync(ct);
    public Task UpsertAsync(Organization organization, CancellationToken ct = default) => Inner.UpsertAsync(organization, ct);
    public Task DeleteAsync(string organizationId, CancellationToken ct = default) => Inner.DeleteAsync(organizationId, ct);
}

/// <summary>
/// An organisation's own SCIM credential: a library token confined to it, or its identity provider's own
/// access token for the tenant its settings name; and the admin routes that set those settings.
/// </summary>
public sealed class OrganizationScimAuthTests : IAsyncDisposable
{
    private const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User";
    private const string GroupSchema = "urn:ietf:params:scim:schemas:core:2.0:Group";

    private readonly AuthagonalTestFactory _factory = new();
    private readonly MockScimIssuer _issuer = new();
    private FailableOrganizationStore? _store;

    public OrganizationScimAuthTests()
    {
        MockScimIssuer.Configure(_factory, _issuer);
        _factory.AfterAuthagonalCore = services => services.AddSingleton<IOrganizationStore>(
            _store = new FailableOrganizationStore(_factory.OrganizationStore));
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    private Task SeedOrgAsync(string id, string? tenantId = null, bool enabled = true, string? domain = null) =>
        _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = id,
            Slug = id.Replace('_', '-'),
            DisplayName = id,
            Enabled = enabled,
            CreatedAt = DateTimeOffset.UtcNow,
            Domains = domain is null ? [] : [new OrganizationDomain { Domain = domain, VerifiedAt = DateTimeOffset.UtcNow }],
            Scim = tenantId is null ? null : new() { ExternalTenants = [new() { Issuer = "entra", TenantId = tenantId }] },
        });

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private Task<HttpResponseMessage> CreateUserAsync(string token, string userName) =>
        Bearer(token).PostAsJsonAsync("/scim/v2/Users", new { schemas = new[] { UserSchema }, userName, active = true });

    private Task<HttpResponseMessage> ListUsersAsync(string token) => Bearer(token).GetAsync("/scim/v2/Users");

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private async Task<HttpClient> AdminAsync()
    {
        await _factory.SeedTestDataAsync();
        return Bearer(await _factory.GetAdminTokenAsync(_factory.CreateClient()));
    }

    private static async Task<string> MintScopedAsync(HttpClient admin, string organizationId, bool scoped = true)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/scim/tokens",
            new { clientId = "scim-client", organizationId, organizationScoped = scoped });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await JsonAsync(response)).GetProperty("token").GetString()!;
    }

    private async Task<HttpClient> AdminWithScimClientAsync()
    {
        var admin = await AdminAsync();
        await _factory.SeedScimClientAsync();
        return admin;
    }

    // ----- The identity provider's own token -----

    [Fact]
    public async Task AnIdentityProvidersToken_ProvisionsTheOrganisationHoldingItsTenant_AndIsNotLogged()
    {
        await SeedOrgAsync("org_acme", "t1", domain: "acme.example");
        var token = _issuer.Token(claims: [("oid", "object-id-of-the-app")]);

        var response = await CreateUserAsync(token, "ada@acme.example");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await JsonAsync(response)).GetProperty("id").GetString()!;
        var user = (await _factory.UserStore.GetAsync(id))!;
        Assert.Equal("org_acme", user.OrganizationId);
        Assert.Null(user.ScimProvisionedByClientId);
        Assert.Contains(_factory.AuditLog.Entries, e => e.Actor == "scim:organization:org_acme");

        var parts = token.Split('.');
        Assert.DoesNotContain(_factory.LogSink.Messages, m =>
            m.Contains(parts[1], StringComparison.Ordinal) || m.Contains(parts[2], StringComparison.Ordinal)
            || m.Contains("object-id-of-the-app", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("audience")]
    [InlineData("expired")]
    [InlineData("issuer of another tenant")]
    [InlineData("no tenant claim")]
    [InlineData("tenant nobody holds")]
    [InlineData("delegated")]
    [InlineData("symmetric")]
    [InlineData("another key")]
    public async Task ATokenThatFailsACheck_Is401(string what)
    {
        await SeedOrgAsync("org_acme", "t1");
        var token = what switch
        {
            "audience" => _issuer.Token(audience: "https://someone-else.test"),
            "expired" => _issuer.Token(expired: true),
            "issuer of another tenant" => _issuer.Token(issuerTenantId: "t2"),
            "no tenant claim" => _issuer.Token(tenantId: null),
            "tenant nobody holds" => _issuer.Token(tenantId: "t9"),
            "delegated" => _issuer.Token(claims: [("scp", "Users.Write")]),
            "symmetric" => _issuer.Token(signedWith: new SigningCredentials(
                new SymmetricSecurityKey(new byte[32]) { KeyId = "k1" }, SecurityAlgorithms.HmacSha256)),
            _ => new MockScimIssuer().Token(),
        };

        var response = await ListUsersAsync(token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        if (what == "symmetric") Assert.Equal(0, _issuer.KeyFetches);
    }

    [Fact]
    public async Task DelegatedTokensAndRequiredClaims_FollowTheIssuersSettings()
    {
        _factory.Configuration["Scim:ExternalIssuers:0:AllowDelegatedTokens"] = "true";
        _factory.Configuration["Scim:ExternalIssuers:0:RequiredClaims:roles"] = "Scim.Write";
        await SeedOrgAsync("org_acme", "T1");

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await ListUsersAsync(_issuer.Token(claims: [("scp", "x")]))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await ListUsersAsync(_issuer.Token(claims: [("roles", "scim.write")]))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await ListUsersAsync(_issuer.Token(claims: [("scp", "x"), ("roles", "Scim.Write")]))).StatusCode);
    }

    // RFC 9068's shape, which says scope and never scp: who it was issued for is in sub.
    [Theory]
    [InlineData("client_id", "person-1", null, HttpStatusCode.Unauthorized)]
    [InlineData("azp", "person-1", null, HttpStatusCode.Unauthorized)]
    [InlineData("appid", "person-1", null, HttpStatusCode.Unauthorized)]
    [InlineData("client_id", "the-provisioner", null, HttpStatusCode.OK)]
    // This library's client-credentials tokens have no subject: nobody signed in.
    [InlineData("client_id", null, null, HttpStatusCode.OK)]
    [InlineData("client_id", "person-1", "app", HttpStatusCode.OK)]
    public async Task ATokenWithAScope_IsAnApplicationsOnlyWhenItsSubjectIsTheApplication(
        string namedBy, string? subject, string? idType, HttpStatusCode expected)
    {
        await SeedOrgAsync("org_acme", "t1");
        List<(string, string)> claims = [(namedBy, "the-provisioner"), ("scope", "scim")];
        if (subject is not null) claims.Add(("sub", subject));
        if (idType is not null) claims.Add(("idtyp", idType));

        var response = await ListUsersAsync(_issuer.Token(ofAnApplication: false, claims: [.. claims]));

        Assert.Equal(expected, response.StatusCode);
    }

    /// <summary>Entra's application tokens carry no scope; their subject is their object id, not the application id.</summary>
    [Fact]
    public async Task AnEntraApplicationsToken_IsAccepted()
    {
        await SeedOrgAsync("org_acme", "t1");

        var response = await ListUsersAsync(_issuer.Token(
            claims: [("sub", "object-id-of-the-app"), ("oid", "object-id-of-the-app"), ("roles", "x")]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("azp", true)]
    [InlineData(null, false)]
    // The sign-in sent no nonce: what is left is a subject that is not the client named.
    [InlineData("azp", false)]
    [InlineData("appid", false)]
    [InlineData("client_id", false)]
    public async Task AnIdTokenOfASignedInPerson_IsRefused(string? namedBy, bool carriesANonce)
    {
        const string clientId = "6f1c1f0a-8f57-4f6e-9a57-0a1c2d3e4f50";
        _factory.Configuration["Scim:ExternalIssuers:0:Audiences:0"] = clientId;
        await SeedOrgAsync("org_acme", "t1");
        List<(string, string)> person = [("sub", "person-1"), ("oid", "object-id-of-ada"), ("preferred_username", "ada@acme.test")];
        if (namedBy is not null) person.Add((namedBy, clientId));
        if (carriesANonce) person.Add(("nonce", "n-1"));

        var response = await ListUsersAsync(_issuer.Token(audience: clientId, ofAnApplication: false, claims: [.. person]));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task APersonsTokenNamingAClientThatIsAnyOfItsAudiences_IsRefused()
    {
        await SeedOrgAsync("org_acme", "t1");

        var response = await ListUsersAsync(_issuer.Token(
            alsoFor: "the-provisioner", ofAnApplication: false, claims: [("azp", "the-provisioner"), ("sub", "person-1")]));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // A client's name does not make a token an application's: a person's names the client that asked for it too.
    [Theory]
    // An ID token addressed to one application and naming another as the party it was issued to.
    [InlineData("azp", "the-app", null)]
    [InlineData("azp", "the-app", "object-id-of-ada")]
    // A signed-in person's access token from a provider that marks it with neither scp nor scope.
    [InlineData("azp", MockScimIssuer.Audience, null)]
    [InlineData("appid", MockScimIssuer.Audience, "object-id-of-ada")]
    [InlineData("client_id", MockScimIssuer.Audience, null)]
    public async Task APersonsTokenNamingAClientItIsNotAddressedTo_IsRefused(string namedBy, string audience, string? objectId)
    {
        _factory.Configuration["Scim:ExternalIssuers:0:Audiences:0"] = audience;
        await SeedOrgAsync("org_acme", "t1");
        List<(string, string)> person = [(namedBy, "the-mobile-app"), ("sub", "person-1")];
        if (objectId is not null) person.Add(("oid", objectId));

        var response = await ListUsersAsync(_issuer.Token(audience: audience, ofAnApplication: false, claims: [.. person]));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // sub equal to oid speaks for a token only when it has no scope, which Entra's application tokens never have.
    [Fact]
    public async Task ATokenWithAScopeWhoseSubjectIsItsObjectId_IsRefused()
    {
        await SeedOrgAsync("org_acme", "t1");

        var response = await ListUsersAsync(_issuer.Token(claims: [("scope", "scim"), ("sub", "person-1"), ("oid", "person-1")]));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // An application may ask for a token to itself: its audience is then the client it names, as an ID token's is.
    [Theory]
    [InlineData("azp", "somebody", null, "app")]
    [InlineData("client_id", "the-client", null, null)]
    [InlineData("appid", null, null, null)]
    // Entra's application-only token: the subject and the object id are its service principal's.
    [InlineData("appid", "object-id-of-the-app", "object-id-of-the-app", null)]
    public async Task ATokenAnApplicationAskedForItself_IsAccepted(
        string namedBy, string? subject, string? objectId, string? idType)
    {
        const string clientId = "the-client";
        _factory.Configuration["Scim:ExternalIssuers:0:Audiences:0"] = clientId;
        await SeedOrgAsync("org_acme", "t1");
        List<(string, string)> claims = [(namedBy, clientId)];
        if (subject is not null) claims.Add(("sub", subject));
        if (objectId is not null) claims.Add(("oid", objectId));
        if (idType is not null) claims.Add(("idtyp", idType));

        var response = await ListUsersAsync(_issuer.Token(audience: clientId, ofAnApplication: false, claims: [.. claims]));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AnUnknownKeyId_RefetchesTheKeysOnce()
    {
        await SeedOrgAsync("org_acme", "t1");
        Assert.Equal(HttpStatusCode.OK, (await ListUsersAsync(_issuer.Token())).StatusCode);
        Assert.Equal(1, _issuer.KeyFetches);

        var stranger = new MockScimIssuer();
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await ListUsersAsync(stranger.Token(kid: $"unknown-{i}"))).StatusCode);

        Assert.Equal(2, _issuer.KeyFetches);
        Assert.Equal(HttpStatusCode.OK, (await ListUsersAsync(_issuer.Token())).StatusCode);
    }

    [Fact]
    public async Task AnIssuerWhoseKeysCannotBeRead_Is503_NotARefusal()
    {
        await SeedOrgAsync("org_acme", "t1");
        _issuer.Down = true;

        for (var i = 0; i < 2; i++)
        {
            var response = await ListUsersAsync(_issuer.Token());
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.NotNull(response.Headers.RetryAfter);
        }
    }

    [Theory]
    [InlineData("/openid-configuration")]
    [InlineData("/keys")]
    public async Task AnIssuerThatStallsAfterItsHeaders_Is503_WithinTheFetchsDeadline(string at)
    {
        var configure = _factory.AfterAuthagonalCore!;
        _factory.AfterAuthagonalCore = services =>
        {
            configure(services);
            services.AddHttpClient("OidcDiscovery").ConfigureHttpClient(c => c.Timeout = TimeSpan.FromSeconds(1));
        };
        await SeedOrgAsync("org_acme", "t1");
        _issuer.StallsAt = at;

        // The second waits behind the first one's fetch, and is answered as well.
        var answers = await Task.WhenAll(ListUsersAsync(_issuer.Token()), ListUsersAsync(_issuer.Token()))
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.All(answers, a => Assert.Equal(HttpStatusCode.ServiceUnavailable, a.StatusCode));
    }

    [Fact]
    public async Task AStoreThatCannotBeRead_Is503_ForEitherCredential()
    {
        var admin = await AdminWithScimClientAsync();
        await SeedOrgAsync("org_acme", "t1");
        var scoped = await MintScopedAsync(admin, "org_acme");

        _store!.Down = true;

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await ListUsersAsync(scoped)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await ListUsersAsync(_issuer.Token())).StatusCode);
    }

    // ----- The organisation-scoped library token -----

    [Fact]
    public async Task AScopedToken_FollowsItsOrganisation_AndATaggedOneDoesNot()
    {
        var admin = await AdminWithScimClientAsync();
        await SeedOrgAsync("org_acme", "t1", domain: "acme.example");
        var scoped = await MintScopedAsync(admin, "org_acme");
        var tagged = await MintScopedAsync(admin, "org_acme", scoped: false);
        Assert.Equal(HttpStatusCode.Created, (await CreateUserAsync(scoped, "ada@acme.example")).StatusCode);

        await SeedOrgAsync("org_acme", "t1", enabled: false);
        var disabled = await ListUsersAsync(scoped);
        Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
        Assert.Equal("403", (await JsonAsync(disabled)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await ListUsersAsync(_issuer.Token())).StatusCode);

        await _factory.OrganizationStore.DeleteAsync("org_acme");
        Assert.Equal(HttpStatusCode.Unauthorized, (await ListUsersAsync(scoped)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ListUsersAsync(_issuer.Token())).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ListUsersAsync(tagged)).StatusCode);
    }

    [Fact]
    public async Task TwoOrganisationsOnOneClient_DoNotSeeEachOthersUsersOrGroups()
    {
        var admin = await AdminWithScimClientAsync();
        await SeedOrgAsync("org_acme", domain: "acme.example");
        await SeedOrgAsync("org_globex");
        var acme = await MintScopedAsync(admin, "org_acme");
        var globex = await MintScopedAsync(admin, "org_globex");

        var user = await JsonAsync(await CreateUserAsync(acme, "ada@acme.example"));
        var groupResponse = await Bearer(acme).PostAsJsonAsync("/scim/v2/Groups",
            new { schemas = new[] { GroupSchema }, displayName = "Leads" });
        Assert.Equal(HttpStatusCode.Created, groupResponse.StatusCode);
        var group = await JsonAsync(groupResponse);

        foreach (var url in new[] { $"/scim/v2/Users/{user.GetProperty("id").GetString()}", $"/scim/v2/Groups/{group.GetProperty("id").GetString()}" })
        {
            Assert.Equal(HttpStatusCode.OK, (await Bearer(acme).GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Bearer(globex).GetAsync(url)).StatusCode);
        }

        var listed = await JsonAsync(await Bearer(globex).GetAsync("/scim/v2/Groups"));
        Assert.Equal(0, listed.GetProperty("totalResults").GetInt32());
    }

    [Fact]
    public async Task ScopingNeedsAnOrganisation_AndTheListingSaysWhichTokensAreScoped()
    {
        var admin = await AdminWithScimClientAsync();
        await SeedOrgAsync("org_acme");

        var refused = await admin.PostAsJsonAsync("/api/v1/scim/tokens", new { clientId = "scim-client", organizationScoped = true });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("invalid_request", (await JsonAsync(refused)).GetProperty("error").GetString());

        await MintScopedAsync(admin, "org_acme");
        var listed = await JsonAsync(await admin.GetAsync("/api/v1/scim/tokens?clientId=scim-client"));
        Assert.Single(listed.GetProperty("tokens").EnumerateArray(), t => t.GetProperty("organizationScoped").GetBoolean());
    }

    [Fact]
    public async Task AScopedToken_IsStoredUnderAHashAnOlderServerDoesNotCompute()
    {
        var admin = await AdminWithScimClientAsync();
        await SeedOrgAsync("org_acme");
        var scoped = await MintScopedAsync(admin, "org_acme");
        var tagged = await MintScopedAsync(admin, "org_acme", scoped: false);

        // v0.32.0 looks a bearer up by the plain SHA-256 of its value, and knows no OrganizationScoped.
        Assert.StartsWith("authagonal_org_", scoped);
        Assert.Null(await _factory.ScimTokenStore.FindByHashAsync(PlainHash(scoped)));
        Assert.Equal(HttpStatusCode.OK, (await Bearer(scoped).GetAsync("/scim/v2/Users")).StatusCode);

        // A client-scoped token is made and stored as it always was.
        Assert.Equal(32, Convert.FromBase64String(tagged).Length);
        Assert.False((await _factory.ScimTokenStore.FindByHashAsync(PlainHash(tagged)))!.OrganizationScoped);
        Assert.Equal(HttpStatusCode.OK, (await Bearer(tagged).GetAsync("/scim/v2/Users")).StatusCode);
    }

    [Theory]
    [InlineData("authagonal_org_", false)]
    [InlineData("", true)]
    public async Task AStoredTokenWhoseScopeItsValueDoesNotSay_IsRefused(string prefix, bool scoped)
    {
        await AdminWithScimClientAsync();
        await SeedOrgAsync("org_acme");
        var raw = prefix + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await _factory.ScimTokenStore.StoreAsync(new ScimToken
        {
            TokenId = "mismatched",
            ClientId = "scim-client",
            TokenHash = prefix.Length > 0 ? ScimTokenValue.Hash(raw) : PlainHash(raw),
            CreatedAt = DateTimeOffset.UtcNow,
            OrganizationId = "org_acme",
            OrganizationScoped = scoped,
        });

        Assert.Equal(HttpStatusCode.Unauthorized, (await Bearer(raw).GetAsync("/scim/v2/Users")).StatusCode);
    }

    private static string PlainHash(string raw) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();

    // ----- The settings routes -----

    [Fact]
    public async Task Settings_AreSetReadAndCleared_WithOnlyWhatIsSet()
    {
        var admin = await AdminAsync();
        await SeedOrgAsync("org_acme");
        const string url = "/api/v1/organizations/org_acme/scim";

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(url)).StatusCode);
        Assert.False((await JsonAsync(await admin.GetAsync("/api/v1/organizations/org_acme"))).TryGetProperty("scim", out _));

        var put = await admin.PutAsJsonAsync(url, new { externalTenants = new[] { new { issuer = "ENTRA", tenantId = " t1 " } } });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        const string expected = """{"externalTenants":[{"issuer":"entra","tenantId":"t1"}]}""";
        Assert.Equal(expected, await (await admin.GetAsync(url)).Content.ReadAsStringAsync());
        Assert.True((await JsonAsync(await admin.GetAsync("/api/v1/organizations/org_acme"))).TryGetProperty("scim", out _));
        Assert.Equal(HttpStatusCode.OK, (await ListUsersAsync(_issuer.Token())).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ListUsersAsync(_issuer.Token())).StatusCode);

        Assert.True(_factory.AuditLog.Has("organization.scim_settings_set"));
        Assert.True(_factory.AuditLog.Has("organization.scim_settings_cleared"));
    }

    [Theory]
    [InlineData("""{"externalTenants":[{"issuer":"nobody","tenantId":"t2"}]}""", HttpStatusCode.BadRequest, "unknown_issuer")]
    [InlineData("""{"externalTenants":[{"issuer":"entra","tenantId":" "}]}""", HttpStatusCode.BadRequest, "invalid_tenant_id")]
    [InlineData("""{"externalTenants":[{"issuer":"entra","tenantId":"T1"}]}""", HttpStatusCode.Conflict, "scim_tenant_taken")]
    [InlineData("""{"roleMap":{"x":["tenant:admin"]}}""", HttpStatusCode.BadRequest, "role_reserved")]
    [InlineData("""{"defaultRole":""}""", HttpStatusCode.BadRequest, "invalid_role")]
    [InlineData("""{"groupRoles":{"":["a"]}}""", HttpStatusCode.BadRequest, "invalid_scim_settings")]
    public async Task Settings_ThatCannotBeHonoured_AreRefused_AndNothingIsStored(string body, HttpStatusCode status, string error)
    {
        var admin = await AdminAsync();
        await SeedOrgAsync("org_acme", "t1");
        await SeedOrgAsync("org_globex");

        var response = await admin.PutAsync("/api/v1/organizations/org_globex/scim",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(error, (await JsonAsync(response)).GetProperty("error").GetString());
        Assert.Null((await _factory.OrganizationStore.GetAsync("org_globex"))!.Scim);
    }

    [Theory]
    [InlineData(40_000, HttpStatusCode.BadRequest)]
    [InlineData(29_000, HttpStatusCode.OK)]
    public async Task Settings_LongerThanEveryStoreCanHold_AreRefused(int chars, HttpStatusCode status)
    {
        var admin = await AdminAsync();
        await SeedOrgAsync("org_acme");
        var groupRoles = Enumerable.Range(0, chars / 1000).ToDictionary(i => $"group{i}", _ => new[] { new string('r', 985) });

        var response = await admin.PutAsJsonAsync("/api/v1/organizations/org_acme/scim", new { groupRoles });

        Assert.Equal(status, response.StatusCode);
        var stored = (await _factory.OrganizationStore.GetAsync("org_acme"))!.Scim;
        if (status == HttpStatusCode.OK)
            Assert.NotNull(stored);
        else
        {
            Assert.Equal("scim_settings_too_large", (await JsonAsync(response)).GetProperty("error").GetString());
            Assert.Null(stored);
        }
    }

    // ----- Configuration -----

    [Theory]
    [InlineData("Name", "")]
    [InlineData("MetadataAddress", "http://idp.test/metadata")]
    [InlineData("Issuer", "https://sts.idp.test/one-tenant/")]
    [InlineData("Audiences:0", "")]
    [InlineData("TenantClaim", "")]
    [InlineData("AllowDelegatedToken", "true")]
    public async Task AHalfWrittenIssuer_StopsTheHost(string key, string value)
    {
        await using var factory = new AuthagonalTestFactory();
        MockScimIssuer.Configure(factory, _issuer);
        factory.Configuration[$"Scim:ExternalIssuers:0:{key}"] = value;

        var failure = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("ExternalIssuer", failure.ToString());
    }

    [Fact]
    public async Task WithNoIssuerConfigured_AJwtIsAnUnknownToken()
    {
        await using var factory = new AuthagonalTestFactory { OidcHttpHandler = _issuer };
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _issuer.Token());

        var response = await client.GetAsync("/scim/v2/Users");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, _issuer.KeyFetches);
    }
}
