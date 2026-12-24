using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;

namespace Authagonal.SqlProvider.Stores;

/// <summary>
/// <see cref="IOrganizationEventStore"/> over one generic SQL table, <c>OrganizationEvents</c>, on
/// PostgreSQL or SQLite. The table is created on the first call of any member and never at registration.
/// </summary>
/// <remarks>
/// <para>
/// <b>Layout</b> (pk / sk, every pk through <see cref="EnvPartitioner.PK"/>; the <c>version</c> column
/// carries the number each row is ordered or counted by):
/// </para>
/// <list type="bullet">
/// <item><c>pending</c> / entry id: a pending entry, <c>version</c> its recorded time in UTC ticks.</item>
/// <item><c>ver|{org}</c> / <c>org</c> or <c>m|{user}</c>: a subject's version counter.</item>
/// <item><c>log</c> / <c>seq</c>: the store-wide commit sequence counter.</item>
/// <item><c>id|{event id}</c> / <c>id</c>: marks an event id committed.</item>
/// <item><c>org|{org}</c> / sequence: the event, for newest-first listing by organisation.</item>
/// <item><c>undelivered</c> / sequence: the event again while it is undelivered.</item>
/// <item><c>delivered</c> / <c>{occurred ticks}|{sequence}</c>: a delivered event, for the purge.</item>
/// </list>
/// <para>
/// Sequences and ticks are 19-digit strings in <c>sk</c>, so key order (byte-ordinal under the
/// provider's <c>COLLATE "C"</c>) is numeric order. Counters are one
/// <c>INSERT … ON CONFLICT … DO UPDATE … RETURNING</c>. <b>Commit</b> is one transaction: the id row
/// (<c>ON CONFLICT DO NOTHING</c>, so a duplicate id changes nothing), then the sequence counter, then
/// both event rows. The counter's row lock serialises commits until each transaction ends, so sequence
/// order is commit order and a rolled-back commit leaves no gap.
/// </para>
/// </remarks>
public sealed class SqlOrganizationEventStore(SqlDataSource source, string tableName, EnvPartitioner partitioner)
    : IOrganizationEventStore
{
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

    private const string OrganizationIdAttr = "organizationId";
    private const string EventIdAttr = "eventId";
    private const string DeliveredAtAttr = "deliveredAt";

    private readonly string _ref = source.Dialect.TableRef(tableName);
    private readonly SemaphoreSlim _ensureGate = new(1, 1);
    private volatile bool _ensured;

    private string Attrs => source.Dialect.AttrsParameter;

    /// <inheritdoc />
    public async Task RecordPendingAsync(PendingOrganizationEvent entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {_ref} AS t (pk, sk, data, attrs, version, expires_at)
            VALUES (@pk, @sk, @data, {Attrs}, @version, NULL)
            ON CONFLICT (pk, sk) DO UPDATE
               SET data = excluded.data,
                   version = excluded.version
            """;
        Add(cmd, "@pk", partitioner.PK(PendingPk));
        Add(cmd, "@sk", entry.Id);
        Add(cmd, "@data", JsonSerializer.Serialize(entry, OrganizationEventJsonContext.Default.PendingOrganizationEvent));
        Add(cmd, "@attrs", "{}");
        Add(cmd, "@version", entry.RecordedAt.UtcTicks);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PendingOrganizationEvent>> ListPendingAsync(
        DateTimeOffset recordedBefore, int limit, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct).ConfigureAwait(false);
        if (limit <= 0) return [];

        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT data FROM {_ref}
             WHERE pk = @pk AND version < @before
             ORDER BY version, sk
             LIMIT @limit
            """;
        Add(cmd, "@pk", partitioner.PK(PendingPk));
        Add(cmd, "@before", recordedBefore.UtcTicks);
        Add(cmd, "@limit", limit);

        var entries = new List<PendingOrganizationEvent>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var entry = JsonSerializer.Deserialize(reader.GetString(0), OrganizationEventJsonContext.Default.PendingOrganizationEvent);
            if (entry is not null) entries.Add(entry);
        }
        return entries;
    }

    /// <inheritdoc />
    public async Task RemovePendingAsync(string entryId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entryId);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await DeleteAsync(connection, null, partitioner.PK(PendingPk), entryId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<long> GetVersionAsync(string organizationId, string? userId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organizationId);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT version FROM {_ref} WHERE pk = @pk AND sk = @sk";
        Add(cmd, "@pk", partitioner.PK(VersionPkPrefix + organizationId));
        Add(cmd, "@sk", userId is null ? OrganizationSubjectSk : "m|" + userId);
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is null or DBNull ? 0 : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public async Task<long> IncrementVersionAsync(
        string organizationId, string? userId, int count = 1, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organizationId);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        return await AddAsync(connection, null,
            partitioner.PK(VersionPkPrefix + organizationId),
            userId is null ? OrganizationSubjectSk : "m|" + userId,
            count, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> CommitAsync(OrganizationEvent evt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var json = JsonSerializer.Serialize(evt, OrganizationEventJsonContext.Default.OrganizationEvent);

        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        // First, so a duplicate id touches nothing else; a concurrent commit of the same id waits here
        // for the other transaction and then finds the row.
        if (!await InsertAsync(connection, transaction, partitioner.PK(IdPkPrefix + evt.Id), IdSk, null, "{}", 0, ct)
                .ConfigureAwait(false))
        {
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
            return false;
        }

        var sequence = await AddAsync(connection, transaction, partitioner.PK(LogPk), SequenceSk, 1, ct).ConfigureAwait(false);
        var sk = Digits(sequence);

        await SetVersionAsync(connection, transaction, partitioner.PK(IdPkPrefix + evt.Id), IdSk, sequence, ct)
            .ConfigureAwait(false);
        await InsertAsync(connection, transaction, partitioner.PK(OrganizationPkPrefix + evt.OrganizationId), sk,
            json, "{}", sequence, ct).ConfigureAwait(false);
        await InsertAsync(connection, transaction, partitioner.PK(UndeliveredPk), sk, json, "{}", sequence, ct)
            .ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CommittedOrganizationEvent>> ListUndeliveredAsync(int limit, CancellationToken ct = default)
    {
        await EnsureTableAsync(ct).ConfigureAwait(false);
        if (limit <= 0) return [];

        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT version, data FROM {_ref}
             WHERE pk = @pk
             ORDER BY sk
             LIMIT @limit
            """;
        Add(cmd, "@pk", partitioner.PK(UndeliveredPk));
        Add(cmd, "@limit", limit);

        var result = new List<CommittedOrganizationEvent>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            result.Add(new CommittedOrganizationEvent(reader.GetInt64(0), DeserializeEvent(reader.GetString(1))));
        return result;
    }

    /// <inheritdoc />
    public async Task MarkDeliveredAsync(
        CommittedOrganizationEvent committed, DateTimeOffset deliveredAt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(committed);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        var evt = committed.Event;
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (!await DeleteAsync(connection, transaction, partitioner.PK(UndeliveredPk), Digits(committed.Sequence), ct)
                .ConfigureAwait(false))
        {
            // No undelivered row: already delivered, or delivered and since purged.
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
            return;
        }

        var attrs = JsonSerializer.Serialize(
            new Dictionary<string, string>
            {
                [OrganizationIdAttr] = evt.OrganizationId,
                [EventIdAttr] = evt.Id,
                [DeliveredAtAttr] = deliveredAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            },
            SqlJsonContext.Default.DictionaryStringString);
        await InsertAsync(connection, transaction, partitioner.PK(DeliveredPk),
            Ticks(evt.OccurredAt) + "|" + Digits(committed.Sequence), null, attrs, committed.Sequence, ct)
            .ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<OrganizationEventPage> ListByOrganizationAsync(
        string organizationId, string? cursor, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organizationId);
        var below = OrganizationEventPage.DecodeCursor(cursor);
        limit = KeysetCursor.ClampLimit(limit);
        await EnsureTableAsync(ct).ConfigureAwait(false);

        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT version, data FROM {_ref}
             WHERE pk = @pk{(below is null ? "" : " AND sk < @below")}
             ORDER BY sk DESC
             LIMIT @limit
            """;
        Add(cmd, "@pk", partitioner.PK(OrganizationPkPrefix + organizationId));
        if (below is { } sequence) Add(cmd, "@below", Digits(sequence));
        Add(cmd, "@limit", limit + 1);

        var rows = new List<(long Sequence, OrganizationEvent Event)>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                rows.Add((reader.GetInt64(0), DeserializeEvent(reader.GetString(1))));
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

        var deliveredPk = partitioner.PK(DeliveredPk);
        var doomed = new List<(string Sk, long Sequence, string Attrs)>();
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using (var cmd = connection.CreateCommand())
        {
            // "{ticks}|{sequence}" sorts below "{before}" exactly when ticks < before: the digits are fixed-width.
            cmd.CommandText = $"SELECT sk, version, attrs FROM {_ref} WHERE pk = @pk AND sk < @before ORDER BY sk";
            Add(cmd, "@pk", deliveredPk);
            Add(cmd, "@before", Ticks(occurredBefore));
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                doomed.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2)));
        }

        var purged = 0;
        foreach (var (sk, sequence, json) in doomed)
        {
            var attrs = JsonSerializer.Deserialize(json, SqlJsonContext.Default.DictionaryStringString) ?? [];
            var organizationId = attrs.GetValueOrDefault(OrganizationIdAttr) ?? string.Empty;
            var eventId = attrs.GetValueOrDefault(EventIdAttr) ?? string.Empty;

            await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await DeleteAsync(connection, transaction, partitioner.PK(OrganizationPkPrefix + organizationId), Digits(sequence), ct)
                .ConfigureAwait(false);
            await DeleteAsync(connection, transaction, partitioner.PK(IdPkPrefix + eventId), IdSk, ct).ConfigureAwait(false);
            if (await DeleteAsync(connection, transaction, deliveredPk, sk, ct).ConfigureAwait(false))
                purged++;
            await transaction.CommitAsync(ct).ConfigureAwait(false);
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
            await source.EnsureTableAsync(tableName, ct).ConfigureAwait(false);
            _ensured = true;
        }
        finally
        {
            _ensureGate.Release();
        }
    }

    // ── statements ──────────────────────────────────────────────────────────────

    /// <summary>Atomically adds <paramref name="count"/> to a counter row, creating it at 0, and returns the result.</summary>
    private async Task<long> AddAsync(
        DbConnection connection, DbTransaction? transaction, string pk, string sk, int count, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {_ref} AS t (pk, sk, data, attrs, version, expires_at)
            VALUES (@pk, @sk, NULL, {Attrs}, @count, NULL)
            ON CONFLICT (pk, sk) DO UPDATE
               SET version = t.version + @count
            RETURNING version
            """;
        Add(cmd, "@pk", pk);
        Add(cmd, "@sk", sk);
        Add(cmd, "@attrs", "{}");
        Add(cmd, "@count", (long)count);
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is null or DBNull
            ? throw new InvalidOperationException($"The counter {pk}/{sk} returned no value.")
            : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    /// <summary>Inserts a row unless one with its key exists. True when this call inserted it.</summary>
    private async Task<bool> InsertAsync(
        DbConnection connection, DbTransaction? transaction, string pk, string sk, string? data, string attrs,
        long version, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            INSERT INTO {_ref} (pk, sk, data, attrs, version, expires_at)
            VALUES (@pk, @sk, @data, {Attrs}, @version, NULL)
            ON CONFLICT (pk, sk) DO NOTHING
            """;
        Add(cmd, "@pk", pk);
        Add(cmd, "@sk", sk);
        Add(cmd, "@data", (object?)data ?? DBNull.Value);
        Add(cmd, "@attrs", attrs);
        Add(cmd, "@version", version);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    private async Task SetVersionAsync(
        DbConnection connection, DbTransaction? transaction, string pk, string sk, long version, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"UPDATE {_ref} SET version = @version WHERE pk = @pk AND sk = @sk";
        Add(cmd, "@pk", pk);
        Add(cmd, "@sk", sk);
        Add(cmd, "@version", version);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Deletes a row if present. True when this call deleted it.</summary>
    private async Task<bool> DeleteAsync(
        DbConnection connection, DbTransaction? transaction, string pk, string sk, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"DELETE FROM {_ref} WHERE pk = @pk AND sk = @sk";
        Add(cmd, "@pk", pk);
        Add(cmd, "@sk", sk);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
    }

    private static void Add(DbCommand cmd, string parameterName, object value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = parameterName;
        parameter.Value = value;
        cmd.Parameters.Add(parameter);
    }

    private static string Digits(long value) => value.ToString("D19", CultureInfo.InvariantCulture);

    private static string Ticks(DateTimeOffset value) => Digits(value.UtcTicks);

    private static OrganizationEvent DeserializeEvent(string json) =>
        JsonSerializer.Deserialize(json, OrganizationEventJsonContext.Default.OrganizationEvent)
        ?? throw new InvalidOperationException("An organisation event row holds no event.");
}
