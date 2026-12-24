using System.Security.Cryptography;
using System.Text;
using Authagonal.AzureProvider.Entities;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;

namespace Authagonal.Tests;

/// <summary>
/// How the Azure Table login index keys an upstream subject the service would refuse, or too long for it.
/// </summary>
[Collection("Azurite")]
public sealed class FederatedLoginIndexTests(AzuriteFixture azurite)
{
    private const string Provider = "saml:conn1";
    private const string UserId = "user-1";

    public static TheoryData<string> UnsafeSubjects => new()
    {
        "DOMAIN\\jsmith", "a/b", "x#y", "q?r", "ctl\u0001x", "del\u007fx", "next\u0085line", new string('k', 3000),
    };

    private static string Prefix() => "fli" + Guid.NewGuid().ToString("N")[..8];

    private TableUserStore Store(string prefix, IFieldCipher? cipher = null, IIndexTokenizer? tokenizer = null)
        => AzureStores.UserStore(azurite.ConnectionString, prefix, cipher, tokenizer);

    private static string Digest(string key)
        => "~sha256~" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private async Task<List<UserLoginEntity>> RowsAsync(string prefix)
    {
        var rows = new List<UserLoginEntity>();
        await foreach (var row in AzureStores.Table(azurite.ConnectionString, prefix + "Logins").QueryAsync<UserLoginEntity>())
            rows.Add(row);
        return rows;
    }

    private static ExternalLoginInfo Login(string subject, string userId = UserId, string provider = Provider)
        => new() { UserId = userId, Provider = provider, ProviderKey = subject, DisplayName = "Conn" };

    private static async Task AssertReadsBackAsync(TableUserStore store, string subject)
    {
        var found = await store.FindLoginAsync(Provider, subject);
        Assert.Equal((UserId, Provider, subject), (found!.UserId, found.Provider, found.ProviderKey));
        var listed = Assert.Single(await store.GetLoginsAsync(UserId));
        Assert.Equal((Provider, subject, "Conn"), (listed.Provider, listed.ProviderKey, listed.DisplayName));
    }

    [Theory]
    [MemberData(nameof(UnsafeSubjects))]
    public async Task AnUnstorableSubject_IsDigestedInTheKey_AndReadBackAsSent(string subject)
    {
        var prefix = Prefix();
        var store = Store(prefix);

        await store.AddLoginAsync(Login(subject));

        await AssertReadsBackAsync(store, subject);
        var digest = Digest($"{Provider}|{subject}");
        Assert.Equal(
            new[] { $"{digest}|lookup", $"{UserId}|login|{digest}" }.Order(),
            (await RowsAsync(prefix)).Select(r => $"{r.PartitionKey}|{r.RowKey}").Order());
        // What a backup copies, and every reader returns, is the columns.
        Assert.All(await RowsAsync(prefix), r => Assert.Equal((Provider, subject), (r.Provider, r.ProviderKey)));

        await store.RemoveLoginAsync(UserId, Provider, subject);

        Assert.Empty(await RowsAsync(prefix));
        Assert.Null(await store.FindLoginAsync(Provider, subject));
    }

    [Theory]
    [MemberData(nameof(UnsafeSubjects))]
    public async Task AnUnstorableSubject_WorksWithACipherAndATokenizer(string subject)
    {
        var prefix = Prefix();
        var store = Store(prefix, new GatedCipher(), new GatedTokenizer());

        await store.AddLoginAsync(Login(subject));

        await AssertReadsBackAsync(store, subject);
        // The tokenizer's output is already storable, so it stays the key.
        Assert.All(await RowsAsync(prefix), r => Assert.DoesNotContain("~sha256~", r.PartitionKey + r.RowKey));
    }

    [Theory]
    [InlineData("plain-control")]
    [InlineData("auth0|abc123")]
    [InlineData("jsmith@example.com")]
    [InlineData("Åsa Öberg 😀 %2F")]
    public async Task AStorableSubject_IsKeyedAsItAlwaysWas(string subject)
    {
        var prefix = Prefix();
        var store = Store(prefix);

        await store.AddLoginAsync(Login(subject));

        Assert.Equal(
            new[] { $"{Provider}|{subject}|lookup", $"{UserId}|login|{Provider}|{subject}" }.Order(),
            (await RowsAsync(prefix)).Select(r => $"{r.PartitionKey}|{r.RowKey}").Order());
    }

    /// <summary>
    /// The longer of the two keys is the reverse row's, "login|{provider}|{subject}". The documented cap is
    /// 1024 characters. Azurite refuses above 512, so the unchanged side is exercised there, not at 1024.
    /// </summary>
    [Theory]
    [InlineData(512, false)]
    [InlineData(1025, true)]
    public async Task ASubjectIsDigested_OnlyWhenAKeyWouldPassTheCap(int reverseKeyLength, bool digested)
    {
        var prefix = Prefix();
        var store = Store(prefix);
        var subject = new string('s', reverseKeyLength - $"login|{Provider}|".Length);

        await store.AddLoginAsync(Login(subject));

        await AssertReadsBackAsync(store, subject);
        var forward = Assert.Single(await RowsAsync(prefix), r => r.RowKey == "lookup");
        Assert.Equal(digested ? Digest($"{Provider}|{subject}") : $"{Provider}|{subject}", forward.PartitionKey);
    }

    /// <summary>
    /// A tokenizer that hands back the subject alone, so the subject chooses the whole key: the worst case
    /// for a subject crafted to spell another subject's digest.
    /// </summary>
    private sealed class SubjectIsTheKey : IIndexTokenizer
    {
        private static string Key(string value) => value[(value.IndexOf('|') + 1)..];
        public Task<string> TokenizeAsync(string value, CancellationToken ct = default) => Task.FromResult(Key(value));
        public Task<IReadOnlyList<string>> TokenizeBatchAsync(IReadOnlyList<string> values, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(values.Select(Key).ToList());
    }

    [Fact]
    public async Task AKeySpellingAnotherKeysDigest_DoesNotReachItsRows()
    {
        var prefix = Prefix();
        var store = Store(prefix, tokenizer: new SubjectIsTheKey());
        await store.AddLoginAsync(Login("DOMAIN\\victim"));
        var crafted = Digest("DOMAIN\\victim");
        Assert.Contains(await RowsAsync(prefix), r => r.PartitionKey == crafted);

        Assert.Null(await store.FindLoginAsync(Provider, crafted));
        await store.AddLoginAsync(Login(crafted, userId: "attacker"));

        Assert.Equal(UserId, (await store.FindLoginAsync(Provider, "DOMAIN\\victim"))!.UserId);
        Assert.Equal("attacker", (await store.FindLoginAsync(Provider, crafted))!.UserId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletingTheUser_RemovesItsDigestedLoginRows(bool tokenized)
    {
        var prefix = Prefix();
        var store = Store(prefix, tokenizer: tokenized ? new GatedTokenizer() : null);
        await store.CreateAsync(new AuthUser { Id = UserId, Email = "j@example.com", NormalizedEmail = "J@EXAMPLE.COM" });
        await store.AddLoginAsync(Login("DOMAIN\\jsmith"));

        await store.DeleteAsync(UserId);

        Assert.Empty(await RowsAsync(prefix));
    }

    [Fact]
    public async Task DigestedRowsFromBeforeTokenization_AreStillFound_AndTheBackfillRekeysThem()
    {
        var prefix = Prefix();
        await Store(prefix).AddLoginAsync(Login("DOMAIN\\jsmith"));
        var tokenized = Store(prefix, tokenizer: new GatedTokenizer());

        await AssertReadsBackAsync(tokenized, "DOMAIN\\jsmith");
        Assert.Equal(2, await tokenized.MigrateUserLoginsAsync(dryRun: true));
        Assert.Equal(2, await tokenized.MigrateUserLoginsAsync(dryRun: false));

        await AssertReadsBackAsync(tokenized, "DOMAIN\\jsmith");
        Assert.All(await RowsAsync(prefix), r => Assert.DoesNotContain("~sha256~", r.PartitionKey + r.RowKey));
        Assert.Equal(2, (await RowsAsync(prefix)).Count);
        Assert.Equal(0, await tokenized.MigrateUserLoginsAsync(dryRun: false));
    }

    [Fact]
    public async Task RemovingALogin_AlsoRemovesItsDigestedRowsFromBeforeTokenization()
    {
        var prefix = Prefix();
        await Store(prefix).AddLoginAsync(Login("DOMAIN\\jsmith"));

        await Store(prefix, tokenizer: new GatedTokenizer()).RemoveLoginAsync(UserId, Provider, "DOMAIN\\jsmith");

        Assert.Empty(await RowsAsync(prefix));
    }
}
