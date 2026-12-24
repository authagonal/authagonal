using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// With blind-index tokenization every prefix of a name is its own index row, so a rename that keeps the
/// start of the name must remove only the rows the new name does not also produce.
/// </summary>
public abstract class NameRenameScenario
{
    protected abstract Task<IUserStore> StoreAsync();

    /// <summary>Removes one first-name or last-name index row from storage, behind the store's back.</summary>
    protected abstract Task DeleteNameRowAsync(bool lastName, string pk, string userId);

    private static AuthUser NewUser() => new()
    {
        // An address no name query matches.
        Id = "u1", Email = "x1@zz.test", NormalizedEmail = "X1@ZZ.TEST", FirstName = "Alice", LastName = "Alice",
        IsActive = true, SecurityStamp = "stamp-v1", CreatedAt = DateTimeOffset.UtcNow,
    };

    private static async Task AssertFindsAsync(IUserStore store, params string[] queries)
    {
        foreach (var query in queries)
        {
            var found = await store.SearchAsync(query);
            Assert.True(found.Any(u => u.Id == "u1"), $"'{query}' did not find the user");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARename_KeepsTheSharedPrefixesSearchable(bool lastName)
    {
        var store = await StoreAsync();
        await store.CreateAsync(NewUser());

        // Each name field has its own index, so the other keeps "Alice"; rename it away first so that the
        // search below can only be answered by the field under test.
        var user = (await store.GetAsync("u1"))!;
        if (lastName) user.FirstName = "Zed"; else user.LastName = "Zed";
        await store.UpdateAsync(user);

        user = (await store.GetAsync("u1"))!;
        if (lastName) user.LastName = "Alicia"; else user.FirstName = "Alicia";
        await store.UpdateAsync(user);

        await AssertFindsAsync(store, "al", "ali", "alic", "alici", "alicia");
        Assert.Empty(await store.SearchAsync("alice"));
    }

    [Fact]
    public async Task RenamingOneName_KeepsTheOtherNamesPrefixes()
    {
        var store = await StoreAsync();
        await store.CreateAsync(NewUser());

        var user = (await store.GetAsync("u1"))!;
        user.FirstName = "Bob";
        await store.UpdateAsync(user);

        await AssertFindsAsync(store, "al", "ali", "alic", "alice", "bo", "bob");
    }

    [Fact]
    public async Task AnEmailChange_KeepsTheSharedLocalPartPrefixesSearchable()
    {
        var store = await StoreAsync();
        var user = NewUser();
        (user.Email, user.NormalizedEmail, user.FirstName, user.LastName) = ("alice@zz.test", "ALICE@ZZ.TEST", null, null);
        await store.CreateAsync(user);

        user = (await store.GetAsync("u1"))!;
        (user.Email, user.NormalizedEmail) = ("alicia@zz.test", "ALICIA@ZZ.TEST");
        await store.UpdateAsync(user);

        await AssertFindsAsync(store, "al", "ali", "alic", "alicia");
        Assert.Empty(await store.SearchAsync("alice"));
    }

    [Fact]
    public async Task TheBackfill_RestoresPrefixRowsAlreadyLost()
    {
        var store = await StoreAsync();
        await store.CreateAsync(NewUser());
        var tokenizer = new GatedTokenizer();
        foreach (var lastName in new[] { false, true })
        {
            foreach (var prefix in new[] { "AL", "ALI", "ALIC" })
                await DeleteNameRowAsync(lastName, EnvPartitioner.Live.PK(await tokenizer.TokenizeAsync(prefix)), "u1");
        }
        Assert.Empty(await store.SearchAsync("ali"));

        await store.ReindexUserAsync("u1");

        await AssertFindsAsync(store, "al", "ali", "alic", "alice");
    }
}

[Collection("Azurite")]
public sealed class AzureNameRenameTests(AzuriteFixture azurite) : NameRenameScenario
{
    private readonly string _prefix = $"ren{Guid.NewGuid():N}";

    protected override Task<IUserStore> StoreAsync()
        => Task.FromResult<IUserStore>(AzureStores.UserStore(azurite.ConnectionString, _prefix, tokenizer: new GatedTokenizer()));

    protected override async Task DeleteNameRowAsync(bool lastName, string pk, string userId)
        => await AzureStores.Table(azurite.ConnectionString, _prefix + (lastName ? "LastNames" : "FirstNames"))
            .DeleteEntityAsync(pk, userId);
}

public sealed class SqlNameRenameTests : NameRenameScenario, IAsyncLifetime
{
    private SqlDataSource _source = null!;
    public Task InitializeAsync() { _source = SqlTestSource.Sqlite(); return Task.CompletedTask; }
    public async Task DisposeAsync() => await _source.DisposeAsync();

    private async Task<SqlTable> TableAsync(string name)
    {
        await _source.EnsureTableAsync(name);
        return new SqlTable(_source, name);
    }

    protected override async Task<IUserStore> StoreAsync()
        => new SqlUserStore(await TableAsync("Users"), await TableAsync("UserEmails"), await TableAsync("UserLogins"),
            await TableAsync("UserExternalIds"), await TableAsync("UserFirstNames"), await TableAsync("UserLastNames"),
            EnvPartitioner.Live, userEmailLocalPrefixes: await TableAsync("UserEmailLocalPrefixes"), indexTokenizer: new GatedTokenizer());

    protected override async Task DeleteNameRowAsync(bool lastName, string pk, string userId)
        => await (await TableAsync(lastName ? "UserLastNames" : "UserFirstNames")).DeleteAsync(pk, userId);
}

[Collection("Dynamo")]
public sealed class DynamoNameRenameTests(DynamoFixture dynamo) : NameRenameScenario
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"ren{Guid.NewGuid():N}";

    private async Task<DynamoTable> TableAsync(string name)
    {
        await DynamoTableProvisioner.EnsureTableAsync(_db, _prefix + name);
        return new DynamoTable(_db, _prefix + name);
    }

    protected override async Task<IUserStore> StoreAsync()
        => new DynamoUserStore(await TableAsync("Users"), await TableAsync("Emails"), await TableAsync("Logins"),
            await TableAsync("ExtIds"), await TableAsync("FirstNames"), await TableAsync("LastNames"),
            EnvPartitioner.Live, userEmailLocalPrefixes: await TableAsync("EmailPrefixes"), indexTokenizer: new GatedTokenizer());

    protected override async Task DeleteNameRowAsync(bool lastName, string pk, string userId)
        => await (await TableAsync(lastName ? "LastNames" : "FirstNames")).DeleteAsync(pk, userId);
}
