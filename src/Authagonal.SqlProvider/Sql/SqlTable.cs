using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Services;
using Microsoft.Data.Sqlite;

namespace Authagonal.SqlProvider.Sql;

/// <summary>
/// Thin wrapper over one generic key-value table, giving the Authagonal stores the same ergonomics as
/// Azure's <c>TableClient</c> and AWS's <c>DynamoTable</c>: point reads, upserts, conditional
/// single-use deletes, partition queries, bounded scans, and keyset paging.
///
/// <para>
/// Three primitives carry the safety-critical semantics, and each is a single statement — no
/// read-modify-write window, no explicit transaction, no lock held across a round trip:
/// </para>
/// <list type="bullet">
/// <item><b>Single-use redemption</b> (<see cref="DeleteIfExistsReturningAsync"/>) is
/// <c>DELETE … RETURNING</c>. Exactly one concurrent caller gets the row back; everyone else sees
/// nothing. Same anti-replay guarantee as Azure's ETag delete and DynamoDB's conditional delete.</item>
/// <item><b>Compare-and-set</b> (<see cref="UpdateIfAttrNullAsync"/>, <see cref="UpdateAttrsAsync"/>)
/// is an <c>UPDATE … WHERE</c> on the guard attribute or the version column, with the affected-row
/// count as the verdict — an update that matches nothing means someone else won.</item>
/// <item><b>Acquire-or-renew</b> (<see cref="TryAcquireLeaseAsync"/>) is an upsert whose
/// <c>DO UPDATE … WHERE</c> admits only an expired lease or the current holder, which is what gives
/// leader election at-most-one-holder without any lease primitive in the database.</item>
/// </list>
///
/// <para>
/// Enumeration is chunked rather than streamed from a live reader. That is deliberate: the stores
/// routinely delete rows while walking a query (index cleanup, expiry sweeps), and on SQLite a write
/// issued under an open reader on the same database would contend with itself. Buffering a page at a
/// time keeps those loops correct on every backend and bounds memory on large tables.
/// </para>
/// </summary>
public sealed class SqlTable(SqlDataSource source, string name)
{
    /// <summary>Rows fetched per round trip when enumerating. Bounds memory without chattiness.</summary>
    private const int ChunkSize = 500;

    private readonly string _ref = source.Dialect.TableRef(name);

    /// <summary>The logical table name, as used in change-log/tombstone records.</summary>
    public string Name => name;

    /// <summary>The owning data source, for the few callers that need their own command.</summary>
    public SqlDataSource Source => source;

    // ── reads ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Point read. Returns null when the row is absent. <paramref name="includeData"/> = false skips
    /// the document column entirely — the login-stamp path uses it so a hot-path write never reads
    /// (or decrypts) the profile.
    /// </summary>
    public async Task<SqlRow?> GetAsync(string pk, string sk, bool includeData = true, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {Columns(includeData)} FROM {_ref} WHERE pk = @pk AND sk = @sk";
        Add(cmd, "@pk", pk);
        Add(cmd, "@sk", sk);

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow, ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRow(reader, includeData) : null;
    }

    /// <summary>
    /// Every row matching <paramref name="filter"/>, in (pk, sk) order, fetched a chunk at a time.
    /// </summary>
    public async IAsyncEnumerable<SqlRow> QueryAsync(SqlKeyFilter filter, [EnumeratorCancellation] CancellationToken ct = default)
    {
        (string Pk, string Sk)? after = null;
        while (true)
        {
            var page = await FetchAsync(filter, after, ChunkSize, ct).ConfigureAwait(false);
            foreach (var row in page) yield return row;
            if (page.Count < ChunkSize) yield break;
            var last = page[^1];
            after = (last.Pk, last.Sk);
        }
    }

    /// <summary>Every row in one partition, in sort-key order.</summary>
    public IAsyncEnumerable<SqlRow> QueryPartitionAsync(string pk, CancellationToken ct = default)
        => QueryAsync(SqlKeyFilter.Partition(pk), ct);

    /// <summary>
    /// One page with an explicit resume key — the native-continuation primitive behind cursor paging
    /// (<c>IUserStore.ListPageAsync</c>). Resuming is a seek on the primary key, so page N costs the
    /// same as page 1 rather than re-walking (and re-decrypting) everything skipped.
    /// </summary>
    public async Task<(IReadOnlyList<SqlRow> Rows, string? NextToken)> ScanPageAsync(
        SqlKeyFilter filter, string? continuationToken, int limit, CancellationToken ct = default)
    {
        var after = DecodeToken(continuationToken);
        var rows = await FetchAsync(filter, after, limit, ct).ConfigureAwait(false);
        // A short page means the filter is exhausted; a full one may or may not be, and the next call
        // settles it. Never claiming "exhausted" on a full page is what keeps paging complete.
        var next = rows.Count < limit ? null : EncodeToken(rows[^1].Pk, rows[^1].Sk);
        return (rows, next);
    }

    // ── writes ───────────────────────────────────────────────────────────────────

    /// <summary>Upsert (replace). Bumps the row's version.</summary>
    public async Task PutAsync(SqlRow row, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        Put(cmd, row);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The command of <see cref="PutAsync"/>.</summary>
    internal void Put(DbCommand cmd, SqlRow row)
    {
        cmd.CommandText = $"""
            INSERT INTO {_ref} AS t (pk, sk, data, attrs, version, expires_at)
            VALUES (@pk, @sk, @data, {source.Dialect.AttrsParameter}, 0, @expires)
            ON CONFLICT (pk, sk) DO UPDATE
               SET data = excluded.data,
                   attrs = excluded.attrs,
                   expires_at = excluded.expires_at,
                   version = t.version + 1
            """;
        BindRow(cmd, row);
    }

    /// <summary>
    /// Insert only if the key is free. True for the caller that inserted, false if the row already
    /// existed — the "first sighting?" primitive behind SAML assertion-id replay detection.
    /// </summary>
    public Task<bool> PutIfAbsentAsync(SqlRow row, CancellationToken ct = default) => PutIfAbsentAsync(row, 0, ct);

    /// <summary><see cref="PutIfAbsentAsync(SqlRow, CancellationToken)"/> with the version the new row starts at.</summary>
    public async Task<bool> PutIfAbsentAsync(SqlRow row, long initialVersion, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        PutIfAbsent(cmd, row, initialVersion);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>The command of <see cref="PutIfAbsentAsync(SqlRow, long, CancellationToken)"/>.</summary>
    internal void PutIfAbsent(DbCommand cmd, SqlRow row, long initialVersion)
    {
        cmd.CommandText = $"""
            INSERT INTO {_ref} (pk, sk, data, attrs, version, expires_at)
            VALUES (@pk, @sk, @data, {source.Dialect.AttrsParameter}, @version, @expires)
            ON CONFLICT (pk, sk) DO NOTHING
            """;
        BindRow(cmd, row);
        Add(cmd, "@version", initialVersion);
    }

    /// <summary>
    /// Replaces the whole row — document included — only if it is still at
    /// <paramref name="expectedVersion"/>. False when another writer got there first. Never inserts.
    /// </summary>
    /// <remarks>
    /// <see cref="UpdateAttrsAsync"/> already gives the promoted attributes optimistic concurrency, but
    /// the document column had none: a full write built from a stale read put back every field as it
    /// stood at that read, silently reverting whatever landed in between — a password reset, a
    /// security-stamp rotation, a deactivation. This is the document-side equivalent, and the version
    /// it is asked to match is the one the CALLER read, not one re-read just before writing.
    /// </remarks>
    public async Task<bool> PutIfVersionAsync(SqlRow row, long expectedVersion, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {_ref}
               SET data = @data,
                   attrs = {source.Dialect.AttrsParameter},
                   expires_at = @expires,
                   version = version + 1
             WHERE pk = @pk AND sk = @sk AND version = @version
            """;
        BindRow(cmd, row);
        Add(cmd, "@version", expectedVersion);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Atomic compare-and-set on a guard attribute: writes the row only if it exists and the named
    /// attribute is currently absent/null. True for the one caller that made the transition — the
    /// refresh-rotation "mark consumed, exactly once" primitive. Never inserts.
    /// </summary>
    public async Task<bool> UpdateIfAttrNullAsync(SqlRow row, string guardAttribute, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {_ref}
               SET data = @data,
                   attrs = {source.Dialect.AttrsParameter},
                   expires_at = @expires,
                   version = version + 1
             WHERE pk = @pk AND sk = @sk AND {source.Dialect.AttrExpression(guardAttribute)} IS NULL
            """;
        BindRow(cmd, row);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Writes the whole row only if it exists and the named attribute currently equals
    /// <paramref name="expected"/>. Never inserts.
    /// </summary>
    internal async Task<bool> UpdateIfAttrEqualsAsync(
        SqlRow row, string guardAttribute, string expected, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {_ref}
               SET data = @data,
                   attrs = {source.Dialect.AttrsParameter},
                   expires_at = @expires,
                   version = version + 1
             WHERE pk = @pk AND sk = @sk AND {source.Dialect.AttrExpression(guardAttribute)} = @expected
            """;
        BindRow(cmd, row);
        Add(cmd, "@expected", expected);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Writes the row over one whose attributes still hold <paramref name="expected"/>, a null value
    /// meaning the attribute is absent. Never inserts. For rows whose version is not enough to tell
    /// one write from another, since it starts again when a row is deleted and re-inserted.
    /// </summary>
    public async Task<bool> UpdateIfAttrsMatchAsync(
        SqlRow row, IReadOnlyList<KeyValuePair<string, string?>> expected, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        var guard = string.Concat(expected.Select((e, i) =>
            $" AND {source.Dialect.AttrExpression(e.Key)} {(e.Value is null ? "IS NULL" : $"= @g{i}")}"));
        cmd.CommandText = $"""
            UPDATE {_ref}
               SET data = @data,
                   attrs = {source.Dialect.AttrsParameter},
                   expires_at = @expires,
                   version = version + 1
             WHERE pk = @pk AND sk = @sk{guard}
            """;
        BindRow(cmd, row);
        for (var i = 0; i < expected.Count; i++)
        {
            if (expected[i].Value is { } value) Add(cmd, $"@g{i}", value);
        }
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Compare-and-set on the row version: writes the whole row only if it still carries
    /// <paramref name="expectedVersion"/>. True for the one caller whose read was not overtaken.
    /// Never inserts, so a row deleted between the read and the write is not resurrected.
    /// </summary>
    /// <remarks>
    /// This is the general form of <see cref="UpdateIfAttrNullAsync"/>, for the single-use transitions
    /// whose guard lives inside the document rather than in a promoted attribute — spending a TOTP time
    /// step, consuming a recovery code. Those were read-check-write, so concurrent requests carrying the
    /// same code all passed the check and all wrote.
    /// </remarks>
    public async Task<bool> UpdateIfVersionAsync(SqlRow row, long expectedVersion, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        UpdateIfVersion(cmd, row, expectedVersion);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>The command of <see cref="UpdateIfVersionAsync"/>.</summary>
    internal void UpdateIfVersion(DbCommand cmd, SqlRow row, long expectedVersion)
    {
        cmd.CommandText = $"""
            UPDATE {_ref}
               SET data = @data,
                   attrs = {source.Dialect.AttrsParameter},
                   expires_at = @expires,
                   version = version + 1
             WHERE pk = @pk AND sk = @sk AND version = @version
            """;
        BindRow(cmd, row);
        Add(cmd, "@version", expectedVersion);
    }

    /// <summary>
    /// Runs <paramref name="first"/>, one of the commands above, and, where it writes its row, upserts
    /// <paramref name="second"/> into <paramref name="other"/>, in one transaction: a write beside this one finds both
    /// or neither. False, with neither written, where <paramref name="first"/> writes none. Both tables are of this
    /// table's database.
    /// </summary>
    internal async Task<bool> WriteBothAsync(
        Action<DbCommand> first, SqlTable other, SqlRow second, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        first(cmd);
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            return false;

        await using var next = connection.CreateCommand();
        next.Transaction = transaction;
        other.Put(next, second);
        await next.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// <see cref="UpdateIfVersionAsync"/> and <see cref="UpdateIfAttrNullAsync"/> in one statement: writes the
    /// row only if it still carries <paramref name="expectedVersion"/> and the named attribute is absent/null.
    /// Never inserts.
    /// </summary>
    public async Task<bool> UpdateIfVersionAndAttrNullAsync(
        SqlRow row, long expectedVersion, string guardAttribute, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {_ref}
               SET data = @data,
                   attrs = {source.Dialect.AttrsParameter},
                   expires_at = @expires,
                   version = version + 1
             WHERE pk = @pk AND sk = @sk AND version = @version
               AND {source.Dialect.AttrExpression(guardAttribute)} IS NULL
            """;
        BindRow(cmd, row);
        Add(cmd, "@version", expectedVersion);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Read-modify-write of the promoted attributes under optimistic concurrency, retrying on a lost
    /// race. The document column is never read or written, so an encrypting store pays no cipher
    /// round-trip to stamp a login timestamp.
    /// <para>
    /// <paramref name="mutate"/> receives the current row and returns false to abandon the write.
    /// Returns true if an update landed; false if the row is gone, the mutation declined, or
    /// contention outlived <paramref name="maxAttempts"/>.
    /// </para>
    /// </summary>
    public async Task<bool> UpdateAttrsAsync(
        string pk, string sk, Func<SqlRow, bool> mutate, int maxAttempts = 5, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var row = await GetAsync(pk, sk, includeData: false, ct).ConfigureAwait(false);
            if (row is null) return false;
            if (!mutate(row)) return false;

            await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"""
                UPDATE {_ref}
                   SET attrs = {source.Dialect.AttrsParameter},
                       version = version + 1
                 WHERE pk = @pk AND sk = @sk AND version = @version
                """;
            Add(cmd, "@pk", row.Pk);
            Add(cmd, "@sk", row.Sk);
            Add(cmd, "@attrs", SerializeAttrs(row.Attrs));
            Add(cmd, "@version", row.Version);

            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1) return true;
            // Someone else wrote first — re-read and reapply, so no increment is lost.
        }

        return false;
    }

    /// <summary>
    /// Adds one to a user row's <c>failedCount</c>. When that reaches <paramref name="maxAttempts"/> on a row
    /// with <c>lockEnabled</c>, sets the count to zero and <c>lockoutEnd</c> to <paramref name="lockoutEnd"/>
    /// instead. One statement, so concurrent failures are all counted. Returns the count as written (zero
    /// means this failure locked the row), or null when the row is missing or lacks either attribute.
    /// </summary>
    public async Task<long?> CountFailedLoginAsync(
        string pk, string sk, int maxAttempts, DateTimeOffset lockoutEnd, CancellationToken ct = default)
    {
        var dialect = source.Dialect;
        var failed = dialect.AttrExpression("failedCount");
        var lockEnabled = dialect.AttrExpression("lockEnabled");
        var next = $"CAST({failed} AS INTEGER) + 1";

        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {_ref}
               SET attrs = CASE
                       WHEN {lockEnabled} = 'true' AND {next} >= @max
                       THEN {dialect.AttrsWith(("failedCount", "'0'"), ("lockoutEnd", "CAST(@end AS TEXT)"), ("updated", "CAST(@now AS TEXT)"))}
                       ELSE {dialect.AttrsWith(("failedCount", $"CAST({next} AS TEXT)"), ("updated", "CAST(@now AS TEXT)"))}
                   END,
                   version = version + 1
             WHERE pk = @pk AND sk = @sk AND {failed} IS NOT NULL AND {lockEnabled} IS NOT NULL
            RETURNING {failed}
            """;
        Add(cmd, "@pk", pk);
        Add(cmd, "@sk", sk);
        Add(cmd, "@max", maxAttempts);
        Add(cmd, "@end", SqlAttrs.Iso(lockoutEnd));
        Add(cmd, "@now", SqlAttrs.Iso(DateTimeOffset.UtcNow));

        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is string count
            ? long.Parse(count, CultureInfo.InvariantCulture)
            : null;
    }

    /// <summary>
    /// Acquire or renew a lease: insert when unheld, or take over an expired one, or extend our own.
    /// A live lease held by another node fails the <c>WHERE</c> and returns false. Single statement,
    /// so two nodes cannot both win.
    /// <para>
    /// Expiry is each writer's own clock against the stored timestamp; with a TTL well above realistic
    /// inter-node skew a brief overlap at most delays a renewal, and never yields two holders.
    /// </para>
    /// </summary>
    public async Task<bool> TryAcquireLeaseAsync(
        string pk, string sk, string owner, DateTimeOffset expiresAt, CancellationToken ct = default)
    {
        var row = new SqlRow(pk, sk) { ExpiresAt = expiresAt };
        row.PutS("owner", owner);

        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {_ref} AS l (pk, sk, data, attrs, version, expires_at)
            VALUES (@pk, @sk, @data, {source.Dialect.AttrsParameter}, 0, @expires)
            ON CONFLICT (pk, sk) DO UPDATE
               SET attrs = excluded.attrs,
                   expires_at = excluded.expires_at,
                   version = l.version + 1
             WHERE l.expires_at < @now OR {source.Dialect.AttrExpression("owner", "l")} = @owner
            """;
        BindRow(cmd, row);
        Add(cmd, "@now", SqlAttrs.Iso(DateTimeOffset.UtcNow));
        Add(cmd, "@owner", owner);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Adds one to a counter row and returns the value after the increment, creating the row at 1 if it
    /// is not there. Single statement, so concurrent callers cannot lose each other's increments.
    /// </summary>
    /// <remarks>
    /// Backs the cluster-wide rate limiter. The counter is the <c>version</c> column rather than a new
    /// one — that is what version already is, a monotonic per-row counter the dialect maintains, and it
    /// keeps this on the generic table shape every other store uses instead of needing its own schema.
    /// <para>
    /// <c>RETURNING</c> makes the read part of the write, which is the property that matters: a separate
    /// SELECT after the UPDATE could observe another caller's increment and hand back a count that was
    /// never this caller's, either of which turns the budget into an approximation.
    /// </para>
    /// </remarks>
    public async Task<long> IncrementAsync(
        string pk, string sk, DateTimeOffset expiresAt, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = IncrementSql(by: "1");
        BindRow(cmd, new SqlRow(pk, sk) { ExpiresAt = expiresAt });
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is null or DBNull ? 1 : Convert.ToInt64(result);
    }

    /// <summary>
    /// <see cref="IncrementAsync"/> for several rows on SQLite, in one transaction. <paramref name="take"/> is asked
    /// what to add only once the write lock is held, and the totals come back in its order. Fails with
    /// "database is locked" after about 1.5 seconds of a locked database rather than at the command timeout.
    /// </summary>
    internal async Task<long[]> IncrementAllBrieflyAsync(
        Func<IReadOnlyList<(string Pk, string Sk, DateTimeOffset ExpiresAt, long By)>> take)
    {
        await using var connection = await source.OpenAsync(CancellationToken.None).ConfigureAwait(false);

        // Both bounds are needed: SQLite's own wait inside one attempt, then the driver's retrying of it,
        // whose timeout counts whole seconds. The next open of this pooled connection sets its wait again.
        await using (var wait = connection.CreateCommand())
        {
            wait.CommandText = "PRAGMA busy_timeout=1500";
            await wait.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        if (connection is SqliteConnection sqlite)
            sqlite.DefaultTimeout = 1;

        // Microsoft.Data.Sqlite begins this as IMMEDIATE, so the write lock is held from here.
        await using var transaction = await connection.BeginTransactionAsync().ConfigureAwait(false);
        var rows = take();
        var totals = new long[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var (pk, sk, expiresAt, by) = rows[i];
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = IncrementSql(by: "@by");
            BindRow(cmd, new SqlRow(pk, sk) { ExpiresAt = expiresAt });
            Add(cmd, "@by", by);
            totals[i] = Convert.ToInt64(await cmd.ExecuteScalarAsync().ConfigureAwait(false));
        }

        await transaction.CommitAsync().ConfigureAwait(false);
        return totals;
    }

    private string IncrementSql(string by) => $"""
        INSERT INTO {_ref} AS c (pk, sk, data, attrs, version, expires_at)
        VALUES (@pk, @sk, NULL, {source.Dialect.AttrsParameter}, {by}, @expires)
        ON CONFLICT (pk, sk) DO UPDATE
           SET version = c.version + {by},
               expires_at = excluded.expires_at
        RETURNING version
        """;

    internal bool IsSqlite => source.Dialect.Name == "sqlite";

    // ── deletes ──────────────────────────────────────────────────────────────────

    /// <summary>Unconditional delete; succeeds even if the row is already gone.</summary>
    public async Task DeleteAsync(string pk, string sk, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"DELETE FROM {_ref} WHERE pk = @pk AND sk = @sk";
        Add(cmd, "@pk", pk);
        Add(cmd, "@sk", sk);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes the row only if its version is still <paramref name="expectedVersion"/>. False when the row is
    /// gone or has been written since it was read.
    /// </summary>
    public async Task<bool> DeleteIfVersionAsync(string pk, string sk, long expectedVersion, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"DELETE FROM {_ref} WHERE pk = @pk AND sk = @sk AND version = @version";
        Add(cmd, "@pk", pk);
        Add(cmd, "@sk", sk);
        Add(cmd, "@version", expectedVersion);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Atomic single-use delete: removes the row and returns what it held, or null if it was already
    /// gone. Exactly one concurrent caller can win, which is what gives single-use grants, MFA
    /// challenges and OIDC state their anti-replay guarantee.
    /// </summary>
    public async Task<SqlRow?> DeleteIfExistsReturningAsync(string pk, string sk, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"DELETE FROM {_ref} WHERE pk = @pk AND sk = @sk RETURNING {Columns(includeData: true)}";
        Add(cmd, "@pk", pk);
        Add(cmd, "@sk", sk);

        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow, ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadRow(reader, includeData: true) : null;
    }

    /// <summary>
    /// Deletes the row only if the named attribute currently equals <paramref name="value"/> — the
    /// "release only what I still hold" primitive. False when the row is gone or someone else owns it.
    /// </summary>
    public async Task<bool> DeleteIfAttrEqualsAsync(
        string pk, string sk, string attribute, string value, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            $"DELETE FROM {_ref} WHERE pk = @pk AND sk = @sk AND {source.Dialect.AttrExpression(attribute)} = @value";
        Add(cmd, "@pk", pk);
        Add(cmd, "@sk", sk);
        Add(cmd, "@value", value);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Deletes the row only if every named attribute currently equals its value. False when the row is gone
    /// or any differs. One statement, so nothing can be recorded between the compare and the delete.
    /// </summary>
    public async Task<bool> DeleteIfAttrsEqualAsync(
        string pk, string sk, IReadOnlyDictionary<string, string> expected, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"DELETE FROM {_ref} WHERE pk = @pk AND sk = @sk{AttrConditions(cmd, expected)}";
        Add(cmd, "@pk", pk);
        Add(cmd, "@sk", sk);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// Replaces the row only if every named attribute currently equals its value. Never inserts, so a row
    /// deleted in the meantime is not brought back. False when the row is gone or any differs.
    /// </summary>
    public async Task<bool> UpdateIfAttrsEqualAsync(
        SqlRow row, IReadOnlyDictionary<string, string> expected, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {_ref}
               SET data = @data,
                   attrs = {source.Dialect.AttrsParameter},
                   expires_at = @expires,
                   version = version + 1
             WHERE pk = @pk AND sk = @sk{AttrConditions(cmd, expected)}
            """;
        BindRow(cmd, row);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    private string AttrConditions(DbCommand cmd, IReadOnlyDictionary<string, string> expected)
    {
        var sb = new StringBuilder();
        var i = 0;
        foreach (var (attribute, value) in expected)
        {
            var p = $"@ae{i++}";
            sb.Append($" AND {source.Dialect.AttrExpression(attribute)} = {p}");
            Add(cmd, p, value);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Deletes every row whose <c>expires_at</c> has passed. Backs <see cref="SqlExpiryReaper"/> —
    /// neither backend reaps on its own the way DynamoDB TTL does, so without this the transient
    /// tables (SAML replay, OIDC state, MFA challenges) would grow without bound. Returns the count.
    /// </summary>
    public async Task<int> DeleteExpiredAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"DELETE FROM {_ref} WHERE expires_at IS NOT NULL AND expires_at < @cutoff";
        Add(cmd, "@cutoff", SqlAttrs.Iso(cutoff));
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // ── query construction ───────────────────────────────────────────────────────

    private async Task<IReadOnlyList<SqlRow>> FetchAsync(
        SqlKeyFilter filter, (string Pk, string Sk)? after, int limit, CancellationToken ct)
    {
        var sql = new StringBuilder("SELECT ").Append(Columns(filter.IncludeData)).Append(" FROM ").Append(_ref);
        var parameters = new List<(string Name, object Value)>();
        var predicates = new List<string>();

        void Bind(string sqlFragment, string parameterName, string value)
        {
            predicates.Add(sqlFragment);
            parameters.Add((parameterName, value));
        }

        if (filter.Pk is not null) Bind("pk = @f_pk", "@f_pk", filter.Pk);
        if (filter.PkPrefix is { Length: > 0 } pkPrefix)
        {
            // An ill-formed prefix has no successor for UpperBound to compute, and the `is { } hi`
            // below would then simply drop the upper bound — leaving `pk >= @prefix` open-ended and
            // range-scanning the rest of the table from a caller-supplied search term. It also cannot
            // match anything: an unpaired surrogate has no UTF-8 encoding, so no stored key contains
            // one. Zero rows is both the honest answer and the bounded one.
            if (!TextPrefix.IsWellFormed(pkPrefix)) return [];
            Bind("pk >= @f_pkp", "@f_pkp", pkPrefix);
            if (UpperBound(pkPrefix) is { } hi) Bind("pk < @f_pkph", "@f_pkph", hi);
        }
        if (filter.PkFrom is not null) Bind("pk >= @f_pkf", "@f_pkf", filter.PkFrom);
        if (filter.PkUntil is not null) Bind("pk < @f_pku", "@f_pku", filter.PkUntil);

        if (filter.Sk is not null) Bind("sk = @f_sk", "@f_sk", filter.Sk);
        if (filter.SkPrefix is { Length: > 0 } skPrefix)
        {
            // Same reasoning as the pk prefix above: unbounded beats nothing only for the attacker.
            if (!TextPrefix.IsWellFormed(skPrefix)) return [];
            Bind("sk >= @f_skp", "@f_skp", skPrefix);
            if (UpperBound(skPrefix) is { } hi) Bind("sk < @f_skph", "@f_skph", hi);
        }
        if (filter.SkAfter is not null) Bind("sk > @f_ska", "@f_ska", filter.SkAfter);
        if (filter.SkAtMost is not null) Bind("sk <= @f_skm", "@f_skm", filter.SkAtMost);
        if (filter.SkBefore is not null) Bind("sk < @f_skb", "@f_skb", filter.SkBefore);

        if (filter.AttrEquals is not null)
        {
            for (var i = 0; i < filter.AttrEquals.Count; i++)
            {
                var (attr, value) = (filter.AttrEquals[i].Key, filter.AttrEquals[i].Value);
                Bind($"{source.Dialect.AttrExpression(attr)} = @f_a{i}", $"@f_a{i}", value);
            }
        }

        if (after is { } cursor)
        {
            // Row-value comparison keeps the resume a single index seek on (pk, sk).
            predicates.Add("(pk, sk) > (@f_cpk, @f_csk)");
            parameters.Add(("@f_cpk", cursor.Pk));
            parameters.Add(("@f_csk", cursor.Sk));
        }

        if (predicates.Count > 0) sql.Append(" WHERE ").AppendJoin(" AND ", predicates);
        sql.Append(" ORDER BY pk, sk LIMIT @f_limit");

        await using var connection = await source.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql.ToString();
        foreach (var (parameterName, value) in parameters) Add(cmd, parameterName, value);
        Add(cmd, "@f_limit", limit);

        var rows = new List<SqlRow>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            rows.Add(ReadRow(reader, filter.IncludeData, filter.EmptyUnreadableAttrs));
        return rows;
    }

    /// <summary>
    /// Exclusive upper bound for a prefix range: the prefix with its final Unicode scalar
    /// incremented, so "AB" bounds to "AC" and the scan stays a range seek instead of a LIKE.
    /// </summary>
    /// <remarks>
    /// Computed over runes rather than UTF-16 code units, which got two things wrong. A prefix
    /// ending in U+FFFF returned null, and the caller then simply omitted the upper-bound predicate —
    /// silently turning a bounded prefix seek into an open-ended <c>pk &gt;= @prefix</c> scan over the
    /// rest of the table, reachable from a caller-supplied search term. And incrementing a bare code
    /// unit is not surrogate-aware: a prefix sliced mid-pair (any name containing an emoji or a
    /// non-BMP character) or an increment landing on U+D800 produced a lone surrogate, whose UTF-8
    /// encoding is undefined for the driver — either a replacement character that corrupts the index
    /// key so the row can never be found again, or an encoding exception surfacing as a 500.
    /// <para>
    /// Returns null only at U+10FFFF, the genuine top of the space. The caller still drops the
    /// predicate there, which is correct: nothing sorts above it.
    /// </para>
    /// </remarks>
    internal static string? UpperBound(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return null;

        // Walk back over a trailing low surrogate so the last rune is read whole.
        var lastRuneStart = prefix.Length - 1;
        if (char.IsLowSurrogate(prefix[lastRuneStart]) && lastRuneStart > 0 &&
            char.IsHighSurrogate(prefix[lastRuneStart - 1]))
        {
            lastRuneStart--;
        }

        if (!Rune.TryGetRuneAt(prefix, lastRuneStart, out var last))
        {
            // An unpaired surrogate: not a scalar value, so there is no successor to compute and the
            // string should never have reached a key column. Returning null here is safe only because
            // FetchAsync refuses an ill-formed prefix outright — when it merely dropped the predicate,
            // this branch was the open-ended-scan trigger with a different spelling.
            return null;
        }

        var next = last.Value + 1;

        // D800–DFFF are not scalar values; the next representable one is E000.
        if (next is >= 0xD800 and <= 0xDFFF) next = 0xE000;

        if (next > 0x10FFFF) return null;

        return string.Concat(prefix.AsSpan(0, lastRuneStart), new Rune(next).ToString());
    }

    private static string Columns(bool includeData)
        => includeData ? "pk, sk, data, attrs, version, expires_at" : "pk, sk, attrs, version, expires_at";

    private static SqlRow ReadRow(DbDataReader reader, bool includeData, bool emptyUnreadableAttrs = false)
    {
        var i = 0;
        var pk = reader.GetString(i++);
        var sk = reader.GetString(i++);
        string? data = null;
        if (includeData)
        {
            data = reader.IsDBNull(i) ? null : reader.GetString(i);
            i++;
        }
        Dictionary<string, string> attrs;
        try { attrs = DeserializeAttrs(reader.IsDBNull(i) ? null : reader.GetString(i)); }
        catch (JsonException) when (emptyUnreadableAttrs) { attrs = []; }
        i++;
        var version = reader.GetInt64(i++);
        var expires = reader.IsDBNull(i) ? null : reader.GetString(i);

        return new SqlRow(pk, sk)
        {
            Data = data,
            Attrs = attrs,
            Version = version,
            ExpiresAt = expires is null ? null : DateTimeOffset.Parse(expires, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind),
        };
    }

    private void BindRow(DbCommand cmd, SqlRow row)
    {
        Add(cmd, "@pk", row.Pk);
        Add(cmd, "@sk", row.Sk);
        Add(cmd, "@data", (object?)row.Data ?? DBNull.Value);
        Add(cmd, "@attrs", SerializeAttrs(row.Attrs));
        Add(cmd, "@expires", row.ExpiresAt is { } e ? SqlAttrs.Iso(e) : DBNull.Value);
    }

    private static string SerializeAttrs(Dictionary<string, string> attrs)
        => JsonSerializer.Serialize(attrs, SqlJsonContext.Default.DictionaryStringString);

    private static Dictionary<string, string> DeserializeAttrs(string? json)
        => string.IsNullOrEmpty(json)
            ? []
            : JsonSerializer.Deserialize(json, SqlJsonContext.Default.DictionaryStringString) ?? [];

    private static void Add(DbCommand cmd, string parameterName, object value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = parameterName;
        parameter.Value = value;
        cmd.Parameters.Add(parameter);
    }

    // ── continuation tokens ──────────────────────────────────────────────────────

    /// <summary>
    /// Encodes the resume cursor. Length-prefixed, because the key columns are not constrained to exclude
    /// any particular character.
    /// </summary>
    /// <remarks>
    /// This was <c>$"{pk} {sk}"</c> split back on the first space, which is lossy the moment a partition key
    /// contains one: pk=<c>"u1 x"</c>, sk=<c>"profile"</c> encoded to <c>"u1 x profile"</c> and decoded to
    /// <c>("u1", "x profile")</c>. <c>FetchAsync</c> then binds <c>(pk, sk) &gt; ('u1', 'x profile')</c>,
    /// which the offending row STILL satisfies because <c>'u1 x' &gt; 'u1'</c> — so the cursor never
    /// advances past it. When such a row lands on a page boundary, and therefore becomes the token, every
    /// subsequent call returns the identical page and the identical token: user paging never terminates.
    /// <para>
    /// The sibling backends do not have this. Azure uses the SDK's opaque token and AWS JSON-encodes the key
    /// dictionary; a delimiter chosen for readability was the only difference.
    /// </para>
    /// </remarks>
    private static string EncodeToken(string pk, string sk)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{pk.Length}:{pk}{sk}"));

    private static (string Pk, string Sk)? DecodeToken(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(token));

            var colon = decoded.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0) return null;

            if (!int.TryParse(decoded[..colon], out var pkLength) || pkLength < 0) return null;

            var body = decoded[(colon + 1)..];
            if (pkLength > body.Length) return null;

            return (body[..pkLength], body[pkLength..]);
        }
        catch (FormatException)
        {
            return null; // malformed token → restart from the beginning, same as the other backends
        }
    }
}
