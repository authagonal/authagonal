using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Server.Services.OrganizationEvents;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>
/// Somebody an organisation's directory deleted: no token names that organisation for them, wherever their
/// address is, and everything else treats them as somebody who is not a member.
/// </summary>
public sealed class OrganizationScimRemovalTests : IAsyncLifetime
{
    private const string Acme = "org-acme";
    private const string Labs = "org-labs";
    private const string Users = "/scim/v2/Users";
    private const string Password = "Test1234!";
    private const string RedirectUri = "https://app.test/callback";
    private const string Verifier = "verifier-of-sufficient-length-1234567890-abcdefghijklmnop";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private HttpClient _directory = null!;
    private HttpClient _labs = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        await SeedOrganizationAsync(autoMembership: false);
        await _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = Labs, Slug = "labs", DisplayName = "Labs", CreatedAt = DateTimeOffset.UtcNow,
            Domains = [new OrganizationDomain { Domain = "labs.test", VerifiedAt = DateTimeOffset.UtcNow }],
        });
        _directory = Bearer((await _factory.SeedScimClientAsync("directory-acme", Acme, organizationScoped: true)).RawToken);
        _labs = Bearer((await _factory.SeedScimClientAsync("directory-labs", Labs, organizationScoped: true)).RawToken);
        _admin = Bearer(await _factory.GetAdminTokenAsync(_client));
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    public static TheoryData<bool, bool> Cases => new()
    {
        { false, false }, { false, true }, { true, false }, { true, true },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task AfterTheDirectoryDeletesSomebody_NoTokenNamesTheOrganization(bool inDomain, bool autoMembership)
    {
        await SeedOrganizationAsync(autoMembership);
        var (id, email, body) = await DirectoryCreatesAsync(inDomain);
        var client = await SignInAsync(email);
        var inherited = await TokensAsync(client, organization: null);
        var named = await TokensAsync(client, organization: Acme);
        Assert.Equal((Acme, Acme), (OrganizationOf(inherited), OrganizationOf(named)));

        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);

        var refreshed = await RefreshAsync(client, inherited);
        Assert.True(refreshed.IsSuccessStatusCode, await refreshed.Content.ReadAsStringAsync());
        Assert.Null(OrganizationOf(await refreshed.Content.ReadFromJsonAsync<JsonElement>()));
        await AssertNotNamedAsync(await RefreshAsync(client, named), "a refresh of a grant that named it");

        var again = await SignInAsync(email);
        Assert.Null(OrganizationOf(await TokensAsync(again, organization: null)));
        var asked = await AuthorizeAsync(again, Acme);
        Assert.DoesNotContain("code=", asked.Headers.Location!.ToString());
        // Nor did the request let them back in.
        Assert.NotEqual(MembershipStatus.Active, (await RowAsync(id))?.Status);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TheDirectoryAddsThemAgain_ToTheSameAccount_AndNoOtherOrganizationCanTakeIt(
        bool inDomain, bool autoMembership)
    {
        await SeedOrganizationAsync(autoMembership);
        var (id, email, body) = await DirectoryCreatesAsync(inDomain);
        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);

        var taking = new { userName = "ada@labs.test", emails = new[] { new { value = email, type = "work" } }, active = true };
        var refused = await OkAsync(_labs.PostAsJsonAsync(Users, taking), HttpStatusCode.Conflict);
        Assert.Equal("uniqueness", refused.GetProperty("scimType").GetString());

        var again = await OkAsync(_directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created);

        Assert.Equal(id, again.GetProperty("id").GetString());
        var row = (await RowAsync(id))!;
        Assert.Equal((MembershipStatus.Active, false), (row.Status, row.Scim!.Unlinked));
        var client = await SignInAsync(email);
        Assert.Equal(Acme, OrganizationOf(await TokensAsync(client, organization: Acme)));
    }

    [Fact]
    public async Task ARemovedPerson_IsShownByNeitherTheDirectoryNorTheAdminApi()
    {
        var (id, _, body) = await DirectoryCreatesAsync(inDomain: false);
        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);
        Assert.Equal("removed", (await RowAsync(id))!.Status);

        await OkAsync(_directory.GetAsync($"{Users}/{id}"), HttpStatusCode.NotFound);
        var listed = await OkAsync(_directory.GetAsync(Users));
        Assert.Equal(0, listed.GetProperty("totalResults").GetInt32());
        var filtered = await OkAsync(_directory.GetAsync($"{Users}?filter={Uri.EscapeDataString("userName eq \"ada@acme.test\"")}"));
        Assert.Equal(0, filtered.GetProperty("totalResults").GetInt32());
        await OkAsync(_directory.PatchAsJsonAsync($"{Users}/{id}",
            new { Operations = new[] { new { op = "replace", path = "active", value = true } } }), HttpStatusCode.NotFound);
        await OkAsync(_directory.PutAsJsonAsync($"{Users}/{id}", body), HttpStatusCode.NotFound);
        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NotFound);
        var group = await _directory.PostAsJsonAsync("/scim/v2/Groups",
            new { displayName = "Everyone", members = new[] { new { value = id } } });
        Assert.False(group.IsSuccessStatusCode, await group.Content.ReadAsStringAsync());

        var members = await OkAsync(_admin.GetAsync($"/api/v1/organizations/{Acme}/members"));
        Assert.Empty(members.GetProperty("items").EnumerateArray());
        var organizations = await OkAsync(_admin.GetAsync($"/api/v1/profile/{id}/organizations"));
        Assert.DoesNotContain(Acme, organizations.GetRawText());
        var updated = await OkAsync(_admin.PutAsJsonAsync($"/api/v1/organizations/{Acme}/members/{id}", new { status = "active" }),
            HttpStatusCode.NotFound);
        Assert.Contains("membership_not_found", updated.GetRawText());
        Assert.Equal("removed", (await RowAsync(id))!.Status);
    }

    [Fact]
    public async Task TheMembersPage_IsFilled_PastThePeopleRemoved()
    {
        foreach (var n in Enumerable.Range(0, 6))
            _factory.OrganizationMembershipStore.With(Acme, (await _factory.SeedTestUserAsync($"p{n}@acme.test")).Id,
                n % 2 == 0 ? "removed" : MembershipStatus.Active);

        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await OkAsync(_admin.GetAsync(
                $"/api/v1/organizations/{Acme}/members?limit=2{(cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")}"));
            var items = page.GetProperty("items").EnumerateArray().ToList();
            seen.AddRange(items.Select(i => i.GetProperty("status").GetString()!));
            cursor = page.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
            Assert.True(items.Count == 2 || cursor is null, $"a short page of {items.Count} with more to come");
        } while (cursor is not null);

        Assert.Equal([MembershipStatus.Active, MembershipStatus.Active, MembershipStatus.Active], seen);
    }

    [Theory]
    [InlineData(MembershipStatus.Active)]
    [InlineData(MembershipStatus.Invited)]
    public async Task AnAdministratorAddsARemovedPerson_AsTheyWouldAStranger(string status)
    {
        var (id, _, _) = await DirectoryCreatesAsync(inDomain: false);
        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);

        await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/{Acme}/members", new { userId = id, status }), HttpStatusCode.Created);

        var row = (await RowAsync(id))!;
        Assert.Equal(status, row.Status);
        Assert.Null(row.Scim);
    }

    [Fact]
    public async Task AnAdministratorRemovingThem_TakesTheMarkAndTheTag()
    {
        var (id, email, _) = await DirectoryCreatesAsync(inDomain: false);
        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);
        Assert.Equal(Acme, (await _factory.UserStore.GetAsync(id))!.OrganizationId);
        Assert.Equal("removed", (await RowAsync(id))!.Status);

        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Acme}/members/{id}"), HttpStatusCode.NoContent);

        Assert.Null(await RowAsync(id));
        Assert.Null((await _factory.UserStore.GetAsync(id))!.OrganizationId);
        Assert.Null(OrganizationOf(await TokensAsync(await SignInAsync(email), organization: null)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterAnAdministratorRemovesThem_TheDirectoryHasStillMadeTheirAccount(bool inDomain)
    {
        var (id, _, body) = await DirectoryCreatesAsync(inDomain);
        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Acme}/members/{id}"), HttpStatusCode.NoContent);

        await OkAsync(_directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created);

        var row = (await RowAsync(id))!;
        Assert.Equal((MembershipStatus.Active, true), (row.Status, row.Scim!.CreatedAccount));
    }

    // A deleted organization's invitation says nothing of an account a directory made.
    [Fact]
    public async Task ADeletedOrganizationsInvitation_DoesNotHoldTheAddress_OfSomebodyTheDirectoryAddedAgain()
    {
        var (id, _, body) = await DirectoryCreatesAsync(inDomain: true);
        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Acme}/members/{id}"), HttpStatusCode.NoContent);
        // Another organization invites them, and is deleted before anybody accepts.
        await OkAsync(_admin.PostAsJsonAsync($"/api/v1/organizations/{Labs}/members", new { userId = id, status = "invited" }),
            HttpStatusCode.Created);
        await OkAsync(_admin.DeleteAsync($"/api/v1/organizations/{Labs}"), HttpStatusCode.NoContent);
        await OkAsync(_directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created);

        const string moved = "ada.lovelace@acme.test";
        await OkAsync(_directory.PutAsJsonAsync($"{Users}/{id}",
            new { userName = "ada@acme.test", emails = new[] { new { value = moved, type = "work" } }, active = true }));

        Assert.Equal(moved, (await _factory.UserStore.GetAsync(id))!.Email);
    }

    [Theory]
    [InlineData(false, false, "removed", true)]
    [InlineData(false, true, "removed", true)]
    [InlineData(true, false, null, false)]
    [InlineData(true, true, "removed", false)]
    public async Task ADelete_LeavesAMarkOnlyWhereSomethingWouldStillPutThemIn(
        bool inDomain, bool autoMembership, string? status, bool tagKept)
    {
        await SeedOrganizationAsync(autoMembership);
        var (id, _, _) = await DirectoryCreatesAsync(inDomain);

        await OkAsync(_directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);

        var row = await RowAsync(id);
        Assert.Equal(status, row?.Status);
        Assert.Equal(tagKept ? Acme : null, (await _factory.UserStore.GetAsync(id))!.OrganizationId);
        if (row is not null)
        {
            Assert.Equal((true, true), (row.Scim!.Unlinked, row.Scim.CreatedAccount));
            Assert.Null(row.Scim.UserName);
            Assert.Empty(row.Roles);
        }
    }

    [Theory]
    [InlineData(MembershipStatus.Active, "removed", OrganizationEventTypes.MemberRemoved)]
    [InlineData(MembershipStatus.Suspended, "removed", OrganizationEventTypes.MemberRemoved)]
    [InlineData("removed", null, null)]
    [InlineData(null, "removed", null)]
    [InlineData("removed", "removed", null)]
    [InlineData("removed", MembershipStatus.Active, OrganizationEventTypes.MemberJoined)]
    [InlineData("removed", MembershipStatus.Invited, OrganizationEventTypes.MemberInvited)]
    public void TheEventOfAWrite_ReadsARemovedRowAsNone(string? before, string? after, string? expected)
    {
        static OrganizationMembership? Row(string? status) =>
            status is null ? null : new OrganizationMembership { OrganizationId = Acme, UserId = "u", Status = status };

        var events = OrganizationEventDiff.Membership("e", Acme, Row(before), Row(after), DateTimeOffset.UtcNow);

        Assert.Equal(expected, events.SingleOrDefault()?.Type);
        if (expected == OrganizationEventTypes.MemberRemoved)
            Assert.Equal(before, events[0].Membership!.Status);
    }

    // ----- helpers -----

    private Task SeedOrganizationAsync(bool autoMembership) => _factory.OrganizationStore.UpsertAsync(new Organization
    {
        Id = Acme,
        Slug = "acme",
        DisplayName = "Acme Corporation",
        CreatedAt = DateTimeOffset.UtcNow,
        AllowAutoMembership = autoMembership,
        Domains = [new OrganizationDomain { Domain = "acme.test", VerifiedAt = DateTimeOffset.UtcNow }],
    });

    /// <summary>
    /// The directory makes an account, which then has a confirmed address and a password. Its address is in
    /// Acme's verified domain or outside it.
    /// </summary>
    private async Task<(string Id, string Email, object Body)> DirectoryCreatesAsync(bool inDomain)
    {
        var email = inDomain ? "ada@acme.test" : "ada@elsewhere.test";
        var body = new { userName = "ada@acme.test", emails = new[] { new { value = email, type = "work" } }, active = true };
        var id = (await OkAsync(_directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created)).GetProperty("id").GetString()!;
        var user = (await _factory.UserStore.GetAsync(id))!;
        Assert.Equal(email, user.Email);
        user.PasswordHash = _factory.Services.GetRequiredService<PasswordHasher>().HashPassword(Password);
        user.EmailConfirmed = true;
        await _factory.UserStore.UpdateAsync(user);
        return (id, email, body);
    }

    private Task<OrganizationMembership?> RowAsync(string userId) =>
        _factory.OrganizationMembershipStore.GetAsync(Acme, userId);

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected,
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery} -> {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }

    private async Task<HttpClient> SignInAsync(string email)
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await OkAsync(client.PostAsJsonAsync("/api/auth/login", new { email, password = Password }));
        return client;
    }

    private static Task<HttpResponseMessage> AuthorizeAsync(HttpClient client, string? organization)
    {
        var challenge = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return client.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&response_type=code" +
            $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
            $"&scope={Uri.EscapeDataString("openid profile offline_access")}&state=xyz" +
            $"&code_challenge={challenge}&code_challenge_method=S256" +
            (organization is null ? "" : $"&organization={organization}"));
    }

    private static async Task<JsonElement> TokensAsync(HttpClient client, string? organization)
    {
        var authorize = await AuthorizeAsync(client, organization);
        var location = authorize.Headers.Location!.ToString();
        var code = HttpUtility.ParseQueryString(new Uri(location, UriKind.RelativeOrAbsolute).IsAbsoluteUri
            ? new Uri(location).Query : location)["code"];
        Assert.True(code is not null, $"authorize -> {location}");
        return await OkAsync(client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code!,
            ["redirect_uri"] = RedirectUri,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
            ["code_verifier"] = Verifier,
        })));
    }

    private static Task<HttpResponseMessage> RefreshAsync(HttpClient client, JsonElement tokens) =>
        client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = tokens.GetProperty("refresh_token").GetString()!,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));

    private static async Task AssertNotNamedAsync(HttpResponseMessage response, string what)
    {
        if (!response.IsSuccessStatusCode) return;
        var organization = OrganizationOf(await response.Content.ReadFromJsonAsync<JsonElement>());
        Assert.True(organization is null, $"{what} got org_id {organization}");
    }

    /// <summary>The <c>org_id</c> of both tokens, which agree.</summary>
    private static string? OrganizationOf(JsonElement tokens)
    {
        var claims = new[] { "id_token", "access_token" }
            .Select(name => new JsonWebToken(tokens.GetProperty(name).GetString()!)
                .Claims.FirstOrDefault(c => c.Type == "org_id")?.Value)
            .ToList();
        Assert.Equal(claims[0], claims[1]);
        return claims[0];
    }
}
