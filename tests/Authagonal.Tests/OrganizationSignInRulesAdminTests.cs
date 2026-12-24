using System.Reflection;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// U-1 over HTTP: an organisation's sign-in rules (<c>GET/PUT/DELETE .../sign-in-rules</c>, D-1 and D-11),
/// a domain recorded as verified with no DNS proof (D-10), and registration domains on a tenant-level
/// connection (D-9). The error shape is <c>{error, error_description}</c>; every write leaves an audit row.
/// </summary>
public sealed class OrganizationSignInRulesAdminTests : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private static HttpRequestMessage Build(HttpMethod method, string url, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return request;
    }

    private Task<HttpResponseMessage> AdminAsync(HttpMethod method, string url, object? body = null) =>
        _client.SendAsync(Build(method, url, _adminToken, body));

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private async Task<string> CreateOrgAsync(string slug)
    {
        var response = await AdminAsync(HttpMethod.Post, "/api/v1/organizations", new { slug, name = $"Name {slug}" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("id").GetString()!;
    }

    private async Task<string> CreateOidcAsync(string name, string? organizationId = null, string[]? registrationDomains = null)
    {
        var response = await AdminAsync(HttpMethod.Post, "/api/v1/oidc/connections", new
        {
            connectionName = name,
            metadataLocation = "https://idp.test/.well-known/openid-configuration",
            clientId = $"client-{name}",
            clientSecret = "secret",
            redirectUrl = "https://test.authagonal.local/oidc/callback",
            organizationId,
            registrationDomains,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("connectionId").GetString()!;
    }

    private async Task<HttpResponseMessage> PutRulesAsync(string orgId, object body) =>
        await AdminAsync(HttpMethod.Put, $"/api/v1/organizations/{orgId}/sign-in-rules", body);

    private static async Task AssertRefusedAsync(HttpResponseMessage response, string error)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = await JsonAsync(response);
        Assert.Equal(error, json.GetProperty("error").GetString());
        Assert.False(string.IsNullOrWhiteSpace(json.GetProperty("error_description").GetString()));
    }

    // ----- sign-in rules -------------------------------------------------------------

    [Fact]
    public async Task Put_StoresTheRule_AndGetAndTheOrganisationShowIt()
    {
        var orgId = await CreateOrgAsync("rules");
        var conn = await CreateOidcAsync("Uni");

        var put = await PutRulesAsync(orgId, new
        {
            methods = new[] { "password", conn },
            tenantPins = new Dictionary<string, string[]> { [conn] = ["t1", "t2"] },
            hostedDomainPins = new[] { conn },
        });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var get = await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}/sign-in-rules");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        var rule = await JsonAsync(get);
        Assert.Equal(["password", conn], rule.GetProperty("methods").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["t1", "t2"], rule.GetProperty("tenantPins").GetProperty(conn).EnumerateArray().Select(e => e.GetString()));
        Assert.Equal([conn], rule.GetProperty("hostedDomainPins").EnumerateArray().Select(e => e.GetString()));

        var org = await JsonAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}"));
        Assert.Equal(conn, org.GetProperty("signInRules").GetProperty("methods")[1].GetString());

        var stored = await _factory.Services.GetRequiredService<IOrganizationStore>().GetAsync(orgId);
        Assert.NotNull(stored!.SignInRules);
        Assert.Equal(["password", conn], stored.SignInRules!.Methods);
    }

    [Fact]
    public async Task AnOrganisationWithNoRule_ShowsNullAndGetIs404()
    {
        var orgId = await CreateOrgAsync("norule");
        var org = await JsonAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}"));
        Assert.Equal(JsonValueKind.Null, org.GetProperty("signInRules").ValueKind);

        var get = await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}/sign-in-rules");
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal("sign_in_rules_not_found", (await JsonAsync(get)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Put_OnAnUnknownOrganisation_Is404()
    {
        var response = await PutRulesAsync("org_missing", new { methods = new[] { "password" } });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Put_AcceptsPasswordAndPasskeyAlone_AndTrimsAndDedupes()
    {
        var orgId = await CreateOrgAsync("plain");
        var put = await PutRulesAsync(orgId, new { methods = new[] { "passkey", " password ", "passkey" } });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var rule = await JsonAsync(put);
        Assert.Equal(["passkey", "password"], rule.GetProperty("methods").EnumerateArray().Select(e => e.GetString()));
        Assert.Empty(rule.GetProperty("tenantPins").EnumerateObject());
        Assert.Empty(rule.GetProperty("hostedDomainPins").EnumerateArray());
    }

    [Fact]
    public async Task Put_AcceptsTheOrganisationsOwnConnection_ButNotAnotherOrganisations()
    {
        var orgId = await CreateOrgAsync("own");
        var otherId = await CreateOrgAsync("other");
        var own = await CreateOidcAsync("Own", orgId);
        var foreign = await CreateOidcAsync("Foreign", otherId);

        Assert.Equal(HttpStatusCode.OK, (await PutRulesAsync(orgId, new { methods = new[] { own } })).StatusCode);
        await AssertRefusedAsync(await PutRulesAsync(orgId, new { methods = new[] { foreign } }), "unknown_method");
    }

    [Fact]
    public async Task Put_Refuses_ARuleTooLargeToStore_AndKeepsTheStoredOne()
    {
        var orgId = await CreateOrgAsync("rules-too-large");
        var own = await CreateOidcAsync("Own", orgId);
        Assert.Equal(HttpStatusCode.OK, (await PutRulesAsync(orgId, new { methods = new[] { "password" } })).StatusCode);

        var tenants = Enumerable.Range(0, 1000).Select(_ => Guid.NewGuid().ToString()).ToArray();
        await AssertRefusedAsync(await PutRulesAsync(orgId, new
        {
            methods = new[] { own },
            tenantPins = new Dictionary<string, string[]> { [own] = tenants },
        }), "sign_in_rules_too_large");

        var stored = await JsonAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}/sign-in-rules", null));
        Assert.Equal("password", Assert.Single(stored.GetProperty("methods").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Put_Refuses_AnEmptyMethods()
    {
        var orgId = await CreateOrgAsync("empty");
        await AssertRefusedAsync(await PutRulesAsync(orgId, new { methods = Array.Empty<string>() }), "methods_required");
        await AssertRefusedAsync(await PutRulesAsync(orgId, new { methods = new[] { "  " } }), "methods_required");
        await AssertRefusedAsync(await PutRulesAsync(orgId, new { }), "methods_required");
    }

    /// <summary>A sign-in through it carries another mark than the id, so a rule naming it would refuse everyone.</summary>
    [Theory]
    [InlineData("PassKey")]
    [InlineData("Password")]
    public async Task AConnectionWhoseIdIsABuiltInMethodsInAnotherCase_IsNeitherAcceptedNorOffered(string id)
    {
        var orgId = await CreateOrgAsync("seeded");
        await _factory.Services.GetRequiredService<IOidcProviderStore>().UpsertAsync(new OidcProviderConfig
        {
            ConnectionId = id, ConnectionName = "Seeded", MetadataLocation = "https://idp.test/.well-known/openid-configuration",
            ClientId = "c", ClientSecret = "s", RedirectUrl = "https://test.authagonal.local/oidc/callback",
        });

        await AssertRefusedAsync(await PutRulesAsync(orgId, new { methods = new[] { id } }), "unknown_method");

        var offered = await _factory.Services.GetRequiredService<SignInRuleService>().DescribeAllowedMethodsAsync(
            SignInRuleMatch.From(orgId, new OrganizationSignInRules { Methods = [id] }, new HashSet<string>()));
        Assert.DoesNotContain(offered, o => o.Type == SignInMethodOption.Oidc);
    }

    [Fact]
    public async Task Put_Refuses_AnUnknownMethod()
    {
        var orgId = await CreateOrgAsync("unknown");
        await AssertRefusedAsync(await PutRulesAsync(orgId, new { methods = new[] { "password", "no-such-connection" } }), "unknown_method");
    }

    [Fact]
    public async Task Put_Refuses_APinOnAConnectionNotInMethods()
    {
        var orgId = await CreateOrgAsync("pinout");
        var conn = await CreateOidcAsync("A");
        var other = await CreateOidcAsync("B");
        await AssertRefusedAsync(await PutRulesAsync(orgId, new
        {
            methods = new[] { "password", conn },
            tenantPins = new Dictionary<string, string[]> { [other] = ["t1"] },
        }), "invalid_pin");
        await AssertRefusedAsync(await PutRulesAsync(orgId, new
        {
            methods = new[] { "password", conn },
            hostedDomainPins = new[] { other },
        }), "invalid_pin");
    }

    [Fact]
    public async Task Put_Refuses_APinOnAConnectionThatIsNotOidc()
    {
        var orgId = await CreateOrgAsync("pinsaml");
        var saml = (await JsonAsync(await AdminAsync(HttpMethod.Post, "/api/v1/saml/connections", new
        {
            connectionName = "Okta",
            entityId = "https://okta.test/saml",
            metadataLocation = "https://okta.test/metadata",
        }))).GetProperty("connectionId").GetString()!;

        Assert.Equal(HttpStatusCode.OK, (await PutRulesAsync(orgId, new { methods = new[] { saml } })).StatusCode);
        await AssertRefusedAsync(await PutRulesAsync(orgId, new
        {
            methods = new[] { saml },
            tenantPins = new Dictionary<string, string[]> { [saml] = ["t1"] },
        }), "invalid_pin");
        await AssertRefusedAsync(await PutRulesAsync(orgId, new
        {
            methods = new[] { "password" },
            tenantPins = new Dictionary<string, string[]> { ["password"] = ["t1"] },
        }), "invalid_pin");
    }

    [Fact]
    public async Task Put_Refuses_AnEmptyTenantId()
    {
        var orgId = await CreateOrgAsync("emptytid");
        var conn = await CreateOidcAsync("A");
        await AssertRefusedAsync(await PutRulesAsync(orgId, new
        {
            methods = new[] { conn },
            tenantPins = new Dictionary<string, string[]> { [conn] = ["t1", " "] },
        }), "invalid_tenant_id");
    }

    [Fact]
    public async Task ARefusedPut_ChangesNothing_AndLeavesNoAuditRow()
    {
        var orgId = await CreateOrgAsync("refused");
        Assert.Equal(HttpStatusCode.OK, (await PutRulesAsync(orgId, new { methods = new[] { "password" } })).StatusCode);
        var before = _factory.AuditLog.Entries.Count;

        await AssertRefusedAsync(await PutRulesAsync(orgId, new { methods = new[] { "nope" } }), "unknown_method");

        Assert.Equal(before, _factory.AuditLog.Entries.Count);
        var rule = await JsonAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}/sign-in-rules"));
        Assert.Equal(["password"], rule.GetProperty("methods").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Put_Replaces_AndDeleteClears_AndDeleteIsIdempotent()
    {
        var orgId = await CreateOrgAsync("replace");
        await PutRulesAsync(orgId, new { methods = new[] { "password" } });
        await PutRulesAsync(orgId, new { methods = new[] { "passkey" } });
        var rule = await JsonAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}/sign-in-rules"));
        Assert.Equal(["passkey"], rule.GetProperty("methods").EnumerateArray().Select(e => e.GetString()));

        Assert.Equal(HttpStatusCode.NoContent, (await AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/{orgId}/sign-in-rules")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}/sign-in-rules")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/{orgId}/sign-in-rules")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AdminAsync(HttpMethod.Delete, "/api/v1/organizations/org_missing/sign-in-rules")).StatusCode);
    }

    [Fact]
    public async Task AnOrganisationUpdate_LeavesTheRuleAlone()
    {
        var orgId = await CreateOrgAsync("keep");
        await PutRulesAsync(orgId, new { methods = new[] { "password" } });
        var update = await AdminAsync(HttpMethod.Put, $"/api/v1/organizations/{orgId}", new { name = "Renamed" });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}/sign-in-rules")).StatusCode);
    }

    [Fact]
    public async Task EveryRuleWrite_LeavesAnAttributedAuditRow()
    {
        var orgId = await CreateOrgAsync("audited");
        await PutRulesAsync(orgId, new { methods = new[] { "password", "passkey" } });
        await AdminAsync(HttpMethod.Delete, $"/api/v1/organizations/{orgId}/sign-in-rules");

        var set = Assert.Single(_factory.AuditLog.Entries, e => e.Action == "organization.sign_in_rules_set");
        Assert.False(string.IsNullOrWhiteSpace(set.Actor));
        Assert.Equal("organization", set.EntityType);
        Assert.Equal(orgId, set.EntityId);
        Assert.Contains("password", set.Detail);

        var cleared = Assert.Single(_factory.AuditLog.Entries, e => e.Action == "organization.sign_in_rules_cleared");
        Assert.Equal(orgId, cleared.EntityId);
        Assert.False(string.IsNullOrWhiteSpace(cleared.Actor));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task TheRoutes_AreClosedToAnonymousCallers(string method)
    {
        var response = await _client.SendAsync(Build(new HttpMethod(method), "/api/v1/organizations/some-org/sign-in-rules", null, new { methods = new[] { "password" } }));
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, $"got {response.StatusCode}");
    }

    // ----- verified domains (D-10) ---------------------------------------------------

    private static async Task<JsonElement> DomainOfAsync(HttpResponseMessage orgResponse, string domain) =>
        (await JsonAsync(orgResponse)).GetProperty("domains").EnumerateArray().Single(d => d.GetProperty("domain").GetString() == domain);

    [Fact]
    public async Task AddDomain_WithVerifiedTrue_RecordsItVerifiedWithNoDnsProof()
    {
        var orgId = await CreateOrgAsync("vdom");
        var add = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains", new { domain = "Acme-Verified.example", verified = true });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        Assert.True((await JsonAsync(add)).GetProperty("verified").GetBoolean());

        var domain = await DomainOfAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}"), "acme-verified.example");
        Assert.True(domain.GetProperty("verified").GetBoolean());
        Assert.Contains(_factory.AuditLog.Entries, e => e.Action == "organization.domain_added" && e.EntityId == orgId && e.Detail!.Contains("verified=true"));
    }

    [Fact]
    public async Task AddDomain_WithoutTheFlag_StaysUnverified_AndAnExistingClaimIsStill409()
    {
        var orgId = await CreateOrgAsync("udom");
        var add = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains", new { domain = "plain.example" });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        Assert.False((await JsonAsync(add)).GetProperty("verified").GetBoolean());

        var again = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains", new { domain = "plain.example", verified = false });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("domain_exists", (await JsonAsync(again)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task AddDomain_WithVerifiedTrue_StampsAnExistingUnverifiedClaim_AndIsIdempotent()
    {
        var orgId = await CreateOrgAsync("stamp");
        await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains", new { domain = "stamp.example" });

        var first = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains", new { domain = "stamp.example", verified = true });
        Assert.True(first.IsSuccessStatusCode, $"got {first.StatusCode}");
        Assert.True((await JsonAsync(first)).GetProperty("verified").GetBoolean());
        var stamp = (await DomainOfAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}"), "stamp.example")).GetProperty("verifiedAt").GetString();
        Assert.NotNull(stamp);

        var second = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/domains", new { domain = "stamp.example", verified = true });
        Assert.True(second.IsSuccessStatusCode, $"got {second.StatusCode}");
        var after = (await DomainOfAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{orgId}"), "stamp.example")).GetProperty("verifiedAt").GetString();
        Assert.Equal(stamp, after);
    }

    [Fact]
    public async Task AddDomain_WithVerifiedTrue_IsStillRefusedForAnotherOrganisationsDomain()
    {
        var first = await CreateOrgAsync("holder");
        var second = await CreateOrgAsync("taker");
        await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{first}/domains", new { domain = "held.example" });

        var response = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{second}/domains", new { domain = "held.example", verified = true });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("domain_taken", (await JsonAsync(response)).GetProperty("error").GetString());
        var org = await JsonAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/organizations/{second}"));
        Assert.Empty(org.GetProperty("domains").EnumerateArray());
    }

    // ----- registration domains (D-9) ------------------------------------------------

    [Fact]
    public async Task OidcConnection_RegistrationDomains_AreStored_Normalised_AndShownOnGet()
    {
        var id = await CreateOidcAsync("Reg", registrationDomains: ["Northfield.edu", "northfield.edu.au", "NORTHFIELD.edu"]);
        var get = await JsonAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/oidc/connections/{id}"));
        Assert.Equal(["northfield.edu", "northfield.edu.au"], get.GetProperty("registrationDomains").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task ConnectionWithNoRegistrationDomains_ShowsAnEmptyList()
    {
        var id = await CreateOidcAsync("Bare");
        var get = await JsonAsync(await AdminAsync(HttpMethod.Get, $"/api/v1/oidc/connections/{id}"));
        Assert.Empty(get.GetProperty("registrationDomains").EnumerateArray());
    }

    [Fact]
    public async Task SamlConnection_RegistrationDomains_CreateUpdateAndKeep()
    {
        var created = await AdminAsync(HttpMethod.Post, "/api/v1/saml/connections", new
        {
            connectionName = "Okta",
            entityId = "https://okta.test/saml",
            metadataLocation = "https://okta.test/metadata",
            registrationDomains = new[] { "okta.edu" },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await JsonAsync(created)).GetProperty("connectionId").GetString()!;

        var updated = await AdminAsync(HttpMethod.Put, $"/api/v1/saml/connections/{id}", new { registrationDomains = new[] { "a.edu", "b.edu" } });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal(["a.edu", "b.edu"], (await JsonAsync(updated)).GetProperty("registrationDomains").EnumerateArray().Select(e => e.GetString()));

        // An update that does not mention them leaves them.
        var jit = await AdminAsync(HttpMethod.Put, $"/api/v1/saml/connections/{id}", new { jitProvisioningEnabled = true });
        Assert.Equal(["a.edu", "b.edu"], (await JsonAsync(jit)).GetProperty("registrationDomains").EnumerateArray().Select(e => e.GetString()));

        // An empty list clears them.
        var cleared = await AdminAsync(HttpMethod.Put, $"/api/v1/saml/connections/{id}", new { registrationDomains = Array.Empty<string>() });
        Assert.Empty((await JsonAsync(cleared)).GetProperty("registrationDomains").EnumerateArray());
    }

    [Fact]
    public async Task RegistrationDomains_AreNotWrittenToTheTenantSsoDomainIndex()
    {
        var id = await CreateOidcAsync("NoIndex", registrationDomains: ["reg-only.edu"]);
        var domains = await JsonAsync(await AdminAsync(HttpMethod.Get, "/api/v1/sso/domains"));
        Assert.DoesNotContain("reg-only.edu", domains.GetRawText());
        Assert.NotNull(id);
    }

    [Theory]
    [InlineData("not a domain")]
    [InlineData("nodot")]
    [InlineData("a..b.edu")]
    [InlineData("")]
    public async Task RegistrationDomains_Refuse_AnInvalidDomain(string bad)
    {
        var response = await AdminAsync(HttpMethod.Post, "/api/v1/oidc/connections", new
        {
            connectionName = "Bad",
            metadataLocation = "https://idp.test/.well-known/openid-configuration",
            clientId = "bad",
            clientSecret = "secret",
            redirectUrl = "https://test.authagonal.local/oidc/callback",
            registrationDomains = new[] { bad },
        });
        await AssertRefusedAsync(response, "invalid_domain");
    }

    [Fact]
    public async Task RegistrationDomains_AreRefusedOnAnOrganisationsOwnConnection()
    {
        var orgId = await CreateOrgAsync("scoped");

        var create = await AdminAsync(HttpMethod.Post, "/api/v1/oidc/connections", new
        {
            connectionName = "Scoped",
            metadataLocation = "https://idp.test/.well-known/openid-configuration",
            clientId = "scoped",
            clientSecret = "secret",
            redirectUrl = "https://test.authagonal.local/oidc/callback",
            organizationId = orgId,
            registrationDomains = new[] { "scoped.edu" },
        });
        await AssertRefusedAsync(create, "invalid_request");

        // An organisation's own connection with none is fine, and cannot be given any afterwards.
        var saml = await AdminAsync(HttpMethod.Post, "/api/v1/saml/connections", new
        {
            connectionName = "Okta",
            entityId = "https://okta.test/saml2",
            metadataLocation = "https://okta.test/metadata",
            organizationId = orgId,
        });
        Assert.Equal(HttpStatusCode.Created, saml.StatusCode);
        var samlId = (await JsonAsync(saml)).GetProperty("connectionId").GetString()!;
        await AssertRefusedAsync(
            await AdminAsync(HttpMethod.Put, $"/api/v1/saml/connections/{samlId}", new { registrationDomains = new[] { "x.edu" } }),
            "invalid_request");
    }

    [Fact]
    public async Task ATenantConnectionWithRegistrationDomains_CannotBeMovedIntoAnOrganisation()
    {
        var orgId = await CreateOrgAsync("movein");
        var created = await AdminAsync(HttpMethod.Post, "/api/v1/saml/connections", new
        {
            connectionName = "Okta",
            entityId = "https://okta.test/saml3",
            metadataLocation = "https://okta.test/metadata",
            registrationDomains = new[] { "tenant.edu" },
        });
        var id = (await JsonAsync(created)).GetProperty("connectionId").GetString()!;

        await AssertRefusedAsync(
            await AdminAsync(HttpMethod.Put, $"/api/v1/saml/connections/{id}", new { organizationId = orgId }),
            "invalid_request");

        // Clearing the domains in the same call lets the move through.
        var moved = await AdminAsync(HttpMethod.Put, $"/api/v1/saml/connections/{id}", new { organizationId = orgId, registrationDomains = Array.Empty<string>() });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
    }
}

/// <summary>
/// The same PUT over the whole host with connection stores that refuse, as Azure Tables does, a key holding
/// <c>/</c>, <c>\</c>, <c>#</c>, <c>?</c> or a control character, where the in-memory stores accept anything.
/// </summary>
public sealed class OrganizationSignInRulesKeyShapeTests
{
    public class RefusingKeys<T> : DispatchProxy where T : class
    {
        private T _inner = null!;

        public static T Over(T inner)
        {
            var proxy = Create<T, RefusingKeys<T>>();
            ((RefusingKeys<T>)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (args is [string key, ..] && key.Any(c => c is '/' or '\\' or '#' or '?' || char.IsControl(c)))
                throw new InvalidOperationException("The key holds a character a stored key cannot.");
            return method!.Invoke(_inner, args);
        }
    }

    [Theory]
    [InlineData("https://accounts.google.com")]
    [InlineData("a\\b")]
    [InlineData("a#b")]
    [InlineData("a?b")]
    [InlineData("a\tb")]
    [InlineData("a\u007fb")]
    public async Task AMethodNoStoredKeyCanHold_IsAnUnknownMethod(string method)
    {
        await using var factory = new AuthagonalTestFactory
        {
            AfterAuthagonalCore = services =>
            {
                services.AddSingleton(RefusingKeys<IOidcProviderStore>.Over(new InMemoryOidcProviderStore()));
                services.AddSingleton(RefusingKeys<ISamlProviderStore>.Over(new InMemorySamlProviderStore()));
            },
        };
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.GetAdminTokenAsync(client));

        var created = await client.PostAsJsonAsync("/api/v1/organizations", new { slug = "keys", name = "Keys" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var orgId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        var put = await client.PutAsJsonAsync(
            $"/api/v1/organizations/{orgId}/sign-in-rules", new { methods = new[] { "password", method } });

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        Assert.Equal("unknown_method", (await put.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    }
}
