using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using System.IO.Compression;
using System.Xml;
using Authagonal.Core.Models;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// Which upstream connections may vouch for an address in a domain an organisation has verified.
/// </summary>
[Collection("Azurite")]
public sealed class ConnectionDomainScopeTests : IAsyncLifetime
{
    private const string RedirectUri = "https://app.test/callback";
    private const string Verifier = "verifier-of-sufficient-length-1234567890-abcdefghijklmnop";

    private readonly OidcMockHandler _oidcMock = new();
    private readonly AuthagonalTestFactory _factory;
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public ConnectionDomainScopeTests(AzuriteFixture azurite)
    {
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _oidcMock,
            AzuriteConnectionString = azurite.ConnectionString,
        };
    }

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
        await _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = "org-acme",
            Slug = "acme",
            DisplayName = "Acme",
            AllowAutoMembership = true,
            Domains = [new OrganizationDomain { Domain = "acme.com", VerificationToken = "t", VerifiedAt = DateTimeOffset.UtcNow }],
            CreatedAt = DateTimeOffset.UtcNow,
        });
        _factory.OrganizationStore.With("org-beta", "beta", "Beta Industries");
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task AnotherOrganizationsConnection_DoesNotAdoptAMember_OrRemoveTheirLogins_OrMakeThemAMember()
    {
        var alice = await _factory.SeedTestUserAsync("alice@acme.com");
        _factory.OrganizationMembershipStore.With("org-acme", alice.Id);
        await LinkAsync(alice.Id, "oidc:acme-connection", "acme-side");
        var beta = await CreateOidcAsync("org-beta", ["acme.com"]);

        var location = await OidcAsync(beta, "beta-side", "alice@acme.com", verified: true);

        Assert.Contains("error=access_denied", location);
        Assert.Equal("oidc:acme-connection", Assert.Single(await _factory.UserStore.GetLoginsAsync(alice.Id)).Provider);
        Assert.Null(await _factory.OrganizationMembershipStore.GetAsync("org-beta", alice.Id));
    }

    [Fact]
    public async Task AnotherOrganizationsSamlConnection_DoesNotAdoptAMember()
    {
        var alice = await _factory.SeedTestUserAsync("alice@acme.com");
        var beta = await CreateSamlAsync("org-beta", ["acme.com"]);

        var location = await SamlAsync(beta, "alice@acme.com");

        Assert.Contains("error=access_denied", location);
        Assert.Empty(await _factory.UserStore.GetLoginsAsync(alice.Id));
        Assert.Null(await _factory.OrganizationMembershipStore.GetAsync("org-beta", alice.Id));
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnotherOrganizationsConnection_DoesNotCreateAnAccount(string protocol)
    {
        var location = protocol == "oidc"
            ? await OidcAsync(await CreateOidcAsync("org-beta", ["acme.com"]), "x-sub", "x@acme.com", verified: true)
            : await SamlAsync(await CreateSamlAsync("org-beta", ["acme.com"]), "x@acme.com");

        Assert.Contains("error=access_denied", location);
        Assert.Null(await _factory.UserStore.FindByEmailAsync("x@acme.com"));
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task ATenantConnectionWithNoAllowedDomains_CreatesAnUnconfirmedAccount_ThatDoesNotJoin(string protocol)
    {
        if (protocol == "oidc")
            await OidcAsync(await CreateOidcAsync(null, []), "x-sub", "x@acme.com", verified: true);
        else
            await SamlAsync(await CreateSamlAsync(null, []), "x@acme.com");

        var user = await _factory.UserStore.FindByEmailAsync("x@acme.com");
        Assert.NotNull(user);
        Assert.False(user!.EmailConfirmed);
        await AuthorizeForAcmeAsync();
        Assert.Null(await _factory.OrganizationMembershipStore.GetAsync("org-acme", user.Id));
    }

    [Fact]
    public async Task ATenantConnectionWithNoAllowedDomains_DoesNotAdopt_EvenWhenItLinksByEmail()
    {
        var alice = await _factory.SeedTestUserAsync("alice@acme.com");
        var connection = await CreateOidcAsync(null, []);
        await LinkByEmailAsync(connection);

        var location = await OidcAsync(connection, "x-sub", "alice@acme.com", verified: true);

        Assert.Contains("error=access_denied", location);
        Assert.Empty(await _factory.UserStore.GetLoginsAsync(alice.Id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("org-acme")]
    public async Task AConnectionThatMayVouchForTheDomain_AdoptsAndCreatesConfirmed(string? organizationId)
    {
        // The organisation's own connection, and a tenant connection that lists the domain.
        var alice = await _factory.SeedTestUserAsync("alice@acme.com");
        var connection = await CreateOidcAsync(organizationId, ["acme.com"]);

        await OidcAsync(connection, "alice-sub", "alice@acme.com", verified: true);
        await OidcAsync(connection, "bob-sub", "bob@acme.com", verified: true);

        Assert.Single(await _factory.UserStore.GetLoginsAsync(alice.Id));
        Assert.True((await _factory.UserStore.FindByEmailAsync("bob@acme.com"))!.EmailConfirmed);
    }

    [Fact]
    public async Task ADomainNoOrganizationHasVerified_IsNotCoveredByTheRule()
    {
        var carol = await _factory.SeedTestUserAsync("carol@unclaimed.test");
        var beta = await CreateOidcAsync("org-beta", ["unclaimed.test"]);

        await OidcAsync(beta, "beta-side", "carol@unclaimed.test", verified: true);

        Assert.Single(await _factory.UserStore.GetLoginsAsync(carol.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAddressTheUpstreamReportsAsUnverified_IsNotAdopted(bool fromUserinfo)
    {
        var carol = await _factory.SeedTestUserAsync("carol@unclaimed.test");
        var beta = await CreateOidcAsync("org-beta", ["unclaimed.test"]);
        if (fromUserinfo)
        {
            _oidcMock.ExtraIdTokenClaims["email"] = "";
            _oidcMock.ExtraIdTokenClaims["email_verified"] = true;
        }

        var location = await OidcAsync(beta, "beta-side", "carol@unclaimed.test", verified: false);

        Assert.Contains("error=access_denied", location);
        Assert.Empty(await _factory.UserStore.GetLoginsAsync(carol.Id));
    }

    [Fact]
    public async Task AnUpstreamThatSendsNoVerifiedClaim_StillAdopts()
    {
        var carol = await _factory.SeedTestUserAsync("carol@unclaimed.test");
        var beta = await CreateOidcAsync("org-beta", ["unclaimed.test"]);
        _oidcMock.OmitEmailVerified = true;

        await OidcAsync(beta, "beta-side", "carol@unclaimed.test", verified: true);

        Assert.Single(await _factory.UserStore.GetLoginsAsync(carol.Id));
    }

    [Fact]
    public async Task WhenOrganizationsCannotBeListed_NothingIsAdopted_AndNothingIsCreatedAsConfirmed()
    {
        var carol = await _factory.SeedTestUserAsync("carol@unclaimed.test");
        var scoped = await CreateOidcAsync("org-beta", ["unclaimed.test"]);
        var tenant = await CreateOidcAsync(null, []);
        await LinkByEmailAsync(tenant);
        // The sign-in rules are read and held first, so the failure meets the connection's own check.
        (await _factory.CreateClient().PostAsJsonAsync("/api/auth/login",
            new { email = "carol@unclaimed.test", password = "Test1234!" })).EnsureSuccessStatusCode();
        _factory.OrganizationStore.ListFailure = new InvalidOperationException("unavailable");

        Assert.Contains("error=access_denied", await OidcAsync(scoped, "a", "carol@unclaimed.test", verified: true));
        Assert.Contains("error=access_denied", await OidcAsync(tenant, "b", "carol@unclaimed.test", verified: true));
        Assert.Contains("error=access_denied", await OidcAsync(scoped, "c", "new@unclaimed.test", verified: true));
        await OidcAsync(tenant, "d", "other@unclaimed.test", verified: true);

        Assert.Empty(await _factory.UserStore.GetLoginsAsync(carol.Id));
        Assert.Null(await _factory.UserStore.FindByEmailAsync("new@unclaimed.test"));
        Assert.False((await _factory.UserStore.FindByEmailAsync("other@unclaimed.test"))!.EmailConfirmed);
    }

    [Fact]
    public async Task AnAccountAlreadyLinked_StillSignsIn()
    {
        var alice = await _factory.SeedTestUserAsync("alice@acme.com");
        var beta = await CreateOidcAsync("org-beta", ["acme.com"]);
        await LinkAsync(alice.Id, $"oidc:{beta}", "beta-side");

        var location = await OidcAsync(beta, "beta-side", "alice@acme.com", verified: true);

        Assert.DoesNotContain("error=", location);
    }

    // -----------------------------------------------------------------------
    // An organisation's own connection and an account that is another organisation's
    // -----------------------------------------------------------------------

    public static TheoryData<string, string> HeldElsewhere()
    {
        var data = new TheoryData<string, string>();
        foreach (var protocol in new[] { "oidc", "saml" })
        foreach (var held in new[]
        {
            "active membership", "suspended membership", "invited there", "invited here and active there",
            "tag: another organization's id", "tag: another organization's legacy value",
            "tag: another organization's display name", "tag: no organization's", "tag: both organizations'",
        })
            data.Add(protocol, held);
        return data;
    }

    [Theory]
    [MemberData(nameof(HeldElsewhere))]
    public async Task AnOrganizationsConnection_DoesNotAdoptAnAccountThatIsAnotherOrganizations(string protocol, string held)
    {
        var carol = await _factory.SeedTestUserAsync("carol@unclaimed.test");
        await HoldAsync(carol.Id, held);
        await LinkAsync(carol.Id, "oidc:elsewhere", "carol-elsewhere");

        var (_, location) = await FirstSignInAsync(protocol, "org-beta", "carol@unclaimed.test");

        Assert.Contains("error=access_denied", location);
        Assert.Equal("oidc:elsewhere", Assert.Single(await _factory.UserStore.GetLoginsAsync(carol.Id)).Provider);
        var membership = await _factory.OrganizationMembershipStore.GetAsync("org-beta", carol.Id);
        Assert.NotEqual(MembershipStatus.Active, membership?.Status);
    }

    public static TheoryData<string, string> NotHeldElsewhere()
    {
        var data = new TheoryData<string, string>();
        foreach (var protocol in new[] { "oidc", "saml" })
        foreach (var held in new[]
        {
            "nothing", "member here",
            "tag: this organization's id", "tag: this organization's legacy value",
        })
            data.Add(protocol, held);
        return data;
    }

    [Theory]
    [MemberData(nameof(NotHeldElsewhere))]
    public async Task AnOrganizationsConnection_AdoptsAnAccountThatIsNobodyElses(string protocol, string held)
    {
        var carol = await _factory.SeedTestUserAsync("carol@unclaimed.test");
        await HoldAsync(carol.Id, held);

        var (connection, location) = await FirstSignInAsync(protocol, "org-beta", "carol@unclaimed.test");

        Assert.DoesNotContain("error=", location);
        Assert.Equal($"{protocol}:{connection}", Assert.Single(await _factory.UserStore.GetLoginsAsync(carol.Id)).Provider);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AVerifiedDomain_LetsTheOrganizationsConnectionAdoptAnotherOrganizationsMember(string protocol)
    {
        var alice = await _factory.SeedTestUserAsync("alice@acme.com");
        await HoldAsync(alice.Id, "tag: no organization's");
        _factory.OrganizationMembershipStore.With("org-beta", alice.Id);

        var (_, location) = await FirstSignInAsync(protocol, "org-acme", "alice@acme.com");

        Assert.DoesNotContain("error=", location);
        Assert.Single(await _factory.UserStore.GetLoginsAsync(alice.Id));
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AConnectionOfNoOrganization_AdoptsAMemberOfAnOrganizationAsBefore(string protocol)
    {
        var carol = await _factory.SeedTestUserAsync("carol@unclaimed.test");
        await HoldAsync(carol.Id, "active membership");

        var (_, location) = await FirstSignInAsync(protocol, null, "carol@unclaimed.test");

        Assert.DoesNotContain("error=", location);
        Assert.Single(await _factory.UserStore.GetLoginsAsync(carol.Id));
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAccountAlreadyLinkedToTheOrganizationsConnection_StillSignsIn_ThoughItIsAnotherOrganizationsMember(string protocol)
    {
        var carol = await _factory.SeedTestUserAsync("carol@unclaimed.test");
        await HoldAsync(carol.Id, "active membership");
        var connection = protocol == "oidc"
            ? await CreateOidcAsync("org-beta", ["unclaimed.test"])
            : await CreateSamlAsync("org-beta", ["unclaimed.test"]);
        // The SAML helper asserts the address as the subject.
        await LinkAsync(carol.Id, $"{protocol}:{connection}", protocol == "oidc" ? "carol-sub" : "carol@unclaimed.test");

        var location = protocol == "oidc"
            ? await OidcAsync(connection, "carol-sub", "carol@unclaimed.test", verified: true)
            : await SamlAsync(connection, "carol@unclaimed.test");

        Assert.DoesNotContain("error=", location);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task WhenMembershipsCannotBeRead_AnOrganizationsConnectionDoesNotAdopt(string protocol)
    {
        var carol = await _factory.SeedTestUserAsync("carol@unclaimed.test");
        _factory.OrganizationMembershipStore.ListFailure = new InvalidOperationException("unavailable");

        var (_, location) = await FirstSignInAsync(protocol, "org-beta", "carol@unclaimed.test");

        Assert.Contains("error=access_denied", location);
        Assert.Empty(await _factory.UserStore.GetLoginsAsync(carol.Id));
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    /// <summary>Gives the account a claim on it: "there" is org-acme, "here" is org-beta.</summary>
    private async Task HoldAsync(string userId, string held)
    {
        var beta = (await _factory.OrganizationStore.GetAsync("org-beta"))!;
        var acme = (await _factory.OrganizationStore.GetAsync("org-acme"))!;
        switch (held)
        {
            case "nothing":
                break;
            case "active membership":
                _factory.OrganizationMembershipStore.With("org-acme", userId);
                break;
            case "suspended membership":
                _factory.OrganizationMembershipStore.With("org-acme", userId, MembershipStatus.Suspended);
                break;
            case "invited there":
                _factory.OrganizationMembershipStore.With("org-acme", userId, MembershipStatus.Invited);
                break;
            case "member here":
                _factory.OrganizationMembershipStore.With("org-beta", userId);
                break;
            case "invited here and active there":
                _factory.OrganizationMembershipStore.With("org-beta", userId, MembershipStatus.Invited);
                _factory.OrganizationMembershipStore.With("org-acme", userId);
                break;
            case "tag: another organization's id":
                await TagAsync(userId, "org-acme");
                break;
            case "tag: another organization's legacy value":
                acme.Metadata["legacyOrganizationId"] = "old-acme";
                await TagAsync(userId, "old-acme");
                break;
            case "tag: another organization's display name":
                await TagAsync(userId, acme.DisplayName);
                break;
            case "tag: no organization's":
                await TagAsync(userId, "somewhere-else");
                break;
            case "tag: both organizations'":
                acme.Metadata["legacyOrganizationId"] = "shared";
                beta.Metadata["legacyOrganizationId"] = "shared";
                await TagAsync(userId, "shared");
                break;
            case "tag: this organization's id":
                await TagAsync(userId, "org-beta");
                break;
            case "tag: this organization's legacy value":
                beta.Metadata["legacyOrganizationId"] = "old-beta";
                await TagAsync(userId, "old-beta");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(held), held, null);
        }
    }

    private async Task TagAsync(string userId, string tag)
    {
        var user = (await _factory.UserStore.GetAsync(userId))!;
        user.OrganizationId = tag;
        await _factory.UserStore.UpdateAsync(user);
    }

    /// <summary>A first sign-in through a new connection that lists the address's domain.</summary>
    private async Task<(string Connection, string Location)> FirstSignInAsync(
        string protocol, string? organizationId, string email)
    {
        string[] domains = [email.Split('@')[1]];
        if (protocol == "oidc")
        {
            var oidc = await CreateOidcAsync(organizationId, domains);
            return (oidc, await OidcAsync(oidc, "first-sub", email, verified: true));
        }

        var saml = await CreateSamlAsync(organizationId, domains);
        return (saml, await SamlAsync(saml, email));
    }

    private Task LinkAsync(string userId, string provider, string providerKey) =>
        _factory.UserStore.AddLoginAsync(new ExternalLoginInfo
        {
            UserId = userId,
            Provider = provider,
            ProviderKey = providerKey,
            DisplayName = provider,
        });

    private async Task LinkByEmailAsync(string connectionId)
    {
        var config = await _factory.OidcProviderStore.GetAsync(connectionId);
        config!.AutoLinkExistingByEmail = true;
        await _factory.OidcProviderStore.UpsertAsync(config);
    }

    private Task<HttpResponseMessage> AuthorizeForAcmeAsync()
    {
        var challenge = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return _client.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}&scope=openid&state=xyz&organization=acme" +
            $"&code_challenge={challenge}&code_challenge_method=S256");
    }

    private async Task<string> OidcAsync(string connectionId, string sub, string email, bool verified)
    {
        _oidcMock.Subject = sub;
        _oidcMock.Email = email;
        _oidcMock.EmailVerified = verified;
        var login = await _client.GetAsync($"/oidc/{connectionId}/login?returnUrl=/");
        var qs = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
        _oidcMock.Nonce = qs["nonce"]!;
        var callback = await _client.GetAsync($"/oidc/callback?code=c&state={Uri.EscapeDataString(qs["state"]!)}");
        return $"{(int)callback.StatusCode} {callback.Headers.Location}";
    }

    private async Task<string> SamlAsync(string connectionId, string email)
    {
        var login = await _client.GetAsync($"/saml/{connectionId}/login");
        var query = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
        using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(deflate, Encoding.UTF8);
        var doc = new XmlDocument();
        doc.LoadXml(await reader.ReadToEndAsync());
        var response = SamlTestHelper.BuildSignedResponse(
            $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs", "https://sp.test/repro", email,
            inResponseTo: doc.DocumentElement!.GetAttribute("ID"), email: email);
        var acs = await _client.PostAsync($"/saml/{connectionId}/acs",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response }));
        Assert.True(acs.StatusCode == HttpStatusCode.Redirect, $"acs {acs.StatusCode} {await acs.Content.ReadAsStringAsync()}");
        return $"{(int)acs.StatusCode} {acs.Headers.Location}";
    }

    private Task<string> CreateOidcAsync(string? organizationId, string[] domains) => CreateAsync("/api/v1/oidc/connections", new
    {
        connectionName = "c",
        metadataLocation = $"{_oidcMock.Issuer}/.well-known/openid-configuration",
        clientId = "test-oidc-client",
        clientSecret = "test-oidc-secret",
        redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
        organizationId,
        allowedDomains = domains,
        jitProvisioningEnabled = true,
    });

    private Task<string> CreateSamlAsync(string? organizationId, string[] domains) => CreateAsync("/api/v1/saml/connections", new
    {
        connectionName = "s",
        entityId = "https://sp.test/repro",
        metadataXml = SamlTestHelper.BuildIdpMetadata(),
        organizationId,
        allowedDomains = domains,
        jitProvisioningEnabled = true,
    });

    private async Task<string> CreateAsync(string url, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"create failed: {response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("connectionId").GetString()!;
    }
}
