using System.Collections.Concurrent;
using Authagonal.Core.Clustering;
using Azure;
using Azure.Data.Tables;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Authagonal.AzureProvider.Clustering;

/// <summary>
/// Cross-node event bus backed by an append-only Azure Table log. <see cref="PublishAsync"/> appends
/// a row (PartitionKey = topic); every node polls for rows past its per-topic high-water cursor and
/// dispatches them to local subscribers. No peer discovery or per-replica addressing — works on ACA
/// and AKS alike. Delivery is at-least-once and unordered; handlers must be idempotent. Old rows are
/// pruned opportunistically.
/// </summary>
public sealed class TableClusterEventBus : IClusterEventBus, IHostedService, IAsyncDisposable
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    private readonly TableClient _table;
    private readonly TimeSpan _pollInterval;
    private readonly ILogger<TableClusterEventBus> _logger;
    private readonly ConcurrentDictionary<string, Topic> _topics = new();

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _pollCount;
    private volatile bool _tableReady;
    private volatile bool _createRefusalLogged;
    // Publishers and the poll loop both ensure the table, so this one is taken under itself.
    private readonly ClusterPollFailures _ensureFailures = new();

    /// <summary>What the failure log lines are timed against.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public TableClusterEventBus(TableClient table, TimeSpan pollInterval, ILogger<TableClusterEventBus> logger)
    {
        _table = table;
        _pollInterval = pollInterval;
        _logger = logger;
    }

    public async Task PublishAsync(string topic, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct).ConfigureAwait(false);
        var entity = new ClusterEventEntity
        {
            PartitionKey = topic,
            RowKey = NewRowKey(DateTimeOffset.UtcNow),
            Payload = Convert.ToBase64String(payload.Span),
        };
        try
        {
            await _table.AddEntityAsync(entity, ct).ConfigureAwait(false);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            _tableReady = false; // the table is gone; the next call creates it again
            throw;
        }
    }

    public IDisposable Subscribe(string topic, Func<ReadOnlyMemory<byte>, CancellationToken, Task> handler)
    {
        var t = _topics.GetOrAdd(topic, name => new Topic(name));
        var sub = new Subscription(t, handler);
        t.Handlers[sub] = 0;
        return sub;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Only deliver events published from now on — don't replay the whole log at boot.
        var start = NewRowKey(DateTimeOffset.UtcNow);
        foreach (var t in _topics.Values)
            t.Cursor ??= start;
        _loop = Task.Run(() => PollLoopAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is null) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch { /* shutting down */ }
        }
    }

    private async Task EnsureTableAsync(CancellationToken ct)
    {
        if (_tableReady) return;
        try
        {
            await _table.CreateIfNotExistsAsync(ct).ConfigureAwait(false);
            TableReady();
        }
        catch (RequestFailedException ex) when (ex.Status is 401 or 403 && !ct.IsCancellationRequested)
        {
            // The identity may be allowed to use a table it may not create. Only a query tells whether it is there.
            if (!await TableAnswersAsync(ct).ConfigureAwait(false))
            {
                LogEnsureFailure(ex);
                return;
            }

            TableReady();
            if (_createRefusalLogged) return;
            _createRefusalLogged = true;
            _logger.LogWarning(ex, "Event table create was refused; the existing table is used");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogEnsureFailure(ex);
        }
    }

    private void TableReady()
    {
        _tableReady = true;
        bool recovered;
        lock (_ensureFailures) recovered = _ensureFailures.Succeeded();
        if (recovered) _logger.LogInformation("Event table ensure recovered");
    }

    private async Task<bool> TableAnswersAsync(CancellationToken ct)
    {
        try
        {
            // No row has an empty partition key.
            await foreach (var _ in _table.QueryAsync<TableEntity>("PartitionKey eq ''", 1, cancellationToken: ct)
                .ConfigureAwait(false))
                break;
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private void LogEnsureFailure(Exception ex)
    {
        int count;
        lock (_ensureFailures)
            if (!_ensureFailures.Failed(Clock, out count)) return;

        if (count == 0)
            _logger.LogWarning(ex, "Event table ensure failed; it is retried at the next call");
        else
            _logger.LogWarning(ex,
                "Event table ensure still failing: {Count} failed attempt(s) since the last line", count);
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        await EnsureTableAsync(ct).ConfigureAwait(false);

        // Only this bus's own token ends the loop. A cancellation from anywhere else is an HTTP timeout, in the SDK
        // or in a handler, and is a failure like any other.
        using var timer = new PeriodicTimer(_pollInterval);
        while (await SafeWaitAsync(timer, ct).ConfigureAwait(false))
        {
            try
            {
                await EnsureTableAsync(ct).ConfigureAwait(false);

                foreach (var topic in _topics.Values)
                {
                    topic.Cursor ??= NewRowKey(DateTimeOffset.UtcNow);
                    try
                    {
                        await DrainTopicAsync(topic, ct).ConfigureAwait(false);
                        if (topic.Failures.Succeeded())
                            _logger.LogInformation("Cluster event poll recovered for topic {Topic}", topic.Name);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        if (ex is RequestFailedException { Status: 404 }) _tableReady = false;
                        LogPollFailure(topic, ex);
                    }
                }

                if (Interlocked.Increment(ref _pollCount) % 20 == 0)
                    await PruneAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Cluster event poll failed");
            }
        }
    }

    private void LogPollFailure(Topic topic, Exception ex)
    {
        if (!topic.Failures.Failed(Clock, out var count)) return;

        if (count == 0)
            _logger.LogError(ex, "Cluster event poll failed for topic {Topic}", topic.Name);
        else
            _logger.LogError(ex,
                "Cluster event poll still failing for topic {Topic}: {Count} failed poll(s) since the last line",
                topic.Name, count);
    }

    private async Task DrainTopicAsync(Topic topic, CancellationToken ct)
    {
        var cursor = topic.Cursor!;
        var max = cursor;
        var nowBound = ClusterEventCursor.TimeBound(DateTimeOffset.UtcNow);
        var futureRows = 0;
        var filter = $"PartitionKey eq '{Escape(topic.Name)}' and RowKey gt '{cursor}'";

        await foreach (var e in _table.QueryAsync<TableEntity>(filter, cancellationToken: ct).ConfigureAwait(false))
        {
            // A row dated in the future does NOT advance the cursor.
            //
            // Every row key comes from the PUBLISHER's clock, so a node running fast used to push every
            // consumer's cursor into the future — and every event published by a correctly-clocked node for
            // the next Δ of real time then sorted below that cursor and was delivered to nobody, silently.
            // Delivering it and holding the cursor back is the only combination that loses nothing: see
            // ClusterEventCursor.
            var isFuture = ClusterEventCursor.IsAfter(e.RowKey, nowBound);
            var alreadyDelivered = !topic.Dedupe.ShouldDeliver(e.RowKey);

            if (isFuture)
            {
                futureRows++;
                if (!alreadyDelivered) topic.Dedupe.RecordDelivered(e.RowKey);
            }
            else
            {
                if (string.CompareOrdinal(e.RowKey, max) > 0) max = e.RowKey;
                // The cursor is about to move past it, so it can never be re-read.
                topic.Dedupe.Forget(e.RowKey);
            }

            // Re-read on a later poll because the cursor was held back — not a second event.
            if (alreadyDelivered) continue;

            if (Decode(e.TryGetValue("Payload", out var value) ? value as string : null) is not { } payload)
            {
                // Skipped, and the cursor moves past it: failing here would fail every later poll. Its id only is
                // logged, never what it holds.
                _logger.LogWarning("Cluster event {RowId} on topic {Topic} cannot be decoded and is skipped", e.RowKey, topic.Name);
                continue;
            }

            foreach (var sub in topic.Handlers.Keys)
            {
                try { await sub.Handler(payload, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Cluster event handler failed for topic {Topic}", topic.Name);
                }
            }
        }

        if (futureRows > 0)
            _logger.LogWarning(
                "Topic {Topic}: {Count} cluster event(s) are dated in the future, so a publishing node's "
                + "clock is ahead of this one. They were delivered and the cursor was held at real time; "
                + "check time sync, because skew is what makes invalidation events go missing.",
                topic.Name, futureRows);

        topic.Cursor = max;
    }

    private async Task PruneAsync(CancellationToken ct)
    {
        var cutoff = NewRowKey(DateTimeOffset.UtcNow - Retention);
        foreach (var topic in _topics.Values)
        {
            var filter = $"PartitionKey eq '{Escape(topic.Name)}' and RowKey lt '{cutoff}'";
            try
            {
                await foreach (var e in _table.QueryAsync<TableEntity>(filter, cancellationToken: ct).ConfigureAwait(false))
                {
                    try { await _table.DeleteEntityAsync(e.PartitionKey, e.RowKey, ETag.All, ct).ConfigureAwait(false); }
                    catch (RequestFailedException) { /* already gone */ }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Cluster event prune failed for topic {Topic}", topic.Name);
            }
        }
    }

    // Null for a payload that is missing, not a string, or not base64.
    private static byte[]? Decode(string? payload)
    {
        if (payload is null) return null;
        try { return Convert.FromBase64String(payload); }
        catch (FormatException) { return null; }
    }

    // RowKey sorts ascending by time so "gt cursor" yields only newer events; the guid suffix
    // breaks ties when two nodes publish in the same tick.
    private static string NewRowKey(DateTimeOffset t) => $"{t.UtcTicks:D19}-{Guid.NewGuid():N}";

    private static string Escape(string s) => s.Replace("'", "''");

    private static async Task<bool> SafeWaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _cts.Dispose();
        }
    }

    private sealed class Topic(string name)
    {
        public string Name => name;
        public string? Cursor;

        /// <summary>
        /// Future-dated rows already delivered. Empty unless a publisher's clock runs ahead — see
        /// <see cref="ClusterEventCursor"/> for why a future row is delivered but must not move the cursor.
        /// </summary>
        public ClusterEventDeduper Dedupe { get; } = new();
        public ClusterPollFailures Failures { get; } = new();
        public ConcurrentDictionary<Subscription, byte> Handlers { get; } = new();
    }

    private sealed class Subscription(Topic topic, Func<ReadOnlyMemory<byte>, CancellationToken, Task> handler) : IDisposable
    {
        public Func<ReadOnlyMemory<byte>, CancellationToken, Task> Handler => handler;
        public void Dispose() => topic.Handlers.TryRemove(this, out _);
    }
}

internal sealed class ClusterEventEntity : ITableEntity
{
    public string PartitionKey { get; set; } = default!;
    public string RowKey { get; set; } = default!;
    public string Payload { get; set; } = default!;
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }
}
