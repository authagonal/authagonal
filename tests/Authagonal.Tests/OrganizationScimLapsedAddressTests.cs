using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// An organization's directory changes the address of an account it did not create only while the account's
/// present address is in a domain the organization has verified and that has not lapsed.
/// </summary>
public sealed class OrganizationScimLapsedAddressTests : IAsyncLifetime
{
    private const string Acme = "org-acme";
    private const string Users = "/scim/v2/Users";
    private const string Lapsed = "person@old.test";
    private const string Current = "person@acme.test";
    private const string Outside = "person@elsewhere.test";
    private const string Moved = "person@acme-two.test";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private HttpClient _directory = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        await _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = Acme,
            Slug = Acme,
            DisplayName = Acme,
            CreatedAt = DateTimeOffset.UtcNow,
            Domains =
            [
                Domain("acme.test", lapsed: false),
                Domain("acme-two.test", lapsed: false),
                Domain("old.test", lapsed: true),
            ],
        });
        var (_, token) = await _factory.SeedScimClientAsync("directory-acme", Acme, organizationScoped: true);
        _directory = Bearer(token);
        _admin = Bearer(await _factory.GetAdminTokenAsync(_client));
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Theory]
    [InlineData("patch-email")]
    [InlineData("patch-userName")]
    [InlineData("put")]
    public async Task AnAccountTheDirectoryDidNotCreate_IsNotMovedFromALapsedDomain(string verb)
    {
        var userId = await AddMemberAsync(Lapsed);

        var answer = await OkAsync(MoveAsync(userId, verb));

        await AssertNotMovedAsync(userId, Lapsed, answer);
    }

    [Fact]
    public async Task AnAccountTheDirectoryDidNotCreate_IsMovedFromAVerifiedDomain()
    {
        var userId = await AddMemberAsync(Current);

        await OkAsync(MoveAsync(userId, "patch-email"));

        await AssertMovedAsync(userId);
    }

    [Fact]
    public async Task AnAccountTheDirectoryDidNotCreate_IsNotMovedFromADomainTheOrganizationNeverHeld()
    {
        var userId = await AddMemberAsync(Outside);

        var answer = await OkAsync(MoveAsync(userId, "patch-email"));

        await AssertNotMovedAsync(userId, Outside, answer);
    }

    [Fact]
    public async Task AnAccountTheDirectoryCreated_IsStillMovedOnceItsDomainHasLapsed()
    {
        await SetLapsedAsync("old.test", lapsed: false);
        var created = await OkAsync(
            _directory.PostAsJsonAsync(Users, new { userName = Lapsed }), HttpStatusCode.Created);
        var userId = created.GetProperty("id").GetString()!;
        await SetLapsedAsync("old.test", lapsed: true);

        await OkAsync(MoveAsync(userId, "patch-email"));

        await AssertMovedAsync(userId);
    }

    // The address stays where it is, so nothing about it is being decided.
    [Fact]
    public async Task ARenameAloneStillAppliesInALapsedDomain()
    {
        var userId = await AddMemberAsync(Lapsed);

        await OkAsync(PatchAsync(userId, Replace("name.givenName", "Renamed")));

        var user = (await _factory.UserStore.GetAsync(userId))!;
        Assert.Equal("Renamed", user.FirstName);
        Assert.Equal(Lapsed, user.Email);
    }

    [Theory]
    [InlineData("put")]
    [InlineData("patch")]
    public async Task AUserNameRefusedForALapsedDomain_IsAppliedByTheSameRequestOnceTheDomainIsBack(string verb)
    {
        var userId = await AddMemberAsync(Lapsed);

        var refused = await OkAsync(RenameAsync(userId, verb));

        await AssertNotMovedAsync(userId, Lapsed, refused);
        Assert.Equal(Lapsed, refused.GetProperty("userName").GetString());

        await SetLapsedAsync("old.test", lapsed: false);
        // Saved through the API too, so that the server reads the organization's domains again.
        await OkAsync(_admin.PutAsJsonAsync($"/api/v1/organizations/{Acme}", new { name = Acme }));
        var applied = await OkAsync(RenameAsync(userId, verb));

        await AssertMovedAsync(userId);
        Assert.Equal(Moved, applied.GetProperty("userName").GetString());
    }

    // The credential's own domain bound refuses the address the same way, and leaves the userName the same way.
    [Theory]
    [InlineData("put")]
    [InlineData("patch")]
    public async Task AUserNameOutsideTheTokensDomains_IsNotStoredAsTheNewOne(string verb)
    {
        var userId = await AddMemberAsync(Current);
        var (_, token) = await _factory.SeedScimClientAsync(
            "directory-acme-bound", Acme, allowedEmailDomains: ["acme.test"], organizationScoped: true);
        var unbound = _directory;
        _directory = Bearer(token);

        var refused = await OkAsync(RenameAsync(userId, verb));

        Assert.Equal(Current, (await _factory.UserStore.GetAsync(userId))!.Email);
        Assert.Equal(Current, refused.GetProperty("userName").GetString());

        _directory = unbound;
        await OkAsync(RenameAsync(userId, verb));

        await AssertMovedAsync(userId);
    }

    // ----- helpers -----

    private Task<HttpResponseMessage> RenameAsync(string id, string verb) => verb == "patch"
        ? PatchAsync(id, Replace("name.givenName", "Renamed"), Replace("userName", Moved))
        : _directory.PutAsJsonAsync($"{Users}/{id}", new { userName = Moved, name = new { givenName = "Renamed" } });

    private static OrganizationDomain Domain(string domain, bool lapsed) => new()
    {
        Domain = domain,
        VerifiedAt = DateTimeOffset.UtcNow.AddDays(-30),
        LapsedAt = lapsed ? DateTimeOffset.UtcNow.AddDays(-1) : null,
    };

    private async Task SetLapsedAsync(string domain, bool lapsed)
    {
        var organization = (await _factory.OrganizationStore.GetAsync(Acme))!;
        organization.Domains.Single(d => d.Domain == domain).LapsedAt = lapsed ? DateTimeOffset.UtcNow : null;
        await _factory.OrganizationStore.UpsertAsync(organization);
    }

    /// <summary>Somebody with an account of their own, added to Acme by an administrator.</summary>
    private async Task<string> AddMemberAsync(string email)
    {
        var user = await _factory.SeedTestUserAsync(email, "Test1234!");
        await OkAsync(_admin.PostAsJsonAsync(
            $"/api/v1/organizations/{Acme}/members", new { email, status = MembershipStatus.Active }),
            HttpStatusCode.Created);
        return user.Id;
    }

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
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

    private async Task AssertNotMovedAsync(string userId, string address, JsonElement answer)
    {
        var user = (await _factory.UserStore.GetAsync(userId))!;
        Assert.Equal(address, user.Email);
        // As for anybody the directory does not manage in full: the profile is left alone, and the answer says so.
        Assert.NotEqual("Renamed", user.FirstName);
        Assert.Equal(address, answer.GetProperty("emails")[0].GetProperty("value").GetString());
    }

    private async Task AssertMovedAsync(string userId)
    {
        var user = (await _factory.UserStore.GetAsync(userId))!;
        Assert.Equal(Moved, user.Email);
        Assert.Equal("Renamed", user.FirstName);
    }

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected,
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery} -> {(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }
}
