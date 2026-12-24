using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Entities;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// <c>RemoveLoginAsync</c> takes the sign-in link away only when it names the user being unlinked.
/// </summary>
public abstract class UserLoginRemovalTests
{
    protected const string Provider = "saml";
    protected const string Subject = "nameid@corp.test";

    protected abstract Task<IUserStore> StoreAsync(
        IFieldCipher? cipher, IIndexTokenizer? tokenizer, IChangeWriter? changes);

    /// <summary>Every login row as "pk|sk|userId".</summary>
    protected abstract Task<List<string>> LoginRowsAsync();

    private Task<IUserStore> StoreAsync(bool secured, IChangeWriter? changes = null, IFieldCipher? cipher = null)
        => StoreAsync(secured ? cipher ?? new GatedCipher() : null, secured ? new GatedTokenizer() : null, changes);

    protected static ExternalLoginInfo Login(string userId) => new()
    {
        UserId = userId, Provider = Provider, ProviderKey = Subject, DisplayName = "Corp SSO",
    };

    private static List<string> Forward(IEnumerable<string> rows)
        => rows.Where(r => r.Contains("|lookup|")).Order().ToList();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALinkHeldByAnotherUser_IsLeftToThem(bool secured)
    {
        var owner = await StoreAsync(secured);
        await owner.AddLoginAsync(Login("b"));
        var before = (await LoginRowsAsync()).Order().ToList();
        var changes = new RecordingChanges();
        var other = await StoreAsync(secured, changes, new SealedCipher());

        await other.RemoveLoginAsync("a", Provider, Subject);

        Assert.Equal("b", (await owner.FindLoginAsync(Provider, Subject))?.UserId);
        Assert.Equal(before, (await LoginRowsAsync()).Order());
        Assert.Empty(changes.Forward);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTheDeleteCannotBeRecorded_TheLinkStaysForARetry(bool secured)
    {
        await (await StoreAsync(secured)).AddLoginAsync(Login("a"));
        var forward = Assert.Single(Forward(await LoginRowsAsync()));
        var changes = new RecordingChanges { OnForwardDelete = () => throw new IOException("injected") };
        var store = await StoreAsync(secured, changes, new SealedCipher());

        await Assert.ThrowsAsync<IOException>(() => store.RemoveLoginAsync("a", Provider, Subject));
        Assert.Equal([forward], Forward(await LoginRowsAsync()));

        await store.RemoveLoginAsync("a", Provider, Subject);

        Assert.Empty(await LoginRowsAsync());
        Assert.False(Assert.Single(changes.Forward).Upsert);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALinkRepointedAsItsDeleteIsRecorded_StaysAndIsLastRecordedAsAnUpsert(bool secured)
    {
        var direct = await StoreAsync(secured);
        await direct.AddLoginAsync(Login("a"));
        var changes = new RecordingChanges { OnForwardDelete = () => direct.AddLoginAsync(Login("b")) };
        var store = await StoreAsync(secured, changes, new SealedCipher());

        await store.RemoveLoginAsync("a", Provider, Subject);

        Assert.Equal("b", (await direct.FindLoginAsync(Provider, Subject))?.UserId);
        Assert.True(changes.Forward.Last().Upsert);
        Assert.Single(changes.Forward.Select(r => r.PartitionKey).Distinct());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALinkSinceRepointed_LosesOnlyTheListEntry(bool secured)
    {
        var store = await StoreAsync(secured);
        await store.AddLoginAsync(Login("a"));
        await store.AddLoginAsync(Login("b"));

        await store.RemoveLoginAsync("a", Provider, Subject);

        Assert.Equal("b", (await store.FindLoginAsync(Provider, Subject))?.UserId);
        Assert.Empty(await store.GetLoginsAsync("a"));
        Assert.Single(await store.GetLoginsAsync("b"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheUsersOwnLink_IsRemovedAndRecorded_WithoutDecryptingIt(bool secured)
    {
        await (await StoreAsync(secured)).AddLoginAsync(Login("a"));
        var forward = Assert.Single(Forward(await LoginRowsAsync()));
        var changes = new RecordingChanges();
        var store = await StoreAsync(secured, changes, new SealedCipher());

        await store.RemoveLoginAsync("a", Provider, Subject);

        Assert.Empty(await LoginRowsAsync());
        Assert.Contains(("UserLogins", forward[..forward.IndexOf("|lookup|", StringComparison.Ordinal)], "lookup"),
            changes.Deletes);
    }

    [Fact]
    public async Task ALegacyLinkHeldByAnotherUser_IsLeftToThem()
    {
        await (await StoreAsync(secured: false)).AddLoginAsync(Login("b"));
        var before = (await LoginRowsAsync()).Order().ToList();

        await (await StoreAsync(secured: true)).RemoveLoginAsync("a", Provider, Subject);

        Assert.Equal(before, (await LoginRowsAsync()).Order());
    }

    [Fact]
    public async Task TheUsersOwnLegacyLink_IsRemoved()
    {
        await (await StoreAsync(secured: false)).AddLoginAsync(Login("a"));

        await (await StoreAsync(secured: true)).RemoveLoginAsync("a", Provider, Subject);

        Assert.Empty(await LoginRowsAsync());
    }

    /// <summary>A cipher no removal has any business calling.</summary>
    private sealed class SealedCipher : IFieldCipher
    {
        public Task<string> ProtectAsync(string plaintext, CancellationToken ct = default)
            => throw new InvalidOperationException("a removal encrypted a link");
        public Task<string> ResolveAsync(string stored, CancellationToken ct = default)
            => throw new InvalidOperationException("a removal decrypted a link");
    }

    protected sealed class RecordingChanges : IChangeWriter
    {
        private readonly List<(string Table, string PartitionKey, string RowKey, bool Upsert)> _records = [];

        public IEnumerable<(string Table, string PartitionKey, string RowKey)> Deletes
            => _records.Where(r => !r.Upsert).Select(r => (r.Table, r.PartitionKey, r.RowKey));

        /// <summary>What was recorded for sign-in links' forward rows, in order.</summary>
        public IEnumerable<(string Table, string PartitionKey, string RowKey, bool Upsert)> Forward
            => _records.Where(r => r.Table == "UserLogins" && r.RowKey == "lookup");

        /// <summary>Runs once, before the first delete of a forward row is recorded.</summary>
        public Func<Task>? OnForwardDelete { get; set; }

        public async Task WriteAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        {
            if (tableName == "UserLogins" && rowKey == "lookup" && OnForwardDelete is { } hook)
            {
                OnForwardDelete = null;
                await hook();
            }
            _records.Add((tableName, partitionKey, rowKey, false));
        }

        public Task WriteBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        {
            _records.Add((tableName, partitionKey, rowKey, true));
            return Task.CompletedTask;
        }
        public Task WriteUpsertBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
            => Task.CompletedTask;
    }
}

[Collection("Azurite")]
public sealed class TableUserLoginRemovalTests(AzuriteFixture azurite) : UserLoginRemovalTests
{
    private readonly string _prefix = $"lx{Guid.NewGuid():N}";

    private TableClient Table(string name) => AzureStores.Table(azurite.ConnectionString, _prefix + name);

    private TableUserStore Store(TableClient logins, IFieldCipher? cipher, IIndexTokenizer? tokenizer, IChangeWriter? changes)
        => new(Table("Users"), Table("Emails"), logins, Table("ExtIds"), null, null, EnvPartitioner.Live, changes,
            cipher, tokenizer);

    protected override Task<IUserStore> StoreAsync(IFieldCipher? cipher, IIndexTokenizer? tokenizer, IChangeWriter? changes)
        => Task.FromResult<IUserStore>(Store(Table("Logins"), cipher, tokenizer, changes));

    protected override async Task<List<string>> LoginRowsAsync()
    {
        var rows = new List<string>();
        await foreach (var row in Table("Logins").QueryAsync<UserLoginEntity>())
            rows.Add($"{row.PartitionKey}|{row.RowKey}|{row.UserId}");
        return rows;
    }

    [Fact]
    public async Task ALinkRepointedWhileItIsBeingRemoved_IsLeftToItsNewHolder()
    {
        var direct = Store(Table("Logins"), null, null, null);
        await direct.AddLoginAsync(Login("a"));
        var beforeDelete = new BeforeFirstDelete
        {
            Run = () => direct.AddLoginAsync(Login("b")),
        };
        var options = new TableClientOptions();
        options.AddPolicy(beforeDelete, HttpPipelinePosition.PerCall);
        var logins = new TableServiceClient(azurite.ConnectionString, options).GetTableClient(_prefix + "Logins");

        await Store(logins, null, null, null).RemoveLoginAsync("a", Provider, Subject);

        Assert.Equal("b", (await direct.FindLoginAsync(Provider, Subject))?.UserId);
        Assert.Empty(await direct.GetLoginsAsync("a"));
    }

    [Fact]
    public async Task ALinkRepointedUnderTheLastAttempt_IsLastRecordedAsAnUpsert()
    {
        var direct = Store(Table("Logins"), null, null, null);
        await direct.AddLoginAsync(Login("a"));
        var changes = new RecordingChanges();
        var attempts = 0;
        // Every attempt's delete is refused; the last one because the link has moved to another user.
        async Task Rewrite()
        {
            await direct.AddLoginAsync(Login(++attempts < 25 ? "a" : "b"));
            changes.OnForwardDelete = Rewrite;
        }
        changes.OnForwardDelete = Rewrite;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Store(Table("Logins"), null, null, changes).RemoveLoginAsync("a", Provider, Subject));

        Assert.Equal("b", (await direct.FindLoginAsync(Provider, Subject))?.UserId);
        Assert.True(changes.Forward.Last().Upsert);
    }

    private sealed class BeforeFirstDelete : HttpPipelinePolicy
    {
        public Func<Task>? Run { get; set; }

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            if (message.Request.Method == RequestMethod.Delete && Run is { } meanwhile)
            {
                Run = null;
                await meanwhile();
            }
            await ProcessNextAsync(message, pipeline);
        }

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
            => throw new NotSupportedException();
    }
}

[Collection("Dynamo")]
public sealed class DynamoUserLoginRemovalTests(DynamoFixture dynamo) : UserLoginRemovalTests
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"lx{Guid.NewGuid():N}";

    private async Task<DynamoTable> TableAsync(string name)
    {
        await DynamoTableProvisioner.EnsureTableAsync(_db, _prefix + name);
        return new DynamoTable(_db, _prefix + name);
    }

    protected override async Task<IUserStore> StoreAsync(
        IFieldCipher? cipher, IIndexTokenizer? tokenizer, IChangeWriter? changes)
        => new DynamoUserStore(await TableAsync("Users"), await TableAsync("Emails"), await TableAsync("Logins"),
            await TableAsync("ExtIds"), null, null, EnvPartitioner.Live, changes, fieldCipher: cipher,
            indexTokenizer: tokenizer);

    protected override async Task<List<string>> LoginRowsAsync()
    {
        var rows = new List<string>();
        await foreach (var item in (await TableAsync("Logins")).ScanAsync())
            rows.Add($"{item["pk"].S}|{item["sk"].S}|{item["userId"].S}");
        return rows;
    }
}

public sealed class SqlUserLoginRemovalTests : UserLoginRemovalTests, IAsyncLifetime
{
    private SqlDataSource _source = null!;
    public Task InitializeAsync() { _source = SqlTestSource.Sqlite(); return Task.CompletedTask; }
    public async Task DisposeAsync() => await _source.DisposeAsync();

    private async Task<SqlTable> TableAsync(string name)
    {
        await _source.EnsureTableAsync(name);
        return new SqlTable(_source, name);
    }

    protected override async Task<IUserStore> StoreAsync(
        IFieldCipher? cipher, IIndexTokenizer? tokenizer, IChangeWriter? changes)
        => new SqlUserStore(await TableAsync("Users"), await TableAsync("UserEmails"), await TableAsync("UserLogins"),
            await TableAsync("UserExternalIds"), null, null, EnvPartitioner.Live, changes,
            fieldCipher: cipher, indexTokenizer: tokenizer);

    protected override async Task<List<string>> LoginRowsAsync()
    {
        var page = await (await TableAsync("UserLogins")).ScanPageAsync(new SqlKeyFilter(), null, 1000);
        return page.Rows.Select(r => $"{r.Pk}|{r.Sk}|{r.GetStr("userId")}").ToList();
    }
}
