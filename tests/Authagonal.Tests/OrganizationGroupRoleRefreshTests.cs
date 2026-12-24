using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>
/// A membership saved back from an earlier read, while the groups change in between: the member's group roles
/// end as the groups then are, so a role a group took away does not come back and one it gave is not lost.
/// </summary>
public sealed class OrganizationGroupRoleRefreshTests : IAsyncDisposable
{
    private const string Acme = "org_acme";
    private const string Labs = "org_labs";
    private const string Ada = "ada";

    private readonly AuthagonalTestFactory _factory = new();
    private DetachedMembershipStore _members = null!;
    private CountingGroupStore _groups = null!;
    private HttpClient _directory = null!;
    private string _admins = "";
    private string _writers = "";

    public OrganizationGroupRoleRefreshTests()
    {
        _factory.AfterAuthagonalCore = services =>
        {
            services.AddSingleton<IOrganizationMembershipStore>(
                _members = new DetachedMembershipStore(_factory.OrganizationMembershipStore));
            services.AddSingleton<IScimGroupStore>(_groups = new CountingGroupStore(_factory.ScimGroupStore));
        };
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    // ----- the writers -----

    [Fact]
    public async Task AnAdminUpdate_KeepsWhatTheGroupsSaidMeanwhile()
    {
        await ArrangeAsync(MembershipStatus.Active);
        var admin = await AdminAsync();
        _members.BeforeUpsert = MoveToWritersAsync;

        var answer = await OkAsync(admin.PutAsJsonAsync($"/api/v1/organizations/{Acme}/members/{Ada}", new { roles = new[] { "Member" } }));

        Assert.Equal(["Author"], await GivenAsync());
        Assert.Equal(["Author"], answer.GetProperty("groupRoles").EnumerateArray().Select(r => r.GetString()!));
    }

    [Fact]
    public async Task AScimPatch_KeepsWhatTheGroupsSaidMeanwhile()
    {
        await ArrangeAsync(MembershipStatus.Active);
        _members.BeforeUpsert = MoveToWritersAsync;

        await OkAsync(PatchUserAsync("externalId", "two"));

        Assert.Equal(["Author"], await GivenAsync());
    }

    [Fact]
    public async Task APutBack_KeepsWhatTheGroupsSaidMeanwhile()
    {
        await ArrangeAsync(MembershipStatus.Suspended);
        _members.BeforeUpsert = async () =>
        {
            await MoveToWritersAsync();
            throw new IOException("the store is down");
        };

        var answer = await PatchUserAsync("active", true);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
        Assert.Equal(MembershipStatus.Suspended, (await RowAsync()).Status);
        Assert.Equal(["Author"], await GivenAsync());
    }

    [Theory]
    [InlineData("domain")]
    [InlineData("connection")]
    [InlineData("invite")]
    public async Task ASignIn_AcceptingAnInvitation_KeepsWhatTheGroupsSaidMeanwhile(string way)
    {
        await ArrangeAsync(MembershipStatus.Invited);
        _members.BeforeUpsert = MoveToWritersAsync;

        var roles = await SignInAsync(way);

        Assert.Equal(MembershipStatus.Active, (await RowAsync()).Status);
        Assert.Equal(["Author"], await GivenAsync());
        if (roles is not null)
            Assert.Equal(["Author", "Member"], roles.Order());
    }

    [Fact]
    public async Task AnAdminUpdate_DoesNotBringBackARole_WhenTheMappingWasTakenAwayMeanwhile()
    {
        await ArrangeAsync(MembershipStatus.Active);
        var admin = await AdminAsync();
        _members.BeforeUpsert = () => TakeTheMappingAwayAsync(admin);

        var answer = await OkAsync(admin.PutAsJsonAsync($"/api/v1/organizations/{Acme}/members/{Ada}", new { roles = new[] { "Member" } }));

        Assert.Empty(await GivenAsync());
        Assert.True(!answer.TryGetProperty("groupRoles", out var given) || given.ValueKind == JsonValueKind.Null
            || given.GetArrayLength() == 0, answer.ToString());
    }

    [Fact]
    public async Task AScimPatch_DoesNotBringBackARole_WhenTheMappingWasTakenAwayMeanwhile()
    {
        await ArrangeAsync(MembershipStatus.Active);
        var admin = await AdminAsync();
        _members.BeforeUpsert = () => TakeTheMappingAwayAsync(admin);

        await OkAsync(PatchUserAsync("externalId", "two"));

        Assert.Empty(await GivenAsync());
    }

    // ----- when the roles cannot be checked -----

    [Fact]
    public async Task AFailedScimRefresh_Is503_KeepsTheAdmission_AndTheSameRequestAgainReachesIt()
    {
        await ArrangeAsync(MembershipStatus.Suspended);
        _members.BeforeUpsert = async () =>
        {
            await MoveToWritersAsync();
            _groups.FailNextLookup = true;
        };

        var first = await PatchUserAsync("active", true);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(30), first.Headers.RetryAfter?.Delta);
        Assert.Equal([Acme], _factory.Provisioning.AdmittedTo);
        Assert.Equal(MembershipStatus.Active, (await RowAsync()).Status);

        await OkAsync(PatchUserAsync("active", true));

        Assert.Equal(["Author"], await GivenAsync());
        Assert.Equal([Acme], _factory.Provisioning.AdmittedTo);
    }

    [Fact]
    public async Task AFailedRefresh_AfterAPostThatLinked_IsReachedByTheSamePostAgain()
    {
        await ArrangeAsync(MembershipStatus.Active);
        _members.BeforeUpsert = async () =>
        {
            await MoveToWritersAsync();
            _groups.FailNextLookup = true;
        };
        Task<HttpResponseMessage> Post() => _directory.PostAsJsonAsync("/scim/v2/Users", new
        {
            schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:User" },
            userName = "ada@acme.test",
            externalId = "one",
        });

        var first = await Post();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.Equal("one", (await RowAsync()).Scim?.ExternalId);

        Assert.Equal(HttpStatusCode.Conflict, (await Post()).StatusCode);
        Assert.Equal(["Author"], await GivenAsync());
    }

    [Theory]
    [InlineData("domain")]
    [InlineData("connection")]
    [InlineData("invite")]
    public async Task ASignIn_WhoseRolesCannotBeChecked_GoesOnWithoutThem(string way)
    {
        await ArrangeAsync(MembershipStatus.Invited);
        _groups.FailNextLookup = true;

        var roles = await SignInAsync(way);

        Assert.False(_groups.FailNextLookup, "the groups were never looked at");
        Assert.Equal(MembershipStatus.Active, (await RowAsync()).Status);
        if (roles is not null)
            Assert.Equal(["Member"], roles);
        Assert.Contains(_factory.LogSink.Messages, m => m.Contains("group roles", StringComparison.Ordinal));
    }

    // ----- what it costs -----

    [Fact]
    public async Task AnOrganisationThatMapsNoGroup_ListsNoGroupsOnAMemberWrite()
    {
        await ArrangeAsync(MembershipStatus.Active, mapped: false);
        var admin = await AdminAsync();
        _groups.Lookups = 0;

        await OkAsync(admin.PutAsJsonAsync($"/api/v1/organizations/{Acme}/members/{Ada}", new { roles = new[] { "Member" } }));
        await OkAsync(PatchUserAsync("externalId", "two"));

        Assert.Equal(0, _groups.Lookups);
    }

    // ----- helpers -----

    /// <summary>
    /// Ada, a member of Acme and in its Admins group, and of Labs, in a group there that has the same name as the
    /// one Acme gives a role for: it must not count in Acme.
    /// </summary>
    private async Task ArrangeAsync(string status, bool mapped = true)
    {
        await _factory.SeedTestDataAsync();
        foreach (var (id, slug) in new[] { (Acme, "acme"), (Labs, "labs") })
            await _factory.OrganizationStore.UpsertAsync(new Organization
            {
                Id = id,
                Slug = slug,
                DisplayName = slug,
                CreatedAt = DateTimeOffset.UtcNow,
                AllowAutoMembership = id == Acme,
                Domains = id == Acme
                    ? [new OrganizationDomain { Domain = "acme.test", VerificationToken = "t", CreatedAt = DateTimeOffset.UtcNow, VerifiedAt = DateTimeOffset.UtcNow }]
                    : [],
                Scim = mapped ? new() { GroupRoles = new() { ["Admins"] = ["Administrator"], ["Writers"] = ["Author"] } } : null,
            });
        await _factory.UserStore.CreateAsync(new AuthUser
        {
            Id = Ada,
            Email = "ada@acme.test",
            NormalizedEmail = "ADA@ACME.TEST",
            EmailConfirmed = true,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        _factory.OrganizationMembershipStore.With(Acme, Ada, status, "Member");
        _factory.OrganizationMembershipStore.With(Labs, Ada, MembershipStatus.Active);

        _directory = await DirectoryAsync(Acme);
        _admins = await MakeGroupAsync(_directory, "Admins", Ada);
        _writers = await MakeGroupAsync(_directory, "Writers");
        await MakeGroupAsync(await DirectoryAsync(Labs), "Admins", Ada);
        Assert.Equal(mapped ? ["Administrator"] : [], await GivenAsync());
    }

    private async Task<HttpClient> DirectoryAsync(string organizationId)
    {
        var (_, token) = await _factory.SeedScimClientAsync($"client-{organizationId}", organizationId, organizationScoped: true);
        return Bearer(token);
    }

    private async Task<HttpClient> AdminAsync() => Bearer(await _factory.GetAdminTokenAsync(_factory.CreateClient()));

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> OkAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static async Task<string> MakeGroupAsync(HttpClient directory, string name, params string[] members) =>
        (await OkAsync(directory.PostAsJsonAsync("/scim/v2/Groups",
            new { displayName = name, members = members.Select(id => new { value = id }) }))).GetProperty("id").GetString()!;

    private async Task MoveToWritersAsync()
    {
        await OkAsync(_directory.PatchAsJsonAsync($"/scim/v2/Groups/{_admins}",
            new { Operations = new[] { new { op = "Remove", path = "members", value = new[] { new { value = Ada } } } } }));
        await OkAsync(_directory.PatchAsJsonAsync($"/scim/v2/Groups/{_writers}",
            new { Operations = new[] { new { op = "Add", path = "members", value = new[] { new { value = Ada } } } } }));
    }

    /// <summary>Saves settings that map no group, which takes back what the groups gave.</summary>
    private async Task TakeTheMappingAwayAsync(HttpClient admin)
    {
        await OkAsync(admin.PutAsJsonAsync($"/api/v1/organizations/{Acme}/scim", new { }));
        Assert.Empty(await GivenAsync());
    }

    private Task<HttpResponseMessage> PatchUserAsync(string path, object value) =>
        _directory.PatchAsJsonAsync($"/scim/v2/Users/{Ada}", new { Operations = new[] { new { op = "Replace", path, value } } });

    /// <summary>One sign-in that accepts the invitation; the roles it returns, where that way returns any.</summary>
    private async Task<IReadOnlyList<string>?> SignInAsync(string way)
    {
        using var scope = _factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        switch (way)
        {
            case "domain":
                var selection = await services.GetRequiredService<OrganizationSelector>().SelectAsync(
                    (await _factory.UserStore.GetAsync(Ada))!, new OAuthClient { ClientId = "c", ClientName = "c" }, "acme");
                return selection.MembershipRoles ?? [];
            case "connection":
                await FederatedOrganizationBinding.BindAsync(
                    services.GetRequiredService<IOrganizationMembershipStore>(), Acme, Ada, "connection",
                    services.GetRequiredService<ILoggerFactory>().CreateLogger("sign-in"),
                    services.GetRequiredService<OrganizationGroupRoles>());
                return null;
            default:
                await _factory.Services.GetServices<IAuthHook>().OfType<OrganizationInviteActivationHook>().Single()
                    .OnEmailConfirmedAsync(Ada, "ada@acme.test");
                return null;
        }
    }

    private async Task<OrganizationMembership> RowAsync() => (await _members.GetAsync(Acme, Ada))!;

    private async Task<string[]> GivenAsync() => [.. (await RowAsync()).GroupRoles];

    /// <summary>
    /// Hands out and keeps copies, as a real store does: the factory's own shares the instance, which a later
    /// write would then change under the writer that read it. A test can act before the next write.
    /// </summary>
    private sealed class DetachedMembershipStore(IOrganizationMembershipStore inner) : IOrganizationMembershipStore
    {
        public Func<Task>? BeforeUpsert { get; set; }

        private static OrganizationMembership? Copy(OrganizationMembership? row) =>
            row is null ? null : JsonSerializer.Deserialize<OrganizationMembership>(JsonSerializer.Serialize(row));

        public async Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default) =>
            Copy(await inner.GetAsync(organizationId, userId, ct));

        public async Task<IReadOnlyList<OrganizationMembership>> ListByUserAsync(string userId, CancellationToken ct = default) =>
            [.. (await inner.ListByUserAsync(userId, ct)).Select(row => Copy(row)!)];

        public async Task<IReadOnlyList<OrganizationMembership>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default) =>
            [.. (await inner.ListByOrganizationAsync(organizationId, ct)).Select(row => Copy(row)!)];

        public async Task UpsertAsync(OrganizationMembership membership, CancellationToken ct = default)
        {
            var written = Copy(membership)!;
            var hook = BeforeUpsert;
            BeforeUpsert = null;
            if (hook is not null)
                await hook();
            await inner.UpsertAsync(written, ct);
        }

        // Narrow, as the providers' own is, and not an upsert a test is waiting for.
        public Task<bool> SetGroupRolesAsync(
            string organizationId, string userId, IReadOnlyList<string> groupRoles, DateTimeOffset updatedAt,
            CancellationToken ct = default) => inner.SetGroupRolesAsync(organizationId, userId, groupRoles, updatedAt, ct);

        public Task DeleteAsync(string organizationId, string userId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, userId, ct);
    }

    /// <summary>The factory's group store, counting the reads that find groups and able to fail one member's.</summary>
    private sealed class CountingGroupStore(IScimGroupStore inner) : IScimGroupStore
    {
        public int Lookups { get; set; }

        public bool FailNextLookup { get; set; }

        public Task<IReadOnlyList<ScimGroup>> GetGroupsByUserIdAsync(string userId, CancellationToken ct = default)
        {
            Lookups++;
            if (!FailNextLookup)
                return inner.GetGroupsByUserIdAsync(userId, ct);
            FailNextLookup = false;
            throw new IOException("the store is down");
        }

        public Task<(IReadOnlyList<ScimGroup> Groups, int TotalCount)> ListAsync(
            string? organizationId, int startIndex, int count, CancellationToken ct = default)
        {
            Lookups++;
            return inner.ListAsync(organizationId, startIndex, count, ct);
        }

        public Task<ScimGroup?> GetAsync(string groupId, CancellationToken ct = default) => inner.GetAsync(groupId, ct);
        public Task<ScimGroup?> FindByExternalIdAsync(string organizationId, string externalId, CancellationToken ct = default) =>
            inner.FindByExternalIdAsync(organizationId, externalId, ct);
        public Task CreateAsync(ScimGroup group, CancellationToken ct = default) => inner.CreateAsync(group, ct);
        public Task UpdateAsync(ScimGroup group, CancellationToken ct = default) => inner.UpdateAsync(group, ct);
        public Task<bool> TryUpdateAsync(ScimGroup group, CancellationToken ct = default) => inner.TryUpdateAsync(group, ct);
        public Task DeleteAsync(string groupId, CancellationToken ct = default) => inner.DeleteAsync(groupId, ct);
    }
}
