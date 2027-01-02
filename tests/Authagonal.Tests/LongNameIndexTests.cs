using Authagonal.AzureProvider;
using Authagonal.AzureProvider.Entities;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// The first-name and last-name indexes put the whole name in the row key, which Azure Table holds to 1024
/// characters. A name that does not fit is cut there; the account still saves, is found and is cleaned up.
/// </summary>
public sealed class LongNameIndexTests(LongKeyAzuriteFixture azurite) : IClassFixture<LongKeyAzuriteFixture>
{
    private readonly string _prefix = $"ln{Guid.NewGuid():N}";

    private TableUserStore Store(GatedTokenizer? tokenizer = null)
        => AzureStores.UserStore(azurite.ConnectionString, _prefix, tokenizer: tokenizer,
            changes: new TableChangeWriter(AzureStores.Table(azurite.ConnectionString, _prefix + "Changes")));

    private static AuthUser NewUser(string? first = "Alice", string? last = "Zed")
    {
        var id = Guid.NewGuid().ToString("N");
        return new AuthUser
        {
            Id = id, Email = $"{id}@zz.test", NormalizedEmail = $"{id}@zz.test".ToUpperInvariant(),
            FirstName = first, LastName = last, IsActive = true, SecurityStamp = "stamp-v1",
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    private async Task<List<TableEntity>> RowsAsync(bool lastName)
    {
        var rows = new List<TableEntity>();
        var table = AzureStores.Table(azurite.ConnectionString, _prefix + (lastName ? "LastNames" : "FirstNames"));
        await foreach (var row in table.QueryAsync<TableEntity>())
            rows.Add(row);
        return rows;
    }

    private static async Task RenameAsync(TableUserStore store, string id, bool lastName, string name)
    {
        var user = (await store.GetAsync(id))!;
        if (lastName) user.LastName = name; else user.FirstName = name;
        await store.UpdateAsync(user);
    }

    private static async Task<bool> FindsAsync(TableUserStore store, string query, string id)
        => (await store.SearchAsync(query)).Any(u => u.Id == id);

    private static void AssertOneCutRow(List<TableEntity> rows, string name, string userId)
    {
        var row = Assert.Single(rows);
        Assert.EndsWith($"|{userId}", row.RowKey);
        var part = row.RowKey[..^(userId.Length + 1)];
        Assert.StartsWith(part, name.ToUpperInvariant(), StringComparison.Ordinal);
        Assert.InRange(row.RowKey.Length, 1020, 1024);
    }

    [Theory]
    [InlineData(false, 600)]
    [InlineData(true, 600)]
    [InlineData(false, 1200)]
    [InlineData(true, 1200)]
    public async Task ARenameToAVeryLongName_Saves_AndLeavesNoStaleRow(bool lastName, int length)
    {
        var store = Store();
        var user = NewUser("Alice", "Alice");
        await store.CreateAsync(user);
        var name = new string('b', length);

        await RenameAsync(store, user.Id, lastName, name);

        var row = Assert.Single(await RowsAsync(lastName));
        if (length == 600) Assert.Equal($"{name.ToUpperInvariant()}|{user.Id}", row.RowKey);
        else AssertOneCutRow([row], name, user.Id);
        Assert.True(await FindsAsync(store, name, user.Id));
        // A backup reads the row's keys from these columns, whatever the log row is keyed by.
        var logged = new List<string?>();
        var log = AzureStores.Table(azurite.ConnectionString, _prefix + "Changes");
        await foreach (var entry in log.QueryAsync<TableEntity>(e => e.PartitionKey == (lastName ? "UserLastNames" : "UserFirstNames")))
            logged.Add(entry.GetString("OrigRK"));
        Assert.Contains(row.RowKey, logged);

        await RenameAsync(store, user.Id, lastName, "Carol");
        Assert.Equal($"CAROL|{user.Id}", Assert.Single(await RowsAsync(lastName)).RowKey);

        await RenameAsync(store, user.Id, lastName, name);
        await store.DeleteAsync(user.Id);
        Assert.Empty(await AzureStores.UserIndexRowsAsync(azurite.ConnectionString, _prefix));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAccountCreatedWithAVeryLongName_IsFoundAndDeleted(bool lastName)
    {
        var store = Store();
        var name = new string('m', 2000);
        var user = lastName ? NewUser("Alice", name) : NewUser(name, "Zed");

        await store.CreateAsync(user);

        AssertOneCutRow(await RowsAsync(lastName), name, user.Id);
        Assert.True(await FindsAsync(store, "mm", user.Id));
        await store.ReindexUserAsync(user.Id);
        AssertOneCutRow(await RowsAsync(lastName), name, user.Id);

        await store.DeleteAsync(user.Id);
        Assert.Empty(await AzureStores.UserIndexRowsAsync(azurite.ConnectionString, _prefix));
    }

    [Fact]
    public async Task RenamingBetweenTwoNamesCutToOneKey_KeepsTheRow()
    {
        var store = Store();
        var shared = new string('c', 1100);
        var user = NewUser(shared + "one");
        await store.CreateAsync(user);

        await RenameAsync(store, user.Id, lastName: false, shared + "two");

        AssertOneCutRow(await RowsAsync(lastName: false), shared, user.Id);
        Assert.True(await FindsAsync(store, "cc", user.Id));
        await store.DeleteAsync(user.Id);
        Assert.Empty(await AzureStores.UserIndexRowsAsync(azurite.ConnectionString, _prefix));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASearchLongerThanTheCut_FindsOnlyTheNamesThatMatch(bool lastName)
    {
        var store = Store();
        var longName = new string('d', 995) + "first";
        var otherName = new string('d', 995) + "other";
        var shortName = new string('d', 100);
        AuthUser Named(string name) => lastName ? NewUser("Alice", name) : NewUser(name, "Zed");
        var one = Named(longName);
        var two = Named(otherName);
        var three = Named(shortName);
        foreach (var user in new[] { one, two, three })
            await store.CreateAsync(user);

        async Task<string[]> SearchAsync(string query)
            => (await store.SearchAsync(query)).Select(u => u.Id).Order().ToArray();
        string[] Of(params AuthUser[] users) => users.Select(u => u.Id).Order().ToArray();

        Assert.Equal(Of(one, two, three), await SearchAsync(new string('d', 64)));
        Assert.Equal(Of(one, two, three), await SearchAsync(shortName));
        Assert.Equal(Of(one, two), await SearchAsync(new string('d', 101)));
        Assert.Equal(Of(one, two), await SearchAsync(new string('d', 995)));
        Assert.Equal(Of(one), await SearchAsync(longName));
        Assert.Equal(Of(two), await SearchAsync(new string('d', 995) + "o"));
        Assert.Empty(await SearchAsync(new string('d', 995) + "x"));
        Assert.Empty(await SearchAsync(longName + "x"));
        Assert.Empty(await SearchAsync(new string('d', 80) + "x"));
    }

    // The cut is counted in the key as written, where a refused character takes five and an emoji two.
    [Theory]
    [InlineData("😀", 600)]
    [InlineData("a😀", 400)]
    [InlineData("a/", 200)]
    [InlineData("e\u0301", 600)]
    [InlineData("名", 1100)]
    public async Task TheCutNeverSplitsACharacter(string unit, int repeats)
    {
        var store = Store();
        var name = string.Concat(Enumerable.Repeat(unit, repeats));
        var user = NewUser(name);

        await store.CreateAsync(user);

        var row = Assert.Single(await RowsAsync(lastName: false));
        Assert.InRange(row.RowKey.Length, 1020, 1024);
        var part = row.RowKey[..^(user.Id.Length + 1)];
        var decoded = TableKey.Decode(part);
        Assert.Equal(part, TableKey.Encode(decoded));
        Assert.StartsWith(decoded, name.ToUpperInvariant(), StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(decoded[^1]));
        Assert.True(await FindsAsync(store, string.Concat(Enumerable.Repeat(unit, 40)), user.Id));

        await store.DeleteAsync(user.Id);
        Assert.Empty(await AzureStores.UserIndexRowsAsync(azurite.ConnectionString, _prefix));
    }

    // Prefix tokens are digests and the row key is the user id, so a name's length does not reach a key.
    [Fact]
    public async Task TheTokenizedIndex_KeepsNoNameInItsKeys()
    {
        var store = Store(new GatedTokenizer());
        var user = NewUser("Alice", null);
        await store.CreateAsync(user);

        await RenameAsync(store, user.Id, lastName: false, new string('f', 2000));

        var rows = await RowsAsync(lastName: false);
        Assert.NotEmpty(rows);
        Assert.All(rows, row => Assert.Equal(user.Id, row.RowKey));
        Assert.True(await FindsAsync(store, "ff", user.Id));

        await RenameAsync(store, user.Id, lastName: false, "Carol");
        await store.DeleteAsync(user.Id);
        Assert.Empty(await AzureStores.UserIndexRowsAsync(azurite.ConnectionString, _prefix));
    }

    // Every key that fits is the key earlier versions wrote, byte for byte.
    [Fact]
    public void AKeyThatFits_IsUnchanged()
    {
        string[] names =
        [
            "A", "AL", "ALICE", "O'BRIEN", "VAN DER BERG", "ANNE-MARIE", "JOSÉ", "JOSE\u0301", "ŁUKASZ", "İLKNUR",
            "ΣΟΦΊΑ", "МАРИЯ", "محمد", "דוד", "प्रिया", "名前", "김민준", "ณัฐ", "Ａｌｉｃｅ", "😀", "A😀B", "X|Y", "A%2F",
            "A&B", "A+B=C", "A;B:C", "\"Q\"", "A*B", "A~B", "A.B,C", "A  B", "A\u00A0B", "A\u2028B", "A/B", "A\\B",
            "A#B", "A?B", "A\tB", new string('n', 600), new string('n', 990),
        ];
        string[] userIds =
        [
            Guid.Empty.ToString("N"), Guid.Empty.ToString("D"), "u1", "auth0|5f7c8ec7", "user@example.test",
            "248289761001", "a b", "ünï-çødé", "用户", "CN=Smith,OU=x", "urn:uuid:1234", "a%2Fb", "~x", "a+b=c",
        ];
        foreach (var name in names)
        {
            foreach (var userId in userIds)
            {
                var earlier = $"{TableKey.Encode(name)}|{userId}";
                if (earlier.Length > 1024) continue;
                Assert.Equal(earlier, UserFirstNameEntity.MakeRowKey(name, userId));
                Assert.Equal(earlier, UserLastNameEntity.MakeRowKey(name, userId));
            }
        }
        // The longest name that still fits beside a 32-character id.
        var longest = new string('n', 1024 - 33);
        Assert.Equal($"{longest}|{userIds[0]}", UserFirstNameEntity.MakeRowKey(longest, userIds[0]));
        Assert.Equal($"{longest}|{userIds[0]}", UserFirstNameEntity.MakeRowKey(longest + "n", userIds[0]));
    }
}
