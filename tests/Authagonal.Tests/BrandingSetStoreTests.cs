using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.Backup;
using Authagonal.AzureProvider.Entities;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Authagonal.Tests;

/// <summary>What every <see cref="IBrandingSetStore"/> and client store has to do with branding sets.</summary>
internal static class BrandingSetStoreContract
{
    public static async Task RoundTripsAsync(IBrandingSetStore store)
    {
        var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        const string document = """{"appName":"Reader","showRegistration":false,"welcomeTitle":{"fr":"Bienvenue"}}""";

        Assert.Null(await store.GetAsync("reader"));
        Assert.True(await store.CreateAsync(new BrandingSet { Name = "reader", BrandingJson = document, CreatedAt = at, UpdatedAt = at }));
        await store.CreateAsync(new BrandingSet { Name = "Reader", BrandingJson = "{}", CreatedAt = at, UpdatedAt = at });

        // A second create of a name leaves the set that is there.
        Assert.False(await store.CreateAsync(new BrandingSet { Name = "reader", BrandingJson = "{}", CreatedAt = at.AddHours(1), UpdatedAt = at.AddHours(1) }));

        var read = (await store.GetAsync("reader"))!;
        Assert.Equal(("reader", document, at, at), (read.Name, read.BrandingJson, read.CreatedAt, read.UpdatedAt));
        Assert.Equal("{}", (await store.GetAsync("Reader"))!.BrandingJson);
        Assert.Null(await store.GetAsync("READER"));
        Assert.Null(await store.GetAsync("a/b"));
        Assert.Equal(["Reader", "reader"], (await store.ListAsync()).Select(s => s.Name).Order(StringComparer.Ordinal));

        await store.UpdateAsync(new BrandingSet { Name = "reader", BrandingJson = "{}", CreatedAt = at, UpdatedAt = at.AddHours(1) });
        read = (await store.GetAsync("reader"))!;
        Assert.Equal(("{}", at, at.AddHours(1)), (read.BrandingJson, read.CreatedAt, read.UpdatedAt));

        await store.DeleteAsync("reader");
        await store.DeleteAsync("reader");
        Assert.Null(await store.GetAsync("reader"));
        Assert.NotNull(await store.GetAsync("Reader"));
    }

    public static async Task ClientKeepsItsSetAsync(IClientStore store)
    {
        var client = new OAuthClient { ClientId = "branded", ClientName = "Branded", BrandingSet = "reader" };
        await store.UpsertAsync(client);
        Assert.Equal("reader", (await store.GetAsync("branded"))!.BrandingSet);

        client.BrandingSet = null;
        await store.UpsertAsync(client);
        Assert.Null((await store.GetAsync("branded"))!.BrandingSet);
    }
}

[Collection("Azurite")]
public sealed class TableBrandingSetStoreTests(AzuriteFixture azurite)
{
    private static readonly EnvPartitioner Live = new("live");

    private async Task<TableClient> T(string name)
    {
        var table = new TableServiceClient(azurite.ConnectionString).GetTableClient($"{name}{Guid.NewGuid():N}");
        await table.CreateIfNotExistsAsync();
        return table;
    }

    [Fact]
    public async Task ServerRegistersTheStore_AndSeedsSetsBeforeClients()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:Issuer"] = "https://wiring.test",
                ["Storage:ConnectionString"] = azurite.ConnectionString,
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddAuthagonal(configuration);

        var seeders = services.Where(d => d.ServiceType == typeof(IHostedService) && !d.IsKeyedService)
            .Select(d => d.ImplementationType).ToList();
        Assert.InRange(seeders.IndexOf(typeof(BrandingSetSeedService)), 0, seeders.IndexOf(typeof(ClientSeedService)) - 1);
        await using var provider = services.BuildServiceProvider();
        Assert.IsType<TableBrandingSetStore>(provider.GetRequiredService<IBrandingSetStore>());
    }

    [Fact]
    public async Task BrandingSets_RoundTrip() =>
        await BrandingSetStoreContract.RoundTripsAsync(new TableBrandingSetStore(await T("BrandingSets"), Live));

    [Fact]
    public async Task ClientStore_KeepsTheSet() =>
        await BrandingSetStoreContract.ClientKeepsItsSetAsync(new TableClientStore(await T("Clients"), Live));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrandingSets_ASetDeletedAndMadeAgain_IsThereAfterRestoringTheIncremental(bool madeByUpdate)
    {
        var prefix = $"br{Guid.NewGuid():N}";
        var service = new TableServiceClient(azurite.ConnectionString);
        TableClient Table(string name)
        {
            var table = service.GetTableClient($"{prefix}{name}");
            table.CreateIfNotExists();
            return table;
        }
        var store = new TableBrandingSetStore(Table("BrandingSets"), Live, new TableChangeWriter(Table("Tombstones")));
        var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var set = new BrandingSet { Name = "reader", BrandingJson = "{}", CreatedAt = at, UpdatedAt = at };
        await store.CreateAsync(set);

        var dir = Path.Combine(Path.GetTempPath(), prefix);
        try
        {
            var target = new FileSystemBackupTarget(dir);
            var full = await new BackupService(service, target,
                new BackupOptions { TablePrefix = prefix, Gzip = false }).RunAsync();

            await store.DeleteAsync("reader");
            if (madeByUpdate) await store.UpdateAsync(set);
            else Assert.True(await store.CreateAsync(set));
            var incremental = await new BackupService(service, target,
                new BackupOptions { TablePrefix = prefix, Incremental = true, Gzip = false, WatermarkSkewMargin = TimeSpan.Zero })
                .RunAsync();

            var restored = $"brr{Guid.NewGuid():N}";
            var restore = new RestoreService(service, new FileSystemBackupSource(dir),
                new RestoreOptions { TablePrefix = restored, AllowUnauthenticatedManifest = true });
            await restore.RunAsync(full.BackupId);
            await restore.RunAsync(incremental.BackupId);

            Assert.NotNull(await new TableBrandingSetStore(service.GetTableClient($"{restored}BrandingSets"), Live).GetAsync("reader"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ClientStore_ARowStoredBeforeTheColumnExistedReadsNoSet()
    {
        var table = await T("Clients");
        var store = new TableClientStore(table, Live);
        await store.UpsertAsync(new OAuthClient { ClientId = "old", ClientName = "Old", BrandingSet = "reader" });

        var row = (await table.QueryAsync<TableEntity>(e => e.RowKey != "").FirstAsync(e => e.ContainsKey(nameof(ClientEntity.BrandingSet))));
        row.Remove(nameof(ClientEntity.BrandingSet));
        await table.UpsertEntityAsync(row, TableUpdateMode.Replace);

        Assert.Null((await store.GetAsync("old"))!.BrandingSet);
    }
}

[Collection("Dynamo")]
public sealed class DynamoBrandingSetStoreTests(DynamoFixture dynamo)
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();

    private async Task<DynamoTable> T(string name)
    {
        var unique = $"{name}{Guid.NewGuid():N}";
        await DynamoTableProvisioner.EnsureTableAsync(_db, unique);
        return new DynamoTable(_db, unique);
    }

    [Fact]
    public async Task BrandingSets_RoundTrip() =>
        await BrandingSetStoreContract.RoundTripsAsync(new DynamoBrandingSetStore(await T("BrandingSets"), EnvPartitioner.Live));

    [Fact]
    public async Task ClientStore_KeepsTheSet() =>
        await BrandingSetStoreContract.ClientKeepsItsSetAsync(new DynamoClientStore(await T("Clients"), EnvPartitioner.Live));

    [Fact]
    public async Task AHostWithNoSets_NeedsNoTable_AndTheFirstSetCreatesIt()
    {
        const string name = "BrandingSets";
        async Task<bool> Exists() => (await _db.ListTablesAsync()).TableNames.Contains(name);
        if (await Exists()) await _db.DeleteTableAsync(name);
        try
        {
            var services = new ServiceCollection();
            Authagonal.AwsProvider.ServiceCollectionExtensions.AddDynamoStorage(
                services, new MayNotMakeTheTable((AmazonDynamoDBConfig)_db.Config, name));
            await using var provider = services.BuildServiceProvider();
            var store = provider.GetRequiredService<IBrandingSetStore>();

            Assert.Null(await store.GetAsync("reader"));
            Assert.Empty(await store.ListAsync());
            await store.DeleteAsync("reader");
            Assert.False(await Exists(), "table exists on a host with no sets");

            var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
            var set = new BrandingSet { Name = "reader", BrandingJson = "{}", CreatedAt = at, UpdatedAt = at };
            Assert.True(await new DynamoBrandingSetStore(new DynamoTable(_db, name), EnvPartitioner.Live).CreateAsync(set));
            Assert.True(await Exists(), "table missing after the first set");
            Assert.NotNull(await store.GetAsync("reader"));
        }
        finally
        {
            if (await Exists()) await _db.DeleteTableAsync(name);
        }
    }

    [Fact]
    public async Task AHostThatMayNotMakeTheOwedTable_Starts_AndOwesNothing()
    {
        const string name = "OwedCompensations";
        async Task<bool> Exists() => (await _db.ListTablesAsync()).TableNames.Contains(name);
        if (await Exists()) await _db.DeleteTableAsync(name);
        try
        {
            var services = new ServiceCollection();
            Authagonal.AwsProvider.ServiceCollectionExtensions.AddDynamoStorage(
                services, new MayNotMakeTheTable((AmazonDynamoDBConfig)_db.Config, name));
            await using var provider = services.BuildServiceProvider();
            var store = provider.GetRequiredService<IOwedCompensationStore>();
            var debt = new OwedCompensation
            {
                UserId = "user-1", AppId = "app1", TransactionId = "txn-1",
                OwedSince = DateTimeOffset.UtcNow, NextAttemptAt = DateTimeOffset.UtcNow,
            };

            Assert.Empty(await store.ListAsync());
            Assert.Null(await store.GetAsync("user-1", "app1"));
            await store.RemoveAsync("user-1", "app1");
            Assert.False(await store.RemoveIfUnchangedAsync(debt));
            Assert.False(await store.ReplaceIfUnchangedAsync(debt, debt));
            Assert.False(await Exists(), "table exists on a host that has owed nothing");

            var allowed = new DynamoOwedCompensationStore(new DynamoTable(_db, name), EnvPartitioner.Live);
            await allowed.RecordAsync(debt);
            Assert.True(await Exists(), "table missing after the first debt");
            Assert.Single(await store.ListAsync());
        }
        finally
        {
            if (await Exists()) await _db.DeleteTableAsync(name);
        }
    }

    /// <summary>A client whose credentials may neither create nor describe one table.</summary>
    private sealed class MayNotMakeTheTable(AmazonDynamoDBConfig config, string denied)
        : AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"), config)
    {
        public override Task<DescribeTableResponse> DescribeTableAsync(string tableName, CancellationToken cancellationToken = default) =>
            tableName == denied
                ? throw new AmazonDynamoDBException($"not authorized to describe {tableName}")
                : base.DescribeTableAsync(tableName, cancellationToken);

        public override Task<CreateTableResponse> CreateTableAsync(CreateTableRequest request, CancellationToken cancellationToken = default) =>
            request.TableName == denied
                ? throw new AmazonDynamoDBException($"not authorized to create {request.TableName}")
                : base.CreateTableAsync(request, cancellationToken);
    }
}

public abstract class SqlBrandingSetStoreTestsBase : IAsyncLifetime
{
    private SqlDataSource _source = null!;

    protected abstract SqlDataSource CreateSource();

    public Task InitializeAsync()
    {
        _source = CreateSource();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _source.DisposeAsync();

    private async Task<SqlTable> T(string name)
    {
        var unique = $"{name}{Guid.NewGuid():N}";
        await _source.EnsureTableAsync(unique);
        return new SqlTable(_source, unique);
    }

    [Fact]
    public async Task BrandingSets_RoundTrip() =>
        await BrandingSetStoreContract.RoundTripsAsync(new SqlBrandingSetStore(await T("BrandingSets"), EnvPartitioner.Live));

    [Fact]
    public async Task ClientStore_KeepsTheSet() =>
        await BrandingSetStoreContract.ClientKeepsItsSetAsync(new SqlClientStore(await T("Clients"), EnvPartitioner.Live));
}

public sealed class SqliteBrandingSetStoreTests : SqlBrandingSetStoreTestsBase
{
    protected override SqlDataSource CreateSource() => SqlTestSource.Sqlite();
}

[Collection("Postgres")]
public sealed class PostgresBrandingSetStoreTests(PostgresFixture postgres) : SqlBrandingSetStoreTestsBase
{
    protected override SqlDataSource CreateSource() => SqlTestSource.Postgres(postgres.ConnectionString);
}
