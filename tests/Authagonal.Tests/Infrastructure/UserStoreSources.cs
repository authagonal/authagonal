using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// A fresh user store of each shipped kind, for scenarios that run against every one of them, and the clean-up of
/// whatever it opened.
/// </summary>
public sealed class UserStoreSources : IAsyncDisposable
{
    private SqlDataSource? _sql;

    public Task<IUserStore> AzureAsync(AzuriteFixture azurite) => Task.FromResult<IUserStore>(
        AzureStores.UserStore(azurite.ConnectionString, "us" + Guid.NewGuid().ToString("N")[..10]));

    public async Task<IUserStore> SqlAsync(SqlDataSource source)
    {
        _sql = source;
        var t = await source.EnsureTablesAsync(["Users", "UserEmails", "UserLogins", "UserExternalIds"]);
        return new SqlUserStore(t["Users"], t["UserEmails"], t["UserLogins"], t["UserExternalIds"], null, null, EnvPartitioner.Live);
    }

    public async Task<IUserStore> DynamoAsync(DynamoFixture dynamo)
    {
        var db = dynamo.CreateClient();
        var prefix = $"us{Guid.NewGuid():N}"[..16];

        async Task<DynamoTable> TableAsync(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, $"{prefix}{name}");
            return new DynamoTable(db, $"{prefix}{name}");
        }

        return new DynamoUserStore(
            await TableAsync("Users"), await TableAsync("Emails"), await TableAsync("Logins"), await TableAsync("ExtIds"),
            null, null, EnvPartitioner.Live);
    }

    public async ValueTask DisposeAsync()
    {
        if (_sql is not null) await _sql.DisposeAsync();
    }
}
