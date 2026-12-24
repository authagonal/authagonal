using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Azure;
using Azure.Data.Tables;

namespace Authagonal.AzureProvider.Stores;

/// <summary>
/// <see cref="IOrganizationEventStore"/> over one Azure Table, <c>OrganizationEvents</c>, created on the
/// first call of any member and never at registration.
/// </summary>
/// <remarks>
/// <para>
/// <b>Layout.</b> Three kinds of partition share the table, every PartitionKey through
/// <see cref="EnvPartitioner.PK"/>:
/// </para>
/// <list type="bullet">
/// <item><c>pending</c>: one row per pending entry, RowKey the encoded entry id.</item>
/// <item><c>ver|{org}</c>: one counter row per subject, <c>org</c> for the organisation and
/// <c>m|{user}</c> for a membership, incremented by an ETag-checked replace retried on 412.</item>
/// <item><c>log</c>: the committed log. The <c>seq</c> row holds the store-wide commit sequence;
/// <c>i|{id}</c> marks an event id as committed; <c>o|{org}|{inverted sequence}</c> holds the event for
/// newest-first listing by organisation; <c>u|{sequence}</c> holds it again while it is undelivered; and
/// <c>d|{occurred ticks}|{sequence}</c> indexes a delivered event for the purge.</item>
/// </list>
/// <para>
/// <b>Commit.</b> The sequence row, the id row and both event rows are written in one entity-group
/// transaction, the sequence row replaced on the ETag it was read with. The id check and the sequence
/// therefore commit together or not at all: a duplicate id fails the batch on 409 and leaves the log
/// unchanged, a lost race on the sequence row fails it on 412 and is retried, and commit order is
/// sequence order, so no reader ever sees a sequence before a smaller one that is still to appear.
/// The <c>log</c> partition is a single hot partition by design; organisation events are rare beside
/// the throughput one partition sustains.
/// </para>
/// <para>
/// <b>Backup.</b> The table is in <c>BackupDefaults.Tables</c> and is read by a <c>Timestamp</c> scan, which
/// sees only rows that exist. This store deletes rows (a resolved pending entry, the undelivered row of a
/// delivered event, everything a purge removes), so every delete records its key through the
/// <see cref="IChangeWriter"/> BEFORE the row is removed, as every other table store does (F24e). Without
/// that an incremental restore replays the full backup's copy of a deleted row: an undelivered row for an
/// event that was delivered, which the dispatcher would deliver a second time.
/// </para>
/// <para>
/// Organisation, user and event ids go into keys base64url-encoded, so no id can carry a character
/// Table Storage forbids in a key, or the <c>|</c> the key prefixes are delimited by.
/// </para>
/// </remarks>
public sealed class TableOrganizationEventStore(
    TableClient table, EnvPartitioner partitioner, IChangeWriter? changeWriter = null) : IOrganizationEventStore
{
    /// <summary>
    /// The logical table name the change-log files this table's deletes under: what <c>BackupDefaults.Tables</c>
    /// and the backup's tombstone file call it, and what the table is named unless a host prefixes it.
    /// </summary>
    private const string LogicalTable = "OrganizationEvents";

    /// <summary>Attempts at one compare-and-set before giving up.</summary>
    private const int MaxAttempts = 100;

    private const int BaseBackoffMs = 2;
    private const int MaxBackoffMs = 50;

    /// <summary>
    /// Characters of JSON per string property. A property holds at most 64 KiB, 32K UTF-16 characters;
    /// the JSON is ASCII (System.Text.Json escapes everything else by default), so a split never cuts a
    /// surrogate pair.
    /// </summary>
    private const int ChunkChars = 30_000;

    private const string PendingPartition = "pending";
    private const string VersionPartitionPrefix = "ver|";
    private const string LogPartition = "log";
    private const string SequenceRowKey = "seq";
    private const string OrganizationSubjectRowKey = "org";

    private const string ValueProperty = "Value";
    private const string SequenceProperty = "Sequence";
    private const string RecordedTicksProperty = "RecordedTicks";
    private const string DataProperty = "Data";
    private const string DataPartsProperty = "DataParts";
    private const string OrganizationIdProperty = "OrganizationId";
    private const string EventIdProperty = "EventId";
    private const string DeliveredAtProperty = "DeliveredAt";
    private const string NonceProperty = "Nonce";

    private readonly SemaphoreSlim _ensureGate = new(1, 1);
    private volatile bool _ensured;

    private string LogPk => partitioner.PK(LogPartition);

    /// <inheritdoc />
    public async Task RecordPendingAsync(PendingOrganizationEvent entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var entity = new TableEntity(partitioner.PK(PendingPartition), Encode(entry.Id))
        {
            [RecordedTicksProperty] = Ticks(entry.RecordedAt),
        };
        WriteData(entity, JsonSerializer.Serialize(entry, OrganizationEventJsonContext.Default.PendingOrganizationEvent));
        await table.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PendingOrganizationEvent>> ListPendingAsync(
        DateTimeOffset recordedBefore, int limit, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct).ConfigureAwait(false);
        if (limit <= 0) return [];

        // Fixed-width digit strings compare as the ticks they encode.
        var pk = partitioner.PK(PendingPartition);
        var before = Ticks(recordedBefore);
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {pk} and RecordedTicks lt {before}");

        var entries = new List<PendingOrganizationEvent>();
        await foreach (var entity in table.QueryAsync<TableEntity>(filter, cancellationToken: ct).ConfigureAwait(false))
        {
            var entry = JsonSerializer.Deserialize(ReadData(entity), OrganizationEventJsonContext.Default.PendingOrganizationEvent);
            if (entry is not null) entries.Add(entry);
        }

        return entries
            .OrderBy(e => e.RecordedAt)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .Take(limit)
            .ToList();
    }

    /// <inheritdoc />
    public async Task RemovePendingAsync(string entryId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entryId);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var pk = partitioner.PK(PendingPartition);
        var rk = Encode(entryId);

        // Tombstone-first (F24e), and only for a row that is there: a row that never existed gets neither
        // a tombstone nor a delete. The decision is made from a read before the tombstone, not from the
        // delete's own 404, or a row that does exist would be removed before its removal was recorded.
        if (changeWriter is not null)
        {
            if (await GetOrNullAsync(pk, rk, ct).ConfigureAwait(false) is null) return;
            await changeWriter.WriteAsync(LogicalTable, pk, rk, ct).ConfigureAwait(false);
        }

        await DeleteIfExistsAsync(pk, rk, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<long> GetVersionAsync(string organizationId, string? userId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organizationId);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var counter = await GetOrNullAsync(
            partitioner.PK(VersionPartitionPrefix + Encode(organizationId)),
            userId is null ? OrganizationSubjectRowKey : "m|" + Encode(userId),
            ct).ConfigureAwait(false);
        return counter?.GetInt64(ValueProperty) ?? 0;
    }

    /// <inheritdoc />
    public async Task<long> IncrementVersionAsync(
        string organizationId, string? userId, int count = 1, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organizationId);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var pk = partitioner.PK(VersionPartitionPrefix + Encode(organizationId));
        var rk = userId is null ? OrganizationSubjectRowKey : "m|" + Encode(userId);

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (attempt > 0) await BackoffAsync(attempt, ct).ConfigureAwait(false);

            TableEntity? existing;
            try
            {
                existing = await GetOrNullAsync(pk, rk, ct).ConfigureAwait(false);
            }
            catch (RequestFailedException ex) when (IsTransient(ex.Status))
            {
                continue;
            }

            if (existing is null)
            {
                try
                {
                    await table.AddEntityAsync(new TableEntity(pk, rk) { [ValueProperty] = (long)count }, ct)
                        .ConfigureAwait(false);
                    return count;
                }
                catch (RequestFailedException ex) when (ex.Status == 409 || IsTransient(ex.Status))
                {
                    // 409: another writer created the counter first; read it and add to it.
                    continue;
                }
            }

            var next = (existing.GetInt64(ValueProperty) ?? 0) + count;
            existing[ValueProperty] = next;
            try
            {
                await table.UpdateEntityAsync(existing, existing.ETag, TableUpdateMode.Replace, ct).ConfigureAwait(false);
                return next;
            }
            catch (RequestFailedException ex) when (ex.Status is 412 or 404 || IsTransient(ex.Status))
            {
                // 412: another writer incremented first, so the value computed here is stale.
                continue;
            }
        }

        throw new InvalidOperationException(
            $"Could not increment the event version of organisation '{organizationId}' after {MaxAttempts} attempts.");
    }

    /// <inheritdoc />
    public async Task<bool> CommitAsync(OrganizationEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var pk = LogPk;
        var idKey = IdRowKey(evt.Id);
        var json = JsonSerializer.Serialize(evt, OrganizationEventJsonContext.Default.OrganizationEvent);

        // Stamped on the id row, so a batch applied but answered with an error is known as this call's own.
        var nonce = Guid.NewGuid().ToString("N");

        // The smallest sequence worth offering. A restore can put the sequence row behind the event rows.
        var floor = 1L;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (attempt > 0) await BackoffAsync(attempt, ct).ConfigureAwait(false);

            TableEntity? counter;
            try
            {
                counter = await GetOrNullAsync(pk, SequenceRowKey, ct).ConfigureAwait(false);
            }
            catch (RequestFailedException ex) when (IsTransient(ex.Status))
            {
                continue;
            }

            var sequence = Math.Max((counter?.GetInt64(ValueProperty) ?? 0) + 1, floor);
            var actions = new List<TableTransactionAction>(4);
            if (counter is null)
            {
                actions.Add(new TableTransactionAction(TableTransactionActionType.Add,
                    new TableEntity(pk, SequenceRowKey) { [ValueProperty] = sequence }));
            }
            else
            {
                counter[ValueProperty] = sequence;
                actions.Add(new TableTransactionAction(TableTransactionActionType.UpdateReplace, counter, counter.ETag));
            }

            actions.Add(new TableTransactionAction(TableTransactionActionType.Add,
                new TableEntity(pk, idKey) { [SequenceProperty] = sequence, [NonceProperty] = nonce }));

            var byOrganization = new TableEntity(pk, OrganizationRowKey(evt.OrganizationId, sequence))
            {
                [SequenceProperty] = sequence,
            };
            WriteData(byOrganization, json);
            actions.Add(new TableTransactionAction(TableTransactionActionType.Add, byOrganization));

            var undelivered = new TableEntity(pk, UndeliveredRowKey(sequence)) { [SequenceProperty] = sequence };
            WriteData(undelivered, json);
            actions.Add(new TableTransactionAction(TableTransactionActionType.Add, undelivered));

            try
            {
                await table.SubmitTransactionAsync(actions, ct).ConfigureAwait(false);
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                // The id row exists (the event is already committed), another writer created the sequence row
                // first, or an event row already holds this sequence. The batch wrote nothing in each case.
                try
                {
                    if (await GetOrNullAsync(pk, idKey, ct).ConfigureAwait(false) is { } committed)
                        return committed.GetString(NonceProperty) == nonce;
                    floor = await NextFreeSequenceAsync(evt.OrganizationId, sequence, ct).ConfigureAwait(false);
                }
                catch (RequestFailedException inner) when (IsTransient(inner.Status))
                {
                    // Retried below.
                }
            }
            catch (RequestFailedException ex) when (ex.Status == 412 || IsTransient(ex.Status))
            {
                // 412: another commit took the sequence value first. Nothing was written; take the next.
            }
        }

        throw new InvalidOperationException(
            $"Could not commit organisation event '{evt.Id}' after {MaxAttempts} attempts.");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CommittedOrganizationEvent>> ListUndeliveredAsync(int limit, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct).ConfigureAwait(false);
        if (limit <= 0) return [];

        var pk = LogPk;
        var filter = TableClient.CreateQueryFilter(
            $"PartitionKey eq {pk} and RowKey ge {UndeliveredPrefix} and RowKey lt {UndeliveredEnd}");

        var result = new List<CommittedOrganizationEvent>();
        await foreach (var entity in table.QueryAsync<TableEntity>(
                           filter, maxPerPage: Math.Min(limit, 1000), cancellationToken: ct).ConfigureAwait(false))
        {
            var evt = DeserializeEvent(entity);
            result.Add(new CommittedOrganizationEvent(entity.GetInt64(SequenceProperty) ?? 0, evt));
            if (result.Count >= limit) break;
        }

        return result;
    }

    /// <inheritdoc />
    public async Task MarkDeliveredAsync(
        CommittedOrganizationEvent committed, DateTimeOffset deliveredAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(committed);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var pk = LogPk;
        var evt = committed.Event;

        // Tombstone-first (F24e): the undelivered row is deleted by the transaction below, so its key is
        // recorded before it. Recorded once, outside the retries; marking an event already delivered
        // re-stamps the same key, and a sequence is never reused, so nothing later recreates the row.
        if (changeWriter is not null)
            await changeWriter.WriteAsync(LogicalTable, pk, UndeliveredRowKey(committed.Sequence), ct).ConfigureAwait(false);

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (attempt > 0) await BackoffAsync(attempt, ct).ConfigureAwait(false);

            var delivered = new TableEntity(pk, DeliveredRowKey(evt.OccurredAt, committed.Sequence))
            {
                [SequenceProperty] = committed.Sequence,
                [OrganizationIdProperty] = evt.OrganizationId,
                [EventIdProperty] = evt.Id,
                [DeliveredAtProperty] = deliveredAt,
            };
            TableTransactionAction[] actions =
            [
                new(TableTransactionActionType.Delete, new TableEntity(pk, UndeliveredRowKey(committed.Sequence)), ETag.All),
                new(TableTransactionActionType.UpsertReplace, delivered),
            ];

            try
            {
                await table.SubmitTransactionAsync(actions, ct).ConfigureAwait(false);
                return;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // No undelivered row: already delivered, or delivered and since purged.
                return;
            }
            catch (RequestFailedException ex) when (IsTransient(ex.Status))
            {
                // Retried.
            }
        }

        throw new InvalidOperationException(
            $"Could not mark organisation event '{evt.Id}' delivered after {MaxAttempts} attempts.");
    }

    /// <inheritdoc />
    public async Task<OrganizationEventPage> ListByOrganizationAsync(
        string organizationId, string? cursor, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organizationId);
        var below = OrganizationEventPage.DecodeCursor(cursor);
        limit = KeysetCursor.ClampLimit(limit);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var pk = LogPk;
        var org = Encode(organizationId);
        var prefix = "o|" + org + "|";
        var end = "o|" + org + "}";
        var filter = below is { } sequence
            // Inverted sequences: a sequence below the cursor's has a larger RowKey.
            ? TableClient.CreateQueryFilter(
                $"PartitionKey eq {pk} and RowKey gt {OrganizationRowKey(organizationId, sequence)} and RowKey lt {end}")
            : TableClient.CreateQueryFilter($"PartitionKey eq {pk} and RowKey ge {prefix} and RowKey lt {end}");

        var rows = new List<(long Sequence, OrganizationEvent Event)>();
        await foreach (var entity in table.QueryAsync<TableEntity>(
                           filter, maxPerPage: limit + 1, cancellationToken: ct).ConfigureAwait(false))
        {
            rows.Add((entity.GetInt64(SequenceProperty) ?? 0, DeserializeEvent(entity)));
            if (rows.Count > limit) break;
        }

        var more = rows.Count > limit;
        if (more) rows.RemoveAt(rows.Count - 1);
        var next = more ? OrganizationEventPage.EncodeCursor(rows[^1].Sequence) : null;
        return new OrganizationEventPage(rows.Select(r => r.Event).ToList(), next);
    }

    /// <inheritdoc />
    public async Task<int> PurgeDeliveredAsync(DateTimeOffset occurredBefore, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var pk = LogPk;
        // "d|{ticks}|..." sorts below "d|{before}" exactly when ticks < before: the digits are fixed-width.
        var upper = DeliveredPrefix + Ticks(occurredBefore);
        var filter = TableClient.CreateQueryFilter(
            $"PartitionKey eq {pk} and RowKey ge {DeliveredPrefix} and RowKey lt {upper}");

        var doomed = new List<TableEntity>();
        await foreach (var entity in table.QueryAsync<TableEntity>(filter, cancellationToken: ct).ConfigureAwait(false))
            doomed.Add(entity);

        // Tombstone-first (F24e): every key the purge is about to delete is recorded before any is
        // deleted. A purge cut short leaves rows that are tombstoned AND still live, which the next purge
        // finds again through the index row and deletes; it never loses a delete.
        if (changeWriter is not null && doomed.Count > 0)
        {
            var keys = new List<(string PartitionKey, string RowKey)>(doomed.Count * 3);
            foreach (var index in doomed)
            {
                keys.Add((pk, OrganizationRowKey(index.GetString(OrganizationIdProperty) ?? string.Empty,
                    index.GetInt64(SequenceProperty) ?? 0)));
                keys.Add((pk, IdRowKey(index.GetString(EventIdProperty) ?? string.Empty)));
                keys.Add((pk, index.RowKey));
            }
            await changeWriter.WriteBatchAsync(LogicalTable, keys, ct).ConfigureAwait(false);
        }

        var purged = 0;
        foreach (var index in doomed)
        {
            var sequence = index.GetInt64(SequenceProperty) ?? 0;
            var organizationId = index.GetString(OrganizationIdProperty) ?? string.Empty;
            var eventId = index.GetString(EventIdProperty) ?? string.Empty;

            // The index row goes last, so a purge cut short leaves it to find the rest next time.
            await DeleteIfExistsAsync(pk, OrganizationRowKey(organizationId, sequence), ct).ConfigureAwait(false);
            await DeleteIfExistsAsync(pk, IdRowKey(eventId), ct).ConfigureAwait(false);
            if (await DeleteIfExistsAsync(pk, index.RowKey, ct).ConfigureAwait(false))
                purged++;
        }

        return purged;
    }

    // ── table ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates the table once per store instance, on the first call of any member. Never from the
    /// constructor: a host that registers the provider but never turns events on gets no table.
    /// </summary>
    private async Task EnsureTableAsync(CancellationToken ct)
    {
        if (_ensured) return;
        await _ensureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ensured) return;
            await table.CreateIfNotExistsAsync(ct).ConfigureAwait(false);
            _ensured = true;
        }
        finally
        {
            _ensureGate.Release();
        }
    }

    private async Task<TableEntity?> GetOrNullAsync(string pk, string rk, CancellationToken ct)
    {
        try
        {
            var response = await table.GetEntityAsync<TableEntity>(pk, rk, cancellationToken: ct).ConfigureAwait(false);
            return response.Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <summary>Deletes a row if present. True when this call deleted it.</summary>
    private async Task<bool> DeleteIfExistsAsync(string pk, string rk, CancellationToken ct)
    {
        try
        {
            var response = await table.DeleteEntityAsync(pk, rk, ETag.All, ct).ConfigureAwait(false);
            return response.Status != 404;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    /// <summary>
    /// The sequence to offer after <paramref name="taken"/> was refused: past every undelivered row from it
    /// up, and past the organisation's newest event, so a whole run of occupied sequences is skipped at once.
    /// </summary>
    private async Task<long> NextFreeSequenceAsync(string organizationId, long taken, CancellationToken ct)
    {
        var pk = LogPk;
        var highest = taken;

        var from = UndeliveredRowKey(taken);
        var undelivered = TableClient.CreateQueryFilter(
            $"PartitionKey eq {pk} and RowKey ge {from} and RowKey lt {UndeliveredEnd}");
        await foreach (var entity in table.QueryAsync<TableEntity>(
                           undelivered, select: [SequenceProperty], cancellationToken: ct).ConfigureAwait(false))
            highest = Math.Max(highest, entity.GetInt64(SequenceProperty) ?? 0);

        // Inverted sequences: the first row under the organisation's prefix is its newest.
        var org = Encode(organizationId);
        var prefix = "o|" + org + "|";
        var end = "o|" + org + "}";
        var newest = TableClient.CreateQueryFilter($"PartitionKey eq {pk} and RowKey ge {prefix} and RowKey lt {end}");
        await foreach (var entity in table.QueryAsync<TableEntity>(
                           newest, maxPerPage: 1, select: [SequenceProperty], cancellationToken: ct).ConfigureAwait(false))
        {
            highest = Math.Max(highest, entity.GetInt64(SequenceProperty) ?? 0);
            break;
        }

        return highest + 1;
    }

    // ── keys ────────────────────────────────────────────────────────────────────

    private const string UndeliveredPrefix = "u|";
    private const string UndeliveredEnd = "u}";
    private const string DeliveredPrefix = "d|";

    private static string IdRowKey(string eventId) => "i|" + Encode(eventId);

    private static string OrganizationRowKey(string organizationId, long sequence) =>
        "o|" + Encode(organizationId) + "|" + Digits(long.MaxValue - sequence);

    private static string UndeliveredRowKey(long sequence) => UndeliveredPrefix + Digits(sequence);

    private static string DeliveredRowKey(DateTimeOffset occurredAt, long sequence) =>
        DeliveredPrefix + Ticks(occurredAt) + "|" + Digits(sequence);

    private static string Encode(string value) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(value));

    private static string Digits(long value) => value.ToString("D19", CultureInfo.InvariantCulture);

    private static string Ticks(DateTimeOffset value) => Digits(value.UtcTicks);

    // ── payload ─────────────────────────────────────────────────────────────────

    private static void WriteData(TableEntity entity, string json)
    {
        var parts = Math.Max(1, (json.Length + ChunkChars - 1) / ChunkChars);
        for (var i = 0; i < parts; i++)
        {
            var start = i * ChunkChars;
            entity[i == 0 ? DataProperty : DataProperty + i.ToString(CultureInfo.InvariantCulture)] =
                json.Substring(start, Math.Min(ChunkChars, json.Length - start));
        }
        entity[DataPartsProperty] = parts;
    }

    private static string ReadData(TableEntity entity)
    {
        var parts = entity.GetInt32(DataPartsProperty) ?? 1;
        if (parts <= 1) return entity.GetString(DataProperty) ?? string.Empty;

        var builder = new StringBuilder();
        for (var i = 0; i < parts; i++)
            builder.Append(entity.GetString(i == 0 ? DataProperty : DataProperty + i.ToString(CultureInfo.InvariantCulture)));
        return builder.ToString();
    }

    private static OrganizationEvent DeserializeEvent(TableEntity entity) =>
        JsonSerializer.Deserialize(ReadData(entity), OrganizationEventJsonContext.Default.OrganizationEvent)
        ?? throw new InvalidOperationException($"Organisation event row '{entity.RowKey}' holds no event.");

    // ── retry ───────────────────────────────────────────────────────────────────

    private static bool IsTransient(int status) => status is 408 or 429 or 500 or 502 or 503 or 504;

    private static Task BackoffAsync(int attempt, CancellationToken ct)
    {
        var ceiling = Math.Min(BaseBackoffMs << Math.Min(attempt, 5), MaxBackoffMs);
        return Task.Delay(Random.Shared.Next(1, ceiling + 1), ct);
    }
}
