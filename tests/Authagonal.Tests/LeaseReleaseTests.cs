using System.Data.Common;
using System.Reflection;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Clustering;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AzureProvider.Clustering;
using Authagonal.SqlProvider.Clustering;
using Authagonal.SqlProvider.Sql;
using Authagonal.Tests.Infrastructure;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Logging.Abstractions;

// ILeaseProvider.ReleaseAsync never throws, whatever the backend does: a timeout, a network failure or a
// cancellation leaves the lease to expire.

namespace Authagonal.Tests;

[Collection("Azurite")]
public sealed class BlobLeaseReleaseTests(AzuriteFixture azurite)
{
    private sealed class Faults() : DelegatingHandler(new HttpClientHandler())
    {
        public volatile Func<CancellationToken, Task<HttpResponseMessage>>? Instead;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Instead?.Invoke(ct) ?? base.SendAsync(request, ct);
    }

    private async Task<(BlobLeaseProvider, Faults)> HoldingALeaseAsync()
    {
        var faults = new Faults();
        var options = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2024_11_04)
        {
            Transport = new HttpClientTransport(new HttpClient(faults)),
        };
        options.Retry.MaxRetries = 2;
        options.Retry.Delay = options.Retry.MaxDelay = TimeSpan.FromMilliseconds(10);
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(2);
        var provider = new BlobLeaseProvider(new BlobServiceClient(azurite.ConnectionString, options),
            $"lease{Guid.NewGuid():N}", NullLogger<BlobLeaseProvider>.Instance);
        Assert.True(await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15)));
        return (provider, faults);
    }

    [Fact]
    public async Task Release_NetworkFailureOnEveryTry_DoesNotThrow()
    {
        var (provider, faults) = await HoldingALeaseAsync();
        faults.Instead = _ => Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused"));

        await provider.ReleaseAsync("leader", "A");
    }

    [Fact]
    public async Task Release_EveryTryTimesOut_DoesNotThrow()
    {
        var (provider, faults) = await HoldingALeaseAsync();
        faults.Instead = async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        };

        await provider.ReleaseAsync("leader", "A");
    }

    [Fact]
    public async Task Release_Cancelled_DoesNotThrow()
    {
        var (provider, _) = await HoldingALeaseAsync();

        await provider.ReleaseAsync("leader", "A", new CancellationToken(canceled: true));
    }
}

[Collection("Dynamo")]
public sealed class DynamoLeaseReleaseTests(DynamoFixture dynamo)
{
    /// <summary>Deletes time out, as an SDK call does.</summary>
    public class TimingOutDeletes : DispatchProxy
    {
        public IAmazonDynamoDB Inner = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IAmazonDynamoDB.DeleteItemAsync)
                ? Task.FromException<DeleteItemResponse>(new TaskCanceledException("simulated SDK timeout"))
                : targetMethod.Invoke(Inner, args);
    }

    [Fact]
    public async Task Release_TimesOut_DoesNotThrow()
    {
        var db = DispatchProxy.Create<IAmazonDynamoDB, TimingOutDeletes>();
        ((TimingOutDeletes)(object)db).Inner = dynamo.CreateClient();
        var provider = new DynamoLeaseProvider(db, "clLeaseRelease", NullLogger<DynamoLeaseProvider>.Instance);

        await provider.ReleaseAsync("leader", "A");
    }

    [Fact]
    public async Task Release_Cancelled_DoesNotThrow()
    {
        var db = dynamo.CreateClient();
        await DynamoTableProvisioner.EnsureTableAsync(db, "clLeaseRelease");
        var provider = new DynamoLeaseProvider(db, "clLeaseRelease", NullLogger<DynamoLeaseProvider>.Instance);
        Assert.True(await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15)));

        await provider.ReleaseAsync("leader", "A", new CancellationToken(canceled: true));
    }
}

public sealed class SqlLeaseReleaseTests
{
    /// <summary>Connections time out once <see cref="TimingOut"/>, as a driver call does.</summary>
    private sealed class TimingOutConnections(ISqlDialect inner) : ISqlDialect
    {
        public bool TimingOut;

        public Task PrepareAsync(DbConnection connection, CancellationToken ct) =>
            TimingOut
                ? Task.FromException(new TaskCanceledException("simulated driver timeout"))
                : inner.PrepareAsync(connection, ct);

        public string Name => inner.Name;
        public DbConnection CreateConnection() => inner.CreateConnection();
        public string TableRef(string table) => inner.TableRef(table);
        public string AttrExpression(string attribute, string? alias = null) => inner.AttrExpression(attribute, alias);
        public string AttrsParameter => inner.AttrsParameter;
        public string AttrsWith(params (string Attribute, string Value)[] assignments) => inner.AttrsWith(assignments);
        public IReadOnlyList<string> CreateTableStatements(string table) => inner.CreateTableStatements(table);
        public Task VerifyTableAsync(DbConnection connection, string table, CancellationToken ct) =>
            inner.VerifyTableAsync(connection, table, ct);
    }

    [Fact]
    public async Task Release_TimesOut_DoesNotThrow()
    {
        await using var real = SqlTestSource.Sqlite();
        var dialect = new TimingOutConnections(real.Dialect);
        await using var source = new SqlDataSource(dialect);
        await source.EnsureTableAsync("LeaseRelease");
        var provider = new SqlLeaseProvider(new SqlTable(source, "LeaseRelease"), NullLogger<SqlLeaseProvider>.Instance);
        Assert.True(await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15)));

        dialect.TimingOut = true;
        await provider.ReleaseAsync("leader", "A");
    }

    [Fact]
    public async Task Release_Cancelled_DoesNotThrow()
    {
        await using var source = SqlTestSource.Sqlite();
        await source.EnsureTableAsync("LeaseRelease");
        var provider = new SqlLeaseProvider(new SqlTable(source, "LeaseRelease"), NullLogger<SqlLeaseProvider>.Instance);
        Assert.True(await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15)));

        await provider.ReleaseAsync("leader", "A", new CancellationToken(canceled: true));
    }
}
