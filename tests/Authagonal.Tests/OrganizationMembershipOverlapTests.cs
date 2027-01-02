using System.Collections.Specialized;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Xml;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// A change to an organisation's members that another request overlaps: the other one is made at the exact
/// membership store call, and what it did stands.
/// </summary>
public abstract class OrganizationMembershipOverlapScenarios : IAsyncLifetime
{
    private protected const string Acme = "org-acme";
    private const string Users = "/scim/v2/Users";

    private protected readonly AuthagonalTestFactory _factory = new();
    private protected readonly OidcMockHandler _idp = new() { Subject = "upstream-ada" };
    private IOrganizationMembershipStore _memberships = null!;
    private HttpClient _directory = null!;
    private protected HttpClient _admin = null!;

    // Called for every membership store call the server makes, before the store is called.
    private Action<string, object?[]>? _before;

    /// <summary>The membership store under the server.</summary>
    protected virtual Task<IOrganizationMembershipStore> MembershipsAsync(AuthagonalTestFactory factory) =>
        Task.FromResult<IOrganizationMembershipStore>(factory.OrganizationMembershipStore);

    public async Task InitializeAsync()
    {
        _memberships = await MembershipsAsync(_factory);
        var hooked = Intercept<IOrganizationMembershipStore>.Around(_memberships, (method, args, call) =>
        {
            _before?.Invoke(method.Name, args);
            return call();
        });
        _factory.OverrideStores = services => services.AddSingleton(hooked);
        _factory.OidcHttpHandler = _idp;

        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _directory = Bearer((await _factory.SeedScimClientAsync("directory-acme", Acme, organizationScoped: true)).RawToken);
        _admin = Bearer(await _factory.GetAdminTokenAsync(client));
    }

    public virtual Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    /// <summary>In Acme's domain with people in it joining by themselves, or outside it.</summary>
    public static TheoryData<bool> BothWaysARemovalIsKept => new() { true, false };

    [Theory]
    [MemberData(nameof(BothWaysARemovalIsKept))]
    public async Task ARemovalMadeAsADirectoryDeleteWritesItsRow_StaysRemoved(bool inDomain)
    {
        var id = await DirectoryCreatesAsync(inDomain);
        WhenAboutTo(IsTheRemovedRow, () => AdminRemovesAsync(id));

        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);

        await AssertGoneAsync(id);
    }

    [Theory]
    [MemberData(nameof(BothWaysARemovalIsKept))]
    public async Task ARemovalMadeBeforeADirectoryDeleteReadsTheRowToWrite_StaysRemoved(bool inDomain)
    {
        var id = await DirectoryCreatesAsync(inDomain);
        // The DELETE reads the row to find the member, to note an invitation, and then to write over it.
        var reads = 0;
        WhenAboutTo((method, _) => method == "GetAsync" && ++reads == 3, () => AdminRemovesAsync(id));

        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);

        await AssertGoneAsync(id);
    }

    [Theory]
    [MemberData(nameof(BothWaysARemovalIsKept))]
    public async Task ASuspensionMadeAsADirectoryDeleteWritesItsRow_IsReadAndTheDeleteStillRemoves(bool inDomain)
    {
        var id = await DirectoryCreatesAsync(inDomain);
        WhenAboutTo(IsTheRemovedRow, () => OkAsync(_admin.PutAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members/{id}", new { status = MembershipStatus.Suspended })));

        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);

        Assert.Equal(MembershipStatus.Removed, (await _memberships.GetAsync(Acme, id))!.Status);
    }

    [Theory]
    [InlineData(MembershipStatus.Active)]
    [InlineData(MembershipStatus.Invited)]
    public async Task AnOrganizationDeletedAsAnAdministratorAddsAMember_LeavesNoMembershipOfIt(string status)
    {
        await SeedOrganizationAsync();
        var id = (await _factory.SeedTestUserAsync("bob@elsewhere.test")).Id;
        WhenAboutTo(IsAWrittenRow, DeleteOrganizationAsync);

        await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/{Acme}/members", new { userId = id, status }),
            HttpStatusCode.NotFound);

        await AssertGoneAsync(id);
        Assert.NotEqual(Acme, (await _factory.UserStore.GetAsync(id))!.OrganizationId);
    }

    [Fact]
    public async Task AnOrganizationDeletedAsItsDirectoryCreatesSomebody_LeavesNeitherThemNorAMembership()
    {
        await SeedOrganizationAsync();
        string? made = null;
        WhenAboutTo((method, args) =>
        {
            if (!IsAWrittenRow(method, args))
                return false;
            made = args.OfType<OrganizationMembership>().Last().UserId;
            return true;
        }, DeleteOrganizationAsync);

        await OkAsync(_directory.PostAsJsonAsync(Users, Person("ada@acme.test")), HttpStatusCode.NotFound);

        await AssertGoneAsync(made!);
        Assert.Null(await _factory.UserStore.FindByEmailAsync("ada@acme.test"));
    }

    [Fact]
    public async Task AnOrganizationDeletedAsItsDirectoryTakesUpAnAccount_LeavesNoMembershipOfIt()
    {
        await SeedOrganizationAsync();
        var id = (await _factory.SeedTestUserAsync("eve@acme.test")).Id;
        WhenAboutTo(IsAWrittenRow, DeleteOrganizationAsync);

        await OkAsync(_directory.PostAsJsonAsync(Users, Person("eve@acme.test")), HttpStatusCode.NotFound);

        await AssertGoneAsync(id);
        Assert.NotNull(await _factory.UserStore.GetAsync(id));
    }

    [Fact]
    public async Task AnOrganizationDeletedAsSomebodyIsInvitedIntoIt_LeavesNeitherThemNorAMembership()
    {
        await SeedOrganizationAsync();
        string? made = null;
        WhenAboutTo((method, args) =>
        {
            if (!IsAWrittenRow(method, args))
                return false;
            made = args.OfType<OrganizationMembership>().Last().UserId;
            return true;
        }, DeleteOrganizationAsync);

        var refused = await OkAsync(_admin.PostAsJsonAsync(
            "/api/v1/profile/invite", new { email = "ivy@acme.test", organizationId = Acme }), HttpStatusCode.NotFound);

        Assert.Equal("organization_not_found", refused.GetProperty("error").GetString());
        await AssertGoneAsync(made!);
        Assert.Null(await _factory.UserStore.FindByEmailAsync("ivy@acme.test"));
    }

    [Fact]
    public async Task AnOrganizationDeletedAsAClientsOwnDirectoryCreatesSomebodyInIt_LeavesNoMembershipOfIt()
    {
        await SeedOrganizationAsync();
        var directory = Bearer((await _factory.SeedScimClientAsync("hr-acme", Acme)).RawToken);
        WhenAboutTo(IsAWrittenRow, DeleteOrganizationAsync);

        var created = await OkAsync(directory.PostAsJsonAsync(Users, Person("ada@acme.test")), HttpStatusCode.Created);

        var id = created.GetProperty("id").GetString()!;
        await AssertGoneAsync(id);
        Assert.NotEqual(Acme, (await _factory.UserStore.GetAsync(id))!.OrganizationId);
    }

    [Fact]
    public async Task AnOrganizationDeletedAsSigningInJoinsSomebodyToIt_RefusesTheSignInAndLeavesNoMembershipOfIt()
    {
        await SeedOrganizationAsync();
        var id = (await _factory.SeedTestUserAsync("bob@acme.test")).Id;
        var browser = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await OkAsync(browser.PostAsJsonAsync("/api/auth/login", new { email = "bob@acme.test", password = "Test1234!" }));
        WhenAboutTo(IsAWrittenRow, DeleteOrganizationAsync);

        var answer = await AuthorizeAsync(browser, "&organization=acme");

        Assert.Equal("access_denied", answer["error"]);
        Assert.Equal("The requested organization does not exist or is not available to this client.",
            answer["error_description"]);
        await AssertGoneAsync(id);
    }

    [Fact]
    public async Task AnOrganizationDeletedAsTheBackfillAddsSomebodyToIt_LeavesNoMembershipOfIt()
    {
        await SeedOrganizationAsync();
        var account = await _factory.SeedTestUserAsync("bob@elsewhere.test");
        account.OrganizationId = "Acme";
        await _factory.UserStore.UpdateAsync(account);
        WhenAboutTo(IsAWrittenRow, DeleteOrganizationAsync);

        var result = await OkAsync(_admin.PostAsJsonAsync("/api/v1/organizations/backfill", new { dryRun = false }));

        Assert.Equal(0, result.GetProperty("membershipsCreated").GetInt32());
        await AssertGoneAsync(account.Id);
        // The legacy value it was being migrated from is still on the account.
        Assert.Equal("Acme", (await _factory.UserStore.GetAsync(account.Id))!.OrganizationId);
    }

    private protected static async Task<NameValueCollection> AuthorizeAsync(HttpClient browser, string extra)
    {
        var response = await browser.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&response_type=code"
            + "&redirect_uri=https%3A%2F%2Fapp.test%2Fcallback&scope=openid&state=xyz"
            + "&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256" + extra);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.StartsWith("https://app.test/callback", location);
        return HttpUtility.ParseQueryString(new Uri(location).Query);
    }

    private protected static bool IsAWrittenRow(string method, object?[] args) =>
        method is "UpsertAsync" or "ReplaceIfUnchangedAsync";

    private protected Task DeleteOrganizationAsync() => OkAsync(
        _admin.DeleteAsync($"/api/v1/organizations/{Acme}"), HttpStatusCode.NoContent);

    private static object Person(string email) => new
    {
        userName = email,
        emails = new[] { new { value = email, type = "work" } },
        active = true,
    };

    private static bool IsTheRemovedRow(string method, object?[] args) =>
        method is "UpsertAsync" or "ReplaceIfUnchangedAsync"
        && args.OfType<OrganizationMembership>().Last().Status == MembershipStatus.Removed;

    /// <summary>Makes another request, once, as the server is about to make the call <paramref name="at"/> picks.</summary>
    private protected void WhenAboutTo(Func<string, object?[], bool> at, Func<Task> request)
    {
        var made = false;
        _before = (method, args) =>
        {
            if (made || !at(method, args))
                return;
            made = true;
            _before = null;
            Task.Run(request).GetAwaiter().GetResult();
        };
    }

    private Task AdminRemovesAsync(string id) => OkAsync(
        _admin.DeleteAsync($"/api/v1/organizations/{Acme}/members/{id}"), HttpStatusCode.NoContent);

    private protected Task<OrganizationMembership?> MembershipOfAcmeAsync(string id) => _memberships.GetAsync(Acme, id);

    private protected async Task AssertGoneAsync(string id)
    {
        // The other request was made: a test whose hook never ran has shown nothing.
        Assert.Null(_before);
        Assert.Null(await _memberships.GetAsync(Acme, id));
        Assert.DoesNotContain(await _memberships.ListByUserAsync(id), m => m.OrganizationId == Acme);
    }

    private async Task<string> DirectoryCreatesAsync(bool inDomain)
    {
        await SeedOrganizationAsync();
        var email = inDomain ? "ada@acme.test" : "ada@elsewhere.test";
        var created = await OkAsync(_directory.PostAsJsonAsync(Users, new
        {
            userName = "ada@acme.test",
            emails = new[] { new { value = email, type = "work" } },
            active = true,
        }), HttpStatusCode.Created);
        return created.GetProperty("id").GetString()!;
    }

    private protected Task SeedOrganizationAsync() => _factory.OrganizationStore.UpsertAsync(new Organization
    {
        Id = Acme,
        Slug = "acme",
        DisplayName = "Acme",
        CreatedAt = DateTimeOffset.UtcNow,
        AllowAutoMembership = true,
        Domains = [new OrganizationDomain { Domain = "acme.test", VerifiedAt = DateTimeOffset.UtcNow }],
    });

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private protected static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected,
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery} -> {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }
}

public sealed class OrganizationMembershipOverlapTests : OrganizationMembershipOverlapScenarios;

public abstract class SqlOrganizationMembershipOverlapScenarios : OrganizationMembershipOverlapScenarios
{
    private SqlDataSource _source = null!;

    protected abstract SqlDataSource Source();

    protected override async Task<IOrganizationMembershipStore> MembershipsAsync(AuthagonalTestFactory factory)
    {
        _source = Source();
        var prefix = $"Ov{Guid.NewGuid():N}"[..12];
        var tables = await _source.EnsureTablesAsync([prefix + "Members", prefix + "ByUser"]);
        return new SqlOrganizationMembershipStore(tables[prefix + "Members"], tables[prefix + "ByUser"], EnvPartitioner.Live);
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _source.DisposeAsync();
    }
}

public sealed class SqliteOrganizationMembershipOverlapTests : SqlOrganizationMembershipOverlapScenarios
{
    protected override SqlDataSource Source() => SqlTestSource.Sqlite();
}

[Collection("Postgres")]
public sealed class PostgresOrganizationMembershipOverlapTests(PostgresFixture postgres)
    : SqlOrganizationMembershipOverlapScenarios
{
    protected override SqlDataSource Source() => SqlTestSource.Postgres(postgres.ConnectionString);
}

[Collection("Dynamo")]
public sealed class DynamoOrganizationMembershipOverlapTests(DynamoFixture dynamo) : OrganizationMembershipOverlapScenarios
{
    protected override async Task<IOrganizationMembershipStore> MembershipsAsync(AuthagonalTestFactory factory)
    {
        var db = dynamo.CreateClient();
        var prefix = $"ov{Guid.NewGuid():N}"[..16];
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name);
            return new DynamoTable(db, prefix + name);
        }

        return new DynamoOrganizationMembershipStore(await T("Members"), await T("ByUser"), EnvPartitioner.Live);
    }
}

[Collection("Azurite")]
public sealed class AzureOrganizationMembershipOverlapTests(AzuriteFixture azurite) : OrganizationMembershipOverlapScenarios
{
    private const string SpEntityId = "https://sp.test/overlap";

    protected override Task<IOrganizationMembershipStore> MembershipsAsync(AuthagonalTestFactory factory)
    {
        var cs = azurite.ConnectionString;
        // Sign-in through a connection keeps its state in a table.
        factory.AzuriteConnectionString = cs;
        var prefix = $"ov{Guid.NewGuid():N}"[..16];
        return Task.FromResult<IOrganizationMembershipStore>(new TableOrganizationMembershipStore(
            AzureStores.Table(cs, prefix + "Members"), AzureStores.Table(cs, prefix + "ByUser"), EnvPartitioner.Live));
    }

    // A connection's sign-in needs the table its state is kept in, so these run here only.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnOrganizationDeletedAsItsConnectionSignsSomebodyIn_RefusesAtAuthorizeAndKeepsNoMembership(
        string protocol)
    {
        await SeedOrganizationAsync();
        var connection = await ConnectionAsync(protocol);
        string? made = null;
        WhenAboutTo((method, args) =>
        {
            if (!IsAWrittenRow(method, args))
                return false;
            made = args.OfType<OrganizationMembership>().Last().UserId;
            return true;
        }, DeleteOrganizationAsync);

        var browser = await SignInThroughAsync(protocol, connection, "ada@acme.test");

        await AssertGoneAsync(made!);
        Assert.Equal(made, await SignedInAsAsync(browser));
        await AssertRefusedForItsConnectionAsync(browser);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AConnectionOfAnOrganizationAlreadyDeleted_RefusesAtAuthorizeAndKeepsNoMembership(string protocol)
    {
        await SeedOrganizationAsync();
        var connection = await ConnectionAsync(protocol);
        await DeleteOrganizationAsync();

        var browser = await SignInThroughAsync(protocol, connection, "ada@acme.test");

        await AssertGoneAsync(await SignedInAsAsync(browser));
        await AssertRefusedForItsConnectionAsync(browser);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AConnectionOfADeletedOrganization_AnswersSomebodyStillHoldingARowOfItTheSame(string protocol)
    {
        await SeedOrganizationAsync();
        var connection = await ConnectionAsync(protocol);
        var id = await SignedInAsAsync(await SignInThroughAsync(protocol, connection, "ada@acme.test"));
        // The record alone goes, which leaves the row as one written after a deletion's last look at its members.
        await _factory.OrganizationStore.DeleteAsync(Acme);

        var browser = await SignInThroughAsync(protocol, connection, "ada@acme.test");

        await AssertRefusedForItsConnectionAsync(browser);
        // A row from before is not this sign-in's to take.
        Assert.NotNull(await MembershipOfAcmeAsync(id));
    }

    private static async Task<string> SignedInAsAsync(HttpClient browser) =>
        (await OkAsync(browser.GetAsync("/api/auth/session"))).GetProperty("userId").GetString()!;

    private static async Task AssertRefusedForItsConnectionAsync(HttpClient browser)
    {
        var answer = await AuthorizeAsync(browser, "");
        Assert.Equal("access_denied", answer["error"]);
        Assert.Equal("The organization this session was authenticated for is no longer available.",
            answer["error_description"]);
    }

    // A connection of Acme's own.
    private async Task<string> ConnectionAsync(string protocol)
    {
        object body = protocol == "oidc"
            ? new
            {
                connectionName = "c",
                metadataLocation = $"{_idp.Issuer}/.well-known/openid-configuration",
                clientId = "test-oidc-client",
                clientSecret = "test-oidc-secret",
                redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                organizationId = Acme,
                jitProvisioningEnabled = true,
            }
            : new
            {
                connectionName = "s",
                entityId = SpEntityId,
                metadataXml = SamlTestHelper.BuildIdpMetadata(),
                organizationId = Acme,
                jitProvisioningEnabled = true,
            };
        var created = await _admin.PostAsJsonAsync($"/api/v1/{protocol}/connections", body);
        var text = await created.Content.ReadAsStringAsync();
        Assert.True(created.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.GetProperty("connectionId").GetString()!;
    }

    private async Task<HttpClient> SignInThroughAsync(string protocol, string connection, string email)
    {
        var browser = _factory.CreateClient(new() { AllowAutoRedirect = false });
        HttpResponseMessage callback;
        if (protocol == "oidc")
        {
            _idp.Email = email;
            var login = await browser.GetAsync($"/oidc/{connection}/login?returnUrl=/");
            var query = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
            _idp.Nonce = query["nonce"]!;
            callback = await browser.GetAsync($"/oidc/callback?code=c&state={Uri.EscapeDataString(query["state"]!)}");
        }
        else
        {
            var start = await browser.GetAsync($"/saml/{connection}/login");
            var query = HttpUtility.ParseQueryString(new Uri(start.Headers.Location!.ToString()).Query);
            using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(deflate, Encoding.UTF8);
            var request = new XmlDocument();
            request.LoadXml(await reader.ReadToEndAsync());
            var response = SamlTestHelper.BuildSignedResponse(
                $"{AuthagonalTestFactory.TestIssuer}/saml/{connection}/acs", SpEntityId, "saml-subject",
                inResponseTo: request.DocumentElement!.GetAttribute("ID"), email: email);
            callback = await browser.PostAsync($"/saml/{connection}/acs",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response }));
        }

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location!.ToString());
        return browser;
    }
}
