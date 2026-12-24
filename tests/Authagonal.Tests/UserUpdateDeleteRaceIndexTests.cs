using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// A delete and an <c>UpdateAsync</c> that overlap must leave no index row behind, and the clean-up must not
/// take a row another user has claimed.
/// </summary>
public abstract class UserUpdateDeleteRaceIndexTests
{
    private const string OldEmail = "ada@acme.test";
    private const string NewEmail = "augusta@other.test";

    protected abstract Task<IUserStore> StoreAsync(bool secured, IChangeWriter? changes);

    protected abstract Task<List<string>> IndexRowsAsync();

    /// <summary>The provider's own change writer, over this test's change log.</summary>
    protected abstract Task<IChangeWriter> ChangeLogAsync();

    /// <summary>The op the change log holds for each user profile: it keeps one row per key.</summary>
    protected abstract Task<List<string>> UserChangesAsync();

    private static AuthUser NewUser(string id, string email) => new()
    {
        Id = id, Email = email, NormalizedEmail = email.ToUpperInvariant(), FirstName = "Ada", LastName = "Lovelace",
        Roles = ["admin"], OrganizationId = "org1", IsActive = true, CreatedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>Starts a change of address, name, role and organization, parked at <paramref name="change"/>.</summary>
    private async Task<(Task Update, Gate Gate)> ParkedUpdateAsync(bool secured, string change)
    {
        var changes = new HookChangeWriter();
        var updater = await StoreAsync(secured, changes);
        await updater.CreateAsync(NewUser("u1", OldEmail));
        var loaded = (await updater.GetAsync("u1"))!;
        loaded.Email = NewEmail;
        loaded.NormalizedEmail = NewEmail.ToUpperInvariant();
        loaded.FirstName = "Augusta";
        loaded.LastName = "King";
        loaded.Roles = ["auditor"];
        loaded.OrganizationId = "org2";
        var gate = changes.ParkAt(change);
        var update = Task.Run(() => updater.UpdateAsync(loaded));
        await gate.WaitUntilReachedAsync();
        return (update, gate);
    }

    private static Task FinishAsync(Task task) => task.WaitAsync(TimeSpan.FromSeconds(30));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AUserDeletedBeforeTheIndexWrites_IsLeftWithNoIndexRows(bool secured)
    {
        var (update, gate) = await ParkedUpdateAsync(secured, "upsert:Users");
        var admin = await StoreAsync(secured, null);
        await admin.DeleteAsync("u1");
        gate.Release();

        await Assert.ThrowsAsync<UserNotFoundException>(() => FinishAsync(update));
        Assert.Empty(await IndexRowsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheNewAddressClaimedByAnotherUserMeanwhile_IsLeftToThem(bool secured)
    {
        var (update, gate) = await ParkedUpdateAsync(secured, "upsert:UserEmails"); // the new address is claimed
        var admin = await StoreAsync(secured, null);
        await admin.DeleteAsync("u1");
        var before = await IndexRowsAsync();
        await admin.CreateAsync(NewUser("u2", NewEmail));
        var theirs = (await IndexRowsAsync()).Except(before).Order().ToList();
        gate.Release();

        await Assert.ThrowsAsync<UserNotFoundException>(() => FinishAsync(update));
        Assert.Equal("u2", (await admin.FindByEmailAsync(NewEmail))?.Id);
        Assert.Equal(theirs, (await IndexRowsAsync()).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheOldAddressClaimedByAnotherUserMeanwhile_IsLeftToThem(bool secured)
    {
        var changes = new HookChangeWriter();
        var updater = await StoreAsync(secured, changes);
        await updater.CreateAsync(NewUser("u1", OldEmail));
        var loaded = (await updater.GetAsync("u1"))!;
        loaded.Email = NewEmail;
        loaded.NormalizedEmail = NewEmail.ToUpperInvariant();

        // The delete reads the user before the update writes, so it is the old address that it sweeps.
        var deleting = new HookChangeWriter();
        var admin = await StoreAsync(secured, deleting);
        var deleteGate = deleting.ParkAt("delete:Users");
        var delete = Task.Run(() => admin.DeleteAsync("u1"));
        await deleteGate.WaitUntilReachedAsync();
        var updateGate = changes.ParkAt("upsert:Users");
        var update = Task.Run(() => updater.UpdateAsync(loaded));
        await updateGate.WaitUntilReachedAsync();
        deleteGate.Release();
        await FinishAsync(delete);

        var before = await IndexRowsAsync();
        await admin.CreateAsync(NewUser("u2", OldEmail));
        var theirs = (await IndexRowsAsync()).Except(before).Order().ToList();
        updateGate.Release();

        await Assert.ThrowsAsync<UserNotFoundException>(() => FinishAsync(update));
        Assert.Equal("u2", (await admin.FindByEmailAsync(OldEmail))?.Id);
        Assert.Equal(theirs, (await IndexRowsAsync()).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeleteThatOverlapsTheIndexWrites_LeavesNoIndexRows(bool secured)
    {
        var (update, updateGate) = await ParkedUpdateAsync(secured, "upsert:Users");
        var changes = new HookChangeWriter();
        var admin = await StoreAsync(secured, changes);
        var deleteGate = changes.ParkAt("delete:Users"); // index rows swept, profile row still there
        var delete = Task.Run(() => admin.DeleteAsync("u1"));
        await deleteGate.WaitUntilReachedAsync();

        updateGate.Release();
        await FinishAsync(update);
        deleteGate.Release();
        await FinishAsync(delete);

        Assert.Empty(await IndexRowsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedAddressChangeOnADeletedUser_LeavesNoneOfTheirRows(bool secured)
    {
        var admin = await StoreAsync(secured, null);
        await admin.CreateAsync(NewUser("u2", NewEmail));
        var theirs = (await IndexRowsAsync()).Order().ToList();
        var (update, gate) = await ParkedUpdateAsync(secured, "upsert:Users"); // written, the address not yet claimed

        await admin.DeleteAsync("u1");
        gate.Release();

        await Assert.ThrowsAsync<InvalidOperationException>(() => FinishAsync(update));
        Assert.Equal(theirs, (await IndexRowsAsync()).Order());
    }

    [Fact]
    public async Task AFailedCleanUpAfterARefusedAddressChange_LeavesTheRefusalToTheCaller()
    {
        await (await StoreAsync(false, null)).CreateAsync(NewUser("u2", NewEmail));
        var changes = new HookChangeWriter();
        var updater = await StoreAsync(false, changes);
        await updater.CreateAsync(NewUser("u1", OldEmail));
        var loaded = (await updater.GetAsync("u1"))!;
        loaded.Email = NewEmail;
        loaded.NormalizedEmail = NewEmail.ToUpperInvariant();
        var gate = changes.ParkAt("upsert:Users");
        var update = Task.Run(() => updater.UpdateAsync(loaded));
        await gate.WaitUntilReachedAsync();
        await (await StoreAsync(false, null)).DeleteAsync("u1");
        var cleanedUp = false;
        changes.On("delete:UserFirstNames", () =>
        {
            cleanedUp = true;
            throw new IOException("injected failure in the clean-up");
        });
        gate.Release();

        await Assert.ThrowsAsync<InvalidOperationException>(() => FinishAsync(update));
        Assert.True(cleanedUp);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAddressChangedWhileTheUserIsBeingDeleted_GoesWithThem(bool secured)
    {
        var updater = await StoreAsync(secured, null);
        await updater.CreateAsync(NewUser("u1", OldEmail));
        var deleting = new HookChangeWriter();
        var admin = await StoreAsync(secured, deleting);
        var deleteGate = deleting.ParkAt("delete:Users"); // the profile has been read, and is still there
        var delete = Task.Run(() => admin.DeleteAsync("u1"));
        await deleteGate.WaitUntilReachedAsync();

        var loaded = (await updater.GetAsync("u1"))!;
        loaded.Email = NewEmail;
        loaded.NormalizedEmail = NewEmail.ToUpperInvariant();
        loaded.FirstName = "Augusta";
        loaded.LastName = "King";
        loaded.Roles = ["auditor"];
        loaded.OrganizationId = "org2";
        await updater.UpdateAsync(loaded);
        deleteGate.Release();
        await FinishAsync(delete);

        Assert.Null(await updater.GetAsync("u1"));
        Assert.Empty(await IndexRowsAsync());
    }

    [Fact]
    public async Task AProfileWrittenDuringEveryAttempt_IsStillDeleted()
    {
        var other = await StoreAsync(false, null);
        await other.CreateAsync(NewUser("u1", OldEmail));
        var deleting = new HookChangeWriter();
        var admin = await StoreAsync(false, deleting);
        var stamps = 0;
        async Task StampAsync()
        {
            stamps++;
            await other.RecordFailedLoginAsync("u1", 1000, TimeSpan.FromMinutes(1));
            deleting.On("delete:UserLastNames", StampAsync); // each attempt removes the name rows again
        }
        deleting.On("delete:UserLastNames", StampAsync);

        await FinishAsync(admin.DeleteAsync("u1"));

        Assert.True(stamps > 2); // one attempt and its sweep would be two
        Assert.Null(await other.GetAsync("u1"));
        Assert.Empty(await IndexRowsAsync());
    }

    [Fact]
    public async Task AnUpdateRecordedOverTheDelete_IsFollowedByTheDeleteAgain()
    {
        var log = await ChangeLogAsync();
        var updater = await StoreAsync(false, log);
        await updater.CreateAsync(NewUser("u1", OldEmail));
        var updated = false;
        var hooks = new HookChangeWriter().On("delete:Users", async () => // recorded, and not yet made
        {
            var loaded = (await updater.GetAsync("u1"))!;
            loaded.FirstName = "Augusta";
            await updater.UpdateAsync(loaded);
            updated = true;
        });
        var admin = await StoreAsync(false, new BothChangeWriters(log, hooks));

        await FinishAsync(admin.DeleteAsync("u1"));

        Assert.True(updated);
        Assert.Null(await updater.GetAsync("u1"));
        Assert.Equal(["D"], await UserChangesAsync());
    }

    private sealed class BothChangeWriters(IChangeWriter first, IChangeWriter second) : IChangeWriter
    {
        public async Task WriteAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        {
            await first.WriteAsync(tableName, partitionKey, rowKey, ct);
            await second.WriteAsync(tableName, partitionKey, rowKey, ct);
        }

        public async Task WriteBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
        {
            await first.WriteBatchAsync(tableName, keys, ct);
            await second.WriteBatchAsync(tableName, keys, ct);
        }

        public async Task WriteUpsertAsync(string tableName, string partitionKey, string rowKey, CancellationToken ct = default)
        {
            await first.WriteUpsertAsync(tableName, partitionKey, rowKey, ct);
            await second.WriteUpsertAsync(tableName, partitionKey, rowKey, ct);
        }

        public async Task WriteUpsertBatchAsync(string tableName, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct = default)
        {
            await first.WriteUpsertBatchAsync(tableName, keys, ct);
            await second.WriteUpsertBatchAsync(tableName, keys, ct);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeleteBeatenToTheProfileByAnother_Finishes(bool secured)
    {
        var admin = await StoreAsync(secured, null);
        await admin.CreateAsync(NewUser("u1", OldEmail));
        var deleting = new HookChangeWriter();
        var first = await StoreAsync(secured, deleting);
        var gate = deleting.ParkAt("delete:Users");
        var delete = Task.Run(() => first.DeleteAsync("u1"));
        await gate.WaitUntilReachedAsync();

        await admin.DeleteAsync("u1");
        gate.Release();
        await FinishAsync(delete);

        Assert.Empty(await IndexRowsAsync());
    }
}

[Collection("Azurite")]
public sealed class TableUserUpdateDeleteRaceIndexTests(AzuriteFixture azurite) : UserUpdateDeleteRaceIndexTests
{
    private static readonly string[] IndexTables =
        ["Emails", "Logins", "ExtIds", "FirstNames", "LastNames", "EmailDomains", "EmailPrefixes", "Roles", "Orgs"];
    private readonly string _prefix = $"ur{Guid.NewGuid():N}";

    private Azure.Data.Tables.TableClient Table(string name) => AzureStores.Table(azurite.ConnectionString, _prefix + name);

    protected override Task<IUserStore> StoreAsync(bool secured, IChangeWriter? changes)
        => Task.FromResult<IUserStore>(new TableUserStore(
            Table("Users"), Table("Emails"), Table("Logins"), Table("ExtIds"), Table("FirstNames"), Table("LastNames"),
            EnvPartitioner.Live, changes,
            secured ? new GatedCipher() : null, secured ? new GatedTokenizer() : null,
            Table("EmailDomains"), Table("EmailPrefixes"), Table("Roles"), Table("Orgs")));

    protected override async Task<List<string>> IndexRowsAsync()
    {
        var rows = new List<string>();
        foreach (var name in IndexTables)
        {
            await foreach (var row in Table(name).QueryAsync<Azure.Data.Tables.TableEntity>())
                rows.Add($"{name} {row.PartitionKey}|{row.RowKey}");
        }
        return rows;
    }

    protected override Task<IChangeWriter> ChangeLogAsync()
        => Task.FromResult<IChangeWriter>(new TableChangeWriter(Table("Changes")));

    protected override async Task<List<string>> UserChangesAsync()
    {
        var ops = new List<string>();
        await foreach (var row in Table("Changes").QueryAsync<Azure.Data.Tables.TableEntity>(r => r.PartitionKey == "Users"))
            ops.Add(row.GetString("Op"));
        return ops;
    }
}

[Collection("Dynamo")]
public sealed class DynamoUserUpdateDeleteRaceIndexTests(DynamoFixture dynamo) : UserUpdateDeleteRaceIndexTests
{
    private static readonly string[] IndexTables =
        ["Emails", "Logins", "ExtIds", "FirstNames", "LastNames", "EmailDomains", "EmailPrefixes"];
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"ur{Guid.NewGuid():N}";

    private async Task<DynamoTable> TableAsync(string name)
    {
        await DynamoTableProvisioner.EnsureTableAsync(_db, _prefix + name);
        return new DynamoTable(_db, _prefix + name);
    }

    [Fact]
    public async Task DeleteIfVersion_TreatsAnItemWithNoVersionAsItsOwnVersion()
    {
        var table = await TableAsync("Cas");
        var item = new Dictionary<string, AttributeValue> { ["pk"] = new() { S = "k" }, ["sk"] = new() { S = "s" } };
        await table.PutAsync(item);
        Assert.False(await table.DeleteIfVersionAsync("k", "s", 3));
        Assert.True(await table.DeleteIfVersionAsync("k", "s", null));
        Assert.False(await table.DeleteIfVersionAsync("k", "s", null));

        item["_v"] = new() { N = "3" };
        await table.PutAsync(item);
        Assert.False(await table.DeleteIfVersionAsync("k", "s", null));
        Assert.False(await table.DeleteIfVersionAsync("k", "s", 2));
        Assert.True(await table.DeleteIfVersionAsync("k", "s", 3));
        Assert.False(await table.DeleteIfVersionAsync("k", "s", 3));
    }

    protected override async Task<IUserStore> StoreAsync(bool secured, IChangeWriter? changes)
        => new DynamoUserStore(await TableAsync("Users"), await TableAsync("Emails"), await TableAsync("Logins"),
            await TableAsync("ExtIds"), await TableAsync("FirstNames"), await TableAsync("LastNames"),
            EnvPartitioner.Live, changes, await TableAsync("EmailDomains"), await TableAsync("EmailPrefixes"),
            secured ? new GatedCipher() : null, secured ? new GatedTokenizer() : null);

    protected override async Task<List<string>> IndexRowsAsync()
    {
        var rows = new List<string>();
        foreach (var name in IndexTables)
        {
            await foreach (var item in (await TableAsync(name)).ScanAsync())
                rows.Add($"{name} {item["pk"].S}|{item["sk"].S}");
        }
        return rows;
    }

    protected override async Task<IChangeWriter> ChangeLogAsync()
        => new DynamoChangeWriter(await TableAsync("Changes"));

    protected override async Task<List<string>> UserChangesAsync()
    {
        var ops = new List<string>();
        await foreach (var item in (await TableAsync("Changes")).ScanAsync())
            if (item["pk"].S == "Users") ops.Add(item["op"].S);
        return ops;
    }
}

public sealed class SqlUserUpdateDeleteRaceIndexTests : UserUpdateDeleteRaceIndexTests, IAsyncLifetime
{
    private static readonly string[] IndexTables =
    [
        "UserEmails", "UserLogins", "UserExternalIds", "UserFirstNames", "UserLastNames", "UserEmailDomains",
        "UserEmailLocalPrefixes",
    ];
    private SqlDataSource _source = null!;
    public Task InitializeAsync() { _source = SqlTestSource.Sqlite(); return Task.CompletedTask; }
    public async Task DisposeAsync() => await _source.DisposeAsync();

    private async Task<SqlTable> TableAsync(string name)
    {
        await _source.EnsureTableAsync(name);
        return new SqlTable(_source, name);
    }

    protected override async Task<IUserStore> StoreAsync(bool secured, IChangeWriter? changes)
        => new SqlUserStore(await TableAsync("Users"), await TableAsync("UserEmails"), await TableAsync("UserLogins"),
            await TableAsync("UserExternalIds"), await TableAsync("UserFirstNames"), await TableAsync("UserLastNames"),
            EnvPartitioner.Live, changes, await TableAsync("UserEmailDomains"),
            await TableAsync("UserEmailLocalPrefixes"),
            secured ? new GatedCipher() : null, secured ? new GatedTokenizer() : null);

    protected override async Task<List<string>> IndexRowsAsync()
    {
        var rows = new List<string>();
        foreach (var name in IndexTables)
        {
            var page = await (await TableAsync(name)).ScanPageAsync(new SqlKeyFilter(), null, 1000);
            rows.AddRange(page.Rows.Select(r => $"{name} {r.Pk}|{r.Sk}"));
        }
        return rows;
    }

    protected override async Task<IChangeWriter> ChangeLogAsync()
        => new SqlChangeWriter(await TableAsync("Changes"));

    protected override async Task<List<string>> UserChangesAsync()
    {
        var page = await (await TableAsync("Changes")).ScanPageAsync(new SqlKeyFilter(), null, 1000);
        return page.Rows.Where(r => r.Pk == "Users").Select(r => r.GetStr("op")!).ToList();
    }
}
