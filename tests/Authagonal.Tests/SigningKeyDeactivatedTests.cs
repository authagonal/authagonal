using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>A key that was deactivated is published until it expires, and is never signed with again.</summary>
[Collection("Azurite")]
public sealed class SigningKeyDeactivatedTests(AzuriteFixture azurite)
{
    private static SigningKeyInfo Key(bool active = true)
    {
        var key = ProtocolSigningKeyOps.GenerateNewKey(DateTimeOffset.UtcNow, 90);
        key.IsActive = active;
        return key;
    }

    private async Task<ISigningKeyStore> StoreAsync(string kind)
    {
        if (kind == "table")
        {
            var client = new TableServiceClient(azurite.ConnectionString)
                .GetTableClient("deactivated" + Guid.NewGuid().ToString("N")[..12]);
            await client.CreateIfNotExistsAsync();
            return new TableSigningKeyStore(client, EnvPartitioner.Live);
        }

        var source = SqlTestSource.Sqlite();
        await source.EnsureTableAsync("SigningKeys");
        return new SqlSigningKeyStore(new SqlTable(source, "SigningKeys"), EnvPartitioner.Live);
    }

    private static Task<SigningKeyInfo> EnsureAsync(ISigningKeyStore store) =>
        ProtocolSigningKeyOps.EnsureActiveKeyAsync(store, 90, NullLogger.Instance);

    [Theory]
    [InlineData("table")]
    [InlineData("sql")]
    public async Task ADeactivatedKey_IsNotPromotedAgain(string kind)
    {
        var store = await StoreAsync(kind);
        var key = Key();
        await store.StoreAsync(key);

        await store.DeactivateKeyAsync(key.KeyId);
        var signer = await EnsureAsync(store);

        Assert.NotEqual(key.KeyId, signer.KeyId);
        var kept = (await store.GetAllAsync()).Single(k => k.KeyId == key.KeyId);
        Assert.False(kept.IsActive);
        Assert.Contains(await ProtocolSigningKeyOps.BuildJwksAsync(store), k => k.Kid == key.KeyId);
    }

    [Theory]
    [InlineData("table")]
    [InlineData("sql")]
    public async Task ADeactivatedKey_IsNotCountedAsTheSuccessor(string kind)
    {
        var store = await StoreAsync(kind);
        var deactivated = Key();
        await store.StoreAsync(deactivated);
        await store.DeactivateKeyAsync(deactivated.KeyId);
        var expiring = Key();
        expiring.ExpiresAt = DateTimeOffset.UtcNow.AddHours(12);
        await store.StoreAsync(expiring);

        Assert.True(await ProtocolSigningKeyOps.PublishSuccessorIfDueAsync(store, 90, NullLogger.Instance));

        Assert.Equal(3, (await store.GetAllAsync()).Count);
    }
}
