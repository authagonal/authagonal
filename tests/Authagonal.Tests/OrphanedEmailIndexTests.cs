using System.Net;
using System.Net.Http.Json;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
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
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>
/// An email index row whose user has no profile is claimed by the next create for that address. The same
/// scenarios run over every durable store; each supplies its tables and a way to act between a store's read of
/// the row and its write.
/// </summary>
public abstract class OrphanedEmailIndexScenarios : IAsyncLifetime
{
    private const string Email = "orphan@example.com";

    /// <summary>What the stores under test logged.</summary>
    protected List<(LogLevel Level, string Message)> Logged { get; } = [];

    protected ILogger<T> Logger<T>() => new ListLogger<T>(Logged);

    /// <summary>A store over this test's tables; <paramref name="beforeClaim"/> runs ahead of each
    /// conditional replacement of an index row.</summary>
    protected abstract Task<IUserStore> StoreAsync(Func<Task>? beforeClaim = null);

    /// <summary>Writes an index row naming <paramref name="userId"/>, over whatever is there, and no profile.</summary>
    protected abstract Task SeedIndexRowAsync(string normalizedEmail, string userId);

    protected abstract Task<IReadOnlyList<string>> ProfileIdsAsync();

    public virtual Task InitializeAsync() => Task.CompletedTask;
    public virtual Task DisposeAsync() => Task.CompletedTask;

    private static string NewId() => Guid.NewGuid().ToString("D");

    private static AuthUser NewUser(string email, string? id = null) => new()
    {
        Id = id ?? NewId(),
        Email = email,
        NormalizedEmail = email.ToUpperInvariant(),
        FirstName = "Ada",
        LastName = "User",
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private Task SeedOrphanAsync(string userId, string email = Email)
        => SeedIndexRowAsync(email.ToUpperInvariant(), userId);

    [Fact]
    public async Task Register_ForAnAddressWhoseUserHasNoProfile_CreatesTheAccount()
    {
        var store = await StoreAsync();
        var missing = NewId();
        await SeedOrphanAsync(missing);
        await using var factory = new AuthagonalTestFactory { UserStoreOverride = store };
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/auth/register",
            new { email = Email, password = "Test1234!", firstName = "Ada", lastName = "User" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var found = await store.FindByEmailAsync(Email);
        Assert.NotNull(found);
        Assert.NotEqual(missing, found.Id);
        Assert.Equal([found.Id], await ProfileIdsAsync());
    }

    [Fact]
    public async Task AClaim_IsLoggedWithTheMissingUserId_AndNoAddress()
    {
        var store = await StoreAsync();
        var missing = NewId();
        await SeedOrphanAsync(missing);

        await store.CreateAsync(NewUser(Email));

        var entry = Assert.Single(Logged);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains(missing, entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("@", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAddressWhoseUserExists_IsStillADuplicate()
    {
        var store = await StoreAsync();
        var owner = NewUser(Email);
        await store.CreateAsync(owner);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateAsync(NewUser(Email)));

        Assert.Equal(owner.Id, (await store.FindByEmailAsync(Email))?.Id);
        Assert.Equal([owner.Id], await ProfileIdsAsync());
    }

    [Fact]
    public async Task ARowNamingAUserWhoRecordsAnotherAddress_IsStillADuplicate()
    {
        var store = await StoreAsync();
        var owner = NewUser("elsewhere@example.com");
        await store.CreateAsync(owner);
        await SeedIndexRowAsync(Email.ToUpperInvariant(), owner.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateAsync(NewUser(Email)));

        Assert.Equal(owner.Id, (await store.FindByEmailAsync(Email))?.Id);
        Assert.Equal([owner.Id], await ProfileIdsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a user id that can come back: an upstream subject used as the id
    public async Task ACreateThatLandsBeforeTheReplacement_Wins(bool underTheMissingId)
    {
        var missing = NewId();
        await SeedOrphanAsync(missing);
        var winner = NewUser(Email, underTheMissingId ? missing : null);
        var other = await StoreAsync();
        var landed = false;
        var store = await StoreAsync(async () =>
        {
            if (landed) return;
            landed = true;
            await other.CreateAsync(winner);
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateAsync(NewUser(Email)));

        Assert.True(landed);
        Assert.Equal(winner.Id, (await other.FindByEmailAsync(Email))?.Id);
        Assert.Equal([winner.Id], await ProfileIdsAsync());
    }

    [Fact]
    public async Task AReplacementRefusedTwice_IsADuplicate()
    {
        await SeedOrphanAsync(NewId());
        var replacements = 0;
        var store = await StoreAsync(() =>
        {
            replacements++;
            return SeedOrphanAsync(NewId());
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateAsync(NewUser(Email)));

        Assert.Equal(2, replacements);
        Assert.Empty(await ProfileIdsAsync());
    }

    [Fact]
    public async Task TwoCreatesForOneSuchRow_LeaveOneUser()
    {
        await SeedOrphanAsync(NewId());
        var arrived = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Each create has read the row and found no profile before either replaces it.
        var store = await StoreAsync(async () =>
        {
            if (Interlocked.Increment(ref arrived) == 2) both.SetResult();
            await both.Task.WaitAsync(TimeSpan.FromSeconds(30));
        });
        var users = new[] { NewUser(Email), NewUser(Email) };

        var created = await Task.WhenAll(users.Select(user => Task.Run(async () =>
        {
            try
            {
                await store.CreateAsync(user);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        })));

        Assert.Equal(2, arrived);
        var winner = users[Assert.Single(Enumerable.Range(0, 2), i => created[i])];
        Assert.Equal(winner.Id, (await store.FindByEmailAsync(Email))?.Id);
        Assert.Equal([winner.Id], await ProfileIdsAsync());
    }
}

internal sealed class ListLogger<T>(List<(LogLevel Level, string Message)> entries) : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (entries) entries.Add((logLevel, formatter(state, exception)));
    }
}

[Collection("Azurite")]
public class AzureOrphanedEmailIndexTests(AzuriteFixture azurite) : OrphanedEmailIndexScenarios
{
    private readonly string _prefix = $"oe{Guid.NewGuid():N}"[..16];

    private TableClient Table(string name)
    {
        var table = new TableClient(azurite.ConnectionString, $"{_prefix}{name}");
        table.CreateIfNotExists();
        return table;
    }

    protected override Task<IUserStore> StoreAsync(Func<Task>? beforeClaim = null)
    {
        TableClient emails = Table("Emails");
        if (beforeClaim is not null)
            emails = new HookedTable(azurite.ConnectionString, $"{_prefix}Emails", beforeClaim);

        return Task.FromResult<IUserStore>(new TableUserStore(
            Table("Users"), emails, Table("Logins"), Table("ExtIds"), null, null, EnvPartitioner.Live)
            { Logger = Logger<TableUserStore>() });
    }

    protected override async Task SeedIndexRowAsync(string normalizedEmail, string userId)
        => await Table("Emails").UpsertEntityAsync(
            UserEmailEntity.Create(normalizedEmail, userId), TableUpdateMode.Replace);

    protected override async Task<IReadOnlyList<string>> ProfileIdsAsync()
    {
        var ids = new List<string>();
        await foreach (var row in Table("Users").QueryAsync<TableEntity>())
            ids.Add(row.PartitionKey);
        return ids;
    }

    private sealed class HookedTable(string connectionString, string name, Func<Task> beforeUpdate)
        : TableClient(connectionString, name)
    {
        public override async Task<Response> UpdateEntityAsync<T>(
            T entity, ETag ifMatch, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default)
        {
            await beforeUpdate();
            return await base.UpdateEntityAsync(entity, ifMatch, mode, cancellationToken);
        }
    }
}

public abstract class SqlOrphanedEmailIndexScenarios : OrphanedEmailIndexScenarios
{
    private readonly List<SqlDataSource> _sources = [];

    protected abstract ISqlDialect NewDialect();

    protected override async Task<IUserStore> StoreAsync(Func<Task>? beforeClaim = null)
    {
        var tables = await TablesAsync(beforeClaim);
        return new SqlUserStore(tables["Users"], tables["UserEmails"], tables["UserLogins"],
            tables["UserExternalIds"], null, null, EnvPartitioner.Live)
        {
            Logger = Logger<SqlUserStore>(),
        };
    }

    private async Task<IReadOnlyDictionary<string, SqlTable>> TablesAsync(Func<Task>? beforeClaim = null)
    {
        var dialect = NewDialect();
        var source = new SqlDataSource(beforeClaim is null ? dialect : new HookedDialect(dialect, beforeClaim));
        _sources.Add(source);
        return await source.EnsureTablesAsync(["Users", "UserEmails", "UserLogins", "UserExternalIds"]);
    }

    protected override async Task SeedIndexRowAsync(string normalizedEmail, string userId)
    {
        var row = new SqlRow(normalizedEmail, "lookup");
        row.PutS("userId", userId);
        await (await TablesAsync())["UserEmails"].PutAsync(row);
    }

    protected override async Task<IReadOnlyList<string>> ProfileIdsAsync()
    {
        var ids = new List<string>();
        await foreach (var row in (await TablesAsync())["Users"].QueryAsync(new SqlKeyFilter { IncludeData = false }))
            ids.Add(row.Pk);
        return ids;
    }

    public override async Task DisposeAsync()
    {
        foreach (var source in _sources) await source.DisposeAsync();
    }

    /// <summary>
    /// The replacement is the only statement that names the row's revision, so building it is the moment
    /// between the read and the write.
    /// </summary>
    private sealed class HookedDialect(ISqlDialect inner, Func<Task> beforeReplace) : ISqlDialect
    {
        public string Name => inner.Name;
        public System.Data.Common.DbConnection CreateConnection() => inner.CreateConnection();
        public Task PrepareAsync(System.Data.Common.DbConnection connection, CancellationToken ct)
            => inner.PrepareAsync(connection, ct);
        public string TableRef(string table) => inner.TableRef(table);

        public string AttrExpression(string attribute, string? alias = null)
        {
            if (attribute == "rev") beforeReplace().GetAwaiter().GetResult();
            return inner.AttrExpression(attribute, alias);
        }

        public string AttrsWith(params (string Attribute, string Value)[] assignments) => inner.AttrsWith(assignments);
        public string AttrsParameter => inner.AttrsParameter;
        public IReadOnlyList<string> CreateTableStatements(string table) => inner.CreateTableStatements(table);
        public Task VerifyTableAsync(System.Data.Common.DbConnection connection, string table, CancellationToken ct)
            => inner.VerifyTableAsync(connection, table, ct);
    }
}

public class SqliteOrphanedEmailIndexTests : SqlOrphanedEmailIndexScenarios
{
    // A file rather than a shared in-memory database, so concurrent writers wait instead of failing.
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"authagonal-oe-{Guid.NewGuid():N}.db");

    protected override ISqlDialect NewDialect() => new SqliteDialect($"Data Source={_file};Pooling=False");

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        foreach (var path in new[] { _file, _file + "-wal", _file + "-shm" })
            File.Delete(path);
    }
}

[Collection("Postgres")]
public class PostgresOrphanedEmailIndexTests(PostgresFixture postgres) : SqlOrphanedEmailIndexScenarios
{
    private readonly string _schema = $"t{Guid.NewGuid():N}";

    protected override ISqlDialect NewDialect()
        => new PostgresDialect(postgres.ConnectionString, schema: _schema, allowUnverifiedTls: true);
}

[Collection("Dynamo")]
public class DynamoOrphanedEmailIndexTests(DynamoFixture dynamo) : OrphanedEmailIndexScenarios
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"oe{Guid.NewGuid():N}"[..16];

    private async Task<DynamoTable> TableAsync(string name, IAmazonDynamoDB? db = null)
    {
        await DynamoTableProvisioner.EnsureTableAsync(_db, $"{_prefix}{name}");
        return new DynamoTable(db ?? _db, $"{_prefix}{name}");
    }

    protected override async Task<IUserStore> StoreAsync(Func<Task>? beforeClaim = null)
    {
        var emails = await TableAsync("Emails",
            beforeClaim is null ? null : new HookedClient(_db.Config.ServiceURL, beforeClaim));

        return new DynamoUserStore(await TableAsync("Users"), emails, await TableAsync("Logins"),
            await TableAsync("ExtIds"), null, null, EnvPartitioner.Live)
        {
            Logger = Logger<DynamoUserStore>(),
        };
    }

    protected override async Task SeedIndexRowAsync(string normalizedEmail, string userId)
        => await (await TableAsync("Emails")).PutAsync(new Dictionary<string, AttributeValue>
        {
            ["pk"] = new() { S = normalizedEmail },
            ["sk"] = new() { S = "lookup" },
            ["userId"] = new() { S = userId },
        });

    protected override async Task<IReadOnlyList<string>> ProfileIdsAsync()
    {
        var ids = new List<string>();
        await foreach (var item in (await TableAsync("Users")).ScanAsync())
            ids.Add(item["pk"].S);
        return ids;
    }

    /// <summary>The replacement is the only conditional put on the table that is not an insert.</summary>
    private sealed class HookedClient(string serviceUrl, Func<Task> beforeReplace)
        : AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"),
            new AmazonDynamoDBConfig { ServiceURL = serviceUrl })
    {
        public override async Task<PutItemResponse> PutItemAsync(
            PutItemRequest request, CancellationToken cancellationToken = default)
        {
            if (request.ConditionExpression is { } condition && condition != "attribute_not_exists(pk)")
                await beforeReplace();
            return await base.PutItemAsync(request, cancellationToken);
        }
    }
}
