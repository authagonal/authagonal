using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// An organization's directory does not move the address of somebody who was invited and has not accepted,
/// whatever else it has done to them since.
/// </summary>
public sealed class OrganizationScimInvitedAddressTests : IAsyncLifetime
{
    private const string Acme = "org-acme";
    private const string Beta = "org-beta";
    private const string Users = "/scim/v2/Users";
    private const string Invited = "person@acme.test";
    private const string Moved = "person@acme-two.test";
    private const string Password = "Test1234!";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private HttpClient _directory = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        await SeedOrganizationAsync(Acme, "acme.test", "acme-two.test");
        await SeedOrganizationAsync(Beta, "beta.test");
        var (_, token) = await _factory.SeedScimClientAsync("directory-acme", Acme, organizationScoped: true);
        _directory = Bearer(token);
        _admin = Bearer(await _factory.GetAdminTokenAsync(_client));
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Theory]
    [InlineData("patch-email")]
    [InlineData("patch-userName")]
    [InlineData("put")]
    public async Task AnInvitedPersonsAddressIsNotMoved(string verb)
    {
        var (userId, _) = await InviteAsync(Invited, Acme);

        var answer = await OkAsync(MoveAsync(userId, verb));

        await AssertNotMovedAsync(userId, confirmed: false, answer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TurningThemOnOrOffFirst_DoesNotOpenTheAddress(bool active)
    {
        var userId = await AddAsInvitedAsync();

        await OkAsync(PatchAsync(userId, Replace("active", active)));
        var answer = await OkAsync(MoveAsync(userId, "patch-email"));

        await AssertNotMovedAsync(userId, confirmed: true, answer);
        // Everything but the profile still applies.
        Assert.Equal(active ? MembershipStatus.Active : MembershipStatus.Suspended, (await RowAsync(userId)).Status);
    }

    [Fact]
    public async Task ADirectoryCreateThatTakesThemUp_DoesNotOpenTheAddress()
    {
        var (userId, _) = await InviteAsync(Invited, Acme);

        var created = await OkAsync(_directory.PostAsJsonAsync(Users, new { userName = Invited }), HttpStatusCode.Created);
        Assert.Equal(userId, created.GetProperty("id").GetString());
        var answer = await OkAsync(MoveAsync(userId, "put"));

        await AssertNotMovedAsync(userId, confirmed: false, answer);
    }

    // The account itself came from an invitation nobody accepted; an administrator has since added it here.
    [Fact]
    public async Task AnAccountInvitedElsewhereAndNeverAccepted_IsNotMovedEither()
    {
        var (userId, _) = await InviteAsync(Invited, Beta);
        await OkAsync(_admin.PostAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members", new { email = Invited }), HttpStatusCode.Created);

        var answer = await OkAsync(MoveAsync(userId, "patch-email"));

        await AssertNotMovedAsync(userId, confirmed: false, answer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInvitationAcceptedByItsLink_LeavesTheDirectoryAsBefore(bool turnedOnFirst)
    {
        var (userId, token) = await InviteAsync(Invited, Acme);
        if (turnedOnFirst)
            await OkAsync(PatchAsync(userId, Replace("active", true)));
        await OkAsync(_client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = Password }));
        var row = await RowAsync(userId);
        Assert.Equal(MembershipStatus.Active, row.Status);
        Assert.NotNull(row.JoinedAt);

        await OkAsync(MoveAsync(userId, "patch-email"));

        await AssertMovedAsync(userId);
    }

    [Fact]
    public async Task AnInvitationAcceptedThroughTheOrganizationsConnection_LeavesTheDirectoryAsBefore()
    {
        var userId = await AddAsInvitedAsync();
        await OkAsync(PatchAsync(userId, Replace("active", true)));

        await FederatedOrganizationBinding.BindAsync(
            _factory.OrganizationMembershipStore, Acme, userId, "connection", NullLogger.Instance);
        await OkAsync(MoveAsync(userId, "patch-email"));

        await AssertMovedAsync(userId);
    }

    [Fact]
    public async Task AnAdministratorSettingThemActive_LeavesTheDirectoryAsBefore()
    {
        var userId = await AddAsInvitedAsync();
        await OkAsync(PatchAsync(userId, Replace("active", true)));

        await OkAsync(_admin.PutAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members/{userId}", new { status = MembershipStatus.Active }));
        await OkAsync(MoveAsync(userId, "patch-email"));

        await AssertMovedAsync(userId);
    }

    // A directory that sends userName alone. What it is told is what is stored, so the request it sends again
    // after the acceptance still says something new and applies.
    [Theory]
    [InlineData("put", false)]
    [InlineData("put", true)]
    [InlineData("patch", false)]
    [InlineData("patch", true)]
    public async Task AUserNameRefusedWhileInvited_IsAppliedByTheSameRequestOnceTheyAccept(string verb, bool takenUpFirst)
    {
        var (userId, token) = await InviteAsync(Invited, Acme);
        if (takenUpFirst)
            await OkAsync(_directory.PostAsJsonAsync(Users, new { userName = Invited }), HttpStatusCode.Created);

        var refused = await OkAsync(RenameAsync(userId, verb));

        await AssertNotMovedAsync(userId, confirmed: false, refused);
        Assert.Equal(Invited, refused.GetProperty("userName").GetString());
        var read = await OkAsync(_directory.GetAsync($"{Users}/{userId}"));
        Assert.Equal(Invited, read.GetProperty("userName").GetString());

        await OkAsync(_client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = Password }));
        var applied = await OkAsync(RenameAsync(userId, verb));

        await AssertMovedAsync(userId);
        Assert.Equal(Moved, applied.GetProperty("userName").GetString());
        Assert.Equal(Moved, applied.GetProperty("emails")[0].GetProperty("value").GetString());
    }

    // A userName that never stood for the address is the directory's own, and is stored as before.
    [Fact]
    public async Task AUserNameThatIsNotTheAddress_StillChangesWhileInvited()
    {
        var (userId, _) = await InviteAsync(Invited, Acme);
        var put = (string userName) => _directory.PutAsJsonAsync($"{Users}/{userId}", new
        {
            userName,
            emails = new[] { new { value = Invited, type = "work", primary = true } },
        });
        await OkAsync(put("jdoe@acme.test"));

        var answer = await OkAsync(put("jane.doe@acme.test"));

        Assert.Equal("jane.doe@acme.test", answer.GetProperty("userName").GetString());
        Assert.Equal(Invited, (await _factory.UserStore.GetAsync(userId))!.Email);
    }

    // A lapsed domain admits nobody, and the directory still names the members it has there. Naming one and turning
    // them on accepts nothing, so the address stays theirs until they accept, whether or not the domain is back.
    [Fact]
    public async Task AMemberInvitedAtALapsedDomain_IsNamedAndTurnedOn_AndIsMovedOnlyOnceTheyAccept()
    {
        var (userId, _) = await InviteAsync(Invited, Acme);
        await OkAsync(_admin.PutAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members/{userId}", new { status = MembershipStatus.Suspended }));
        await SetLapsedAsync("acme.test", lapsed: true);

        var created = await OkAsync(_directory.PostAsJsonAsync(Users, new { userName = Invited }), HttpStatusCode.Created);

        Assert.Equal(userId, created.GetProperty("id").GetString());
        var row = await RowAsync(userId);
        Assert.Equal(MembershipStatus.Suspended, row.Status);
        Assert.Null(row.JoinedAt);
        Assert.Equal(Invited, (await _factory.UserStore.GetAsync(userId))!.Email);

        await OkAsync(PatchAsync(userId, Replace("active", true)));

        row = await RowAsync(userId);
        Assert.Equal(MembershipStatus.Active, row.Status);
        Assert.Null(row.JoinedAt);
        await AssertNotMovedAsync(userId, confirmed: false, await OkAsync(MoveAsync(userId, "put")));

        await SetLapsedAsync("acme.test", lapsed: false);
        await AssertNotMovedAsync(userId, confirmed: false, await OkAsync(MoveAsync(userId, "put")));
        // The suspension ended the link first sent, so they accept the one sent again.
        await OkAsync(_admin.PostAsync($"/api/v1/profile/{userId}/resend-invite", null));
        var url = _factory.EmailService.SentEmails.Last().CallbackUrl;
        var token = HttpUtility.ParseQueryString(new Uri(url).Query)["p"]!;
        await OkAsync(_client.PostAsJsonAsync("/api/auth/reset-password", new { token, newPassword = Password }));
        Assert.NotNull((await RowAsync(userId)).JoinedAt);
        await OkAsync(MoveAsync(userId, "put"));

        await AssertMovedAsync(userId);
    }

    // ----- helpers -----

    private Task<HttpResponseMessage> RenameAsync(string id, string verb) => verb == "patch"
        ? PatchAsync(id, Replace("name.givenName", "Renamed"), Replace("userName", Moved))
        : _directory.PutAsJsonAsync($"{Users}/{id}", new { userName = Moved, name = new { givenName = "Renamed" } });

    private Task SeedOrganizationAsync(string id, params string[] domains) => _factory.OrganizationStore.UpsertAsync(
        new Organization
        {
            Id = id,
            Slug = id,
            DisplayName = id,
            CreatedAt = DateTimeOffset.UtcNow,
            Domains = [.. domains.Select(d => new OrganizationDomain { Domain = d, VerifiedAt = DateTimeOffset.UtcNow })],
        });

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task SetLapsedAsync(string domain, bool lapsed)
    {
        var organization = (await _factory.OrganizationStore.GetAsync(Acme))!;
        organization.Domains.Single(d => d.Domain == domain).LapsedAt = lapsed ? DateTimeOffset.UtcNow : null;
        await _factory.OrganizationStore.UpsertAsync(organization);
        // Saved through the API too, so that the server reads the organization's domains again.
        await OkAsync(_admin.PutAsJsonAsync($"/api/v1/organizations/{Acme}", new { name = Acme }));
    }

    private async Task<(string UserId, string Token)> InviteAsync(string email, string organizationId)
    {
        var invited = await OkAsync(_admin.PostAsJsonAsync("/api/v1/profile/invite", new { email, organizationId }));
        var url = _factory.EmailService.SentEmails.Last().CallbackUrl;
        return (invited.GetProperty("userId").GetString()!, HttpUtility.ParseQueryString(new Uri(url).Query)["p"]!);
    }

    /// <summary>Somebody with an account of their own, invited to Acme as a member.</summary>
    private async Task<string> AddAsInvitedAsync()
    {
        var user = await _factory.SeedTestUserAsync(Invited, Password);
        await OkAsync(_admin.PostAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members", new { email = Invited, status = MembershipStatus.Invited }),
            HttpStatusCode.Created);
        return user.Id;
    }

    private Task<HttpResponseMessage> PatchAsync(string id, params object[] operations) =>
        _directory.PatchAsJsonAsync($"{Users}/{id}", new { Operations = operations });

    private static object Replace(string path, object value) => new { op = "Replace", path, value };

    /// <summary>A request that moves the address and renames in one go.</summary>
    private Task<HttpResponseMessage> MoveAsync(string id, string verb) => verb switch
    {
        "patch-email" => PatchAsync(id,
            Replace("name.givenName", "Renamed"), Replace("emails[type eq \"work\"].value", Moved)),
        "patch-userName" => PatchAsync(id, Replace("name.givenName", "Renamed"), Replace("userName", Moved)),
        _ => _directory.PutAsJsonAsync($"{Users}/{id}", new
        {
            userName = Moved,
            name = new { givenName = "Renamed" },
            emails = new[] { new { value = Moved, type = "work", primary = true } },
        }),
    };

    private async Task AssertNotMovedAsync(string userId, bool confirmed, JsonElement answer)
    {
        var user = (await _factory.UserStore.GetAsync(userId))!;
        Assert.Equal(Invited, user.Email);
        Assert.Equal(confirmed, user.EmailConfirmed);
        // As for anybody the directory does not manage in full: the profile is left alone, and the answer says so.
        Assert.NotEqual("Renamed", user.FirstName);
        Assert.Equal(Invited, answer.GetProperty("emails")[0].GetProperty("value").GetString());
    }

    private async Task AssertMovedAsync(string userId)
    {
        var user = (await _factory.UserStore.GetAsync(userId))!;
        Assert.Equal(Moved, user.Email);
        Assert.True(user.EmailConfirmed);
        Assert.Equal("Renamed", user.FirstName);
    }

    private async Task<OrganizationMembership> RowAsync(string userId) =>
        (await _factory.OrganizationMembershipStore.GetAsync(Acme, userId))!;

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected,
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery} -> {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }
}
