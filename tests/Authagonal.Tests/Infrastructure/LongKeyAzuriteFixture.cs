using Azure;
using Azure.Data.Tables;
using Testcontainers.Azurite;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// Azurite holding PartitionKey and RowKey to Azure Table's documented 1024 characters. The emulator stops at
/// 512 as it ships, so nothing between the two can be tested against the shared container.
/// </summary>
public sealed class LongKeyAzuriteFixture : IAsyncLifetime
{
    private readonly AzuriteContainer _container = new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:latest")
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        var patched = await _container.ExecAsync(
        [
            "sed", "-i", "s/DEFAULT_KEY_MAX_LENGTH = 512;/DEFAULT_KEY_MAX_LENGTH = 1024;/",
            "/opt/azurite/dist/src/table/utils/constants.js",
        ]);
        Assert.Equal(0, patched.ExitCode);
        await _container.StopAsync();
        await _container.StartAsync();

        // The image is not pinned: a release that keeps the limit elsewhere has to fail here, not pass quietly.
        var table = AzureStores.Table(ConnectionString, "limitprobe");
        await table.AddEntityAsync(new TableEntity("p", new string('a', 1024)));
        var refused = await Assert.ThrowsAsync<RequestFailedException>(
            () => table.AddEntityAsync(new TableEntity("p", new string('a', 1025))));
        Assert.Equal(400, refused.Status);
    }

    public async Task DisposeAsync() => await _container.DisposeAsync();
}
