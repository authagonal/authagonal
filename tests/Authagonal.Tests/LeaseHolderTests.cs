using Authagonal.AwsProvider.Clustering;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AzureProvider.Clustering;
using Authagonal.Core.Clustering;
using Authagonal.SqlProvider.Clustering;
using Authagonal.SqlProvider.Sql;
using Authagonal.Tests.Infrastructure;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// A lease is held on behalf of one nodeId, also when two of them share a provider instance. Each scenario takes
/// the shared instance and a second one over the same storage, standing for another process.
/// </summary>
internal static class LeaseHolderScenarios
{
    private const string Resource = "leader";
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private static Task<bool> AcquireAsync(ILeaseProvider provider, string node) =>
        provider.TryAcquireOrRenewAsync(Resource, node, Ttl);

    public static async Task AnotherNodeIsRefusedAsync(ILeaseProvider shared, ILeaseProvider other)
    {
        Assert.True(await AcquireAsync(shared, "A"));
        Assert.False(await AcquireAsync(shared, "B"));
        Assert.False(await AcquireAsync(other, "C"));
    }

    public static async Task AnotherNodesReleaseDoesNothingAsync(ILeaseProvider shared, ILeaseProvider other)
    {
        Assert.True(await AcquireAsync(shared, "A"));
        await shared.ReleaseAsync(Resource, "B");
        Assert.False(await AcquireAsync(other, "C"));
    }

    public static async Task AfterAReleaseAnotherNodeAcquiresAsync(ILeaseProvider shared, ILeaseProvider other)
    {
        Assert.True(await AcquireAsync(shared, "A"));
        await shared.ReleaseAsync(Resource, "A");
        Assert.True(await AcquireAsync(shared, "B"));
        Assert.False(await AcquireAsync(other, "C"));
    }

    public static async Task TheHolderStillRenewsAsync(ILeaseProvider shared, ILeaseProvider other)
    {
        Assert.True(await AcquireAsync(shared, "A"));
        await AcquireAsync(shared, "B");
        Assert.True(await AcquireAsync(shared, "A"));
        Assert.False(await AcquireAsync(other, "C"));
    }
}

[Collection("Azurite")]
public sealed class BlobLeaseHolderTests(AzuriteFixture azurite)
{
    private readonly string _container = $"lease{Guid.NewGuid():N}";

    /// <summary>Passes requests to Azurite, unless <see cref="Intercept"/> answers one.</summary>
    private sealed class Interceptor() : DelegatingHandler(new HttpClientHandler())
    {
        public volatile Func<HttpRequestMessage, Task<HttpResponseMessage?>>? Intercept;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            (Intercept is { } intercept ? await intercept(request) : null) ?? await base.SendAsync(request, ct);
    }

    private BlobLeaseProvider Provider(Interceptor? handler = null)
    {
        var options = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2024_11_04)
        {
            Transport = new HttpClientTransport(new HttpClient(handler ?? new Interceptor())),
        };
        options.Retry.MaxRetries = 0;
        return new BlobLeaseProvider(new BlobServiceClient(azurite.ConnectionString, options), _container,
            NullLogger<BlobLeaseProvider>.Instance);
    }

    /// <summary>Ends the lease in storage, so the provider still believes what it was last told.</summary>
    private Task LoseTheLeaseAsync() =>
        new BlobServiceClient(azurite.ConnectionString, new BlobClientOptions(BlobClientOptions.ServiceVersion.V2024_11_04))
            .GetBlobContainerClient(_container).GetBlobClient("leases/leader").GetBlobLeaseClient().BreakAsync(TimeSpan.Zero);

    private static Task<bool> AcquireAsync(ILeaseProvider provider, string node) =>
        provider.TryAcquireOrRenewAsync("leader", node, TimeSpan.FromSeconds(30));

    [Fact]
    public Task AnotherNode_IsRefused() => LeaseHolderScenarios.AnotherNodeIsRefusedAsync(Provider(), Provider());

    [Fact]
    public Task AnotherNodesRelease_DoesNothing() =>
        LeaseHolderScenarios.AnotherNodesReleaseDoesNothingAsync(Provider(), Provider());

    [Fact]
    public Task AfterARelease_AnotherNodeAcquires() =>
        LeaseHolderScenarios.AfterAReleaseAnotherNodeAcquiresAsync(Provider(), Provider());

    [Fact]
    public Task TheHolder_StillRenews() => LeaseHolderScenarios.TheHolderStillRenewsAsync(Provider(), Provider());

    [Fact]
    public async Task ALeaseLostInStorage_GoesToTheNodeThatAsks()
    {
        var shared = Provider();
        Assert.True(await AcquireAsync(shared, "A"));
        await LoseTheLeaseAsync();

        Assert.True(await AcquireAsync(shared, "B"));
        Assert.False(await AcquireAsync(shared, "A"));
        await shared.ReleaseAsync("leader", "A");
        Assert.False(await AcquireAsync(Provider(), "C"));
    }

    [Fact]
    public async Task ARenewThatFindsTheLeaseTaken_LeavesTheNewHolder()
    {
        var handler = new Interceptor();
        var shared = Provider(handler);
        Assert.True(await AcquireAsync(shared, "A"));

        // B takes the lease while A's renew is on its way.
        handler.Intercept = async request =>
        {
            if (!request.Headers.TryGetValues("x-ms-lease-action", out var action) || action.Single() != "renew")
                return null;
            handler.Intercept = null;
            await LoseTheLeaseAsync();
            Assert.True(await AcquireAsync(shared, "B"));
            return null;
        };
        Assert.False(await AcquireAsync(shared, "A"));

        // Releasing works only if B is still remembered as the holder.
        await shared.ReleaseAsync("leader", "B");
        Assert.True(await AcquireAsync(Provider(), "C"));
    }

    [Fact]
    public async Task ACallThatFindsNothingThere_LeavesAHolderThatCameAfterIt()
    {
        var handler = new Interceptor();
        var shared = Provider(handler);
        Assert.True(await AcquireAsync(shared, "A"));

        // B takes the lease after A's call has started, and A's call is then told the container is not there.
        var missing = false;
        handler.Intercept = async request =>
        {
            if (!missing)
            {
                handler.Intercept = null;
                await LoseTheLeaseAsync();
                Assert.True(await AcquireAsync(shared, "B"));
                missing = true;
                handler.Intercept = r => Task.FromResult<HttpResponseMessage?>(NotFound(r));
            }
            return NotFound(request);
        };
        Assert.False(await AcquireAsync(shared, "A"));
        handler.Intercept = null;

        await shared.ReleaseAsync("leader", "B");
        Assert.True(await AcquireAsync(Provider(), "C"));
    }

    private static HttpResponseMessage NotFound(HttpRequestMessage request) =>
        new(System.Net.HttpStatusCode.NotFound) { RequestMessage = request, Content = new StringContent("") };
}

[Collection("Dynamo")]
public sealed class DynamoLeaseHolderTests(DynamoFixture dynamo)
{
    private async Task<(ILeaseProvider, ILeaseProvider)> ProvidersAsync()
    {
        var db = dynamo.CreateClient();
        var table = $"clHolder{Guid.NewGuid():N}";
        await DynamoTableProvisioner.EnsureTableAsync(db, table);
        ILeaseProvider Provider() => new DynamoLeaseProvider(db, table, NullLogger<DynamoLeaseProvider>.Instance);
        return (Provider(), Provider());
    }

    [Fact]
    public async Task AnotherNode_IsRefused()
    {
        var (shared, other) = await ProvidersAsync();
        await LeaseHolderScenarios.AnotherNodeIsRefusedAsync(shared, other);
    }

    [Fact]
    public async Task AnotherNodesRelease_DoesNothing()
    {
        var (shared, other) = await ProvidersAsync();
        await LeaseHolderScenarios.AnotherNodesReleaseDoesNothingAsync(shared, other);
    }

    [Fact]
    public async Task AfterARelease_AnotherNodeAcquires()
    {
        var (shared, other) = await ProvidersAsync();
        await LeaseHolderScenarios.AfterAReleaseAnotherNodeAcquiresAsync(shared, other);
    }

    [Fact]
    public async Task TheHolder_StillRenews()
    {
        var (shared, other) = await ProvidersAsync();
        await LeaseHolderScenarios.TheHolderStillRenewsAsync(shared, other);
    }
}

public sealed class SqlLeaseHolderTests
{
    private static async Task RunAsync(Func<ILeaseProvider, ILeaseProvider, Task> scenario)
    {
        await using var source = SqlTestSource.Sqlite();
        await source.EnsureTableAsync("LeaseHolder");
        ILeaseProvider Provider() =>
            new SqlLeaseProvider(new SqlTable(source, "LeaseHolder"), NullLogger<SqlLeaseProvider>.Instance);
        await scenario(Provider(), Provider());
    }

    [Fact]
    public Task AnotherNode_IsRefused() => RunAsync(LeaseHolderScenarios.AnotherNodeIsRefusedAsync);

    [Fact]
    public Task AnotherNodesRelease_DoesNothing() => RunAsync(LeaseHolderScenarios.AnotherNodesReleaseDoesNothingAsync);

    [Fact]
    public Task AfterARelease_AnotherNodeAcquires() =>
        RunAsync(LeaseHolderScenarios.AfterAReleaseAnotherNodeAcquiresAsync);

    [Fact]
    public Task TheHolder_StillRenews() => RunAsync(LeaseHolderScenarios.TheHolderStillRenewsAsync);
}
