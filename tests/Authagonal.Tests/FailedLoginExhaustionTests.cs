using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// A store whose conditional write of a failed login loses on every attempt says that the failure was not
/// recorded, rather than answering as if it had counted it.
/// </summary>
public abstract class FailedLoginExhaustionScenarios : IAsyncLifetime
{
    /// <summary>While set, every conditional write of the failed count loses.</summary>
    protected bool Losing { get; private set; }

    /// <summary>How many writes were made to lose.</summary>
    protected int Lost;

    /// <summary>The writes the store makes before it gives up.</summary>
    protected abstract int ExpectedWrites { get; }

    protected abstract Task<IUserStore> StoreAsync();

    public Task InitializeAsync() => Task.CompletedTask;
    public virtual Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task EveryWriteLosing_ThrowsThatTheFailureWasNotRecorded()
    {
        var store = await StoreAsync();
        var user = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"), Email = "busy@example.com", NormalizedEmail = "BUSY@EXAMPLE.COM",
            FirstName = "Ada", LastName = "User", LockoutEnabled = true, CreatedAt = DateTimeOffset.UtcNow,
        };
        await store.CreateAsync(user);
        Losing = true;

        await Assert.ThrowsAsync<FailedLoginNotRecordedException>(
            () => store.RecordFailedLoginAsync(user.Id, 5, TimeSpan.FromMinutes(10)));

        Assert.Equal(ExpectedWrites, Lost);
        Assert.Equal(0, (await store.GetAsync(user.Id))!.AccessFailedCount);
    }
}

[Collection("Azurite")]
public class TableFailedLoginExhaustionTests(AzuriteFixture azurite) : FailedLoginExhaustionScenarios
{
    private readonly TableServiceClient _service = new(azurite.ConnectionString);
    private readonly string _prefix = $"fx{Guid.NewGuid():N}"[..16];

    protected override int ExpectedWrites => 50;

    protected override async Task<IUserStore> StoreAsync()
    {
        async Task<TableClient> T(string name)
        {
            var table = _service.GetTableClient(_prefix + name);
            await table.CreateIfNotExistsAsync();
            return table;
        }

        await T("Users");
        return new TableUserStore(new LosingTable(this, azurite.ConnectionString, _prefix + "Users"),
            await T("Emails"), await T("Logins"), await T("ExtIds"), await T("First"), await T("Last"),
            EnvPartitioner.Live);
    }

    private sealed class LosingTable(TableFailedLoginExhaustionTests test, string connectionString, string name)
        : TableClient(connectionString, name)
    {
        public override Task<Response> UpdateEntityAsync<T>(
            T entity, ETag ifMatch, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default)
        {
            if (!test.Losing) return base.UpdateEntityAsync(entity, ifMatch, mode, cancellationToken);
            test.Lost++;
            throw new RequestFailedException(412, "Precondition failed.");
        }
    }
}

public class SqlFailedLoginExhaustionTests : FailedLoginExhaustionScenarios
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"authagonal-fx-{Guid.NewGuid():N}.db");

    protected override int ExpectedWrites => 5;

    protected override async Task<IUserStore> StoreAsync()
    {
        var source = new SqlDataSource(new LosingDialect(this, new SqliteDialect($"Data Source={_file};Pooling=False")));
        var t = await source.EnsureTablesAsync([
            "Users", "UserEmails", "UserLogins", "UserExternalIds", "UserFirstNames", "UserLastNames"]);

        return new SqlUserStore(t["Users"], t["UserEmails"], t["UserLogins"], t["UserExternalIds"],
            t["UserFirstNames"], t["UserLastNames"], EnvPartitioner.Live);
    }

    public override Task DisposeAsync()
    {
        foreach (var path in new[] { _file, _file + "-wal", _file + "-shm" })
            File.Delete(path);
        return Task.CompletedTask;
    }

    /// <summary>The counting UPDATE asks for <c>lockEnabled</c> once as it is built; reading it as NULL leaves
    /// the statement's <c>WHERE</c> matching no row, as a row that another writer changed would.</summary>
    private sealed class LosingDialect(SqlFailedLoginExhaustionTests test, ISqlDialect inner) : ISqlDialect
    {
        public string Name => inner.Name;
        public System.Data.Common.DbConnection CreateConnection() => inner.CreateConnection();
        public Task PrepareAsync(System.Data.Common.DbConnection connection, CancellationToken ct)
            => inner.PrepareAsync(connection, ct);
        public string TableRef(string table) => inner.TableRef(table);

        public string AttrExpression(string attribute, string? alias = null)
        {
            if (!test.Losing || attribute != "lockEnabled") return inner.AttrExpression(attribute, alias);
            test.Lost++;
            return "NULL";
        }

        public string AttrsWith(params (string Attribute, string Value)[] assignments) => inner.AttrsWith(assignments);
        public string AttrsParameter => inner.AttrsParameter;
        public IReadOnlyList<string> CreateTableStatements(string table) => inner.CreateTableStatements(table);
        public Task VerifyTableAsync(System.Data.Common.DbConnection connection, string table, CancellationToken ct)
            => inner.VerifyTableAsync(connection, table, ct);
    }
}

[Collection("Dynamo")]
public class DynamoFailedLoginExhaustionTests(DynamoFixture dynamo) : FailedLoginExhaustionScenarios
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"fx{Guid.NewGuid():N}"[..16];

    // Each of the 50 attempts tries the plain increment and then the locking one.
    protected override int ExpectedWrites => 100;

    protected override async Task<IUserStore> StoreAsync()
    {
        async Task<DynamoTable> T(string name, IAmazonDynamoDB? db = null)
        {
            await DynamoTableProvisioner.EnsureTableAsync(_db, $"{_prefix}{name}");
            return new DynamoTable(db ?? _db, $"{_prefix}{name}");
        }

        var users = await T("Users", new LosingClient(this, _db.Config.ServiceURL));
        return new DynamoUserStore(users, await T("Emails"), await T("Logins"), await T("ExtIds"), null, null,
            EnvPartitioner.Live);
    }

    private sealed class LosingClient(DynamoFailedLoginExhaustionTests test, string serviceUrl)
        : AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"),
            new AmazonDynamoDBConfig { ServiceURL = serviceUrl })
    {
        public override Task<UpdateItemResponse> UpdateItemAsync(
            UpdateItemRequest request, CancellationToken cancellationToken = default)
        {
            if (!test.Losing) return base.UpdateItemAsync(request, cancellationToken);
            test.Lost++;
            throw new ConditionalCheckFailedException("The conditional request failed");
        }
    }
}
