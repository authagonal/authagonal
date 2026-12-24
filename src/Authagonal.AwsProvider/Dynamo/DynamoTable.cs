using System.Runtime.CompilerServices;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace Authagonal.AwsProvider.Dynamo;

/// <summary>
/// Thin wrapper over a single DynamoDB table, giving the Authagonal stores the same ergonomics as
/// Azure's <c>TableClient</c>. Every item is keyed by <c>pk</c> (HASH) + <c>sk</c> (RANGE). Handles
/// the v4-SDK detail that response collections may be null, and transparently pages queries/scans.
/// </summary>
public sealed class DynamoTable(IAmazonDynamoDB db, string name)
{
    /// <summary>The underlying client, for the few callers that need bespoke conditional expressions.</summary>
    public IAmazonDynamoDB Client => db;

    public string Name => name;

    // ── reads ──

    /// <summary>Strongly-consistent point read. Returns null when the item is absent.</summary>
    public async Task<Dictionary<string, AttributeValue>?> GetAsync(string pk, string sk, CancellationToken ct = default)
    {
        var resp = await db.GetItemAsync(new GetItemRequest
        {
            TableName = name,
            Key = KeyOf(pk, sk),
            ConsistentRead = true,
        }, ct).ConfigureAwait(false);
        return resp.Item is { Count: > 0 } ? resp.Item : null;
    }

    // ── writes ──

    /// <summary>Upsert (replace).</summary>
    public Task PutAsync(Dictionary<string, AttributeValue> item, CancellationToken ct = default)
        => db.PutItemAsync(new PutItemRequest { TableName = name, Item = item }, ct);

    /// <summary>
    /// Insert only if no item with this key exists; returns false when one already does. The DynamoDB
    /// analog of Azure's <c>AddEntityAsync</c> (409), for records that must never be silently replaced.
    /// </summary>
    public async Task<bool> PutIfAbsentAsync(Dictionary<string, AttributeValue> item, CancellationToken ct = default)
    {
        try
        {
            await db.PutItemAsync(new PutItemRequest
            {
                TableName = name,
                Item = item,
                ConditionExpression = "attribute_not_exists(pk)",
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>Replaces an item with this key; returns false, writing nothing, when there is none.</summary>
    public async Task<bool> PutIfExistsAsync(Dictionary<string, AttributeValue> item, CancellationToken ct = default)
    {
        try
        {
            await db.PutItemAsync(new PutItemRequest
            {
                TableName = name,
                Item = item,
                ConditionExpression = "attribute_exists(pk)",
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes the item over one whose attributes still hold <paramref name="expected"/>, a null value
    /// meaning the attribute is absent. Never inserts.
    /// </summary>
    public async Task<bool> PutIfAttrsMatchAsync(
        Dictionary<string, AttributeValue> item,
        IReadOnlyList<KeyValuePair<string, string?>> expected,
        CancellationToken ct = default)
    {
        var condition = new List<string> { "attribute_exists(pk)" };
        var names = new Dictionary<string, string>();
        var values = new Dictionary<string, AttributeValue>();
        for (var i = 0; i < expected.Count; i++)
        {
            names[$"#g{i}"] = expected[i].Key;
            if (expected[i].Value is { } value)
            {
                values[$":g{i}"] = new() { S = value };
                condition.Add($"#g{i} = :g{i}");
            }
            else
            {
                condition.Add($"attribute_not_exists(#g{i})");
            }
        }

        try
        {
            await db.PutItemAsync(new PutItemRequest
            {
                TableName = name,
                Item = item,
                ConditionExpression = string.Join(" AND ", condition),
                ExpressionAttributeNames = names,
                ExpressionAttributeValues = values.Count > 0 ? values : null,
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    // ── deletes ──

    /// <summary>Unconditional delete; succeeds even if the item is already gone.</summary>
    public Task DeleteAsync(string pk, string sk, CancellationToken ct = default)
        => db.DeleteItemAsync(new DeleteItemRequest { TableName = name, Key = KeyOf(pk, sk) }, ct);

    /// <summary>
    /// Atomic single-use delete: removes the item only if it currently exists and returns the removed
    /// attributes; returns null if it was already gone. This is the DynamoDB analog of Azure's
    /// conditional (ETag) delete that gives single-use grants their anti-replay guarantee — exactly one
    /// concurrent caller can win.
    /// </summary>
    public async Task<Dictionary<string, AttributeValue>?> DeleteIfExistsReturningAsync(string pk, string sk, CancellationToken ct = default)
    {
        try
        {
            var resp = await db.DeleteItemAsync(new DeleteItemRequest
            {
                TableName = name,
                Key = KeyOf(pk, sk),
                ConditionExpression = "attribute_exists(pk)",
                ReturnValues = ReturnValue.ALL_OLD,
            }, ct).ConfigureAwait(false);
            return resp.Attributes is { Count: > 0 } ? resp.Attributes : null;
        }
        catch (ConditionalCheckFailedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deletes the item only if its <c>_v</c> is still <paramref name="expectedVersion"/>, null meaning an item
    /// written before versioning, which has none. False when the item is gone or has been written since it was
    /// read.
    /// </summary>
    public async Task<bool> DeleteIfVersionAsync(string pk, string sk, long? expectedVersion, CancellationToken ct = default)
    {
        var request = new DeleteItemRequest
        {
            TableName = name,
            Key = KeyOf(pk, sk),
            ConditionExpression = "attribute_exists(pk) AND attribute_not_exists(#v)",
            ExpressionAttributeNames = new Dictionary<string, string> { ["#v"] = "_v" },
        };
        if (expectedVersion is { } v)
        {
            request.ConditionExpression = "#v = :expected";
            request.ExpressionAttributeValues = new Dictionary<string, AttributeValue>
            {
                [":expected"] = new() { N = v.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            };
        }

        try
        {
            await db.DeleteItemAsync(request, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes the item only if the named attribute currently equals <paramref name="value"/> — the
    /// "release only what I still hold" primitive, matching the SQL provider's
    /// <c>DeleteIfAttrEqualsAsync</c>. False when the item is gone or someone else owns it.
    /// </summary>
    public async Task<bool> DeleteIfAttrEqualsAsync(
        string pk, string sk, string attribute, string value, CancellationToken ct = default)
    {
        try
        {
            await db.DeleteItemAsync(new DeleteItemRequest
            {
                TableName = name,
                Key = KeyOf(pk, sk),
                ConditionExpression = "#a = :v",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#a"] = attribute },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":v"] = new() { S = value } },
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes the item only if every named attribute currently equals its value (one ConditionExpression).
    /// False when the item is gone or any differs.
    /// </summary>
    public async Task<bool> DeleteIfAttrsEqualAsync(
        string pk, string sk, IReadOnlyDictionary<string, string> expected, CancellationToken ct = default)
    {
        try
        {
            var (condition, names, values) = AttrsEqual(expected);
            await db.DeleteItemAsync(new DeleteItemRequest
            {
                TableName = name,
                Key = KeyOf(pk, sk),
                ConditionExpression = condition,
                ExpressionAttributeNames = names,
                ExpressionAttributeValues = values,
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Replaces the item only if the stored one has every named attribute equal to its value; an item that is
    /// gone fails the condition too, so it is never brought back. False when the condition fails.
    /// </summary>
    public async Task<bool> PutIfAttrsEqualAsync(
        Dictionary<string, AttributeValue> item, IReadOnlyDictionary<string, string> expected, CancellationToken ct = default)
    {
        try
        {
            var (condition, names, values) = AttrsEqual(expected);
            await db.PutItemAsync(new PutItemRequest
            {
                TableName = name,
                Item = item,
                ConditionExpression = condition,
                ExpressionAttributeNames = names,
                ExpressionAttributeValues = values,
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    private static (string Condition, Dictionary<string, string> Names, Dictionary<string, AttributeValue> Values) AttrsEqual(
        IReadOnlyDictionary<string, string> expected)
    {
        var names = new Dictionary<string, string>();
        var values = new Dictionary<string, AttributeValue>();
        var parts = new List<string>();
        var i = 0;
        foreach (var (attribute, value) in expected)
        {
            names[$"#a{i}"] = attribute;
            values[$":v{i}"] = new AttributeValue { S = value };
            parts.Add($"#a{i} = :v{i}");
            i++;
        }
        return (string.Join(" AND ", parts), names, values);
    }

    /// <summary>
    /// Writes <paramref name="item"/> only if the stored item exists and the named attribute currently equals
    /// <paramref name="expected"/>, or is absent when <paramref name="expected"/> is null. Never inserts.
    /// </summary>
    internal async Task<bool> PutIfAttrEqualsAsync(
        Dictionary<string, AttributeValue> item, string attribute, string? expected, CancellationToken ct = default)
    {
        try
        {
            await db.PutItemAsync(new PutItemRequest
            {
                TableName = name,
                Item = item,
                ConditionExpression = expected is null
                    ? "attribute_exists(pk) AND attribute_not_exists(#a)"
                    : "#a = :v",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#a"] = attribute },
                ExpressionAttributeValues = expected is null
                    ? null
                    : new Dictionary<string, AttributeValue> { [":v"] = new() { S = expected } },
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Writes <paramref name="item"/> only if the stored row still carries <paramref name="expectedVersion"/>
    /// in its <c>_v</c> attribute. Returns false when another writer got there first.
    /// </summary>
    /// <remarks>
    /// The version attribute was written on every user document and tested by nothing, so the
    /// "optimistic concurrency on full-document writes" the store documents did not exist: two
    /// concurrent updates both read, both wrote, and the second silently discarded the first. On a
    /// user record that means a password reset, a deactivation or a security-stamp rotation could be
    /// erased by a racing profile write — which is the same class of defect as the Azure store's
    /// missing ETag, fixed earlier in this review.
    /// </remarks>
    public async Task<bool> PutIfVersionAsync(
        Dictionary<string, AttributeValue> item, long expectedVersion, CancellationToken ct = default)
    {
        try
        {
            await db.PutItemAsync(new PutItemRequest
            {
                TableName = name,
                Item = item,
                ConditionExpression = "attribute_not_exists(pk) OR #v = :expected",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#v"] = "_v" },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    [":expected"] = new() { N = expectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                },
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Version CAS for tables whose items do not all carry <c>_v</c>: pass null for
    /// <paramref name="expectedVersion"/> to require that the attribute is still ABSENT. Unlike
    /// <see cref="PutIfVersionAsync"/> this never inserts, so a row deleted between the read and the
    /// write is not resurrected.
    /// </summary>
    /// <remarks>
    /// Needed for the single-use MFA transitions (spending a TOTP time step, consuming a recovery
    /// code), where the guard lives inside the credential document and the row is versioned only from
    /// the first claim onwards. Treating a missing <c>_v</c> as "no claim yet" is what keeps an
    /// existing deployment's credentials usable instead of failing every conditional write forever.
    /// </remarks>
    public async Task<bool> UpdateIfVersionAsync(
        Dictionary<string, AttributeValue> item, long? expectedVersion, CancellationToken ct = default)
    {
        var values = new Dictionary<string, AttributeValue>();
        var condition = "attribute_exists(pk) AND ";
        if (expectedVersion is { } v)
        {
            condition += "#v = :expected";
            values[":expected"] = new AttributeValue { N = v.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        }
        else
        {
            condition += "attribute_not_exists(#v)";
        }

        try
        {
            await db.PutItemAsync(new PutItemRequest
            {
                TableName = name,
                Item = item,
                ConditionExpression = condition,
                ExpressionAttributeNames = new Dictionary<string, string> { ["#v"] = "_v" },
                ExpressionAttributeValues = values.Count > 0 ? values : null,
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Replaces the item only if it exists and the named string attribute still equals
    /// <paramref name="expected"/>. False when another writer got there first. Never inserts.
    /// </summary>
    /// <remarks>
    /// The compare-and-set for items that carry no <c>_v</c> and are also written unconditionally, where
    /// a version check would not see those writes.
    /// </remarks>
    public async Task<bool> UpdateIfAttrEqualsAsync(
        Dictionary<string, AttributeValue> item, string attribute, string expected, CancellationToken ct = default)
    {
        try
        {
            await db.PutItemAsync(new PutItemRequest
            {
                TableName = name,
                Item = item,
                ConditionExpression = "attribute_exists(pk) AND #a = :expected",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#a"] = attribute },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":expected"] = new() { S = expected } },
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Adds one to a numeric counter attribute and returns the value after the increment, treating a
    /// missing item or attribute as zero.
    /// </summary>
    /// <remarks>
    /// Backs the cluster-wide rate limiter. <c>ADD</c> is evaluated by DynamoDB itself, so unlike every
    /// other conditional write in this class there is no expected-value guard and no retry loop: the
    /// increment cannot be lost and cannot fail on contention, which is exactly the property a shared
    /// budget needs. <c>UPDATED_NEW</c> returns the post-increment value in the same round trip, so the
    /// count is never read separately from the write that produced it.
    /// <para>
    /// The TTL attribute is DynamoDB's native expiry (epoch seconds), so buckets are reclaimed by the
    /// service with no sweep of our own. It is set on every increment rather than only on create —
    /// refreshing it costs nothing and keeps a bucket from expiring out from under a window still in use.
    /// <para>
    /// The name comes from <see cref="DynamoTableProvisioner.TtlAttribute"/> rather than a literal, because
    /// this wrote <c>_ttl</c> while the provisioner enabled TTL on <c>ttl</c>. Nothing expired: every
    /// rate-limit item was permanent, on the one backend with no sweeper for these rows (Azure has
    /// RateLimitCounterSweepService, SQL has SqlExpiryReaper). Turning on the documented multi-replica
    /// limiter therefore made unauthenticated request volume — one item per source address for
    /// login/registration/DCR, per target address for forgot-password, per user_code for the device flow —
    /// into unbounded permanent storage.
    /// </para>
    /// </para>
    /// </remarks>
    public async Task<long> IncrementAsync(
        string pk, string sk, string counterAttribute, DateTimeOffset expiresAt, CancellationToken ct = default)
    {
        var response = await db.UpdateItemAsync(new UpdateItemRequest
        {
            TableName = name,
            Key = new Dictionary<string, AttributeValue>
            {
                ["pk"] = new AttributeValue { S = pk },
                ["sk"] = new AttributeValue { S = sk },
            },
            UpdateExpression = "ADD #c :one SET #ttl = :ttl",
            ExpressionAttributeNames = new Dictionary<string, string>
            {
                ["#c"] = counterAttribute,
                ["#ttl"] = DynamoTableProvisioner.TtlAttribute,
            },
            ExpressionAttributeValues = new Dictionary<string, AttributeValue>
            {
                [":one"] = new AttributeValue { N = "1" },
                [":ttl"] = new AttributeValue
                {
                    N = expiresAt.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
            },
            ReturnValues = ReturnValue.UPDATED_NEW,
        }, ct).ConfigureAwait(false);

        return response.Attributes.TryGetValue(counterAttribute, out var value)
            && long.TryParse(value.N, System.Globalization.CultureInfo.InvariantCulture, out var count)
                ? count
                : 1;
    }

    // ── queries ──

    /// <summary>
    /// Query a single partition. <paramref name="sortKeyCondition"/> is an optional sort-key clause
    /// (e.g. <c>"sk &gt; :cursor"</c> or <c>"sk &lt;= :hi"</c> or <c>"begins_with(sk, :p)"</c>);
    /// <paramref name="filterExpression"/> is an optional post-filter on non-key attributes. Pass any
    /// placeholders used by either through <paramref name="values"/>. Pages automatically.
    /// </summary>
    /// <param name="consistentRead">
    /// Request a strongly-consistent read. DynamoDB defaults Query to EVENTUALLY consistent, which
    /// "might not reflect the results of a recently completed write" — while
    /// <see cref="GetAsync"/> here has always set ConsistentRead, so the omission was an oversight
    /// rather than a considered trade-off. It matters for the query-driven bulk paths: enumerating a
    /// subject's grants to revoke them deletes only what the query returned, so on this backend
    /// "revoke every grant for this subject" was best-effort, where Azure and SQL are exact. Costs
    /// 2x RCU on the queries that ask for it, all of them low-frequency.
    /// </param>
    public async IAsyncEnumerable<Dictionary<string, AttributeValue>> QueryAsync(
        string pk,
        string? sortKeyCondition = null,
        string? filterExpression = null,
        IReadOnlyDictionary<string, AttributeValue>? values = null,
        bool consistentRead = false,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var keyExpr = sortKeyCondition is null ? "pk = :pk" : $"pk = :pk AND {sortKeyCondition}";
        var attrValues = new Dictionary<string, AttributeValue> { [":pk"] = new() { S = pk } };
        if (values is not null)
            foreach (var kv in values) attrValues[kv.Key] = kv.Value;

        Dictionary<string, AttributeValue>? startKey = null;
        do
        {
            var resp = await db.QueryAsync(new QueryRequest
            {
                TableName = name,
                KeyConditionExpression = keyExpr,
                FilterExpression = filterExpression,
                ExpressionAttributeValues = attrValues,
                ExclusiveStartKey = startKey,
                ConsistentRead = consistentRead,
            }, ct).ConfigureAwait(false);

            foreach (var item in resp.Items ?? []) yield return item;
            startKey = resp.LastEvaluatedKey is { Count: > 0 } ? resp.LastEvaluatedKey : null;
        }
        while (startKey is not null);
    }

    /// <summary>
    /// Full-table scan, for the handful of low-frequency "list all in env" admin operations whose
    /// Azure counterparts also scan (they range over PartitionKey, which DynamoDB cannot key-query).
    /// </summary>
    /// <param name="consistentRead">
    /// Request a strongly-consistent read, as for <see cref="QueryAsync"/>: a Scan too is eventually consistent
    /// unless asked, and may miss what was written just before it.
    /// </param>
    public async IAsyncEnumerable<Dictionary<string, AttributeValue>> ScanAsync(
        string? filterExpression = null,
        IReadOnlyDictionary<string, AttributeValue>? values = null,
        [EnumeratorCancellation] CancellationToken ct = default,
        bool consistentRead = false)
    {
        Dictionary<string, AttributeValue>? startKey = null;
        do
        {
            var resp = await db.ScanAsync(new ScanRequest
            {
                TableName = name,
                FilterExpression = filterExpression,
                ExpressionAttributeValues = values is null ? null : new Dictionary<string, AttributeValue>(values),
                ExclusiveStartKey = startKey,
                ConsistentRead = consistentRead,
            }, ct).ConfigureAwait(false);

            foreach (var item in resp.Items ?? []) yield return item;
            startKey = resp.LastEvaluatedKey is { Count: > 0 } ? resp.LastEvaluatedKey : null;
        }
        while (startKey is not null);
    }

    /// <summary>
    /// Full-table scan returning only the projected attributes — for whole-population sweeps
    /// (id enumeration, login-state streaming) that must not read the document payload.
    /// <paramref name="names"/> aliases reserved attribute names used in the projection/filter
    /// (e.g. <c>#d → data</c>).
    /// </summary>
    public async IAsyncEnumerable<Dictionary<string, AttributeValue>> ScanProjectedAsync(
        string projection,
        string? filterExpression = null,
        IReadOnlyDictionary<string, AttributeValue>? values = null,
        IReadOnlyDictionary<string, string>? names = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        Dictionary<string, AttributeValue>? startKey = null;
        do
        {
            var resp = await db.ScanAsync(new ScanRequest
            {
                TableName = name,
                ProjectionExpression = projection,
                FilterExpression = filterExpression,
                ExpressionAttributeValues = values is null ? null : new Dictionary<string, AttributeValue>(values),
                ExpressionAttributeNames = names is null ? null : new Dictionary<string, string>(names),
                ExclusiveStartKey = startKey,
            }, ct).ConfigureAwait(false);

            foreach (var item in resp.Items ?? []) yield return item;
            startKey = resp.LastEvaluatedKey is { Count: > 0 } ? resp.LastEvaluatedKey : null;
        }
        while (startKey is not null);
    }

    /// <summary>
    /// One scan page with an explicit resume key — the native-continuation primitive behind
    /// cursor paging (<c>IUserStore.ListPageAsync</c>). <paramref name="limit"/> caps items
    /// EXAMINED (pre-filter), per DynamoDB semantics; the caller loops pages as needed.
    /// </summary>
    public async Task<(IReadOnlyList<Dictionary<string, AttributeValue>> Items, Dictionary<string, AttributeValue>? LastKey)> ScanPageAsync(
        string? filterExpression,
        IReadOnlyDictionary<string, AttributeValue>? values,
        Dictionary<string, AttributeValue>? exclusiveStartKey,
        int limit,
        CancellationToken ct = default)
    {
        var resp = await db.ScanAsync(new ScanRequest
        {
            TableName = name,
            FilterExpression = filterExpression,
            ExpressionAttributeValues = values is null ? null : new Dictionary<string, AttributeValue>(values),
            ExclusiveStartKey = exclusiveStartKey,
            Limit = limit,
        }, ct).ConfigureAwait(false);

        var lastKey = resp.LastEvaluatedKey is { Count: > 0 } ? resp.LastEvaluatedKey : null;
        return (resp.Items ?? [], lastKey);
    }

    private static Dictionary<string, AttributeValue> KeyOf(string pk, string sk) => new()
    {
        [Dyn.Pk] = new AttributeValue { S = pk },
        [Dyn.Sk] = new AttributeValue { S = sk },
    };
}
