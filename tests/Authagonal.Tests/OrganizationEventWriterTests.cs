using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// Premise P-3: every writer outside the stores reaches the decorated stores, so with organisation events
/// on each of them fires its event. Each test drives the REAL writer (admin API, SCIM, the services) in a
/// host with events on, and asserts what the sink was handed. State a test needs first is seeded into the
/// undecorated test stores, which fire nothing, so each assertion is exact.
/// </summary>
public sealed class OrganizationEventWriterTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Seeded = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private readonly AuthagonalTestFactory _factory = new();
    private OrganizationEventLog _log = null!;
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    /// <summary>Events on, then the host, the seed data and an admin token.</summary>
    private async Task BootAsync()
    {
        _log = _factory.EnableOrganizationEvents();
        _client = _factory.CreateClient();
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
    }

    private Task<HttpResponseMessage> AdminAsync(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return _client.SendAsync(request);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private Task SeedOrgAsync(string id, params OrganizationDomain[] domains) =>
        _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = id,
            Slug = id.Replace('_', '-'),
            DisplayName = $"Name {id}",
            CreatedAt = Seeded,
            Domains = [.. domains],
        });

    private Task SeedMemberAsync(string orgId, string userId, string status, params string[] roles) =>
        _factory.OrganizationMembershipStore.UpsertAsync(new OrganizationMembership
        {
            OrganizationId = orgId,
            UserId = userId,
            Status = status,
            Roles = [.. roles],
            CreatedAt = Seeded,
            JoinedAt = status == MembershipStatus.Active ? Seeded : null,
        });

    private static void AssertMember(IReadOnlyList<OrganizationEvent> events, string type, string userId)
    {
        var evt = Assert.Single(events, e => e.Type == type && e.Membership?.UserId == userId);
        Assert.NotNull(evt.Membership);
    }

    private static void AssertMembers(IReadOnlyList<OrganizationEvent> events, string type, params string[] userIds) =>
        Assert.Equal(userIds.Order(StringComparer.Ordinal),
            events.Where(e => e.Type == type).Select(e => e.Membership!.UserId).Order(StringComparer.Ordinal));

    // ------------------------------------------------------------------
    // OrganizationOperations (admin API)
    // ------------------------------------------------------------------

    [Fact]
    public async Task CreateAsync_FiresCreated()
    {
        await BootAsync();

        var response = await AdminAsync(HttpMethod.Post, "/api/v1/organizations", new { slug = "ev-create", name = "Ev Create" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = (await JsonAsync(response)).GetProperty("id").GetString()!;
        await _log.ExpectTypesAsync(id, OrganizationEventTypes.Created);
    }

    [Fact]
    public async Task UpdateAsync_FiresUpdated()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_update");

        var response = await AdminAsync(HttpMethod.Put, "/api/v1/organizations/org_ev_update", new { name = "Renamed" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await _log.ExpectTypesAsync("org_ev_update", OrganizationEventTypes.Updated);
    }

    [Fact]
    public async Task DeleteAsync_FiresMemberRemovedPerMember_ThenDeleted()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_delete");
        await SeedMemberAsync("org_ev_delete", "u-a", MembershipStatus.Active);
        await SeedMemberAsync("org_ev_delete", "u-b", MembershipStatus.Invited);

        var response = await AdminAsync(HttpMethod.Delete, "/api/v1/organizations/org_ev_delete");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var got = await _log.ExpectTypesAsync("org_ev_delete",
            OrganizationEventTypes.MemberRemoved, OrganizationEventTypes.MemberRemoved, OrganizationEventTypes.Deleted);
        AssertMembers(got, OrganizationEventTypes.MemberRemoved, "u-a", "u-b");
    }

    [Theory]
    [InlineData("invited", OrganizationEventTypes.MemberInvited)]
    [InlineData("active", OrganizationEventTypes.MemberJoined)]
    public async Task AddMemberAsync_FiresInvitedOrJoinedByStatus(string status, string expected)
    {
        await BootAsync();
        var orgId = $"org_ev_add_{status}";
        await SeedOrgAsync(orgId);
        var user = await _factory.SeedTestUserAsync($"add-{status}@events.test");

        var response = await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{orgId}/members",
            new { userId = user.Id, status });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var got = await _log.ExpectTypesAsync(orgId, expected);
        AssertMember(got, expected, user.Id);
    }

    [Fact]
    public async Task UpdateMemberAsync_StatusChangeFiresSuspended_RoleChangeFiresRolesChanged()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_updmember");
        await SeedMemberAsync("org_ev_updmember", "u-roles", MembershipStatus.Active);
        await SeedMemberAsync("org_ev_updmember", "u-status", MembershipStatus.Active);

        var roles = await AdminAsync(HttpMethod.Put, "/api/v1/organizations/org_ev_updmember/members/u-roles",
            new { roles = new[] { "billing" } });
        var status = await AdminAsync(HttpMethod.Put, "/api/v1/organizations/org_ev_updmember/members/u-status",
            new { status = "suspended" });

        Assert.Equal(HttpStatusCode.OK, roles.StatusCode);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var got = await _log.ExpectTypesAsync("org_ev_updmember",
            OrganizationEventTypes.MemberRolesChanged, OrganizationEventTypes.MemberSuspended);
        AssertMember(got, OrganizationEventTypes.MemberRolesChanged, "u-roles");
        AssertMember(got, OrganizationEventTypes.MemberSuspended, "u-status");
    }

    [Fact]
    public async Task RemoveMemberAsync_FiresMemberRemoved()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_rmmember");
        await SeedMemberAsync("org_ev_rmmember", "u-gone", MembershipStatus.Active);

        var response = await AdminAsync(HttpMethod.Delete, "/api/v1/organizations/org_ev_rmmember/members/u-gone");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var got = await _log.ExpectTypesAsync("org_ev_rmmember", OrganizationEventTypes.MemberRemoved);
        AssertMember(got, OrganizationEventTypes.MemberRemoved, "u-gone");
    }

    [Fact]
    public async Task AddVerifyRemoveDomain_FireUpdated_DomainVerified_DomainRemoved()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_domain");

        var add = await AdminAsync(HttpMethod.Post, "/api/v1/organizations/org_ev_domain/domains", new { domain = "events.test" });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);
        var claim = await JsonAsync(add);
        await _log.ExpectTypesAsync("org_ev_domain", OrganizationEventTypes.Updated);

        _factory.TxtResolver.Publish(claim.GetProperty("recordName").GetString()!, claim.GetProperty("recordValue").GetString()!);
        var verify = await AdminAsync(HttpMethod.Post, "/api/v1/organizations/org_ev_domain/domains/events.test/verify");
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        await _log.ExpectTypesAsync("org_ev_domain", OrganizationEventTypes.Updated, OrganizationEventTypes.DomainVerified);

        var remove = await AdminAsync(HttpMethod.Delete, "/api/v1/organizations/org_ev_domain/domains/events.test");
        Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        await _log.ExpectTypesAsync("org_ev_domain",
            OrganizationEventTypes.Updated, OrganizationEventTypes.DomainVerified, OrganizationEventTypes.DomainRemoved);
    }

    [Fact]
    public async Task BackfillAsync_FiresJoinedForAMembership_AndCreatedForANewOrganisation()
    {
        await BootAsync();
        // An organisation the backfill already made for this legacy value (the stamp is what it matches on).
        await _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = "org_ev_backfill_old",
            Slug = "evbackfillold",
            DisplayName = "evbackfillold",
            CreatedAt = Seeded,
            Metadata = new Dictionary<string, string> { ["legacyOrganizationId"] = "evbackfillold" },
        });
        var oldUser = await _factory.SeedTestUserAsync("backfill-old@events.test");
        var newUser = await _factory.SeedTestUserAsync("backfill-new@events.test");
        oldUser.OrganizationId = "evbackfillold";
        await _factory.UserStore.UpdateAsync(oldUser);
        newUser.OrganizationId = "evbackfillnew";
        await _factory.UserStore.UpdateAsync(newUser);

        var response = await AdminAsync(HttpMethod.Post, "/api/v1/organizations/backfill", new { dryRun = false });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var oldEvents = await _log.ExpectTypesAsync("org_ev_backfill_old", OrganizationEventTypes.MemberJoined);
        AssertMember(oldEvents, OrganizationEventTypes.MemberJoined, oldUser.Id);
        var created = (await _factory.OrganizationStore.GetBySlugAsync("evbackfillnew"))!;
        var newEvents = await _log.ExpectTypesAsync(created.Id,
            OrganizationEventTypes.Created, OrganizationEventTypes.MemberJoined);
        AssertMember(newEvents, OrganizationEventTypes.MemberJoined, newUser.Id);
    }

    [Fact]
    public async Task OperationsResolvedFromTheHost_FireThroughTheDecoratedStores()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_direct");
        var user = await _factory.SeedTestUserAsync("direct@events.test");

        using var scope = _factory.Services.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<OrganizationOperations>();
        var result = await ops.AddMemberAsync("org_ev_direct", user.Id, null, "active", null, "tester", CancellationToken.None);

        Assert.True(result.Succeeded);
        var got = await _log.ExpectTypesAsync("org_ev_direct", OrganizationEventTypes.MemberJoined);
        AssertMember(got, OrganizationEventTypes.MemberJoined, user.Id);
    }

    // ------------------------------------------------------------------
    // The other writers
    // ------------------------------------------------------------------

    [Fact]
    public async Task UserInvite_WithAnOrganizationId_FiresMemberInvited()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_invite");

        var response = await AdminAsync(HttpMethod.Post, "/api/v1/profile/invite",
            new { email = "invitee@events.test", organizationId = "org_ev_invite" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var user = (await _factory.UserStore.FindByEmailAsync("invitee@events.test"))!;
        var got = await _log.ExpectTypesAsync("org_ev_invite", OrganizationEventTypes.MemberInvited);
        AssertMember(got, OrganizationEventTypes.MemberInvited, user.Id);
    }

    [Fact]
    public async Task InviteActivationHook_OnEmailConfirmed_FiresMemberJoined()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_hook");
        await SeedMemberAsync("org_ev_hook", "u-hook", MembershipStatus.Invited, "billing");

        var hook = new OrganizationInviteActivationHook(
            new HttpContextAccessor(), _factory.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OrganizationInviteActivationHook>.Instance);
        await hook.OnEmailConfirmedAsync("u-hook", "u@events.test");

        var got = await _log.ExpectTypesAsync("org_ev_hook", OrganizationEventTypes.MemberJoined);
        AssertMember(got, OrganizationEventTypes.MemberJoined, "u-hook");
    }

    [Fact]
    public async Task OrganizationSelector_AutoMembership_FiresMemberJoined()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_select", new OrganizationDomain
        {
            Domain = "events.test",
            VerificationToken = "tok",
            CreatedAt = Seeded,
            VerifiedAt = Seeded,
        });
        var seeded = (await _factory.OrganizationStore.GetAsync("org_ev_select"))!;
        seeded.AllowAutoMembership = true;
        seeded.RequireMembershipForTokens = true;
        await _factory.OrganizationStore.UpsertAsync(seeded);
        var user = await _factory.SeedTestUserAsync("joiner@events.test");

        using var scope = _factory.Services.CreateScope();
        var selector = new OrganizationSelector(
            scope.ServiceProvider.GetRequiredService<IOrganizationStore>(),
            scope.ServiceProvider.GetRequiredService<IOrganizationMembershipStore>(),
            NullLogger<OrganizationSelector>.Instance);
        var selection = await selector.SelectAsync(user, new OAuthClient { ClientId = "c", ClientName = "c" }, seeded.Slug);

        Assert.Equal("org_ev_select", selection.OrganizationId);
        var got = await _log.ExpectTypesAsync("org_ev_select", OrganizationEventTypes.MemberJoined);
        AssertMember(got, OrganizationEventTypes.MemberJoined, user.Id);
    }

    [Fact]
    public async Task FederatedBinding_FreshUser_FiresMemberJoined()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_fed_fresh");

        using var scope = _factory.Services.CreateScope();
        await FederatedOrganizationBinding.BindAsync(
            scope.ServiceProvider.GetRequiredService<IOrganizationMembershipStore>(),
            "org_ev_fed_fresh", "u-fresh", "conn", NullLogger.Instance);

        var got = await _log.ExpectTypesAsync("org_ev_fed_fresh", OrganizationEventTypes.MemberJoined);
        AssertMember(got, OrganizationEventTypes.MemberJoined, "u-fresh");
    }

    [Fact]
    public async Task FederatedBinding_InvitedUser_FiresMemberJoined()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_fed_invited");
        await SeedMemberAsync("org_ev_fed_invited", "u-invited", MembershipStatus.Invited);

        using var scope = _factory.Services.CreateScope();
        await FederatedOrganizationBinding.BindAsync(
            scope.ServiceProvider.GetRequiredService<IOrganizationMembershipStore>(),
            "org_ev_fed_invited", "u-invited", "conn", NullLogger.Instance);

        var got = await _log.ExpectTypesAsync("org_ev_fed_invited", OrganizationEventTypes.MemberJoined);
        AssertMember(got, OrganizationEventTypes.MemberJoined, "u-invited");
    }

    [Fact]
    public async Task ScimCreateThenDelete_FiresMemberJoined_ThenMemberRemoved()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_scim");
        var (_, token) = await _factory.SeedScimClientAsync("scim-ev", orgId: "org_ev_scim");
        var scim = _factory.CreateClient();
        scim.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var create = await scim.PostAsJsonAsync("/scim/v2/Users", new
        {
            schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:User" },
            userName = "scim-ev@events.test",
            active = true,
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var userId = (await JsonAsync(create)).GetProperty("id").GetString()!;
        var joined = await _log.ExpectTypesAsync("org_ev_scim", OrganizationEventTypes.MemberJoined);
        AssertMember(joined, OrganizationEventTypes.MemberJoined, userId);

        var delete = await scim.DeleteAsync($"/scim/v2/Users/{userId}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        var got = await _log.ExpectTypesAsync("org_ev_scim",
            OrganizationEventTypes.MemberJoined, OrganizationEventTypes.MemberRemoved);
        AssertMember(got, OrganizationEventTypes.MemberRemoved, userId);
    }

    [Fact]
    public async Task AccountArtefactPurge_FiresMemberRemovedInEachOrganisation()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_purge_a");
        await SeedOrgAsync("org_ev_purge_b");
        await SeedMemberAsync("org_ev_purge_a", "u-purge", MembershipStatus.Active);
        await SeedMemberAsync("org_ev_purge_b", "u-purge", MembershipStatus.Invited);

        using var scope = _factory.Services.CreateScope();
        await AccountArtefactPurge.PurgeAsync(
            "u-purge", null, null, scope.ServiceProvider.GetRequiredService<IOrganizationMembershipStore>());

        foreach (var org in new[] { "org_ev_purge_a", "org_ev_purge_b" })
        {
            var got = await _log.ExpectTypesAsync(org, OrganizationEventTypes.MemberRemoved);
            AssertMember(got, OrganizationEventTypes.MemberRemoved, "u-purge");
        }
    }

    [Fact]
    public async Task AdminUserDelete_FiresMemberRemovedInEachOrganisation()
    {
        await BootAsync();
        await SeedOrgAsync("org_ev_userdel_a");
        await SeedOrgAsync("org_ev_userdel_b");
        var user = await _factory.SeedTestUserAsync("userdel@events.test");
        await SeedMemberAsync("org_ev_userdel_a", user.Id, MembershipStatus.Active);
        await SeedMemberAsync("org_ev_userdel_b", user.Id, MembershipStatus.Suspended);

        var response = await AdminAsync(HttpMethod.Delete, $"/api/v1/profile/{user.Id}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        foreach (var org in new[] { "org_ev_userdel_a", "org_ev_userdel_b" })
        {
            var got = await _log.ExpectTypesAsync(org, OrganizationEventTypes.MemberRemoved);
            AssertMember(got, OrganizationEventTypes.MemberRemoved, user.Id);
        }
    }
}
