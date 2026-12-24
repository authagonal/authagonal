using System.Globalization;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.AwsProvider.Stores;

/// <summary>
/// <see cref="IOrganizationEventStore"/> over one DynamoDB table, <c>OrganizationEvents</c>, created on
/// the first call of any member and never at registration.
/// </summary>
/// <remarks>
/// <para>
/// <b>Layout</b> (every pk through <see cref="EnvPartitioner.PK"/>):
/// </para>
/// <list type="bullet">
/// <item><c>pending</c> / entry id: a pending entry.</item>
/// <item><c>ver|{org}</c> / <c>org</c> or <c>m|{user}</c>: a subject's version, raised by
/// <c>UpdateItem ADD</c> with <c>ReturnValues=UPDATED_NEW</c>.</item>
/// <item><c>log</c> / <c>seq</c>: the store-wide commit sequence, raised the same way.</item>
/// <item><c>id|{event id}</c> / <c>id</c>: marks an event id committed.</item>
/// <item><c>org|{org}</c> / sequence: the event, for newest-first listing by organisation.</item>
/// <item><c>undelivered</c> / sequence: the event again while it is undelivered.</item>
/// <item><c>delivered</c> / <c>{occurred ticks}|{sequence}</c>: a delivered event, for the purge.</item>
/// </list>
/// <para>
/// Sequences and ticks are 19-digit strings, so sort-key order is numeric order. <b>Commit</b> takes the
/// next sequence value with <c>ADD</c>, then writes the id row (on <c>attribute_not_exists</c>) and both
/// event rows in one <c>TransactWriteItems</c>: a duplicate id cancels the transaction and leaves only a
/// gap in the sequence, which the contract allows. Every read that the dispatcher relies on is strongly
/// consistent, so an event marked delivered is gone from the next undelivered listing.
/// </para>
/// </remarks>
public sealed class DynamoOrganizationEventStore(DynamoTable table, EnvPartitioner partitioner) : IOrganizationEventStore
{
    private const int MaxAttempts = 50;

    private const string PendingPk = "pending";
    private const string VersionPkPrefix = "ver|";
    private const string LogPk = "log";
    private const string SequenceSk = "seq";
    private const string IdPkPrefix = "id|";
    private const string IdSk = "id";
    private const string OrganizationPkPrefix = "org|";
    private const string UndeliveredPk = "undelivered";
    private const string DeliveredPk = "delivered";
    private const string OrganizationSubjectSk = "org";

    private const string CounterAttribute = "v";
    private const string BodyAttribute = "body";
    private const string RecordedTicksAttribute = "recordedTicks";
    private const string SequenceAttribute = "seq";
    private const string OrganizationIdAttribute = "org";
    private const string EventIdAttribute = "eid";
    private const string DeliveredAtAttribute = "deliveredAt";

    private const string ConditionalCheckFailed = "ConditionalCheckFailed";

    private readonly SemaphoreSlim _ensureGate = new(1, 1);
    private volatile bool _ensured;

    /// <inheritdoc />
    public async Task RecordPendingAsync(PendingOrganizationEvent entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var item = Dyn.Item(partitioner.PK(PendingPk), entry.Id);
        item.PutS(RecordedTicksAttribute, Ticks(entry.RecordedAt));
        item.PutS(BodyAttribute, JsonSerializer.Serialize(entry, OrganizationEventJsonContext.Default.PendingOrganizationEvent));
        await table.PutAsync(item, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PendingOrganizationEvent>> ListPendingAsync(
        DateTimeOffset recordedBefore, int limit, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct).ConfigureAwait(false);
        if (limit <= 0) return [];

        var entries = new List<PendingOrganizationEvent>();
        await foreach (var item in table.QueryAsync(
                           partitioner.PK(PendingPk),
                           filterExpression: $"{RecordedTicksAttribute} < :before",
                           values: new Dictionary<string, AttributeValue> { [":before"] = new() { S = Ticks(recordedBefore) } },
                           consistentRead: true,
                           ct: ct).ConfigureAwait(false))
        {
            var entry = JsonSerializer.Deserialize(item.GetStr(BodyAttribute), OrganizationEventJsonContext.Default.PendingOrganizationEvent);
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
        await table.DeleteAsync(partitioner.PK(PendingPk), entryId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<long> GetVersionAsync(string organizationId, string? userId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organizationId);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var item = await table.GetAsync(
            partitioner.PK(VersionPkPrefix + organizationId),
            userId is null ? OrganizationSubjectSk : "m|" + userId,
            ct).ConfigureAwait(false);
        return item is null ? 0 : item.GetN(CounterAttribute);
    }

    /// <inheritdoc />
    public async Task<long> IncrementVersionAsync(
        string organizationId, string? userId, int count = 1, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organizationId);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        return await AddAsync(
            partitioner.PK(VersionPkPrefix + organizationId),
            userId is null ? OrganizationSubjectSk : "m|" + userId,
            count, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> CommitAsync(OrganizationEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var idPk = partitioner.PK(IdPkPrefix + evt.Id);
        // Not the guarantee (the transaction's condition is); it saves a sequence value on a redelivery.
        if (await table.GetAsync(idPk, IdSk, ct).ConfigureAwait(false) is not null)
            return false;

        var sequence = await AddAsync(partitioner.PK(LogPk), SequenceSk, 1, ct).ConfigureAwait(false);
        var sk = Digits(sequence);
        var json = JsonSerializer.Serialize(evt, OrganizationEventJsonContext.Default.OrganizationEvent);

        var idItem = Dyn.Item(idPk, IdSk);
        idItem.PutN(SequenceAttribute, sequence);

        var byOrganization = Dyn.Item(partitioner.PK(OrganizationPkPrefix + evt.OrganizationId), sk);
        byOrganization.PutN(SequenceAttribute, sequence);
        byOrganization.PutS(BodyAttribute, json);

        var undelivered = Dyn.Item(partitioner.PK(UndeliveredPk), sk);
        undelivered.PutN(SequenceAttribute, sequence);
        undelivered.PutS(BodyAttribute, json);

        var request = new TransactWriteItemsRequest
        {
            TransactItems =
            [
                new TransactWriteItem
                {
                    Put = new Put
                    {
                        TableName = table.Name,
                        Item = idItem,
                        ConditionExpression = "attribute_not_exists(pk)",
                    },
                },
                new TransactWriteItem { Put = new Put { TableName = table.Name, Item = byOrganization } },
                new TransactWriteItem { Put = new Put { TableName = table.Name, Item = undelivered } },
            ],
        };

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await table.Client.TransactWriteItemsAsync(request, ct).ConfigureAwait(false);
                return true;
            }
            catch (TransactionCanceledException ex) when (IsConditionFailure(ex, 0))
            {
                // Another commit of this id won; the sequence value taken above is left as a gap.
                return false;
            }
            catch (TransactionCanceledException) when (attempt < MaxAttempts)
            {
                // TransactionConflict or throttling on one of the items: the same sequence value is still
                // this call's alone, so retry the same transaction.
                await BackoffAsync(attempt, ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CommittedOrganizationEvent>> ListUndeliveredAsync(int limit, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct).ConfigureAwait(false);
        if (limit <= 0) return [];

        var result = new List<CommittedOrganizationEvent>();
        await foreach (var item in QueryOrderedAsync(partitioner.PK(UndeliveredPk), null, forward: true, limit, ct)
                           .ConfigureAwait(false))
        {
            result.Add(new CommittedOrganizationEvent(item.GetN(SequenceAttribute), DeserializeEvent(item)));
        }
        return result;
    }

    /// <inheritdoc />
    public async Task MarkDeliveredAsync(
        CommittedOrganizationEvent committed, DateTimeOffset deliveredAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(committed);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var evt = committed.Event;
        var delivered = Dyn.Item(partitioner.PK(DeliveredPk), DeliveredSk(evt.OccurredAt, committed.Sequence));
        delivered.PutN(SequenceAttribute, committed.Sequence);
        delivered.PutS(OrganizationIdAttribute, evt.OrganizationId);
        delivered.PutS(EventIdAttribute, evt.Id);
        delivered.PutDate(DeliveredAtAttribute, deliveredAt);

        var request = new TransactWriteItemsRequest
        {
            TransactItems =
            [
                new TransactWriteItem
                {
                    Delete = new Delete
                    {
                        TableName = table.Name,
                        Key = Dyn.Item(partitioner.PK(UndeliveredPk), Digits(committed.Sequence)),
                        ConditionExpression = "attribute_exists(pk)",
                    },
                },
                new TransactWriteItem { Put = new Put { TableName = table.Name, Item = delivered } },
            ],
        };

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await table.Client.TransactWriteItemsAsync(request, ct).ConfigureAwait(false);
                return;
            }
            catch (TransactionCanceledException ex) when (IsConditionFailure(ex, 0))
            {
                // No undelivered row: already delivered, or delivered and since purged.
                return;
            }
            catch (TransactionCanceledException) when (attempt < MaxAttempts)
            {
                await BackoffAsync(attempt, ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async Task<OrganizationEventPage> ListByOrganizationAsync(
        string organizationId, string? cursor, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organizationId);
        var below = OrganizationEventPage.DecodeCursor(cursor);
        limit = KeysetCursor.ClampLimit(limit);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var rows = new List<(long Sequence, OrganizationEvent Event)>();
        await foreach (var item in QueryOrderedAsync(
                           partitioner.PK(OrganizationPkPrefix + organizationId),
                           below is { } sequence ? Digits(sequence) : null,
                           forward: false, limit + 1, ct).ConfigureAwait(false))
        {
            rows.Add((item.GetN(SequenceAttribute), DeserializeEvent(item)));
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

        // "{ticks}|{sequence}" sorts below "{before}" exactly when ticks < before: the digits are fixed-width.
        var deliveredPk = partitioner.PK(DeliveredPk);
        var doomed = new List<Dictionary<string, AttributeValue>>();
        await foreach (var item in table.QueryAsync(
                           deliveredPk,
                           sortKeyCondition: "sk < :before",
                           values: new Dictionary<string, AttributeValue> { [":before"] = new() { S = Ticks(occurredBefore) } },
                           consistentRead: true,
                           ct: ct).ConfigureAwait(false))
        {
            doomed.Add(item);
        }

        var purged = 0;
        foreach (var index in doomed)
        {
            var sequence = index.GetN(SequenceAttribute);
            // The index row goes last, so a purge cut short leaves it to find the rest next time.
            await table.DeleteAsync(partitioner.PK(OrganizationPkPrefix + index.GetStr(OrganizationIdAttribute)),
                Digits(sequence), ct).ConfigureAwait(false);
            await table.DeleteAsync(partitioner.PK(IdPkPrefix + index.GetStr(EventIdAttribute)), IdSk, ct)
                .ConfigureAwait(false);
            if (await table.DeleteIfExistsReturningAsync(deliveredPk, index.GetStr(Dyn.Sk), ct).ConfigureAwait(false) is not null)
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
            await DynamoTableProvisioner.EnsureTableAsync(table.Client, table.Name, expiring: false, ct).ConfigureAwait(false);
            _ensured = true;
        }
        finally
        {
            _ensureGate.Release();
        }
    }

    /// <summary>Atomic server-side add; returns the counter after it.</summary>
    private async Task<long> AddAsync(string pk, string sk, int count, CancellationToken ct)
    {
        var response = await table.Client.UpdateItemAsync(new UpdateItemRequest
        {
            TableName = table.Name,
            Key = Dyn.Item(pk, sk),
            UpdateExpression = "ADD #v :n",
            ExpressionAttributeNames = new Dictionary<string, string> { ["#v"] = CounterAttribute },
            ExpressionAttributeValues = new Dictionary<string, AttributeValue>
            {
                [":n"] = new() { N = count.ToString(CultureInfo.InvariantCulture) },
            },
            ReturnValues = Amazon.DynamoDBv2.ReturnValue.UPDATED_NEW,
        }, ct).ConfigureAwait(false);

        if (response.Attributes is { } attributes
            && attributes.TryGetValue(CounterAttribute, out var value)
            && long.TryParse(value.N, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result))
            return result;

        throw new InvalidOperationException($"DynamoDB returned no counter value for {pk}/{sk}.");
    }

    /// <summary>
    /// One partition in sort-key order, strongly consistent, stopping after <paramref name="take"/> items;
    /// <paramref name="belowSk"/> keeps only sort keys strictly below it.
    /// </summary>
    private async IAsyncEnumerable<Dictionary<string, AttributeValue>> QueryOrderedAsync(
        string pk, string? belowSk, bool forward, int take,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var values = new Dictionary<string, AttributeValue> { [":pk"] = new() { S = pk } };
        if (belowSk is not null) values[":below"] = new AttributeValue { S = belowSk };

        var returned = 0;
        Dictionary<string, AttributeValue>? startKey = null;
        do
        {
            var response = await table.Client.QueryAsync(new QueryRequest
            {
                TableName = table.Name,
                KeyConditionExpression = belowSk is null ? "pk = :pk" : "pk = :pk AND sk < :below",
                ExpressionAttributeValues = values,
                ScanIndexForward = forward,
                ConsistentRead = true,
                Limit = take - returned,
                ExclusiveStartKey = startKey,
            }, ct).ConfigureAwait(false);

            foreach (var item in response.Items ?? [])
            {
                yield return item;
                if (++returned >= take) yield break;
            }

            startKey = response.LastEvaluatedKey is { Count: > 0 } ? response.LastEvaluatedKey : null;
        }
        while (startKey is not null);
    }

    private static bool IsConditionFailure(TransactionCanceledException ex, int index) =>
        ex.CancellationReasons is { } reasons
        && reasons.Count > index
        && string.Equals(reasons[index]?.Code, ConditionalCheckFailed, StringComparison.Ordinal);

    private static Task BackoffAsync(int attempt, CancellationToken ct) =>
        Task.Delay(Random.Shared.Next(1, Math.Min(2 << Math.Min(attempt, 5), 50) + 1), ct);

    private static string DeliveredSk(DateTimeOffset occurredAt, long sequence) =>
        Ticks(occurredAt) + "|" + Digits(sequence);

    private static string Digits(long value) => value.ToString("D19", CultureInfo.InvariantCulture);

    private static string Ticks(DateTimeOffset value) => Digits(value.UtcTicks);

    private static OrganizationEvent DeserializeEvent(Dictionary<string, AttributeValue> item) =>
        JsonSerializer.Deserialize(item.GetStr(BodyAttribute), OrganizationEventJsonContext.Default.OrganizationEvent)
        ?? throw new InvalidOperationException($"Organisation event row '{item.GetStr(Dyn.Sk)}' holds no event.");
}
