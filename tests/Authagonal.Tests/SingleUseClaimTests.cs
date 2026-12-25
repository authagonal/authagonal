using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Oidc;
using Authagonal.Server.Services.Saml;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// Things that may be used once, claimed by several callers at the same moment: exactly one of them gets it. Many
/// keys, since on a store that let two through they did so on most keys and not on all.
/// </summary>
public abstract class SingleUseGrantScenarios
{
    protected const int Keys = 40;
    protected const int Callers = 4;

    protected abstract Task<IGrantStore> CreateStoreAsync();

    [Fact]
    public async Task AGrantClaimedByCallersAtOnce_GoesToOne()
    {
        var store = await CreateStoreAsync();
        var winners = new List<int>();

        for (var i = 0; i < Keys; i++)
        {
            var key = Guid.NewGuid().ToString("N");
            await store.StoreAsync(new PersistedGrant
            {
                Key = key,
                Type = "password_reset",
                SubjectId = "someone",
                ClientId = "a-client",
                Data = "{}",
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            });

            var claims = await Task.WhenAll(Enumerable.Range(0, Callers).Select(_ => Task.Run(() => store.TryConsumeAsync(key))));
            winners.Add(claims.Count(won => won));
        }

        Assert.All(winners, won => Assert.Equal(1, won));
    }
}

[Collection("Azurite")]
public sealed class AzureSingleUseClaimTests(AzuriteFixture azurite) : SingleUseGrantScenarios
{
    protected override Task<IGrantStore> CreateStoreAsync() => GrantStoreBackends.TableAsync(azurite);

    private Azure.Data.Tables.TableClient Table() =>
        AzureStores.Table(azurite.ConnectionString, "su" + Guid.NewGuid().ToString("N")[..12]);

    private static readonly IOptions<CacheOptions> Cache = Options.Create(new CacheOptions());

    [Fact]
    public async Task AFederationStateAnsweredByCallbacksAtOnce_GoesToOne()
    {
        var store = new OidcStateStore(Table(), Cache);
        var winners = new List<int>();

        for (var i = 0; i < Keys; i++)
        {
            var state = Guid.NewGuid().ToString("N");
            await store.StoreAsync(state, "connection", "/", "verifier", "nonce");

            var claims = await Task.WhenAll(Enumerable.Range(0, Callers).Select(_ => Task.Run(() => store.ConsumeAsync(state))));
            winners.Add(claims.Count(data => data is not null));
        }

        Assert.All(winners, won => Assert.Equal(1, won));
    }

    [Fact]
    public async Task ASamlRequestAnsweredByResponsesAtOnce_GoesToOne()
    {
        var cache = new SamlReplayCache(Table(), Cache);
        var winners = new List<int>();

        for (var i = 0; i < Keys; i++)
        {
            var requestId = "_" + Guid.NewGuid().ToString("N");
            await cache.StoreRequestIdAsync(requestId, "connection");

            var claims = await Task.WhenAll(Enumerable.Range(0, Callers)
                .Select(_ => Task.Run(() => cache.ValidateAndConsumeRequestAsync(requestId))));
            winners.Add(claims.Count(state => state is not null));
        }

        Assert.All(winners, won => Assert.Equal(1, won));
    }
}

public sealed class SqliteSingleUseClaimTests : SingleUseGrantScenarios, IAsyncLifetime
{
    private readonly Authagonal.SqlProvider.Sql.SqlDataSource _source = SqlTestSource.Sqlite();

    protected override Task<IGrantStore> CreateStoreAsync() => GrantStoreBackends.SqlAsync(_source);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _source.DisposeAsync();
}

[Collection("Postgres")]
public sealed class PostgresSingleUseClaimTests(PostgresFixture postgres) : SingleUseGrantScenarios, IAsyncLifetime
{
    private readonly Authagonal.SqlProvider.Sql.SqlDataSource _source = SqlTestSource.Postgres(postgres.ConnectionString);

    protected override Task<IGrantStore> CreateStoreAsync() => GrantStoreBackends.SqlAsync(_source);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _source.DisposeAsync();
}

[Collection("Dynamo")]
public sealed class DynamoSingleUseClaimTests(DynamoFixture dynamo) : SingleUseGrantScenarios
{
    protected override Task<IGrantStore> CreateStoreAsync() => GrantStoreBackends.DynamoAsync(dynamo);
}
