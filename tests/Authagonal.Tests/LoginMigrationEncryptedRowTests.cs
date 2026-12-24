using System.Text;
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
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>
/// The login migration over rows written with a field cipher and no blind index: a plaintext key over
/// encrypted columns.
/// </summary>
public abstract class LoginMigrationEncryptedRowTests
{
    private const string Poison = "poison@corp.test";

    protected abstract Task<IUserStore> StoreAsync(
        IFieldCipher? cipher, IIndexTokenizer? tokenizer, IChangeWriter? changes, ILogger? logger);

    /// <summary>Every login row as "pk|sk|providerKey".</summary>
    protected abstract Task<List<string>> LoginRowsAsync();

    private static ExternalLoginInfo Login(string userId, string providerKey) => new()
    {
        UserId = userId, Provider = "saml", ProviderKey = providerKey, DisplayName = "Corp SSO",
    };

    private Task<IUserStore> CipherOnlyAsync() => StoreAsync(new GatedCipher(), null, null, null);

    private Task<IUserStore> BothAsync(IChangeWriter? changes = null, IFieldCipher? cipher = null, ILogger? logger = null)
        => StoreAsync(cipher ?? new GatedCipher(), new GatedTokenizer(), changes, logger);

    private async Task AssertLinkedAsync(IUserStore store, string userId, string providerKey)
    {
        Assert.Equal(userId, (await store.FindLoginAsync("saml", providerKey))?.UserId);
        var login = Assert.Single(await store.GetLoginsAsync(userId));
        Assert.Equal(providerKey, login.ProviderKey);
        Assert.Equal("Corp SSO", login.DisplayName);
    }

    [Fact]
    public async Task ALoginWrittenWithACipherOnly_IsStillFound_AfterTheMigrationRunsTwice()
    {
        await (await CipherOnlyAsync()).AddLoginAsync(Login("u1", "nameid@corp.test"));
        var both = await BothAsync();

        Assert.Equal(2, await both.MigrateUserLoginsAsync(dryRun: true));
        Assert.Equal(2, await both.MigrateUserLoginsAsync(dryRun: false));
        Assert.Equal(0, await both.MigrateUserLoginsAsync(dryRun: false));

        await AssertLinkedAsync(both, "u1", "nameid@corp.test");
        Assert.DoesNotContain(await LoginRowsAsync(), r => r.Contains("nameid@corp.test"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ARunStoppedHalfWay_IsFinishedByRepeatingIt(int rowsBeforeTheStop)
    {
        await (await CipherOnlyAsync()).AddLoginAsync(Login("u1", "nameid@corp.test"));
        var stopping = await BothAsync(new HookChangeWriter().FailAt("upsert:UserLogins", rowsBeforeTheStop));
        await Assert.ThrowsAsync<IOException>(() => stopping.MigrateUserLoginsAsync(dryRun: false));

        var both = await BothAsync();
        await both.MigrateUserLoginsAsync(dryRun: false);

        await AssertLinkedAsync(both, "u1", "nameid@corp.test");
        Assert.Equal(2, (await LoginRowsAsync()).Count);
    }

    [Fact]
    public async Task ARowThatCannotBeDecrypted_IsLeftAlone_AndTheRestAreMigrated()
    {
        await (await StoreAsync(null, null, null, null)).AddLoginAsync(Login("u1", "plain@corp.test"));
        var cipherOnly = await CipherOnlyAsync();
        await cipherOnly.AddLoginAsync(Login("u2", "sealed@corp.test"));
        await cipherOnly.AddLoginAsync(Login("u3", Poison));
        var poisoned = (await LoginRowsAsync()).Where(r => r.Contains(Poison)).Order().ToList();
        Assert.Equal(2, poisoned.Count);
        var log = new CapturingLogger();
        var both = await BothAsync(cipher: new RefusingCipher(Poison), logger: log);

        Assert.Equal(4, await both.MigrateUserLoginsAsync(dryRun: true));
        log.Lines.Clear();
        Assert.Equal(4, await both.MigrateUserLoginsAsync(dryRun: false));

        await AssertLinkedAsync(both, "u1", "plain@corp.test");
        await AssertLinkedAsync(both, "u2", "sealed@corp.test");
        Assert.Equal(poisoned, (await LoginRowsAsync()).Where(r => r.Contains(Poison)).Order());
        Assert.Equal(2, log.Lines.Count);
        Assert.All(log.Lines, line =>
        {
            Assert.Contains("u3", line);
            Assert.DoesNotContain("poison", line);
            Assert.DoesNotContain(RefusingCipher.Sealed(Poison), line);
        });
    }

    [Fact]
    public async Task ALinkRepointedSinceTheLegacyRowWasWritten_IsNotPointedBack()
    {
        await (await CipherOnlyAsync()).AddLoginAsync(Login("u1", "nameid@corp.test"));
        await (await BothAsync()).AddLoginAsync(Login("u2", "nameid@corp.test")); // a sign-in repoints the dead link
        var changes = new RecordingUpserts();
        var both = await BothAsync(changes);

        Assert.Equal(2, await both.MigrateUserLoginsAsync(dryRun: false));

        await AssertLinkedAsync(both, "u2", "nameid@corp.test");
        Assert.Empty(await both.GetLoginsAsync("u1"));
        Assert.Equal(2, (await LoginRowsAsync()).Count);
        Assert.Empty(changes.Keys);
    }

    [Fact]
    public async Task ALinkWrittenAgainSinceTheLegacyRow_KeepsItsNewerValues()
    {
        await (await CipherOnlyAsync()).AddLoginAsync(Login("u1", "nameid@corp.test"));
        var both = await BothAsync();
        var newer = Login("u1", "nameid@corp.test");
        newer.DisplayName = "Renamed SSO";
        await both.AddLoginAsync(newer);

        await both.MigrateUserLoginsAsync(dryRun: false);

        Assert.Equal("Renamed SSO", (await both.FindLoginAsync("saml", "nameid@corp.test"))?.DisplayName);
        Assert.Equal("Renamed SSO", Assert.Single(await both.GetLoginsAsync("u1")).DisplayName);
        Assert.Equal(2, (await LoginRowsAsync()).Count);
    }

    // The ids put the list entry on either side of the link in an ordered scan.
    [Theory]
    [InlineData("a1", "a2")]
    [InlineData("u1", "u2")]
    public async Task ALegacyListEntryForALinkHeldByAnotherUser_IsNotCarriedOver(string former, string holder)
    {
        var cipherOnly = await CipherOnlyAsync();
        await cipherOnly.AddLoginAsync(Login(former, "nameid@corp.test"));
        await cipherOnly.AddLoginAsync(Login(holder, "nameid@corp.test"));
        var both = await BothAsync();

        Assert.Equal(3, await both.MigrateUserLoginsAsync(dryRun: false));

        await AssertLinkedAsync(both, holder, "nameid@corp.test");
        Assert.Empty(await both.GetLoginsAsync(former));
        Assert.Equal(2, (await LoginRowsAsync()).Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ARunStoppedBeforeRecordingARow_RecordsItWhenRepeated(int rowsBeforeTheStop)
    {
        await (await CipherOnlyAsync()).AddLoginAsync(Login("u1", "nameid@corp.test"));
        var changes = new RecordingUpserts { FailAfter = rowsBeforeTheStop };
        var both = await BothAsync(changes);
        await Assert.ThrowsAsync<IOException>(() => both.MigrateUserLoginsAsync(dryRun: false));

        await both.MigrateUserLoginsAsync(dryRun: false);

        var rows = await LoginRowsAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Contains(changes.Keys, key => row.StartsWith(key + "|", StringComparison.Ordinal)));
    }

    /// <summary>Keeps the keys recorded as written, as "pk|sk", and fails once after <see cref="FailAfter"/> of them.</summary>
    private sealed class RecordingUpserts : IChangeWriter
    {
        public List<string> Keys { get; } = [];
        public int? FailAfter { get; set; }

        public Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        {
            if (FailAfter == Keys.Count)
            {
                FailAfter = null;
                throw new IOException("injected failure");
            }
            Keys.Add($"{partitionKey}|{rowKey}");
            return Task.CompletedTask;
        }

        public Task WriteAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task WriteBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task WriteUpsertBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    /// <summary>Fails on one value's ciphertext, with the value in the message.</summary>
    private sealed class RefusingCipher(string refused) : IFieldCipher
    {
        private readonly GatedCipher _inner = new();

        public static string Sealed(string value) => GatedCipher.Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

        public Task<string> ProtectAsync(string plaintext, CancellationToken ct = default) => _inner.ProtectAsync(plaintext, ct);

        public Task<string> ResolveAsync(string stored, CancellationToken ct = default)
            => stored == Sealed(refused)
                ? throw new InvalidOperationException($"cannot decrypt {stored} of {refused}")
                : _inner.ResolveAsync(stored, ct);
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception) + exception);
    }
}

[Collection("Azurite")]
public sealed class TableLoginMigrationEncryptedRowTests(AzuriteFixture azurite) : LoginMigrationEncryptedRowTests
{
    private readonly string _prefix = $"lm{Guid.NewGuid():N}";

    protected override Task<IUserStore> StoreAsync(
        IFieldCipher? cipher, IIndexTokenizer? tokenizer, IChangeWriter? changes, ILogger? logger)
    {
        Azure.Data.Tables.TableClient T(string name) => AzureStores.Table(azurite.ConnectionString, _prefix + name);
        return Task.FromResult<IUserStore>(new TableUserStore(
            T("Users"), T("Emails"), T("Logins"), T("ExtIds"), null, null, EnvPartitioner.Live, changes,
            cipher, tokenizer) { Logger = logger });
    }

    protected override async Task<List<string>> LoginRowsAsync()
    {
        var rows = new List<string>();
        await foreach (var row in AzureStores.Table(azurite.ConnectionString, _prefix + "Logins").QueryAsync<UserLoginEntity>())
            rows.Add($"{row.PartitionKey}|{row.RowKey}|{row.ProviderKey}");
        return rows;
    }
}

[Collection("Dynamo")]
public sealed class DynamoLoginMigrationEncryptedRowTests(DynamoFixture dynamo) : LoginMigrationEncryptedRowTests
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"lm{Guid.NewGuid():N}";

    private async Task<DynamoTable> TableAsync(string name)
    {
        await DynamoTableProvisioner.EnsureTableAsync(_db, _prefix + name);
        return new DynamoTable(_db, _prefix + name);
    }

    protected override async Task<IUserStore> StoreAsync(
        IFieldCipher? cipher, IIndexTokenizer? tokenizer, IChangeWriter? changes, ILogger? logger)
        => new DynamoUserStore(await TableAsync("Users"), await TableAsync("Emails"), await TableAsync("Logins"),
            await TableAsync("ExtIds"), null, null, EnvPartitioner.Live, changes, fieldCipher: cipher,
            indexTokenizer: tokenizer) { Logger = logger };

    protected override async Task<List<string>> LoginRowsAsync()
    {
        var rows = new List<string>();
        await foreach (var item in (await TableAsync("Logins")).ScanAsync())
            rows.Add($"{item["pk"].S}|{item["sk"].S}|{item["providerKey"].S}");
        return rows;
    }
}

public sealed class SqlLoginMigrationEncryptedRowTests : LoginMigrationEncryptedRowTests, IAsyncLifetime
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
        IFieldCipher? cipher, IIndexTokenizer? tokenizer, IChangeWriter? changes, ILogger? logger)
        => new SqlUserStore(await TableAsync("Users"), await TableAsync("UserEmails"), await TableAsync("UserLogins"),
            await TableAsync("UserExternalIds"), null, null, EnvPartitioner.Live, changes,
            fieldCipher: cipher, indexTokenizer: tokenizer) { Logger = logger };

    protected override async Task<List<string>> LoginRowsAsync()
    {
        var page = await (await TableAsync("UserLogins")).ScanPageAsync(new SqlKeyFilter(), null, 1000);
        return page.Rows.Select(r => $"{r.Pk}|{r.Sk}|{r.GetStr("providerKey")}").ToList();
    }
}
