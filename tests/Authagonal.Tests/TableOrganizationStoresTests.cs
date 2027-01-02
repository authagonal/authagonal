using Authagonal.AzureProvider.Entities;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// Azure Table Storage provider for <see cref="Authagonal.Core.Stores.IOrganizationStore"/> and
/// <see cref="Authagonal.Core.Stores.IOrganizationMembershipStore"/>, against Azurite — the house
/// style <see cref="StoreEnvPrefixTests"/> and <see cref="ChangeLogCoverageAdditionsTests"/> use for
/// the sibling stores this design follows: <c>TableScimTokenStore</c>'s dual full-document
/// forward/reverse rows for the membership store, and <c>TableScimGroupStore</c>'s separate index
/// table for the organization store's slug lookup.
/// </summary>
[Collection("Azurite")]
public class TableOrganizationStoresTests(AzuriteFixture azurite)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private TableClient T(string prefix, string name)
    {
        var c = _svc.GetTableClient($"{prefix}{name}");
        c.CreateIfNotExists();
        return c;
    }

    private static string Prefix() => $"org{Guid.NewGuid():N}"[..20];

    private TableOrganizationStore NewOrgStore(string prefix, EnvPartitioner? partitioner = null, IChangeWriter? changeWriter = null) =>
        new(T(prefix, "Organizations"), T(prefix, "OrganizationSlugs"), partitioner ?? EnvPartitioner.Live, changeWriter);

    private TableOrganizationMembershipStore NewMembershipStore(string prefix, EnvPartitioner? partitioner = null, IChangeWriter? changeWriter = null) =>
        new(T(prefix, "OrganizationMembers"), T(prefix, "UserMemberships"), partitioner ?? EnvPartitioner.Live, changeWriter);

    private static Organization Org(string id, string slug, string name = "Acme") => new()
    {
        Id = id,
        Slug = slug,
        DisplayName = name,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static OrganizationMembership Membership(string orgId, string userId, string status = MembershipStatus.Active, params string[] roles) => new()
    {
        OrganizationId = orgId,
        UserId = userId,
        Status = status,
        Roles = [.. roles],
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private async Task<List<TableEntity>> ChangeRows(TableClient log, string changeTable, string op)
    {
        var rows = new List<TableEntity>();
        await foreach (var e in log.QueryAsync<TableEntity>(e => e.PartitionKey == changeTable))
            if (e.GetString("Op") == op) rows.Add(e);
        return rows;
    }

    [Fact]
    public async Task OrganizationEventStore_registers_without_a_table_and_creates_it_on_first_call()
    {
        const string name = "OrganizationEvents";
        async Task<bool> Exists() { await foreach (var _ in _svc.QueryAsync(t => t.Name == name)) return true; return false; }
        if (await Exists()) await _svc.DeleteTableAsync(name);
        try
        {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            Authagonal.AzureProvider.ServiceCollectionExtensions.AddTableStorage(services, azurite.ConnectionString);
            await using var provider = services.BuildServiceProvider();
            Assert.False(await Exists(), "table exists after registration");

            var store = provider.GetRequiredService<Authagonal.Core.Stores.IOrganizationEventStore>();
            Assert.IsType<TableOrganizationEventStore>(store);
            Assert.False(await Exists(), "table exists after resolving the store");

            await store.ListUndeliveredAsync(1);
            Assert.True(await Exists(), "table missing after the first call");
        }
        finally
        {
            if (await Exists()) await _svc.DeleteTableAsync(name);
        }
    }

    // ── IOrganizationStore ───────────────────────────────────────────────────────────────────────

    // ── TryUpdateAsync ───────────────────────────────────────────────────────────

    [Fact]
    public async Task OrganizationStore_TryUpdate_WritesAndLogsTheUpsert()
    {
        var changes = new RecordingUpsertWriter();
        await OrganizationStoreContract.TryUpdateWritesAndLogs(NewOrgStore(Prefix(), changeWriter: changes), changes);
    }

    [Fact]
    public async Task OrganizationStore_TryUpdate_Declined_WritesNothing()
    {
        var changes = new RecordingUpsertWriter();
        await OrganizationStoreContract.TryUpdateWritesNothingWhenDeclined(NewOrgStore(Prefix(), changeWriter: changes), changes);
    }

    [Fact]
    public async Task OrganizationStore_TryUpdate_UnknownId_IsFalse()
    {
        var changes = new RecordingUpsertWriter();
        await OrganizationStoreContract.TryUpdateOfAnUnknownIdIsFalse(NewOrgStore(Prefix(), changeWriter: changes), changes);
    }

    [Fact]
    public async Task OrganizationStore_KeepsWhatTheDomainReCheckRecorded()
    {
        var prefix = Prefix();
        var store = NewOrgStore(prefix);
        // The stamp has a column of its own, and there is none until it is set.
        async Task<bool> HasStampColumnAsync() => (await T(prefix, "Organizations").GetEntityAsync<TableEntity>(
            EnvPartitioner.Live.PK(OrganizationEntity.OrganizationsPartition), "org-a")).Value.ContainsKey("DomainsCheckedAt");
        var verifiedAt = new DateTimeOffset(2026, 1, 3, 3, 4, 5, TimeSpan.Zero);
        await store.UpsertAsync(new Organization
        {
            Id = "org-a", Slug = "org-a", DisplayName = "Acme",
            Domains = [new OrganizationDomain { Domain = "acme.com", VerificationToken = "tok", VerifiedAt = verifiedAt }],
        });

        Assert.False(await HasStampColumnAsync());
        Assert.True(await store.TryUpdateAsync("org-a", organization =>
        {
            organization.DomainsCheckedAt = verifiedAt.AddDays(10);
            var claim = organization.Domains.Single();
            claim.LastConfirmedAt = verifiedAt.AddDays(1);
            claim.FirstMissedAt = verifiedAt.AddDays(2);
            claim.LastMissedAt = verifiedAt.AddDays(3);
            claim.MissedChecks = 4;
            claim.LapsedAt = verifiedAt.AddDays(9);
            return true;
        }));

        Assert.True(await HasStampColumnAsync());
        var stored = (await store.GetAsync("org-a"))!;
        Assert.Equal(verifiedAt.AddDays(10), stored.DomainsCheckedAt);
        var read = stored.Domains.Single();
        Assert.Equal(verifiedAt.AddDays(1), read.LastConfirmedAt);
        Assert.Equal(verifiedAt.AddDays(2), read.FirstMissedAt);
        Assert.Equal(verifiedAt.AddDays(3), read.LastMissedAt);
        Assert.Equal(4, read.MissedChecks);
        Assert.Equal(verifiedAt.AddDays(9), read.LapsedAt);
    }

    [Fact]
    public async Task OrganizationStore_TryUpdate_RefusesAChangedSlugOrId()
    {
        var changes = new RecordingUpsertWriter();
        await OrganizationStoreContract.TryUpdateRefusesAChangedSlugOrId(NewOrgStore(Prefix(), changeWriter: changes), changes);
    }

    [Theory]
    [InlineData(CompetingWrite.Disable)]
    [InlineData(CompetingWrite.RemoveDomain)]
    [InlineData(CompetingWrite.Delete)]
    public async Task OrganizationStore_TryUpdate_LosesToACompetingWrite(CompetingWrite competing)
    {
        var changes = new RecordingUpsertWriter();
        await OrganizationStoreContract.TryUpdateLosesTo(competing, NewOrgStore(Prefix(), changeWriter: changes), changes);
    }

    [Fact]
    public async Task OrganizationStore_TryUpdate_RefusesChangedExternalTenants() =>
        await OrganizationStoreContract.TryUpdateRefusesChangedExternalTenants(NewOrgStore(Prefix()));

    // ── ListPageAsync over a row that cannot be read ─────────────────────────────

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task OrganizationStore_ListPage_LeavesOutAnUnreadableRow_AtAnyPosition(int position)
    {
        var log = new RecordingErrorLogger<TableOrganizationStore>();
        var prefix = Prefix();
        var organizations = T(prefix, "Organizations");
        var store = new TableOrganizationStore(organizations, T(prefix, "OrganizationSlugs"), EnvPartitioner.Live, logger: log);
        Func<string, string, object, Task> write = (id, column, value) => organizations.UpsertEntityAsync(
            new TableEntity(EnvPartitioner.Live.PK("org"), id) { ["Slug"] = id, ["DisplayName"] = "Acme", [column] = value },
            TableUpdateMode.Replace);
        await OrganizationStoreContract.ListPageLeavesOutAnUnreadableRow(store, log, position, id => write(id, "DomainsJson", "{not json"));
    }

    [Theory]
    [InlineData("MetadataJson", "{not json")]
    [InlineData("DomainsJson", """[{"domain":null}]""")]
    [InlineData("Enabled", "yes")]
    [InlineData("CreatedAt", "yesterday")]
    public async Task OrganizationStore_ListPage_LeavesOutEveryKindOfUnreadableRow(string column, object value)
    {
        var log = new RecordingErrorLogger<TableOrganizationStore>();
        var prefix = Prefix();
        var organizations = T(prefix, "Organizations");
        var store = new TableOrganizationStore(organizations, T(prefix, "OrganizationSlugs"), EnvPartitioner.Live, logger: log);
        Func<string, string, object, Task> write = (id, column, value) => organizations.UpsertEntityAsync(
            new TableEntity(EnvPartitioner.Live.PK("org"), id) { ["Slug"] = id, ["DisplayName"] = "Acme", [column] = value },
            TableUpdateMode.Replace);
        await OrganizationStoreContract.ListPageLeavesOutAnUnreadableRow(store, log, 2, id => write(id, column, value));

        // The stored value stays out of the log.
        var (message, exception) = Assert.Single(log.Errors);
        Assert.DoesNotContain((string)value, $"{message} {exception}", StringComparison.Ordinal);
    }

    [Fact]
    public async Task OrganizationStore_ListPage_OfOnlyRowsWithAColumnOfTheWrongType_StillHasANextPage()
    {
        var log = new RecordingErrorLogger<TableOrganizationStore>();
        var prefix = Prefix();
        var organizations = T(prefix, "Organizations");
        var store = new TableOrganizationStore(organizations, T(prefix, "OrganizationSlugs"), EnvPartitioner.Live, logger: log);
        await OrganizationStoreContract.ListPageOfOnlyUnreadableRowsHasANextPage(store, id => organizations.UpsertEntityAsync(
            new TableEntity(EnvPartitioner.Live.PK("org"), id) { ["Enabled"] = "yes" }, TableUpdateMode.Merge));
    }

    [Fact]
    public async Task OrganizationStore_ListPage_OfOnlyUnreadableRows_StillHasANextPage()
    {
        var log = new RecordingErrorLogger<TableOrganizationStore>();
        var prefix = Prefix();
        var organizations = T(prefix, "Organizations");
        var store = new TableOrganizationStore(organizations, T(prefix, "OrganizationSlugs"), EnvPartitioner.Live, logger: log);
        Func<string, string, object, Task> write = (id, column, value) => organizations.UpsertEntityAsync(
            new TableEntity(EnvPartitioner.Live.PK("org"), id) { ["Slug"] = id, ["DisplayName"] = "Acme", [column] = value },
            TableUpdateMode.Replace);
        await OrganizationStoreContract.ListPageOfOnlyUnreadableRowsHasANextPage(store, id => write(id, "DomainsJson", "{not json"));
    }

    [Fact]
    public async Task Organization_round_trips_by_id_and_lists()
    {
        var p = Prefix();
        var store = NewOrgStore(p);

        var org = Org("org1", "acme");
        org.Metadata["tier"] = "gold";
        org.BrandingJson = "{\"logo\":\"https://x.test/logo.png\"}";
        org.AllowAutoMembership = true;
        org.RequireMembershipForTokens = false;
        org.Enabled = false;

        await store.UpsertAsync(org);

        var read = await store.GetAsync("org1");
        Assert.NotNull(read);
        Assert.Equal("org1", read!.Id);
        Assert.Equal("acme", read.Slug);
        Assert.Equal("Acme", read.DisplayName);
        Assert.Equal("gold", read.Metadata["tier"]);
        Assert.Equal("{\"logo\":\"https://x.test/logo.png\"}", read.BrandingJson);
        Assert.True(read.AllowAutoMembership);
        Assert.False(read.RequireMembershipForTokens);
        Assert.False(read.Enabled);

        var listed = await store.ListAsync();
        var only = Assert.Single(listed);
        Assert.Equal("org1", only.Id);

        Assert.Null(await store.GetAsync("nope"));
    }

    [Fact]
    public async Task GetBySlugAsync_is_a_point_lookup_to_the_same_organization()
    {
        var p = Prefix();
        var store = NewOrgStore(p);
        await store.UpsertAsync(Org("org1", "acme"));

        var bySlug = await store.GetBySlugAsync("acme");
        Assert.NotNull(bySlug);
        Assert.Equal("org1", bySlug!.Id);

        Assert.Null(await store.GetBySlugAsync("nonexistent"));
    }

    [Fact]
    public async Task UpsertAsync_rejects_a_slug_rename_and_changes_nothing()
    {
        // F11: the slug is immutable. This replaces the old rename/stale-slug-row test — renaming is
        // no longer a supported path at all, it is a refusal.
        var p = Prefix();
        var store = NewOrgStore(p);
        var org = Org("org1", "acme");
        await store.UpsertAsync(org);

        var renamed = Org("org1", "acme-renamed");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpsertAsync(renamed));
        Assert.Contains("acme", ex.Message);
        Assert.Contains("acme-renamed", ex.Message);

        // Nothing changed: the original slug still resolves and the attempted new one does not exist.
        var stillThere = await store.GetAsync("org1");
        Assert.Equal("acme", stillThere!.Slug);
        Assert.Equal("org1", (await store.GetBySlugAsync("acme"))!.Id);
        Assert.Null(await store.GetBySlugAsync("acme-renamed"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Acme")]      // uppercase not allowed
    [InlineData("-acme")]     // cannot start with a hyphen
    [InlineData("acme-")]     // cannot end with a hyphen
    [InlineData("ac me")]     // no whitespace
    [InlineData("ac_me")]     // underscore not allowed
    public async Task UpsertAsync_rejects_a_slug_that_does_not_match_the_slug_pattern(string badSlug)
    {
        var p = Prefix();
        var store = NewOrgStore(p);

        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertAsync(Org("org1", badSlug)));
        Assert.Null(await store.GetAsync("org1"));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("a-b")]
    [InlineData("abc-123-xyz")]
    public async Task UpsertAsync_accepts_slugs_matching_the_slug_pattern(string slug)
    {
        var p = Prefix();
        var store = NewOrgStore(p);

        await store.UpsertAsync(Org("org1", slug));
        Assert.Equal(slug, (await store.GetAsync("org1"))!.Slug);
    }

    [Fact]
    public async Task Concurrent_creates_with_the_same_new_slug_race_to_exactly_one_winner()
    {
        // F4: uniqueness is enforced by the storage layer's insert-only primitive, not a
        // read-then-write check — so this must hold under real concurrency against Azurite, not just
        // sequential calls.
        var p = Prefix();
        var store = NewOrgStore(p);

        var results = await Task.WhenAll(
            TryUpsert(store, Org("orgA", "acme")),
            TryUpsert(store, Org("orgB", "acme")));

        Assert.Single(results, r => r is null);
        Assert.Single(results, r => r is InvalidOperationException);

        var winner = await store.GetBySlugAsync("acme");
        Assert.NotNull(winner);
        Assert.True(winner!.Id is "orgA" or "orgB");

        // The loser wrote nothing at all.
        var loserId = winner.Id == "orgA" ? "orgB" : "orgA";
        Assert.Null(await store.GetAsync(loserId));

        // Exactly one slug row exists for "acme".
        var slugsTable = T(p, "OrganizationSlugs");
        var rows = new List<TableEntity>();
        await foreach (var e in slugsTable.QueryAsync<TableEntity>()) rows.Add(e);
        Assert.Single(rows);
    }

    private static async Task<Exception?> TryUpsert(TableOrganizationStore store, Organization org)
    {
        try
        {
            await store.UpsertAsync(org);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    [Fact]
    public async Task Organization_create_retry_after_crash_between_slug_and_org_write_succeeds()
    {
        // R2: the slug row is written before the org row (F4), so a crash in that exact window leaves
        // a slug row pointing at an id with no org row behind it yet. Retrying the identical create
        // must self-heal (AddEntityAsync's 409 sees its OWN id as the existing owner) rather than
        // fail as "already held" by an organization that, from the org table, does not exist.
        var p = Prefix();
        var store = NewOrgStore(p);

        var slugsTable = T(p, "OrganizationSlugs");
        var orphanSlugRow = OrganizationEntity.CreateSlugIndex(Org("org1", "acme"));
        orphanSlugRow.PartitionKey = EnvPartitioner.Live.PK(orphanSlugRow.PartitionKey);
        await slugsTable.AddEntityAsync(orphanSlugRow);

        // The org row genuinely does not exist yet — this is the crash window, not a normal update.
        Assert.Null(await store.GetAsync("org1"));

        await store.UpsertAsync(Org("org1", "acme"));

        var read = await store.GetAsync("org1");
        Assert.NotNull(read);
        Assert.Equal("acme", read!.Slug);
        Assert.Equal("org1", (await store.GetBySlugAsync("acme"))!.Id);
    }

    [Fact]
    public async Task UpsertAsync_rejects_a_slug_that_collides_with_an_existing_organizations_id()
    {
        var p = Prefix();
        var store = NewOrgStore(p);
        await store.UpsertAsync(Org("org-a", "org-a-slug"));

        // A new organization whose SLUG equals org-a's ID.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.UpsertAsync(Org("org-b", "org-a")));
        Assert.Contains("org-a", ex.Message);

        Assert.Null(await store.GetAsync("org-b"));
        Assert.Null(await store.GetBySlugAsync("org-a"));
    }

    [Fact]
    public async Task UpsertAsync_rejects_an_id_that_collides_with_an_existing_organizations_slug()
    {
        var p = Prefix();
        var store = NewOrgStore(p);
        await store.UpsertAsync(Org("org-a", "acme"));

        // A new organization whose ID equals org-a's SLUG.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.UpsertAsync(Org("acme", "org-b-slug")));
        Assert.Contains("acme", ex.Message);

        Assert.Null(await store.GetAsync("acme"));
        Assert.Null(await store.GetBySlugAsync("org-b-slug"));
    }

    [Fact]
    public async Task UpsertAsync_rejects_a_slug_already_held_by_a_different_organization()
    {
        var p = Prefix();
        var store = NewOrgStore(p);
        await store.UpsertAsync(Org("org1", "acme"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.UpsertAsync(Org("org2", "acme", "Other Co")));
        Assert.Contains("acme", ex.Message);
        Assert.Contains("org1", ex.Message);

        // Rejected before anything was written for org2.
        Assert.Null(await store.GetAsync("org2"));
    }

    [Fact]
    public async Task UpsertAsync_allows_re_saving_an_organization_under_its_own_unchanged_slug()
    {
        var p = Prefix();
        var store = NewOrgStore(p);
        var org = Org("org1", "acme");
        await store.UpsertAsync(org);

        org.DisplayName = "Acme Renamed";
        await store.UpsertAsync(org); // same slug, same id — must not throw or duplicate the index

        var read = await store.GetAsync("org1");
        Assert.Equal("Acme Renamed", read!.DisplayName);
        Assert.Equal("org1", (await store.GetBySlugAsync("acme"))!.Id);
    }

    [Fact]
    public async Task Organization_delete_removes_the_org_and_slug_row_but_not_memberships()
    {
        var p = Prefix();
        var orgStore = NewOrgStore(p);
        var memberStore = NewMembershipStore(p);
        await orgStore.UpsertAsync(Org("org1", "acme"));
        await memberStore.UpsertAsync(Membership("org1", "user1"));

        await orgStore.DeleteAsync("org1");

        Assert.Null(await orgStore.GetAsync("org1"));
        Assert.Null(await orgStore.GetBySlugAsync("acme"));
        // Not cascaded: the membership row survives the organization's own deletion.
        Assert.NotNull(await memberStore.GetAsync("org1", "user1"));
    }

    [Fact]
    public async Task DeleteAsync_on_an_unknown_organization_is_a_no_op()
    {
        var p = Prefix();
        var store = NewOrgStore(p);
        await store.DeleteAsync("nope"); // must not throw
    }

    // An account's legacy organisation value is free text, and the server asks for it as an id. No row can be
    // keyed by a value the service refuses in a key, so the read finds nothing rather than failing.

    [Theory]
    [InlineData("Acme/Corp")]
    [InlineData("R&D #1?")]
    public async Task A_member_tagged_with_a_value_no_row_can_be_keyed_by_is_removed(string legacy)
    {
        var (operations, _, orgs, members, users) = await BackfilledAsync(legacy);
        var org = Assert.Single(await orgs.ListAsync());

        Assert.True((await operations.RemoveMemberAsync(org.Id, "u1", "admin", default)).Succeeded);

        Assert.Null(await members.GetAsync(org.Id, "u1"));
        Assert.Null((await users.GetAsync("u1"))!.OrganizationId);
    }

    [Fact]
    public async Task An_organization_backfilled_from_such_a_value_is_deleted()
    {
        var (operations, _, orgs, members, users) = await BackfilledAsync("Acme/Corp");
        var org = Assert.Single(await orgs.ListAsync());

        Assert.True((await operations.DeleteAsync(org.Id, "admin", default)).Succeeded);

        Assert.Empty(await orgs.ListAsync());
        Assert.Null(await members.GetAsync(org.Id, "u1"));
        Assert.Null((await users.GetAsync("u1"))!.OrganizationId);
    }

    [Fact]
    public async Task Signing_in_with_such_a_value_carries_it_as_the_organization()
    {
        var (_, selector, _, _, users) = await BackfilledAsync("Acme/Corp");

        var selection = await selector.SelectAsync((await users.GetAsync("u1"))!, client: null, requestedOrganization: null);

        Assert.Equal("Acme/Corp", selection.OrganizationId);
    }

    /// <summary>An account tagged <paramref name="legacy"/> in Table storage, after the backfill.</summary>
    private async Task<(OrganizationOperations Operations, OrganizationSelector Selector, TableOrganizationStore Orgs,
        TableOrganizationMembershipStore Members, TableUserStore Users)> BackfilledAsync(string legacy)
    {
        var p = Prefix();
        var users = new TableUserStore(
            T(p, "Users"), T(p, "UserEmails"), T(p, "UserLogins"), T(p, "UserExternalIds"), null, null,
            EnvPartitioner.Live);
        var orgs = NewOrgStore(p);
        var members = NewMembershipStore(p);
        var operations = new OrganizationOperations(
            orgs, members, users, new RecordingAuditLogger(), new FakeTxtResolver(),
            NullLogger<OrganizationOperations>.Instance);
        await users.CreateAsync(new AuthUser
        {
            Id = "u1",
            Email = "member@acme.test",
            NormalizedEmail = "MEMBER@ACME.TEST",
            OrganizationId = legacy,
        });
        await operations.BackfillAsync(false, "admin", default);

        var selector = new OrganizationSelector(orgs, members, NullLogger<OrganizationSelector>.Instance);
        return (operations, selector, orgs, members, users);
    }

    // ── IOrganizationMembershipStore ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Membership_upsert_writes_both_rows_and_they_agree()
    {
        var p = Prefix();
        var store = NewMembershipStore(p);
        var membership = Membership("org1", "user1", MembershipStatus.Invited, "auditor", "billing");
        membership.InvitedByUserId = "admin1";
        membership.InvitedAt = DateTimeOffset.UtcNow;

        await store.UpsertAsync(membership);

        var byOrgUser = await store.GetAsync("org1", "user1");
        Assert.NotNull(byOrgUser);
        Assert.Equal("org1", byOrgUser!.OrganizationId);
        Assert.Equal("user1", byOrgUser.UserId);
        Assert.Equal(MembershipStatus.Invited, byOrgUser.Status);
        Assert.Equal("admin1", byOrgUser.InvitedByUserId);
        Assert.Equal(["auditor", "billing"], byOrgUser.Roles);

        var byOrg = await store.ListByOrganizationAsync("org1");
        var byUser = await store.ListByUserAsync("user1");
        var orgRow = Assert.Single(byOrg);
        var userRow = Assert.Single(byUser);
        Assert.Equal(byOrgUser.Status, orgRow.Status);
        Assert.Equal(byOrgUser.Status, userRow.Status);
        Assert.Equal(["auditor", "billing"], orgRow.Roles);
        Assert.Equal(["auditor", "billing"], userRow.Roles);

        Assert.Null(await store.GetAsync("org1", "no-such-user"));
    }

    [Fact]
    public async Task Membership_delete_removes_both_rows()
    {
        var p = Prefix();
        var store = NewMembershipStore(p);
        await store.UpsertAsync(Membership("org1", "user1"));

        await store.DeleteAsync("org1", "user1");

        Assert.Null(await store.GetAsync("org1", "user1"));
        Assert.Empty(await store.ListByOrganizationAsync("org1"));
        Assert.Empty(await store.ListByUserAsync("user1"));
    }

    [Fact]
    public async Task DeleteAsync_on_an_unknown_membership_is_a_no_op()
    {
        var p = Prefix();
        var store = NewMembershipStore(p);
        await store.DeleteAsync("org1", "user1"); // must not throw
    }

    // A key is a string of up to 1,024 characters, counted as the UTF-16 it is stored as. A cursor naming a longer one
    // is none these listings issued, and the service can refuse the query that carries it.
    [Theory]
    [InlineData("a", 1025)]
    [InlineData("a", 40_000)]
    [InlineData("\U0001F600", 513)]
    public async Task A_cursor_longer_than_a_key_can_be_is_refused(string unit, int times)
    {
        var p = Prefix();
        var orgs = NewOrgStore(p);
        var members = NewMembershipStore(p);
        var cursor = KeysetCursor.Encode(string.Concat(Enumerable.Repeat(unit, times)));

        await Assert.ThrowsAsync<ArgumentException>(() => orgs.ListPageAsync(cursor, 10));
        await Assert.ThrowsAsync<ArgumentException>(() => members.ListByOrganizationPageAsync("org1", cursor, 10));
    }

    // A member's row key is their id as a key writes it, five characters for each one a key refuses, so the cursor
    // that is too long can be one that looks short enough.
    [Theory]
    [InlineData(205)]
    [InlineData(1024)]
    public async Task A_member_cursor_whose_row_key_would_be_longer_than_a_key_is_refused(int slashes)
    {
        var cursor = KeysetCursor.Encode(new string('/', slashes));

        await Assert.ThrowsAsync<ArgumentException>(
            () => NewMembershipStore(Prefix()).ListByOrganizationPageAsync("org1", cursor, 10));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("\u4E00")] // three bytes of UTF-8 each, so the longest request a cursor of this length makes
    public async Task A_cursor_as_long_as_a_key_can_be_is_followed(string unit)
    {
        var p = Prefix();
        var cursor = KeysetCursor.Encode(string.Concat(Enumerable.Repeat(unit, 1024)));

        Assert.Empty((await NewOrgStore(p).ListPageAsync(cursor, 10)).Items);
        Assert.Empty((await NewMembershipStore(p).ListByOrganizationPageAsync("org1", cursor, 10)).Items);
    }

    // The cursor a listing issues is a row key it read. Azurite holds keys of at most 512 characters, and a member's
    // user-keyed row has "user|" and their id as its partition key, so this is as long a member's id as it stores.
    [Fact]
    public async Task A_cursor_issued_for_the_longest_member_id_is_followed()
    {
        var members = NewMembershipStore(Prefix());
        var longest = new string('a', 512 - "user|".Length);
        await members.UpsertAsync(Membership("org1", longest));
        await members.UpsertAsync(Membership("org1", "b"));

        var first = await members.ListByOrganizationPageAsync("org1", null, 1);
        var second = await members.ListByOrganizationPageAsync("org1", first.NextCursor, 1);

        Assert.Equal(longest, Assert.Single(first.Items).UserId);
        Assert.Equal("b", Assert.Single(second.Items).UserId);
    }

    [Fact]
    public async Task ListByOrganizationAsync_and_ListByUserAsync_answer_both_directions()
    {
        var p = Prefix();
        var store = NewMembershipStore(p);
        // org1 has two members; user1 belongs to two organizations.
        await store.UpsertAsync(Membership("org1", "user1"));
        await store.UpsertAsync(Membership("org1", "user2"));
        await store.UpsertAsync(Membership("org2", "user1"));

        var org1Members = await store.ListByOrganizationAsync("org1");
        Assert.Equal(2, org1Members.Count);
        Assert.Contains(org1Members, m => m.UserId == "user1");
        Assert.Contains(org1Members, m => m.UserId == "user2");

        var user1Orgs = await store.ListByUserAsync("user1");
        Assert.Equal(2, user1Orgs.Count);
        Assert.Contains(user1Orgs, m => m.OrganizationId == "org1");
        Assert.Contains(user1Orgs, m => m.OrganizationId == "org2");

        Assert.Empty(await store.ListByOrganizationAsync("org-unknown"));
        Assert.Empty(await store.ListByUserAsync("user-unknown"));
    }

    // ── partition isolation ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Two_envs_sharing_one_table_prefix_do_not_see_each_others_rows()
    {
        var p = Prefix();
        var sandboxA = new EnvPartitioner("sandbox-a");
        var sandboxB = new EnvPartitioner("sandbox-b");
        var orgStoreA = NewOrgStore(p, sandboxA);
        var orgStoreB = NewOrgStore(p, sandboxB);
        var memberStoreA = NewMembershipStore(p, sandboxA);
        var memberStoreB = NewMembershipStore(p, sandboxB);

        await orgStoreA.UpsertAsync(Org("org1", "acme"));
        await memberStoreA.UpsertAsync(Membership("org1", "user1"));

        // Same natural ids, different env — invisible to the other env.
        Assert.Null(await orgStoreB.GetAsync("org1"));
        Assert.Null(await orgStoreB.GetBySlugAsync("acme"));
        Assert.Empty(await orgStoreB.ListAsync());
        Assert.Null(await memberStoreB.GetAsync("org1", "user1"));
        Assert.Empty(await memberStoreB.ListByOrganizationAsync("org1"));
        Assert.Empty(await memberStoreB.ListByUserAsync("user1"));

        // env B can mint the identical slug independently — no cross-env clash.
        await orgStoreB.UpsertAsync(Org("org1", "acme", "Different Co"));
        Assert.Equal("Different Co", (await orgStoreB.GetAsync("org1"))!.DisplayName);

        // env A's data is unaffected.
        Assert.Equal("Acme", (await orgStoreA.GetAsync("org1"))!.DisplayName);
    }

    [Fact]
    public async Task Two_table_prefixes_do_not_see_each_others_rows()
    {
        var p1 = Prefix();
        var p2 = Prefix();
        var store1 = NewOrgStore(p1);
        var store2 = NewOrgStore(p2);

        await store1.UpsertAsync(Org("org1", "acme"));

        Assert.Null(await store2.GetAsync("org1"));
        Assert.Empty(await store2.ListAsync());
    }

    // ── change-writer capture ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Organization_store_logs_upsert_and_delete_for_both_tables()
    {
        var p = Prefix();
        var log = T(p, "Tombstones");
        var store = NewOrgStore(p, changeWriter: new TableChangeWriter(log));

        await store.UpsertAsync(Org("org1", "acme"));

        Assert.Single(await ChangeRows(log, "Organizations", "U"));
        Assert.Single(await ChangeRows(log, "OrganizationSlugs", "U"));

        await store.DeleteAsync("org1");

        Assert.Single(await ChangeRows(log, "Organizations", "D"));
        Assert.Single(await ChangeRows(log, "OrganizationSlugs", "D"));
    }

    [Fact]
    public async Task Membership_delete_repairs_an_orphaned_reverse_row_and_tombstones_only_it()
    {
        // F18: an orphan — only the user-partitioned (reverse) row present, e.g. from a half-completed
        // upsert or an out-of-band repair — must still have its delete attempted. No early return just
        // because the forward row is already missing. R9: the forward row was never there, so it gets
        // neither a delete attempt nor a tombstone — only the row that actually existed does.
        var p = Prefix();
        var log = T(p, "Tombstones");
        var membersTable = T(p, "OrganizationMembers");
        var userMembershipsTable = T(p, "UserMemberships");
        var store = new TableOrganizationMembershipStore(
            membersTable, userMembershipsTable, EnvPartitioner.Live, new TableChangeWriter(log));

        var membership = Membership("org1", "user1");
        var orphanRow = OrganizationMembershipEntity.FromModelForUser(membership);
        orphanRow.PartitionKey = EnvPartitioner.Live.PK(orphanRow.PartitionKey);
        await userMembershipsTable.UpsertEntityAsync(orphanRow, TableUpdateMode.Replace);

        // The forward row genuinely does not exist.
        Assert.Null(await store.GetAsync("org1", "user1"));

        await store.DeleteAsync("org1", "user1");

        // The orphaned reverse row is gone.
        Assert.Empty(await store.ListByUserAsync("user1"));
        // Only the row that actually existed is tombstoned.
        Assert.Empty(await ChangeRows(log, "OrganizationMembers", "D"));
        Assert.Single(await ChangeRows(log, "UserMemberships", "D"));
    }

    [Fact]
    public async Task Membership_delete_of_a_nonexistent_membership_writes_no_tombstones()
    {
        // R9: neither row ever existed, so DeleteAsync must write no tombstone for either — a
        // tombstone means "this key was deleted", not "a delete was requested".
        var p = Prefix();
        var log = T(p, "Tombstones");
        var store = NewMembershipStore(p, changeWriter: new TableChangeWriter(log));

        await store.DeleteAsync("org1", "user1"); // must not throw

        Assert.Empty(await ChangeRows(log, "OrganizationMembers", "D"));
        Assert.Empty(await ChangeRows(log, "UserMemberships", "D"));
    }

    [Fact]
    public async Task Membership_store_logs_upsert_and_delete_for_both_tables()
    {
        var p = Prefix();
        var log = T(p, "Tombstones");
        var store = NewMembershipStore(p, changeWriter: new TableChangeWriter(log));

        await store.UpsertAsync(Membership("org1", "user1"));

        Assert.Single(await ChangeRows(log, "OrganizationMembers", "U"));
        Assert.Single(await ChangeRows(log, "UserMemberships", "U"));

        await store.DeleteAsync("org1", "user1");

        Assert.Single(await ChangeRows(log, "OrganizationMembers", "D"));
        Assert.Single(await ChangeRows(log, "UserMemberships", "D"));
    }
}
