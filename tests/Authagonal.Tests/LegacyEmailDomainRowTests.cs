using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// An email-domain index row written before blind-index tokenization was turned on names the domain and the
/// user in plaintext. Both the backfill and a delete must remove it, from the bucket it was written to.
/// </summary>
internal static class LegacyDomainRowScenario
{
    public static AuthUser NewUser() => new()
    {
        Id = "u1", Email = "ada@acme.test", NormalizedEmail = "ADA@ACME.TEST", IsActive = true,
        SecurityStamp = "stamp-v1", CreatedAt = DateTimeOffset.UtcNow,
    };
}

[Collection("Azurite")]
public sealed class AzureLegacyEmailDomainRowTests(AzuriteFixture azurite)
{
    private readonly string _prefix = $"dom{Guid.NewGuid():N}";

    private async Task<List<string>> PlaintextDomainRowsAsync()
        => (await AzureStores.UserIndexRowsAsync(azurite.ConnectionString, _prefix))
            .Where(r => r.StartsWith("EmailDomains ACME.TEST", StringComparison.Ordinal)).ToList();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePlaintextDomainRow_IsRemoved(bool byBackfill)
    {
        await AzureStores.UserStore(azurite.ConnectionString, _prefix).CreateAsync(LegacyDomainRowScenario.NewUser());
        Assert.Single(await PlaintextDomainRowsAsync());
        var tokenized = AzureStores.UserStore(azurite.ConnectionString, _prefix, tokenizer: new GatedTokenizer());

        if (byBackfill) await tokenized.ReindexUserAsync("u1");
        else await tokenized.DeleteAsync("u1");

        Assert.Empty(await PlaintextDomainRowsAsync());
    }
}

public sealed class SqlLegacyEmailDomainRowTests : IAsyncLifetime
{
    private SqlDataSource _source = null!;
    public Task InitializeAsync() { _source = SqlTestSource.Sqlite(); return Task.CompletedTask; }
    public async Task DisposeAsync() => await _source.DisposeAsync();

    private async Task<SqlTable> TableAsync(string name)
    {
        await _source.EnsureTableAsync(name);
        return new SqlTable(_source, name);
    }

    private async Task<SqlUserStore> StoreAsync(IIndexTokenizer? tokenizer)
        => new(await TableAsync("Users"), await TableAsync("UserEmails"), await TableAsync("UserLogins"),
            await TableAsync("UserExternalIds"), null, null, EnvPartitioner.Live,
            userEmailDomains: await TableAsync("UserEmailDomains"), indexTokenizer: tokenizer);

    private async Task<List<string>> PlaintextDomainRowsAsync()
        => (await (await TableAsync("UserEmailDomains")).ScanPageAsync(new SqlKeyFilter(), null, 100)).Rows
            .Where(r => r.Pk.StartsWith("ACME.TEST", StringComparison.Ordinal)).Select(r => r.Pk).ToList();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePlaintextDomainRow_IsRemoved(bool byBackfill)
    {
        await (await StoreAsync(null)).CreateAsync(LegacyDomainRowScenario.NewUser());
        Assert.Single(await PlaintextDomainRowsAsync());
        var tokenized = await StoreAsync(new GatedTokenizer());

        if (byBackfill) await tokenized.ReindexUserAsync("u1");
        else await tokenized.DeleteAsync("u1");

        Assert.Empty(await PlaintextDomainRowsAsync());
    }
}

[Collection("Dynamo")]
public sealed class DynamoLegacyEmailDomainRowTests(DynamoFixture dynamo)
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"dom{Guid.NewGuid():N}";

    private async Task<DynamoTable> TableAsync(string name)
    {
        await DynamoTableProvisioner.EnsureTableAsync(_db, _prefix + name);
        return new DynamoTable(_db, _prefix + name);
    }

    private async Task<DynamoUserStore> StoreAsync(IIndexTokenizer? tokenizer)
        => new(await TableAsync("Users"), await TableAsync("Emails"), await TableAsync("Logins"),
            await TableAsync("ExtIds"), null, null, EnvPartitioner.Live,
            userEmailDomains: await TableAsync("EmailDomains"), indexTokenizer: tokenizer);

    private async Task<List<string>> PlaintextDomainRowsAsync()
    {
        var rows = new List<string>();
        await foreach (var item in (await TableAsync("EmailDomains")).ScanAsync())
        {
            if (item["pk"].S.StartsWith("ACME.TEST", StringComparison.Ordinal)) rows.Add(item["pk"].S);
        }
        return rows;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePlaintextDomainRow_IsRemoved(bool byBackfill)
    {
        await (await StoreAsync(null)).CreateAsync(LegacyDomainRowScenario.NewUser());
        Assert.Single(await PlaintextDomainRowsAsync());
        var tokenized = await StoreAsync(new GatedTokenizer());

        if (byBackfill) await tokenized.ReindexUserAsync("u1");
        else await tokenized.DeleteAsync("u1");

        Assert.Empty(await PlaintextDomainRowsAsync());
    }
}
