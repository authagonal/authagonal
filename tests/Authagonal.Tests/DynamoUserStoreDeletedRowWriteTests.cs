using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// A user write that loses a race with a delete or a deactivation must not undo it (DynamoDB). A cipher
/// that parks in <c>ProtectAsync</c> lets a second store instance write between a method's read and its write.
/// </summary>
[Collection("Dynamo")]
public sealed class DynamoUserStoreDeletedRowWriteTests(DynamoFixture dynamo)
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();

    private readonly List<DynamoTable> _indexTables = [];

    private async Task<Func<IFieldCipher?, IChangeWriter?, DynamoUserStore>> TablesAsync()
    {
        var prefix = $"del{Guid.NewGuid():N}";
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(_db, $"{prefix}{name}");
            return new DynamoTable(_db, $"{prefix}{name}");
        }
        var users = await T("Users");
        var emails = await T("Emails");
        var logins = await T("Logins");
        var extIds = await T("ExtIds");
        var firsts = await T("FirstNames");
        var lasts = await T("LastNames");
        var domains = await T("EmailDomains");
        var locals = await T("EmailLocalPrefixes");
        _indexTables.AddRange([emails, logins, extIds, firsts, lasts, domains, locals]);
        return (cipher, changes) => new DynamoUserStore(users, emails, logins, extIds, firsts, lasts, EnvPartitioner.Live,
            changes, userEmailDomains: domains, userEmailLocalPrefixes: locals, fieldCipher: cipher);
    }

    private async Task<List<string>> IndexRowsAsync()
    {
        var rows = new List<string>();
        foreach (var table in _indexTables)
        {
            await foreach (var item in table.ScanAsync())
                rows.Add($"{item["pk"].S}|{item["sk"].S}");
        }
        return rows;
    }

    private static AuthUser NewUser() => new()
    {
        Id = "u1", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST",
        FirstName = "Ada", LastName = "Lovelace", IsActive = true, PasswordHash = "hash-v1",
        SecurityStamp = "stamp-v1", CreatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task UpdateAsync_DoesNotResurrect_UserDeletedMidUpdate()
    {
        var store = await TablesAsync();
        var slow = new GatedCipher();
        var updater = store(slow, null);
        var admin = store(new GatedCipher(), null);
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
        Assert.Null(await admin.FindByEmailAsync("ada@acme.test"));
    }

    [Fact]
    public async Task Reindex_DoesNotRecreate_ConcurrentlyDeletedUser()
    {
        var store = await TablesAsync();
        await store(null, null).CreateAsync(NewUser());
        var slow = new GatedCipher();
        var backfill = store(slow, null);
        var admin = store(new GatedCipher(), null);

        slow.Gate.Arm();
        var reindex = Task.Run(() => backfill.ReindexUserAsync("u1"));
        await slow.Gate.WaitUntilReachedAsync();
        await admin.DeleteAsync("u1");
        slow.Gate.Release();
        await reindex.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await admin.GetAsync("u1"));
        Assert.Null(await admin.FindByEmailAsync("ada@acme.test"));
    }

    [Fact]
    public async Task Reindex_KeepsConcurrentDeactivation_AndSucceeds()
    {
        var store = await TablesAsync();
        await store(null, null).CreateAsync(NewUser());
        var slow = new GatedCipher();
        var backfill = store(slow, null);
        var scim = store(new GatedCipher(), null);

        slow.Gate.Arm();
        var reindex = Task.Run(() => backfill.ReindexUserAsync("u1"));
        await slow.Gate.WaitUntilReachedAsync();
        var u = (await scim.GetAsync("u1"))!;
        u.IsActive = false;
        u.PasswordHash = "hash-v2";
        u.SecurityStamp = "stamp-v2";
        await scim.UpdateAsync(u);
        slow.Gate.Release();
        await reindex.WaitAsync(TimeSpan.FromSeconds(30));

        var after = (await scim.GetAsync("u1"))!;
        Assert.False(after.IsActive);
        Assert.Equal("hash-v2", after.PasswordHash);
        Assert.Equal("stamp-v2", after.SecurityStamp);
    }

    [Fact]
    public async Task LoginStamps_OfADeletedUser_CreateNothing()
    {
        var store = (await TablesAsync())(new GatedCipher(), null);
        await store.CreateAsync(NewUser());
        await store.DeleteAsync("u1");

        await store.RecordSuccessfulLoginAsync("u1", "hash-v2");
        await store.RecordFailedLoginAsync("u1", 5, TimeSpan.FromMinutes(5));

        Assert.Null(await store.GetAsync("u1"));
        Assert.Empty(await IndexRowsAsync());
    }

    [Fact]
    public async Task Delete_LeavesNoIndexRows_WhenTheBackfillRunsBeforeTheProfileItemGoes()
    {
        var store = await TablesAsync();
        await store(null, null).CreateAsync(NewUser());
        var slow = new GatedChangeWriter("Users");
        var admin = store(new GatedCipher(), slow);

        slow.Gate.Arm();
        var delete = Task.Run(() => admin.DeleteAsync("u1"));
        await slow.Gate.WaitUntilReachedAsync();

        await store(new GatedCipher(), null).ReindexUserAsync("u1");
        slow.Gate.Release();
        await delete.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(await admin.GetAsync("u1"));
        Assert.Empty(await IndexRowsAsync());
    }
}
