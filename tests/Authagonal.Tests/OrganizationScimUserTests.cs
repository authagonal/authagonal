using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Scim;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// <c>/scim/Users</c> for an organisation-scoped credential: whom it lists and finds, whom it takes in, what of
/// a write reaches the account and what only the membership, and what a failed or repeated request leaves.
/// Acme holds <c>acme.test</c>; Labs, another organisation, holds the longer <c>labs.acme.test</c>.
/// </summary>
public sealed class OrganizationScimUserTests : IAsyncDisposable
{
    private const string Acme = "org_acme";
    private const string Labs = "org_labs";
    private const string Users = "/scim/v2/Users";

    private readonly AuthagonalTestFactory _factory = new();
    private FailableMembershipStore? _members;

    public OrganizationScimUserTests()
    {
        _factory.Configuration["Scim:RoleMap:OrgAdmin:0"] = "Administrator";
        _factory.Configuration["Scim:RoleMap:User:0"] = "Member";
        _factory.AfterAuthagonalCore = services => services.AddSingleton<IOrganizationMembershipStore>(
            _members = new FailableMembershipStore(_factory.OrganizationMembershipStore));
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    [Fact]
    public async Task ADeactivationSentAgain_RepairsTheRowListedByUser()
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("half@acme.test", memberOf: Acme);
        _members!.FailNextListedRow = true;
        var failed = await PatchAsync(directory, person.Id, Replace("active", false));
        Assert.False(failed.IsSuccessStatusCode);

        await OkAsync(PatchAsync(directory, person.Id, Replace("active", false)));

        var listed = Assert.Single(await _members.ListByUserAsync(person.Id), row => row.OrganizationId == Acme);
        Assert.Equal(MembershipStatus.Suspended, listed.Status);
    }

    // Nothing is put back after a POST that lets nobody in, and the same POST again is answered 409.
    [Theory]
    [InlineData(null)]
    [InlineData(MembershipStatus.Invited)]
    public async Task ACreateSentAgain_RepairsTheRowListedByUser(string? held)
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync(
            "half@acme.test", memberOf: held is null ? null : Acme, status: held ?? MembershipStatus.Active);
        var post = new { userName = "half@acme.test", active = false };
        _members!.FailNextListedRow = true;
        Assert.False((await directory.PostAsJsonAsync(Users, post)).IsSuccessStatusCode);

        // The repair fails too, so the request is to be sent once more.
        _members.FailWrites = 1;
        await RefusedAsync(directory.PostAsJsonAsync(Users, post), HttpStatusCode.ServiceUnavailable, null);
        await RefusedAsync(directory.PostAsJsonAsync(Users, post), HttpStatusCode.Conflict, "uniqueness");

        var row = (await _members.GetAsync(Acme, person.Id))!;
        Assert.Equal(MembershipStatus.Suspended, row.Status);
        var listed = Assert.Single(await _members.ListByUserAsync(person.Id), r => r.OrganizationId == Acme);
        Assert.True(row.IsSameRowAs(listed));
    }

    [Fact]
    public async Task ADeleteSentAgain_FinishesARemovalThatLeftTheRowListedByUser()
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("half@acme.test", memberOf: Acme);
        _members!.FailNextListedDelete = true;
        Assert.False((await directory.DeleteAsync($"{Users}/{person.Id}")).IsSuccessStatusCode);
        Assert.Single(await _members.ListByUserAsync(person.Id));

        await OkAsync(directory.DeleteAsync($"{Users}/{person.Id}"), HttpStatusCode.NoContent);

        Assert.Empty(await _members.ListByUserAsync(person.Id));
        Assert.Single(_factory.AuditLog.EntryRows, e => e is { Action: "scim.user_deleted", OrganizationId: Acme });
        await RefusedAsync(directory.DeleteAsync($"{Users}/{person.Id}"), HttpStatusCode.NotFound, "invalidValue");
    }

    // The row a DELETE leaves for an address outside the verified domains: the copy listed by user still says
    // active until the DELETE is sent again.
    [Fact]
    public async Task ADeleteSentAgain_FinishesARemovalThatLeftTheRowListedByUserActive()
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("half@elsewhere.test", memberOf: Acme, madeFor: Acme);
        _members!.FailNextListedRow = true;
        Assert.False((await directory.DeleteAsync($"{Users}/{person.Id}")).IsSuccessStatusCode);
        Assert.Equal("removed", (await RowAsync(person.Id))!.Status);
        Assert.Equal(MembershipStatus.Active, Assert.Single(await _members.ListByUserAsync(person.Id)).Status);

        await OkAsync(directory.DeleteAsync($"{Users}/{person.Id}"), HttpStatusCode.NoContent);

        Assert.Equal("removed", Assert.Single(await _members.ListByUserAsync(person.Id)).Status);
        await RefusedAsync(directory.DeleteAsync($"{Users}/{person.Id}"), HttpStatusCode.NotFound, "invalidValue");
    }

    // The removed row says whether the directory had linked them, and a DELETE sent again reads that row, not the
    // membership it replaced.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeleteSentAgain_KeepsWhetherTheDirectoryHadLinkedThem(bool linked)
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("half@elsewhere.test", memberOf: Acme, madeFor: Acme,
            link: linked ? new OrganizationMembershipScim { UserName = "half@acme.test" } : null);
        _members!.FailNextListedRow = true;
        Assert.False((await directory.DeleteAsync($"{Users}/{person.Id}")).IsSuccessStatusCode);

        await OkAsync(directory.DeleteAsync($"{Users}/{person.Id}"), HttpStatusCode.NoContent);

        var row = (await RowAsync(person.Id))!;
        Assert.Equal((MembershipStatus.Removed, linked), (row.Status, row.Scim is not null));
    }

    // Organisation scoping isolates one organisation from another, not one connector of an organisation from another.
    [Fact]
    public async Task TwoConnectorsOfOneOrganisation_ShareItsMembers()
    {
        var first = await DirectoryAsync();
        var (_, token) = await _factory.SeedScimClientAsync("client-second", Acme, [], organizationScoped: true);
        var person = await SeedAccountAsync("ada@acme.test");
        await OkAsync(first.PostAsJsonAsync(Users, new { userName = "ada@acme.test" }), HttpStatusCode.Created);

        await OkAsync(Bearer(token).DeleteAsync($"{Users}/{person.Id}"), HttpStatusCode.NoContent);

        Assert.Null(await RowAsync(person.Id));
    }

    // ----- a domain whose claim has lapsed -----

    [Fact]
    public async Task ALapsedDomain_AddsNobodyByUserName_AndSomebodyAlreadyLinkedIsStillAnsweredAsTaken()
    {
        var directory = await DirectoryAsync();
        await SeedAccountAsync("ada@acme.test", Acme, link: new() { UserName = "ada@acme.test" });
        var invited = await SeedAccountAsync("invited@acme.test", Acme, status: MembershipStatus.Invited);
        var stranger = await SeedAccountAsync("lin@acme.test");
        await LapseAsync();

        foreach (var userName in new[] { "new@acme.test", "invited@acme.test" })
            await RefusedAsync(directory.PostAsJsonAsync(Users, new { userName }), HttpStatusCode.BadRequest, "invalidValue");
        Assert.Equal(MembershipStatus.Invited, (await RowAsync(invited.Id))!.Status);
        await RefusedAsync(directory.PostAsJsonAsync(Users, new { userName = "lin@acme.test" }), HttpStatusCode.BadRequest, "invalidValue");
        await RefusedAsync(directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test" }), HttpStatusCode.Conflict, "uniqueness");

        Assert.Null(await _factory.UserStore.FindByEmailAsync("new@acme.test"));
        Assert.Null(await RowAsync(stranger.Id));
    }

    /// <summary>Somebody the directory deleted is not linked any more, so sending them again asks what adding
    /// anybody asks.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SomebodyTheDirectoryDeleted_SentAgainWhileTheDomainHasLapsed_IsRefusedForTheLapse(bool autoMembership)
    {
        var directory = await DirectoryAsync();
        var organization = (await _factory.OrganizationStore.GetAsync(Acme))!;
        organization.AllowAutoMembership = autoMembership;
        await _factory.OrganizationStore.UpsertAsync(organization);
        var person = await SeedAccountAsync("ada@acme.test", Acme, link: new() { UserName = "ada@acme.test" });
        await OkAsync(directory.DeleteAsync($"{Users}/{person.Id}"), HttpStatusCode.NoContent);
        await LapseAsync();

        var refused = await directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test" });

        Assert.Contains("has lapsed", await refused.Content.ReadAsStringAsync());
        await RefusedAsync(Task.FromResult(refused), HttpStatusCode.BadRequest, "invalidValue");
    }

    [Theory]
    [InlineData(MembershipStatus.Active)]
    [InlineData(MembershipStatus.Suspended)]
    public async Task ALapsedDomain_LetsTheDirectoryNameAMemberItHasNot(string status)
    {
        var directory = await DirectoryAsync();
        var member = await SeedAccountAsync("unlinked@acme.test", Acme, status: status);
        await LapseAsync();

        await OkAsync(directory.PostAsJsonAsync(Users, new { userName = "unlinked@acme.test" }), HttpStatusCode.Created);

        var row = (await RowAsync(member.Id))!;
        Assert.Equal(status, row.Status);
        Assert.Equal("unlinked@acme.test", row.Scim!.UserName);
    }

    [Fact]
    public async Task AnAddressInALapsedDomain_TakesNobodyInFromElsewhere()
    {
        var directory = await DirectoryAsync();
        await AddLapsedDomainAsync();
        var stranger = await SeedAccountAsync("lin@acme-old.test");

        await RefusedAsync(
            directory.PostAsJsonAsync(Users, new { userName = "lin@acme.test", emails = new[] { new { value = "lin@acme-old.test", type = "work" } } }),
            HttpStatusCode.Conflict, "uniqueness");

        Assert.Null(await RowAsync(stranger.Id));
    }

    [Fact]
    public async Task ANewAccountsAddressInALapsedDomain_IsNotVouchedFor()
    {
        var directory = await DirectoryAsync();
        await AddLapsedDomainAsync();

        await OkAsync(
            directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test", emails = new[] { new { value = "ada@acme-old.test", type = "work" } } }),
            HttpStatusCode.Created);

        Assert.False((await _factory.UserStore.FindByEmailAsync("ada@acme-old.test"))!.EmailConfirmed);
    }

    [Fact]
    public async Task AnAddressMovedIntoALapsedDomain_IsNotVouchedFor()
    {
        var directory = await DirectoryAsync();
        await AddLapsedDomainAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme);

        await OkAsync(PatchAsync(directory, person.Id, Replace("userName", "ada@acme-old.test")));

        var account = await AccountAsync(person.Id);
        Assert.Equal("ada@acme-old.test", account.Email);
        Assert.False(account.EmailConfirmed);
    }

    [Fact]
    public async Task ANullAmongAnotherOrganisationsStoredDomains_StopsNobodyBeingAdded()
    {
        var directory = await DirectoryAsync();
        var labs = (await _factory.OrganizationStore.GetAsync(Labs))!;
        labs.Domains.Add(null!);
        await _factory.OrganizationStore.UpsertAsync(labs);

        await OkAsync(directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test" }), HttpStatusCode.Created);
    }

    // ----- helpers -----

    /// <summary>Acme's verified domain, as it stands once its record has been gone past the grace period.</summary>
    private async Task LapseAsync()
    {
        var organization = (await _factory.OrganizationStore.GetAsync(Acme))!;
        organization.Domains.Single(d => d.VerifiedAt is not null).LapsedAt = DateTimeOffset.UtcNow;
        await _factory.OrganizationStore.UpsertAsync(organization);
        // Written past the server, which otherwise keeps the domains it last read for a while.
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<SignInRuleService>().Invalidate();
    }

    /// <summary>Gives Acme a second domain it verified once and whose claim has since lapsed.</summary>
    private async Task AddLapsedDomainAsync()
    {
        var organization = (await _factory.OrganizationStore.GetAsync(Acme))!;
        organization.Domains.Add(new OrganizationDomain
        {
            Domain = "acme-old.test",
            VerifiedAt = DateTimeOffset.UtcNow.AddDays(-30),
            LapsedAt = DateTimeOffset.UtcNow,
        });
        await _factory.OrganizationStore.UpsertAsync(organization);
    }

    private void CloseAccounts() => _factory.Configuration["Scim:DeactivateAccounts"] = "true";

    private async Task<HttpClient> DirectoryAsync(string organizationId = Acme, params string[] allowedEmailDomains)
    {
        await SeedOrganizationAsync(Acme, "acme.test");
        await SeedOrganizationAsync(Labs, "labs.acme.test");
        var (_, token) = await _factory.SeedScimClientAsync(
            $"client-{organizationId}", organizationId, allowedEmailDomains, organizationScoped: true);
        return Bearer(token);
    }

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private Task SeedOrganizationAsync(string id, string domain) => _factory.OrganizationStore.UpsertAsync(new Organization
    {
        Id = id,
        Slug = id.Replace('_', '-'),
        DisplayName = id,
        CreatedAt = DateTimeOffset.UtcNow,
        Domains =
        [
            new OrganizationDomain { Domain = domain, VerifiedAt = DateTimeOffset.UtcNow },
            new OrganizationDomain { Domain = "unproven.test" },
        ],
    });

    private async Task<AuthUser> SeedAccountAsync(
        string email, string? memberOf = null, bool closed = false, string? madeFor = null,
        OrganizationMembershipScim? link = null, string status = MembershipStatus.Active, params string[] roles)
    {
        var account = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            FirstName = "Given",
            LastName = "Family",
            EmailConfirmed = true,
            IsActive = !closed,
            OrganizationId = madeFor,
            SecurityStamp = "stamp",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await _factory.UserStore.CreateAsync(account);
        if (memberOf is not null)
        {
            _factory.OrganizationMembershipStore.With(memberOf, account.Id, status, roles);
            (await RowAsync(account.Id, memberOf))!.Scim = link;
        }

        await _factory.GrantStore.StoreAsync(new PersistedGrant
        {
            Key = $"refresh-{account.Id}",
            Type = "refresh_token",
            SubjectId = account.Id,
            ClientId = "app",
            Data = "{}",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
        });
        return account;
    }

    private Task<OrganizationMembership?> RowAsync(string userId, string organizationId = Acme) =>
        _factory.OrganizationMembershipStore.GetAsync(organizationId, userId);

    private async Task<AuthUser> AccountAsync(string userId) => (await _factory.UserStore.GetAsync(userId))!;

    private async Task<bool> HasGrantAsync(string userId) =>
        await _factory.GrantStore.GetAsync($"refresh-{userId}") is not null;

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }

    private static async Task RefusedAsync(Task<HttpResponseMessage> request, HttpStatusCode status, string? scimType)
    {
        var body = await OkAsync(request, status);
        Assert.Equal(scimType, body.TryGetProperty("scimType", out var type) ? type.GetString() : null);
    }

    // Each case is a map, the default role, the operations in order, and the roles left.
    [Fact]
    public async Task RemovingARoleName_TakesWhatItGave_WhenTheDirectoryNeverAssignedTheOtherNameOfIt()
    {
        _factory.Configuration["Scim:RoleMap:Owner:0"] = "Administrator";
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme, link: new() { UserName = "ada@acme.test" }, roles: ["Member"]);

        await OkAsync(PatchAsync(directory, person.Id, Add("roles", new[] { new { value = "orgadmin" } })));
        await OkAsync(PatchAsync(directory, person.Id, Remove("roles[value eq \"OrgAdmin\"]")));

        Assert.Equal(["Member"], (await RowAsync(person.Id))!.Roles);
    }

    [Fact]
    public async Task RemovingARoleName_TakesWhatItGave_FromAMemberTheDirectoryNeverLinked()
    {
        _factory.Configuration["Scim:RoleMap:Owner:0"] = "Administrator";
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme, link: null, roles: ["Member"]);

        await OkAsync(PatchAsync(directory, person.Id, Add("roles", new[] { new { value = "orgadmin" } })));
        await OkAsync(PatchAsync(directory, person.Id, Remove("roles[value eq \"OrgAdmin\"]")));

        Assert.Equal(["Member"], (await RowAsync(person.Id))!.Roles);
        // Keeping the names does not make them one the directory already has.
        await OkAsync(directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test" }), HttpStatusCode.Created);
    }

    [Fact]
    public async Task ARoleNameAddedEarlierInTheSamePatch_KeepsItsRole()
    {
        _factory.Configuration["Scim:RoleMap:Lead:0"] = "Editor";
        _factory.Configuration["Scim:RoleMap:Lead:1"] = "Reviewer";
        _factory.Configuration["Scim:RoleMap:Writer:0"] = "Editor";
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme, link: new() { UserName = "ada@acme.test" }, roles: ["Member"]);
        await OkAsync(PatchAsync(directory, person.Id, Replace("roles", new[] { new { value = "Lead" } })));

        await OkAsync(PatchAsync(directory, person.Id,
            Add("roles", new[] { new { value = "writer" } }), Remove("roles[value eq \"Lead\"]")));

        var row = (await RowAsync(person.Id))!;
        Assert.Equal(["Editor"], row.Roles);
        Assert.Equal(["Writer"], row.Scim!.RoleNames);
    }

    // primary is the first role the answer lists. A filter that cannot be told against the roles held is refused.
    [Theory]
    [InlineData("roles[primary eq \"false\"]", null)]
    [InlineData("roles[primary eq \"True\"]", null)]
    [InlineData("roles[type eq \"x\"]", "invalidFilter")]
    [InlineData("roles[value eq \"OrgAdmin\" and type eq \"x\"]", "invalidFilter")]
    public async Task RemovingRolesByAFilter_TakesOnlyWhatItSelects(string path, string? refused)
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme, link: new() { UserName = "ada@acme.test" }, roles: ["Administrator", "Member"]);
        var shown = (await OkAsync(directory.GetAsync($"{Users}/{person.Id}"))).GetProperty("roles").EnumerateArray()
            .Select(r => r.GetProperty("value").GetString() == "OrgAdmin" ? "Administrator" : "Member").ToList();

        if (refused is null)
            await OkAsync(PatchAsync(directory, person.Id, Remove(path)));
        else
            await RefusedAsync(PatchAsync(directory, person.Id, Remove(path)), HttpStatusCode.BadRequest, refused);

        string[] left = refused is not null ? ["Administrator", "Member"]
            : path.Contains("false", StringComparison.Ordinal) ? [shown[0]] : [shown[1]];
        Assert.Equal(left.Order(), (await RowAsync(person.Id))!.Roles.Order());
    }

    [Theory]
    [InlineData("roles[primary eq \"True\"]", "Member")]
    [InlineData("roles[primary eq \"false\"]", "Administrator")]
    public async Task APrimaryFilter_OnSomebodyWithOneRole(string path, string left)
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme, link: new() { UserName = "ada@acme.test" }, roles: ["Administrator"]);

        await OkAsync(PatchAsync(directory, person.Id, Remove(path)));

        Assert.Equal([left], (await RowAsync(person.Id))!.Roles);
    }

    private static object Add(string path, object value) => new { op = "add", path, value };

    private static object Remove(string path) => new { op = "remove", path };

    private static Task<HttpResponseMessage> PatchAsync(HttpClient directory, string id, params object[] operations) =>
        directory.PatchAsJsonAsync($"{Users}/{id}", new { Operations = operations });

    private static object Replace(string path, object value) => new { op = "Replace", path, value };

    private static async Task<string[]> ListedAsync(HttpClient directory, string query = "") =>
        [.. (await OkAsync(directory.GetAsync(Users + query))).GetProperty("Resources").EnumerateArray()
            .Select(r => r.GetProperty("userName").GetString()!)];

    // ----- whom it sees -----

    [Fact]
    public async Task TheList_IsTheOrganisationsMembers_HoweverTheyBecameOne()
    {
        var directory = await DirectoryAsync();
        await SeedAccountAsync("ada@acme.test", Acme);
        await SeedAccountAsync("guest@elsewhere.test", Acme, link: new() { UserName = "guest@acme.test", ExternalId = "ext-g" });
        await SeedAccountAsync("lin@labs.acme.test", Labs);
        await SeedAccountAsync("nobody@acme.test");
        // A membership whose account is gone is nobody.
        _factory.OrganizationMembershipStore.With(Acme, "gone");

        var listed = await OkAsync(directory.GetAsync(Users));

        Assert.Equal(2, listed.GetProperty("totalResults").GetInt32());
        Assert.Equal(["ada@acme.test", "guest@acme.test"], (await ListedAsync(directory)).Order());
    }

    [Fact]
    public async Task ThePages_ByStartIndexOrByCursor_MeetEveryMemberOnce()
    {
        var directory = await DirectoryAsync();
        for (var i = 0; i < 5; i++)
            await SeedAccountAsync($"p{i}@acme.test", Acme);

        var counted = new List<string>();
        for (var start = 1; start <= 5; start += 2)
            counted.AddRange(await ListedAsync(directory, $"?startIndex={start}&count=2"));
        Assert.Equal(5, counted.Distinct().Count());
        Assert.Equal(5, counted.Count);

        var followed = new List<string>();
        var query = "?count=2";
        while (true)
        {
            var page = await OkAsync(directory.GetAsync(Users + query));
            Assert.Equal(5, page.GetProperty("totalResults").GetInt32());
            followed.AddRange(page.GetProperty("Resources").EnumerateArray().Select(r => r.GetProperty("userName").GetString()!));
            if (!page.TryGetProperty("nextCursor", out var next))
                break;
            query = $"?count=2&cursor={Uri.EscapeDataString(next.GetString()!)}";
        }

        Assert.Equal(counted, followed);

        var total = await OkAsync(directory.GetAsync(Users + "?count=0"));
        Assert.Equal(5, total.GetProperty("totalResults").GetInt32());
        Assert.Equal(0, total.GetProperty("Resources").GetArrayLength());
    }

    [Fact]
    public async Task AMembershipWithNoAccount_IsLeftOutOfEveryPageAlike()
    {
        var directory = await DirectoryAsync();
        _factory.OrganizationMembershipStore.With(Acme, "0");
        for (var i = 0; i < 3; i++)
            await SeedAccountAsync($"p{i}@acme.test", Acme);

        var listed = new List<string>();
        foreach (var query in new[] { "?count=2", "?startIndex=3&count=2", "?startIndex=5", "?count=1&startIndex=2", "?count=0" })
        {
            var page = await OkAsync(directory.GetAsync(Users + query));
            Assert.Equal(3, page.GetProperty("totalResults").GetInt32());
            if (query is "?count=2" or "?startIndex=3&count=2")
                listed.AddRange(page.GetProperty("Resources").EnumerateArray().Select(r => r.GetProperty("userName").GetString()!));
        }

        Assert.Equal(["p0@acme.test", "p1@acme.test", "p2@acme.test"], listed.Order());
    }

    [Theory]
    [InlineData("userName eq \"GUEST@acme.test\"", "guest@acme.test")]
    // The link is what the directory calls the person, so an address it has another name for finds the member too.
    [InlineData("userName eq \"guest@elsewhere.test\"", "guest@acme.test")]
    [InlineData("userName eq \"lin@labs.acme.test\"")]
    [InlineData("externalId eq \"ext-g\"", "guest@acme.test")]
    [InlineData("externalId eq \"ext-l\"")]
    [InlineData("active eq false", "off@acme.test")]
    [InlineData("userName sw \"ada\" and active eq true", "ada@acme.test")]
    public async Task AFilter_FindsMembersOnly_AndTheLinkFirst(string filter, params string[] expected)
    {
        var directory = await DirectoryAsync();
        await SeedAccountAsync("ada@acme.test", Acme);
        await SeedAccountAsync("guest@elsewhere.test", Acme, link: new() { UserName = "guest@acme.test", ExternalId = "ext-g" });
        await SeedAccountAsync("off@acme.test", Acme, status: MembershipStatus.Invited);
        await SeedAccountAsync("lin@labs.acme.test", Labs, link: new() { UserName = "lin@labs.acme.test", ExternalId = "ext-l" });

        Assert.Equal(expected, await ListedAsync(directory, $"?filter={Uri.EscapeDataString(filter)}"));
    }

    [Theory]
    [InlineData("?filter=userName%20zz%20%22a%22", "invalidFilter")]
    [InlineData("?startIndex=x", "invalidValue")]
    [InlineData("?count=-1", "invalidValue")]
    [InlineData("?cursor=%25%25", "invalidCursor")]
    public async Task AListingThatCannotBeRead_Is400(string query, string scimType) =>
        await RefusedAsync((await DirectoryAsync()).GetAsync(Users + query), HttpStatusCode.BadRequest, scimType);

    [Theory]
    [InlineData("GET", "")]
    [InlineData("PUT", """{"userName":"x@acme.test"}""")]
    // Nor is a body it would refuse for a member told apart.
    [InlineData("PUT", """{"userName":""")]
    [InlineData("PATCH", """{"Operations":[{"op":"replace","path":"active","value":false}]}""")]
    [InlineData("DELETE", "")]
    public async Task ByItsId_SomebodyElsesPerson_Is404_AndIsNotTouched(string method, string body)
    {
        CloseAccounts();
        var directory = await DirectoryAsync();
        // In Acme's own domain, and so its to manage if they were a member.
        var person = await SeedAccountAsync("ada@acme.test", Labs, madeFor: Acme);

        async Task<string> AnswerAsync(string id)
        {
            var response = await directory.SendAsync(new HttpRequestMessage(new HttpMethod(method), $"{Users}/{id}")
            {
                Content = body.Length == 0 ? null : new StringContent(body, Encoding.UTF8, "application/json"),
            });
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            return (await response.Content.ReadAsStringAsync()).Replace(id, "", StringComparison.Ordinal);
        }

        Assert.Equal(await AnswerAsync("no-such-person"), await AnswerAsync(person.Id));
        Assert.True((await AccountAsync(person.Id)).IsActive);
        Assert.Equal(MembershipStatus.Active, (await RowAsync(person.Id, Labs))!.Status);
        Assert.Null(await RowAsync(person.Id));
    }

    // ----- taking people in -----

    [Fact]
    public async Task ACreate_MakesTheAccountAndTheMembership()
    {
        var directory = await DirectoryAsync();

        var made = await OkAsync(directory.PostAsJsonAsync(Users, new
        {
            userName = "Ada@Acme.test",
            externalId = "ext-1",
            active = true,
            displayName = "Ada King Lovelace",
            preferredLanguage = "en-AU",
            roles = new[] { new { value = "orgadmin", primary = true } },
            phoneNumbers = new[] { new { value = "1" } },
        }), HttpStatusCode.Created);

        var id = made.GetProperty("id").GetString()!;
        Assert.Equal("Ada@Acme.test", made.GetProperty("userName").GetString());
        Assert.Equal("OrgAdmin", Assert.Single(made.GetProperty("roles").EnumerateArray()).GetProperty("value").GetString());

        var account = await AccountAsync(id);
        Assert.Equal("ada@acme.test", account.Email);
        Assert.True(account.EmailConfirmed);
        Assert.Equal(("Ada", "King Lovelace", "en-AU"), (account.FirstName, account.LastName, account.Locale));
        Assert.Equal(Acme, account.OrganizationId);
        Assert.Null(account.ScimProvisionedByClientId);

        var row = (await RowAsync(id))!;
        Assert.Equal(MembershipStatus.Active, row.Status);
        Assert.Equal(["Administrator"], row.Roles);
        Assert.Equal(("Ada@Acme.test", "ext-1", true), (row.Scim!.UserName, row.Scim.ExternalId, row.Scim.CreatedAccount));

        Assert.Equal([id], _factory.Provisioning.Provisioned);
        Assert.Equal(id, Assert.Single(_factory.AuthHook.UserCreations).UserId);
        Assert.Equal(["scim.organization_member_added", "scim.user_created"], _factory.AuditLog.EntryRows
            .Where(e => e.OrganizationId == Acme).Select(e => e.Action));
    }

    // Entra's mailNickname for a guest holds '#', and an immutable id sent in base64 holds '/'. Here the value is
    // kept on the membership and compared, and is no storage key.
    [Theory]
    [InlineData("ada_example.com#EXT#")]
    [InlineData("a/b+c\\d?==")]
    public async Task AnExternalIdNoKeyCouldHold_IsProvisionedFoundAndTurnedOff(string externalId)
    {
        var directory = await DirectoryAsync();

        var made = await OkAsync(directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test", externalId }), HttpStatusCode.Created);
        var id = made.GetProperty("id").GetString()!;
        Assert.Equal(externalId, made.GetProperty("externalId").GetString());
        Assert.Equal(["ada@acme.test"], await ListedAsync(directory, $"?filter={Uri.EscapeDataString($"externalId eq \"{externalId.Replace("\\", "\\\\")}\"")}"));

        await OkAsync(PatchAsync(directory, id, Replace("externalId", externalId), Replace("active", "False")));

        Assert.Equal(MembershipStatus.Suspended, (await RowAsync(id))!.Status);
    }

    [Theory]
    [InlineData("a\u0001b")]
    [InlineData(null)]
    public async Task AnExternalIdTooLongOrWithAControlCharacter_IsRefused(string? externalId) =>
        await RefusedAsync(
            (await DirectoryAsync()).PostAsJsonAsync(Users, new { userName = "ada@acme.test", externalId = externalId ?? new string('x', 257) }),
            HttpStatusCode.BadRequest, "invalidValue");

    [Theory]
    [InlineData("ada@acme.test", true)]
    [InlineData("ada@eng.acme.test", true)]
    // Acme's domain holds it too, but another organisation's longer one holds it more closely.
    [InlineData("ada@labs.acme.test", false)]
    [InlineData("ada@elsewhere.test", false)]
    [InlineData("ada@unproven.test", false)]
    [InlineData("ada@notacme.test", false)]
    public async Task AUserName_MustBeInADomainTheOrganisationHolds(string userName, bool taken)
    {
        var directory = await DirectoryAsync();
        var request = directory.PostAsJsonAsync(Users, new { userName, emails = new[] { new { value = "a@acme.test", type = "work" } } });

        if (taken)
        {
            await OkAsync(request, HttpStatusCode.Created);
            return;
        }

        var refused = await OkAsync(request, HttpStatusCode.BadRequest);
        Assert.Equal("invalidValue", refused.GetProperty("scimType").GetString());
        Assert.Contains($"'{userName.Split('@')[1]}'", refused.GetProperty("detail").GetString());
        Assert.Null(await _factory.UserStore.FindByEmailAsync("a@acme.test"));
        Assert.Empty(_factory.Provisioning.Provisioned);
    }

    [Fact]
    public async Task ATokensOwnDomains_StillBindIt()
    {
        var directory = await DirectoryAsync(Acme, "eng.acme.test");

        await RefusedAsync(directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test" }), HttpStatusCode.BadRequest, "invalidValue");
        await OkAsync(directory.PostAsJsonAsync(Users, new { userName = "ada@eng.acme.test" }), HttpStatusCode.Created);
    }

    // The operator's bound is per client, and an organisation-scoped token still has one. A token bound sharing no
    // domain with it lets no address through.
    [Fact]
    public async Task ATokenBoundSharingNoDomainWithTheClientsBound_LetsNoAddressThrough()
    {
        _factory.Configuration[$"Scim:Clients:client-{Acme}:AllowedEmailDomains:0"] = "other.test";
        var directory = await DirectoryAsync(Acme, "acme.test");
        var person = await SeedAccountAsync("ada@acme.test", Acme, madeFor: Acme,
            link: new() { UserName = "ada@acme.test", CreatedAccount = true });

        await RefusedAsync(directory.PostAsJsonAsync(Users, new { userName = "new@acme.test" }), HttpStatusCode.BadRequest, "invalidValue");
        await OkAsync(PatchAsync(directory, person.Id, Replace("userName", "ada.new@acme.test")));

        Assert.Equal("ada@acme.test", (await AccountAsync(person.Id)).Email);
    }

    [Fact]
    public async Task AnAddressOutsideTheDomain_IsKept_ButNotVouchedFor()
    {
        var directory = await DirectoryAsync();

        var made = await OkAsync(directory.PostAsJsonAsync(Users, new
        {
            userName = "ada@acme.test",
            emails = new[] { new { value = "ada@elsewhere.test", type = "work", primary = true } },
        }), HttpStatusCode.Created);

        var account = await AccountAsync(made.GetProperty("id").GetString()!);
        Assert.Equal("ada@elsewhere.test", account.Email);
        Assert.False(account.EmailConfirmed);
    }

    // Labs holds labs.acme.test; nobody holds elsewhere.test.
    [Theory]
    [InlineData("lin@labs.acme.test", null)]
    [InlineData("lin@elsewhere.test", Acme)]
    public async Task ANewAccount_IsNotTheOrganisations_WhereItsAddressIsAnothersDomain(string email, string? organizationId)
    {
        var directory = await DirectoryAsync();

        var made = await OkAsync(directory.PostAsJsonAsync(Users, new
        {
            userName = "lin@acme.test",
            emails = new[] { new { value = email, primary = true } },
            roles = new[] { new { value = "OrgAdmin" } },
        }), HttpStatusCode.Created);

        var account = await AccountAsync(made.GetProperty("id").GetString()!);
        Assert.Equal(email, account.Email);
        Assert.False(account.EmailConfirmed);
        Assert.Equal(organizationId, account.OrganizationId);
        var row = (await RowAsync(account.Id))!;
        Assert.True(row.Scim!.CreatedAccount);
        Assert.Equal("lin@acme.test", row.Scim.UserName);
        Assert.Equal(["Administrator"], row.Roles);
    }

    [Theory]
    [InlineData("PATCH", "lin@labs.acme.test", false)]
    [InlineData("PUT", "lin@labs.acme.test", false)]
    [InlineData("PATCH", "lin@elsewhere.test", true)]
    [InlineData("PUT", "lin@elsewhere.test", true)]
    public async Task AnAccountTheDirectoryMade_IsNotMovedOntoAnothersAddress_AndTheRestApplies(
        string verb, string email, bool written)
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme, madeFor: Acme,
            link: new() { UserName = "ada@acme.test", CreatedAccount = true }, roles: ["Member"]);
        var emails = new[] { new { value = email, primary = true } };
        var roles = new[] { new { value = "OrgAdmin" } };
        var name = new { givenName = "New", familyName = "Name" };

        var response = verb == "PUT"
            ? directory.PutAsJsonAsync($"{Users}/{person.Id}",
                new { userName = "ada.new@acme.test", externalId = "ext-1", name, emails, roles, active = false })
            : PatchAsync(directory, person.Id,
                Replace("userName", "ada.new@acme.test"), Replace("externalId", "ext-1"), Replace("name", name),
                Replace("emails", emails), Replace("roles", roles), Replace("active", false));
        await OkAsync(response);

        var account = await AccountAsync(person.Id);
        Assert.Equal(written ? email : "ada@acme.test", account.Email);
        Assert.Equal(written ? "New" : "Given", account.FirstName);
        var row = (await RowAsync(person.Id))!;
        Assert.Equal(MembershipStatus.Suspended, row.Status);
        Assert.Equal(["Administrator"], row.Roles);
        Assert.Equal("ada.new@acme.test", row.Scim!.UserName);
        Assert.Equal("ext-1", row.Scim.ExternalId);
    }

    [Theory]
    [InlineData("lin@labs.acme.test", false)]
    [InlineData("lin@elsewhere.test", true)]
    public async Task AnAccountTheDirectoryMade_IsNotRenamed_WhileAnotherHoldsItsAddress(string email, bool written)
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync(email, Acme,
            link: new() { UserName = "lin@acme.test", CreatedAccount = true });

        await OkAsync(PatchAsync(directory, person.Id, Replace("name.givenName", "New")));

        Assert.Equal(written ? "New" : "Given", (await AccountAsync(person.Id)).FirstName);
    }

    [Theory]
    [InlineData("ada@acme.test", null)]
    [InlineData("ada@elsewhere.test", Acme)]
    public async Task SomebodyWithAnAccountTheOrganisationMayTakeIn_Joins(string email, string? madeFor)
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync(email, Labs, madeFor: madeFor);

        var joined = await OkAsync(PostAsync(), HttpStatusCode.Created);

        Assert.Equal(person.Id, joined.GetProperty("id").GetString());
        var row = (await RowAsync(person.Id))!;
        Assert.Equal((MembershipStatus.Active, false), (row.Status, row.Scim!.CreatedAccount));
        Assert.Equal(["Member"], row.Roles);
        Assert.Empty(_factory.AuthHook.UserCreations);

        // Sent again: known by now.
        await RefusedAsync(PostAsync(), HttpStatusCode.Conflict, "uniqueness");

        Task<HttpResponseMessage> PostAsync() => directory.PostAsJsonAsync(Users, new
        {
            userName = "ada@acme.test",
            emails = new[] { new { value = email, type = "work" } },
            active = true,
        });
    }

    [Fact]
    public async Task AStrangersAccount_IsNotTakenOver()
    {
        var directory = await DirectoryAsync();
        var stranger = await SeedAccountAsync("lin@labs.acme.test", Labs, madeFor: Labs);

        await RefusedAsync(directory.PostAsJsonAsync(Users, new
        {
            userName = "lin@acme.test",
            emails = new[] { new { value = stranger.Email, type = "work" } },
            name = new { givenName = "Mine" },
        }), HttpStatusCode.Conflict, "uniqueness");

        Assert.Null(await RowAsync(stranger.Id));
        Assert.Equal("Given", (await AccountAsync(stranger.Id)).FirstName);
        Assert.Empty(_factory.Provisioning.Provisioned);
    }

    [Fact]
    public async Task AMemberTheDirectoryDidNotMake_IsLinked_AndKeepsTheirOwnRoles()
    {
        var directory = await DirectoryAsync();
        var owner = await SeedAccountAsync("ada@acme.test", Acme, roles: ["AccountOwner"]);

        var linked = await OkAsync(directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test", externalId = "ext-1" }), HttpStatusCode.Created);

        Assert.Equal("User", Assert.Single(linked.GetProperty("roles").EnumerateArray()).GetProperty("value").GetString());
        var row = (await RowAsync(owner.Id))!;
        Assert.Equal(["AccountOwner", "Member"], row.Roles);
        Assert.Equal(("ext-1", false), (row.Scim!.ExternalId, row.Scim.CreatedAccount));
        Assert.True(_factory.AuditLog.Has("scim.organization_member_linked"));
        // Active already, so nobody was let in.
        Assert.Empty(_factory.Provisioning.Provisioned);
    }

    [Fact]
    public async Task SomebodyCreatedTurnedOff_IsSuspended_AndNoAppIsAsked()
    {
        CloseAccounts();
        var directory = await DirectoryAsync();

        var made = await OkAsync(directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test", active = "False" }), HttpStatusCode.Created);

        Assert.False(made.GetProperty("active").GetBoolean());
        var id = made.GetProperty("id").GetString()!;
        Assert.Equal(MembershipStatus.Suspended, (await RowAsync(id))!.Status);
        Assert.False((await AccountAsync(id)).IsActive);
        Assert.Empty(_factory.Provisioning.Provisioned);
    }

    [Fact]
    public async Task TwoRequestsForOnePerson_WhileTheAppsAreAsked_MakeOneAccountAndOneMember()
    {
        var directory = await DirectoryAsync();
        HttpStatusCode? second = null;
        _factory.Provisioning.OnProvision = async _ =>
        {
            _factory.Provisioning.OnProvision = null;
            second = (await PostAsync()).StatusCode;
        };

        var first = await OkAsync(PostAsync(), HttpStatusCode.Created);

        Assert.Equal(HttpStatusCode.Created, second);
        var row = Assert.Single(await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme));
        Assert.Equal(first.GetProperty("id").GetString(), row.UserId);
        Assert.True(row.Scim!.CreatedAccount);

        Task<HttpResponseMessage> PostAsync() =>
            directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test", externalId = "ext-1", active = true });
    }

    [Fact]
    public async Task NamesTheOrganisationAlreadyUses_AreRefused_AndAnotherOrganisationsAreNot()
    {
        var directory = await DirectoryAsync();
        var labs = await DirectoryAsync(Labs);
        await OkAsync(labs.PostAsJsonAsync(Users, new { userName = "lin@labs.acme.test", externalId = "ext-1" }), HttpStatusCode.Created);

        var ada = (await OkAsync(directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test", externalId = "ext-1" }), HttpStatusCode.Created))
            .GetProperty("id").GetString()!;
        await SeedAccountAsync("bob@acme.test", Acme);

        await RefusedAsync(directory.PostAsJsonAsync(Users, new { userName = "eve@acme.test", externalId = "ext-1" }), HttpStatusCode.Conflict, "uniqueness");
        await RefusedAsync(directory.PostAsJsonAsync(Users, new
        {
            userName = "ADA@acme.test",
            emails = new[] { new { value = "second@acme.test", type = "work" } },
        }), HttpStatusCode.Conflict, "uniqueness");
        // A member nobody linked is known by their address.
        await RefusedAsync(PatchAsync(directory, ada, Replace("userName", "bob@acme.test")), HttpStatusCode.Conflict, "uniqueness");
        await OkAsync(PatchAsync(directory, ada, Replace("userName", "ADA@acme.test"), Replace("externalId", "ext-1")));
    }

    // ----- turning people off and on -----

    [Theory]
    [InlineData("PATCH", "userName")]
    [InlineData("PATCH", "externalId")]
    [InlineData("PUT", "userName")]
    [InlineData("PUT", "externalId")]
    public async Task ADeactivation_IsNotRefused_ForANameAnotherMemberHas(string verb, string attribute)
    {
        CloseAccounts();
        var directory = await DirectoryAsync();
        await SeedAccountAsync("bob@acme.test", Acme,
            link: new() { UserName = "bob@acme.test", ExternalId = "ext-bob" });
        var person = await SeedAccountAsync("ada@acme.test", Acme,
            link: new() { UserName = "ada@acme.test", ExternalId = "ext-ada" });
        var userName = attribute == "userName" ? "bob@acme.test" : "ada@acme.test";
        var externalId = attribute == "externalId" ? "ext-bob" : "ext-ada";

        Task<HttpResponseMessage> SendAsync(bool off)
        {
            if (verb == "PATCH")
            {
                var operations = new List<object> { Replace("userName", userName), Replace("externalId", externalId) };
                if (off) operations.Add(Replace("active", false));
                return PatchAsync(directory, person.Id, [.. operations]);
            }
            var body = new Dictionary<string, object> { ["userName"] = userName, ["externalId"] = externalId };
            if (off) body["active"] = false;
            return directory.PutAsJsonAsync($"{Users}/{person.Id}", body);
        }

        await RefusedAsync(SendAsync(off: false), HttpStatusCode.Conflict, "uniqueness");
        var answer = await OkAsync(SendAsync(off: true));

        Assert.False(answer.GetProperty("active").GetBoolean());
        Assert.Equal("ada@acme.test", answer.GetProperty("userName").GetString());
        Assert.Equal("ext-ada", answer.GetProperty("externalId").GetString());
        var row = (await RowAsync(person.Id))!;
        Assert.Equal(
            (MembershipStatus.Suspended, "ada@acme.test", "ext-ada"),
            (row.Status, row.Scim!.UserName, row.Scim.ExternalId));
        var account = await AccountAsync(person.Id);
        Assert.Equal((false, "ada@acme.test"), (account.IsActive, account.Email));
    }

    [Fact]
    public async Task ByDefault_ActiveIsTheMembershipAlone()
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme);

        Assert.False((await OkAsync(PatchAsync(directory, person.Id, Replace("active", "False")))).GetProperty("active").GetBoolean());
        Assert.Equal(MembershipStatus.Suspended, (await RowAsync(person.Id))!.Status);

        var account = await AccountAsync(person.Id);
        Assert.Equal((true, "stamp"), (account.IsActive, account.SecurityStamp));
        Assert.True(await HasGrantAsync(person.Id));

        Assert.True((await OkAsync(PatchAsync(directory, person.Id, Replace("active", true)))).GetProperty("active").GetBoolean());
        Assert.Equal([person.Id], _factory.Provisioning.Provisioned);
    }

    [Theory]
    [InlineData("PATCH")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task WhereTheHostAsksForIt_TheAccountIsClosedToo_AndOpenedAgain(string verb)
    {
        CloseAccounts();
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme);

        await OkAsync(verb switch
        {
            "PATCH" => PatchAsync(directory, person.Id, Replace("active", false)),
            "PUT" => directory.PutAsJsonAsync($"{Users}/{person.Id}", new { userName = "ada@acme.test", active = false }),
            _ => directory.DeleteAsync($"{Users}/{person.Id}"),
        }, verb == "DELETE" ? HttpStatusCode.NoContent : HttpStatusCode.OK);

        var closed = await AccountAsync(person.Id);
        Assert.False(closed.IsActive);
        Assert.NotEqual("stamp", closed.SecurityStamp);
        Assert.Null(closed.ScimDeletedAt);
        Assert.False(await HasGrantAsync(person.Id));

        await OkAsync(verb == "DELETE"
            ? directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test", active = true })
            : PatchAsync(directory, person.Id, Replace("active", true)),
            verb == "DELETE" ? HttpStatusCode.Created : HttpStatusCode.OK);

        Assert.True((await AccountAsync(person.Id)).IsActive);
        Assert.Equal(MembershipStatus.Active, (await RowAsync(person.Id))!.Status);
        Assert.Equal([person.Id], _factory.Provisioning.Provisioned);
    }

    [Theory]
    // In another organisation's domain: whatever the directory calls them and whoever made the account.
    [InlineData("lin@labs.acme.test", Acme, true, false)]
    // In nobody's: whoever made the account.
    [InlineData("guest@elsewhere.test", null, true, true)]
    [InlineData("guest@elsewhere.test", Acme, false, true)]
    [InlineData("guest@elsewhere.test", Labs, false, false)]
    [InlineData("ada@acme.test", Labs, false, true)]
    public async Task OnlyAnAccountTheOrganisationManages_IsClosedOrOpened(string email, string? madeFor, bool madeByDirectory, bool manages)
    {
        CloseAccounts();
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync(email, Acme, madeFor: madeFor, link: new() { UserName = "p@acme.test", CreatedAccount = madeByDirectory });

        await OkAsync(PatchAsync(directory, person.Id, Replace("active", false)));
        Assert.Equal(MembershipStatus.Suspended, (await RowAsync(person.Id))!.Status);
        Assert.Equal(!manages, (await AccountAsync(person.Id)).IsActive);
        Assert.Equal(!manages, await HasGrantAsync(person.Id));

        // Closed by whoever, from here on.
        var account = await AccountAsync(person.Id);
        account.IsActive = false;
        await _factory.UserStore.UpdateAsync(account);

        var answer = await OkAsync(PatchAsync(directory, person.Id, Replace("active", true)));
        Assert.Equal(MembershipStatus.Active, (await RowAsync(person.Id))!.Status);
        Assert.Equal(manages, (await AccountAsync(person.Id)).IsActive);
        Assert.Equal(manages, answer.GetProperty("active").GetBoolean());
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("never a member")]
    public async Task APostThatAddsSomebody_AndDoesNotMentionActive_LetsThemInWhole(string what)
    {
        CloseAccounts();
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", what == "deleted" ? Acme : null, closed: what != "deleted");
        if (what == "deleted")
            await OkAsync(directory.DeleteAsync($"{Users}/{person.Id}"), HttpStatusCode.NoContent);
        Assert.False((await AccountAsync(person.Id)).IsActive);

        var answer = await OkAsync(directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test" }), HttpStatusCode.Created);

        Assert.Equal(person.Id, answer.GetProperty("id").GetString());
        Assert.True(answer.GetProperty("active").GetBoolean());
        Assert.True((await AccountAsync(person.Id)).IsActive);
        Assert.Equal(MembershipStatus.Active, (await RowAsync(person.Id))!.Status);
        Assert.Equal([person.Id], _factory.Provisioning.Provisioned);
    }

    [Theory]
    [InlineData(MembershipStatus.Active)]
    [InlineData(MembershipStatus.Suspended)]
    public async Task AWriteToAMemberThatDoesNotMentionActive_ChangesNeither(string status)
    {
        CloseAccounts();
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme, closed: true, status: status);

        await OkAsync(directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test" }), HttpStatusCode.Created);
        await OkAsync(PatchAsync(directory, person.Id, Replace("name.givenName", "Ada")));
        await OkAsync(directory.PutAsJsonAsync($"{Users}/{person.Id}", new { userName = "ada@acme.test" }));

        Assert.False((await AccountAsync(person.Id)).IsActive);
        Assert.Equal(status, (await RowAsync(person.Id))!.Status);
        Assert.Empty(_factory.Provisioning.Provisioned);
    }

    [Fact]
    public async Task ADelete_EndsTheMembershipAndItsPlacesInTheOrganisationsGroups_AndKeepsTheAccount()
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme);
        await SeedAccountAsync("bob@acme.test", Acme);
        foreach (var owner in new[] { "organization:" + Acme, "organization:" + Labs, "a-client" })
            await _factory.ScimGroupStore.CreateAsync(new ScimGroup
            {
                Id = owner, DisplayName = owner, OrganizationId = owner, MemberUserIds = [person.Id, "other"],
            });

        await OkAsync(directory.DeleteAsync($"{Users}/{person.Id}"), HttpStatusCode.NoContent);

        Assert.Null(await RowAsync(person.Id));
        Assert.True((await AccountAsync(person.Id)).IsActive);
        Assert.Equal(["other"], (await _factory.ScimGroupStore.GetAsync("organization:" + Acme))!.MemberUserIds);
        Assert.Contains(person.Id, (await _factory.ScimGroupStore.GetAsync("organization:" + Labs))!.MemberUserIds);
        Assert.Contains(person.Id, (await _factory.ScimGroupStore.GetAsync("a-client"))!.MemberUserIds);
        Assert.Empty(_factory.AuthHook.UserDeletions);
        Assert.Contains(_factory.AuditLog.EntryRows, e => e is { Action: "scim.user_deleted", OrganizationId: Acme });

        await RefusedAsync(directory.DeleteAsync($"{Users}/{person.Id}"), HttpStatusCode.NotFound, "invalidValue");
    }

    // The retry finds the account closed already and changes nothing on it, so the request that closed it has to
    // tell the host, whatever became of the rest of it.
    [Theory]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task AClosedAccount_IsToldToTheHost_WhenTheMembershipWriteFails(string method)
    {
        CloseAccounts();
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme);
        Task<HttpResponseMessage> Send() => method == "DELETE"
            ? directory.DeleteAsync($"{Users}/{person.Id}")
            : PatchAsync(directory, person.Id, Replace("active", false));
        _members!.FailWrites = 1;

        await Assert.ThrowsAnyAsync<Exception>(async () => (await Send()).EnsureSuccessStatusCode());

        Assert.False((await AccountAsync(person.Id)).IsActive);
        Assert.Equal(person.Id, Assert.Single(_factory.AuthHook.UserUpdates).UserId);
        Assert.True((await Send()).IsSuccessStatusCode);
        Assert.Single(_factory.AuthHook.UserUpdates);
    }

    [Fact]
    public async Task ADelete_IsToldOnATokenTheCallerCannotCancel()
    {
        CloseAccounts();
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme);

        await OkAsync(directory.DeleteAsync($"{Users}/{person.Id}"), HttpStatusCode.NoContent);

        Assert.Single(_factory.AuthHook.UserUpdates);
        Assert.False(_factory.AuthHook.UpdateCouldBeCancelled);
    }

    // ----- what reaches the account -----

    [Fact]
    public async Task ANameWeMayNotWrite_IsNotApplied_AndTheRestIs()
    {
        var directory = await DirectoryAsync();
        var guest = await SeedAccountAsync("lin@labs.acme.test", Acme);
        _factory.OrganizationMembershipStore.With(Labs, guest.Id);

        var answer = await OkAsync(PatchAsync(directory, guest.Id,
            Replace("name.givenName", "Mine"),
            Replace("emails[type eq \"work\"].value", "mine@acme.test"),
            Replace("externalId", "ext-1"),
            Replace("userName", "lin@acme.test"),
            Replace("roles[primary eq \"true\"].value", "OrgAdmin"),
            Replace("active", false)));

        Assert.Equal("Given", answer.GetProperty("name").GetProperty("givenName").GetString());
        var account = await AccountAsync(guest.Id);
        Assert.Equal(("Given", "lin@labs.acme.test"), (account.FirstName, account.Email));
        var row = (await RowAsync(guest.Id))!;
        Assert.Equal(("lin@acme.test", "ext-1"), (row.Scim!.UserName, row.Scim.ExternalId));
        Assert.Equal((MembershipStatus.Suspended, "Administrator"), (row.Status, Assert.Single(row.Roles)));
        Assert.Empty(_factory.AuthHook.UserUpdates);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AnAccountTheDirectoryMade_IsItsToWrite_WhileNobodyElseHasThePerson(bool memberElsewhere, bool written)
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("p@elsewhere.test", Acme, link: new() { UserName = "p@acme.test", CreatedAccount = true });
        if (memberElsewhere)
            _factory.OrganizationMembershipStore.With(Labs, person.Id);

        await OkAsync(PatchAsync(directory, person.Id, Replace("name.familyName", "New")));

        Assert.Equal(written ? "New" : "Family", (await AccountAsync(person.Id)).LastName);
    }

    [Fact]
    public async Task TheAddressFollowsTheUserName_OnlyWhereTheyWereTheSame()
    {
        var directory = await DirectoryAsync();
        var same = await SeedAccountAsync("ada@acme.test", Acme);
        var apart = await SeedAccountAsync("bob@acme.test", Acme, link: new() { UserName = "robert@acme.test" });

        await OkAsync(PatchAsync(directory, same.Id, Replace("userName", "Ada.King@acme.test")));
        await OkAsync(PatchAsync(directory, apart.Id, Replace("userName", "rob@acme.test")));

        Assert.Equal("ada.king@acme.test", (await AccountAsync(same.Id)).Email);
        Assert.Equal("bob@acme.test", (await AccountAsync(apart.Id)).Email);
        Assert.Equal("rob@acme.test", (await RowAsync(apart.Id))!.Scim!.UserName);
    }

    [Fact]
    public async Task ALeaverIsTurnedOff_EvenWithAnAddressSomebodyElseHas()
    {
        var directory = await DirectoryAsync();
        var leaver = await SeedAccountAsync("ada@acme.test", Acme);
        await SeedAccountAsync("taken@acme.test");
        object[] changes = [Replace("emails[type eq \"work\"].value", "taken@acme.test"), Replace("name.givenName", "Left")];

        await RefusedAsync(PatchAsync(directory, leaver.Id, changes), HttpStatusCode.Conflict, "uniqueness");
        Assert.Equal("Given", (await AccountAsync(leaver.Id)).FirstName);

        await OkAsync(PatchAsync(directory, leaver.Id, [.. changes, Replace("active", false)]));
        var account = await AccountAsync(leaver.Id);
        Assert.Equal(("Left", "ada@acme.test"), (account.FirstName, account.Email));
        Assert.Equal(MembershipStatus.Suspended, (await RowAsync(leaver.Id))!.Status);
    }

    [Theory]
    [InlineData("taken@acme.test")]
    [InlineData("taken@elsewhere.test")]
    [InlineData("not-an-address")]
    public async Task AnAddressForSomebodyWeMayNotWrite_IsNotApplied_WhateverItIs(string address)
    {
        var directory = await DirectoryAsync();
        await SeedAccountAsync("taken@acme.test");
        await SeedAccountAsync("taken@elsewhere.test");
        var guest = await SeedAccountAsync("lin@labs.acme.test", Acme);
        _factory.OrganizationMembershipStore.With(Labs, guest.Id);
        var email = Replace("emails[type eq \"work\"].value", address);

        // Not refused: a 409 would tell this organisation that the address has an account, and a 400 would lose
        // what stands beside it.
        await OkAsync(PatchAsync(directory, guest.Id, email));
        await OkAsync(PatchAsync(directory, guest.Id, email, Replace("name.givenName", "Mine"), Replace("roles[primary eq \"true\"].value", "OrgAdmin")));
        Assert.Equal((MembershipStatus.Active, "Administrator"), ((await RowAsync(guest.Id))!.Status, Assert.Single((await RowAsync(guest.Id))!.Roles)));

        await OkAsync(PatchAsync(directory, guest.Id, email, Replace("active", false)));
        await OkAsync(directory.PutAsJsonAsync($"{Users}/{guest.Id}", new { userName = "lin@acme.test", emails = new[] { new { value = address } }, active = false }));
        Assert.Equal(MembershipStatus.Suspended, (await RowAsync(guest.Id))!.Status);

        var account = await AccountAsync(guest.Id);
        Assert.Equal(("Given", "lin@labs.acme.test"), (account.FirstName, account.Email));
        Assert.Empty(_factory.AuthHook.UserUpdates);
    }

    [Fact]
    public async Task AMalformedAddress_ForSomebodyWeMayWrite_IsRefused_UnlessTheyAreTurnedOff()
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme);
        object[] changes = [Replace("emails[type eq \"work\"].value", "not-an-address"), Replace("name.givenName", "Left")];

        await RefusedAsync(PatchAsync(directory, person.Id, changes), HttpStatusCode.BadRequest, "invalidValue");
        Assert.Equal("Given", (await AccountAsync(person.Id)).FirstName);

        await OkAsync(PatchAsync(directory, person.Id, [.. changes, Replace("active", false)]));
        Assert.Equal(("Left", "ada@acme.test"), ((await AccountAsync(person.Id)).FirstName, (await AccountAsync(person.Id)).Email));
    }

    [Theory]
    [InlineData("""{"displayName":"Ada King Noel","name":{"formatted":"Someone Else"}}""", "Ada", "King Noel")]
    [InlineData("""{"name":{"formatted":"Ada King Noel"}}""", "Ada", "King Noel")]
    [InlineData("""{"name":{"formatted":"Someone Else","familyName":"Lovelace"}}""", "Someone", "Lovelace")]
    [InlineData("""{"name":{"formatted":"Someone Else","givenName":"Ada","familyName":"Lovelace"}}""", "Ada", "Lovelace")]
    public async Task AMissingName_ComesFromTheDisplayName_ElseFromTheFormattedOne(string names, string given, string family)
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("bob@acme.test", Acme);

        var made = await OkAsync(SendAsync(HttpMethod.Post, Users, "new@acme.test"), HttpStatusCode.Created);
        await OkAsync(SendAsync(HttpMethod.Put, $"{Users}/{person.Id}", "bob@acme.test"));

        foreach (var id in new[] { made.GetProperty("id").GetString()!, person.Id })
            Assert.Equal((given, family), ((await AccountAsync(id)).FirstName, (await AccountAsync(id)).LastName));

        // Nobody has lost a name, so there is none to fill in.
        await OkAsync(PatchAsync(directory, person.Id, Replace("name.formatted", "Not Taken")));
        Assert.Equal((given, family), ((await AccountAsync(person.Id)).FirstName, (await AccountAsync(person.Id)).LastName));

        Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string userName) =>
            directory.SendAsync(new HttpRequestMessage(method, url)
            {
                Content = new StringContent($$"""{"userName":"{{userName}}",{{names[1..]}}""", Encoding.UTF8, "application/scim+json"),
            });
    }

    [Fact]
    public async Task AReplace_ClearsWhatItLeavesOut_ButNotTheRolesOrTheState()
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme,
            link: new() { UserName = "ada@acme.test", ExternalId = "ext-1" }, status: MembershipStatus.Suspended, roles: ["Administrator"]);

        await OkAsync(directory.PutAsJsonAsync($"{Users}/{person.Id}", new { userName = "ada@acme.test", name = new { givenName = "Ada" } }));

        var account = await AccountAsync(person.Id);
        Assert.Equal(("Ada", null), (account.FirstName, account.LastName));
        var row = (await RowAsync(person.Id))!;
        Assert.Null(row.Scim!.ExternalId);
        Assert.Equal((MembershipStatus.Suspended, "Administrator"), (row.Status, Assert.Single(row.Roles)));
    }

    [Theory]
    [InlineData("""{"Operations":[{"op":"replace","path":"active","value":"perhaps"}]}""", "invalidValue")]
    [InlineData("""{"Operations":[{"op":"replace","path":"active","value":null}]}""", "invalidValue")]
    [InlineData("""{"Operations":[{"op":"replace","path":"userName","value":" "}]}""", "invalidValue")]
    [InlineData("""{"Operations":[{"op":"replace","path":"externalId","value":"a\u0000b"}]}""", "invalidValue")]
    [InlineData("""{"Operations":[{"op":"remove","path":"userName"}]}""", "mutability")]
    [InlineData("""{"Operations":[{"op":"replace","path":"id","value":"x"}]}""", "mutability")]
    [InlineData("""{"Operations":[{"op":"remove"}]}""", "noTarget")]
    [InlineData("""{"Operations":[{"op":"replace","path":"emails[type sw \"w\"].value","value":"x@acme.test"}]}""", "invalidPath")]
    [InlineData("""{"Operations":[{"op":"move","path":"active","value":true}]}""", "invalidSyntax")]
    [InlineData("""{"Operations":""", "invalidSyntax")]
    [InlineData("[]", "invalidSyntax")]
    public async Task APatchThatCannotBeRead_IsRefusedWhole(string body, string scimType)
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme);

        await RefusedAsync(directory.PatchAsync($"{Users}/{person.Id}", new StringContent(body, Encoding.UTF8, "application/scim+json")),
            HttpStatusCode.BadRequest, scimType);

        Assert.Null((await RowAsync(person.Id))!.Scim);
    }

    [Fact]
    public async Task APatchAsEntraSendsIt_IsUnderstood()
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Acme);

        await OkAsync(directory.PatchAsync($"{Users}/{person.Id}", new StringContent("""
            {
              "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"],
              "Operations": [
                { "op": "Add", "path": "roles[primary eq \"True\"].value", "value": "OrgAdmin" },
                { "op": "Replace", "path": "addresses[type eq \"work\"].country", "value": "AU" },
                { "op": "Replace", "path": "urn:ietf:params:scim:schemas:extension:enterprise:2.0:User:department", "value": "Bridges" },
                { "op": "Replace", "value": {
                    "Active": "True", "name.givenName": "Ada", "urn:ietf:params:scim:schemas:core:2.0:User:externalId": "ext-1",
                    "emails[type eq \"work\"].value": "ada.king@acme.test", "phoneNumbers[type eq \"mobile\"].value": "1" } }
              ]
            }
            """, Encoding.UTF8, "application/scim+json")));

        var account = await AccountAsync(person.Id);
        Assert.Equal(("Ada", "Family", "ada.king@acme.test"), (account.FirstName, account.LastName, account.Email));
        var row = (await RowAsync(person.Id))!;
        Assert.Equal(("ext-1", "Administrator"), (row.Scim!.ExternalId, Assert.Single(row.Roles)));
    }

    [Fact]
    public async Task ARoleTheMapLacks_IsIgnored_AndLoggedOnOneLine()
    {
        var directory = await DirectoryAsync();
        var owner = await SeedAccountAsync("ada@acme.test", Acme, roles: ["AccountOwner", "Administrator"]);

        await OkAsync(PatchAsync(directory, owner.Id, Replace("roles", new[] { new { value = "Wizard\nforged" } })));

        // The managed role went, because the request says what the roles are; the owner's did not.
        Assert.Equal(["AccountOwner", "Member"], (await RowAsync(owner.Id))!.Roles);
        Assert.Contains(_factory.LogSink.Messages, m => m.Contains("Wizard", StringComparison.Ordinal) && !m.Contains('\n'));
    }

    // ----- failures and repeats -----

    [Theory]
    [InlineData("create")]
    [InlineData("open")]
    [InlineData("close")]
    [InlineData("delete")]
    public async Task ARequestThatFailsHalfway_IsFinishedByTheSameRequestSentAgain(string what)
    {
        CloseAccounts();
        var directory = await DirectoryAsync();
        var person = what == "create" ? null
            : await SeedAccountAsync("ada@acme.test", Acme, closed: what == "open", status: what == "open" ? MembershipStatus.Suspended : MembershipStatus.Active);
        _members!.FailWrites = 1;

        // Letting somebody in is undone and sent again; the others stand as far as they got.
        Assert.Equal(
            what is "create" or "open" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.InternalServerError,
            (await SendAsync()).StatusCode);

        if (what == "create")
            Assert.Null(await _factory.UserStore.FindByEmailAsync("ada@acme.test"));
        else
            // Closed before the membership was reached, and never left open without one.
            Assert.False((await AccountAsync(person!.Id)).IsActive);

        var again = await SendAsync();
        Assert.True(again.IsSuccessStatusCode, await again.Content.ReadAsStringAsync());

        var id = person?.Id ?? (await JsonAsync(again)).GetProperty("id").GetString()!;
        var on = what is "create" or "open";
        Assert.Equal(on, (await AccountAsync(id)).IsActive);
        Assert.Equal(what == "delete" ? null : on ? MembershipStatus.Active : MembershipStatus.Suspended, (await RowAsync(id))?.Status);

        async Task<HttpResponseMessage> SendAsync()
        {
            try
            {
                return await (what switch
                {
                    "create" => directory.PostAsJsonAsync(Users, new { userName = "ada@acme.test", active = true }),
                    "delete" => directory.DeleteAsync($"{Users}/{person!.Id}"),
                    _ => PatchAsync(directory, person!.Id, Replace("active", what == "open")),
                });
            }
            catch (IOException)
            {
                // The test server hands an unhandled exception to the caller where a real one answers 500.
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
        }
    }

    [Fact]
    public async Task SomebodyDeleted_IsAddedAgainToTheAccountTheyHad()
    {
        var directory = await DirectoryAsync();
        var body = new { userName = "ada@acme.test", emails = new[] { new { value = "ada@elsewhere.test", type = "work" } }, active = true };
        var id = (await OkAsync(directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created)).GetProperty("id").GetString()!;
        await OkAsync(directory.DeleteAsync($"{Users}/{id}"), HttpStatusCode.NoContent);

        var again = await OkAsync(directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created);

        Assert.Equal(id, again.GetProperty("id").GetString());
        // The account is still the one the directory made.
        Assert.True((await RowAsync(id))!.Scim!.CreatedAccount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AJoinThatFails_AndCannotBeUndone_IsAskedForAgainByTheSamePost(bool saysActive)
    {
        var directory = await DirectoryAsync();
        var person = await SeedAccountAsync("ada@acme.test", Labs);
        var body = new Dictionary<string, object> { ["userName"] = "ada@acme.test" };
        if (saysActive)
            body["active"] = true;
        // The membership lands and its answer is lost, and putting it back fails too.
        _members!.LoseNextWrite = true;
        _members.FailDeletes = 1;

        await RefusedAsync(directory.PostAsJsonAsync(Users, body), HttpStatusCode.ServiceUnavailable, null);
        // Nobody was let in.
        Assert.NotEqual(MembershipStatus.Active, (await RowAsync(person.Id))?.Status);
        _factory.Provisioning.Provisioned.Clear();

        var joined = await OkAsync(directory.PostAsJsonAsync(Users, body), HttpStatusCode.Created);

        Assert.Equal(person.Id, joined.GetProperty("id").GetString());
        Assert.Equal([person.Id], _factory.Provisioning.Provisioned);
        var row = (await RowAsync(person.Id))!;
        Assert.Equal((MembershipStatus.Active, false), (row.Status, row.Scim!.CreatedAccount));
    }

    // ----- what is shown elsewhere -----

    [Fact]
    public async Task TheMembersApi_ShowsTheLink_AndLeavesItOutWhereThereIsNone()
    {
        await DirectoryAsync();
        await _factory.SeedTestDataAsync();
        var admin = Bearer(await _factory.GetAdminTokenAsync(_factory.CreateClient()));
        var linked = await SeedAccountAsync("ada@acme.test", Acme, link: new() { UserName = "ada", ExternalId = "ext-1" });
        await SeedAccountAsync("bob@acme.test", Acme);

        var members = (await OkAsync(admin.GetAsync($"/api/v1/organizations/{Acme}/members"))).GetProperty("items").EnumerateArray().ToList();

        Assert.Equal(2, members.Count);
        var scim = Assert.Single(members, m => m.TryGetProperty("scim", out _));
        Assert.Equal(linked.Id, scim.GetProperty("userId").GetString());
        Assert.Equal("""{"userName":"ada","externalId":"ext-1","createdAccount":false}""", scim.GetProperty("scim").GetRawText());
    }

    // ----- what is advertised -----

    [Fact]
    public async Task TheRolesAttribute_IsDeclaredToAnOrganisationsCredentialAlone()
    {
        const string user = "/scim/v2/Schemas/urn:ietf:params:scim:schemas:core:2.0:User";
        var directory = await DirectoryAsync();
        var (_, clientToken) = await _factory.SeedScimClientAsync("plain-client", Acme);

        foreach (var url in new[] { user, "/scim/v2/Schemas" })
        {
            Assert.Contains("\"roles\"", await (await directory.GetAsync(url)).Content.ReadAsStringAsync());
            var anonymous = await (await _factory.CreateClient().GetAsync(url)).Content.ReadAsStringAsync();
            Assert.DoesNotContain("\"roles\"", anonymous);
            Assert.Equal(anonymous, await (await Bearer(clientToken).GetAsync(url)).Content.ReadAsStringAsync());
            Assert.Equal(anonymous, await (await Bearer("not-a-token").GetAsync(url)).Content.ReadAsStringAsync());
        }
    }

    /// <summary>A membership store whose next writes can be made to fail, over the factory's own.</summary>
    private sealed class FailableMembershipStore(IOrganizationMembershipStore inner) : IOrganizationMembershipStore
    {
        public int FailWrites { get; set; }

        public int FailDeletes { get; set; }

        /// <summary>The next write is made, and then fails.</summary>
        public bool LoseNextWrite { get; set; }

        /// <summary>The next write stores the membership's own row and fails before the one listed by user.</summary>
        public bool FailNextListedRow { get; set; }

        /// <summary>The next removal takes the membership's own row and fails before the one listed by user.</summary>
        public bool FailNextListedDelete { get; set; }

        private OrganizationMembership? _stale;

        private OrganizationMembership? _listedOnly;

        // A new membership whose row listed by user was never written.
        private OrganizationMembership? _unlisted;

        private IOrganizationMembershipStore Writable => FailWrites-- > 0 ? throw new IOException("the store is down") : inner;

        public Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default) => inner.GetAsync(organizationId, userId, ct);
        public async Task<IReadOnlyList<OrganizationMembership>> ListByUserAsync(string userId, CancellationToken ct = default) =>
            [.. (await inner.ListByUserAsync(userId, ct))
                .Where(row => _unlisted?.UserId != row.UserId || _unlisted.OrganizationId != row.OrganizationId)
                .Select(row =>
                _stale is { } stale && stale.UserId == row.UserId && stale.OrganizationId == row.OrganizationId ? stale : row),
                .. _listedOnly is { } left && left.UserId == userId ? new[] { left } : []];
        public Task<IReadOnlyList<OrganizationMembership>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default) => inner.ListByOrganizationAsync(organizationId, ct);
        public async Task UpsertAsync(OrganizationMembership membership, CancellationToken ct = default)
        {
            var held = FailNextListedRow ? await inner.GetAsync(membership.OrganizationId, membership.UserId, ct) : null;
            var listed = held is null ? null : JsonSerializer.Deserialize<OrganizationMembership>(JsonSerializer.Serialize(held));
            await Writable.UpsertAsync(membership, ct);
            if (FailNextListedRow)
            {
                FailNextListedRow = false;
                (_stale, _unlisted) = (listed, listed is null ? membership : null);
                throw new IOException("the second row was not written");
            }
            (_stale, _unlisted) = (null, null);
            if (LoseNextWrite)
            {
                LoseNextWrite = false;
                throw new IOException("the answer was lost");
            }
        }

        public async Task DeleteAsync(string organizationId, string userId, CancellationToken ct = default)
        {
            if (FailDeletes-- > 0)
                throw new IOException("the store is down");
            if (FailNextListedDelete)
            {
                FailNextListedDelete = false;
                _listedOnly = await inner.GetAsync(organizationId, userId, ct);
                await Writable.DeleteAsync(organizationId, userId, ct);
                throw new IOException("the second row was not removed");
            }
            await Writable.DeleteAsync(organizationId, userId, ct);
            if (_listedOnly is { } left && left.OrganizationId == organizationId && left.UserId == userId)
                _listedOnly = null;
        }
    }
}

/// <summary>What a directory's names for roles do to the roles a member holds.</summary>
public sealed class OrganizationScimRolesTests
{
    private static readonly OrganizationScimRoles Mapping = new(
        new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Lead"] = ["Editor", "Reviewer"],
            ["Writer"] = ["Editor"],
            ["Nothing"] = [],
        },
        defaultRole: "Viewer");

    private static List<string> Apply(string[] held, params ScimRoleEdit[] edits) => Mapping.Apply(held, edits, _ => { });

    [Fact]
    public void Set_ReplacesTheManagedRoles_AndLeavesTheOthers()
    {
        Assert.Equal(["Owner", "Editor"], Apply(["Owner", "Viewer", "Reviewer"], new ScimRoleEdit(ScimRoleEditKind.Set, ["WRITER"])));
        Assert.Equal(["Owner", "Viewer"], Apply(["Owner", "Editor"], new ScimRoleEdit(ScimRoleEditKind.Set, ["Nothing"])));
        Assert.Equal(["Viewer"], Apply([], new ScimRoleEdit(ScimRoleEditKind.Set, ["unknown"])));
    }

    [Fact]
    public void Add_PutsTheDefaultAside_AndRemove_KeepsWhatAnotherNameStillGives()
    {
        Assert.Equal(["Editor"], Apply(["Viewer"], new ScimRoleEdit(ScimRoleEditKind.Add, ["Writer"])));
        Assert.Equal(["Viewer"], Apply(["Viewer"], new ScimRoleEdit(ScimRoleEditKind.Add, ["unknown"])));
        Assert.Equal(["Viewer"], Apply(["Editor"], new ScimRoleEdit(ScimRoleEditKind.Remove, ["Writer"])));
        Assert.Equal(["Owner", "Editor", "Reviewer"],
            Apply(["Owner", "Editor", "Reviewer"], new ScimRoleEdit(ScimRoleEditKind.Remove, ["Writer"])));
        // One value is moved to another in two operations.
        Assert.Equal(["Editor"], Apply(["Editor", "Reviewer"],
            new ScimRoleEdit(ScimRoleEditKind.Remove, ["Lead"]), new ScimRoleEdit(ScimRoleEditKind.Add, ["Writer"])));
    }

    [Fact]
    public void TheDefault_IsGivenAfterTheLastEdit_WhichEverOrderTheyComeIn()
    {
        var mapping = new OrganizationScimRoles(
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["OrgAdmin"] = ["Administrator"],
                ["User"] = ["Member"],
            },
            defaultRole: "Member");
        ScimRoleEdit remove = new(ScimRoleEditKind.Remove, ["User"]), add = new(ScimRoleEditKind.Add, ["OrgAdmin"]);

        Assert.Equal(["Administrator"], mapping.Apply(["Member"], [remove, add], _ => { }));
        Assert.Equal(["Administrator"], mapping.Apply(["Member"], [add, remove], _ => { }));
    }

    [Fact]
    public void Shown_IsTheMapsOwnNames_WithoutOneAnotherCovers()
    {
        Assert.Equal(["Lead"], Mapping.Shown(["Reviewer", "Editor", "Owner"]));
        Assert.Equal(["Writer"], Mapping.Shown(["Editor"]));
        Assert.Empty(Mapping.Shown(["Owner", "Viewer"]));
    }
}
