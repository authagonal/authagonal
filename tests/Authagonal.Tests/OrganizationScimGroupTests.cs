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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Authagonal.Tests;

/// <summary>
/// <c>/scim/v2/Groups</c> for an organisation-scoped credential: whose groups they are, who may be in one, the
/// roles they give, and the host's apps that are asked about each change.
/// </summary>
public sealed class OrganizationScimGroupTests : IAsyncDisposable
{
    private const string Acme = "org_acme";
    private const string Labs = "org_labs";
    private const string Groups = "/scim/v2/Groups";
    private const string RolesChanged = "organization.member.roles_changed";

    private readonly AuthagonalTestFactory _factory = new();
    private readonly FakeApps _apps = new();
    private readonly List<ProvisioningApp> _registered = [];
    private readonly OrganizationEventLog _events;
    private HookedGroupStore _groups = null!;

    public OrganizationScimGroupTests()
    {
        _events = _factory.EnableOrganizationEvents();
        var events = _factory.AfterAuthagonalCore!;
        _factory.AfterAuthagonalCore = services =>
        {
            events(services);
            services.AddSingleton<IScimGroupStore>(_groups = new HookedGroupStore(_factory.ScimGroupStore));
            services.RemoveAll<IProvisioningAppProvider>();
            services.AddSingleton<IProvisioningAppProvider>(new Registered(_registered));
            services.AddHttpClient("Provisioning").ConfigurePrimaryHttpMessageHandler(() => _apps);
        };
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    // ----- helpers -----

    private async Task<HttpClient> DirectoryAsync(string organizationId = Acme, Dictionary<string, List<string>>? groupRoles = null)
    {
        if (await _factory.OrganizationStore.GetAsync(organizationId) is null)
            await _factory.OrganizationStore.UpsertAsync(new Organization
            {
                Id = organizationId,
                Slug = organizationId.Replace('_', '-'),
                DisplayName = organizationId,
                CreatedAt = DateTimeOffset.UtcNow,
                Scim = groupRoles is null ? null : new() { GroupRoles = groupRoles },
            });
        var (_, token) = await _factory.SeedScimClientAsync($"client-{organizationId}", organizationId, organizationScoped: true);
        return Bearer(token);
    }

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Dictionary<string, List<string>> Gives(params (string Group, string Role)[] map) =>
        map.ToDictionary(entry => entry.Group, entry => new List<string> { entry.Role });

    private void Members(params string[] ids)
    {
        foreach (var id in ids)
            _factory.OrganizationMembershipStore.With(Acme, id, MembershipStatus.Active, "Member");
    }

    private void App(string id = "seats", bool receives = true) =>
        _registered.Add(new ProvisioningApp(id, $"https://{id}.host.test/hooks", $"key-of-{id}") { ReceiveGroups = receives });

    private static object Body(string name, string? externalId, params string[] members) =>
        new { displayName = name, externalId, members = members.Select(id => new { value = id }) };

    private static async Task<JsonElement> AnswerAsync(Task<HttpResponseMessage> request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }

    private static async Task<string> MakeAsync(HttpClient directory, string name, params string[] members) =>
        (await AnswerAsync(directory.PostAsJsonAsync(Groups, Body(name, null, members)), HttpStatusCode.Created)).GetProperty("id").GetString()!;

    private static async Task<string> RefusedAsync(
        Task<HttpResponseMessage> request, HttpStatusCode status = HttpStatusCode.BadRequest, string? scimType = "invalidValue")
    {
        var body = await AnswerAsync(request, status);
        Assert.Equal(scimType, body.TryGetProperty("scimType", out var type) ? type.GetString() : null);
        return body.GetProperty("detail").GetString()!;
    }

    private static Task<HttpResponseMessage> PatchAsync(HttpClient directory, string id, params object[] operations) =>
        directory.PatchAsJsonAsync($"{Groups}/{id}", new { Operations = operations });

    private static object Add(params string[] members) =>
        new { op = "Add", path = "members", value = members.Select(id => new { value = id }) };

    private static object Remove(params string[] members) =>
        new { op = "Remove", path = "members", value = members.Select(id => new { value = id }) };

    private static object Rename(string name) => new { op = "Replace", path = "displayName", value = name };

    private async Task<ScimGroup?> StoredAsync(string id) => await _factory.ScimGroupStore.GetAsync(id);

    private async Task<string[]> InAsync(string id) => [.. (await StoredAsync(id))!.MemberUserIds];

    private async Task<string[]> GivenAsync(string userId, string organizationId = Acme) =>
        [.. (await _factory.OrganizationMembershipStore.GetAsync(organizationId, userId))!.GroupRoles];

    private string[] Audited() => [.. _factory.AuditLog.Entries.Select(entry => entry.Action)];

    // ----- whose they are -----

    [Fact]
    public async Task AGroup_IsItsOrganisationsAlone()
    {
        var acme = await DirectoryAsync();
        var labs = await DirectoryAsync(Labs);
        var (_, token) = await _factory.SeedScimClientAsync("hr");
        var client = Bearer(token);
        Members("ada");
        await _factory.UserStore.CreateAsync(new AuthUser
        {
            Id = "ada", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST", ScimProvisionedByClientId = "hr", CreatedAt = DateTimeOffset.UtcNow,
        });
        var ours = await MakeAsync(acme, "Reviewers", "ada");
        var clients = await MakeAsync(client, "Reviewers", "ada");
        Assert.Equal($"organization:{Acme}", (await StoredAsync(ours))!.OrganizationId);

        foreach (var (caller, id) in new[] { (labs, ours), (client, ours), (acme, clients), (labs, clients) })
        {
            var before = JsonSerializer.Serialize(await StoredAsync(id));
            await AnswerAsync(caller.GetAsync($"{Groups}/{id}"), HttpStatusCode.NotFound);
            await AnswerAsync(caller.PutAsJsonAsync($"{Groups}/{id}", Body("Mine", null)), HttpStatusCode.NotFound);
            await AnswerAsync(PatchAsync(caller, id, Remove("ada")), HttpStatusCode.NotFound);
            await AnswerAsync(caller.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.NotFound);
            Assert.Equal(before, JsonSerializer.Serialize(await StoredAsync(id)));
        }

        Assert.Equal(0, (await AnswerAsync(labs.GetAsync(Groups))).GetProperty("totalResults").GetInt32());
        Assert.Equal(ours, (await AnswerAsync(acme.GetAsync(Groups))).GetProperty("Resources")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task AnExternalId_IsUniqueWithinItsOrganisation_AndOnlyThere()
    {
        var acme = await DirectoryAsync();
        var labs = await DirectoryAsync(Labs);

        var first = await AnswerAsync(acme.PostAsJsonAsync(Groups, Body("One", "ext-1")), HttpStatusCode.Created);
        await AnswerAsync(labs.PostAsJsonAsync(Groups, Body("One", "ext-1")), HttpStatusCode.Created);
        await RefusedAsync(acme.PostAsJsonAsync(Groups, Body("Two", "ext-1")), HttpStatusCode.Conflict, "uniqueness");

        var second = await MakeAsync(acme, "Two");
        await RefusedAsync(acme.PutAsJsonAsync($"{Groups}/{second}", Body("Two", "ext-1")), HttpStatusCode.Conflict, "uniqueness");
        await RefusedAsync(PatchAsync(acme, second, new { op = "Add", path = "externalId", value = "ext-1" }), HttpStatusCode.Conflict, "uniqueness");
        Assert.Null((await StoredAsync(second))!.ExternalId);

        // A group's own is no obstacle to writing it again.
        var id = first.GetProperty("id").GetString();
        await AnswerAsync(acme.PutAsJsonAsync($"{Groups}/{id}", Body("Uno", "ext-1")));
    }

    [Fact]
    public async Task OnlyTheOrganisationsPeople_CanBeInIt()
    {
        var acme = await DirectoryAsync();
        Members("ada", "bob");
        _factory.OrganizationMembershipStore.With(Acme, "sue", MembershipStatus.Suspended);
        _factory.OrganizationMembershipStore.With(Labs, "stranger", MembershipStatus.Active);
        var id = await MakeAsync(acme, "Reviewers", "ada", "sue");

        Assert.Contains("'stranger'", await RefusedAsync(acme.PostAsJsonAsync(Groups, Body("Two", null, "bob", "stranger"))));
        Assert.Contains("'stranger'", await RefusedAsync(acme.PutAsJsonAsync($"{Groups}/{id}", Body("Two", null, "bob", "stranger"))));
        Assert.Equal(["ada", "sue"], await InAsync(id));

        // A PATCH does the rest of what it was asked, and says who was left out.
        var detail = await RefusedAsync(PatchAsync(acme, id, Rename("Two"), Add("bob", "stranger", "no/such#id")));
        Assert.Contains("'stranger' (not a member of this organization)", detail);
        Assert.Contains("'no/such#id'", detail);
        Assert.DoesNotContain("bob", detail);
        Assert.Equal(["ada", "sue", "bob"], await InAsync(id));
        Assert.Equal("Two", (await StoredAsync(id))!.DisplayName);

        // Nothing left of it is nothing done.
        var before = JsonSerializer.Serialize(await StoredAsync(id));
        _factory.AuditLog.Entries.Clear();
        await RefusedAsync(PatchAsync(acme, id, Add("stranger")));
        Assert.Equal(before, JsonSerializer.Serialize(await StoredAsync(id)));
        Assert.Empty(Audited());
    }

    [Fact]
    public async Task ManyMembersAtOnce_AreLookedUpTogether()
    {
        var acme = await DirectoryAsync();
        var ids = Enumerable.Range(0, 50).Select(n => $"u{n:00}").ToArray();
        Members(ids);

        var id = await MakeAsync(acme, "Everybody", ids[..25]);
        await AnswerAsync(PatchAsync(acme, id, Add(ids[25..])));
        Assert.Equal(ids, await InAsync(id));

        Assert.Contains("'stranger'", await RefusedAsync(PatchAsync(acme, id, Remove(ids[..20]), Add([.. ids[..5], "stranger"]))));
        string[] left = [.. ids[20..], .. ids[..5]];
        Assert.Equal(left, await InAsync(id));
    }

    [Theory]
    [InlineData("""{"displayName":" "}""", 400, "invalidValue")]
    [InlineData("""{"displayName":"x","externalId":"a\u0000b"}""", 400, "invalidValue")]
    [InlineData("""{"displayName":"x","members":[{"value":"a"},{"value":"b"},{"value":"c"},{"value":"d"}]}""", 400, "invalidValue")]
    [InlineData("""{"displayName":"x","members":"ada"}""", 400, "invalidSyntax")]
    [InlineData("null", 400, "invalidSyntax")]
    public async Task AGroupThatCannotBeKept_IsRefused(string body, int status, string scimType)
    {
        _factory.Configuration["Auth:MaxScimGroupMembers"] = "3";
        var acme = await DirectoryAsync();
        var id = await MakeAsync(acme, "Reviewers");

        await RefusedAsync(acme.PostAsync(Groups, new StringContent(body, Encoding.UTF8, "application/scim+json")), (HttpStatusCode)status, scimType);
        await RefusedAsync(acme.PutAsync($"{Groups}/{id}", new StringContent(body, Encoding.UTF8, "application/scim+json")), (HttpStatusCode)status, scimType);
        Assert.Equal("Reviewers", (await StoredAsync(id))!.DisplayName);
        Assert.Single((await _factory.ScimGroupStore.ListAsync(null, 1, 10)).Groups);
    }

    [Theory]
    [InlineData("""{"op":"replace","path":"displayName","value":""}""", "invalidValue")]
    [InlineData("""{"op":"replace","path":"displayName","value":7}""", "invalidValue")]
    [InlineData("""{"op":"add","path":"members","value":["ada"]}""", "invalidValue")]
    [InlineData("""{"op":"replace","path":"id","value":"x"}""", "mutability")]
    [InlineData("""{"op":"remove"}""", "noTarget")]
    [InlineData("""{"op":null,"path":"members"}""", "invalidPath")]
    [InlineData("""{"op":"replace","path":"nickname","value":"x"}""", "invalidPath")]
    [InlineData("""{"op":"add","path":"members","value":[{"value":"a"},{"value":"b"},{"value":"c"},{"value":"d"}]}""", "tooLarge")]
    public async Task APatchThatCannotBeApplied_ChangesNothing(string operation, string scimType)
    {
        _factory.Configuration["Auth:MaxScimGroupMembers"] = "3";
        var acme = await DirectoryAsync();
        Members("ada");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        var before = JsonSerializer.Serialize(await StoredAsync(id));

        await RefusedAsync(acme.PatchAsync($"{Groups}/{id}", new StringContent(
            $$"""{"Operations":[{"op":"replace","path":"displayName","value":"Two"},{{operation}}]}""", Encoding.UTF8, "application/json")), scimType: scimType);

        Assert.Equal(before, JsonSerializer.Serialize(await StoredAsync(id)));
    }

    [Fact]
    public async Task AnOrganisationsGroups_AreCounted_AndRecordedUnderIt()
    {
        _factory.Configuration["Auth:MaxScimGroupsPerClient"] = "1";
        var acme = await DirectoryAsync();
        var labs = await DirectoryAsync(Labs);
        Members("ada");
        var id = await MakeAsync(acme, "Reviewers");
        await RefusedAsync(acme.PostAsJsonAsync(Groups, Body("Two", null)), HttpStatusCode.Forbidden);
        await MakeAsync(labs, "Reviewers");

        _factory.AuditLog.Entries.Clear();
        _factory.AuditLog.EntryRows.Clear();
        await AnswerAsync(PatchAsync(acme, id, Add("ada")));
        await AnswerAsync(acme.PutAsJsonAsync($"{Groups}/{id}", Body("Leads", null)));
        await AnswerAsync(acme.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.NoContent);

        Assert.Equal(["scim.group_patched", "scim.group_replaced", "scim.group_deleted"], Audited());
        Assert.All(_factory.AuditLog.EntryRows, row => Assert.Equal((Acme, "scim_group", id), (row.OrganizationId, row.EntityType, row.EntityId)));
        Assert.Null(await StoredAsync(id));
    }

    [Fact]
    public async Task TwoRequestsForOneGroup_BothCount()
    {
        var acme = await DirectoryAsync();
        Members("ada", "bob", "cyd");
        var id = await MakeAsync(acme, "Reviewers", "ada");

        // Another request lands between this one's read and its write.
        _groups.BeforeWrite = async () => await AnswerAsync(PatchAsync(acme, id, Add("bob"), Remove("ada")));
        await AnswerAsync(PatchAsync(acme, id, Add("cyd")));
        Assert.Equal(["bob", "cyd"], await InAsync(id));

        // And a PATCH that finds the group deleted does not bring it back.
        _groups.BeforeWrite = async () => await AnswerAsync(acme.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.NoContent);
        await AnswerAsync(PatchAsync(acme, id, Add("ada")), HttpStatusCode.NotFound);
        Assert.Null(await StoredAsync(id));
    }

    // ----- the roles they give -----

    [Fact]
    public async Task ItsRoles_FollowTheGroup_AndEachChangeIsAnEvent()
    {
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer"), ("Leads", "Lead")));
        Members("ada", "bob");

        // Set before the group is made, and matched whatever its case.
        var id = await MakeAsync(acme, "reviewers", "ada");
        Assert.Equal(["Reviewer"], await GivenAsync("ada"));
        Assert.Empty(await GivenAsync("bob"));

        await AnswerAsync(PatchAsync(acme, id, Add("bob"), Remove("ada")));
        Assert.Empty(await GivenAsync("ada"));
        Assert.Equal(["Reviewer"], await GivenAsync("bob"));

        await AnswerAsync(PatchAsync(acme, id, Rename("Leads")));
        Assert.Equal(["Lead"], await GivenAsync("bob"));

        var second = await MakeAsync(acme, "Reviewers", "bob");
        Assert.Equal(["Lead", "Reviewer"], await GivenAsync("bob"));

        await AnswerAsync(PatchAsync(acme, id, Rename("Nothing in particular")));
        Assert.Equal(["Reviewer"], await GivenAsync("bob"));

        await AnswerAsync(acme.DeleteAsync($"{Groups}/{second}"), HttpStatusCode.NoContent);
        Assert.Empty(await GivenAsync("bob"));

        var told = await _events.ExpectTypesAsync(Acme, [.. Enumerable.Repeat(RolesChanged, 7)]);
        Assert.Equal(2, told.Count(e => e.Membership!.UserId == "ada"));
        Assert.Equal(["Member"], (await _factory.OrganizationMembershipStore.GetAsync(Acme, "bob"))!.Roles);
    }

    [Fact]
    public async Task ItsRoles_FollowTheSettings()
    {
        var acme = await DirectoryAsync();
        Members("ada");
        await MakeAsync(acme, "Reviewers", "ada");
        Assert.Empty(await GivenAsync("ada"));
        await _factory.SeedTestDataAsync();
        var admin = Bearer(await _factory.GetAdminTokenAsync(_factory.CreateClient()));

        await AnswerAsync(admin.PutAsJsonAsync($"/api/v1/organizations/{Acme}/scim", new { groupRoles = Gives(("REVIEWERS", "Reviewer")) }));
        Assert.Equal(["Reviewer"], await GivenAsync("ada"));

        // Shown beside the person's own, and not made theirs by being written back.
        var shown = (await AnswerAsync(admin.GetAsync($"/api/v1/organizations/{Acme}/members"))).GetProperty("items")[0];
        Assert.Equal("Member", Assert.Single(shown.GetProperty("roles").EnumerateArray()).GetString());
        Assert.Equal("Reviewer", Assert.Single(shown.GetProperty("groupRoles").EnumerateArray()).GetString());
        await AnswerAsync(admin.PutAsJsonAsync($"/api/v1/organizations/{Acme}/members/ada", new { roles = shown.GetProperty("roles") }));
        Assert.Equal(["Reviewer"], await GivenAsync("ada"));

        await AnswerAsync(admin.DeleteAsync($"/api/v1/organizations/{Acme}/scim"), HttpStatusCode.NoContent);
        Assert.Empty(await GivenAsync("ada"));
        shown = (await AnswerAsync(admin.GetAsync($"/api/v1/organizations/{Acme}/members"))).GetProperty("items")[0];
        Assert.False(shown.TryGetProperty("groupRoles", out _));
        await _events.ExpectTypesAsync(Acme, "organization.updated", RolesChanged, "organization.updated", RolesChanged);
    }

    [Fact]
    public async Task ARequestSentAgain_WorksOutTheRolesTheFirstDidNotGetTo()
    {
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada", "bob");

        // The group is kept, and the roles are not reached.
        _groups.FailNextList = true;
        await RefusedAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada")), HttpStatusCode.ServiceUnavailable, null);
        Assert.Empty(await GivenAsync("ada"));
        await RefusedAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada")), HttpStatusCode.Conflict, "uniqueness");
        Assert.Equal(["Reviewer"], await GivenAsync("ada"));

        var id = (await _factory.ScimGroupStore.FindByExternalIdAsync($"organization:{Acme}", "ext-1"))!.Id;
        foreach (var (change, roles) in new[] { (Add("bob"), new[] { "Reviewer" }), (Rename("Others"), []) })
        {
            _groups.FailNextList = true;
            await RefusedAsync(PatchAsync(acme, id, change), HttpStatusCode.ServiceUnavailable, null);
            Assert.NotEqual(roles, await GivenAsync("bob"));
            await AnswerAsync(PatchAsync(acme, id, change));
            Assert.Equal(roles, await GivenAsync("bob"));
        }

        await AnswerAsync(PatchAsync(acme, id, Rename("Reviewers")));
        _groups.FailNextList = true;
        await RefusedAsync(acme.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.ServiceUnavailable, null);
        Assert.Equal(["Reviewer"], await GivenAsync("ada"));
        await AnswerAsync(acme.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.NotFound);
        Assert.Empty(await GivenAsync("ada"));
    }

    [Fact]
    public async Task ANewGroupThatWasKept_IsNotAnsweredAsFailedForItsRoles_SoIsNotMadeTwice()
    {
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada");

        // As a directory does it: the same POST again, with nothing to tell the two apart, for as long as it hears 503.
        _groups.FailNextList = true;
        var answer = await acme.PostAsJsonAsync(Groups, Body("Reviewers", null, "ada"));
        if (answer.StatusCode == HttpStatusCode.ServiceUnavailable)
            answer = await acme.PostAsJsonAsync(Groups, Body("Reviewers", null, "ada"));

        Assert.Equal(HttpStatusCode.Created, answer.StatusCode);
        Assert.Single((await _factory.ScimGroupStore.ListAsync($"organization:{Acme}", 1, 10)).Groups);
    }

    [Fact]
    public async Task ANewGroupWithAnExternalId_WhoseRolesCouldNotBeWorkedOut_IsSentAgain()
    {
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada");

        _groups.FailNextList = true;
        await RefusedAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada")), HttpStatusCode.ServiceUnavailable, null);
        await RefusedAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada")), HttpStatusCode.Conflict, "uniqueness");

        Assert.Single((await _factory.ScimGroupStore.ListAsync($"organization:{Acme}", 1, 10)).Groups);
        Assert.Equal(["Reviewer"], await GivenAsync("ada"));
    }

    [Fact]
    public async Task ANewGroupWithNoExternalId_HasItsRolesWorkedOutAgain_BeforeItIsAnsweredAsMade()
    {
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada");

        _groups.FailNextList = true;
        await AnswerAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", null, "ada")), HttpStatusCode.Created);

        Assert.Equal(["Reviewer"], await GivenAsync("ada"));
    }

    [Theory]
    [InlineData("scim")]
    [InlineData("admin")]
    [InlineData("account")]
    public async Task SomebodyWhoLeavesTheOrganisation_LeavesItsGroups(string by)
    {
        App();
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        var labs = await DirectoryAsync(Labs);
        await _factory.UserStore.CreateAsync(new AuthUser { Id = "ada", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST", IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
        Members("ada", "bob");
        _factory.OrganizationMembershipStore.With(Labs, "ada", MembershipStatus.Active);
        var ours = await MakeAsync(acme, "Reviewers", "ada", "bob");
        var theirs = await MakeAsync(labs, "Reviewers", "ada");
        _apps.Calls.Clear();

        if (by == "scim")
        {
            // Suspended first: their place is kept.
            await AnswerAsync(acme.PatchAsJsonAsync("/scim/v2/Users/ada", new { Operations = new[] { new { op = "Replace", path = "active", value = false } } }));
            Assert.Equal(["ada", "bob"], await InAsync(ours));
            Assert.Equal(["Reviewer"], await GivenAsync("ada"));
            await AnswerAsync(acme.DeleteAsync("/scim/v2/Users/ada"), HttpStatusCode.NoContent);
        }
        else
        {
            await _factory.SeedTestDataAsync();
            var admin = Bearer(await _factory.GetAdminTokenAsync(_factory.CreateClient()));
            var url = by == "admin" ? $"/api/v1/organizations/{Acme}/members/ada" : "/api/v1/profile/ada";
            await AnswerAsync(admin.DeleteAsync(url), HttpStatusCode.NoContent);
        }

        Assert.Equal(["bob"], await InAsync(ours));
        // Only a deleted account leaves every organisation at once.
        Assert.Equal(by == "account" ? [] : ["ada"], await InAsync(theirs));
        Assert.Null(await _factory.OrganizationMembershipStore.GetAsync(Acme, "ada"));
        // The app hears of it by the organisation's own event, and not as a change to a group.
        Assert.DoesNotContain(_apps.Calls, call => call.Phase.StartsWith("groups/", StringComparison.Ordinal));
    }

    // ----- the host's apps -----

    [Fact]
    public async Task AGroupsTry_WaitsForTryTimeoutSeconds_PastTenSeconds()
    {
        _registered.Add(new ProvisioningApp("seats", "https://seats.host.test/hooks", "key-of-seats", 20) { ReceiveGroups = true });
        _apps.OnAsync("seats", "groups/try", async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(11));
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var acme = await DirectoryAsync();
        Members("ada");

        await MakeAsync(acme, "Reviewers", "ada");
    }

    [Fact]
    public async Task EachChange_IsTriedAndConfirmed_WithTheAppsThatAskedForGroups()
    {
        App("seats");
        App("other", receives: false);
        App("board");
        var acme = await DirectoryAsync();
        Members("ada", "bob");

        var made = await AnswerAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada", "ada")), HttpStatusCode.Created);
        var id = made.GetProperty("id").GetString()!;
        ExpectChange("upsert", id, "Reviewers", "ext-1", ["ada"], []);

        // Somebody already in it is not asked about again, and one request is one question.
        await AnswerAsync(PatchAsync(acme, id, Add("ada", "bob"), Remove("ada"), Rename("Leads"), new { op = "remove", path = "externalId" }));
        ExpectChange("upsert", id, "Leads", null, ["bob"], ["ada"]);

        // Nothing changed is nothing to ask.
        await AnswerAsync(PatchAsync(acme, id, Add("bob"), Rename("Leads")));
        await AnswerAsync(acme.PutAsJsonAsync($"{Groups}/{id}", Body("Leads", null, "bob")));
        Assert.Empty(_apps.Calls);

        await AnswerAsync(acme.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.NoContent);
        ExpectChange("delete", id, "Leads", null, [], ["bob"]);
    }

    private void ExpectChange(string change, string id, string name, string? externalId, string[] added, string[] removed)
    {
        Assert.Equal(
            ["seats groups/try", "board groups/try", "seats groups/confirm", "board groups/confirm"],
            _apps.Calls.Select(call => $"{call.App} {call.Phase}"));
        Assert.All(_apps.Calls, call => Assert.Equal($"Bearer key-of-{call.App}", call.Authorization));

        var body = _apps.Calls[0].Body;
        Assert.All(_apps.Calls, call => Assert.Equal(body.GetRawText(), call.Body.GetRawText()));
        Assert.NotEmpty(body.GetProperty("transactionId").GetString()!);
        Assert.Equal(Acme, body.GetProperty("organizationId").GetString());
        Assert.Equal(change, body.GetProperty("change").GetString());
        var group = body.GetProperty("group");
        Assert.Equal(id, group.GetProperty("id").GetString());
        Assert.Equal(name, group.GetProperty("displayName").GetString());
        Assert.Equal(externalId, group.TryGetProperty("externalId", out var external) ? external.GetString() : null);
        Assert.Equal(added, Ids(body, "addMembers"));
        Assert.Equal(removed, Ids(body, "removeMembers"));
        _apps.Calls.Clear();
    }

    private static string[] Ids(JsonElement body, string name) => [.. body.GetProperty(name).EnumerateArray().Select(id => id.GetString()!)];

    [Theory]
    [InlineData("""{"approved":false,"reason":"No seats left"}""", "No seats left")]
    [InlineData("""{"approved":false}""", "The group was refused.")]
    public async Task AnAppThatSaysNo_IsAnswered400InItsWords_AndNothingIsChanged(string answer, string detail)
    {
        App("board");
        App("seats");
        App("last");
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        await _events.WaitForCountAsync(Acme, 1);
        var before = JsonSerializer.Serialize(await StoredAsync(id));
        _factory.AuditLog.Entries.Clear();
        _apps.On("seats", "groups/try", () => FakeApps.Json(answer));

        foreach (var request in new Func<Task<HttpResponseMessage>>[]
                 {
                     () => acme.PostAsJsonAsync(Groups, Body("Two", null, "bob")),
                     () => acme.PutAsJsonAsync($"{Groups}/{id}", Body("Two", null, "bob")),
                     () => PatchAsync(acme, id, Add("bob")),
                     () => acme.DeleteAsync($"{Groups}/{id}"),
                 })
        {
            _apps.Calls.Clear();
            Assert.Equal(detail, await RefusedAsync(request()));

            // The one that had agreed hears that nothing came of it. The one that refused made no room.
            Assert.Equal(["board groups/try", "seats groups/try", "board groups/cancel"], _apps.Calls.Select(call => $"{call.App} {call.Phase}"));
            Assert.Equal(["transactionId", "organizationId"], _apps.Calls[2].Body.EnumerateObject().Select(property => property.Name));
            Assert.Equal(_apps.Calls[0].Body.GetProperty("transactionId").GetString(), _apps.Calls[2].Body.GetProperty("transactionId").GetString());
            Assert.Equal(before, JsonSerializer.Serialize(await StoredAsync(id)));
        }

        Assert.Single((await _factory.ScimGroupStore.ListAsync(null, 1, 10)).Groups);
        Assert.Empty(Audited());
        await _events.ExpectTypesAsync(Acme, RolesChanged);
    }

    [Fact]
    public async Task MembersAnAppRefuses_AreNamed_AndAPatchAppliesTheOthers()
    {
        App("seats");
        App("board");
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada", "bob", "cyd");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        _apps.Calls.Clear();
        // About somebody it was not asked about there is nothing to refuse.
        _apps.On("seats", "groups/try", () => FakeApps.Json(
            """{"refusedMembers":[{"userId":"bob","reason":"No seat for this one"},{"userId":"ada","reason":"Changed our mind"},{"userId":"zed"},null]}"""));
        _apps.On("board", "groups/try", () => FakeApps.Json("""{"approved":true,"refusedMembers":[{"userId":"bob","reason":"Nor here"}]}"""));

        Assert.Equal(
            "These members were refused: 'stranger' (not a member of this organization); 'bob' (No seat for this one)",
            await RefusedAsync(PatchAsync(acme, id, Add("bob", "stranger", "cyd"))));

        Assert.Equal(["ada", "cyd"], await InAsync(id));
        Assert.Equal(["Reviewer"], await GivenAsync("cyd"));
        Assert.Empty(await GivenAsync("bob"));
        Assert.Equal(["bob", "cyd"], Ids(_apps.Calls[0].Body, "addMembers"));
        Assert.Equal(["groups/try", "groups/try", "groups/confirm", "groups/confirm"], _apps.Calls.Select(call => call.Phase));
        Assert.All(_apps.Calls[2..], call => Assert.Equal(["cyd"], Ids(call.Body, "addMembers")));

        // Nothing is left of this one, and of a POST or a PUT nothing is done unless all of it is.
        var before = JsonSerializer.Serialize(await StoredAsync(id));
        foreach (var request in new Func<Task<HttpResponseMessage>>[]
                 {
                     () => PatchAsync(acme, id, Add("bob")),
                     () => acme.PutAsJsonAsync($"{Groups}/{id}", Body("Two", null, "ada", "bob")),
                     () => acme.PostAsJsonAsync(Groups, Body("Two", null, "ada", "bob")),
                 })
        {
            _apps.Calls.Clear();
            Assert.Contains("'bob' (No seat for this one)", await RefusedAsync(request()));
            Assert.Equal(["groups/try", "groups/try", "groups/cancel", "groups/cancel"], _apps.Calls.Select(call => call.Phase));
            Assert.Equal(before, JsonSerializer.Serialize(await StoredAsync(id)));
        }
        await _events.ExpectTypesAsync(Acme, RolesChanged, RolesChanged);
    }

    [Fact]
    public async Task ARemovalAnAppRefuses_LeavesThePersonIn()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", "ada", "bob");
        _apps.On("seats", "groups/try", () => FakeApps.Json("""{"refusedMembers":[{"userId":"ada","reason":"The last one who can"}]}"""));

        Assert.Contains("'ada' (The last one who can)", await RefusedAsync(PatchAsync(acme, id, Remove("ada", "bob"))));
        Assert.Equal(["ada"], await InAsync(id));
        Assert.Contains("'ada'", await RefusedAsync(acme.DeleteAsync($"{Groups}/{id}")));
        Assert.Equal(["ada"], await InAsync(id));
    }

    public static TheoryData<string, string> Failures
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var at in new[] { "try", "unreadable try", "confirm", "write", "written" })
                foreach (var change in new[] { "post", "put", "patch", "delete" })
                    data.Add(at, change);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task AFailure_IsA503_TheGroupIsAsItWas_AndTheSameRequestCanBeSentAgain(string at, string change)
    {
        App("board");
        App("seats");
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer"), ("Leads", "Lead")));
        Members("ada", "bob");
        var id = (await AnswerAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada")), HttpStatusCode.Created)).GetProperty("id").GetString()!;
        await _events.WaitForCountAsync(Acme, 1);
        async Task<string> StateAsync() => JsonSerializer.Serialize(new
        {
            Groups = (await _factory.ScimGroupStore.ListAsync(null, 1, 10)).Groups
                .Select(g => new { g.Id, g.DisplayName, g.ExternalId, g.OrganizationId, g.MemberUserIds }),
            Members = await _factory.OrganizationMembershipStore.ListByOrganizationAsync(Acme),
            Held = (await _factory.ScimGroupStore.FindByExternalIdAsync($"organization:{Acme}", "ext-1"))?.Id,
        });
        var before = await StateAsync();
        _factory.AuditLog.Entries.Clear();
        _apps.Calls.Clear();

        Task<HttpResponseMessage> SendAsync() => change switch
        {
            "post" => acme.PostAsJsonAsync(Groups, Body("Leads", "ext-2", "ada", "bob")),
            "put" => acme.PutAsJsonAsync($"{Groups}/{id}", Body("Leads", "ext-2", "bob")),
            "patch" => PatchAsync(acme, id, Rename("Leads"), Add("bob"), Remove("ada")),
            _ => acme.DeleteAsync($"{Groups}/{id}"),
        };
        switch (at)
        {
            case "try": _apps.On("seats", "groups/try", () => throw new HttpRequestException("unreachable")); break;
            case "unreadable try": _apps.On("seats", "groups/try", () => FakeApps.Json("<html>")); break;
            case "confirm": _apps.On("seats", "groups/confirm", () => new HttpResponseMessage(HttpStatusCode.InternalServerError)); break;
            default: _groups.FailNextWrite = at == "write" ? Failure.BeforeStoring : Failure.AfterStoring; break;
        }

        await RefusedAsync(SendAsync(), HttpStatusCode.ServiceUnavailable, null);

        Assert.Equal(before, await StateAsync());
        Assert.Empty(Audited());
        // Everyone who was asked, the one that failed too, and one that had already confirmed.
        Assert.Equal(["board groups/cancel", "seats groups/cancel"], _apps.Calls.Select(call => $"{call.App} {call.Phase}").Where(call => call.EndsWith("cancel", StringComparison.Ordinal)));
        await _events.ExpectTypesAsync(Acme, RolesChanged);

        _apps.Answers.Clear();
        _apps.Calls.Clear();
        await AnswerAsync(SendAsync(), change switch { "post" => HttpStatusCode.Created, "delete" => HttpStatusCode.NoContent, _ => HttpStatusCode.OK });
        Assert.Equal(["groups/try", "groups/try", "groups/confirm", "groups/confirm"], _apps.Calls.Select(call => call.Phase));
        Assert.NotEqual(before, await StateAsync());
    }

    [Fact]
    public async Task AnAppThatTakesLongerThanTenSecondsOverTry_IsWaitedFor()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada");
        // The try has 60 seconds by default; the client it is sent on must not have a shorter limit of its own.
        _apps.OnAsync("seats", "groups/try", async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(11));
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var id = await MakeAsync(acme, "Reviewers", "ada");

        Assert.Equal(["ada"], (await StoredAsync(id))!.MemberUserIds);
    }

    // Confirm is judged by its status: what a 2xx carries, however much, does not fail the change.
    [Fact]
    public async Task AConfirmAnswered2xxWithABodyOverTheCap_IsTaken()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada");
        _apps.On("seats", "groups/confirm", () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[Authagonal.Core.Services.SafeOutboundHttp.MaxResponseBytes + 1]),
        });

        var id = await MakeAsync(acme, "Reviewers", "ada");

        Assert.Equal(["ada"], (await StoredAsync(id))!.MemberUserIds);
    }

    [Theory]
    [InlineData("scim")]
    [InlineData("admin")]
    public async Task AMemberPutInAGroupWhileBeingRemoved_IsNotLeftInIt(string by)
    {
        var acme = await DirectoryAsync();
        await _factory.UserStore.CreateAsync(new AuthUser { Id = "ada", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST", IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
        Members("ada");
        await MakeAsync(acme, "Reviewers", "ada");
        var late = await MakeAsync(acme, "Leads");
        // Lands once the removal has listed the groups she is in, and before her membership is gone.
        _groups.BeforeWrite = async () =>
        {
            var group = (await StoredAsync(late))!;
            group.MemberUserIds.Add("ada");
            await _factory.ScimGroupStore.UpdateAsync(group);
        };

        if (by == "scim")
        {
            await AnswerAsync(acme.DeleteAsync("/scim/v2/Users/ada"), HttpStatusCode.NoContent);
        }
        else
        {
            await using var scope = _factory.Services.CreateAsyncScope();
            var removed = await scope.ServiceProvider.GetRequiredService<OrganizationOperations>()
                .RemoveMemberAsync(Acme, "ada", "test", CancellationToken.None);
            Assert.True(removed.Value);
        }

        Assert.Null(await _factory.OrganizationMembershipStore.GetAsync(Acme, "ada"));
        Assert.Empty(await InAsync(late));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeKeptButNeverConfirmed_IsAskedAboutAgain_WhenItIsSentAgain(bool removal)
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", removal ? ["ada", "bob"] : ["ada"]);
        var change = removal ? Remove("bob") : Add("bob");
        var list = removal ? "removeMembers" : "addMembers";
        // The confirm fails, and so does the write that would put the group back.
        _apps.On("seats", "groups/confirm", () =>
        {
            _groups.FailNextWrite = Failure.BeforeStoring;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        await RefusedAsync(PatchAsync(acme, id, change), HttpStatusCode.ServiceUnavailable, null);
        Assert.Equal(!removal, (await InAsync(id)).Contains("bob"));
        _apps.Answers.Clear();
        _apps.Calls.Clear();

        await AnswerAsync(PatchAsync(acme, id, change));

        Assert.Equal(["groups/try", "groups/confirm"], _apps.Calls.Select(call => call.Phase));
        Assert.All(_apps.Calls, call => Assert.Equal(["bob"], Ids(call.Body, list)));
        // Once confirmed it is done with: sent a third time it asks nobody.
        _apps.Calls.Clear();
        await AnswerAsync(PatchAsync(acme, id, change));
        Assert.Empty(_apps.Calls);
    }

    [Fact]
    public async Task WhatAnotherRequestConfirmed_StaysWhenAChangeIsTakenBack()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob", "cyd");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        var first = true;
        _apps.OnAsync("seats", "groups/confirm", async () =>
        {
            if (!first)
                return new HttpResponseMessage(HttpStatusCode.OK);
            first = false;
            await AnswerAsync(PatchAsync(acme, id, Add("cyd")));
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        await RefusedAsync(PatchAsync(acme, id, Rename("Leads"), Add("bob"), Remove("ada")), HttpStatusCode.ServiceUnavailable, null);

        // The other request told the apps of the first one's change with its own, and was answered 200 for both.
        var group = (await StoredAsync(id))!;
        Assert.Equal("Leads", group.DisplayName);
        Assert.Equal(["bob", "cyd"], group.MemberUserIds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AGroupThatChangedWhileTheAppsWereAsked_IsAskedAboutAgain()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob", "cyd");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        _apps.Calls.Clear();

        // Putting bob in alone now also takes cyd out, which nobody agreed to.
        var first = true;
        _apps.OnAsync("seats", "groups/try", async () =>
        {
            if (first)
            {
                first = false;
                await AnswerAsync(PatchAsync(acme, id, Add("cyd")));
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        await AnswerAsync(acme.PutAsJsonAsync($"{Groups}/{id}", Body("Reviewers", null, "bob")));

        Assert.Equal(["bob"], await InAsync(id));
        Assert.Equal(
            ["groups/try", "groups/try", "groups/confirm", "groups/cancel", "groups/try", "groups/confirm"], _apps.Calls.Select(call => call.Phase));
        Assert.Equal(["ada", "cyd"], Ids(_apps.Calls[^1].Body, "removeMembers"));

        // Somebody who left the organisation meanwhile does not get in.
        _apps.On("seats", "groups/try", () =>
        {
            _factory.OrganizationMembershipStore.DeleteAsync(Acme, "cyd").GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        Assert.Contains("'cyd'", await RefusedAsync(PatchAsync(acme, id, Add("cyd"))));
        Assert.Equal(["bob"], await InAsync(id));
        Assert.Equal("groups/cancel", _apps.Calls[^1].Phase);
    }

    [Fact]
    public async Task AWriteThatLandedAndWasAnsweredAsLost_IsConfirmed_NotCancelled()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        _apps.Calls.Clear();
        _groups.LoseNextAnswer = true;

        await AnswerAsync(PatchAsync(acme, id, Add("bob")));

        Assert.Equal(["ada", "bob"], await InAsync(id));
        Assert.Equal(["groups/try", "groups/confirm"], _apps.Calls.Select(call => call.Phase));
        Assert.Equal(["bob"], Ids(_apps.Calls[^1].Body, "addMembers"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChangeNeverConfirmed_IsToldToo_ByALaterRequestThatChangesSomethingElse(bool put)
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob", "cyd");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        _apps.On("seats", "groups/confirm", () =>
        {
            _groups.FailNextWrite = Failure.BeforeStoring;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        await RefusedAsync(PatchAsync(acme, id, Add("bob")), HttpStatusCode.ServiceUnavailable, null);
        _apps.Answers.Clear();
        _apps.Calls.Clear();

        await AnswerAsync(put
            ? acme.PutAsJsonAsync($"{Groups}/{id}", Body("Reviewers", null, "ada", "bob", "cyd"))
            : PatchAsync(acme, id, Add("bob", "cyd")));

        Assert.Equal(["groups/try", "groups/confirm"], _apps.Calls.Select(call => call.Phase));
        Assert.All(_apps.Calls, call => Assert.Equal(["bob", "cyd"], Ids(call.Body, "addMembers").Order(StringComparer.Ordinal)));
        Assert.Null((await StoredAsync(id))!.Unconfirmed);
    }

    [Fact]
    public async Task WhenTheLaterRequestFailsToo_BothAreTakenBack()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob", "cyd");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        var first = true;
        _apps.OnAsync("seats", "groups/confirm", async () =>
        {
            if (first)
            {
                first = false;
                await RefusedAsync(PatchAsync(acme, id, Add("cyd")), HttpStatusCode.ServiceUnavailable, null);
            }
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        await RefusedAsync(PatchAsync(acme, id, Add("bob")), HttpStatusCode.ServiceUnavailable, null);

        Assert.Equal(["ada"], await InAsync(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepeatThatSucceeds_IsNotUndone_WhenTheFirstConfirmFails(bool removal)
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", removal ? ["ada", "bob"] : ["ada"]);
        var change = removal ? Remove("bob") : Add("bob");
        var first = true;
        _apps.OnAsync("seats", "groups/confirm", async () =>
        {
            if (!first)
                return new HttpResponseMessage(HttpStatusCode.OK);
            first = false;
            await AnswerAsync(PatchAsync(acme, id, change));
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        await RefusedAsync(PatchAsync(acme, id, change), HttpStatusCode.ServiceUnavailable, null);

        Assert.Equal(!removal, (await InAsync(id)).Contains("bob"));
        Assert.Null((await StoredAsync(id))!.Unconfirmed);
    }

    /// <summary>A change that is written and then neither confirmed nor put back: the group keeps it, marked.</summary>
    private async Task KeepUnconfirmedAsync(Func<Task<HttpResponseMessage>> request)
    {
        _apps.On("seats", "groups/confirm", () =>
        {
            _groups.FailNextWrite = Failure.BeforeStoring;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        await RefusedAsync(request(), HttpStatusCode.ServiceUnavailable, null);
        _apps.Answers.Clear();
        _apps.Calls.Clear();
    }

    [Theory]
    [InlineData(false, """{"refusedMembers":[{"userId":"bob","reason":"No seat"}]}""")]
    [InlineData(true, """{"refusedMembers":[{"userId":"bob","reason":"No seat"}]}""")]
    [InlineData(false, """{"approved":false,"reason":"No seat"}""")]
    [InlineData(true, """{"approved":false,"reason":"No seat"}""")]
    public async Task AKeptAddTheAppsThenRefuse_IsTakenOutOfTheGroup(bool put, string answer)
    {
        App();
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        await KeepUnconfirmedAsync(() => PatchAsync(acme, id, Add("bob")));
        Assert.Contains("bob", await InAsync(id));
        _apps.On("seats", "groups/try", () => FakeApps.Json(answer));

        var detail = await RefusedAsync(put
            ? acme.PutAsJsonAsync($"{Groups}/{id}", Body("Reviewers", null, "ada", "bob"))
            : PatchAsync(acme, id, Add("bob")));

        Assert.Contains("No seat", detail);
        Assert.Equal(["ada"], await InAsync(id));
        Assert.Null((await StoredAsync(id))!.Unconfirmed);
        Assert.Empty(await GivenAsync("bob"));
    }

    [Fact]
    public async Task AKeptRemovalTheAppsThenRefuse_PutsThePersonBack()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", "ada", "bob");
        await KeepUnconfirmedAsync(() => PatchAsync(acme, id, Remove("bob")));
        _apps.On("seats", "groups/try", () => FakeApps.Json("""{"refusedMembers":[{"userId":"bob","reason":"Stays"}]}"""));

        Assert.Contains("Stays", await RefusedAsync(PatchAsync(acme, id, Remove("bob"))));

        Assert.Equal(["ada", "bob"], (await InAsync(id)).Order(StringComparer.Ordinal));
        Assert.Null((await StoredAsync(id))!.Unconfirmed);
    }

    [Fact]
    public async Task ADeleteRepeatedWhileTheFirstConfirmFails_LeavesTheGroupGone()
    {
        App();
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        var first = true;
        _apps.OnAsync("seats", "groups/confirm", async () =>
        {
            if (!first)
                return new HttpResponseMessage(HttpStatusCode.OK);
            first = false;
            await AnswerAsync(acme.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.NoContent);
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        await RefusedAsync(acme.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.ServiceUnavailable, null);

        Assert.Null(await StoredAsync(id));
        Assert.Empty(await GivenAsync("ada"));
    }

    [Fact]
    public async Task ADeletionThatIsConfirmed_LeavesTheGroupGone_ThoughARepeatOfItWasRefusedMeanwhile()
    {
        App();
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        _apps.OnAsync("seats", "groups/confirm", async () =>
        {
            _apps.On("seats", "groups/try", () => FakeApps.Json("""{"approved":false,"reason":"Busy"}"""));
            await RefusedAsync(acme.DeleteAsync($"{Groups}/{id}"));
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await AnswerAsync(acme.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.NoContent);

        Assert.Null(await StoredAsync(id));
        Assert.Empty(await GivenAsync("ada"));
    }

    [Fact]
    public async Task ADeletionTheAppsNeverHeardOf_IsToldToThem_WhenItIsSentAgain()
    {
        App();
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada");
        var id = (await AnswerAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada")), HttpStatusCode.Created)).GetProperty("id").GetString()!;
        await KeepUnconfirmedAsync(() => acme.DeleteAsync($"{Groups}/{id}"));

        // To the directory it is gone, and gives nothing.
        await AnswerAsync(acme.GetAsync($"{Groups}/{id}"), HttpStatusCode.NotFound);
        await AnswerAsync(PatchAsync(acme, id, Add("ada")), HttpStatusCode.NotFound);
        Assert.Equal(0, (await AnswerAsync(acme.GetAsync(Groups))).GetProperty("totalResults").GetInt32());
        Assert.Equal(0, (await AnswerAsync(acme.GetAsync($"{Groups}?filter=displayName eq \"Reviewers\""))).GetProperty("totalResults").GetInt32());

        await AnswerAsync(acme.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.NoContent);

        Assert.Equal(["groups/try", "groups/confirm"], _apps.Calls.Select(call => call.Phase));
        Assert.All(_apps.Calls, call => Assert.Equal(("delete", "ext-1"),
            (call.Body.GetProperty("change").GetString(), call.Body.GetProperty("group").GetProperty("externalId").GetString())));
        Assert.All(_apps.Calls, call => Assert.Equal(["ada"], Ids(call.Body, "removeMembers")));
        Assert.Null(await StoredAsync(id));
        Assert.Empty(await GivenAsync("ada"));
    }

    [Fact]
    public async Task AKeptDeletionTheAppsThenRefuse_BringsTheGroupBack()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada");
        var id = (await AnswerAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada")), HttpStatusCode.Created)).GetProperty("id").GetString()!;
        await KeepUnconfirmedAsync(() => acme.DeleteAsync($"{Groups}/{id}"));
        _apps.On("seats", "groups/try", () => FakeApps.Json("""{"approved":false,"reason":"Keep it"}"""));

        Assert.Contains("Keep it", await RefusedAsync(acme.DeleteAsync($"{Groups}/{id}")));

        await AnswerAsync(acme.GetAsync($"{Groups}/{id}"));
        Assert.Equal(("ext-1", null), ((await StoredAsync(id))!.ExternalId, (await StoredAsync(id))!.Unconfirmed));
        Assert.Equal(["ada"], await InAsync(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APutBack_DoesNotReturnSomebodyWhoHasLeftTheOrganisation(bool deletion)
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", "ada", "bob");
        _apps.On("seats", "groups/confirm", () =>
        {
            _factory.OrganizationMembershipStore.DeleteAsync(Acme, "bob").GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        await RefusedAsync(deletion ? acme.DeleteAsync($"{Groups}/{id}") : PatchAsync(acme, id, Remove("bob")), HttpStatusCode.ServiceUnavailable, null);

        Assert.Equal(["ada"], await InAsync(id));
    }

    [Fact]
    public async Task ARefusalOfSomethingElse_LeavesWhoeverWasAddedAndAnsweredFor()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob", "cyd");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        _apps.On("seats", "groups/confirm", () =>
        {
            // Bob's add is answered 200, but the mark stays.
            _groups.FailNextWrite = Failure.BeforeStoring;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        await AnswerAsync(PatchAsync(acme, id, Add("bob")));
        _apps.Answers.Clear();
        _apps.On("seats", "groups/try", () => FakeApps.Json("""{"approved":false,"reason":"No room for cyd"}"""));

        await RefusedAsync(PatchAsync(acme, id, Add("cyd")));

        Assert.Equal(["ada", "bob"], (await InAsync(id)).Order());
    }

    // Makes the stored group's unconfirmed changes older than any confirm takes.
    private async Task AgeAsync(string id, int minutes = 6)
    {
        var group = (await StoredAsync(id))!;
        foreach (var change in group.Unconfirmed!.Changes)
            change.At -= TimeSpan.FromMinutes(minutes);
        Assert.True(await _factory.ScimGroupStore.TryUpdateAsync(group));
    }

    // Every app confirms, and the note of it never reaches the store.
    private void ConfirmWithoutTheNote() => _apps.On("seats", "groups/confirm", () =>
    {
        _groups.FailNextWrite = Failure.BeforeStoring;
        return new HttpResponseMessage(HttpStatusCode.OK);
    });

    [Theory]
    [InlineData(Never)]
    [InlineData(NoBob)]
    public async Task ARefusalLongAfterAConfirmedRemoval_DoesNotBringThePersonBack(string answer)
    {
        App();
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada", "bob", "cyd");
        var id = await MakeAsync(acme, "Reviewers", "ada", "bob");
        ConfirmWithoutTheNote();
        await AnswerAsync(PatchAsync(acme, id, Remove("bob")));
        await AgeAsync(id);
        _apps.Answers.Clear();
        _apps.On("seats", "groups/try", () => FakeApps.Json(answer));

        // Refused whole, the request fails; refused of bob alone, it goes through.
        if (answer == Never)
            await RefusedAsync(PatchAsync(acme, id, Add("cyd")));
        else
            await AnswerAsync(PatchAsync(acme, id, Add("cyd")));

        Assert.Equal(answer == Never ? ["ada"] : ["ada", "cyd"], (await InAsync(id)).Order(StringComparer.Ordinal));
        Assert.Empty(await GivenAsync("bob"));
    }

    [Fact]
    public async Task ARefusalLongAfterAConfirmedCreation_LeavesTheGroupStanding()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "cyd");
        ConfirmWithoutTheNote();
        var id = (await AnswerAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada")), HttpStatusCode.Created))
            .GetProperty("id").GetString()!;
        await AgeAsync(id);
        _apps.Answers.Clear();
        _apps.On("seats", "groups/try", () => FakeApps.Json(Never));

        await RefusedAsync(PatchAsync(acme, id, Add("cyd")));

        Assert.Equal("ext-1", (await StoredAsync(id))!.ExternalId);
        await AnswerAsync(acme.GetAsync($"{Groups}/{id}"));
    }

    [Fact]
    public async Task ARefusalLongAfterAConfirmedDeletion_DoesNotBringTheGroupBack()
    {
        App();
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        ConfirmWithoutTheNote();
        await AnswerAsync(acme.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.NoContent);
        await AgeAsync(id);
        _apps.Answers.Clear();
        _apps.On("seats", "groups/try", () => FakeApps.Json(Never));

        await RefusedAsync(acme.DeleteAsync($"{Groups}/{id}"));

        await AnswerAsync(acme.GetAsync($"{Groups}/{id}"), HttpStatusCode.NotFound);
        Assert.Empty(await GivenAsync("ada"));
    }

    [Fact]
    public async Task ARefusalWhileAnAddIsBeingConfirmed_LeavesThatAdd()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob", "cyd");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        _apps.OnAsync("seats", "groups/confirm", async () =>
        {
            _apps.On("seats", "groups/try", () => FakeApps.Json("""{"approved":false,"reason":"No room for cyd"}"""));
            await RefusedAsync(PatchAsync(acme, id, Add("cyd")));
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await AnswerAsync(PatchAsync(acme, id, Add("bob")));

        Assert.Equal(["ada", "bob"], (await InAsync(id)).Order());
    }

    [Fact]
    public async Task WhenTheLaterRequestFailsAfterARename_TheMembersHaveTheRoleOfTheNamePutBack()
    {
        App();
        var acme = await DirectoryAsync(groupRoles: Gives(("Admins", "Admin")));
        Members("ada", "cyd");
        var id = await MakeAsync(acme, "Admins", "ada");
        var later = Task.CompletedTask;
        var reached = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var first = true;
        _apps.OnAsync("seats", "groups/confirm", async () =>
        {
            if (first)
            {
                first = false;
                later = RefusedAsync(PatchAsync(acme, id, Add("cyd")), HttpStatusCode.ServiceUnavailable, null);
                await reached.Task;
            }
            else
            {
                reached.SetResult();
                await release.Task;
            }
            return Failed();
        });

        await RefusedAsync(PatchAsync(acme, id, Rename("X")), HttpStatusCode.ServiceUnavailable, null);
        release.SetResult();
        await later;

        Assert.Equal("Admins", (await StoredAsync(id))!.DisplayName);
        Assert.Contains("Admin", await GivenAsync("ada"));
    }

    // ----- final review, round 1 -----

    private const string NoBob = """{"refusedMembers":[{"userId":"bob","reason":"No seat"}]}""";
    private const string Never = """{"approved":false,"reason":"Never"}""";

    private static HttpResponseMessage Failed() => new(HttpStatusCode.InternalServerError);

    [Theory]
    [InlineData(false, NoBob)]
    [InlineData(true, NoBob)]
    [InlineData(false, Never)]
    [InlineData(true, Never)]
    public async Task ARefusedRepeat_DoesNotUndoTheChangeStillBeingConfirmed(bool removal, string answer)
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", removal ? ["ada", "bob"] : ["ada"]);
        var change = removal ? Remove("bob") : Add("bob");
        _apps.OnAsync("seats", "groups/confirm", async () =>
        {
            _apps.On("seats", "groups/try", () => FakeApps.Json(answer));
            await RefusedAsync(PatchAsync(acme, id, change));
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await AnswerAsync(PatchAsync(acme, id, change));

        Assert.Equal(!removal, (await InAsync(id)).Contains("bob"));
    }

    private void RefuseBobAlways() => _apps.OnAsync("seats", "groups/try", () => Task.FromResult(
        Ids(_apps.Calls[^1].Body, "addMembers").Contains("bob") ? FakeApps.Json(Never) : new HttpResponseMessage(HttpStatusCode.OK)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWholeRefusalBecauseOfAKeptAdd_TakesItOut_AndDoesNotBlockTheRest(bool put)
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob", "cyd");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        await KeepUnconfirmedAsync(() => PatchAsync(acme, id, Add("bob")));
        RefuseBobAlways();

        if (put)
        {
            // The request itself asks for bob, so it is refused, and he is no longer left in.
            await RefusedAsync(acme.PutAsJsonAsync($"{Groups}/{id}", Body("Reviewers", null, "ada", "bob", "cyd")));
            Assert.Equal(["ada"], await InAsync(id));
            await AnswerAsync(PatchAsync(acme, id, Add("cyd")));
        }
        else
        {
            await AnswerAsync(PatchAsync(acme, id, Add("cyd")));
        }

        Assert.Equal(["ada", "cyd"], (await InAsync(id)).Order(StringComparer.Ordinal));
        Assert.Null((await StoredAsync(id))!.Unconfirmed);
    }

    [Fact]
    public async Task PatchesThatKeepComing_DoNotKeepAnAbandonedAddUnderWay()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob", "cyd", "dan");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        // Left as by a process that stopped before it recorded the confirm: not given up, so under way for a while.
        ConfirmWithoutTheNote();
        await AnswerAsync(PatchAsync(acme, id, Add("bob")));
        _apps.Answers.Clear();
        _apps.OnAsync("seats", "groups/try", () => Task.FromResult(
            Ids(_apps.Calls[^1].Body, "addMembers").Contains("bob") ? FakeApps.Json(NoBob) : new HttpResponseMessage(HttpStatusCode.OK)));

        // Four minutes on bob may yet be confirmed, and stays.
        await AgeAsync(id, 4);
        await RefusedAsync(PatchAsync(acme, id, Add("bob", "cyd")));
        Assert.Equal(["ada", "bob", "cyd"], (await InAsync(id)).Order(StringComparer.Ordinal));

        // Eight minutes after bob was added nothing of that change is on its way, whatever was patched since.
        await AgeAsync(id, 4);
        await RefusedAsync(PatchAsync(acme, id, Add("bob", "dan")));
        Assert.Equal(["ada", "cyd", "dan"], (await InAsync(id)).Order(StringComparer.Ordinal));
        Assert.Null((await StoredAsync(id))!.Unconfirmed);
    }

    [Fact]
    public async Task ARefusalWhileAnOldAddIsBeingToldAgain_LeavesThePersonIn()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob", "cyd");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        ConfirmWithoutTheNote();
        await AnswerAsync(PatchAsync(acme, id, Add("bob")));
        await AgeAsync(id);
        _apps.Answers.Clear();
        // The request that tells of bob again changes nothing itself, and is between its write and its confirm.
        _apps.OnAsync("seats", "groups/confirm", async () =>
        {
            _apps.Answers.Clear();
            _apps.OnAsync("seats", "groups/try", () => Task.FromResult(
                Ids(_apps.Calls[^1].Body, "addMembers").Contains("bob") ? FakeApps.Json(NoBob) : new HttpResponseMessage(HttpStatusCode.OK)));
            await RefusedAsync(PatchAsync(acme, id, Add("bob", "cyd")));
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await AnswerAsync(PatchAsync(acme, id, Add("ada")));

        Assert.Equal(["ada", "bob", "cyd"], (await InAsync(id)).Order(StringComparer.Ordinal));
        Assert.Null((await StoredAsync(id))!.Unconfirmed);
    }

    [Fact]
    public async Task ARefusedDeletion_KeepsWhatWasUnconfirmedBeforeIt()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        await KeepUnconfirmedAsync(() => PatchAsync(acme, id, Add("bob")));
        await KeepUnconfirmedAsync(() => acme.DeleteAsync($"{Groups}/{id}"));
        _apps.On("seats", "groups/try", () => FakeApps.Json(Never));
        await RefusedAsync(acme.DeleteAsync($"{Groups}/{id}"));
        _apps.Answers.Clear();
        _apps.Calls.Clear();

        await AnswerAsync(PatchAsync(acme, id, Add("bob")));

        Assert.Equal(["groups/try", "groups/confirm"], _apps.Calls.Select(call => call.Phase));
        Assert.Equal(["bob"], Ids(_apps.Calls[0].Body, "addMembers"));
    }

    [Fact]
    public async Task AKeptRenameTheAppsThenRefuse_GivesTheOldNameAndItsRolesBack()
    {
        App();
        var acme = await DirectoryAsync(groupRoles: Gives(("Admins", "Admin")));
        Members("ada");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        await KeepUnconfirmedAsync(() => PatchAsync(acme, id, Rename("Admins")));
        _apps.On("seats", "groups/try", () => FakeApps.Json(Never));

        await RefusedAsync(PatchAsync(acme, id, Rename("Admins")));

        Assert.Equal("Reviewers", (await StoredAsync(id))!.DisplayName);
        Assert.Empty(await GivenAsync("ada"));
    }

    [Fact]
    public async Task AKeptNewGroupTheAppsThenRefuse_IsRemoved()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada");
        _apps.On("seats", "groups/confirm", () =>
        {
            _groups.FailNextWrite = Failure.BeforeStoring;
            return Failed();
        });
        await RefusedAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada")), HttpStatusCode.ServiceUnavailable, null);
        _apps.Answers.Clear();
        var id = (await _factory.ScimGroupStore.FindByExternalIdAsync($"organization:{Acme}", "ext-1"))!.Id;
        _apps.On("seats", "groups/try", () => FakeApps.Json(Never));

        await RefusedAsync(PatchAsync(acme, id, Add("ada")));

        Assert.Null(await StoredAsync(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenBothFail_TheFirstOneFailingFirst_EverythingIsTakenBack(bool deletion)
    {
        App();
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        Task<HttpResponseMessage> SendAsync() => deletion ? acme.DeleteAsync($"{Groups}/{id}") : PatchAsync(acme, id, Add("bob"));
        var waiting = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        Task<HttpResponseMessage>? second = null;
        _apps.OnAsync("seats", "groups/confirm", async () =>
        {
            if (second is null)
            {
                _apps.OnAsync("seats", "groups/confirm", async () =>
                {
                    waiting.SetResult();
                    await release.Task;
                    return Failed();
                });
                second = SendAsync();
                await waiting.Task;
            }
            return Failed();
        });

        await RefusedAsync(SendAsync(), HttpStatusCode.ServiceUnavailable, null);
        release.SetResult();
        await RefusedAsync(second!, HttpStatusCode.ServiceUnavailable, null);

        await AnswerAsync(acme.GetAsync($"{Groups}/{id}"));
        Assert.Equal(["ada"], await InAsync(id));
        Assert.Null((await StoredAsync(id))!.Unconfirmed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedWriteThatNeverLanded_DoesNotTakeBackWhatARepeatDid(bool removal)
    {
        var acme = await DirectoryAsync();
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", removal ? ["ada", "bob"] : ["ada"]);
        var change = removal ? Remove("bob") : Add("bob");
        _groups.BeforeWrite = async () => await AnswerAsync(PatchAsync(acme, id, change));
        _groups.FailNextWrite = Failure.BeforeStoring;

        await RefusedAsync(PatchAsync(acme, id, change), HttpStatusCode.ServiceUnavailable, null);

        Assert.Equal(!removal, (await InAsync(id)).Contains("bob"));
    }

    [Fact]
    public async Task ADeletionThatFailed_DoesNotBringBackAGroupARepeatDeleted()
    {
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        _groups.BeforeWrite = async () =>
        {
            using var repeat = await acme.DeleteAsync($"{Groups}/{id}");
            Assert.Equal(HttpStatusCode.NoContent, repeat.StatusCode);
        };
        _groups.FailNextWrite = Failure.BeforeStoring;

        await RefusedAsync(acme.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.ServiceUnavailable, null);

        Assert.Null(await StoredAsync(id));
        Assert.Empty(await GivenAsync("ada"));
    }

    [Fact]
    public async Task ADeletionThatFailed_DoesNotBringBackAGroupARepeatDeletedWhileItWasBeingPutBack()
    {
        var acme = await DirectoryAsync(groupRoles: Gives(("Reviewers", "Reviewer")));
        Members("ada");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        var repeated = false;
        // The first write is the deletion that fails; the one after it is the putting back, which has read the row.
        _groups.BeforeWrite = () =>
        {
            _groups.BeforeWrite = async () =>
            {
                using var repeat = await acme.DeleteAsync($"{Groups}/{id}");
                Assert.Equal(HttpStatusCode.NoContent, repeat.StatusCode);
                repeated = true;
            };
            return Task.CompletedTask;
        };
        _groups.FailNextWrite = Failure.BeforeStoring;

        await RefusedAsync(acme.DeleteAsync($"{Groups}/{id}"), HttpStatusCode.ServiceUnavailable, null);

        Assert.True(repeated);
        Assert.Null(await StoredAsync(id));
        Assert.Empty(await GivenAsync("ada"));
    }

    [Fact]
    public async Task APutBack_DoesNotGiveTwoGroupsOneExternalId()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada");
        var id = (await AnswerAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-x", "ada")), HttpStatusCode.Created)).GetProperty("id").GetString()!;
        _apps.OnAsync("seats", "groups/confirm", async () =>
        {
            _apps.Answers.Clear();
            await AnswerAsync(acme.PostAsJsonAsync(Groups, Body("Leads", "ext-x", "ada")), HttpStatusCode.Created);
            return Failed();
        });

        await RefusedAsync(acme.PutAsJsonAsync($"{Groups}/{id}", Body("Reviewers", "ext-y", "ada")), HttpStatusCode.ServiceUnavailable, null);

        var (all, _) = await _factory.ScimGroupStore.ListAsync(null, 1, 10);
        Assert.Single(all, group => group.ExternalId == "ext-x");
    }

    [Fact]
    public async Task AWithdrawalThatFails_StillCancelsWhatTheAppAgreedTo()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada", "bob");
        var id = await MakeAsync(acme, "Reviewers", "ada");
        await KeepUnconfirmedAsync(() => PatchAsync(acme, id, Add("bob")));
        _apps.On("seats", "groups/try", () =>
        {
            _groups.FailNextWrite = Failure.BeforeStoring;
            return FakeApps.Json(NoBob);
        });

        await RefusedAsync(PatchAsync(acme, id, Add("bob")), HttpStatusCode.ServiceUnavailable, null);

        Assert.Equal(["groups/try", "groups/cancel"], _apps.Calls.Select(call => call.Phase));
    }

    [Fact]
    public async Task AGroupThatCannotBeRead_IsA503()
    {
        var acme = await DirectoryAsync();
        Members("ada");
        var id = await MakeAsync(acme, "Reviewers");
        _groups.FailNextGet = true;

        await RefusedAsync(PatchAsync(acme, id, Add("ada")), HttpStatusCode.ServiceUnavailable, null);
    }

    [Fact]
    public async Task ACreationThatWasCutOff_IsFinishedByThePostSentAgain()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada");
        _apps.On("seats", "groups/confirm", () =>
        {
            _groups.FailNextWrite = Failure.BeforeStoring;
            return Failed();
        });
        await RefusedAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada")), HttpStatusCode.ServiceUnavailable, null);
        _apps.Answers.Clear();
        _apps.Calls.Clear();

        await AnswerAsync(acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada")), HttpStatusCode.Created);

        Assert.Equal(["groups/try", "groups/confirm"], _apps.Calls.Select(call => call.Phase));
        Assert.Equal(["ada"], Ids(_apps.Calls[0].Body, "addMembers"));
    }

    [Fact]
    public async Task APostSentAgain_WhoseGroupIsTakenBack_AsksAboutTheNewOneBeforeConfirmingIt()
    {
        App();
        var acme = await DirectoryAsync();
        Members("ada");
        var asked = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        Task<HttpResponseMessage>? again = null;
        Task<HttpResponseMessage> SendAsync() => acme.PostAsJsonAsync(Groups, Body("Reviewers", "ext-1", "ada"));
        _apps.OnAsync("seats", "groups/confirm", async () =>
        {
            _apps.Answers.Clear();
            _apps.OnAsync("seats", "groups/try", async () =>
            {
                asked.TrySetResult();
                await release.Task;
                return new HttpResponseMessage(HttpStatusCode.OK);
            });
            again = SendAsync();
            await asked.Task;
            return Failed();
        });

        await RefusedAsync(SendAsync(), HttpStatusCode.ServiceUnavailable, null);
        release.SetResult();
        await AnswerAsync(again!, HttpStatusCode.Created);

        var named = _apps.Calls.Where(call => call.Phase is "groups/try" or "groups/confirm")
            .GroupBy(call => call.Body.GetProperty("transactionId").GetString(), call => call.Body.GetProperty("group").GetProperty("id").GetString());
        Assert.All(named, transaction => Assert.Single(transaction.Distinct()));
    }

    // ----- doubles -----

    private sealed class Registered(List<ProvisioningApp> apps) : IProvisioningAppProvider
    {
        public Task<IReadOnlyList<ProvisioningApp>> GetAppsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ProvisioningApp>>([.. apps]);
    }

    /// <summary>The host's apps, told apart by their host name. One that has no answer of its own says an empty 200.</summary>
    private sealed class FakeApps : HttpMessageHandler
    {
        public List<(string App, string Phase, JsonElement Body, string? Authorization)> Calls { get; } = [];

        public Dictionary<(string App, string Phase), Func<Task<HttpResponseMessage>>> Answers { get; } = [];

        public void On(string app, string phase, Func<HttpResponseMessage> answer) => OnAsync(app, phase, () => Task.FromResult(answer()));

        public void OnAsync(string app, string phase, Func<Task<HttpResponseMessage>> answer) => Answers[(app, phase)] = answer;

        public static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var app = request.RequestUri!.Host.Split('.')[0];
            var phase = request.RequestUri.AbsolutePath["/hooks/".Length..];
            var body = request.Content is null ? default : JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct)).RootElement;
            Calls.Add((app, phase, body, request.Headers.Authorization?.ToString()));
            // Waited for on the caller's token, so a deadline cuts a slow app off as it would on the wire.
            return Answers.TryGetValue((app, phase), out var answer) ? await answer().WaitAsync(ct) : new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private enum Failure { None, BeforeStoring, AfterStoring }

    /// <summary>The factory's own group store, whose next write can fail or have another request land before it.</summary>
    private sealed class HookedGroupStore(IScimGroupStore inner) : IScimGroupStore
    {
        public Failure FailNextWrite { get; set; }

        /// <summary>Fails the next read of every group there is, which only working the roles out does.</summary>
        public bool FailNextList { get; set; }

        /// <summary>The next conditional write lands and is answered as one that did not.</summary>
        public bool LoseNextAnswer { get; set; }

        /// <summary>Fails the next read of one group.</summary>
        public bool FailNextGet { get; set; }

        /// <summary>Runs once, before the next write.</summary>
        public Func<Task>? BeforeWrite { get; set; }

        private async Task<T> WriteAsync<T>(Func<Task<T>> write)
        {
            var (before, failure) = (BeforeWrite, FailNextWrite);
            (BeforeWrite, FailNextWrite) = (null, Failure.None);
            if (before is not null)
                await before();
            if (failure == Failure.BeforeStoring)
                throw new IOException("the store is down");
            var written = await write();
            return failure == Failure.None ? written : throw new IOException("the store is down");
        }

        private Task WriteAsync(Func<Task> write) => WriteAsync(async () => { await write(); return true; });

        public Task<ScimGroup?> GetAsync(string groupId, CancellationToken ct = default)
        {
            if (!FailNextGet)
                return inner.GetAsync(groupId, ct);
            FailNextGet = false;
            throw new IOException("the store is down");
        }

        public Task<ScimGroup?> FindByExternalIdAsync(string organizationId, string externalId, CancellationToken ct = default) =>
            inner.FindByExternalIdAsync(organizationId, externalId, ct);

        public Task<(IReadOnlyList<ScimGroup> Groups, int TotalCount)> ListAsync(string? organizationId, int startIndex, int count, CancellationToken ct = default)
        {
            if (!FailNextList || count != int.MaxValue)
                return inner.ListAsync(organizationId, startIndex, count, ct);
            FailNextList = false;
            throw new IOException("the store is down");
        }

        public Task<IReadOnlyList<ScimGroup>> GetGroupsByUserIdAsync(string userId, CancellationToken ct = default) => inner.GetGroupsByUserIdAsync(userId, ct);
        public Task CreateAsync(ScimGroup group, CancellationToken ct = default) => WriteAsync(() => inner.CreateAsync(group, ct));
        public Task UpdateAsync(ScimGroup group, CancellationToken ct = default) => WriteAsync(() => inner.UpdateAsync(group, ct));
        public async Task<bool> TryUpdateAsync(ScimGroup group, CancellationToken ct = default)
        {
            var written = await WriteAsync(() => inner.TryUpdateAsync(group, ct));
            (written, LoseNextAnswer) = (written && !LoseNextAnswer, false);
            return written;
        }
        public Task DeleteAsync(string groupId, CancellationToken ct = default) => WriteAsync(() => inner.DeleteAsync(groupId, ct));
    }
}
