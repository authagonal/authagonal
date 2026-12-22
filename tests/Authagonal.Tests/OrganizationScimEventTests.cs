using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// Which of an organisation's membership events each SCIM write fires: one for a change of standing or of the
/// roles that count, and none for anything else.
/// </summary>
public sealed class OrganizationScimEventTests : IAsyncDisposable
{
    private const string Acme = "org_acme";
    private const string Users = "/scim/v2/Users";
    private const string Groups = "/scim/v2/Groups";
    private const string Joined = "organization.member.joined";
    private const string Suspended = "organization.member.suspended";
    private const string Removed = "organization.member.removed";
    private const string RolesChanged = "organization.member.roles_changed";

    private readonly AuthagonalTestFactory _factory = new();
    private readonly OrganizationEventLog _events;
    private readonly List<string> _fired = [];

    public OrganizationScimEventTests()
    {
        _factory.Configuration["Scim:RoleMap:OrgAdmin:0"] = "Administrator";
        _factory.Configuration["Scim:RoleMap:User:0"] = "Member";
        _events = _factory.EnableOrganizationEvents();
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    // ----- helpers -----

    private async Task<HttpClient> DirectoryAsync()
    {
        await _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = Acme,
            Slug = "acme",
            DisplayName = "Acme",
            CreatedAt = DateTimeOffset.UtcNow,
            Domains = [new OrganizationDomain { Domain = "acme.test", VerifiedAt = DateTimeOffset.UtcNow }],
            Scim = new() { GroupRoles = new() { ["Reviewers"] = ["Reviewer"], ["Admins"] = ["Administrator"] } },
        });
        var (_, token) = await _factory.SeedScimClientAsync("directory", Acme, organizationScoped: true);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<string> AccountAsync(string email, string? status = null)
    {
        var account = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            SecurityStamp = "stamp",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await _factory.UserStore.CreateAsync(account);
        // Straight into the store beneath the decorator, so that being there already fires nothing.
        if (status is not null)
            _factory.OrganizationMembershipStore.With(Acme, account.Id, status, "Member");
        return account.Id;
    }

    /// <summary>The events since the last call are exactly <paramref name="types"/>.</summary>
    private async Task FiredAsync(params string[] types)
    {
        _fired.AddRange(types);
        await _events.ExpectTypesAsync(Acme, [.. _fired]);
    }

    private static async Task<JsonElement> AnswerAsync(Task<HttpResponseMessage> request, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement;
    }

    private static object Person(string userName, string? externalId = null, bool? active = null, params string[] roles) => new
    {
        userName,
        externalId,
        active,
        roles = roles.Length == 0 ? null : roles.Select(value => new { value }).ToArray(),
    };

    private static async Task<string> PostAsync(HttpClient directory, object person) =>
        (await AnswerAsync(directory.PostAsJsonAsync(Users, person), HttpStatusCode.Created)).GetProperty("id").GetString()!;

    private static Task<JsonElement> PatchAsync(HttpClient directory, string id, string path, object value) =>
        AnswerAsync(directory.PatchAsJsonAsync($"{Users}/{id}", new { Operations = new[] { new { op = "Replace", path, value } } }));

    private static object Roles(params string[] values) => values.Select(value => new { value }).ToArray();

    private static async Task<string> GroupAsync(HttpClient directory, string name, params string[] members) =>
        (await AnswerAsync(
            directory.PostAsJsonAsync(Groups, new { displayName = name, members = members.Select(value => new { value }) }),
            HttpStatusCode.Created)).GetProperty("id").GetString()!;

    // ----- people -----

    [Fact]
    public async Task SomebodyAdded_Joins_OrIsSuspended()
    {
        var acme = await DirectoryAsync();

        await PostAsync(acme, Person("ada@acme.test", roles: "OrgAdmin"));
        await FiredAsync(Joined);

        await PostAsync(acme, Person("bob@acme.test", active: false));
        await FiredAsync(Suspended);

        await AccountAsync("cy@acme.test");
        await PostAsync(acme, Person("cy@acme.test"));
        await FiredAsync(Joined);
    }

    [Fact]
    public async Task ALinkAlone_AndAWriteThatChangesNothing_FireNothing()
    {
        var acme = await DirectoryAsync();
        var member = await AccountAsync("ada@acme.test", MembershipStatus.Active);
        var invited = await AccountAsync("bob@acme.test", MembershipStatus.Invited);

        await PostAsync(acme, Person("ada@acme.test", "ext-ada"));
        await PostAsync(acme, Person("bob@acme.test", "ext-bob"));
        await PatchAsync(acme, member, "externalId", "ext-ada-2");
        await PatchAsync(acme, member, "name.givenName", "Ada");
        await PatchAsync(acme, member, "active", "True");
        await PatchAsync(acme, member, "roles", Roles("User"));
        await AnswerAsync(acme.PutAsJsonAsync($"{Users}/{member}", Person("ada@acme.test", "ext-ada-2", active: true, "User")));
        await FiredAsync();

        await PatchAsync(acme, invited, "active", "True");
        await FiredAsync(Joined);
    }

    [Fact]
    public async Task AChangeOfStanding_FiresItsEventAlone_AndOfRoles_RolesChanged()
    {
        var acme = await DirectoryAsync();
        var ada = await PostAsync(acme, Person("ada@acme.test"));
        await FiredAsync(Joined);

        await PatchAsync(acme, ada, "roles", Roles("OrgAdmin"));
        await FiredAsync(RolesChanged);

        await AnswerAsync(acme.PutAsJsonAsync($"{Users}/{ada}", Person("ada@acme.test", active: false, roles: "User")));
        await FiredAsync(Suspended);

        await AnswerAsync(acme.PutAsJsonAsync($"{Users}/{ada}", Person("ada@acme.test", active: true, roles: "OrgAdmin")));
        await FiredAsync(Joined);
    }

    [Fact]
    public async Task ARoleTheirGroupsGiveThemAnyway_ChangesNothingThatCounts()
    {
        var acme = await DirectoryAsync();
        var ada = await PostAsync(acme, Person("ada@acme.test"));
        await GroupAsync(acme, "Admins", ada);
        await FiredAsync(Joined, RolesChanged);

        // Their own role goes from Member to Administrator, which the group gave already: Member is what left.
        await PatchAsync(acme, ada, "roles", Roles("OrgAdmin"));
        await FiredAsync(RolesChanged);
        await PatchAsync(acme, ada, "roles", Roles("OrgAdmin"));
        await FiredAsync();
        // And back: Member returns.
        await PatchAsync(acme, ada, "roles", Roles("User"));
        await FiredAsync(RolesChanged);
    }

    [Fact]
    public async Task SomebodyRemoved_IsRemovedAndNothingElse_WhateverTheirGroupsGave()
    {
        var acme = await DirectoryAsync();
        var ada = await PostAsync(acme, Person("ada@acme.test"));
        await GroupAsync(acme, "Reviewers", ada);
        await FiredAsync(Joined, RolesChanged);

        await AnswerAsync(acme.DeleteAsync($"{Users}/{ada}"), HttpStatusCode.NoContent);
        await FiredAsync(Removed);
    }

    [Fact]
    public async Task ARefusedWrite_FiresNothing()
    {
        var acme = await DirectoryAsync();
        var ada = await PostAsync(acme, Person("ada@acme.test", "ext-ada"));
        var bob = await PostAsync(acme, Person("bob@acme.test", "ext-bob"));
        await FiredAsync(Joined, Joined);

        await AnswerAsync(acme.PostAsJsonAsync(Users, Person("eve@elsewhere.test")), HttpStatusCode.BadRequest);
        await AnswerAsync(acme.PutAsJsonAsync($"{Users}/{bob}", Person("bob@acme.test", "ext-ada", active: false)), HttpStatusCode.Conflict);
        await AnswerAsync(acme.PostAsJsonAsync(Groups, new { displayName = "Reviewers", members = new[] { new { value = ada }, new { value = "nobody" } } }),
            HttpStatusCode.BadRequest);
        await FiredAsync();
    }

    // ----- groups -----

    [Fact]
    public async Task AGroup_FiresForThoseWhoseRolesItChanges()
    {
        var acme = await DirectoryAsync();
        var ada = await PostAsync(acme, Person("ada@acme.test", roles: "OrgAdmin"));
        var bob = await PostAsync(acme, Person("bob@acme.test", active: false));
        await FiredAsync(Joined, Suspended);

        // A role already held, and a group that gives none.
        await GroupAsync(acme, "Admins", ada);
        await GroupAsync(acme, "Lunch club", ada, bob);
        await FiredAsync();

        // A suspended member keeps their place in a group, and what it gives them changes all the same.
        await GroupAsync(acme, "Reviewers", bob);
        await FiredAsync(RolesChanged);
    }
}
