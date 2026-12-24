using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// A grant store over tables of its own on each real backend, for the tests that run over every
/// <see cref="IGrantStore"/> implementation.
/// </summary>
public static class GrantStoreBackends
{
    public static async Task<IGrantStore> SqlAsync(SqlDataSource source)
    {
        async Task<SqlTable> T(string name)
        {
            await source.EnsureTableAsync(name);
            return new SqlTable(source, name);
        }

        return new SqlGrantStore(
            await T("Grants"), await T("GrantsBySubject"), await T("GrantsByExpiry"),
            EnvPartitioner.Live, NullLogger<SqlGrantStore>.Instance);
    }

    public static async Task<IGrantStore> DynamoAsync(DynamoFixture dynamo)
    {
        var db = dynamo.CreateClient();
        var prefix = NewPrefix();

        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name);
            return new DynamoTable(db, prefix + name);
        }

        return new DynamoGrantStore(
            await T("Grants"), await T("GrantsBySubject"), await T("GrantsByExpiry"),
            EnvPartitioner.Live, NullLogger<DynamoGrantStore>.Instance);
    }

    public static async Task<IGrantStore> TableAsync(AzuriteFixture azurite)
    {
        var service = new TableServiceClient(azurite.ConnectionString);
        var prefix = NewPrefix();

        async Task<TableClient> T(string name)
        {
            var table = service.GetTableClient(prefix + name);
            await table.CreateIfNotExistsAsync();
            return table;
        }

        return new TableGrantStore(
            await T("Grants"), await T("GrantsBySubject"), await T("GrantsByExpiry"),
            EnvPartitioner.Live, NullLogger<TableGrantStore>.Instance);
    }

    private static string NewPrefix() => $"grants{Guid.NewGuid():N}"[..20];
}
