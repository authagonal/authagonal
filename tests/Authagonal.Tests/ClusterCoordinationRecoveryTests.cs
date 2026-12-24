using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Authagonal.AzureProvider.Clustering;
using Authagonal.Core.Clustering;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// The cluster event bus and the leader lease come back by themselves from a failing handler, a failing poll, a
/// failed first create and a table or container that goes away.
/// </summary>
[Collection("Azurite")]
public class ClusterCoordinationRecoveryTests(AzuriteFixture azurite)
{
    /// <summary>Returns a canned status for the first request matching <paramref name="match"/>, passes everything else through.</summary>
    private sealed class FailFirstHandler(Func<HttpRequestMessage, bool> match, HttpStatusCode status) : DelegatingHandler(new HttpClientHandler())
    {
        public int Injected;
        public List<string> Seen { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Seen) Seen.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            if (match(request) && Interlocked.Increment(ref Injected) == 1)
                return new HttpResponseMessage(status) { RequestMessage = request, Content = new StringContent("") };
            return await base.SendAsync(request, ct);
        }
    }

    // ---- A cancellation that is not the bus's own does not end the poll loop ----

    [Fact]
    public Task TableBus_HandlerThrowsTaskCanceled_LoopStillDeliversLaterEvents() => RunHandlerThrows(() => new TaskCanceledException("simulated HttpClient timeout"));

    // The same flow with an exception that is not a cancellation.
    [Fact]
    public Task Control_TableBus_HandlerThrowsInvalidOperation_LoopStillDeliversLaterEvents() => RunHandlerThrows(() => new InvalidOperationException("boom"));

    private async Task RunHandlerThrows(Func<Exception> make)
    {
        var table = $"clusterevents{Guid.NewGuid():N}";
        var bus = new TableClusterEventBus(
            new TableServiceClient(azurite.ConnectionString).GetTableClient(table),
            TimeSpan.FromMilliseconds(200), NullLogger<TableClusterEventBus>.Instance);

        var calls = 0;
        var delivered = new List<string>();
        bus.Subscribe("cors.origins.changed", (payload, _) =>
        {
            var n = Interlocked.Increment(ref calls);
            var s = Encoding.UTF8.GetString(payload.Span);
            lock (delivered) delivered.Add(s);
            // e.g. an HttpClient timeout inside a handler: TaskCanceledException, bus token NOT cancelled.
            if (n == 1) throw make();
            return Task.CompletedTask;
        });

        await bus.StartAsync(CancellationToken.None);
        try
        {
            await bus.PublishAsync("cors.origins.changed", Encoding.UTF8.GetBytes("first"));
            await WaitForAsync(() => Volatile.Read(ref calls) >= 1, TimeSpan.FromSeconds(15));

            // Handler for the first event has run and thrown. Give the loop several poll ticks, then publish the second.
            await Task.Delay(1000);
            await bus.PublishAsync("cors.origins.changed", Encoding.UTF8.GetBytes("second"));
            await Task.Delay(3000); // 15 poll intervals

            string[] snapshot; lock (delivered) snapshot = delivered.ToArray();
            Assert.True(snapshot.Contains("second"),
                $"second event never delivered after first handler threw. handler calls={calls}, delivered=[{string.Join(",", snapshot)}]");
        }
        finally
        {
            await bus.StopAsync(CancellationToken.None);
        }
    }

    // ---- A failed first create is tried again ----

    [Fact]
    public async Task BlobLease_FirstContainerCreateFails_SecondAcquireStillSucceeds()
    {
        var handler = new FailFirstHandler(
            r => r.Method == HttpMethod.Put && r.RequestUri!.Query.Contains("restype=container") && !r.RequestUri.Query.Contains("comp="),
            HttpStatusCode.Forbidden);
        var options = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2024_11_04)
        {
            Transport = new HttpClientTransport(new HttpClient(handler)),
        };
        options.Retry.MaxRetries = 0;

        var provider = new BlobLeaseProvider(new BlobServiceClient(azurite.ConnectionString, options),
            $"lease{Guid.NewGuid():N}", NullLogger<BlobLeaseProvider>.Instance);

        string first;
        try { first = (await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15))).ToString(); }
        catch (Exception ex) { first = $"threw {ex.GetType().Name}: {ex.Message.Split('\n')[0]}"; }

        Assert.Equal(1, handler.Injected);

        // Second attempt: the injected fault is over, Azurite is healthy.
        bool second;
        try { second = await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15)); }
        catch (Exception ex)
        {
            string[] seen; lock (handler.Seen) seen = handler.Seen.ToArray();
            Assert.Fail($"2nd acquire threw {ex.GetType().Name}: {ex.Message.Split('\n')[0]} | 1st attempt: {first} | requests: {string.Join(" ; ", seen)}");
            return;
        }
        Assert.True(second, $"2nd acquire returned false; 1st attempt: {first}");
    }

    [Fact]
    public async Task TableBus_FirstTableCreateFails_LaterPublishStillSucceeds()
    {
        var handler = new FailFirstHandler(
            r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/Tables"),
            HttpStatusCode.Forbidden);
        var options = new TableClientOptions { Transport = new HttpClientTransport(new HttpClient(handler)) };
        options.Retry.MaxRetries = 0;

        var bus = new TableClusterEventBus(
            new TableServiceClient(azurite.ConnectionString, options).GetTableClient($"clusterevents{Guid.NewGuid():N}"),
            TimeSpan.FromMilliseconds(200), NullLogger<TableClusterEventBus>.Instance);

        string first;
        try { await bus.PublishAsync("t", new byte[] { 1 }); first = "ok"; }
        catch (Exception ex) { first = $"threw {ex.GetType().Name}: {ex.Message.Split('\n')[0]}"; }

        Assert.Equal(1, handler.Injected);

        var failures = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            try { await bus.PublishAsync("t", new byte[] { 2 }); return; }
            catch (Exception ex) { failures.Add($"{ex.GetType().Name}: {ex.Message.Split('\n')[0]}"); }
        }
        Assert.Fail($"3 further publishes all failed after the first table create failed. 1st publish: {first} | later: {string.Join(" ; ", failures)}");
    }

    // ---- The poll itself failing ----

    [Fact]
    public async Task TableBus_QueryTimesOut_PollingContinues()
    {
        var handler = new FaultHandler { Answer = r => IsQuery(r) ? throw new TaskCanceledException("simulated SDK timeout") : null };
        var log = new LevelLog<TableClusterEventBus>();
        var bus = NewTableBus(TableName(), handler, log);
        var delivered = Collect(bus, "t");

        await bus.StartAsync(CancellationToken.None);
        try
        {
            // A second failed poll can only happen if the first one did not end the loop.
            await WaitForAsync(() => handler.Requests.Count(r => r.Contains("()")) >= 2, TimeSpan.FromSeconds(15));
            Assert.True(log.Count(LogLevel.Error) >= 1);

            handler.Answer = null;
            await bus.PublishAsync("t", "after"u8.ToArray());
            await WaitForAsync(() => delivered.Contains("after"), TimeSpan.FromSeconds(15));
        }
        finally
        {
            await bus.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TableBus_PollKeepsFailing_IsRetriedAtThePollIntervalAndLoggedAsAnError()
    {
        var handler = new FaultHandler { Answer = r => IsQuery(r) ? Refused(r) : null };
        var log = new LevelLog<TableClusterEventBus>();
        var bus = NewTableBus(TableName(), handler, log);
        Collect(bus, "t");

        var elapsed = Stopwatch.StartNew();
        await bus.StartAsync(CancellationToken.None);
        await Task.Delay(2000);
        await bus.StopAsync(CancellationToken.None);
        elapsed.Stop();

        var polls = handler.Requests.Count(r => r.Contains("()"));
        Assert.InRange(polls, 2, (int)(elapsed.Elapsed.TotalMilliseconds / 200) + 2);
        Assert.InRange(log.Count(LogLevel.Error), 1, polls);
    }

    [Fact]
    public async Task TableBus_StopAsync_EndsTheLoopWhileAHandlerIsWaiting()
    {
        var log = new LevelLog<TableClusterEventBus>();
        var bus = NewTableBus(TableName(), new FaultHandler(), log);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.Subscribe("t", async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        });

        await bus.StartAsync(CancellationToken.None);
        await bus.PublishAsync("t", new byte[] { 1 });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));

        await bus.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, log.Count(LogLevel.Error));
    }

    // ---- The table or container going away, or not being creatable ----

    [Fact]
    public async Task TableBus_TableDeletedUnderAPublisher_IsCreatedAgainByTheNextPublish()
    {
        var table = TableName();
        var bus = NewTableBus(table, new FaultHandler(), new LevelLog<TableClusterEventBus>());
        await bus.PublishAsync("t", new byte[] { 1 });

        await Admin().DeleteTableAsync(table);

        var gone = await Assert.ThrowsAsync<RequestFailedException>(() => bus.PublishAsync("t", new byte[] { 2 }));
        Assert.Equal(404, gone.Status);
        await bus.PublishAsync("t", new byte[] { 3 });
    }

    [Fact]
    public async Task TableBus_TableDeletedUnderASubscriber_IsCreatedAgainByThePoll()
    {
        var table = TableName();
        var log = new LevelLog<TableClusterEventBus>();
        var bus = NewTableBus(table, new FaultHandler(), log);
        var delivered = Collect(bus, "t");

        await bus.StartAsync(CancellationToken.None);
        try
        {
            await bus.PublishAsync("t", "before"u8.ToArray());
            await WaitForAsync(() => delivered.Contains("before"), TimeSpan.FromSeconds(15));

            await Admin().DeleteTableAsync(table);

            // Nothing is published meanwhile: the poll alone has to notice and create it.
            await WaitForAsync(() => TableExistsAsync(table), TimeSpan.FromSeconds(15));
            Assert.True(log.Count(LogLevel.Error) >= 1);

            var publisher = NewTableBus(table, new FaultHandler(), new LevelLog<TableClusterEventBus>());
            await publisher.PublishAsync("t", "after"u8.ToArray());
            await WaitForAsync(() => delivered.Contains("after"), TimeSpan.FromSeconds(15));
        }
        finally
        {
            await bus.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TableBus_TableCannotBeCreated_TriesAgainEveryTime_AndWarnsOnce()
    {
        var handler = new FaultHandler { Answer = r => IsTableCreate(r) ? Refused(r) : null };
        var log = new LevelLog<TableClusterEventBus>();
        var bus = NewTableBus(TableName(), handler, log);

        await Assert.ThrowsAsync<RequestFailedException>(() => bus.PublishAsync("t", new byte[] { 1 }));
        await Assert.ThrowsAsync<RequestFailedException>(() => bus.PublishAsync("t", new byte[] { 2 }));

        Assert.Equal(2, handler.Requests.Count(IsTableCreateLine));
        Assert.Equal(1, log.Count(LogLevel.Warning));
    }

    [Fact]
    public async Task TableBus_TableThatAlreadyExists_IsEnsuredOnce()
    {
        var table = TableName();
        await Admin().CreateTableAsync(table);
        var handler = new FaultHandler();
        var log = new LevelLog<TableClusterEventBus>();
        var bus = NewTableBus(table, handler, log);

        for (var i = 0; i < 3; i++)
            await bus.PublishAsync("t", new byte[] { 1 });

        Assert.Single(handler.Requests, r => IsTableCreateLine(r));
        Assert.Equal(0, log.Count(LogLevel.Warning));
    }

    [Fact]
    public async Task BlobLease_ContainerDeletedWhileHeld_ReadsAsNotAcquiredThenRecovers()
    {
        var container = $"lease{Guid.NewGuid():N}";
        var log = new LevelLog<BlobLeaseProvider>();
        var provider = NewLeaseProvider(container, new FaultHandler(), log);
        Assert.True(await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15)));

        await new BlobServiceClient(azurite.ConnectionString).DeleteBlobContainerAsync(container);

        Assert.False(await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15)));
        Assert.Equal(1, log.Count(LogLevel.Warning));
        Assert.True(await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public async Task BlobLease_ContainerCannotBeCreated_ReadsAsNotAcquired()
    {
        var handler = new FaultHandler { Answer = r => IsContainerCreate(r) ? Refused(r) : null };
        var log = new LevelLog<BlobLeaseProvider>();
        var provider = NewLeaseProvider($"lease{Guid.NewGuid():N}", handler, log);

        Assert.False(await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15)));
        Assert.False(await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15)));
        Assert.True(log.Count(LogLevel.Warning) >= 2);

        handler.Answer = null;
        Assert.True(await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public async Task BlobLease_ContainerThatAlreadyExists_IsEnsuredOnce()
    {
        var container = $"lease{Guid.NewGuid():N}";
        await new BlobServiceClient(azurite.ConnectionString).CreateBlobContainerAsync(container);
        var handler = new FaultHandler();
        var log = new LevelLog<BlobLeaseProvider>();
        var provider = NewLeaseProvider(container, handler, log);

        for (var i = 0; i < 3; i++)
            Assert.True(await provider.TryAcquireOrRenewAsync("leader", "A", TimeSpan.FromSeconds(15)));

        Assert.Single(handler.Requests, r => r.StartsWith("PUT", StringComparison.Ordinal) && r.EndsWith("?restype=container", StringComparison.Ordinal));
        Assert.Equal(0, log.Count(LogLevel.Warning));
    }

    // ---- Harness ----

    // ---- A row that cannot be decoded is skipped ----

    [Fact]
    public async Task TableBus_UndecodableRows_AreSkippedAndTheRestDeliveredOnce()
    {
        var table = TableName();
        var log = new MessageLog<TableClusterEventBus>();
        var client = new TableServiceClient(azurite.ConnectionString).GetTableClient(table);
        var bus = new TableClusterEventBus(client, TimeSpan.FromSeconds(1), log);

        await ClusterBusScenarios.UndecodableRowsAreSkippedAsync(bus, log, async () =>
        {
            await client.CreateIfNotExistsAsync();
            object?[] payloads = [ClusterBusScenarios.NotBase64, null, 5];
            var ids = new List<string>();
            foreach (var payload in payloads)
            {
                var row = new TableEntity(ClusterBusScenarios.PoisonTopic, ClusterBusScenarios.NewRowId());
                if (payload is not null) row["Payload"] = payload;
                await client.AddEntityAsync(row);
                ids.Add(row.RowKey);
            }
            return ids;
        });
    }

    /// <summary>Passes requests to Azurite, except where <see cref="Answer"/> returns a response or throws.</summary>
    private sealed class FaultHandler() : DelegatingHandler(new HttpClientHandler())
    {
        private volatile Func<HttpRequestMessage, HttpResponseMessage?>? _answer;
        public Func<HttpRequestMessage, HttpResponseMessage?>? Answer { get => _answer; set => _answer = value; }
        public ConcurrentQueue<string> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Enqueue($"{request.Method} {request.RequestUri!.PathAndQuery}");
            return Answer?.Invoke(request) ?? await base.SendAsync(request, ct);
        }
    }

    private sealed class LevelLog<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<LogLevel> _levels = new();
        public int Count(LogLevel level) => _levels.Count(l => l == level);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => _levels.Enqueue(logLevel);
    }

    private static bool IsQuery(HttpRequestMessage r) =>
        r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.EndsWith("()", StringComparison.Ordinal);

    private static bool IsTableCreate(HttpRequestMessage r) =>
        r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/Tables", StringComparison.Ordinal);

    private static bool IsTableCreateLine(string request) =>
        request.StartsWith("POST ", StringComparison.Ordinal) && request.Split('?')[0].EndsWith("/Tables", StringComparison.Ordinal);

    private static bool IsContainerCreate(HttpRequestMessage r) =>
        r.Method == HttpMethod.Put && r.RequestUri!.Query == "?restype=container";

    private static HttpResponseMessage Refused(HttpRequestMessage request) =>
        new(HttpStatusCode.Forbidden) { RequestMessage = request, Content = new StringContent("") };

    private static string TableName() => $"clusterevents{Guid.NewGuid():N}";

    private TableServiceClient Admin() => new(azurite.ConnectionString);

    private async Task<bool> TableExistsAsync(string table)
    {
        await foreach (var item in Admin().QueryAsync())
            if (item.Name == table) return true;
        return false;
    }

    private TableClusterEventBus NewTableBus(string table, FaultHandler handler, ILogger<TableClusterEventBus> log)
    {
        var options = new TableClientOptions { Transport = new HttpClientTransport(new HttpClient(handler)) };
        options.Retry.MaxRetries = 0;
        return new TableClusterEventBus(
            new TableServiceClient(azurite.ConnectionString, options).GetTableClient(table),
            TimeSpan.FromMilliseconds(200), log);
    }

    private BlobLeaseProvider NewLeaseProvider(string container, FaultHandler handler, ILogger<BlobLeaseProvider> log)
    {
        var options = new BlobClientOptions(BlobClientOptions.ServiceVersion.V2024_11_04)
        {
            Transport = new HttpClientTransport(new HttpClient(handler)),
        };
        options.Retry.MaxRetries = 0;
        return new BlobLeaseProvider(new BlobServiceClient(azurite.ConnectionString, options), container, log);
    }

    private static ConcurrentBag<string> Collect(IClusterEventBus bus, string topic)
    {
        var delivered = new ConcurrentBag<string>();
        bus.Subscribe(topic, (payload, _) =>
        {
            delivered.Add(Encoding.UTF8.GetString(payload.Span));
            return Task.CompletedTask;
        });
        return delivered;
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail("Condition not met within timeout");
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail("Condition not met within timeout");
    }
}

/// <summary>The same promise for every bus: a handler whose own HTTP call times out does not end polling.</summary>
internal static class ClusterBusScenarios
{
    public const string PoisonTopic = "poison-topic";
    public const string NotBase64 = "s3cret-payload!!";

    public static string NewRowId() => $"{DateTimeOffset.UtcNow.UtcTicks:D19}-{Guid.NewGuid():N}";

    /// <summary>
    /// Rows that cannot be decoded, between two good ones. <paramref name="plant"/> writes the bad rows to the bus's
    /// store and returns their ids; each gets one Warning, and the good events arrive once each.
    /// </summary>
    public static async Task UndecodableRowsAreSkippedAsync<TBus>(
        TBus bus, MessageLog<TBus> log, Func<Task<List<string>>> plant)
        where TBus : IClusterEventBus, IHostedService
    {
        var delivered = new ConcurrentQueue<string>();
        using var subscription = bus.Subscribe(PoisonTopic, (payload, _) =>
        {
            delivered.Enqueue(Encoding.UTF8.GetString(payload.Span));
            return Task.CompletedTask;
        });

        List<string> badIds;
        await bus.StartAsync(CancellationToken.None);
        try
        {
            await bus.PublishAsync(PoisonTopic, "before"u8.ToArray());
            badIds = await plant();
            await bus.PublishAsync(PoisonTopic, "after"u8.ToArray());

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!delivered.Contains("after") && DateTime.UtcNow < deadline)
                await Task.Delay(100);
            await Task.Delay(3000); // three more polls, for anything delivered or warned about again
        }
        finally
        {
            await bus.StopAsync(CancellationToken.None);
        }

        Assert.Equal(["after", "before"], delivered.Order(StringComparer.Ordinal));
        var warnings = log.Messages(LogLevel.Warning);
        Assert.Equal(badIds.Count, warnings.Count);
        foreach (var id in badIds)
            Assert.Single(warnings, w => w.Contains(id) && w.Contains(PoisonTopic));
        Assert.Empty(log.Messages(LogLevel.Error));
        Assert.DoesNotContain(log.Everything, line => line.Contains("s3cret"));
    }

    public static async Task LaterEventsSurviveAHandlerTimeoutAsync<TBus>(TBus bus)
        where TBus : IClusterEventBus, IHostedService
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = bus.Subscribe("t", (payload, _) =>
        {
            if (payload.Span[0] == 1)
            {
                first.TrySetResult();
                throw new TaskCanceledException("simulated HttpClient timeout");
            }

            second.TrySetResult();
            return Task.CompletedTask;
        });

        await bus.StartAsync(CancellationToken.None);
        try
        {
            await bus.PublishAsync("t", new byte[] { 1 });
            await first.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await bus.PublishAsync("t", new byte[] { 2 });
            await second.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            await bus.StopAsync(CancellationToken.None);
        }
    }
}

/// <summary>Records each log line with its level, and whatever its exception says.</summary>
internal sealed class MessageLog<T> : ILogger<T>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _lines = new();

    public List<string> Messages(LogLevel level) => [.. _lines.Where(l => l.Level == level).Select(l => l.Message)];
    public IEnumerable<string> Everything => _lines.Select(l => $"{l.Message} {l.Exception}");

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => _lines.Enqueue((logLevel, formatter(state, exception), exception));
}
