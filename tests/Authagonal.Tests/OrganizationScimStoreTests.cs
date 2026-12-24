using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Entities;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// An organisation's SCIM settings, the one-organisation-per-tenant rule and the organisation-scoped token
/// flag, the membership's SCIM link and group roles, a group's conditional write and an app's ReceiveGroups on
/// the stores: the same scenarios on Azure Table Storage (Azurite), SQL (SQLite and PostgreSQL) and DynamoDB
/// (DynamoDB Local).
/// </summary>
internal static class ScimStoreScenarios
{
    public static Organization Org(string id, params (string Issuer, string TenantId)[] tenants) => new()
    {
        Id = id,
        Slug = id,
        DisplayName = id,
        CreatedAt = DateTimeOffset.UtcNow,
        Scim = tenants.Length == 0 ? null : new() { ExternalTenants = Tenants(tenants) },
    };

    private static List<ScimExternalTenant> Tenants(params (string Issuer, string TenantId)[] tenants) =>
        [.. tenants.Select(t => new ScimExternalTenant { Issuer = t.Issuer, TenantId = t.TenantId })];

    private static async Task<string?> HolderAsync(IOrganizationStore store, string tenantId, string issuer = "entra") =>
        (await store.FindByScimTenantAsync(issuer, tenantId))?.Id;

    public static async Task SettingsAndTenants(IOrganizationStore store)
    {
        var a = Org("a", ("entra", "Tenant-1"));
        a.Scim!.RoleMap = new() { ["App.Admin"] = ["Admin", "Editor"] };
        a.Scim.DefaultRole = "Viewer";
        a.Scim.GroupRoles = new() { ["Leads"] = ["Lead"] };
        await store.UpsertAsync(a);

        foreach (var read in new[]
                 {
                     (await store.GetAsync("a"))!,
                     (await store.GetBySlugAsync("a"))!,
                     (await store.ListAsync()).Single(o => o.Id == "a"),
                 })
        {
            Assert.Equal("Tenant-1", Assert.Single(read.Scim!.ExternalTenants!).TenantId);
            Assert.Equal(["Admin", "Editor"], read.Scim.RoleMap!["App.Admin"]);
            Assert.Equal("Viewer", read.Scim.DefaultRole);
            Assert.Equal(["Lead"], read.Scim.GroupRoles!["Leads"]);
        }

        Assert.Equal("a", await HolderAsync(store, "TENANT-1", "ENTRA"));
        Assert.Null(await HolderAsync(store, "Tenant-1", "other"));
        Assert.Null(await HolderAsync(store, "Tenant-2"));

        // A second organisation asking for the same tenant in another case writes nothing at all.
        await Assert.ThrowsAsync<ScimTenantTakenException>(() => store.UpsertAsync(Org("b", ("entra", "tenant-1"))));
        Assert.Null(await store.GetAsync("b"));
        Assert.Null(await store.GetBySlugAsync("b"));

        // An unrelated change to the holder is not refused.
        a = (await store.GetAsync("a"))!;
        a.DisplayName = "Renamed";
        await store.UpsertAsync(a);
        Assert.Equal("a", await HolderAsync(store, "Tenant-1"));

        // Moving a tenant frees the old one for another organisation.
        a.Scim!.ExternalTenants = Tenants(("entra", "Tenant-2"));
        await store.UpsertAsync(a);
        Assert.Null(await HolderAsync(store, "Tenant-1"));
        Assert.Equal("a", await HolderAsync(store, "Tenant-2"));
        await store.UpsertAsync(Org("b", ("entra", "Tenant-1")));
        Assert.Equal("b", await HolderAsync(store, "Tenant-1"));

        // Deletion frees.
        await store.DeleteAsync("b");
        Assert.Null(await HolderAsync(store, "Tenant-1"));
        await store.UpsertAsync(Org("c", ("entra", "Tenant-1")));
        Assert.Equal("c", await HolderAsync(store, "Tenant-1"));

        // So does clearing the settings.
        a.Scim = null;
        await store.UpsertAsync(a);
        Assert.Null((await store.GetAsync("a"))!.Scim);
        Assert.Null(await HolderAsync(store, "Tenant-2"));
        await store.UpsertAsync(Org("d", ("entra", "Tenant-2")));
        Assert.Equal("d", await HolderAsync(store, "Tenant-2"));
    }

    /// <summary>
    /// A deletion that fails while the tenants are released cannot be sent again, the organisation being gone, so
    /// its slug has to be free by then.
    /// </summary>
    public static async Task ASlugOutlivesNoFailedRelease(IOrganizationStore store, Func<Task> failRelease)
    {
        await store.UpsertAsync(Org("a", ("entra", "Tenant-1")));
        await failRelease();

        await Assert.ThrowsAnyAsync<Exception>(() => store.DeleteAsync("a"));
        Assert.Null(await store.GetAsync("a"));

        var next = Org("b", ("entra", "Tenant-1"));
        next.Slug = "a";
        await store.UpsertAsync(next);
        Assert.Equal("b", (await store.GetBySlugAsync("a"))!.Id);
        Assert.Equal("b", await HolderAsync(store, "Tenant-1"));
    }

    /// <summary>A tenant id is the identity provider's text, so any of it has to make a usable row key.</summary>
    public static async Task AnyTextIsATenantId(IOrganizationStore store)
    {
        var tenantId = "a/b\\c#d?e%f|g h\nå" + new string('x', 2000);
        await store.UpsertAsync(Org("a", ("entra", tenantId)));
        Assert.Equal("a", await HolderAsync(store, tenantId));
    }

    public static async Task RacingForOneTenantLeavesOneWinner(IOrganizationStore store)
    {
        for (var round = 0; round < 5; round++)
        {
            var tenantId = $"race-{round}";
            var outcomes = await Task.WhenAll(new[] { "left", "right" }.Select(side => Task.Run(async () =>
            {
                var id = $"{side}-{round}";
                try
                {
                    await store.UpsertAsync(Org(id, ("entra", tenantId)));
                    return id;
                }
                catch (ScimTenantTakenException)
                {
                    return null;
                }
            })));

            var winner = Assert.Single(outcomes, id => id is not null);
            Assert.Equal(winner, await HolderAsync(store, tenantId));
        }
    }

    public static OrganizationMembership Membership(string userId) => new()
    {
        OrganizationId = "o1",
        UserId = userId,
        Roles = ["Member"],
        CreatedAt = DateTimeOffset.UtcNow,
    };

    public static async Task MembershipLinkAndGroupRoles(IOrganizationMembershipStore store)
    {
        var member = Membership("u1");
        member.Scim = new() { UserName = "Ada@acme.example", ExternalId = "ext-1", CreatedAccount = true };
        member.GroupRoles = ["Reviewer"];
        await store.UpsertAsync(member);
        await store.UpsertAsync(Membership("u2"));

        foreach (var read in new[]
                 {
                     (await store.GetAsync("o1", "u1"))!,
                     (await store.ListByOrganizationAsync("o1")).Single(m => m.UserId == "u1"),
                     (await store.ListByOrganizationPageAsync("o1", cursor: null, limit: 10)).Items.Single(m => m.UserId == "u1"),
                     (await store.ListByUserAsync("u1")).Single(),
                 })
        {
            Assert.Equal("Ada@acme.example", read.Scim!.UserName);
            Assert.Equal("ext-1", read.Scim.ExternalId);
            Assert.True(read.Scim.CreatedAccount);
            Assert.Equal(["Reviewer"], read.GroupRoles);
            Assert.Equal(["Member"], read.Roles);
        }

        var untouched = (await store.GetAsync("o1", "u2"))!;
        Assert.Null(untouched.Scim);
        Assert.Empty(untouched.GroupRoles);

        // Unsetting reaches both copies of the row.
        member.Scim = null;
        member.GroupRoles = [];
        await store.UpsertAsync(member);
        foreach (var read in new[] { (await store.GetAsync("o1", "u1"))!, (await store.ListByUserAsync("u1")).Single() })
        {
            Assert.Null(read.Scim);
            Assert.Empty(read.GroupRoles);
        }
    }

    /// <summary>A write made from an earlier read lands only while the row is still the one read.</summary>
    public static async Task ReplacedOnlyWhileUnchanged(IOrganizationMembershipStore store)
    {
        Assert.True(await store.ReplaceIfUnchangedAsync(null, Membership("u1")));
        Assert.False(await store.ReplaceIfUnchangedAsync(null, Membership("u1")));

        var read = (await store.GetAsync("o1", "u1"))!;
        var suspended = (await store.GetAsync("o1", "u1"))!;
        suspended.Status = MembershipStatus.Suspended;
        Assert.True(await store.ReplaceIfUnchangedAsync(read, suspended));

        var renamed = (await store.GetAsync("o1", "u1"))!;
        renamed.Status = MembershipStatus.Active;
        renamed.Scim = new() { ExternalId = "ext-2" };
        Assert.False(await store.ReplaceIfUnchangedAsync(read, renamed));
        foreach (var held in new[] { (await store.GetAsync("o1", "u1"))!, (await store.ListByUserAsync("u1")).Single() })
        {
            Assert.Equal(MembershipStatus.Suspended, held.Status);
            Assert.Null(held.Scim);
        }

        await store.DeleteAsync("o1", "u1");
        Assert.False(await store.ReplaceIfUnchangedAsync(suspended, renamed));
        Assert.Null(await store.GetAsync("o1", "u1"));
        Assert.Empty(await store.ListByUserAsync("u1"));
    }

    /// <summary>A write the store made and was told it had not is its own, and both rows follow.</summary>
    public static async Task AMembershipWriteWhoseAnswerWasLostIsOurs(IOrganizationMembershipStore store, Action loseNextAnswer)
    {
        loseNextAnswer();
        Assert.True(await store.ReplaceIfUnchangedAsync(null, Membership("u1")));
        Assert.Single(await store.ListByUserAsync("u1"));

        var read = (await store.GetAsync("o1", "u1"))!;
        var suspended = (await store.GetAsync("o1", "u1"))!;
        suspended.Status = MembershipStatus.Suspended;
        loseNextAnswer();
        Assert.True(await store.ReplaceIfUnchangedAsync(read, suspended));
        Assert.Equal(MembershipStatus.Suspended, (await store.ListByUserAsync("u1")).Single().Status);
    }

    /// <summary>Writing the roles somebody's groups give them touches nothing else of the membership.</summary>
    public static async Task GroupRolesAlone(IOrganizationMembershipStore store)
    {
        var member = Membership("u1");
        member.Status = MembershipStatus.Suspended;
        member.Scim = new() { ExternalId = "ext-1" };
        await store.UpsertAsync(member);
        var at = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);

        foreach (var roles in new string[][] { ["Lead", "Reviewer"], [] })
        {
            Assert.True(await store.SetGroupRolesAsync("o1", "u1", roles, at));
            foreach (var read in new[] { (await store.GetAsync("o1", "u1"))!, (await store.ListByUserAsync("u1")).Single() })
            {
                Assert.Equal(roles, read.GroupRoles);
                Assert.Equal(at, read.UpdatedAt);
                Assert.Equal(["Member"], read.Roles);
                Assert.Equal(MembershipStatus.Suspended, read.Status);
                Assert.Equal("ext-1", read.Scim!.ExternalId);
            }
        }

        // Somebody who has left is not brought back by it.
        await store.DeleteAsync("o1", "u1");
        Assert.False(await store.SetGroupRolesAsync("o1", "u1", ["Reviewer"], at));
        Assert.Null(await store.GetAsync("o1", "u1"));
        Assert.Empty(await store.ListByUserAsync("u1"));
    }

    /// <summary>
    /// The two copies are two writes. A refresh sent again compares the row <c>GetAsync</c> reads and skips the
    /// member it finds right, so that row has to change last.
    /// </summary>
    /// <param name="store">The store.</param>
    /// <param name="failSecondWrite">Makes the second write of roles from now fail, and only that one.</param>
    public static async Task GroupRolesRetried(IOrganizationMembershipStore store, Func<Task> failSecondWrite)
    {
        var member = Membership("u1");
        member.GroupRoles = ["Administrator"];
        await store.UpsertAsync(member);
        await failSecondWrite();

        await Assert.ThrowsAnyAsync<Exception>(() => store.SetGroupRolesAsync("o1", "u1", [], DateTimeOffset.UtcNow));
        Assert.Equal(["Administrator"], (await store.GetAsync("o1", "u1"))!.GroupRoles);

        Assert.True(await store.SetGroupRolesAsync("o1", "u1", [], DateTimeOffset.UtcNow));
        Assert.Empty((await store.GetAsync("o1", "u1"))!.GroupRoles);
        Assert.Empty((await store.ListByUserAsync("u1")).Single().GroupRoles);
    }

    /// <summary>Neither writer reads what the other then loses.</summary>
    public static async Task GroupRolesBesideAnotherWriter(IOrganizationMembershipStore store)
    {
        for (var round = 0; round < 5; round++)
        {
            var id = $"race-{round}";
            await store.UpsertAsync(Membership(id));
            var suspended = Membership(id);
            suspended.Status = MembershipStatus.Suspended;

            await Task.WhenAll(
                Task.Run(() => store.UpsertAsync(suspended)),
                Task.Run(() => store.SetGroupRolesAsync("o1", id, ["Reviewer"], DateTimeOffset.UtcNow)));

            Assert.Equal(MembershipStatus.Suspended, (await store.GetAsync("o1", id))!.Status);
        }
    }

    private static ScimGroup Group(string id, string? externalId, params string[] members) => new()
    {
        Id = id,
        DisplayName = "Reviewers",
        ExternalId = externalId,
        OrganizationId = "organization:o1",
        MemberUserIds = [.. members],
        CreatedAt = DateTimeOffset.UtcNow,
    };

    public static async Task GroupConditionalWrite(IScimGroupStore store)
    {
        await store.CreateAsync(Group("g1", "ext-1", "u1"));
        var first = (await store.GetAsync("g1"))!;
        var second = (await store.GetAsync("g1"))!;
        // A page of a list is read to be written too.
        var listed = (await store.ListAsync("organization:o1", 1, 10)).Groups.Single();
        var found = (await store.FindByExternalIdAsync("organization:o1", "ext-1"))!;
        var held = (await store.GetGroupsByUserIdAsync("u1")).Single();

        first.MemberUserIds.Add("u2");
        first.ExternalId = "ext-2";
        Assert.True(await store.TryUpdateAsync(first));
        Assert.Null(await store.FindByExternalIdAsync("organization:o1", "ext-1"));
        Assert.Equal(["u1", "u2"], (await store.FindByExternalIdAsync("organization:o1", "ext-2"))!.MemberUserIds);

        // Whoever read before that writes nothing.
        foreach (var stale in new[] { second, listed, found, held })
        {
            stale.DisplayName = "Stale";
            Assert.False(await store.TryUpdateAsync(stale));
        }
        Assert.Equal("Reviewers", (await store.GetAsync("g1"))!.DisplayName);
        Assert.Null(await store.FindByExternalIdAsync("organization:o1", "ext-1"));

        // Whoever wrote may write again.
        first.MemberUserIds.Remove("u1");
        Assert.True(await store.TryUpdateAsync(first));
        Assert.Equal(["u2"], (await store.GetAsync("g1"))!.MemberUserIds);

        // The write that asks nothing still outdates an earlier read.
        var before = (await store.GetAsync("g1"))!;
        await store.UpdateAsync(Group("g1", "ext-2", "u3"));
        Assert.False(await store.TryUpdateAsync(before));
        Assert.Equal(["u3"], (await store.GetAsync("g1"))!.MemberUserIds);

        // A deleted group is not brought back.
        var last = (await store.GetAsync("g1"))!;
        await store.DeleteAsync("g1");
        Assert.False(await store.TryUpdateAsync(last));
        Assert.Null(await store.GetAsync("g1"));
        Assert.Null(await store.FindByExternalIdAsync("organization:o1", "ext-2"));
    }

    /// <summary>What was written and not yet confirmed with the apps outlasts the request, ids by the thousand too.</summary>
    private static ScimGroupUnconfirmed Mark(List<string>? added = null, List<string>? removed = null, bool renamed = false) => new()
    {
        Changes = [new() { AddedUserIds = added ?? [], RemovedUserIds = removed ?? [], Renamed = renamed }],
    };

    public static async Task AGroupsUnconfirmedChange_IsKept(IScimGroupStore store)
    {
        await store.CreateAsync(Group("marked", null, "u1"));
        Assert.Null((await store.GetAsync("marked"))!.Unconfirmed);

        var ids = Enumerable.Range(0, 2000).Select(_ => Guid.NewGuid().ToString("N")).ToList();
        var read = (await store.GetAsync("marked"))!;
        read.Unconfirmed = Mark(added: [.. ids], removed: ["u2"], renamed: true);
        Assert.True(await store.TryUpdateAsync(read));
        var kept = (await store.GetAsync("marked"))!.Unconfirmed!;
        Assert.Equal(ids, kept.AddedUserIds);
        Assert.Equal(["u2"], kept.RemovedUserIds);
        Assert.True(kept.Renamed);

        read = (await store.GetAsync("marked"))!;
        read.Unconfirmed = null;
        Assert.True(await store.TryUpdateAsync(read));
        Assert.Null((await store.GetAsync("marked"))!.Unconfirmed);
    }

    /// <summary>
    /// Two settlements that read one version and differ only in the mark are not one write: the second is told
    /// it was not made (final review B20).
    /// </summary>
    /// <param name="beforeNextWrite">Runs its argument between the next write's read and its put.</param>
    public static async Task AMarkOnlyWriteThatLost_IsNotReportedMade(IScimGroupStore store, Action<Func<Task>> beforeNextWrite)
    {
        await store.CreateAsync(Group("settling", null, "bob", "cyd"));
        var first = (await store.GetAsync("settling"))!;
        var second = (await store.GetAsync("settling"))!;
        first.Unconfirmed = Mark(added: ["cyd"]);
        second.Unconfirmed = Mark(added: ["bob"]);
        first.UpdatedAt = second.UpdatedAt = DateTimeOffset.UtcNow;

        beforeNextWrite(async () => Assert.True(await store.TryUpdateAsync(first)));

        Assert.False(await store.TryUpdateAsync(second));
        Assert.Equal(["cyd"], (await store.GetAsync("settling"))!.Unconfirmed!.AddedUserIds);
    }

    /// <summary>
    /// A change to as many members as a group may have, ids in the group and again in the mark, is kept though
    /// no single row of DynamoDB or Azure Table holds both.
    /// </summary>
    public static async Task AGroupsLargestUnconfirmedChange_IsKept(IScimGroupStore store)
    {
        static List<string> Ids() => Enumerable.Range(0, 10_000).Select(_ => Guid.NewGuid().ToString("N")).ToList();

        var members = Ids();
        var group = Group("largest", "ext-largest", [.. members]);
        group.Unconfirmed = Mark(added: [.. members]);
        await store.CreateAsync(group);
        Assert.Equal(members, (await store.GetAsync("largest"))!.Unconfirmed!.AddedUserIds);

        // All of them swapped for as many others, which the mark names twice over.
        var others = Ids();
        var read = (await store.GetAsync("largest"))!;
        var stale = (await store.GetAsync("largest"))!;
        read.MemberUserIds = [.. others];
        read.Unconfirmed = Mark(added: [.. others], removed: [.. members]);
        Assert.True(await store.TryUpdateAsync(read));
        stale.Unconfirmed = Mark(added: Ids());
        Assert.False(await store.TryUpdateAsync(stale));

        foreach (var kept in new[]
                 {
                     (await store.GetAsync("largest"))!,
                     Assert.Single((await store.ListAsync("organization:o1", 1, 10)).Groups),
                     (await store.FindByExternalIdAsync("organization:o1", "ext-largest"))!,
                 })
        {
            Assert.Equal(others, kept.MemberUserIds);
            Assert.Equal(others, kept.Unconfirmed!.AddedUserIds);
            Assert.Equal(members, kept.Unconfirmed.RemovedUserIds);
        }

        // The write that asks nothing keeps it too.
        var again = (await store.GetAsync("largest"))!;
        await store.UpdateAsync(again);
        Assert.Equal(members, (await store.GetAsync("largest"))!.Unconfirmed!.RemovedUserIds);

        read = (await store.GetAsync("largest"))!;
        read.Unconfirmed = null;
        Assert.True(await store.TryUpdateAsync(read));
        Assert.Null((await store.GetAsync("largest"))!.Unconfirmed);

        read = (await store.GetAsync("largest"))!;
        read.Unconfirmed = Mark(added: [.. others]);
        Assert.True(await store.TryUpdateAsync(read));
        await store.DeleteAsync("largest");
        Assert.Null(await store.GetAsync("largest"));
    }

    /// <summary>
    /// A write can land and its answer be lost, and the SDK's own retry of it is then refused as stale.
    /// </summary>
    public static async Task AWriteWhoseAnswerWasLostIsOurs(IScimGroupStore store, Action loseNextAnswer)
    {
        await store.CreateAsync(Group("lost", "ext-lost-1", "u1"));
        var read = (await store.GetAsync("lost"))!;
        read.MemberUserIds.Add("u2");
        read.ExternalId = "ext-lost-2";
        read.UpdatedAt = DateTimeOffset.UtcNow;
        loseNextAnswer();

        Assert.True(await store.TryUpdateAsync(read));

        Assert.Null(await store.FindByExternalIdAsync("organization:o1", "ext-lost-1"));
        Assert.Equal(["u1", "u2"], (await store.FindByExternalIdAsync("organization:o1", "ext-lost-2"))!.MemberUserIds);
        // The token is the stored row's, so whoever wrote may write again.
        read.UpdatedAt = DateTimeOffset.UtcNow;
        Assert.True(await store.TryUpdateAsync(read));

        // A mark kept outside the group's row stays with a write that landed, stamped or not.
        var members = Enumerable.Range(0, 1000).Select(_ => Guid.NewGuid().ToString("N")).ToList();
        await store.CreateAsync(Group("lost-marked", null, [.. members]));
        read = (await store.GetAsync("lost-marked"))!;
        read.Unconfirmed = Mark(added: [.. members]);
        loseNextAnswer();

        Assert.True(await store.TryUpdateAsync(read));

        Assert.Equal(members, (await store.GetAsync("lost-marked"))!.Unconfirmed!.AddedUserIds);
        Assert.True(await store.TryUpdateAsync(read));
    }

    /// <summary>A directory sends the members of a large group in batches, several at once.</summary>
    public static async Task RacingGroupWritesLoseNobody(IScimGroupStore store)
    {
        await store.CreateAsync(Group("g1", null));
        var ids = Enumerable.Range(0, 8).Select(n => $"u{n}").ToArray();

        await Task.WhenAll(ids.Select(id => Task.Run(async () =>
        {
            ScimGroup group;
            do
            {
                group = (await store.GetAsync("g1"))!;
                group.MemberUserIds.Add(id);
            }
            while (!await store.TryUpdateAsync(group));
        })));

        Assert.Equal(ids, (await store.GetAsync("g1"))!.MemberUserIds.Order(StringComparer.Ordinal));
    }

    public static async Task AppReceiveGroups(IProvisioningAppStore store)
    {
        var app = new ProvisioningAppConfig { AppId = "a1", Name = "Seats", CallbackUrl = "https://seats.test", ReceiveGroups = true };
        await store.UpsertAsync(app);
        await store.UpsertAsync(new ProvisioningAppConfig { AppId = "a2", Name = "Other", CallbackUrl = "https://other.test" });

        Assert.True((await store.GetAsync("a1"))!.ReceiveGroups);
        Assert.False((await store.GetAsync("a2"))!.ReceiveGroups);
        Assert.True((await store.GetAllAsync()).Single(a => a.AppId == "a1").ReceiveGroups);

        app.ReceiveGroups = false;
        await store.UpsertAsync(app);
        Assert.False((await store.GetAsync("a1"))!.ReceiveGroups);
    }

    public static async Task TokenScopeRoundTrips(IScimTokenStore store)
    {
        foreach (var (id, scoped) in new[] { ("scoped", true), ("tagged", false) })
        {
            await store.StoreAsync(new ScimToken
            {
                TokenId = id,
                ClientId = "c",
                TokenHash = $"hash-{id}",
                CreatedAt = DateTimeOffset.UtcNow,
                OrganizationId = "o1",
                OrganizationScoped = scoped,
            });
        }

        Assert.True((await store.FindByHashAsync("hash-scoped"))!.OrganizationScoped);
        Assert.False((await store.FindByHashAsync("hash-tagged"))!.OrganizationScoped);
        var listed = await store.GetByClientAsync("c");
        Assert.True(listed.Single(t => t.TokenId == "scoped").OrganizationScoped);
        Assert.False(listed.Single(t => t.TokenId == "tagged").OrganizationScoped);
    }
}

[Collection("Azurite")]
public sealed class OrganizationScimAzureStoreTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _service = new(azurite.ConnectionString);

    private async Task<TableClient> T(string name)
    {
        var client = _service.GetTableClient(name);
        await client.CreateIfNotExistsAsync();
        return client;
    }

    private static string Prefix() => $"scim{Guid.NewGuid():N}"[..16];

    private async Task<TableOrganizationStore> StoreAsync()
    {
        var p = Prefix();
        return new TableOrganizationStore(await T($"{p}Orgs"), await T($"{p}OrgSlugs"), EnvPartitioner.Live, null);
    }

    [Fact]
    public async Task SettingsAndTenants() => await ScimStoreScenarios.SettingsAndTenants(await StoreAsync());

    [Fact]
    public async Task AnyTextIsATenantId() => await ScimStoreScenarios.AnyTextIsATenantId(await StoreAsync());

    [Fact]
    public async Task RacingForOneTenant() => await ScimStoreScenarios.RacingForOneTenantLeavesOneWinner(await StoreAsync());

    [Fact]
    public async Task TokenScope_RoundTrips() => await ScimStoreScenarios.TokenScopeRoundTrips(
        new TableScimTokenStore(await T($"{Prefix()}Tokens"), EnvPartitioner.Live));

    [Fact]
    public async Task MembershipFields_RoundTrip()
    {
        var p = Prefix();
        await ScimStoreScenarios.MembershipLinkAndGroupRoles(
            new TableOrganizationMembershipStore(await T($"{p}Members"), await T($"{p}UserOrgs"), EnvPartitioner.Live));
    }

    [Fact]
    public async Task GroupRoles_AreWrittenAlone()
    {
        var p = Prefix();
        var store = new TableOrganizationMembershipStore(await T($"{p}Members"), await T($"{p}UserOrgs"), EnvPartitioner.Live);
        await ScimStoreScenarios.GroupRolesAlone(store);
        await ScimStoreScenarios.ReplacedOnlyWhileUnchanged(store);
        await ScimStoreScenarios.GroupRolesBesideAnotherWriter(store);
    }

    [Fact]
    public async Task GroupRoles_SentAgainAfterHalfAWrite_ReachBothCopies()
    {
        var p = Prefix();
        await T($"{p}Members");
        await T($"{p}UserOrgs");
        var writes = new SecondWrite();
        await ScimStoreScenarios.GroupRolesRetried(
            new TableOrganizationMembershipStore(
                new FailingTableClient(azurite.ConnectionString, $"{p}Members", writes),
                new FailingTableClient(azurite.ConnectionString, $"{p}UserOrgs", writes),
                EnvPartitioner.Live),
            writes.Arm);
    }

    private sealed class FailingTableClient(string connectionString, string name, SecondWrite writes)
        : TableClient(connectionString, name)
    {
        public bool LoseNextAnswer { get; set; }
        public Func<Task>? BeforeNextUpdate { get; set; }

        public override async Task<Response> AddEntityAsync<T>(T entity, CancellationToken cancellationToken = default)
        {
            var response = await base.AddEntityAsync(entity, cancellationToken);
            if (!LoseNextAnswer)
                return response;
            LoseNextAnswer = false;
            throw new RequestFailedException(409, "the SDK's retry found the row already there");
        }

        public override async Task<Response> UpdateEntityAsync<T>(
            T entity, ETag ifMatch, TableUpdateMode mode = TableUpdateMode.Merge, CancellationToken cancellationToken = default)
        {
            writes.Count();
            if (BeforeNextUpdate is { } first)
            {
                BeforeNextUpdate = null;
                await first();
            }

            var response = await base.UpdateEntityAsync(entity, ifMatch, mode, cancellationToken);
            if (!LoseNextAnswer)
                return response;
            LoseNextAnswer = false;
            throw new RequestFailedException(412, "the SDK's retry found the row changed");
        }
    }

    [Fact]
    public async Task AMembershipWriteWhoseAnswerWasLost_IsItsOwn()
    {
        var p = Prefix();
        await T($"{p}Members");
        var table = new FailingTableClient(azurite.ConnectionString, $"{p}Members", new SecondWrite());
        await ScimStoreScenarios.AMembershipWriteWhoseAnswerWasLostIsOurs(
            new TableOrganizationMembershipStore(table, await T($"{p}UserOrgs"), EnvPartitioner.Live),
            () => table.LoseNextAnswer = true);
    }

    [Fact]
    public async Task AGroupWriteWhoseAnswerWasLost_IsItsOwn()
    {
        var p = Prefix();
        await T($"{p}Groups");
        var table = new FailingTableClient(azurite.ConnectionString, $"{p}Groups", new SecondWrite());
        await ScimStoreScenarios.AWriteWhoseAnswerWasLostIsOurs(
            new TableScimGroupStore(table, await T($"{p}GroupIds"), EnvPartitioner.Live), () => table.LoseNextAnswer = true);
    }

    [Fact]
    public async Task AGroupMarkWriteThatLost_IsNotReportedMade()
    {
        var p = Prefix();
        await T($"{p}Groups");
        var table = new FailingTableClient(azurite.ConnectionString, $"{p}Groups", new SecondWrite());
        await ScimStoreScenarios.AMarkOnlyWriteThatLost_IsNotReportedMade(
            new TableScimGroupStore(table, await T($"{p}GroupIds"), EnvPartitioner.Live), first => table.BeforeNextUpdate = first);
    }

    [Fact]
    public async Task Groups_AreWrittenOnlyAsTheyWereRead()
    {
        var p = Prefix();
        var store = new TableScimGroupStore(await T($"{p}Groups"), await T($"{p}GroupIds"), EnvPartitioner.Live);
        await ScimStoreScenarios.GroupConditionalWrite(store);
        await ScimStoreScenarios.AGroupsUnconfirmedChange_IsKept(store);
        await ScimStoreScenarios.RacingGroupWritesLoseNobody(store);
    }

    [Fact]
    public async Task AGroupsLargestUnconfirmedChange_IsKept()
    {
        var p = Prefix();
        var groups = await T($"{p}Groups");
        await ScimStoreScenarios.AGroupsLargestUnconfirmedChange_IsKept(
            new TableScimGroupStore(groups, await T($"{p}GroupIds"), EnvPartitioner.Live));
        Assert.Empty(await groups.QueryAsync<TableEntity>().ToListAsync());
    }

    [Fact]
    public async Task AGroupThatHasLostPartOfItsMark_IsReadWithoutIt()
    {
        var p = Prefix();
        var groups = await T($"{p}Groups");
        var store = new TableScimGroupStore(groups, await T($"{p}GroupIds"), EnvPartitioner.Live);
        var members = Enumerable.Range(0, 10_000).Select(_ => Guid.NewGuid().ToString("N")).ToList();
        foreach (var id in new[] { "torn", "other" })
        {
            await store.CreateAsync(new ScimGroup
            {
                Id = id, OrganizationId = "organization:acme", DisplayName = id, ExternalId = $"ext-{id}",
                MemberUserIds = [.. members], CreatedAt = DateTimeOffset.UtcNow,
                Unconfirmed = new() { Changes = [new() { At = DateTimeOffset.UtcNow, AddedUserIds = [.. members] }] },
            });
            var row = (await groups.GetEntityAsync<TableEntity>(id, "group")).Value;
            Assert.True(row.GetInt32("UnconfirmedRowCount") > 1);
            await groups.DeleteEntityAsync(id, ScimGroupEntity.MarkRowKey(row.GetString("UnconfirmedRows"), 1));
        }

        var torn = (await store.GetAsync("torn"))!;
        Assert.Equal(members, torn.MemberUserIds);
        Assert.Null(torn.Unconfirmed);
        var listed = (await store.ListAsync("organization:acme", 1, 10)).Groups;
        Assert.Equal(["other", "torn"], listed.Select(g => g.Id).Order());
        Assert.All(listed, g => Assert.Equal(members, g.MemberUserIds));
        var of = await store.GetGroupsByUserIdAsync(members[0]);
        Assert.Equal(["other", "torn"], of.Select(g => g.Id).Order());
        Assert.All(of, g => Assert.Equal(members, g.MemberUserIds));

        torn.MemberUserIds.Add("one-more");
        Assert.True(await store.TryUpdateAsync(torn));
        Assert.Equal([.. members, "one-more"], (await store.GetAsync("torn"))!.MemberUserIds);

        // One is deleted after that write, the other as it was found.
        await store.DeleteAsync("torn");
        await store.DeleteAsync("other");
        Assert.Null(await store.GetAsync("torn"));
        Assert.Null(await store.GetAsync("other"));
        Assert.Empty(await groups.QueryAsync<TableEntity>().ToListAsync());
    }

    [Fact]
    public async Task AGroupOfSeveralThousandMembers_IsKept()
    {
        var p = Prefix();
        var store = new TableScimGroupStore(await T($"{p}Groups"), await T($"{p}GroupIds"), EnvPartitioner.Live);
        var members = Enumerable.Range(0, 5000).Select(_ => Guid.NewGuid().ToString("N")).ToList();
        var group = new ScimGroup
        {
            Id = "big", OrganizationId = "organization:acme", DisplayName = "Everyone", ExternalId = "ext-big",
            MemberUserIds = [.. members], CreatedAt = DateTimeOffset.UtcNow,
        };

        await store.CreateAsync(group);
        var kept = (await store.GetAsync("big"))!;
        Assert.Equal(members, kept.MemberUserIds);
        Assert.Equal(members, Assert.Single((await store.ListAsync("organization:acme", 1, 10)).Groups).MemberUserIds);
        Assert.Equal("big", Assert.Single(await store.GetGroupsByUserIdAsync(members[^1])).Id);

        kept.MemberUserIds.Add("one-more");
        Assert.True(await store.TryUpdateAsync(kept));
        Assert.Equal([.. members, "one-more"], (await store.FindByExternalIdAsync("organization:acme", "ext-big"))!.MemberUserIds);

        // Fewer again leaves nothing of the longer list behind.
        kept.MemberUserIds = ["ada"];
        await store.UpdateAsync(kept);
        Assert.Equal(["ada"], (await store.GetAsync("big"))!.MemberUserIds);
    }

    [Fact]
    public async Task AGroupTooLargeForOneProperty_ReadsShortOnAServerThatKnowsNoParts()
    {
        var p = Prefix();
        var groups = await T($"{p}Groups");
        var store = new TableScimGroupStore(groups, await T($"{p}GroupIds"), EnvPartitioner.Live);
        var members = Enumerable.Range(0, 2000).Select(_ => Guid.NewGuid().ToString("N")).ToList();
        await store.CreateAsync(new ScimGroup
        {
            Id = "big", OrganizationId = "organization:acme", DisplayName = "Everyone",
            MemberUserIds = [.. members], CreatedAt = DateTimeOffset.UtcNow,
        });
        Assert.Equal(members, (await store.GetAsync("big"))!.MemberUserIds);

        // v0.32.0 reads MemberUserIdsJson alone, and every property is a whole array of its own share of the ids.
        var row = (await groups.GetEntityAsync<TableEntity>("big", "group")).Value;
        var first = System.Text.Json.JsonSerializer.Deserialize<List<string>>(row.GetString("MemberUserIdsJson"))!;
        Assert.InRange(first.Count, 1, members.Count - 1);
        Assert.Equal(members.Take(first.Count), first);
        var shares = Enumerable.Range(0, row.GetInt32("MemberUserIdsJsonParts")!.Value)
            .SelectMany(i => System.Text.Json.JsonSerializer.Deserialize<List<string>>(
                row.GetString(i == 0 ? "MemberUserIdsJson" : $"MemberUserIdsJson{i}"))!);
        Assert.Equal(members, shares);

        // What v0.32.0 writes back, a replace of the row with the one property, reads as it wrote it.
        await groups.UpsertEntityAsync(new TableEntity("big", "group")
        {
            ["DisplayName"] = "Everyone",
            ["OrganizationId"] = "organization:acme",
            ["MemberUserIdsJson"] = System.Text.Json.JsonSerializer.Serialize(first.Append("one-more").ToList()),
            ["CreatedAt"] = DateTimeOffset.UtcNow,
        }, TableUpdateMode.Replace);
        Assert.Equal([.. first, "one-more"], (await store.GetAsync("big"))!.MemberUserIds);
    }

    [Fact]
    public async Task AGroupWrittenWithItsMembersInOneProperty_IsStillRead()
    {
        var p = Prefix();
        var groups = await T($"{p}Groups");
        await groups.AddEntityAsync(new TableEntity("old", "group")
        {
            ["DisplayName"] = "Reviewers",
            ["OrganizationId"] = "organization:acme",
            ["MemberUserIdsJson"] = """["ada","bob"]""",
            ["CreatedAt"] = DateTimeOffset.UtcNow,
        });
        var store = new TableScimGroupStore(groups, await T($"{p}GroupIds"), EnvPartitioner.Live);

        var group = (await store.GetAsync("old"))!;
        Assert.Equal(["ada", "bob"], group.MemberUserIds);
        Assert.Null(group.UpdatedAt);
        group.MemberUserIds.Add("cyd");
        Assert.True(await store.TryUpdateAsync(group));
        Assert.Equal(["ada", "bob", "cyd"], (await store.GetAsync("old"))!.MemberUserIds);
    }

    [Fact]
    public async Task ReceiveGroups_RoundTrips() => await ScimStoreScenarios.AppReceiveGroups(
        new TableProvisioningAppStore(await T($"{Prefix()}Apps"), EnvPartitioner.Live));
}

public abstract class OrganizationScimSqlStoreTestsBase
{
    protected abstract SqlDataSource CreateSource();

    private static async Task<SqlTable> T(SqlDataSource source, string name)
    {
        await source.EnsureTableAsync(name);
        return new SqlTable(source, name);
    }

    protected static Task<SqlOrganizationStore> StoreOfAsync(SqlDataSource s) => StoreAsync(s);

    private static async Task<SqlOrganizationStore> StoreAsync(SqlDataSource s) =>
        new(await T(s, "Organizations"), await T(s, "OrganizationSlugs"), EnvPartitioner.Live, null);

    [Fact]
    public async Task SettingsAndTenants()
    {
        await using var s = CreateSource();
        await ScimStoreScenarios.SettingsAndTenants(await StoreAsync(s));
    }

    [Fact]
    public async Task AnyTextIsATenantId()
    {
        await using var s = CreateSource();
        await ScimStoreScenarios.AnyTextIsATenantId(await StoreAsync(s));
    }

    [Fact]
    public async Task RacingForOneTenant()
    {
        await using var s = CreateSource();
        await ScimStoreScenarios.RacingForOneTenantLeavesOneWinner(await StoreAsync(s));
    }

    [Fact]
    public async Task TokenScope_RoundTrips()
    {
        await using var s = CreateSource();
        await ScimStoreScenarios.TokenScopeRoundTrips(
            new SqlScimTokenStore(await T(s, "ScimTokens"), EnvPartitioner.Live));
    }

    [Fact]
    public async Task MembershipFields_RoundTrip()
    {
        await using var s = CreateSource();
        await ScimStoreScenarios.MembershipLinkAndGroupRoles(new SqlOrganizationMembershipStore(
            await T(s, "OrganizationMembers"), await T(s, "UserMemberships"), EnvPartitioner.Live));
    }

    [Fact]
    public async Task GroupRoles_AreWrittenAlone()
    {
        await using var s = CreateSource();
        var store = new SqlOrganizationMembershipStore(
            await T(s, "OrganizationMembers"), await T(s, "UserMemberships"), EnvPartitioner.Live);
        await ScimStoreScenarios.GroupRolesAlone(store);
        await ScimStoreScenarios.ReplacedOnlyWhileUnchanged(store);
        await ScimStoreScenarios.GroupRolesBesideAnotherWriter(store);
    }

    [Fact]
    public async Task Groups_AreWrittenOnlyAsTheyWereRead()
    {
        await using var s = CreateSource();
        var store = new SqlScimGroupStore(await T(s, "ScimGroups"), await T(s, "ScimGroupExternalIds"), EnvPartitioner.Live);
        await ScimStoreScenarios.GroupConditionalWrite(store);
        await ScimStoreScenarios.AGroupsUnconfirmedChange_IsKept(store);
        await ScimStoreScenarios.RacingGroupWritesLoseNobody(store);
    }

    [Fact]
    public async Task ReceiveGroups_RoundTrips()
    {
        await using var s = CreateSource();
        await ScimStoreScenarios.AppReceiveGroups(
            new SqlProvisioningAppStore(await T(s, "ProvisioningApps"), EnvPartitioner.Live));
    }
}

[Collection("Postgres")]
public sealed class OrganizationScimPostgresStoreTests(PostgresFixture postgres) : OrganizationScimSqlStoreTestsBase
{
    protected override SqlDataSource CreateSource() => SqlTestSource.Postgres(postgres.ConnectionString);
}

public sealed class OrganizationScimSqlStoreTests : OrganizationScimSqlStoreTestsBase
{
    protected override SqlDataSource CreateSource() => SqlTestSource.Sqlite();

    [Fact]
    public async Task GroupRoles_SentAgainAfterHalfAWrite_ReachBothCopies()
    {
        await using var s = CreateSource();
        await s.EnsureTableAsync("OrganizationMembers");
        await s.EnsureTableAsync("UserMemberships");
        var store = new SqlOrganizationMembershipStore(
            new SqlTable(s, "OrganizationMembers"), new SqlTable(s, "UserMemberships"), EnvPartitioner.Live);

        await ScimStoreScenarios.GroupRolesRetried(store, async () =>
        {
            await using var connection = await s.OpenAsync(CancellationToken.None);
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE writes (n INTEGER); INSERT INTO writes VALUES (0);";
            // FAIL keeps what the trigger had counted, so only the second write is refused.
            foreach (var table in new[] { "OrganizationMembers", "UserMemberships" })
                command.CommandText +=
                    $"CREATE TRIGGER fail_{table} BEFORE UPDATE ON {s.Dialect.TableRef(table)} BEGIN " +
                    "UPDATE writes SET n = n + 1; SELECT RAISE(FAIL, 'the store is down') WHERE (SELECT n FROM writes) = 2; END;";
            await command.ExecuteNonQueryAsync();
        });
    }

    [Fact]
    public async Task ADeletionThatFailsReleasingTenants_LeavesTheSlugFree()
    {
        await using var s = CreateSource();
        var store = await StoreOfAsync(s);
        await ScimStoreScenarios.ASlugOutlivesNoFailedRelease(store, async () =>
        {
            await using var connection = await s.OpenAsync(CancellationToken.None);
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"CREATE TRIGGER fail_release BEFORE DELETE ON {s.Dialect.TableRef("OrganizationSlugs")} " +
                "WHEN OLD.pk LIKE '%orgscim' BEGIN SELECT RAISE(ABORT, 'the store is down'); END;";
            await command.ExecuteNonQueryAsync();
        });
    }

    [Fact]
    public void ADocumentFromBeforeTheFields_ReadsAsUnsetAndUnscoped()
    {
        var org = JsonSerializer.Deserialize(
            """{"id":"o1","slug":"acme","displayName":"Acme","createdAt":"2026-01-01T00:00:00+00:00"}""",
            SqlJsonContext.Default.Organization);
        Assert.Null(org!.Scim);

        var token = JsonSerializer.Deserialize(
            """{"tokenId":"t","clientId":"c","tokenHash":"h","createdAt":"2026-01-01T00:00:00+00:00","organizationId":"o1"}""",
            SqlJsonContext.Default.ScimToken);
        Assert.False(token!.OrganizationScoped);
    }
}

[Collection("Dynamo")]
public sealed class OrganizationScimDynamoStoreTests(DynamoFixture dynamo)
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();

    private async Task<DynamoTable> T(string name)
    {
        await DynamoTableProvisioner.EnsureTableAsync(_db, name);
        return new DynamoTable(_db, name);
    }

    private static string Prefix() => $"scim{Guid.NewGuid():N}"[..16];

    private async Task<DynamoOrganizationStore> StoreAsync()
    {
        var p = Prefix();
        return new DynamoOrganizationStore(await T($"{p}Orgs"), await T($"{p}OrgSlugs"), EnvPartitioner.Live, null);
    }

    [Fact]
    public async Task SettingsAndTenants() => await ScimStoreScenarios.SettingsAndTenants(await StoreAsync());

    [Fact]
    public async Task AnyTextIsATenantId() => await ScimStoreScenarios.AnyTextIsATenantId(await StoreAsync());

    [Fact]
    public async Task RacingForOneTenant() => await ScimStoreScenarios.RacingForOneTenantLeavesOneWinner(await StoreAsync());

    [Fact]
    public async Task TokenScope_RoundTrips() => await ScimStoreScenarios.TokenScopeRoundTrips(
        new DynamoScimTokenStore(await T($"{Prefix()}Tokens"), EnvPartitioner.Live));

    [Fact]
    public async Task MembershipFields_RoundTrip()
    {
        var p = Prefix();
        await ScimStoreScenarios.MembershipLinkAndGroupRoles(
            new DynamoOrganizationMembershipStore(await T($"{p}Members"), await T($"{p}UserOrgs"), EnvPartitioner.Live));
    }

    [Fact]
    public async Task GroupRoles_AreWrittenAlone()
    {
        var p = Prefix();
        var store = new DynamoOrganizationMembershipStore(await T($"{p}Members"), await T($"{p}UserOrgs"), EnvPartitioner.Live);
        await ScimStoreScenarios.GroupRolesAlone(store);
        await ScimStoreScenarios.ReplacedOnlyWhileUnchanged(store);
        await ScimStoreScenarios.GroupRolesBesideAnotherWriter(store);
    }

    [Fact]
    public async Task Groups_AreWrittenOnlyAsTheyWereRead()
    {
        var p = Prefix();
        var store = new DynamoScimGroupStore(await T($"{p}Groups"), await T($"{p}GroupIds"), EnvPartitioner.Live);
        await ScimStoreScenarios.GroupConditionalWrite(store);
        await ScimStoreScenarios.AGroupsUnconfirmedChange_IsKept(store);
        await ScimStoreScenarios.RacingGroupWritesLoseNobody(store);
    }

    [Fact]
    public async Task AGroupsLargestUnconfirmedChange_IsKept()
    {
        var p = Prefix();
        var store = new DynamoScimGroupStore(await T($"{p}Groups"), await T($"{p}GroupIds"), EnvPartitioner.Live);
        await ScimStoreScenarios.AGroupsLargestUnconfirmedChange_IsKept(store);
        Assert.Empty((await _db.ScanAsync(new ScanRequest { TableName = $"{p}Groups" })).Items ?? []);
    }

    [Fact]
    public async Task GroupRoles_SentAgainAfterHalfAWrite_ReachBothCopies()
    {
        var p = Prefix();
        await T($"{p}Members");
        await T($"{p}UserOrgs");
        var writes = new SecondWrite();
        var db = DispatchProxy.Create<IAmazonDynamoDB, FailingDynamo>();
        ((FailingDynamo)(object)db).Inner = _db;
        var store = new DynamoOrganizationMembershipStore(
            new DynamoTable(db, $"{p}Members"), new DynamoTable(db, $"{p}UserOrgs"), EnvPartitioner.Live);

        await ScimStoreScenarios.GroupRolesRetried(store, async () =>
        {
            await writes.Arm();
            ((FailingDynamo)(object)db).Writes = writes;
        });
    }

    [Fact]
    public async Task ADeletionThatFailsReleasingTenants_LeavesTheSlugFree()
    {
        var p = Prefix();
        await T($"{p}Orgs");
        await T($"{p}OrgSlugs");
        var db = DispatchProxy.Create<IAmazonDynamoDB, FailingDynamo>();
        ((FailingDynamo)(object)db).Inner = _db;
        var store = new DynamoOrganizationStore(
            new DynamoTable(db, $"{p}Orgs"), new DynamoTable(db, $"{p}OrgSlugs"), EnvPartitioner.Live, null);

        await ScimStoreScenarios.ASlugOutlivesNoFailedRelease(store, () =>
        {
            ((FailingDynamo)(object)db).FailReleases = 1;
            return Task.CompletedTask;
        });
    }

    public class FailingDynamo : DispatchProxy
    {
        internal IAmazonDynamoDB Inner { get; set; } = null!;
        internal SecondWrite? Writes { get; set; }
        internal int FailReleases { get; set; }
        internal bool LoseNextAnswer { get; set; }
        internal Func<Task>? BeforeNextPut { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IAmazonDynamoDB.PutItemAsync))
                Writes?.Count();
            if (args![0] is DeleteItemRequest delete && delete.Key["pk"].S.EndsWith("orgscim") && FailReleases-- > 0)
                throw new IOException("the store is down");
            if (BeforeNextPut is { } first && args[0] is PutItemRequest { ConditionExpression: not null } put)
            {
                BeforeNextPut = null;
                return PutAfterAsync(first, put, (CancellationToken)args[1]!);
            }

            var result = method.Invoke(Inner, args);
            if (!LoseNextAnswer || args[0] is not PutItemRequest { ConditionExpression: not null })
                return result;
            LoseNextAnswer = false;
            return LoseAsync((Task<PutItemResponse>)result!);
        }

        private async Task<PutItemResponse> PutAfterAsync(Func<Task> first, PutItemRequest put, CancellationToken ct)
        {
            await first();
            return await Inner.PutItemAsync(put, ct);
        }

        private static async Task<PutItemResponse> LoseAsync(Task<PutItemResponse> written)
        {
            await written;
            throw new ConditionalCheckFailedException("the SDK's retry found the row changed");
        }
    }

    [Fact]
    public async Task AMembershipWriteWhoseAnswerWasLost_IsItsOwn()
    {
        var p = Prefix();
        await T($"{p}Members");
        await T($"{p}UserOrgs");
        var db = DispatchProxy.Create<IAmazonDynamoDB, FailingDynamo>();
        ((FailingDynamo)(object)db).Inner = _db;
        var store = new DynamoOrganizationMembershipStore(
            new DynamoTable(db, $"{p}Members"), new DynamoTable(db, $"{p}UserOrgs"), EnvPartitioner.Live);

        await ScimStoreScenarios.AMembershipWriteWhoseAnswerWasLostIsOurs(
            store, () => ((FailingDynamo)(object)db).LoseNextAnswer = true);
    }

    [Fact]
    public async Task AGroupWriteWhoseAnswerWasLost_IsItsOwn()
    {
        var p = Prefix();
        await T($"{p}Groups");
        await T($"{p}GroupIds");
        var db = DispatchProxy.Create<IAmazonDynamoDB, FailingDynamo>();
        ((FailingDynamo)(object)db).Inner = _db;
        var store = new DynamoScimGroupStore(
            new DynamoTable(db, $"{p}Groups"), new DynamoTable(db, $"{p}GroupIds"), EnvPartitioner.Live);

        await ScimStoreScenarios.AWriteWhoseAnswerWasLostIsOurs(store, () => ((FailingDynamo)(object)db).LoseNextAnswer = true);
    }

    [Fact]
    public async Task AGroupMarkWriteThatLost_IsNotReportedMade()
    {
        var p = Prefix();
        await T($"{p}Groups");
        await T($"{p}GroupIds");
        var db = DispatchProxy.Create<IAmazonDynamoDB, FailingDynamo>();
        ((FailingDynamo)(object)db).Inner = _db;
        var store = new DynamoScimGroupStore(
            new DynamoTable(db, $"{p}Groups"), new DynamoTable(db, $"{p}GroupIds"), EnvPartitioner.Live);

        await ScimStoreScenarios.AMarkOnlyWriteThatLost_IsNotReportedMade(store, first => ((FailingDynamo)(object)db).BeforeNextPut = first);
    }

    /// <summary>A row the released version wrote carries no version, and its first conditional write gives it one.</summary>
    [Fact]
    public async Task AGroupFromBeforeTheVersion_IsWrittenOnlyAsItWasRead()
    {
        var p = Prefix();
        var table = await T($"{p}Groups");
        var store = new DynamoScimGroupStore(table, await T($"{p}GroupIds"), EnvPartitioner.Live);
        await store.CreateAsync(new ScimGroup
        {
            Id = "g1", DisplayName = "Reviewers", OrganizationId = "client", MemberUserIds = ["u1"], CreatedAt = DateTimeOffset.UtcNow,
        });
        Assert.False((await table.GetAsync(EnvPartitioner.Live.PK("g1"), "group"))!.ContainsKey("_v"));

        var first = (await store.GetAsync("g1"))!;
        var second = (await store.GetAsync("g1"))!;
        first.MemberUserIds.Add("u2");
        second.MemberUserIds.Add("u3");

        Assert.True(await store.TryUpdateAsync(first));
        Assert.False(await store.TryUpdateAsync(second));
        Assert.Equal(["u1", "u2"], (await store.GetAsync("g1"))!.MemberUserIds);
    }

    [Fact]
    public async Task ReceiveGroups_RoundTrips() => await ScimStoreScenarios.AppReceiveGroups(
        new DynamoProvisioningAppStore(await T($"{Prefix()}Apps"), EnvPartitioner.Live));
}

/// <summary>Counts a store's writes once armed, and refuses the second.</summary>
internal sealed class SecondWrite
{
    private int? _seen;

    public Task Arm()
    {
        _seen = 0;
        return Task.CompletedTask;
    }

    public void Count()
    {
        if (_seen is null)
            return;
        if (++_seen == 2)
            throw new IOException("the store is down");
    }
}

/// <summary>The claim protocol the three stores share, at the points only an interrupted write reaches.</summary>
public sealed class ScimTenantClaimTests
{
    private sealed class Claims : IScimTenantClaimTable
    {
        public readonly ConcurrentDictionary<string, ScimTenantClaim> Rows = new(StringComparer.Ordinal);

        private static ScimTenantClaim Row(string organizationId, DateTimeOffset? pendingUntil) =>
            new(organizationId, pendingUntil, Guid.NewGuid().ToString("N"));

        public Task<ScimTenantClaim?> GetAsync(string key, CancellationToken ct) =>
            Task.FromResult(Rows.GetValueOrDefault(key));

        public Task<bool> TryInsertAsync(string key, string organizationId, DateTimeOffset? pendingUntil, CancellationToken ct) =>
            Task.FromResult(Rows.TryAdd(key, Row(organizationId, pendingUntil)));

        public Task<bool> TryReplaceAsync(
            string key, ScimTenantClaim current, string organizationId, DateTimeOffset? pendingUntil, CancellationToken ct) =>
            Task.FromResult(Rows.TryUpdate(key, Row(organizationId, pendingUntil), current));

        public Task<bool> TryDeleteAsync(string key, ScimTenantClaim current, CancellationToken ct) =>
            Task.FromResult(Rows.TryRemove(KeyValuePair.Create(key, current)));
    }

    private readonly Claims _claims = new();
    private readonly Dictionary<string, Organization> _rows = [];
    private static readonly string Key = ScimTenantClaims.Key("entra", "t1");

    private Task<Organization?> ReadAsync(string id, CancellationToken ct) => Task.FromResult(_rows.GetValueOrDefault(id));

    private Task WriteAsync(Organization organization) => ScimTenantClaims.WriteAsync(
        _claims, organization, previous: null,
        () =>
        {
            _rows[organization.Id] = organization;
            return Task.CompletedTask;
        },
        ReadAsync, CancellationToken.None);

    private Task<Organization?> FindAsync() =>
        ScimTenantClaims.FindAsync(_claims, "entra", "t1", ReadAsync, CancellationToken.None);

    [Fact]
    public async Task APendingClaim_RefusesAnother_AndOneThatLapsedDoesNot()
    {
        // "a" has claimed and not yet written its row.
        await _claims.TryInsertAsync(Key, "a", DateTimeOffset.UtcNow.AddMinutes(1), default);
        await Assert.ThrowsAsync<ScimTenantTakenException>(() => WriteAsync(ScimStoreScenarios.Org("b", ("entra", "t1"))));
        Assert.Empty(_rows);

        _claims.Rows[Key] = new ScimTenantClaim("a", DateTimeOffset.UtcNow.AddSeconds(-1), "lapsed");
        await WriteAsync(ScimStoreScenarios.Org("b", ("entra", "t1")));
        Assert.Equal("b", (await FindAsync())!.Id);
    }

    [Fact]
    public async Task AWriteThatOutlivesItsClaim_AndIsRefused_LeavesTheRowWithoutTheTenant()
    {
        var overtaken = false;
        var organization = ScimStoreScenarios.Org("a", ("entra", "t1"));

        await Assert.ThrowsAsync<ScimTenantTakenException>(() => ScimTenantClaims.WriteAsync(
            _claims, organization, previous: null,
            async () =>
            {
                if (!overtaken)
                {
                    overtaken = true;
                    // The write stalls until its claim lapses, and "b" takes the tenant before it lands.
                    _claims.Rows[Key] = new ScimTenantClaim("a", DateTimeOffset.UtcNow.AddSeconds(-1), "lapsed");
                    await WriteAsync(ScimStoreScenarios.Org("b", ("entra", "t1")));
                }
                _rows["a"] = ScimStoreScenarios.Org(
                    "a", organization.Scim!.ExternalTenants!.Select(t => (t.Issuer, t.TenantId)).ToArray());
            },
            ReadAsync, CancellationToken.None));

        Assert.False(_rows["a"].Scim?.Holds("entra", "t1") ?? false);
        Assert.Equal("b", (await FindAsync())!.Id);
    }

    [Fact]
    public async Task AFailedWrite_ReleasesItsClaim()
    {
        var organization = ScimStoreScenarios.Org("a", ("entra", "t1"));

        await Assert.ThrowsAsync<IOException>(() => ScimTenantClaims.WriteAsync(
            _claims, organization, previous: null, () => throw new IOException("down"), ReadAsync, CancellationToken.None));

        Assert.Empty(_claims.Rows);
    }

    [Fact]
    public async Task AClaimItsOrganisationNoLongerNames_AnswersNothing_AndIsTakenOver()
    {
        await _claims.TryInsertAsync(Key, "gone", pendingUntil: null, default);
        Assert.Null(await FindAsync());

        _rows["gone"] = ScimStoreScenarios.Org("gone");
        Assert.Null(await FindAsync());

        await WriteAsync(ScimStoreScenarios.Org("b", ("entra", "t1")));
        Assert.Equal("b", (await FindAsync())!.Id);
    }

    [Fact]
    public async Task AHolderThatClaimsAgainWhileBeingTakenOver_KeepsTheTenant()
    {
        await _claims.TryInsertAsync(Key, "a", pendingUntil: null, default);
        var organization = ScimStoreScenarios.Org("b", ("entra", "t1"));

        await Assert.ThrowsAsync<ScimTenantTakenException>(() => ScimTenantClaims.WriteAsync(
            _claims, organization, previous: null, () => Task.CompletedTask,
            (id, ct) =>
            {
                // Between the reads of the claim and of the holder's row, the holder claims afresh.
                _claims.Rows[Key] = new ScimTenantClaim("a", DateTimeOffset.UtcNow.AddMinutes(1), "afresh");
                return Task.FromResult<Organization?>(null);
            },
            CancellationToken.None));

        Assert.Equal("a", _claims.Rows[Key].OrganizationId);
    }
}

/// <summary>
/// The membership's SCIM link and group roles and an app's <c>ReceiveGroups</c> outside the stores' own round
/// trips: rows from before them, rows that leave them unset, and the paths that copy a membership or an app.
/// </summary>
public sealed class ScimMembershipFieldTests
{
    private static OrganizationMembership Invited() => new()
    {
        OrganizationId = "o1",
        UserId = "user-1",
        Status = MembershipStatus.Invited,
        Scim = new() { UserName = "ada", ExternalId = "ext-1" },
        GroupRoles = ["Reviewer"],
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static void AssertCarried(OrganizationMembership? row)
    {
        Assert.Equal(MembershipStatus.Active, row!.Status);
        Assert.Equal("ext-1", row.Scim!.ExternalId);
        Assert.Equal("ada", row.Scim.UserName);
        Assert.Equal(["Reviewer"], row.GroupRoles);
    }

    [Fact]
    public async Task AFederatedSignIn_AcceptingAnInvitation_KeepsThem()
    {
        var members = new WritableOrganizationMembershipStore();
        await members.UpsertAsync(Invited());

        await FederatedOrganizationBinding.BindAsync(members, "o1", "user-1", "connection", NullLogger.Instance);

        AssertCarried(await members.GetAsync("o1", "user-1"));
    }

    [Fact]
    public async Task ADomainJoin_AcceptingAnInvitation_KeepsThem()
    {
        var organizations = new WritableOrganizationStore();
        await organizations.UpsertAsync(new Organization
        {
            Id = "o1",
            Slug = "acme",
            DisplayName = "Acme",
            AllowAutoMembership = true,
            Domains = [new OrganizationDomain { Domain = "acme.test", VerificationToken = "t", CreatedAt = DateTimeOffset.UtcNow, VerifiedAt = DateTimeOffset.UtcNow }],
            CreatedAt = DateTimeOffset.UtcNow,
        });
        var members = new WritableOrganizationMembershipStore();
        await members.UpsertAsync(Invited());

        await new OrganizationSelector(organizations, members, NullLogger<OrganizationSelector>.Instance).SelectAsync(
            new AuthUser { Id = "user-1", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST", EmailConfirmed = true, IsActive = true },
            new OAuthClient { ClientId = "c", ClientName = "c" },
            "acme");

        AssertCarried(await members.GetAsync("o1", "user-1"));
    }

    [Fact]
    public void Unset_TheyAddNothingToARow_AndAnOlderRowReadsAsUnset()
    {
        var plain = ScimStoreScenarios.Membership("u1");
        var app = new ProvisioningAppConfig { AppId = "a1", Name = "n", CallbackUrl = "https://a.test" };

        foreach (var json in new[]
                 {
                     JsonSerializer.Serialize(plain, SqlJsonContext.Default.OrganizationMembership),
                     JsonSerializer.Serialize(plain, OrganizationEventJsonContext.Default.OrganizationMembership),
                 })
        {
            Assert.DoesNotContain("scim", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("groupRoles", json, StringComparison.OrdinalIgnoreCase);
        }
        Assert.DoesNotContain("receiveGroups",
            JsonSerializer.Serialize(app, SqlJsonContext.Default.ProvisioningAppConfig), StringComparison.OrdinalIgnoreCase);

        var row = OrganizationMembershipEntity.FromModelForOrganization(plain);
        Assert.Null(row.GroupRolesJson);
        Assert.Null(row.ScimJson);
        Assert.Null(ProvisioningAppEntity.FromModel(app).ReceiveGroups);
        Assert.Null(row.ToModel().Scim);
        Assert.Empty(row.ToModel().GroupRoles);
        Assert.False(ProvisioningAppEntity.FromModel(app).ToModel().ReceiveGroups);

        var old = JsonSerializer.Deserialize(
            """{"organizationId":"o1","userId":"u1","roles":["Member"],"status":"active","createdAt":"2026-01-01T00:00:00+00:00"}""",
            SqlJsonContext.Default.OrganizationMembership)!;
        Assert.Null(old.Scim);
        Assert.Empty(old.GroupRoles);
        Assert.False(JsonSerializer.Deserialize(
            """{"appId":"a1","name":"n","callbackUrl":"https://a.test"}""",
            SqlJsonContext.Default.ProvisioningAppConfig)!.ReceiveGroups);
    }

    /// <summary>The event decorators copy a membership by serialising it.</summary>
    [Fact]
    public void TheEventPayload_KeepsThemWhenSet()
    {
        var copy = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(Invited(), OrganizationEventJsonContext.Default.OrganizationMembership),
            OrganizationEventJsonContext.Default.OrganizationMembership)!;

        Assert.Equal("ext-1", copy.Scim!.ExternalId);
        Assert.Equal(["Reviewer"], copy.GroupRoles);
    }

    [Fact]
    public async Task BothAppProviders_CarryReceiveGroups()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ProvisioningApps:seats:CallbackUrl"] = "https://seats.test",
            ["ProvisioningApps:seats:ReceiveGroups"] = "true",
            ["ProvisioningApps:other:CallbackUrl"] = "https://other.test",
        }).Build();
        var configured = await new ConfigProvisioningAppProvider(configuration).GetAppsAsync();
        Assert.True(configured.Single(a => a.AppId == "seats").ReceiveGroups);
        Assert.False(configured.Single(a => a.AppId == "other").ReceiveGroups);

        await using var source = SqlTestSource.Sqlite();
        await source.EnsureTableAsync("ProvisioningApps");
        var store = new SqlProvisioningAppStore(new SqlTable(source, "ProvisioningApps"), EnvPartitioner.Live);
        await store.UpsertAsync(new ProvisioningAppConfig { AppId = "a1", Name = "n", CallbackUrl = "https://a.test", ReceiveGroups = true });
        Assert.True(Assert.Single(await new StoreProvisioningAppProvider(store).GetAppsAsync()).ReceiveGroups);
    }
}
