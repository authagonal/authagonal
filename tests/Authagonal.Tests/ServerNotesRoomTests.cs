using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// What the server notes on an account of its own accord never stops a save: an account whose custom attributes
/// are nearly as large as a store takes is adopted, removed and confirmed by a mailed link like any other, and the
/// organisations it is remembered as removed from are bounded. Run against each shipped user store, since the limit is the store's.
/// </summary>
public abstract class ServerNotesRoomScenarios : IAsyncLifetime
{
    private const string Acme = "org-acme";
    private const string Email = "person@acme.test";
    private const string Users = "/scim/v2/Users";

    // Under the 32,768 characters an Azure Table string holds, with less to spare than any of the notes needs.
    private const int NearlyFull = 32_700;

    protected readonly UserStoreSources Stores = new();
    private readonly OidcMockHandler _oidc = new() { Email = Email, Subject = "upstream-person" };
    private AuthagonalTestFactory _factory = null!;
    private Authagonal.SqlProvider.Sql.SqlDataSource _state = null!;
    private IUserStore _users = null!;
    private HttpClient _admin = null!;
    private HttpClient _directory = null!;

    protected abstract Task<IUserStore> CreateUserStoreAsync();

    public async Task InitializeAsync()
    {
        _users = await CreateUserStoreAsync();
        _state = SqlTestSource.Sqlite();
        var state = await _state.EnsureTablesAsync(["OidcState"]);
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _oidc,
            UserStoreOverride = _users,
            ConfigureServices = services =>
                services.AddSingleton<IOidcStateStore>(new SqlOidcStateStore(state["OidcState"], TimeSpan.FromMinutes(10))),
        };
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _admin = Bearer(await _factory.GetAdminTokenAsync(client));
        await OrganizationAsync(Acme);
        _directory = Bearer((await _factory.SeedScimClientAsync("directory-acme", Acme, organizationScoped: true)).RawToken);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _state.DisposeAsync();
        await Stores.DisposeAsync();
    }

    [Fact]
    public async Task ANearlyFullAccount_IsAdoptedByAConnection()
    {
        var id = await AccountAsync(Email, organization: null, confirmed: false, NearlyFull);
        var response = await _admin.PostAsJsonAsync("/api/v1/oidc/connections", new
        {
            connectionName = "c",
            metadataLocation = $"{_oidc.Issuer}/.well-known/openid-configuration",
            clientId = "test-oidc-client",
            clientSecret = "test-oidc-secret",
            redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
            allowedDomains = new[] { "acme.test" },
        });
        var created = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, created);
        var connection = JsonDocument.Parse(created).RootElement.GetProperty("connectionId").GetString()!;

        var location = await FederatedSignIn.RunAsync(_factory, _oidc, "oidc", connection, "https://sp.test/room");

        Assert.Equal("/", location);
        Assert.Null((await _users.GetAsync(id))!.PasswordHash);
        Assert.Single(await _users.GetLoginsAsync(id));
    }

    [Fact]
    public async Task ANearlyFullAccount_IsAdoptedAndRemovedByADirectory()
    {
        var id = await AccountAsync(Email, organization: null, confirmed: false, NearlyFull);

        await OkAsync(_directory.PostAsJsonAsync(Users, Resource(Email)), HttpStatusCode.Created);
        Assert.Null((await _users.GetAsync(id))!.PasswordHash);
        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);

        Assert.Null((await _users.GetAsync(id))!.OrganizationId);
    }

    [Fact]
    public async Task ANearlyFullAccount_IsRemovedByAnAdministrator()
    {
        var id = await MemberAsync(NearlyFull);

        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Acme}/members/{id}"), HttpStatusCode.NoContent);

        Assert.Null((await _users.GetAsync(id))!.OrganizationId);
        Assert.Null(await _factory.OrganizationMembershipStore.GetAsync(Acme, id));
    }

    [Fact]
    public async Task AnOrganizationWithANearlyFullMember_IsDeleted()
    {
        var id = await MemberAsync(NearlyFull);

        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Acme}"), HttpStatusCode.NoContent);

        Assert.Null(await _factory.OrganizationStore.GetAsync(Acme));
        Assert.Null((await _users.GetAsync(id))!.OrganizationId);
    }

    [Fact]
    public async Task ADirectorysNearlyFullMemberRemovedByAnAdministrator_IsRefusedToIt()
    {
        // Outside the organisation's verified domains, so only what the removal notes would let the directory back.
        var body = Resource("person@elsewhere.test");
        var id = (await OkAsync(_directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created)).GetProperty("id").GetString()!;
        var user = (await _users.GetAsync(id))!;
        user.CustomAttributes["filler"] = new string('x', NearlyFull);
        await _users.UpdateAsync(user);

        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Acme}/members/{id}"), HttpStatusCode.NoContent);

        await OkAsync(_directory.PostAsJsonAsync(Users, body), HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task ANearlyFullAccount_SetsAPasswordByAMailedLink()
    {
        const string address = "person@elsewhere.test";
        var id = await AccountAsync(address, organization: null, confirmed: false, NearlyFull);
        var client = _factory.CreateClient();
        await OkAsync(client.PostAsJsonAsync("/api/auth/forgot-password", new { email = address }), HttpStatusCode.OK);

        await OkAsync(client.PostAsJsonAsync("/api/auth/reset-password",
            new { token = MailedValue("password_reset", "p"), newPassword = "Another1234!" }), HttpStatusCode.OK);

        var after = (await _users.GetAsync(id))!;
        Assert.True(after.EmailConfirmed);
        Assert.NotEqual("set-earlier", after.PasswordHash);
        Assert.DoesNotContain(UserInviteOperations.ConfirmedByLinkAttribute, after.CustomAttributes.Keys);
    }

    [Fact]
    public async Task ANearlyFullAccount_ConfirmsItsAddressByAMailedLink()
    {
        const string address = "person@elsewhere.test";
        var client = _factory.CreateClient();
        await OkAsync(client.PostAsJsonAsync("/api/auth/register", new { email = address, password = "NewPass1234!" }),
            HttpStatusCode.Created);
        var user = (await _users.FindByEmailAsync(address))!;
        user.CustomAttributes["filler"] = new string('x', NearlyFull);
        await _users.UpdateAsync(user);

        await OkAsync(client.PostAsJsonAsync("/api/auth/confirm-email",
            new { token = MailedValue("verification", "token") }), HttpStatusCode.OK);

        var after = (await _users.GetAsync(user.Id))!;
        Assert.True(after.EmailConfirmed);
        Assert.DoesNotContain(UserInviteOperations.ConfirmedByLinkAttribute, after.CustomAttributes.Keys);
    }

    [Fact]
    public async Task TheOrganizationsSomebodyWasRemovedFrom_AreBounded_OldestDroppedFirst()
    {
        const int removals = 24;
        var id = await AccountAsync(Email, organization: null, confirmed: true, filler: 0);
        for (var i = 0; i < removals; i++)
        {
            await OrganizationAsync($"org-{i:00}");
            var user = (await _users.GetAsync(id))!;
            user.OrganizationId = $"org-{i:00}";
            await _users.UpdateAsync(user);
            _factory.OrganizationMembershipStore.With($"org-{i:00}", id, MembershipStatus.Active);
            await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/org-{i:00}/members/{id}"), HttpStatusCode.NoContent);
        }

        var noted = (await _users.GetAsync(id))!.CustomAttributes.Keys
            .Where(k => k.StartsWith(OrganizationOperations.ClearedTagAttribute, StringComparison.Ordinal))
            .Select(k => k[OrganizationOperations.ClearedTagAttribute.Length..])
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(Enumerable.Range(removals - 20, 20).Select(i => $"org-{i:00}"), noted);
        await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/org-23/members", new { userId = id }), HttpStatusCode.Created);
        Assert.Equal("org-23", (await _users.GetAsync(id))!.OrganizationId);
    }

    // -----------------------------------------------------------------------

    private string MailedValue(string type, string name) => HttpUtility.ParseQueryString(
        new Uri(_factory.EmailService.SentEmails.Last(e => e.Type == type).CallbackUrl).Query)[name]!;

    private static object Resource(string email) =>
        new { userName = "person@acme.test", emails = new[] { new { value = email, type = "work" } }, active = true };

    private async Task<string> AccountAsync(string email, string? organization, bool confirmed, int filler)
    {
        var user = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            PasswordHash = "set-earlier",
            EmailConfirmed = confirmed,
            LockoutEnabled = true,
            OrganizationId = organization,
            CustomAttributes = filler == 0 ? [] : new() { ["filler"] = new string('x', filler) },
            SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await _users.CreateAsync(user);
        return user.Id;
    }

    private async Task<string> MemberAsync(int filler)
    {
        var id = await AccountAsync(Email, Acme, confirmed: true, filler);
        _factory.OrganizationMembershipStore.With(Acme, id, MembershipStatus.Active);
        return id;
    }

    private Task OrganizationAsync(string id) =>
        _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = id,
            Slug = id,
            DisplayName = id,
            Enabled = true,
            Domains = id == Acme ? [new OrganizationDomain { Domain = "acme.test", VerifiedAt = DateTimeOffset.UtcNow }] : [],
            CreatedAt = DateTimeOffset.UtcNow,
        });

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> request, HttpStatusCode expected)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected,
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery} -> {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }
}

[Collection("Azurite")]
public sealed class AzureServerNotesRoomTests(AzuriteFixture azurite) : ServerNotesRoomScenarios
{
    protected override Task<IUserStore> CreateUserStoreAsync() => Stores.AzureAsync(azurite);
}

public sealed class SqliteServerNotesRoomTests : ServerNotesRoomScenarios
{
    protected override Task<IUserStore> CreateUserStoreAsync() => Stores.SqlAsync(SqlTestSource.Sqlite());
}

[Collection("Postgres")]
public sealed class PostgresServerNotesRoomTests(PostgresFixture postgres) : ServerNotesRoomScenarios
{
    protected override Task<IUserStore> CreateUserStoreAsync() =>
        Stores.SqlAsync(SqlTestSource.Postgres(postgres.ConnectionString));
}

[Collection("Dynamo")]
public sealed class DynamoServerNotesRoomTests(DynamoFixture dynamo) : ServerNotesRoomScenarios
{
    protected override Task<IUserStore> CreateUserStoreAsync() => Stores.DynamoAsync(dynamo);
}
