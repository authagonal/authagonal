using System.Text;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// Index rows an earlier version wrote for a value holding U+241B sit under the value as it stands, not under
/// its escaped form. They still find their account, keep their value taken and go when the account lets it go.
/// </summary>
public abstract class UserStoreEarlierKeyScenarios(AzuriteFixture azurite)
{
    private const string Address = "x\u241By@example.com";
    protected const string Client = "scim-client";

    // Read unescaped, the first of each pair is the escaped key of the second.
    private const string Lookalike = "x\u241B002Fy@e.com";
    private const string Escaped = "x/y@e.com";
    protected const string LookalikeId = "a\u241B002Fb";
    protected const string EscapedId = "a/b";

    private readonly TableServiceClient _service = new(azurite.ConnectionString);
    private readonly string _prefix = $"ek{Guid.NewGuid():N}"[..16];

    protected virtual IIndexTokenizer? Tokenizer => null;

    private TableClient Table(string name)
    {
        var table = _service.GetTableClient(_prefix + name);
        table.CreateIfNotExists();
        return table;
    }

    private TableUserStore NewStore(IIndexTokenizer? tokenizer)
        => new(Table("Users"), Table("Emails"), Table("Logins"), Table("ExtIds"), Table("First"), Table("Last"),
            EnvPartitioner.Live, indexTokenizer: tokenizer);

    /// <summary>The store under test.</summary>
    protected TableUserStore Store() => NewStore(Tokenizer);

    /// <summary>A store keying on the values themselves, as every row was written before tokenization.</summary>
    private TableUserStore Plaintext() => NewStore(null);

    private static AuthUser NewUser(string email, string? externalId = null) => new()
    {
        Id = Guid.NewGuid().ToString("N"), Email = email, NormalizedEmail = email.ToUpperInvariant(),
        ExternalId = externalId, CreatedAt = DateTimeOffset.UtcNow,
    };

    protected async Task<List<(string PartitionKey, string RowKey)>> KeysAsync(string name)
    {
        var keys = new List<(string, string)>();
        await foreach (var row in Table(name).QueryAsync<TableEntity>())
            keys.Add((row.PartitionKey, row.RowKey));
        return keys;
    }

    /// <summary>Moves a row from its escaped key to the key the earlier version gave it.</summary>
    private async Task AsWrittenEarlierAsync(string name, string partitionKey, string rowKey)
    {
        static string EscapedKey(string value) => value.Replace("\u241B", "\u241B241B", StringComparison.Ordinal);

        var table = Table(name);
        var current = (await table.GetEntityAsync<TableEntity>(EscapedKey(partitionKey), EscapedKey(rowKey))).Value;
        var earlier = new TableEntity(partitionKey, rowKey);
        foreach (var (column, value) in current)
            if (column is not ("odata.etag" or "PartitionKey" or "RowKey" or "Timestamp"))
                earlier[column] = value;

        await table.AddEntityAsync(earlier);
        await table.DeleteEntityAsync(current.PartitionKey, current.RowKey);
    }

    protected async Task<AuthUser> SeedEmailAsync(string email = Address)
    {
        var user = NewUser(email);
        await Plaintext().CreateAsync(user);
        await AsWrittenEarlierAsync("Emails", user.NormalizedEmail, "lookup");
        return user;
    }

    protected async Task<AuthUser> SeedExternalIdAsync(string externalId)
    {
        var user = NewUser($"{Guid.NewGuid():N}@example.com", externalId);
        await Plaintext().CreateAsync(user);
        await Plaintext().SetExternalIdAsync(user.Id, Client, externalId);
        await AsWrittenEarlierAsync("ExtIds", $"{Client}|{externalId}", "lookup");
        return user;
    }

    // A login row is not escaped: the provider key holding U+241B keys as it stands, so the rows an earlier
    // version wrote are where this one writes them, and nothing is moved.
    private async Task<AuthUser> SeedLoginAsync(string providerKey)
    {
        var user = NewUser($"{Guid.NewGuid():N}@example.com");
        await Plaintext().CreateAsync(user);
        await Plaintext().AddLoginAsync(Login(user.Id, providerKey));
        var keys = await KeysAsync("Logins");
        Assert.Contains(($"oidc|{providerKey}", "lookup"), keys);
        Assert.Contains((user.Id, $"login|oidc|{providerKey}"), keys);
        return user;
    }

    private static ExternalLoginInfo Login(string userId, string providerKey)
        => new() { UserId = userId, Provider = "oidc", ProviderKey = providerKey };

    private async Task<int> ProfileCountAsync() => (await KeysAsync("Users")).Count;

    // ── email ──

    [Fact]
    public async Task AnOldEmailRow_IsFound_AndTheAddressCannotBeRegisteredAgain()
    {
        var user = await SeedEmailAsync();

        Assert.Equal(user.Id, (await Store().FindByEmailAsync(Address))?.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store().CreateAsync(NewUser(Address)));
        Assert.Equal(1, await ProfileCountAsync());
    }

    [Fact]
    public async Task AnOldEmailRow_KeepsTheAddressFromAnotherUsersChangeOfEmail()
    {
        var holder = await SeedEmailAsync();
        var other = NewUser("other@example.com");
        await Store().CreateAsync(other);

        other.Email = Address;
        other.NormalizedEmail = Address.ToUpperInvariant();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Store().UpdateAsync(other));
        // The old row's key is the address itself, so the refusal must not quote it.
        Assert.DoesNotContain(Address, refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("OTHER@EXAMPLE.COM", (await Store().GetAsync(other.Id))!.NormalizedEmail);
        Assert.Equal(holder.Id, (await Store().FindByEmailAsync(Address))?.Id);
    }

    [Fact]
    public async Task DeletingTheUser_RemovesTheOldEmailRow()
    {
        var user = await SeedEmailAsync();

        await Store().DeleteAsync(user.Id);

        Assert.Empty(await KeysAsync("Emails"));
    }

    [Fact]
    public async Task ChangingTheAddress_RemovesTheOldEmailRow()
    {
        var user = await SeedEmailAsync();
        var stored = (await Store().GetAsync(user.Id))!;
        stored.Email = "new@example.com";
        stored.NormalizedEmail = "NEW@EXAMPLE.COM";

        await Store().UpdateAsync(stored);

        Assert.DoesNotContain(await KeysAsync("Emails"), k => k.PartitionKey == Address.ToUpperInvariant());
        Assert.Null(await Store().FindByEmailAsync(Address));
        Assert.Equal(user.Id, (await Store().FindByEmailAsync("new@example.com"))?.Id);
    }

    [Fact]
    public async Task AnAddressWhoseOldKeyIsAnothersEscapedKey_IsNotThatAccount()
    {
        var other = NewUser(Escaped);
        await Plaintext().CreateAsync(other);

        Assert.Null(await Store().FindByEmailAsync(Lookalike));

        var user = NewUser(Lookalike);
        await Store().CreateAsync(user);
        Assert.Equal(user.Id, (await Store().FindByEmailAsync(Lookalike))?.Id);

        await Store().DeleteAsync(user.Id);
        Assert.Null(await Store().FindByEmailAsync(Lookalike));
        Assert.Equal(other.Id, (await Plaintext().FindByEmailAsync(Escaped))?.Id);
    }

    [Fact]
    public async Task ChangingToTheAddressKeyedWhereTheOldRowWas_KeepsItFindable()
    {
        var user = await SeedEmailAsync(Lookalike);
        var stored = (await Store().GetAsync(user.Id))!;
        stored.Email = Escaped;
        stored.NormalizedEmail = Escaped.ToUpperInvariant();

        await Store().UpdateAsync(stored);

        Assert.Equal(user.Id, (await Store().FindByEmailAsync(Escaped))?.Id);
        Assert.Null(await Store().FindByEmailAsync(Lookalike));
    }

    // ── external id ──

    [Fact]
    public async Task AnOldExternalIdRow_IsFound_KeptFromOthers_AndRemoved()
    {
        var user = await SeedExternalIdAsync("a\u241Bb");
        var other = NewUser("other@example.com", "a\u241Bb");
        await Store().CreateAsync(other);

        Assert.Equal(user.Id, (await Store().FindByExternalIdAsync(Client, "a\u241Bb"))?.Id);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Store().SetExternalIdAsync(other.Id, Client, "a\u241Bb"));
        Assert.DoesNotContain("a\u241Bb", refused.Message, StringComparison.Ordinal);

        await Store().RemoveExternalIdAsync(user.Id, Client, "a\u241Bb");

        Assert.Empty(await KeysAsync("ExtIds"));
    }

    [Fact]
    public async Task AnExternalIdWhoseOldKeyIsAnothersEscapedKey_IsNotThatAccount()
    {
        var holder = NewUser("holder@example.com", EscapedId);
        await Plaintext().CreateAsync(holder);
        await Plaintext().SetExternalIdAsync(holder.Id, Client, EscapedId);

        Assert.Null(await Store().FindByExternalIdAsync(Client, LookalikeId));

        var user = NewUser("user@example.com", LookalikeId);
        await Store().CreateAsync(user);
        await Store().SetExternalIdAsync(user.Id, Client, LookalikeId);
        Assert.Equal(user.Id, (await Store().FindByExternalIdAsync(Client, LookalikeId))?.Id);

        await Store().RemoveExternalIdAsync(user.Id, Client, LookalikeId);
        await Store().RemoveExternalIdAsync(holder.Id, Client, LookalikeId);
        Assert.Equal(holder.Id, (await Plaintext().FindByExternalIdAsync(Client, EscapedId))?.Id);
    }

    [Fact]
    public async Task AnExternalIdWhoseEscapedFormIsAnothersOldKey_IsNotThatAccount()
    {
        var first = await SeedExternalIdAsync("x\u241By");
        var second = await SeedExternalIdAsync("x\u241B241By");

        Assert.Equal(first.Id, (await Store().FindByExternalIdAsync(Client, "x\u241By"))?.Id);
        Assert.Equal(second.Id, (await Store().FindByExternalIdAsync(Client, "x\u241B241By"))?.Id);
    }

    // ── external login ──

    [Fact]
    public async Task OldLoginRows_AreFound_AndRemoved()
    {
        var user = await SeedLoginAsync("a\u241Bb");

        Assert.Equal(user.Id, (await Store().FindLoginAsync("oidc", "a\u241Bb"))?.UserId);

        await Store().RemoveLoginAsync(user.Id, "oidc", "a\u241Bb");

        Assert.Empty(await KeysAsync("Logins"));
    }

    [Fact]
    public async Task DeletingTheUser_RemovesTheOldLoginRows()
    {
        var user = await SeedLoginAsync("a\u241Bb");

        await Store().DeleteAsync(user.Id);

        Assert.Empty(await KeysAsync("Logins"));
    }

    [Fact]
    public async Task AddingTheLoginAgain_ReplacesTheOldRows()
    {
        var user = await SeedLoginAsync("a\u241Bb");

        await Store().AddLoginAsync(Login(user.Id, "a\u241Bb"));
        // With blind indexing the old rows are untokenized ones, which the login re-keying moves like any other.
        if (Tokenizer is not null) await Store().MigrateUserLoginsAsync(dryRun: false);

        Assert.Single(await Store().GetLoginsAsync(user.Id));
        Assert.Equal(2, (await KeysAsync("Logins")).Count);
    }

    [Fact]
    public async Task ALoginWhoseOldKeyIsAnothersEscapedKey_IsNotThatLogin()
    {
        var holder = NewUser("holder@example.com");
        await Plaintext().CreateAsync(holder);
        await Plaintext().AddLoginAsync(Login(holder.Id, EscapedId));

        Assert.Null(await Store().FindLoginAsync("oidc", LookalikeId));

        await Store().RemoveLoginAsync(holder.Id, "oidc", LookalikeId);

        Assert.Equal(holder.Id, (await Plaintext().FindLoginAsync("oidc", EscapedId))?.UserId);
        Assert.Single(await Plaintext().GetLoginsAsync(holder.Id));
    }
}

[Collection("Azurite")]
public class UserStoreEarlierKeyTests(AzuriteFixture azurite) : UserStoreEarlierKeyScenarios(azurite);

/// <summary>The same with blind indexing on, where an old row is one not yet re-keyed to a token.</summary>
[Collection("Azurite")]
public class TokenizedUserStoreEarlierKeyTests(AzuriteFixture azurite) : UserStoreEarlierKeyScenarios(azurite)
{
    protected override IIndexTokenizer? Tokenizer => new HexTokenizer();

    [Fact]
    public async Task Reindexing_RemovesTheOldEmailRow()
    {
        var user = await SeedEmailAsync();

        await Store().ReindexUserAsync(user.Id);

        var key = Assert.Single(await KeysAsync("Emails"));
        Assert.DoesNotContain('\u241B', key.PartitionKey);
        Assert.Equal(user.Id, (await Store().FindByEmailAsync(user.Email))?.Id);
    }

    [Fact]
    public async Task Reindexing_KeepsAnOldExternalIdThatReadsAsAnEscape()
    {
        var user = await SeedExternalIdAsync(LookalikeId);

        await Store().MigrateExternalIdIndexAsync(dryRun: false);

        Assert.Equal(user.Id, (await Store().FindByExternalIdAsync(Client, LookalikeId))?.Id);
        Assert.Null(await Store().FindByExternalIdAsync(Client, EscapedId));
    }

    private sealed class HexTokenizer : IIndexTokenizer
    {
        public Task<string> TokenizeAsync(string value, CancellationToken ct = default)
            => Task.FromResult(Convert.ToHexString(Encoding.UTF8.GetBytes("tok:" + value)).ToLowerInvariant());

        public async Task<IReadOnlyList<string>> TokenizeBatchAsync(IReadOnlyList<string> values, CancellationToken ct = default)
        {
            var tokens = new List<string>(values.Count);
            foreach (var value in values) tokens.Add(await TokenizeAsync(value, ct));
            return tokens;
        }
    }
}
