using System.Text.Json;
using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Entities;
using Authagonal.AzureProvider.Stores;
using Authagonal.Backup;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Data.Tables;
using Xunit.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// A SCIM group's member list on Azure Table Storage, where one string property holds 64 KiB and one entity
/// 1 MiB. Azurite enforces the property limit as the service does. It measures an entity by the size of the
/// request body, and only when an entity is replaced or merged, not inserted, so its ceilings are higher than
/// the service's.
/// </summary>
[Collection("Azurite")]
public sealed class ScimGroupMemberSizeTests(AzuriteFixture azurite, ITestOutputHelper output)
{
    private readonly TableServiceClient _svc = new(azurite.ConnectionString);

    private sealed record Tables(TableClient Groups, TableClient ExternalIds, string Prefix)
    {
        public TableScimGroupStore Store(EnvPartitioner? partitioner = null)
            => new(Groups, ExternalIds, partitioner ?? EnvPartitioner.Live);

        public async Task<TableEntity> RowAsync(string groupId)
            => (await Groups.GetEntityAsync<TableEntity>(groupId, ScimGroupEntity.GroupRowKey)).Value;
    }

    private async Task<Tables> NewTablesAsync()
    {
        var prefix = $"sg{Guid.NewGuid():N}"[..20];
        var groups = _svc.GetTableClient(prefix + "ScimGroups");
        var externalIds = _svc.GetTableClient(prefix + "ScimGroupExternalIds");
        await groups.CreateIfNotExistsAsync();
        await externalIds.CreateIfNotExistsAsync();
        return new Tables(groups, externalIds, prefix);
    }

    // 32 hex characters, as Guid.NewGuid().ToString("N") makes a SCIM user's id.
    private static List<string> Ids(int count)
        => Enumerable.Range(0, count).Select(_ => Guid.NewGuid().ToString("N")).ToList();

    private static ScimGroup Group(List<string> members, string? externalId = null) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        DisplayName = "big",
        ExternalId = externalId,
        OrganizationId = "client",
        MemberUserIds = members,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static List<string> ChunkNames(TableEntity row)
        => [.. row.Keys.Where(k => k.StartsWith("MemberUserIdsJson", StringComparison.Ordinal)
            && k != "MemberUserIdsJsonParts").Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData(936)]
    [InlineData(937)]
    [InlineData(1_100)]
    [InlineData(5_000)]
    [InlineData(10_000)]
    public async Task A_group_of_many_members_round_trips_in_one_row(int n)
    {
        var tables = await NewTablesAsync();
        var store = tables.Store();

        var ids = Ids(n);
        var group = Group(ids);
        var json = ScimGroupEntity.FromModel(group).MemberUserIdsJson!;
        output.WriteLine($"n={n} MemberUserIdsJson chars={json.Length} (limit 32768 chars per property)");

        await store.CreateAsync(group);

        var back = await store.GetAsync(group.Id);
        Assert.NotNull(back);
        Assert.Equal(ids, back!.MemberUserIds);

        // Still one row, and no column over the limit.
        var rows = new List<TableEntity>();
        await foreach (var row in tables.Groups.QueryAsync<TableEntity>()) rows.Add(row);
        var only = Assert.Single(rows);
        Assert.All(ChunkNames(only), name => Assert.InRange(only.GetString(name).Length, 1, 32 * 1024));
    }

    [Fact]
    public async Task Cuts_through_escapes_and_surrogate_pairs_survive_the_round_trip()
    {
        var tables = await NewTablesAsync();
        // Quotes, backslashes and characters outside the basic plane, at varying offsets from each cut.
        var ids = Enumerable.Range(0, 10_000)
            .Select(i => $"{new string('x', i % 7)}\"\\😀é]{i:D36}")
            .ToList();
        var group = Group(ids);

        await tables.Store().CreateAsync(group);

        var row = await tables.RowAsync(group.Id);
        Assert.True(ChunkNames(row).Count > 2);
        Assert.All(ChunkNames(row), name => Assert.True(row.GetString(name).All(char.IsAscii)));
        Assert.Equal(ids, (await tables.Store().GetAsync(group.Id))!.MemberUserIds);
    }

    [Fact]
    public async Task Ten_thousand_36_character_ids_round_trip()
    {
        var tables = await NewTablesAsync();
        var ids = Enumerable.Range(0, 10_000).Select(_ => Guid.NewGuid().ToString("D")).ToList();
        var group = Group(ids);

        await tables.Store().CreateAsync(group);
        // A replace is where Azurite checks the size of the entity.
        await tables.Store().UpdateAsync(group);

        Assert.Equal(ids, (await tables.Store().GetAsync(group.Id))!.MemberUserIds);
    }

    [Theory]
    [InlineData("live")]
    [InlineData("sandbox")]
    public async Task Every_read_and_the_delete_see_the_whole_list(string env)
    {
        var tables = await NewTablesAsync();
        var partitioner = env == "live" ? EnvPartitioner.Live : new EnvPartitioner(env);
        var store = tables.Store(partitioner);
        var ids = Ids(3_000);
        var group = Group(ids, externalId: "all-staff");
        await store.CreateAsync(group);

        Assert.Equal(ids, (await store.GetAsync(group.Id))!.MemberUserIds);
        Assert.Equal(ids, (await store.FindByExternalIdAsync("client", "all-staff"))!.MemberUserIds);
        Assert.Equal(ids, Assert.Single(await store.GetGroupsByUserIdAsync(ids[^1])).MemberUserIds);
        Assert.Equal(ids, Assert.Single((await store.ListAsync("client", 1, 10)).Groups).MemberUserIds);

        await store.DeleteAsync(group.Id);

        Assert.Null(await store.GetAsync(group.Id));
        Assert.Null(await store.FindByExternalIdAsync("client", "all-staff"));
    }

    [Fact]
    public async Task An_update_that_shrinks_the_list_leaves_no_column_of_the_longer_one()
    {
        var tables = await NewTablesAsync();
        var store = tables.Store();
        var group = Group(Ids(5_000));
        await store.CreateAsync(group);

        foreach (var count in new[] { 2_000, 3, 4_000, 0 })
        {
            group.MemberUserIds = Ids(count);
            await store.UpdateAsync(group);

            var row = await tables.RowAsync(group.Id);
            Assert.Equal(row.GetInt32("MemberUserIdsJsonParts"), ChunkNames(row).Count);
            Assert.Equal(group.MemberUserIds, (await store.GetAsync(group.Id))!.MemberUserIds);
        }
    }

    [Theory]
    [InlineData(1_100, 0)]
    [InlineData(5_000, 2_000)]
    [InlineData(5_000, 3)]
    [InlineData(1_100, 3_000)]
    public async Task A_backup_restores_the_list_also_merged_over_a_longer_one(int backedUp, int liveAtRestore)
    {
        var tables = await NewTablesAsync();
        var store = tables.Store();
        var group = Group(Ids(backedUp));
        var ids = group.MemberUserIds.ToList();
        await store.CreateAsync(group);

        var directory = Path.Combine(Path.GetTempPath(), $"sg{Guid.NewGuid():N}");
        try
        {
            var backup = await new BackupService(_svc, new FileSystemBackupTarget(directory),
                new BackupOptions { TablePrefix = tables.Prefix, Tables = ["ScimGroups"], Gzip = false }).RunAsync();

            group.MemberUserIds = Ids(liveAtRestore);
            await store.UpdateAsync(group);

            var restored = await new RestoreService(_svc, new FileSystemBackupSource(directory),
                new RestoreOptions
                {
                    TablePrefix = tables.Prefix,
                    Tables = ["ScimGroups"],
                    Mode = RestoreMode.Merge,
                    AllowUnencrypted = true,
                    AllowUnauthenticatedManifest = true,
                }).RunAsync(backup.BackupId);

            Assert.Equal(1, restored.Tables.Values.Sum(t => t.Restored));
            Assert.Equal(ids, (await store.GetAsync(group.Id))!.MemberUserIds);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Theory]
    // The client escapes each quote as six bytes, so a member is about 45 bytes of request body, and Azurite
    // refuses a replace whose body is over 1 MiB.
    [InlineData(32_000, 3, "EntityTooLarge")]
    [InlineData(1, 40_000, "PropertyValueTooLarge")]
    public async Task A_replace_the_service_refuses_is_reported_as_too_large_and_changes_nothing(
        int members, int displayNameLength, string errorCode)
    {
        var tables = await NewTablesAsync();
        var store = tables.Store();
        var group = Group(Ids(1_100), externalId: "staff");
        await store.CreateAsync(group);
        var ids = group.MemberUserIds.ToList();
        group.MemberUserIds = Ids(members);
        group.DisplayName = new string('d', displayNameLength);
        group.ExternalId = "moved";

        var refused = await Assert.ThrowsAsync<StoreItemTooLargeException>(() => store.UpdateAsync(group));

        Assert.Equal(errorCode, Assert.IsType<RequestFailedException>(refused.InnerException).ErrorCode);
        var unchanged = (await store.GetAsync(group.Id))!;
        Assert.Equal(ids, unchanged.MemberUserIds);
        Assert.Equal("big", unchanged.DisplayName);
        Assert.NotNull(await store.FindByExternalIdAsync("client", "staff"));
        Assert.Null(await store.FindByExternalIdAsync("client", "moved"));
    }

    [Fact]
    public async Task A_create_the_service_refuses_is_reported_as_too_large_and_leaves_nothing()
    {
        var tables = await NewTablesAsync();
        var store = tables.Store();
        var group = Group([], externalId: "too-big");
        group.DisplayName = new string('d', 40_000);

        var refused = await Assert.ThrowsAsync<StoreItemTooLargeException>(() => store.CreateAsync(group));

        Assert.Equal("PropertyValueTooLarge", Assert.IsType<RequestFailedException>(refused.InnerException).ErrorCode);
        Assert.Null(await store.GetAsync(group.Id));
        Assert.Null(await store.FindByExternalIdAsync("client", "too-big"));
    }
}

/// <summary>A SCIM group is one DynamoDB item, at most 400 KB.</summary>
[Collection("Dynamo")]
public sealed class DynamoScimGroupSizeTests(DynamoFixture dynamo)
{
    [Fact]
    public async Task A_group_over_the_item_limit_is_reported_as_too_large_and_nothing_changes()
    {
        var db = dynamo.CreateClient();
        async Task<DynamoTable> TableAsync(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, name);
            return new DynamoTable(db, name);
        }
        var prefix = $"sg{Guid.NewGuid():N}"[..20];
        var store = new DynamoScimGroupStore(
            await TableAsync(prefix + "ScimGroups"), await TableAsync(prefix + "ScimGroupExternalIds"), EnvPartitioner.Live);
        ScimGroup Group(int members) => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            DisplayName = "big",
            OrganizationId = "client",
            MemberUserIds = [.. Enumerable.Range(0, members).Select(_ => Guid.NewGuid().ToString("N"))],
            CreatedAt = DateTimeOffset.UtcNow,
        };

        var oversized = Group(13_000);
        var created = await Assert.ThrowsAsync<StoreItemTooLargeException>(() => store.CreateAsync(oversized));
        Assert.IsType<AmazonDynamoDBException>(created.InnerException);
        Assert.Null(await store.GetAsync(oversized.Id));

        var group = Group(10_000);
        await store.CreateAsync(group);
        var ids = group.MemberUserIds.ToList();
        group.MemberUserIds = oversized.MemberUserIds;

        await Assert.ThrowsAsync<StoreItemTooLargeException>(() => store.UpdateAsync(group));

        Assert.Equal(ids, (await store.GetAsync(group.Id))!.MemberUserIds);
    }
}
