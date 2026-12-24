using Authagonal.AzureProvider.Entities;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// A user write that loses a race with a delete or a deactivation must not undo it (Azure Tables). A
/// second store instance over the same tables writes while the first is parked part-way through a method.
/// </summary>
[Collection("Azurite")]
public sealed class UserStoreDeletedRowWriteTests(AzuriteFixture azurite)
{
    private readonly string _prefix = $"del{Guid.NewGuid():N}";

    private TableUserStore Store(GatedCipher? cipher = null, GatedTokenizer? tokenizer = null, GatedChangeWriter? changes = null)
        => AzureStores.UserStore(azurite.ConnectionString, _prefix, cipher, tokenizer, changes);

    private TableUserStore Secured(GatedChangeWriter? changes = null) => Store(new GatedCipher(), new GatedTokenizer(), changes);

    private Task<List<string>> IndexRowsAsync() => AzureStores.UserIndexRowsAsync(azurite.ConnectionString, _prefix);

    private async Task<UserEntity?> ProfileRowAsync()
    {
        var table = AzureStores.Table(azurite.ConnectionString, _prefix + "Users");
        var row = await table.GetEntityIfExistsAsync<UserEntity>("u1", UserEntity.ProfileRowKey);
        return row.HasValue ? row.Value : null;
    }

    private static AuthUser NewUser() => new()
    {
        Id = "u1", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST",
        FirstName = "Ada", LastName = "Lovelace", IsActive = true, PasswordHash = "hash-v1",
        SecurityStamp = "stamp-v1", Roles = ["admin"], CreatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task UpdateAsync_DoesNotResurrect_UserDeletedMidUpdate()
    {
        var slow = new GatedCipher();
        var updater = Store(slow, new GatedTokenizer());
        var admin = Secured();
        await updater.CreateAsync(NewUser());

        var loaded = (await updater.GetAsync("u1"))!;
        loaded.FirstName = "Augusta";
        slow.Gate.Arm();
        var update = Task.Run(() => updater.UpdateAsync(loaded));
        await slow.Gate.WaitUntilReachedAsync(); // read the row, not yet replaced it

        await admin.DeleteAsync("u1");
        slow.Gate.Release();

        await Assert.ThrowsAsync<UserNotFoundException>(() => update.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Null(await ProfileRowAsync());
        Assert.Empty(await IndexRowsAsync());
    }

    [Fact]
    public async Task UpdateAsync_OfADeletedUser_Throws_AndCreatesNothing()
    {
        var store = Secured();
        await store.CreateAsync(NewUser());
        var snapshot = (await store.GetAsync("u1"))!;
        await store.DeleteAsync("u1");

        var ex = await Assert.ThrowsAsync<UserNotFoundException>(() => store.UpdateAsync(snapshot));

        Assert.Equal("u1", ex.UserId);
        Assert.Null(await ProfileRowAsync());
        Assert.Empty(await IndexRowsAsync());
    }

    [Fact]
    public async Task LoginStamps_OfADeletedUser_CreateNothing()
    {
        var store = Secured();
        await store.CreateAsync(NewUser());
        await store.DeleteAsync("u1");

        await store.RecordSuccessfulLoginAsync("u1", "hash-v2");
        await store.RecordFailedLoginAsync("u1", 5, TimeSpan.FromMinutes(5));

        Assert.Null(await ProfileRowAsync());
        Assert.Empty(await IndexRowsAsync());
    }

    [Fact]
    public async Task Reindex_DoesNotRevert_ConcurrentDeactivation()
    {
        await Store().CreateAsync(NewUser()); // plaintext row awaiting the backfill
        var slow = new GatedCipher();
        var backfill = Store(slow, new GatedTokenizer());
        var scim = Secured();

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
    public async Task Reindex_StillIndexesTheUser_WhenALoginStampLandsMidPass()
    {
        await Store().CreateAsync(NewUser());
        var slow = new GatedCipher();
        var backfill = Store(slow, new GatedTokenizer());
        var signIn = Secured();

        slow.Gate.Arm();
        var reindex = Task.Run(() => backfill.ReindexUserAsync("u1"));
        await slow.Gate.WaitUntilReachedAsync();

        // Moves the row's ETag without protecting or indexing anything.
        await signIn.RecordSuccessfulLoginAsync("u1");

        slow.Gate.Release();
        await reindex.WaitAsync(TimeSpan.FromSeconds(30));

        var row = (await ProfileRowAsync())!;
        Assert.StartsWith(GatedCipher.Prefix, row.Email);
        Assert.DoesNotContain(await IndexRowsAsync(), r => r.Contains("ACME.TEST", StringComparison.Ordinal));
        Assert.NotNull(await signIn.FindByEmailAsync("ada@acme.test"));
    }

    [Fact]
    public async Task Reindex_DoesNotRecreate_ConcurrentlyDeletedUser()
    {
        await Store().CreateAsync(NewUser());
        var slow = new GatedCipher();
        var backfill = Store(slow, new GatedTokenizer());
        var admin = Secured();

        slow.Gate.Arm();
        var reindex = Task.Run(() => backfill.ReindexUserAsync("u1"));
        await slow.Gate.WaitUntilReachedAsync();

        await admin.DeleteAsync("u1");
        slow.Gate.Release();
        await reindex.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await ProfileRowAsync());
        Assert.Null(await admin.FindByEmailAsync("ada@acme.test"));
    }

    [Fact]
    public async Task Reindex_LeavesNoIndexRows_WhenTheUserIsDeletedBetweenItsProfileAndIndexWrites()
    {
        await Store().CreateAsync(NewUser());
        var slow = new GatedTokenizer();
        var backfill = Store(new GatedCipher(), slow);
        var admin = Secured();

        slow.Gate.Arm();
        var reindex = Task.Run(() => backfill.ReindexUserAsync("u1"));
        await slow.Gate.WaitUntilReachedAsync();
        Assert.StartsWith(GatedCipher.Prefix, (await ProfileRowAsync())!.Email); // past the profile write

        await admin.DeleteAsync("u1");
        slow.Gate.Release();
        await reindex.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await ProfileRowAsync());
        Assert.Empty(await IndexRowsAsync());
    }

    [Fact]
    public async Task Delete_LeavesNoIndexRows_WhenTheBackfillRunsBeforeTheProfileRowGoes()
    {
        await Store().CreateAsync(NewUser());
        var slow = new GatedChangeWriter("Users");
        var admin = Secured(slow);

        slow.Gate.Arm();
        var delete = Task.Run(() => admin.DeleteAsync("u1"));
        await slow.Gate.WaitUntilReachedAsync(); // index rows removed, profile row still there

        await Secured().ReindexUserAsync("u1");
        slow.Gate.Release();
        await delete.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await ProfileRowAsync());
        Assert.Empty(await IndexRowsAsync());
    }
}
