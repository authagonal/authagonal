using System.Security.Cryptography;
using System.Text;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// The first-name and last-name indexes put the whole name in the sort key, which DynamoDB holds to 1024 bytes of
/// UTF-8. A name that does not fit is cut there; the account still saves, is found and is cleaned up.
/// </summary>
[Collection("Dynamo")]
public sealed class DynamoLongNameIndexTests(DynamoFixture dynamo)
{
    private readonly string _prefix = $"ln{Guid.NewGuid():N}"[..16];
    private readonly Amazon.DynamoDBv2.IAmazonDynamoDB _db = dynamo.CreateClient();

    private async Task<DynamoTable> TableAsync(string name)
    {
        await DynamoTableProvisioner.EnsureTableAsync(_db, _prefix + name);
        return new DynamoTable(_db, _prefix + name);
    }

    private async Task<DynamoUserStore> StoreAsync(bool changeLog, IIndexTokenizer? tokenizer = null)
        => await StoreAsync(changeLog ? new DynamoChangeWriter(await TableAsync("Changes")) : null, tokenizer);

    private async Task<DynamoUserStore> StoreAsync(IChangeWriter? changes, IIndexTokenizer? tokenizer = null)
        => new(await TableAsync("Users"), await TableAsync("Emails"), await TableAsync("Logins"),
            await TableAsync("ExtIds"), await TableAsync("FirstNames"), await TableAsync("LastNames"),
            EnvPartitioner.Live, changes, indexTokenizer: tokenizer);

    private static AuthUser NewUser(string first, string last)
    {
        var id = Guid.NewGuid().ToString("N");
        return new AuthUser
        {
            Id = id, Email = $"{id}@zz.test", NormalizedEmail = $"{id}@zz.test".ToUpperInvariant(),
            FirstName = first, LastName = last, CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    private async Task<List<string>> SortKeysAsync(string table)
    {
        var keys = new List<string>();
        await foreach (var item in (await TableAsync(table)).ScanAsync())
            keys.Add(item["sk"].S);
        return keys;
    }

    private static async Task<bool> FindsAsync(DynamoUserStore store, string query, string id)
        => (await store.SearchAsync(query)).Any(u => u.Id == id);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAccountWithAVeryLongName_Saves_IsFound_AndIsDeleted(bool changeLog)
    {
        var store = await StoreAsync(changeLog);
        // Characters of two and of four bytes, so a cut has to count bytes and land between characters.
        var first = "Q" + new string('ü', 700);
        var last = "W" + string.Concat(Enumerable.Repeat("\U0001F600", 300));
        var user = NewUser(first, last);

        await store.CreateAsync(user);

        Assert.Equal(user.Id, (await store.GetAsync(user.Id))?.Id);
        Assert.True(await FindsAsync(store, first[..40], user.Id));
        Assert.True(await FindsAsync(store, last[..41], user.Id));
        foreach (var (table, name) in new[] { ("FirstNames", first), ("LastNames", last) })
        {
            var key = Assert.Single(await SortKeysAsync(table));
            Assert.EndsWith($"|{user.Id}", key);
            var kept = key[..^(user.Id.Length + 1)];
            Assert.StartsWith(kept, name.ToUpperInvariant(), StringComparison.Ordinal);
            // No half of a surrogate pair is kept.
            Assert.False(char.IsHighSurrogate(kept[^1]));
            Assert.InRange(Encoding.UTF8.GetByteCount(key), 1015, 1024);
        }

        var renamed = (await store.GetAsync(user.Id))!;
        renamed.FirstName = "R" + new string('é', 900);
        await store.UpdateAsync(renamed);
        Assert.True(await FindsAsync(store, renamed.FirstName[..40], user.Id));
        Assert.Single(await SortKeysAsync("FirstNames"));

        await store.DeleteAsync(user.Id);

        Assert.Null(await store.GetAsync(user.Id));
        Assert.Empty(await SortKeysAsync("FirstNames"));
        Assert.Empty(await SortKeysAsync("LastNames"));
    }

    // DynamoDB refuses a begins_with value longer than the 1024 bytes a sort key holds. No name key can begin with
    // one, so the name indexes are not asked, and the id and address lookups still answer.
    [Fact]
    public async Task ASearchLongerThanASortKey_IsAnsweredByTheOtherLookups()
    {
        var store = await StoreAsync(changeLog: false);
        var user = NewUser("Ada", "Lovelace");
        user.Email = $"{new string('e', 1100)}@zz.test";
        user.NormalizedEmail = user.Email.ToUpperInvariant();
        await store.CreateAsync(user);

        Assert.True(await FindsAsync(store, user.Email, user.Id));
        // Counted in bytes: 513 characters of two bytes each are over, 1024 of one byte are not.
        Assert.Empty(await store.SearchAsync(new string('ü', 513)));
        Assert.Empty(await store.SearchAsync(new string('q', 1024)));
    }

    // The longest name whose row could be written before keeps that row's key: 1024 bytes less the id and the
    // separator, and with a change log, which joins the partition key to it, less those too.
    [Theory]
    [InlineData(false, 991)]
    [InlineData(true, 988)]
    public async Task ANameThatFits_IsKeyedWhole(bool changeLog, int length)
    {
        var store = await StoreAsync(changeLog);
        var user = NewUser(new string('a', length), new string('b', length + 1));

        await store.CreateAsync(user);

        Assert.Equal($"{new string('A', length)}|{user.Id}", Assert.Single(await SortKeysAsync("FirstNames")));
        Assert.Equal($"{new string('B', Math.Min(length + 1, changeLog ? 988 : 991))}|{user.Id}",
            Assert.Single(await SortKeysAsync("LastNames")));
        await store.DeleteAsync(user.Id);
        Assert.Empty(await SortKeysAsync("FirstNames"));
        Assert.Empty(await SortKeysAsync("LastNames"));
    }

    // 1000 bytes each, alike in all but the last character, so both are cut to one row key.
    private static readonly string LongFirst = new string('q', 999) + "x";
    private static readonly string LongLast = new string('w', 999) + "x";

    private static string LastCharacterChanged(string name) => name[..^1] + "y";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ARenameToANameCutToTheSameKey_IsStillFound(bool changeLog, bool tokenized)
    {
        var store = await StoreAsync(changeLog, tokenized ? new PrefixTokenizer() : null);
        var user = NewUser(LongFirst, LongLast);
        await store.CreateAsync(user);

        var renamed = (await store.GetAsync(user.Id))!;
        renamed.FirstName = LastCharacterChanged(LongFirst);
        renamed.LastName = LastCharacterChanged(LongLast);
        await store.UpdateAsync(renamed);

        Assert.True(await FindsAsync(store, LongFirst[..40], user.Id), "first name");
        Assert.True(await FindsAsync(store, LongLast[..40], user.Id), "last name");

        await store.DeleteAsync(user.Id);

        Assert.Empty(await SortKeysAsync("FirstNames"));
        Assert.Empty(await SortKeysAsync("LastNames"));
    }

    // The backfill removes what it wrote for a name that changed under it, which is not the row the new name holds.
    [Fact]
    public async Task ABackfill_OverARenameToANameCutToTheSameKey_KeepsTheRow()
    {
        var store = await StoreAsync(changeLog: true);
        var user = NewUser(LongFirst, LongLast);
        await store.CreateAsync(user);

        var changes = new HookChangeWriter();
        List<string>? first = null, last = null;
        changes.On("upsert:UserFirstNames", async () =>
        {
            var renamed = (await store.GetAsync(user.Id))!;
            renamed.FirstName = LastCharacterChanged(LongFirst);
            renamed.LastName = LastCharacterChanged(LongLast);
            await store.UpdateAsync(renamed);
            // The backfill's next write of the profile: after its removals, before its index writes.
            changes.On("upsert:Users", async () =>
            {
                first = await SortKeysAsync("FirstNames");
                last = await SortKeysAsync("LastNames");
            });
        });

        await (await StoreAsync(changes)).ReindexUserAsync(user.Id);

        Assert.Single(first!);
        Assert.Single(last!);
    }

    // A name of 989 to 991 bytes whose save stopped at the change log, before names were cut, left its row under the
    // whole name. The change log cannot hold that key, so the row goes without a record.
    [Theory]
    [InlineData(989, false, false)]
    [InlineData(991, false, false)]
    [InlineData(989, true, false)]
    [InlineData(991, true, false)]
    [InlineData(989, false, true)]
    [InlineData(991, true, true)]
    public async Task ARowUnderTheWholeName_GoesWithARenameOrADelete(int length, bool delete, bool tokenized)
    {
        var user = NewUser(new string('q', length), new string('w', length));
        await (await StoreAsync(changeLog: true)).CreateAsync(user);
        foreach (var (table, name) in new[] { ("FirstNames", user.FirstName!), ("LastNames", user.LastName!) })
        {
            var rows = await TableAsync(table);
            var upper = name.ToUpperInvariant();
            await rows.DeleteAsync(upper[..2], Assert.Single(await SortKeysAsync(table)));
            var whole = Dyn.Item(upper[..2], $"{upper}|{user.Id}");
            whole.PutS("userId", user.Id);
            await rows.PutAsync(whole);
        }
        var store = await StoreAsync(changeLog: true, tokenized ? new PrefixTokenizer() : null);

        if (delete)
        {
            await store.DeleteAsync(user.Id);
        }
        else
        {
            var renamed = (await store.GetAsync(user.Id))!;
            renamed.FirstName = "Zed";
            renamed.LastName = "Zee";
            await store.UpdateAsync(renamed);
        }

        Assert.DoesNotContain(await SortKeysAsync("FirstNames"), k => k.StartsWith("QQ", StringComparison.Ordinal));
        Assert.DoesNotContain(await SortKeysAsync("LastNames"), k => k.StartsWith("WW", StringComparison.Ordinal));
    }

    private sealed class PrefixTokenizer : IIndexTokenizer
    {
        public Task<string> TokenizeAsync(string value, CancellationToken ct = default)
            => Task.FromResult("tok_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))));

        public async Task<IReadOnlyList<string>> TokenizeBatchAsync(IReadOnlyList<string> values, CancellationToken ct = default)
        {
            var tokens = new List<string>(values.Count);
            foreach (var value in values) tokens.Add(await TokenizeAsync(value, ct));
            return tokens;
        }
    }
}
