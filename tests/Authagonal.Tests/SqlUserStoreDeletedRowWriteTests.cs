using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// A user write that loses a race with a delete or a deactivation must not undo it (SQL, on SQLite
/// in-memory). A second store instance writes while the first is parked part-way through a method.
/// </summary>
public sealed class SqlUserStoreDeletedRowWriteTests : IAsyncLifetime
{
    private static readonly string[] IndexTables =
        ["UserEmails", "UserLogins", "UserExternalIds", "UserFirstNames", "UserLastNames", "UserEmailDomains",
         "UserEmailLocalPrefixes"];

    private SqlDataSource _source = null!;
    public Task InitializeAsync() { _source = SqlTestSource.Sqlite(); return Task.CompletedTask; }
    public async Task DisposeAsync() => await _source.DisposeAsync();

    private async Task<SqlTable> TableAsync(string name)
    {
        await _source.EnsureTableAsync(name);
        return new SqlTable(_source, name);
    }

    private async Task<SqlUserStore> StoreAsync(IFieldCipher? cipher = null, IChangeWriter? changes = null)
        => new(await TableAsync("Users"), await TableAsync("UserEmails"), await TableAsync("UserLogins"),
            await TableAsync("UserExternalIds"), await TableAsync("UserFirstNames"), await TableAsync("UserLastNames"),
            EnvPartitioner.Live, changes, await TableAsync("UserEmailDomains"),
            await TableAsync("UserEmailLocalPrefixes"), cipher);

    private async Task<List<string>> IndexRowsAsync()
    {
        var rows = new List<string>();
        foreach (var name in IndexTables)
        {
            var page = await (await TableAsync(name)).ScanPageAsync(new SqlKeyFilter(), null, 1000);
            rows.AddRange(page.Rows.Select(r => $"{name} {r.Pk}|{r.Sk}"));
        }
        return rows;
    }

    private static AuthUser NewUser() => new()
    {
        Id = "u1", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST", FirstName = "Ada",
        LastName = "Lovelace", PasswordHash = "hash-v1", SecurityStamp = "stamp-v1", LockoutEnabled = true,
        IsActive = true, CreatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task UpdateAsync_DoesNotResurrect_UserDeletedMidUpdate()
    {
        var slow = new GatedCipher();
        var updater = await StoreAsync(slow);
        var admin = await StoreAsync(new GatedCipher());
        await updater.CreateAsync(NewUser());

        var loaded = (await updater.GetAsync("u1"))!;
        loaded.FirstName = "Augusta";
        slow.Gate.Arm();
        var update = Task.Run(() => updater.UpdateAsync(loaded));
        await slow.Gate.WaitUntilReachedAsync();

        await admin.DeleteAsync("u1");
        slow.Gate.Release();

        await Assert.ThrowsAsync<UserNotFoundException>(() => update.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Null(await admin.GetAsync("u1"));
        Assert.Empty(await IndexRowsAsync());
    }

    [Fact]
    public async Task LoginStamps_OfADeletedUser_CreateNothing()
    {
        var store = await StoreAsync(new GatedCipher());
        await store.CreateAsync(NewUser());
        await store.DeleteAsync("u1");

        await store.RecordSuccessfulLoginAsync("u1", "hash-v2");
        await store.RecordFailedLoginAsync("u1", 5, TimeSpan.FromMinutes(5));

        Assert.Null(await store.GetAsync("u1"));
        Assert.Empty(await IndexRowsAsync());
    }

    [Fact]
    public async Task Reindex_DoesNotRevert_ConcurrentDeactivation()
    {
        await (await StoreAsync()).CreateAsync(NewUser());
        var slow = new GatedCipher();
        var backfill = await StoreAsync(slow);
        var scim = await StoreAsync(new GatedCipher());

        slow.Gate.Arm();
        var reindex = Task.Run(() => backfill.ReindexUserAsync("u1"));
        await slow.Gate.WaitUntilReachedAsync();

        var user = (await scim.GetAsync("u1"))!;
        user.IsActive = false;
        user.PasswordHash = "hash-v2";
        user.SecurityStamp = "stamp-v2";
        await scim.UpdateAsync(user);

        slow.Gate.Release();
        await reindex.WaitAsync(TimeSpan.FromSeconds(30));

        var after = (await scim.GetAsync("u1"))!;
        Assert.False(after.IsActive, "backfill reverted the deactivation");
        Assert.Equal("hash-v2", after.PasswordHash);
        Assert.Equal("stamp-v2", after.SecurityStamp);
    }

    [Fact]
    public async Task Reindex_DoesNotRecreate_ConcurrentlyDeletedUser()
    {
        await (await StoreAsync()).CreateAsync(NewUser());
        var slow = new GatedCipher();
        var backfill = await StoreAsync(slow);
        var admin = await StoreAsync(new GatedCipher());

        slow.Gate.Arm();
        var reindex = Task.Run(() => backfill.ReindexUserAsync("u1"));
        await slow.Gate.WaitUntilReachedAsync();

        await admin.DeleteAsync("u1");
        slow.Gate.Release();
        await reindex.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await admin.GetAsync("u1"));
        Assert.Empty(await IndexRowsAsync());
    }

    [Fact]
    public async Task Delete_LeavesNoIndexRows_WhenTheBackfillRunsBeforeTheProfileRowGoes()
    {
        await (await StoreAsync()).CreateAsync(NewUser());
        var slow = new GatedChangeWriter("Users");
        var admin = await StoreAsync(new GatedCipher(), slow);

        slow.Gate.Arm();
        var delete = Task.Run(() => admin.DeleteAsync("u1"));
        await slow.Gate.WaitUntilReachedAsync();

        await (await StoreAsync(new GatedCipher())).ReindexUserAsync("u1");
        slow.Gate.Release();
        await delete.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await admin.GetAsync("u1"));
        Assert.Empty(await IndexRowsAsync());
    }
}
