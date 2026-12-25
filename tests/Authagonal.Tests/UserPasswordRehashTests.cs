using System.Net.Http.Json;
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
/// A rehash replaces the hash that was verified and nothing else: a password changed since, or a user deleted
/// since, stays as it is, including when that happens between the store's read and its write.
/// </summary>
public abstract class PasswordRehashRaceScenarios : IAsyncLifetime
{
    private const string Email = "rehash@example.com";
    private const string Password = "Test1234!";

    private Func<Task>? _beforeNextWrite;

    /// <summary>A store over the same tables each call. A hooked one runs <see cref="BeforeWriteAsync"/> before
    /// each write of an existing profile row.</summary>
    protected abstract Task<IUserStore> StoreAsync(bool hooked = false);

    /// <summary>Runs what the test queued, once.</summary>
    protected async Task BeforeWriteAsync()
    {
        if (Interlocked.Exchange(ref _beforeNextWrite, null) is { } queued)
            await queued();
    }

    public Task InitializeAsync() => Task.CompletedTask;
    public virtual Task DisposeAsync() => Task.CompletedTask;

    private static Task RehashAsync(IUserStore store, string userId, string verified, string rehashed)
        => store.RecordPasswordRehashAsync(userId, verified, rehashed);

    private async Task<AuthUser> SeedAsync(string passwordHash = "old", bool mfa = false)
    {
        var user = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"), Email = Email, NormalizedEmail = Email.ToUpperInvariant(),
            FirstName = "Ada", LastName = "User", PasswordHash = passwordHash, EmailConfirmed = true,
            LockoutEnabled = true, MfaEnabled = mfa, SecurityStamp = "stamp", CreatedAt = DateTimeOffset.UtcNow,
        };
        await (await StoreAsync()).CreateAsync(user);
        return user;
    }

    private async Task ChangePasswordAsync(string userId, string hash)
    {
        var store = await StoreAsync();
        var user = (await store.GetAsync(userId))!;
        user.PasswordHash = hash;
        await store.UpdateAsync(user);
    }

    private async Task<AuthUser?> ReadAsync(string userId) => await (await StoreAsync()).GetAsync(userId);

    [Fact]
    public async Task TheVerifiedHash_IsUpgraded()
    {
        var user = await SeedAsync();

        await RehashAsync(await StoreAsync(), user.Id, "old", "new");

        Assert.Equal("new", (await ReadAsync(user.Id))!.PasswordHash);
    }

    [Fact]
    public async Task APasswordChangedSince_IsKept()
    {
        var user = await SeedAsync();
        await ChangePasswordAsync(user.Id, "changed");

        await RehashAsync(await StoreAsync(), user.Id, "old", "new");

        Assert.Equal("changed", (await ReadAsync(user.Id))!.PasswordHash);
    }

    [Fact]
    public async Task APasswordChangedUnderTheWrite_IsKept()
    {
        var user = await SeedAsync();
        var store = await StoreAsync(hooked: true);
        _beforeNextWrite = () => ChangePasswordAsync(user.Id, "changed");

        await RehashAsync(store, user.Id, "old", "new");

        Assert.Null(_beforeNextWrite);
        Assert.Equal("changed", (await ReadAsync(user.Id))!.PasswordHash);
    }

    [Fact]
    public async Task AUserDeletedSince_StaysDeleted()
    {
        var user = await SeedAsync();
        await (await StoreAsync()).DeleteAsync(user.Id);

        await RehashAsync(await StoreAsync(), user.Id, "old", "new");

        Assert.Null(await ReadAsync(user.Id));
    }

    [Fact]
    public async Task AUserDeletedUnderTheWrite_StaysDeleted()
    {
        var user = await SeedAsync();
        var store = await StoreAsync(hooked: true);
        _beforeNextWrite = async () => await (await StoreAsync()).DeleteAsync(user.Id);

        await RehashAsync(store, user.Id, "old", "new");

        Assert.Null(_beforeNextWrite);
        Assert.Null(await ReadAsync(user.Id));
    }

    [Fact]
    public async Task AFailureCountedUnderTheWrite_CostsAnAttempt_NotTheUpgrade()
    {
        var user = await SeedAsync();
        var store = await StoreAsync(hooked: true);
        _beforeNextWrite = async () =>
            await (await StoreAsync()).RecordFailedLoginAsync(user.Id, 5, TimeSpan.FromMinutes(10));

        await RehashAsync(store, user.Id, "old", "new");

        var stored = (await ReadAsync(user.Id))!;
        Assert.Equal("new", stored.PasswordHash);
        Assert.Equal(1, stored.AccessFailedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APasswordChangedDuringSignIn_IsKept(bool secondFactor)
    {
        var user = await SeedAsync(BCrypt.Net.BCrypt.HashPassword(Password), mfa: secondFactor);
        await using var factory = new AuthagonalTestFactory { UserStoreOverride = await StoreAsync(hooked: true) };
        using var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        // Marked for multi-factor with nothing on file would be an enrolment, which stores no rehash.
        if (secondFactor)
            await factory.MfaStore.CreateCredentialAsync(new MfaCredential
            {
                Id = Guid.NewGuid().ToString("N"), UserId = user.Id, Type = MfaCredentialType.Totp,
                Name = "Authenticator app", SecretProtected = "unused", CreatedAt = DateTimeOffset.UtcNow,
            });
        _beforeNextWrite = () => ChangePasswordAsync(user.Id, "changed");

        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = Password });

        login.EnsureSuccessStatusCode();
        Assert.Null(_beforeNextWrite);
        Assert.Equal("changed", (await ReadAsync(user.Id))!.PasswordHash);
    }
}

public class DefaultPasswordRehashRaceTests
{
    // The default on IUserStore, which a store without its own inherits.
    [Fact]
    public async Task AUserDeletedUnderTheWrite_StaysDeleted()
    {
        var store = new InMemoryUserStore();
        await store.CreateAsync(new AuthUser
        {
            Id = "rehashed", Email = "rehash@example.com", NormalizedEmail = "REHASH@EXAMPLE.COM",
            PasswordHash = "old", CreatedAt = DateTimeOffset.UtcNow,
        });
        store.BeforeNextUpdate = id => store.DeleteAsync(id).GetAwaiter().GetResult();

        await ((IUserStore)store).RecordPasswordRehashAsync("rehashed", "old", "new");

        Assert.Null(await store.GetAsync("rehashed"));
    }
}

[Collection("Azurite")]
public class TablePasswordRehashRaceTests(AzuriteFixture azurite) : PasswordRehashRaceScenarios
{
    private readonly TableServiceClient _service = new(azurite.ConnectionString);
    private readonly string _prefix = $"rr{Guid.NewGuid():N}"[..16];

    protected override async Task<IUserStore> StoreAsync(bool hooked = false)
    {
        async Task<TableClient> T(string name)
        {
            var table = _service.GetTableClient(_prefix + name);
            await table.CreateIfNotExistsAsync();
            return table;
        }

        var users = await T("Users");
        if (hooked) users = new HookedTable(azurite.ConnectionString, _prefix + "Users", BeforeWriteAsync);

        return new TableUserStore(users, await T("Emails"), await T("Logins"), await T("ExtIds"),
            await T("First"), await T("Last"), EnvPartitioner.Live);
    }

    private sealed class HookedTable(string connectionString, string name, Func<Task> beforeWrite)
        : TableClient(connectionString, name)
    {
        public override async Task<Response> UpdateEntityAsync<T>(
            T entity, ETag ifMatch, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default)
        {
            await beforeWrite();
            return await base.UpdateEntityAsync(entity, ifMatch, mode, cancellationToken);
        }
    }
}

public class SqlPasswordRehashRaceTests : PasswordRehashRaceScenarios
{
    // A file rather than a shared in-memory database, so concurrent writers wait instead of failing.
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"authagonal-rr-{Guid.NewGuid():N}.db");

    protected override async Task<IUserStore> StoreAsync(bool hooked = false)
    {
        ISqlDialect dialect = new SqliteDialect($"Data Source={_file};Pooling=False");
        if (hooked) dialect = new HookedDialect(dialect, BeforeWriteAsync);
        var source = new SqlDataSource(dialect);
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

    /// <summary>Every write of a row's attributes asks the dialect for their parameter as it is built.</summary>
    private sealed class HookedDialect(ISqlDialect inner, Func<Task> beforeWrite) : ISqlDialect
    {
        public string Name => inner.Name;
        public System.Data.Common.DbConnection CreateConnection() => inner.CreateConnection();
        public Task PrepareAsync(System.Data.Common.DbConnection connection, CancellationToken ct)
            => inner.PrepareAsync(connection, ct);
        public string TableRef(string table) => inner.TableRef(table);
        public string AttrExpression(string attribute, string? alias = null) => inner.AttrExpression(attribute, alias);
        public string AttrsWith(params (string Attribute, string Value)[] assignments) => inner.AttrsWith(assignments);

        public string AttrsParameter
        {
            get
            {
                beforeWrite().GetAwaiter().GetResult();
                return inner.AttrsParameter;
            }
        }

        public IReadOnlyList<string> CreateTableStatements(string table) => inner.CreateTableStatements(table);
        public Task VerifyTableAsync(System.Data.Common.DbConnection connection, string table, CancellationToken ct)
            => inner.VerifyTableAsync(connection, table, ct);
    }
}

[Collection("Dynamo")]
public class DynamoPasswordRehashRaceTests(DynamoFixture dynamo) : PasswordRehashRaceScenarios
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"rr{Guid.NewGuid():N}"[..16];

    protected override async Task<IUserStore> StoreAsync(bool hooked = false)
    {
        async Task<DynamoTable> T(string name, IAmazonDynamoDB? db = null)
        {
            await DynamoTableProvisioner.EnsureTableAsync(_db, $"{_prefix}{name}");
            return new DynamoTable(db ?? _db, $"{_prefix}{name}");
        }

        var users = await T("Users", hooked ? new HookedClient(_db.Config.ServiceURL, BeforeWriteAsync) : null);
        return new DynamoUserStore(users, await T("Emails"), await T("Logins"), await T("ExtIds"), null, null,
            EnvPartitioner.Live);
    }

    private sealed class HookedClient(string serviceUrl, Func<Task> beforeWrite)
        : AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"),
            new AmazonDynamoDBConfig { ServiceURL = serviceUrl })
    {
        public override async Task<PutItemResponse> PutItemAsync(
            PutItemRequest request, CancellationToken cancellationToken = default)
        {
            await beforeWrite();
            return await base.PutItemAsync(request, cancellationToken);
        }

        public override async Task<UpdateItemResponse> UpdateItemAsync(
            UpdateItemRequest request, CancellationToken cancellationToken = default)
        {
            await beforeWrite();
            return await base.UpdateItemAsync(request, cancellationToken);
        }
    }
}
