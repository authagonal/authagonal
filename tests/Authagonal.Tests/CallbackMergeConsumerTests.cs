using System.Text;
using System.Text.Json;
using Authagonal.Backup;

namespace Authagonal.Tests;

/// <summary>
/// The callback merge ends when its consumer stops reading a table larger than the pipe holds.
/// </summary>
public sealed class CallbackMergeConsumerTests : IAsyncLifetime
{
    private const string Id = "20260101-000000";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"cmc{Guid.NewGuid():N}");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_dir, Id));
        var filler = new string('x', 1024);
        var users = new StringBuilder();
        for (var i = 0; i < 2000; i++)
            users.Append($"{{\"@v\":2,\"PartitionKey\":\"u{i}\",\"RowKey\":\"profile\",\"Name\":\"{filler}\"}}\n");
        await File.WriteAllTextAsync(Path.Combine(_dir, Id, "Users.jsonl"), users.ToString());
        await File.WriteAllTextAsync(Path.Combine(_dir, Id, "Clients.jsonl"),
            "{\"@v\":2,\"PartitionKey\":\"app1\",\"RowKey\":\"config\"}\n");
        var manifest = JsonSerializer.Deserialize<BackupManifest>(
            "{\"BackupId\":\"20260101-000000\",\"Tables\":{\"Users\":{\"EntityCount\":2000},"
            + "\"Clients\":{\"EntityCount\":1}}}")!;
        await new FileSystemBackupTarget(_dir).WriteManifestAsync(Id, manifest);
    }

    public Task DisposeAsync()
    {
        Directory.Delete(_dir, true);
        return Task.CompletedTask;
    }

    private MergeService Merge() => new(new FileSystemBackupSource(_dir));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_consumer_that_returns_early_skips_the_rest_of_its_table(bool readALine)
    {
        var handed = new List<string>();

        await Merge().MergeToCallbackAsync(Id, [], async (table, stream) =>
        {
            handed.Add(table);
            if (readALine) Assert.NotEqual(0, await stream.ReadAsync(new byte[16]));
        }).WaitAsync(Limit);

        Assert.Equal(["Users", "Clients"], handed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_consumer_that_throws_has_its_own_exception_surface(bool readALine)
    {
        var thrown = new InvalidDataException("consumer");

        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => Merge().MergeToCallbackAsync(Id, [], async (_, stream) =>
            {
                if (readALine) Assert.NotEqual(0, await stream.ReadAsync(new byte[16]));
                throw thrown;
            }).WaitAsync(Limit));

        Assert.Same(thrown, ex);
    }
}
