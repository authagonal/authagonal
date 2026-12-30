using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// An account a directory moves to an address nothing vouches for is whoever reads that address: an invitation sent
/// there starts it afresh, and what signed in to it before does not reach it.
/// </summary>
public sealed class OrganizationScimMovedAccountTests : IAsyncLifetime
{
    private const string Acme = "org-acme";
    private const string Domain = "acme.test";
    private const string Email = "person@acme.test";
    private const string Outside = "somebody@elsewhere.test";
    private const string Lapsed = "somebody@later.test";
    private const string Password = "Test1234!";
    private const string AcceptedRecord =
        "authagonal:server_record_no_registration_can_write:address_confirmed_by_link";

    private readonly OidcMockHandler _oidc = new() { Email = Email, Subject = "upstream-person" };
    private SqlDataSource _state = null!;
    private AuthagonalTestFactory _factory = null!;
    private HttpClient _client = null!;
    private HttpClient _directory = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _state = SqlTestSource.Sqlite();
        var state = await _state.EnsureTablesAsync(["OidcState", "SamlReplay"]);
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _oidc,
            ConfigureServices = services =>
            {
                services.AddSingleton<IOidcStateStore>(new SqlOidcStateStore(state["OidcState"], TimeSpan.FromMinutes(10)));
                services.AddSingleton<ISamlReplayCache>(new SqlSamlReplayCache(state["SamlReplay"], TimeSpan.FromMinutes(10)));
            },
        };
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        await _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = Acme,
            Slug = Acme,
            DisplayName = Acme,
            Enabled = true,
            CreatedAt = DateTimeOffset.UtcNow,
            Domains =
            [
                new OrganizationDomain { Domain = Domain, VerifiedAt = DateTimeOffset.UtcNow },
                new OrganizationDomain
                {
                    Domain = "later.test", VerifiedAt = DateTimeOffset.UtcNow, LapsedAt = DateTimeOffset.UtcNow,
                },
            ],
        });
        var (_, token) = await _factory.SeedScimClientAsync("directory-acme", Acme, organizationScoped: true);
        _directory = Bearer(token);
        _admin = Bearer(await _factory.GetAdminTokenAsync(_client));
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _state.DisposeAsync();
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAccountTheDirectoryMade_AndMovedOutside_IsNotReachedByTheConnectionThatSignedIn(string kind)
    {
        var created = await OkAsync(_directory.PostAsJsonAsync("/scim/v2/Users", new { userName = Email }), HttpStatusCode.Created);
        var userId = created.GetProperty("id").GetString()!;
        var connection = await ConnectionAsync(kind);
        Assert.Equal("/", await FederateAsync(kind, connection));
        Assert.Single(await _factory.UserStore.GetLoginsAsync(userId));

        await AssertStartsAfreshAsync(kind, connection, userId, Outside);
    }

    // The connection's account is the directory's to move only between the organization's domains, and a lapsed one
    // vouches for nothing.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAccountTheConnectionMade_AndMovedToALapsedDomain_IsNotReachedByIt(string kind)
    {
        var connection = await ConnectionAsync(kind);
        Assert.Equal("/", await FederateAsync(kind, connection));
        var userId = (await _factory.UserStore.FindByEmailAsync(Email))!.Id;
        Assert.Single(await _factory.UserStore.GetLoginsAsync(userId));
        await OkAsync(_directory.PostAsJsonAsync("/scim/v2/Users", new { userName = Email }), HttpStatusCode.Created);

        await AssertStartsAfreshAsync(kind, connection, userId, Lapsed);
    }

    // Accepted through the connection by the person at one address, and moved by the directory to another's.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnInvitationAcceptedThroughTheConnection_IsNotAcceptedForTheNextAddress(string kind)
    {
        var created = await OkAsync(_directory.PostAsJsonAsync("/scim/v2/Users", new { userName = Email }), HttpStatusCode.Created);
        var userId = created.GetProperty("id").GetString()!;
        await OkAsync(_admin.PutAsJsonAsync($"/api/v1/organizations/{Acme}/members/{userId}", new { status = "invited" }));
        var connection = await ConnectionAsync(kind);
        Assert.Equal("/", await FederateAsync(kind, connection));
        Assert.Single(await _factory.UserStore.GetLoginsAsync(userId));
        await MoveAsync(userId, "bob@partner.test");
        Assert.Equal("bob@partner.test", (await _factory.UserStore.GetAsync(userId))!.Email);
        // Still linked, and signing in asserts the address the account has left, which says nothing of the new one.
        await FederateAsync(kind, connection);

        await OkAsync(_admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null));
        Assert.Empty(await _factory.UserStore.GetLoginsAsync(userId));
        await AcceptLastInvitationAsync();
        await FederateAsync(kind, connection);

        Assert.Empty(await _factory.UserStore.GetLoginsAsync(userId));
        Assert.NotEqual(userId, (await _factory.UserStore.FindByEmailAsync(Email))?.Id);
    }

    // A sign-in through the connection is the holder of the address showing they hold it: the one that made the
    // account, and a later one alike.
    [Theory]
    [InlineData("oidc", false)]
    [InlineData("oidc", true)]
    [InlineData("saml", false)]
    [InlineData("saml", true)]
    public async Task AnAccountThatSignedInThroughTheConnection_KeepsWhatItHas_OnceItsAddressIsUnconfirmed(
        string kind, bool signsInAgain)
    {
        var connection = await ConnectionAsync(kind);
        Assert.Equal("/", await FederateAsync(kind, connection));
        var userId = (await _factory.UserStore.FindByEmailAsync(Email))!.Id;
        var user = (await _factory.UserStore.GetAsync(userId))!;
        user.EmailConfirmed = false;
        // Nothing on record, as on an account from a release that wrote no such record.
        if (signsInAgain)
            user.CustomAttributes.Remove(AcceptedRecord);
        await _factory.UserStore.UpdateAsync(user);
        if (signsInAgain)
            Assert.Equal("/", await FederateAsync(kind, connection));

        await OkAsync(_admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null));

        Assert.Single(await _factory.UserStore.GetLoginsAsync(userId));
    }

    private Task<JsonElement> AcceptLastInvitationAsync()
    {
        var url = _factory.EmailService.SentEmails.Last().CallbackUrl;
        var invitation = HttpUtility.ParseQueryString(new Uri(url).Query)["p"]!;
        return OkAsync(_client.PostAsJsonAsync("/api/auth/reset-password", new { token = invitation, newPassword = Password }));
    }

    private async Task AssertStartsAfreshAsync(string kind, string connection, string userId, string address)
    {
        await MoveAsync(userId, address);
        var moved = (await _factory.UserStore.GetAsync(userId))!;
        Assert.Equal(address, moved.Email);
        Assert.False(moved.EmailConfirmed);

        await OkAsync(_admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null));
        await AcceptLastInvitationAsync();
        await FederateAsync(kind, connection);

        Assert.Empty(await _factory.UserStore.GetLoginsAsync(userId));
        Assert.NotEqual(userId, (await _factory.UserStore.FindByEmailAsync(Email))?.Id);
    }

    // An account the connection made is not the directory's to move outside its domains, linked or not.
    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAccountTheConnectionMade_IsNotMovedOutside(string kind)
    {
        var connection = await ConnectionAsync(kind);
        Assert.Equal("/", await FederateAsync(kind, connection));
        var userId = (await _factory.UserStore.FindByEmailAsync(Email))!.Id;
        await OkAsync(_directory.PostAsJsonAsync("/scim/v2/Users", new { userName = Email }), HttpStatusCode.Created);

        await MoveAsync(userId, Outside);

        Assert.Equal(Email, (await _factory.UserStore.GetAsync(userId))!.Email);
    }

    private Task<JsonElement> MoveAsync(string userId, string address) => OkAsync(_directory.PatchAsJsonAsync(
        $"/scim/v2/Users/{userId}",
        new { Operations = new[] { new { op = "Replace", path = "userName", value = address } } }));

    private Task<string> FederateAsync(string kind, string connectionId) =>
        FederatedSignIn.RunAsync(_factory, _oidc, kind, connectionId, "https://sp.test/moved");

    private async Task<string> ConnectionAsync(string kind)
    {
        object body = kind == "saml"
            ? new
            {
                connectionName = "s",
                entityId = "https://sp.test/moved",
                metadataXml = SamlTestHelper.BuildIdpMetadata(),
                organizationId = Acme,
                allowedDomains = new[] { Domain },
                jitProvisioningEnabled = true,
            }
            : new
            {
                connectionName = "c",
                metadataLocation = $"{_oidc.Issuer}/.well-known/openid-configuration",
                clientId = "test-oidc-client",
                clientSecret = "test-oidc-secret",
                redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                organizationId = Acme,
                allowedDomains = new[] { Domain },
                jitProvisioningEnabled = true,
            };
        var made = await OkAsync(_admin.PostAsync($"/api/v1/{kind}/connections",
            new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")), null);
        return made.GetProperty("connectionId").GetString()!;
    }

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>Null takes any success.</summary>
    private static async Task<JsonElement> OkAsync(
        Task<HttpResponseMessage> request, HttpStatusCode? expected = HttpStatusCode.OK)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(expected is null ? response.IsSuccessStatusCode : response.StatusCode == expected,
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery} -> {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }
}
