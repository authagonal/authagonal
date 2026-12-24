using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// A group's large unconfirmed change is kept in rows of its own, written before the row that names them.
/// None of them outlives a refused write, the next good write or the group.
/// </summary>
public abstract class GroupMarkRowScenarios
{
    private Func<Task>? _beforeGroupWrite;

    /// <summary>A store over the same tables each call. A hooked one runs what the test queued, once, before
    /// the next write of a group's own row, its mark rows having been written by then.</summary>
    protected abstract Task<IScimGroupStore> StoreAsync(bool hooked = false);

    /// <summary>A display name past what one group can hold.</summary>
    protected abstract string TooLong { get; }

    /// <summary>The names of the mark rows there are for a group.</summary>
    protected abstract Task<List<string>> MarkRowsAsync(string groupId);

    /// <summary>A mark row nothing names, as a refused write of an earlier version left one.</summary>
    protected abstract Task PlantMarkRowAsync(string groupId);

    protected async Task BeforeGroupWriteAsync()
    {
        if (Interlocked.Exchange(ref _beforeGroupWrite, null) is { } queued)
            await queued();
    }

    private static ScimGroup Group() => new()
    {
        Id = Guid.NewGuid().ToString("N"), DisplayName = "staff", OrganizationId = "scim-client",
        CreatedAt = DateTimeOffset.UtcNow,
    };

    // Past the 16,000 characters a group's own row carries.
    private static ScimGroupUnconfirmed LargeChange() => new()
    {
        Changes =
        [
            new()
            {
                At = DateTimeOffset.UtcNow,
                AddedUserIds = [.. Enumerable.Range(0, 1_000).Select(_ => Guid.NewGuid().ToString("N"))],
            },
        ],
    };

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("tryUpdate")]
    public async Task AWriteRefusedAsTooLarge_LeavesNoMarkRow(string write)
    {
        var store = await StoreAsync();
        var group = Group();
        if (write != "create")
        {
            await store.CreateAsync(group);
            group = (await store.GetAsync(group.Id))!;
        }
        group.DisplayName = TooLong;
        group.Unconfirmed = LargeChange();

        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<StoreItemTooLargeException>(() => write switch
            {
                "create" => store.CreateAsync(group),
                "update" => store.UpdateAsync(group),
                _ => store.TryUpdateAsync(group),
            });
        }

        Assert.Empty(await MarkRowsAsync(group.Id));
    }

    [Theory]
    [InlineData("update")]
    [InlineData("tryUpdate")]
    [InlineData("delete")]
    public async Task RowsLeftBehind_GoWithTheNextGoodWriteOrTheDelete(string write)
    {
        var store = await StoreAsync();
        var group = Group();
        await store.CreateAsync(group);
        await PlantMarkRowAsync(group.Id);
        group = (await store.GetAsync(group.Id))!;

        if (write == "update")
            await store.UpdateAsync(group);
        else if (write == "tryUpdate")
            Assert.True(await store.TryUpdateAsync(group));
        else
            await store.DeleteAsync(group.Id);

        Assert.Empty(await MarkRowsAsync(group.Id));
    }

    [Fact]
    public async Task AGoodWrite_KeepsTheRowsItNames()
    {
        var store = await StoreAsync();
        var group = Group();
        await store.CreateAsync(group);
        group = (await store.GetAsync(group.Id))!;
        var mark = LargeChange();
        group.Unconfirmed = mark;
        await PlantMarkRowAsync(group.Id);

        Assert.True(await store.TryUpdateAsync(group));

        Assert.Equal(mark.AddedUserIds, (await store.GetAsync(group.Id))!.Unconfirmed!.AddedUserIds);
        Assert.Single(await MarkRowsAsync(group.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteUnderWayWhileAnotherLands_NeverNamesRowsThatAreGone(bool conditional)
    {
        var plain = await StoreAsync();
        var group = Group();
        await plain.CreateAsync(group);
        var store = await StoreAsync(hooked: true);
        var read = (await store.GetAsync(group.Id))!;
        var mine = LargeChange();
        read.Unconfirmed = mine;
        _beforeGroupWrite = async () =>
        {
            var theirs = (await plain.GetAsync(group.Id))!;
            theirs.Unconfirmed = LargeChange();
            Assert.True(await plain.TryUpdateAsync(theirs));
        };

        if (conditional)
            Assert.False(await store.TryUpdateAsync(read));
        else
            await store.UpdateAsync(read);

        Assert.Null(_beforeGroupWrite);
        var stored = (await plain.GetAsync(group.Id))!.Unconfirmed!;
        if (!conditional)
            Assert.Equal(mine.AddedUserIds, stored.AddedUserIds);
        Assert.Equal(1_000, stored.AddedUserIds.Count);
        Assert.Single(await MarkRowsAsync(group.Id));
    }
}

[Collection("Dynamo")]
public sealed class DynamoGroupMarkRowTests(DynamoFixture dynamo) : GroupMarkRowScenarios
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"gm{Guid.NewGuid():N}"[..16];

    protected override string TooLong => new('d', 500_000);

    protected override async Task<IScimGroupStore> StoreAsync(bool hooked = false)
    {
        async Task<DynamoTable> T(string name, IAmazonDynamoDB? db = null)
        {
            await DynamoTableProvisioner.EnsureTableAsync(_db, $"{_prefix}{name}");
            return new DynamoTable(db ?? _db, $"{_prefix}{name}");
        }

        var groups = await T("Groups", hooked ? new HookedClient(_db.Config.ServiceURL, BeforeGroupWriteAsync) : null);
        return new DynamoScimGroupStore(groups, await T("ExtIds"), EnvPartitioner.Live);
    }

    protected override async Task<List<string>> MarkRowsAsync(string groupId)
    {
        var response = await _db.QueryAsync(new QueryRequest
        {
            TableName = _prefix + "Groups",
            KeyConditionExpression = "pk = :pk AND begins_with(sk, :mark)",
            ExpressionAttributeValues = new()
            {
                [":pk"] = new() { S = groupId },
                [":mark"] = new() { S = "mark|" },
            },
            ConsistentRead = true,
        });
        return (response.Items ?? []).Select(i => i["sk"].S).ToList();
    }

    protected override async Task PlantMarkRowAsync(string groupId)
        => await _db.PutItemAsync(new PutItemRequest
        {
            TableName = _prefix + "Groups",
            Item = new()
            {
                ["pk"] = new() { S = groupId },
                ["sk"] = new() { S = $"mark|{Guid.NewGuid():N}|0" },
                ["data"] = new() { S = "{}" },
            },
        });

    private sealed class HookedClient(string serviceUrl, Func<Task> beforeWrite)
        : AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"),
            new AmazonDynamoDBConfig { ServiceURL = serviceUrl })
    {
        public override async Task<PutItemResponse> PutItemAsync(
            PutItemRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Item["sk"].S == "group") await beforeWrite();
            return await base.PutItemAsync(request, cancellationToken);
        }
    }
}

[Collection("Azurite")]
public sealed class AzureGroupMarkRowTests(AzuriteFixture azurite) : GroupMarkRowScenarios
{
    private readonly string _prefix = $"gm{Guid.NewGuid():N}"[..16];

    protected override string TooLong => new('d', 40_000);

    private TableClient Groups => AzureStores.Table(azurite.ConnectionString, _prefix + "Groups");

    protected override Task<IScimGroupStore> StoreAsync(bool hooked = false)
    {
        var groups = Groups;
        if (hooked) groups = new HookedTable(azurite.ConnectionString, _prefix + "Groups", BeforeGroupWriteAsync);
        return Task.FromResult<IScimGroupStore>(new TableScimGroupStore(
            groups, AzureStores.Table(azurite.ConnectionString, _prefix + "ExtIds"), EnvPartitioner.Live));
    }

    protected override async Task<List<string>> MarkRowsAsync(string groupId)
    {
        var rows = new List<string>();
        await foreach (var row in Groups.QueryAsync<TableEntity>(e => e.PartitionKey == groupId))
            if (row.RowKey.StartsWith("mark|", StringComparison.Ordinal))
                rows.Add(row.RowKey);
        return rows;
    }

    protected override async Task PlantMarkRowAsync(string groupId)
        => await Groups.AddEntityAsync(new TableEntity(groupId, $"mark|{Guid.NewGuid():N}|0"));

    private sealed class HookedTable(string connectionString, string name, Func<Task> beforeWrite)
        : TableClient(connectionString, name)
    {
        public override async Task<Response> UpsertEntityAsync<T>(
            T entity, TableUpdateMode mode = TableUpdateMode.Merge, CancellationToken cancellationToken = default)
        {
            if (entity.RowKey == "group") await beforeWrite();
            return await base.UpsertEntityAsync(entity, mode, cancellationToken);
        }

        public override async Task<Response> UpdateEntityAsync<T>(
            T entity, ETag ifMatch, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default)
        {
            if (entity.RowKey == "group") await beforeWrite();
            return await base.UpdateEntityAsync(entity, ifMatch, mode, cancellationToken);
        }
    }
}
