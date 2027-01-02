using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Data.Tables;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Logging;
using Authagonal.Core.Services;
using Authagonal.AzureProvider.Entities;

namespace Authagonal.AzureProvider.Stores;

// Phase B2 (sandbox env isolation): every PartitionKey value passed to
// GetEntity/UpsertEntity/DeleteEntity/QueryAsync filter and every entity
// PartitionKey assignment must be wrapped with _partitioner.PK(...).
// Live is a no-op; sandbox envs prefix with "{env}|".
public sealed class TableUserStore(
    TableClient usersTable,
    TableClient userEmailsTable,
    TableClient userLoginsTable,
    TableClient userExternalIdsTable,
    TableClient? userFirstNamesTable,
    TableClient? userLastNamesTable,
    EnvPartitioner partitioner,
    IChangeWriter? tombstoneWriter = null,
    IFieldCipher? fieldCipher = null,
    IIndexTokenizer? indexTokenizer = null,
    TableClient? userEmailDomainsTable = null,
    TableClient? userEmailLocalPrefixesTable = null,
    TableClient? userRolesTable = null,
    TableClient? userOrganizationsTable = null) : IUserStore
{
    private readonly EnvPartitioner _partitioner = partitioner; // Phase B2 will wrap PartitionKeys with _partitioner.PK

    /// <summary>Where a row the login migration had to leave behind is reported.</summary>
    public ILogger? Logger { get; init; }

    /// <summary>
    /// How many times a full-document write retries a row that keeps moving under it.
    /// </summary>
    /// <remarks>
    /// Generous on purpose. Every attempt costs a read, a decrypt and an encrypt, and the writer it
    /// loses to is usually a login stamp — which an attacker in the reported password-reset race is
    /// free to generate in a tight loop. Giving up too early would hand them a way to fail an
    /// administrative write instead of merely reverting it, which is not an improvement. Each pass
    /// re-checks the caller's revision, so a long budget never lets a genuinely stale write through.
    /// </remarks>
    private const int ContendedWriteAttempts = 25;
    // Name-index tables are optional. When null (Storage:NameIndexesEnabled=false),
    // CreateAsync/UpdateAsync/DeleteAsync skip the index writes entirely and
    // SearchAsync degrades from "email + name prefix" to "email prefix only".
    // Index rows are partitioned by the (tokenized) search key — one PK per name
    // prefix, per email-local prefix, and per email domain (further bucketed by
    // userId) — so writes spread across partitions rather than one hot "all". The
    // cost is write fan-out: one row per prefix of each indexed field.

    // At-rest PII encryption (opt-in). When null, values are stored plaintext (single-tenant /
    // unconfigured hosts, and every existing deployment). When supplied (Cloud, per-tenant enc-{prefix}
    // key), the PII fields are encrypted at the entity level: on write AFTER FromModel(), on read BEFORE
    // ToModel() — CustomAttributesJson must be plaintext before ToModel() deserializes it. Email and names
    // are encrypted too (so the profile row itself leaks nothing); the blind INDEXES keep them searchable.
    // Anything that reads an entity's email/name for index-key computation (Update/Delete) must decrypt
    // it first — the model's plaintext values drive index keys, never the stored ciphertext.
    private readonly IFieldCipher _cipher = fieldCipher ?? NullFieldCipher.Instance;

    // What the custom attributes may take, as JSON, under a field cipher. A property holds 32,768 characters and
    // what is stored is the ciphertext: a cipher that answers in base64 fits about 24,500 characters in that.
    private const int RoomUnderACipher = 24_000;

    // Blind-index tokenization (opt-in). When null, index rows stay keyed on plaintext (current behavior).
    // When supplied (Cloud, per-tenant idx-{prefix} HMAC key), lookup-index PartitionKeys become HMAC
    // tokens so a dump exposes no addresses/ids. _tokenizer is passthrough when off, so the WRITE path is
    // uniform; _indexTokenized gates the migration-window read fallback (tokenized miss → legacy plaintext).
    private readonly IIndexTokenizer _tokenizer = indexTokenizer ?? NullIndexTokenizer.Instance;
    private readonly bool _indexTokenized = indexTokenizer is not null;

    // Latches true once the organization index is known to cover the whole user table. Only ever
    // false→true (the marker is never removed), so caching the positive cannot go stale; the negative
    // is deliberately not cached, or a store built before the backfill would never notice it ran.
    private volatile bool _organizationIndexComplete;

    // Collects every blind-index token one store operation needs (the email lookup key, domain key, and
    // the name / email-local-part prefix sets) and computes them in a single TokenizeBatchAsync call —
    // one Vault HMAC round-trip in Cloud — instead of one call per index. This batches token COMPUTATION
    // only: callers keep their existing table write/delete ordering, so the write-before-delete
    // guarantees are untouched. Usage: Add/AddRange everything up front, await RunAsync once, then read
    // tokens through the returned accessors.
    private sealed class TokenBatch(IIndexTokenizer tokenizer)
    {
        private readonly List<string> _values = [];
        private IReadOnlyList<string>? _tokens;

        public Func<string> Add(string value)
        {
            var i = _values.Count;
            _values.Add(value);
            return () => _tokens![i];
        }

        public Func<IReadOnlyList<string>> AddRange(IReadOnlyList<string> values)
        {
            var start = _values.Count;
            var count = values.Count;
            _values.AddRange(values);
            return () =>
            {
                var slice = new string[count];
                for (var i = 0; i < count; i++) slice[i] = _tokens![start + i];
                return slice;
            };
        }

        public async Task RunAsync(CancellationToken ct)
            => _tokens = _values.Count == 0 ? [] : await tokenizer.TokenizeBatchAsync(_values, ct);
    }

    // Reserve the local-part prefix tokens for an email's local-prefix index write/delete; null when the
    // index doesn't apply (table off, tokenization off, or no local part).
    private Func<IReadOnlyList<string>>? ReserveLocalPrefixTokens(TokenBatch batch, string? normalizedEmail)
    {
        if (userEmailLocalPrefixesTable is null || !_indexTokenized) return null;
        var local = LocalPartOf(normalizedEmail);
        return local is null ? null : batch.AddRange(NamePrefixesOf(local));
    }

    // A rename that keeps the start of a name shares prefix rows with the old one. Those were just
    // written for the new name, so they are not the old name's to remove.
    private static IReadOnlyList<string>? Without(IReadOnlyList<string>? old, IReadOnlyList<string>? kept)
        => old is null || kept is null ? old : old.Except(kept, StringComparer.Ordinal).ToList();

    // Reserve the prefix tokens for a name index write/delete; null when tokens aren't needed (no table,
    // no name, or tokenization off — the legacy scheme derives its keys from the plaintext name).
    private Func<IReadOnlyList<string>>? ReserveNameTokens(TokenBatch batch, TableClient? table, string? normalizedName)
        => table is not null && normalizedName is not null && _indexTokenized
            ? batch.AddRange(NamePrefixesOf(normalizedName))
            : null;

    // Change-log capture for incremental backups: the upsert-side mirror of the tombstone (delete) writes,
    // for the backed-up Users-family tables (Users, UserEmails, UserFirstNames, UserLastNames, UserLogins,
    // UserExternalIds). No-op when no writer is wired. Login-state-only updates (RecordSuccessful/
    // FailedLoginAsync) are deliberately NOT logged: they are the hot path and carry low-value fields
    // (LastLoginAt, lockout counters), so their backup recency rides on the periodic full-scan backstop.
    private Task LogUpsertAsync(string changeTable, string pk, string rk, CancellationToken ct)
        => tombstoneWriter?.WriteUpsertAsync(changeTable, pk, rk, ct) ?? Task.CompletedTask;

    private Task LogUpsertBatchAsync(string changeTable, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct)
        => tombstoneWriter?.WriteUpsertBatchAsync(changeTable, keys, ct) ?? Task.CompletedTask;

    private static string? Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return name.Trim().ToUpperInvariant();
    }

    // Env-wrapped PartitionKey for the email lookup index: HMAC token when tokenization is on, else the
    // plaintext normalized email (identical to the historical key). Tokenize BEFORE the env prefix so the
    // sandbox partitioner still isolates envs.
    private async Task<string> EmailIndexPkAsync(string normalizedEmail, CancellationToken ct)
        => _partitioner.PK(TableKey.Encode(await _tokenizer.TokenizeAsync(normalizedEmail, ct)));

    private async Task<string?> TryGetEmailIndexUserIdAsync(string pk, CancellationToken ct)
    {
        try
        {
            var e = await userEmailsTable.GetEntityAsync<UserEmailEntity>(pk, UserEmailEntity.LookupRowKey, cancellationToken: ct);
            return e.Value.UserId;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    // ── Rows under an earlier version's key (see TableKey.EarlierKey) ──

    private string? EarlierPk(string value)
        => TableKey.EarlierKey(value) is { } key ? _partitioner.PK(key) : null;

    private async Task<AuthUser?> FindByEarlierEmailKeyAsync(string normalizedEmail, CancellationToken ct)
    {
        if (EarlierPk(normalizedEmail) is not { } pk) return null;
        if (await TryGetEmailIndexUserIdAsync(pk, ct) is not { } userId) return null;
        var user = await GetAsync(userId, ct);
        return string.Equals(user?.NormalizedEmail, normalizedEmail, StringComparison.Ordinal) ? user : null;
    }

    private async Task<AuthUser?> FindByEarlierExternalIdKeyAsync(string clientId, string externalId, CancellationToken ct)
    {
        if (EarlierPk($"{clientId}|{externalId}") is not { } pk) return null;
        if (await TryGetExternalIdUserIdAsync(pk, ct) is not { } userId) return null;
        var user = await GetAsync(userId, ct);
        return string.Equals(user?.ExternalId, externalId, StringComparison.Ordinal) ? user : null;
    }

    private async Task RefuseIfHeldUnderEarlierEmailKeyAsync(string normalizedEmail, string userId, CancellationToken ct)
    {
        var holder = await FindByEarlierEmailKeyAsync(normalizedEmail, ct);
        if (holder is not null && !string.Equals(holder.Id, userId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The email address is already registered to a different user.");
    }

    // Removes the earlier row for an address while it names this user. Not when that key is where the address
    // the user carries now is keyed, which the two can share.
    private async Task TryDeleteEarlierEmailIndexAsync(string normalizedEmail, string userId, CancellationToken ct)
    {
        if (EarlierPk(normalizedEmail) is not { } pk) return;
        var current = (await GetAsync(userId, ct))?.NormalizedEmail;
        if (current is not null && !string.Equals(current, normalizedEmail, StringComparison.Ordinal)
            && string.Equals(pk, _partitioner.PK(TableKey.Encode(current)), StringComparison.Ordinal))
            return;
        await TryDeleteOwnedEmailRowAsync(pk, userId, ct);
    }

    private async Task TryDeleteEarlierExternalIdAsync(string userId, string clientId, string externalId, CancellationToken ct)
    {
        if (EarlierPk($"{clientId}|{externalId}") is not { } pk) return;
        var current = (await GetAsync(userId, ct))?.ExternalId;
        if (current is not null && !string.Equals(current, externalId, StringComparison.Ordinal)
            && string.Equals(pk, _partitioner.PK(TableKey.Encode($"{clientId}|{current}")), StringComparison.Ordinal))
            return;
        await TryDeleteExternalIdAsync(pk, userId, ct);
    }

    // Delete a normalized email's lookup row (its token precomputed by the caller's TokenBatch). Removes
    // the tokenized key and, while tokenization is on, also the legacy plaintext key (a row written before
    // backfill), so an email change/delete can't orphan either. A row under an earlier version's key goes too.
    // Drops an address the user has moved off. Another account can hold it by now, if this user was deleted
    // part-way through the update, and its row is left to it.
    private async Task DeleteEmailIndexAsync(string normalizedEmail, string emailToken, string ownerUserId, CancellationToken ct)
    {
        await TryDeleteEarlierEmailIndexAsync(normalizedEmail, ownerUserId, ct);
        var tokenPk = _partitioner.PK(emailToken);
        await DeleteOldEmailRowAsync(tokenPk, ownerUserId, ct);
        if (_indexTokenized)
        {
            var plainPk = _partitioner.PK(normalizedEmail);
            if (!string.Equals(plainPk, tokenPk, StringComparison.Ordinal))
                await DeleteOldEmailRowAsync(plainPk, ownerUserId, ct);
        }
    }

    // Tombstone first, as for any delete an update makes, and If-Match.
    private async Task DeleteOldEmailRowAsync(string pk, string ownerUserId, CancellationToken ct)
    {
        pk = TableKey.Encode(pk);
        try
        {
            var existing = (await userEmailsTable.GetEntityAsync<UserEmailEntity>(
                pk, UserEmailEntity.LookupRowKey, cancellationToken: ct)).Value;
            if (!string.IsNullOrEmpty(existing.UserId) && !string.Equals(existing.UserId, ownerUserId, StringComparison.Ordinal))
                return;

            if (tombstoneWriter is not null)
                await tombstoneWriter.WriteAsync("UserEmails", pk, UserEmailEntity.LookupRowKey, ct);
            await userEmailsTable.DeleteEntityAsync(pk, UserEmailEntity.LookupRowKey, existing.ETag, ct);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412) { }
    }

    private async Task TryDeleteEmailIndexAsync(string pk, CancellationToken ct)
    {
        pk = TableKey.Encode(pk);
        if (tombstoneWriter is not null)
            await tombstoneWriter.WriteAsync("UserEmails", pk, UserEmailEntity.LookupRowKey, ct);
        try
        {
            await userEmailsTable.DeleteEntityAsync(pk, UserEmailEntity.LookupRowKey, cancellationToken: ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { }
    }

    // As TryDeleteExternalIdAsync below: only while the row still names this user (or nobody), and If-Match,
    // so an address another account has claimed in the meantime is left to it.
    private async Task TryDeleteOwnedEmailIndexAsync(string pk, string ownerUserId, CancellationToken ct)
    {
        pk = TableKey.Encode(pk);
        try
        {
            var existing = (await userEmailsTable.GetEntityAsync<UserEmailEntity>(
                pk, UserEmailEntity.LookupRowKey, cancellationToken: ct)).Value;
            if (!string.IsNullOrEmpty(existing.UserId) && !string.Equals(existing.UserId, ownerUserId, StringComparison.Ordinal))
                return;

            await userEmailsTable.DeleteEntityAsync(pk, UserEmailEntity.LookupRowKey, existing.ETag, ct);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            return;
        }

        if (tombstoneWriter is not null)
            await tombstoneWriter.WriteAsync("UserEmails", pk, UserEmailEntity.LookupRowKey, ct);
    }

    // externalId lookup index — same shape as email: tokenize the "{clientId}|{externalId}" composite so
    // the key exposes no external identifier, with a migration-window plaintext fallback on read.
    private async Task<string> ExternalIdIndexPkAsync(string clientId, string externalId, CancellationToken ct)
        => _partitioner.PK(TableKey.Encode(await _tokenizer.TokenizeAsync($"{clientId}|{externalId}", ct)));

    private async Task<string?> TryGetExternalIdUserIdAsync(string pk, CancellationToken ct)
    {
        try
        {
            var e = await userExternalIdsTable.GetEntityAsync<UserExternalIdEntity>(pk, UserExternalIdEntity.LookupRowKey, cancellationToken: ct);
            return e.Value.UserId;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    // Removes the lookup row only when it still names <paramref name="ownerUserId"/>. It used to delete
    // by key alone, so once an externalId had been repointed at another user, the ORIGINAL holder's next
    // externalId change deleted the row that now belonged to the new one — and the connector's
    // deprovisioning lookup for that user then returned nothing, silently, forever.
    //
    // Note the ordering is delete-then-tombstone here, the reverse of the unconditional deletes: a
    // tombstone written for a row we turn out not to own would delete a live index row on restore.
    private async Task TryDeleteExternalIdAsync(string pk, string ownerUserId, CancellationToken ct)
    {
        UserExternalIdEntity existing;
        try
        {
            existing = (await userExternalIdsTable.GetEntityAsync<UserExternalIdEntity>(
                pk, UserExternalIdEntity.LookupRowKey, cancellationToken: ct)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return;
        }

        if (!string.Equals(existing.UserId, ownerUserId, StringComparison.Ordinal)) return;

        try
        {
            // If-Match, so a repoint that lands between the read above and this delete wins rather than
            // being erased by a caller that no longer owns the row.
            await userExternalIdsTable.DeleteEntityAsync(pk, UserExternalIdEntity.LookupRowKey, existing.ETag, ct);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            return;
        }

        if (tombstoneWriter is not null)
            await tombstoneWriter.WriteAsync("UserExternalIds", pk, UserExternalIdEntity.LookupRowKey, ct);
    }

    // Email-domain index ("all users @X"). Optional (null table → feature off). PartitionKey = tokenized
    // domain, RowKey = userId. Unlike email/externalId this is a NEW index, so there are no pre-existing
    // plaintext rows to migrate — but if a tenant is enabled after some rows were written plaintext, the
    // search dual-reads and the backfill rewrites, same as the other indexes.
    private async Task<string> DomainIndexPkAsync(string domain, CancellationToken ct)
        => _partitioner.PK(TableKey.Encode(await _tokenizer.TokenizeAsync(domain, ct)));

    // A domain's members are bucketed across DomainBuckets partitions so a big single-domain tenant
    // (e.g. a 50k-user @acme.com import) doesn't funnel every index write into one partition and hit its
    // ~2000 ops/s cap. The read (SearchByEmailDomain) fans out over the buckets; it's bounded by
    // maxResults and rarely called, so the fan-out is cheap. Bucket = stable FNV-1a of the userId
    // (string.GetHashCode is NOT stable across processes, which would strand rows on delete).
    private const int DomainBuckets = 16;

    private static int DomainBucketOf(string userId)
    {
        uint h = 2166136261u;
        foreach (var ch in userId) { h ^= ch; h *= 16777619u; }
        return (int)(h % (uint)DomainBuckets);
    }

    private static string Bucketed(string basePk, string userId) => $"{basePk}-{DomainBucketOf(userId):x}";

    // Email local-part prefix index (tokenized only). Each prefix of the local part (before '@') is an
    // HMAC-token row, so "email starts with X" is an exact lookup over encrypted emails — same trick as
    // the name index. With tokenization off, email prefix search uses the ordered range scan on the exact
    // email index, so this index is neither written nor read.
    private static string? LocalPartOf(string? normalizedEmail)
    {
        if (string.IsNullOrEmpty(normalizedEmail)) return null;
        var at = normalizedEmail.IndexOf('@');
        var local = at > 0 ? normalizedEmail[..at] : normalizedEmail;
        return string.IsNullOrEmpty(local) ? null : local;
    }

    // Local-prefix index write/delete over tokens reserved via ReserveLocalPrefixTokens (whose null
    // result encodes the "table off / tokenization off / no local part" gates — callers skip on null).
    private async Task WriteEmailLocalPrefixIndexAsync(IReadOnlyList<string> tokens, string userId, CancellationToken ct)
    {
        var rk = TableKey.ForUserId(userId);
        await Task.WhenAll(tokens.Select(token =>
            userEmailLocalPrefixesTable!.UpsertEntityAsync(
                new TableEntity(_partitioner.PK(token), rk) { ["UserId"] = userId }, TableUpdateMode.Replace, ct)));
        await LogUpsertBatchAsync("UserEmailLocalPrefixes", tokens.Select(t => (_partitioner.PK(t), rk)), ct);
    }

    private async Task DeleteEmailLocalPrefixIndexAsync(IReadOnlyList<string> tokens, string userId, CancellationToken ct)
    {
        foreach (var token in tokens)
            await TryDeleteRowAsync(userEmailLocalPrefixesTable!, _partitioner.PK(token), TableKey.ForUserId(userId), "UserEmailLocalPrefixes", ct);
    }

    // pk is the env-wrapped token PartitionKey precomputed by SearchAsync's batch; null encodes every
    // "index not applicable" gate (table off, tokenization off, or lookup shorter than NamePrefixMin).
    private async Task<List<string>> SearchEmailLocalPrefixAsync(string? pk, int maxResults, CancellationToken ct)
    {
        if (pk is null) return [];
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var e in userEmailLocalPrefixesTable!.QueryAsync<UserEmailLocalPrefixEntity>(
            e => e.PartitionKey == pk, cancellationToken: ct).WithCancellation(ct))
        {
            if (seen.Add(e.UserId)) ids.Add(e.UserId);
            if (ids.Count >= maxResults) break;
        }
        return ids;
    }

    // Domain-index write/delete over a token reserved by the caller's TokenBatch (reserved only when the
    // domain table is on and the email has a domain — callers skip on a null reservation).
    private async Task WriteDomainIndexAsync(string domainToken, string userId, CancellationToken ct)
    {
        var pk = Bucketed(_partitioner.PK(TableKey.Encode(domainToken)), userId);
        var entity = new UserEmailDomainEntity { PartitionKey = pk, RowKey = TableKey.ForUserId(userId), UserId = userId };
        await userEmailDomainsTable!.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct);
        await LogUpsertAsync("UserEmailDomains", pk, entity.RowKey, ct);
    }

    private async Task DeleteDomainIndexAsync(string domain, string domainToken, string userId, CancellationToken ct)
    {
        var tokenPk = _partitioner.PK(TableKey.Encode(domainToken));
        await TryDeleteDomainAsync(Bucketed(tokenPk, userId), userId, ct); // current: bucketed
        await TryDeleteDomainAsync(tokenPk, userId, ct);                   // legacy: unbucketed (pre-bucketing rows)
        if (_indexTokenized)
        {
            var plainPk = _partitioner.PK(TableKey.Encode(domain));
            if (!string.Equals(plainPk, tokenPk, StringComparison.Ordinal))
            {
                await TryDeleteDomainAsync(Bucketed(plainPk, userId), userId, ct); // legacy: plaintext (pre-tokenization rows)
                await TryDeleteDomainAsync(plainPk, userId, ct);                   // legacy: plaintext, unbucketed
            }
        }
    }

    private async Task TryDeleteDomainAsync(string pk, string userId, CancellationToken ct)
    {
        var rk = TableKey.ForUserId(userId);
        if (tombstoneWriter is not null)
            await tombstoneWriter.WriteAsync("UserEmailDomains", pk, rk, ct);
        try
        {
            await userEmailDomainsTable!.DeleteEntityAsync(pk, rk, cancellationToken: ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { }
    }

    // ── Name prefix index (first/last) ──────────────────────────────────────────
    // A keyed HMAC destroys ordering, so the legacy scheme (2-char PartitionKey + RowKey range scan) can't
    // work once names are tokenized. Tokenized instead indexes each prefix of a name as its own token row
    // (PK = HMAC(prefix), RowKey = userId): "starts with p" becomes an exact-match lookup on HMAC(p). All of
    // a name's prefixes are HMAC'd in one batch. When tokenization is OFF the legacy scheme is used unchanged.
    // GetPartitionKey/MakeRowKey are identical between the first/last entities, so UserFirstNameEntity's serve
    // both tables. Legacy and tokenized rows never collide (different PartitionKey shape), so both coexist
    // during migration; search reads both.
    private const int NamePrefixMin = 2;   // == legacy UserFirstNameEntity.PartitionKeyLength — the min searchable length
    private const int NamePrefixMax = 16;

    /// <summary>
    /// Every indexed value writes exactly this many prefix rows, short ones included.
    /// </summary>
    /// <remarks>
    /// The count used to be (length - 1), capped — so a dump leaked the length of every name and email
    /// local-part without breaking a single token. Padding to a constant removes that channel; the
    /// extra rows are decoys that no query can produce and that a dump cannot tell from real ones.
    /// The cost is a fixed write fan-out per indexed field rather than one proportional to length.
    /// </remarks>
    private const int NamePrefixCount = NamePrefixMax - NamePrefixMin + 1;

    private static IReadOnlyList<string> PadToFixedCount(IReadOnlyList<string> prefixes, string value)
        => Authagonal.Core.Services.BlindIndexPadding.Pad(prefixes, value, NamePrefixCount);  // cap on indexed prefix length: bounds rows/name; a longer query matches the first 16 chars

    /// <remarks>
    /// Sliced on rune boundaries, not UTF-16 code units — see <see cref="TextPrefix"/>. A lone
    /// surrogate is not a legal Table Storage PartitionKey, so a first/last name holding any non-BMP
    /// character used to fail its index write outright here.
    /// </remarks>
    private static IReadOnlyList<string> NamePrefixesOf(string normalizedName)
    {
        var boundaries = TextPrefix.Boundaries(normalizedName);
        if (boundaries.Count < NamePrefixMin) return PadToFixedCount([normalizedName], normalizedName);
        var hi = Math.Min(boundaries.Count, NamePrefixMax);
        var prefixes = new List<string>(NamePrefixCount);
        for (var runes = NamePrefixMin; runes <= hi; runes++)
            prefixes.Add(normalizedName[..boundaries[runes - 1]]);
        return PadToFixedCount(prefixes, normalizedName);
    }

    // Name-index write over prefix tokens reserved via ReserveNameTokens: non-null exactly when
    // tokenization is on (a null token list selects the legacy plaintext scheme, matching the old
    // _indexTokenized branch, the reservation helper encodes that gate). changeTable names the logical
    // table ("UserFirstNames"/"UserLastNames") whose upserts are captured to the change-log.
    private async Task WriteNameIndexAsync(TableClient table, IReadOnlyList<string>? tokens, string changeTable, string normalizedName, string userId, CancellationToken ct)
    {
        if (tokens is not null)
        {
            // Up to ~15 prefix rows per name. The upserts are independent (distinct PartitionKeys, no
            // shared state), so fire them concurrently instead of one blocking round-trip each — this is
            // on every create/update and every backfilled user's reindex.
            var tokenRk = TableKey.ForUserId(userId);
            await Task.WhenAll(tokens.Select(token =>
                table.UpsertEntityAsync(new TableEntity(_partitioner.PK(token), tokenRk) { ["UserId"] = userId }, TableUpdateMode.Replace, ct)));
            await LogUpsertBatchAsync(changeTable, tokens.Select(t => (_partitioner.PK(t), tokenRk)), ct);
            return;
        }
        var pk = _partitioner.PK(UserFirstNameEntity.GetPartitionKey(normalizedName));
        var rk = UserFirstNameEntity.MakeRowKey(normalizedName, userId);
        await table.UpsertEntityAsync(new TableEntity(pk, rk) { ["UserId"] = userId }, TableUpdateMode.Replace, ct);
        await LogUpsertAsync(changeTable, pk, rk, ct);
    }

    // keptName is the name the account holds now: two long names can be cut to one row key, and that row is
    // then the kept name's.
    private async Task DeleteNameIndexAsync(TableClient table, IReadOnlyList<string>? tokens, string normalizedName, string userId, string tombstoneTable, CancellationToken ct, string? keptName = null)
    {
        if (tokens is not null)
        {
            foreach (var token in tokens)
                await TryDeleteRowAsync(table, _partitioner.PK(token), TableKey.ForUserId(userId), tombstoneTable, ct);
            // Migration window: also remove any legacy row for this name (single, old-scheme row).
        }
        var legacyPk = _partitioner.PK(UserFirstNameEntity.GetPartitionKey(normalizedName));
        var rk = UserFirstNameEntity.MakeRowKey(normalizedName, userId);
        if (keptName is not null && string.Equals(rk, UserFirstNameEntity.MakeRowKey(keptName, userId), StringComparison.Ordinal))
            return;
        await TryDeleteRowAsync(table, legacyPk, rk, tombstoneTable, ct);
    }

    /// <summary>
    /// Bring the role membership index in line with <paramref name="roles"/> for one user.
    /// </summary>
    /// <remarks>
    /// Writes before deleting, like every other index here: a throw between the two must never leave a
    /// role looking empty when its members still hold it. Callers pass the roles the user had before
    /// (null on create) so the diff only touches what actually changed — granting one role does not
    /// rewrite the rows for the five the person already had.
    /// </remarks>
    private async Task SyncRoleIndexAsync(
        IReadOnlyList<string>? previousRoles, IReadOnlyList<string>? roles, string userId, CancellationToken ct)
    {
        if (userRolesTable is null) return;

        var wanted = new HashSet<string>(roles ?? [], StringComparer.OrdinalIgnoreCase);
        var had = new HashSet<string>(previousRoles ?? [], StringComparer.OrdinalIgnoreCase);

        foreach (var role in roles ?? [])
        {
            if (had.Contains(role)) continue;
            await WriteRoleIndexAsync(role, userId, ct);
        }

        foreach (var role in previousRoles ?? [])
        {
            if (wanted.Contains(role)) continue;
            await DeleteRoleIndexAsync(role, userId, ct);
        }
    }

    private async Task WriteRoleIndexAsync(string role, string userId, CancellationToken ct)
    {
        if (userRolesTable is null || string.IsNullOrWhiteSpace(role)) return;

        var entity = UserRoleEntity.Create(role, userId);
        entity.PartitionKey = _partitioner.PK(entity.PartitionKey);
        await userRolesTable.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct);
        await LogUpsertAsync("UserRoles", entity.PartitionKey, entity.RowKey, ct);
    }

    private Task DeleteRoleIndexAsync(string role, string userId, CancellationToken ct)
    {
        if (userRolesTable is null || string.IsNullOrWhiteSpace(role)) return Task.CompletedTask;

        return TryDeleteRowAsync(
            userRolesTable, _partitioner.PK(UserRoleEntity.Normalize(role)), TableKey.ForUserId(userId), "UserRoles", ct);
    }

    /// <summary>
    /// Move a user's organization-membership row from <paramref name="previous"/> to
    /// <paramref name="current"/>. Both may be null (no organization); a no-op when they match.
    /// </summary>
    /// <remarks>
    /// Write-before-delete, for the same reason every other index here is: a throw between the two
    /// calls must leave the user listed under one organization or both, never neither. Old and new
    /// hash to different partitions, so the write cannot collide with the row about to be dropped.
    /// </remarks>
    private async Task SyncOrganizationIndexAsync(
        string? previous, string? current, string userId, CancellationToken ct)
    {
        if (userOrganizationsTable is null) return;

        var from = string.IsNullOrWhiteSpace(previous) ? null : previous;
        var to = string.IsNullOrWhiteSpace(current) ? null : current;
        if (string.Equals(from, to, StringComparison.Ordinal)) return;

        if (to is not null) await WriteOrganizationIndexAsync(to, userId, ct);
        if (from is not null) await DeleteOrganizationIndexAsync(from, userId, ct);
    }

    private async Task WriteOrganizationIndexAsync(string organizationId, string userId, CancellationToken ct)
    {
        if (userOrganizationsTable is null || string.IsNullOrWhiteSpace(organizationId)) return;

        var entity = UserOrganizationEntity.Create(organizationId, userId);
        entity.PartitionKey = _partitioner.PK(entity.PartitionKey);
        await userOrganizationsTable.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct);
        await LogUpsertAsync("UserOrganizations", entity.PartitionKey, entity.RowKey, ct);
    }

    private Task DeleteOrganizationIndexAsync(string organizationId, string userId, CancellationToken ct)
    {
        if (userOrganizationsTable is null || string.IsNullOrWhiteSpace(organizationId)) return Task.CompletedTask;

        return TryDeleteRowAsync(
            userOrganizationsTable, _partitioner.PK(UserOrganizationEntity.KeyFor(organizationId)),
            TableKey.ForUserId(userId), "UserOrganizations", ct);
    }

    private async Task TryDeleteRowAsync(TableClient table, string pk, string rk, string tombstoneTable, CancellationToken ct)
    {
        if (tombstoneWriter is not null)
            await tombstoneWriter.WriteAsync(tombstoneTable, pk, rk, ct);
        try
        {
            await table.DeleteEntityAsync(pk, rk, cancellationToken: ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { }
    }

    // Collect userIds whose name (in the given first/last table) starts with `prefix`. Off: legacy range
    // scan. Tokenized: exact-match on the prefix token (capped at NamePrefixMax), plus the legacy range scan
    // for migration-window rows not yet backfilled. Queries shorter than NamePrefixMin don't hit the index.
    // tokenPk is the env-wrapped prefix-token PartitionKey precomputed by SearchAsync's batch (null when
    // tokenization is off — the same set of inputs that gated the old _indexTokenized branch).
    private async Task<List<string>> SearchNameIndexAsync(TableClient? table, string? tokenPk, string prefix, string prefixEnd, int maxResults, CancellationToken ct)
    {
        if (table is null || TextPrefix.RuneCount(prefix) < NamePrefixMin) return [];

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        async Task CollectAsync(Azure.AsyncPageable<UserFirstNameEntity> query)
        {
            await foreach (var e in query.WithCancellation(ct))
            {
                if (seen.Add(e.UserId)) ids.Add(e.UserId);
                if (ids.Count >= maxResults) break;
            }
        }

        if (tokenPk is not null)
        {
            await CollectAsync(table.QueryAsync<UserFirstNameEntity>(e => e.PartitionKey == tokenPk, cancellationToken: ct));
            if (ids.Count >= maxResults) return ids;
        }

        var legacyPk = _partitioner.PK(UserFirstNameEntity.GetPartitionKey(prefix));
        var wholeKey = TableKey.Encode(prefix);
        var rowLo = TableKey.EncodeWithin(prefix, LongNameQuery);
        // A query longer than this can also be longer than what a cut row key kept of a name, so the scan
        // takes its start only and each row is then held to the whole of it.
        var longQuery = rowLo.Length < wholeKey.Length;
        var rowHi = longQuery ? rowLo + "\uffff" : TableKey.Encode(prefixEnd);
        var rows = table.QueryAsync<UserFirstNameEntity>(
            e => e.PartitionKey == legacyPk && e.RowKey.CompareTo(rowLo) >= 0 && e.RowKey.CompareTo(rowHi) < 0,
            cancellationToken: ct);
        if (!longQuery)
        {
            await CollectAsync(rows);
            return ids;
        }

        await foreach (var row in rows.WithCancellation(ct))
        {
            if (ids.Count >= maxResults) break;
            if (await NameRowMatchesAsync(row, prefix, wholeKey, ct) && seen.Add(row.UserId)) ids.Add(row.UserId);
        }
        return ids;
    }

    private const int LongNameQuery = 64;

    private async Task<bool> NameRowMatchesAsync(UserFirstNameEntity row, string prefix, string wholeKey, CancellationToken ct)
    {
        var name = row.RowKey.AsSpan(0, Math.Max(0, row.RowKey.Length - TableKey.ForUserId(row.UserId).Length - 1));
        if (name.StartsWith(wholeKey, StringComparison.Ordinal)) return true;

        // Only a row cut to fit ends this close to the limit (a cut gives up less than one escaped character),
        // and what it left out is on the profile.
        if (row.RowKey.Length < TableKey.MaxLength - 4 || !wholeKey.AsSpan().StartsWith(name, StringComparison.Ordinal))
            return false;
        var user = await GetAsync(row.UserId, ct);
        return user is not null
            && (Normalize(user.FirstName)?.StartsWith(prefix, StringComparison.Ordinal) == true
                || Normalize(user.LastName)?.StartsWith(prefix, StringComparison.Ordinal) == true);
    }

    // "{}" is an empty attribute map and reveals nothing, so it stays plaintext — this also
    // spares a Vault round-trip on the common no-custom-attributes case.
    // A field is worth encrypting if it carries content — empty values and the "{}" attrs default pass
    // through untouched (and ResolveMany passes legacy plaintext through, so reads over un-migrated rows
    // still work).
    private static bool ShouldProtect(string? value)
        => !string.IsNullOrEmpty(value) && value != "{}" && value != "[]";

    // Encrypt the at-rest PII fields on a freshly-mapped entity, just before a table write. Email and
    // names are encrypted alongside phone/company/attrs; the blind indexes (keyed on the plaintext, via
    // the tokenizer) are what keep them findable. Email/NormalizedEmail are required (non-empty) so they
    // always encrypt; the `?? e.X` guards only the theoretical empty case.
    private async Task EncryptEntityAsync(UserEntity e, CancellationToken ct)
    {
        // Batch the fields that need protection into ONE Vault round-trip (vs 7 sequential). Fields that
        // don't need protecting (empty, or the "{}" attrs default) are left untouched, preserving the
        // exact per-field semantics of the old ProtectFieldAsync path.
        var fields = new[] { e.Email, e.NormalizedEmail, e.FirstName, e.LastName, e.Phone, e.CompanyName, e.CustomAttributesJson, e.PendingClaimJson, e.SecurityStamp, e.PendingPasswordHash, e.RolesJson };
        var idx = new List<int>(fields.Length);
        var toProtect = new List<string>(fields.Length);
        for (var i = 0; i < fields.Length; i++)
            if (ShouldProtect(fields[i])) { idx.Add(i); toProtect.Add(fields[i]!); }

        if (toProtect.Count > 0)
        {
            var ciphertexts = await _cipher.ProtectManyAsync(toProtect, ct);
            for (var j = 0; j < idx.Count; j++) fields[idx[j]] = ciphertexts[j];
        }

        e.Email = fields[0] ?? e.Email;
        e.NormalizedEmail = fields[1] ?? e.NormalizedEmail;
        e.FirstName = fields[2];
        e.LastName = fields[3];
        e.Phone = fields[4];
        e.CompanyName = fields[5];
        e.CustomAttributesJson = fields[6] ?? "{}";
        // PendingClaimJson serialises the SAME fields the columns above protect — first name, last
        // name and the caller-supplied custom attributes — staged for a not-yet-confirmed sign-up. It
        // was left out of the list, so a table dump exposed in cleartext exactly the PII the scheme
        // exists to hide, for every user mid-registration. The AWS and SQL stores do not have this gap
        // because they encrypt the whole serialized document, which is also why the shared
        // provider-parity tests could never have caught it.
        e.PendingClaimJson = fields[7];

        // SecurityStamp is not PII, and it is the most dangerous column on the row.
        //
        // The email-confirmation / passwordless-claim token is base64("{stamp}||{email}||{exp}[||pc=…]") and
        // carries NO MAC — the code comment at the confirm-email handler says the stamp is the only thing
        // authorising the state change. So read access to this table was enough to MINT one: set
        // EmailConfirmed on any account without ever holding the mailbox (the gate JIT federation and
        // `email_verified` rely on), and, for a passwordless SSO/SCIM account, complete a staged self-service
        // claim. PendingPasswordHash is the other half of that flow. IFieldCipher's whole threat model is an
        // adversary with read access to the store and not the Vault key — a leaked read-only role, a copied
        // backup, a snapshot, a support export — which is exactly the adversary this handed a forgery oracle.
        //
        // RolesJson is authorization state: disclosing it maps out who to target.
        //
        // ExternalId, OrganizationId and Locale stay in cleartext deliberately: the first two are query and
        // index keys (encrypting them would need blind indexes, as Email has), and Locale is a language tag.
        e.SecurityStamp = fields[8] ?? e.SecurityStamp;
        e.PendingPasswordHash = fields[9];
        e.RolesJson = fields[10] ?? "[]";
    }

    // Decrypt the at-rest PII fields on an entity read from the table, before ToModel() (or before its
    // email/name is used for index-key computation). One batch round-trip; empties/legacy plaintext pass
    // through untouched (ResolveManyAsync handles per-item passthrough).
    private async Task DecryptEntityAsync(UserEntity e, CancellationToken ct)
    {
        if (_cipher is not NullFieldCipher)
            e.CustomAttributesRoom = RoomUnderACipher;

        var fields = new[] { e.Email, e.NormalizedEmail, e.FirstName, e.LastName, e.Phone, e.CompanyName, e.CustomAttributesJson, e.PendingClaimJson, e.SecurityStamp, e.PendingPasswordHash, e.RolesJson };
        var idx = new List<int>(fields.Length);
        var toResolve = new List<string>(fields.Length);
        for (var i = 0; i < fields.Length; i++)
            if (!string.IsNullOrEmpty(fields[i])) { idx.Add(i); toResolve.Add(fields[i]!); }

        if (toResolve.Count > 0)
        {
            var resolved = await _cipher.ResolveManyAsync(toResolve, ct);
            for (var j = 0; j < idx.Count; j++) fields[idx[j]] = resolved[j];
        }

        e.Email = fields[0] ?? e.Email;
        e.NormalizedEmail = fields[1] ?? e.NormalizedEmail;
        e.FirstName = fields[2];
        e.LastName = fields[3];
        e.Phone = fields[4];
        e.CompanyName = fields[5];
        e.CustomAttributesJson = fields[6] ?? "{}";
        // PendingClaimJson serialises the SAME fields the columns above protect — first name, last
        // name and the caller-supplied custom attributes — staged for a not-yet-confirmed sign-up. It
        // was left out of the list, so a table dump exposed in cleartext exactly the PII the scheme
        // exists to hide, for every user mid-registration. The AWS and SQL stores do not have this gap
        // because they encrypt the whole serialized document, which is also why the shared
        // provider-parity tests could never have caught it.
        e.PendingClaimJson = fields[7];

        // See EncryptEntityAsync for why these three are on the list. Legacy plaintext passes through
        // untouched (ResolveManyAsync is per-item), so rows written before this keep working and are
        // re-written encrypted on their owner's next profile write.
        e.SecurityStamp = fields[8] ?? e.SecurityStamp;
        e.PendingPasswordHash = fields[9];
        e.RolesJson = fields[10] ?? "[]";
    }

    /// <summary>
    /// Stamp login state (lockout reset, last-login time, optional password rehash) WITHOUT touching the
    /// encrypted PII columns. The entity is read raw and written back with Replace, so the ciphertext
    /// fields round-trip verbatim — zero Vault round-trips, versus the ~14 (decrypt 7 + re-encrypt 7) a
    /// full <see cref="UpdateAsync"/> would spend just to write a timestamp on every login. Email/name are
    /// unchanged, so the blind indexes need no update either.
    /// </summary>
    /// <remarks>
    /// The write is ETag-conditional with retry, mirroring <see cref="RecordFailedLoginAsync"/>. It used to
    /// be an unconditional full-entity Replace, and "last-writer-wins is fine for login-state columns" was
    /// wrong: Replace writes back EVERY column that was read, so any administrative write landing between
    /// the read above and the write below was silently reverted — including <c>IsActive</c> (undoing a SCIM
    /// deprovision), <c>MfaEnabled</c> (undoing an enrolment, which login gates on), <c>RolesJson</c>
    /// (undoing a role revocation), <c>PasswordHash</c> and <c>SecurityStamp</c>. An attacker who keeps
    /// authenticating controls one side of that race, so it was not a narrow window.
    /// </remarks>
    public async Task RecordSuccessfulLoginAsync(string userId, string? rehashedPassword = null, CancellationToken ct = default)
    {
        var pk = _partitioner.PK(TableKey.ForUserId(userId));
        for (var attempt = 0; attempt < 5; attempt++)
        {
            UserEntity e;
            try
            {
                e = (await usersTable.GetEntityAsync<UserEntity>(
                    pk, UserEntity.ProfileRowKey, cancellationToken: ct)).Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return; // User deleted between auth and stamp — nothing to record.
            }

            var now = DateTimeOffset.UtcNow;
            e.AccessFailedCount = 0;
            e.LockoutEnd = null;
            e.LastLoginAt = now;
            e.UpdatedAt = now;
            if (rehashedPassword is not null) e.PasswordHash = rehashedPassword;

            try
            {
                // Replace (not Merge) so LockoutEnd is actually cleared rather than left in place, and
                // If-Match so a concurrent administrative write turns into a 412 we re-read instead of
                // overwriting.
                await usersTable.UpdateEntityAsync(e, e.ETag, TableUpdateMode.Replace, ct);
                return;
            }
            catch (RequestFailedException ex) when (ex.Status == 412)
            {
                // Lost the race — re-read the fresh entity and re-apply the login-state columns on top.
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return; // Deleted underneath us mid-retry.
            }
        }

        // Sustained contention. Dropping the stamp loses a LastLoginAt and defers a lockout-counter reset
        // to the next successful login; silently reverting an admin's write would be far worse.
    }

    /// <remarks>
    /// The ETag of the entity whose hash was compared guards the write, so a password changed or a user deleted
    /// in between refuses it, and the next pass sees why. An update of an existing row only.
    /// </remarks>
    public async Task RecordPasswordRehashAsync(
        string userId, string verifiedPasswordHash, string rehashedPassword, CancellationToken ct = default)
    {
        var pk = _partitioner.PK(TableKey.ForUserId(userId));
        for (var attempt = 0; attempt < 5; attempt++)
        {
            UserEntity e;
            try
            {
                e = (await usersTable.GetEntityAsync<UserEntity>(
                    pk, UserEntity.ProfileRowKey, cancellationToken: ct)).Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return;
            }

            if (!string.Equals(e.PasswordHash, verifiedPasswordHash, StringComparison.Ordinal)) return;
            e.PasswordHash = rehashedPassword;
            e.UpdatedAt = DateTimeOffset.UtcNow;

            try
            {
                await usersTable.UpdateEntityAsync(e, e.ETag, TableUpdateMode.Merge, ct);
                await LogUpsertAsync("Users", pk, UserEntity.ProfileRowKey, ct);
                return;
            }
            catch (RequestFailedException ex) when (ex.Status == 412)
            {
                // Lost the race: re-read and compare again.
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return;
            }
        }

        // Sustained contention. The old hash still verifies, so the next sign-in tries again.
    }

    public async Task<AuthUser?> GetAsync(string userId, CancellationToken ct = default)
    {
        try
        {
            var entity = (await usersTable.GetEntityAsync<UserEntity>(
                _partitioner.PK(TableKey.ForUserId(userId)), UserEntity.ProfileRowKey, cancellationToken: ct)).Value;
            await DecryptEntityAsync(entity, ct);
            var user = entity.ToModel(_partitioner);
            return user;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    // Each round of ETag conflicts lets one writer through, so a burst of concurrent failures on one account
    // needs as many attempts as there are writers in the worst case. The jittered wait spreads them out.
    private const int FailedLoginWriteAttempts = 50;

    public async Task<bool> RecordFailedLoginAsync(string userId, int maxAttempts, TimeSpan lockoutDuration, CancellationToken ct = default)
    {
        var pk = _partitioner.PK(TableKey.ForUserId(userId));
        for (var attempt = 0; attempt < FailedLoginWriteAttempts; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(Random.Shared.Next(Math.Min(250, 5 << Math.Min(attempt, 6))) + 1, ct);

            UserEntity entity;
            try
            {
                entity = (await usersTable.GetEntityAsync<UserEntity>(pk, UserEntity.ProfileRowKey, cancellationToken: ct)).Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return false;
            }

            entity.AccessFailedCount++;
            var locked = false;
            if (entity.LockoutEnabled && entity.AccessFailedCount >= maxAttempts)
            {
                entity.LockoutEnd = DateTimeOffset.UtcNow.Add(lockoutDuration);
                entity.AccessFailedCount = 0;
                locked = true;
            }
            entity.UpdatedAt = DateTimeOffset.UtcNow;

            try
            {
                // If-Match on the ETag: a concurrent failed login that wrote first yields 412 — re-read
                // and retry so no increment is lost (closes the parallel-attempts lockout bypass).
                await usersTable.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Merge, ct);
                return locked;
            }
            catch (RequestFailedException ex) when (ex.Status == 412)
            {
                // Lost the race — loop to re-read the fresh count and retry.
            }
        }

        throw new FailedLoginNotRecordedException(userId, FailedLoginWriteAttempts);
    }

    public async Task<AuthUser?> FindByEmailAsync(string email, CancellationToken ct = default)
    {
        var normalizedEmail = email.ToUpperInvariant();
        // Blind-index lookup: point-read the tokenized key; during migration fall back to the legacy
        // plaintext key for a row not yet backfilled (only meaningful while tokenization is on).
        var userId = await TryGetEmailIndexUserIdAsync(await EmailIndexPkAsync(normalizedEmail, ct), ct);
        if (userId is null && _indexTokenized)
            userId = await TryGetEmailIndexUserIdAsync(_partitioner.PK(TableKey.Encode(normalizedEmail)), ct);
        return userId is null ? await FindByEarlierEmailKeyAsync(normalizedEmail, ct) : await GetAsync(userId, ct);
    }

    public async Task CreateAsync(AuthUser user, CancellationToken ct = default)
    {
        var userEntity = UserEntity.FromModel(user);
        userEntity.PartitionKey = _partitioner.PK(userEntity.PartitionKey);
        await EncryptEntityAsync(userEntity, ct);

        await usersTable.AddEntityAsync(userEntity, ct);
        // Hand the caller the revision it now holds, so a create-then-update chain (registration, JIT
        // federation) writes guarded instead of falling back to an unguarded write.
        user.ConcurrencyToken = UserRevision.Of(user);

        // The profile row is durable from here. If a later write fails, take back every row written so
        // far: a profile without its indexes cannot be found by email, and an email row without its
        // profile keeps the address from ever being used again.
        var created = new CreatedRows();
        try
        {
            await LogUpsertAsync("Users", userEntity.PartitionKey, userEntity.RowKey, ct);
            await WriteProfileIndexesAsync(user.NormalizedEmail, Normalize(user.FirstName), Normalize(user.LastName), user.Id, dropLegacy: false, ct, created);
            foreach (var role in user.Roles ?? [])
                created.Secondary.Add(c => DeleteRoleIndexAsync(role, user.Id, c));
            await SyncRoleIndexAsync(previousRoles: null, user.Roles, user.Id, ct);
            if (user.OrganizationId is { } organizationId)
                created.Secondary.Add(c => DeleteOrganizationIndexAsync(organizationId, user.Id, c));
            await SyncOrganizationIndexAsync(previous: null, user.OrganizationId, user.Id, ct);
        }
        catch
        {
            await RemoveCreatedRowsAsync(created, userEntity.PartitionKey, userEntity.RowKey);
            throw;
        }
    }

    /// <summary>How to take back the index rows a create has written, or may have written part of.</summary>
    private sealed class CreatedRows
    {
        public Func<CancellationToken, Task>? Email;
        public bool EmailClaimed;
        public List<Func<CancellationToken, Task>> Secondary { get; } = [];
    }

    // Best effort throughout, and on no caller's token: the failure being undone is the one to surface,
    // and it may itself be a cancellation.
    private async Task RemoveCreatedRowsAsync(CreatedRows created, string profilePk, string profileRk)
    {
        var ct = CancellationToken.None;
        foreach (var remove in created.Secondary)
        {
            try { await remove(ct); }
            catch { }
        }

        if (created.Email is not null)
        {
            try { await created.Email(ct); }
            catch when (created.EmailClaimed)
            {
                // The row is there and would not go, so keep the profile: an address that resolves to an
                // account can be recovered by its owner, one that resolves to nothing cannot be used.
                return;
            }
            catch { }
        }

        // Each on its own: a profile left behind because its tombstone failed would refuse the retry.
        try
        {
            if (tombstoneWriter is not null)
                await tombstoneWriter.WriteAsync("Users", profilePk, profileRk, ct);
        }
        catch { }

        try { await usersTable.DeleteEntityAsync(profilePk, profileRk, cancellationToken: ct); }
        catch { }
    }

    // Removes an email lookup row, its key taken as it is stored, only while it still names this user.
    private async Task TryDeleteOwnedEmailRowAsync(string pk, string ownerUserId, CancellationToken ct)
    {
        UserEmailEntity existing;
        try
        {
            existing = (await userEmailsTable.GetEntityAsync<UserEmailEntity>(
                pk, UserEmailEntity.LookupRowKey, cancellationToken: ct)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return;
        }

        if (!string.Equals(existing.UserId, ownerUserId, StringComparison.Ordinal)) return;

        try
        {
            await userEmailsTable.DeleteEntityAsync(pk, UserEmailEntity.LookupRowKey, existing.ETag, ct);
        }
        catch (RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            return;
        }

        // After the delete, as for the external-id index: a tombstone for a row this create does not own
        // would remove a live one on restore. A failure here must not read as the row still being there.
        try
        {
            if (tombstoneWriter is not null)
                await tombstoneWriter.WriteAsync("UserEmails", pk, UserEmailEntity.LookupRowKey, ct);
        }
        catch { }
    }

    /// <summary>
    /// Write the current-scheme profile-derived index rows for a user — email lookup, email-domain, and
    /// first/last name prefixes. The single source of truth shared by <see cref="CreateAsync"/> and
    /// <see cref="ReindexUserAsync"/> (UpdateAsync stays bespoke — it diffs old vs new per field). Email is
    /// written before any legacy drop, so there's no lookup gap. When <paramref name="dropLegacy"/> is set
    /// (the reindex/backfill path), also removes the matching legacy plaintext-keyed rows once tokenization
    /// is on, so at "contract" no plaintext index rows remain.
    /// </summary>
    /// <summary>
    /// Writes the email→userId binding with an insert-if-absent, and accepts an existing row only when
    /// it already names this user.
    /// </summary>
    /// <remarks>
    /// This row is the authority for <see cref="FindByEmailAsync"/> — password login, password reset,
    /// SCIM matching and federated account linking all resolve an identity through it. Every write of
    /// it was an unconditional Replace, so it would happily repoint an existing binding at a different
    /// user; uniqueness rested entirely on callers doing a FindByEmailAsync first, which is a
    /// check-then-act with several round trips of gap. Two concurrent registrations for one address
    /// could therefore both pass their check and the second silently take ownership of the first's
    /// login identifier. The store already uses the atomic primitive next door — CreateAsync writes
    /// the profile row with AddEntityAsync — so this is the same guarantee, applied to the row that
    /// actually decides who you are.
    /// </remarks>
    private async Task ClaimEmailIndexAsync(string emailPk, string normalizedEmail, string userId, CancellationToken ct)
    {
        await RefuseIfHeldUnderEarlierEmailKeyAsync(normalizedEmail, userId, ct);

        // Callers pass the key as the address or its token reads; it is made storable here.
        emailPk = TableKey.Encode(emailPk);
        var entity = UserEmailEntity.Create(normalizedEmail, userId);
        entity.PartitionKey = emailPk;

        try
        {
            await userEmailsTable.AddEntityAsync(entity, ct);
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 409)
        {
            // Already bound. Re-registering the same user's own address is ordinary (a reindex, a
            // retried write, a no-op profile update) and must stay idempotent; a different user
            // holding it is the collision this exists to catch.
            var existing = await TryGetEmailIndexUserIdAsync(emailPk, ct).ConfigureAwait(false);
            if (existing is not null && !string.Equals(existing, userId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"The email address is already registered to a different user ({emailPk}).");

            // Same user, or a row with no usable UserId — rewrite so the binding is well-formed.
            await userEmailsTable.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct);
        }

        await LogUpsertAsync("UserEmails", emailPk, UserEmailEntity.LookupRowKey, ct);
    }

    /// <summary>
    /// The claim <see cref="CreateAsync"/> makes: as <see cref="ClaimEmailIndexAsync"/>, except that a
    /// row naming a user who has no profile is replaced, since no account can be reached through it.
    /// </summary>
    /// <remarks>
    /// The index row is read first and the profile second. A create writes its profile before it claims,
    /// so in that order a create in progress never reads as a missing user. The replacement applies only
    /// to the row as read; if it changed in between, the claim runs once more from the start.
    /// </remarks>
    private async Task ClaimEmailIndexForNewUserAsync(string emailPk, string normalizedEmail, string userId, CancellationToken ct)
    {
        await RefuseIfHeldUnderEarlierEmailKeyAsync(normalizedEmail, userId, ct);

        var storedPk = TableKey.Encode(emailPk);
        var entity = UserEmailEntity.Create(normalizedEmail, userId);
        entity.PartitionKey = storedPk;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await userEmailsTable.AddEntityAsync(entity, ct);
                await LogUpsertAsync("UserEmails", storedPk, UserEmailEntity.LookupRowKey, ct);
                return;
            }
            catch (RequestFailedException ex) when (ex.Status == 409) { }

            UserEmailEntity existing;
            try
            {
                existing = (await userEmailsTable.GetEntityAsync<UserEmailEntity>(
                    storedPk, UserEmailEntity.LookupRowKey, cancellationToken: ct)).Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                continue;
            }

            var owner = existing.UserId;
            var anotherUser = !string.IsNullOrEmpty(owner) && !string.Equals(owner, userId, StringComparison.Ordinal);
            if (anotherUser && (await usersTable.GetEntityIfExistsAsync<TableEntity>(
                    _partitioner.PK(TableKey.ForUserId(owner)), UserEntity.ProfileRowKey, select: ["PartitionKey"], cancellationToken: ct)).HasValue)
                break;

            try
            {
                await userEmailsTable.UpdateEntityAsync(entity, existing.ETag, TableUpdateMode.Replace, ct);
            }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412)
            {
                continue;
            }

            if (anotherUser)
                Logger?.LogInformation("Replaced an email index row whose user {MissingUserId} has no profile", owner);
            await LogUpsertAsync("UserEmails", storedPk, UserEmailEntity.LookupRowKey, ct);
            return;
        }

        throw new InvalidOperationException(
            $"The email address is already registered to a different user ({storedPk}).");
    }

    private async Task WriteProfileIndexesAsync(
        string normalizedEmail, string? normalizedFirst, string? normalizedLast, string userId, bool dropLegacy, CancellationToken ct,
        CreatedRows? created = null)
    {
        // Every index key this write needs, computed in ONE tokenizer round-trip.
        var batch = new TokenBatch(_tokenizer);
        var emailToken = batch.Add(normalizedEmail);
        var domain = userEmailDomainsTable is null ? null : UserEmailDomainEntity.DomainOf(normalizedEmail);
        var domainToken = domain is null ? null : batch.Add(domain);
        var localPrefixTokens = ReserveLocalPrefixTokens(batch, normalizedEmail);
        var firstTokens = ReserveNameTokens(batch, userFirstNamesTable, normalizedFirst);
        var lastTokens = ReserveNameTokens(batch, userLastNamesTable, normalizedLast);
        await batch.RunAsync(ct);

        // Email lookup — claimed, not overwritten. See ClaimEmailIndexAsync.
        var emailPk = _partitioner.PK(emailToken());
        // Each removal is noted before its write, so a write that only partly happened is covered too.
        if (created is not null)
            created.Email = c => TryDeleteOwnedEmailRowAsync(TableKey.Encode(emailPk), userId, c);
        if (created is null)
        {
            await ClaimEmailIndexAsync(emailPk, normalizedEmail, userId, ct);
        }
        else
        {
            await ClaimEmailIndexForNewUserAsync(emailPk, normalizedEmail, userId, ct);
            created.EmailClaimed = true;
        }
        if (dropLegacy && _indexTokenized)
        {
            var plainPk = _partitioner.PK(normalizedEmail);
            if (!string.Equals(plainPk, emailPk, StringComparison.Ordinal))
                await TryDeleteEmailIndexAsync(plainPk, ct);
            await TryDeleteEarlierEmailIndexAsync(normalizedEmail, userId, ct);
        }

        // Email-domain index + email local-part prefix index.
        if (domainToken is not null)
        {
            created?.Secondary.Add(c => DeleteDomainIndexAsync(domain!, domainToken(), userId, c));
            await WriteDomainIndexAsync(domainToken(), userId, ct);
            if (dropLegacy && _indexTokenized)
            {
                var plainDomPk = _partitioner.PK(TableKey.Encode(domain!));
                if (!string.Equals(plainDomPk, _partitioner.PK(TableKey.Encode(domainToken())), StringComparison.Ordinal))
                {
                    await TryDeleteDomainAsync(Bucketed(plainDomPk, userId), userId, ct);
                    await TryDeleteDomainAsync(plainDomPk, userId, ct);
                }
            }
        }
        if (localPrefixTokens is not null)
        {
            created?.Secondary.Add(c => DeleteEmailLocalPrefixIndexAsync(localPrefixTokens(), userId, c));
            await WriteEmailLocalPrefixIndexAsync(localPrefixTokens(), userId, ct);
        }

        // Name prefix indexes.
        if (normalizedFirst is not null && userFirstNamesTable is not null)
        {
            created?.Secondary.Add(c => DeleteNameIndexAsync(userFirstNamesTable, firstTokens?.Invoke(), normalizedFirst, userId, "UserFirstNames", c));
            await WriteNameIndexAsync(userFirstNamesTable, firstTokens?.Invoke(), "UserFirstNames", normalizedFirst, userId, ct);
            if (dropLegacy && _indexTokenized)
                await TryDeleteRowAsync(userFirstNamesTable, _partitioner.PK(UserFirstNameEntity.GetPartitionKey(normalizedFirst)), UserFirstNameEntity.MakeRowKey(normalizedFirst, userId), "UserFirstNames", ct);
        }
        if (normalizedLast is not null && userLastNamesTable is not null)
        {
            created?.Secondary.Add(c => DeleteNameIndexAsync(userLastNamesTable, lastTokens?.Invoke(), normalizedLast, userId, "UserLastNames", c));
            await WriteNameIndexAsync(userLastNamesTable, lastTokens?.Invoke(), "UserLastNames", normalizedLast, userId, ct);
            if (dropLegacy && _indexTokenized)
                await TryDeleteRowAsync(userLastNamesTable, _partitioner.PK(UserFirstNameEntity.GetPartitionKey(normalizedLast)), UserFirstNameEntity.MakeRowKey(normalizedLast, userId), "UserLastNames", ct);
        }
    }

    public async Task UpdateAsync(AuthUser user, CancellationToken ct = default)
    {
        // Fetch the existing entity to check if email changed
        var stored = false;
        try
        {
            // Read → check the caller's revision → conditional write, retried as a unit. The retry is
            // for the store's OWN microsecond window only: a login stamp that lands between the read and
            // the write yields 412, and re-reading is safe because the caller's revision is re-checked
            // against the fresh row each time. Without it an ordinary sign-in would fail an unrelated
            // administrative write, which is the opposite of the guarantee this is here to give.
            AuthUser? storedModel = null;
            // ETag of the profile row as this call left it, for a conditional compensating revert.
            Azure.ETag? writtenETag = null;
            for (var attempt = 0; attempt < ContendedWriteAttempts && !stored; attempt++)
            {
                if (attempt > 0) await Task.Delay(Random.Shared.Next(2, 12), ct);

                var existing = await usersTable.GetEntityAsync<UserEntity>(
                    _partitioner.PK(TableKey.ForUserId(user.Id)), UserEntity.ProfileRowKey, cancellationToken: ct);
                // Decrypt first: the old email/names drive old-index-key removal, and must be plaintext
                // (never the stored ciphertext) to recompute the right tokens.
                await DecryptEntityAsync(existing.Value, ct);
                storedModel = existing.Value.ToModel(_partitioner);

                // The write below is a full-entity Replace, so it puts back every column as it stood
                // when the CALLER read — silently reverting a password reset and its security-stamp
                // rotation, a deactivation, a role revocation, an active lockout. Record*LoginAsync were
                // already ETag-conditional, which covers this store's read-to-write window; this covers
                // the caller's, which is the one an admin reset actually races with and the only one an
                // attacker can widen by authenticating in a loop. A mismatch is refused rather than
                // merged: the store cannot know which of two conflicting intents should win.
                if (user.ConcurrencyToken is { Length: > 0 } token &&
                    !string.Equals(token, storedModel.ConcurrencyToken, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Concurrent update to user '{user.Id}': the record changed between read and " +
                        "write. Re-read and retry.");
                }

                var candidate = UserEntity.FromModel(user);
                candidate.PartitionKey = _partitioner.PK(candidate.PartitionKey);
                await EncryptEntityAsync(candidate, ct);

                try
                {
                    // The ETag this write produced, kept so a compensating revert below can be conditional
                    // on it — see the revert in the email-claim catch.
                    var written = await usersTable.UpdateEntityAsync(
                        candidate, existing.Value.ETag, TableUpdateMode.Replace, ct);
                    writtenETag = written.Headers.ETag;
                    stored = true;
                    await LogUpsertAsync("Users", candidate.PartitionKey, candidate.RowKey, ct);
                }
                catch (RequestFailedException ex) when (ex.Status == 412)
                {
                    // Someone wrote between our read and our write; that costs an attempt. If they
                    // changed anything that decides something, the revision check above turns the next
                    // pass into a refusal.
                }
            }

            if (!stored || storedModel is null)
            {
                throw new InvalidOperationException(
                    $"Concurrent update to user '{user.Id}': the record kept changing between read and " +
                    "write. Re-read and retry.");
            }
            user.ConcurrencyToken = UserRevision.Of(user);

            var oldNormalizedEmail = storedModel.NormalizedEmail;
            var newNormalizedEmail = user.NormalizedEmail;
            var emailChanged = !string.Equals(oldNormalizedEmail, newNormalizedEmail, StringComparison.Ordinal);
            var localChanged = emailChanged && !string.Equals(LocalPartOf(oldNormalizedEmail), LocalPartOf(newNormalizedEmail), StringComparison.Ordinal);
            var oldDomain = UserEmailDomainEntity.DomainOf(oldNormalizedEmail);
            var newDomain = UserEmailDomainEntity.DomainOf(newNormalizedEmail);
            var domainChanged = emailChanged && !string.Equals(oldDomain, newDomain, StringComparison.Ordinal);
            var oldFirst = Normalize(storedModel.FirstName);
            var newFirst = Normalize(user.FirstName);
            var firstChanged = userFirstNamesTable is not null && !string.Equals(oldFirst, newFirst, StringComparison.Ordinal);
            var oldLast = Normalize(storedModel.LastName);
            var newLast = Normalize(user.LastName);
            var lastChanged = userLastNamesTable is not null && !string.Equals(oldLast, newLast, StringComparison.Ordinal);
            // Read from the STORED entity, not from the incoming model: the caller may have mutated
            // the same instance it read, in which case user.Roles is already the new set and there is
            // nothing left to diff against.
            var oldRoles = storedModel.Roles;

            // Every index key the changed fields need — new-side and old-side — in ONE tokenizer
            // round-trip, computed BEFORE any index write: a tokenizer throw here leaves every existing
            // lookup row intact, and the per-field write-before-delete ordering below is unchanged.
            var batch = new TokenBatch(_tokenizer);
            Func<string>? newEmailToken = null, oldEmailToken = null, newDomainToken = null, oldDomainToken = null;
            Func<IReadOnlyList<string>>? newLocalTokens = null, oldLocalTokens = null;
            if (emailChanged)
            {
                newEmailToken = batch.Add(newNormalizedEmail);
                oldEmailToken = batch.Add(oldNormalizedEmail);
                if (localChanged)
                {
                    newLocalTokens = ReserveLocalPrefixTokens(batch, newNormalizedEmail);
                    oldLocalTokens = ReserveLocalPrefixTokens(batch, oldNormalizedEmail);
                }
                if (domainChanged && userEmailDomainsTable is not null)
                {
                    newDomainToken = newDomain is null ? null : batch.Add(newDomain);
                    oldDomainToken = oldDomain is null ? null : batch.Add(oldDomain);
                }
            }
            var newFirstTokens = firstChanged ? ReserveNameTokens(batch, userFirstNamesTable, newFirst) : null;
            var oldFirstTokens = firstChanged ? ReserveNameTokens(batch, userFirstNamesTable, oldFirst) : null;
            var newLastTokens = lastChanged ? ReserveNameTokens(batch, userLastNamesTable, newLast) : null;
            var oldLastTokens = lastChanged ? ReserveNameTokens(batch, userLastNamesTable, oldLast) : null;
            await batch.RunAsync(ct);

            if (emailChanged)
            {
                // Write the NEW email index first, then remove the old (tokenized + any legacy plaintext row).
                // Write-before-delete: a throw between the two calls must never strand the user with neither
                // lookup (login-lockout). Old≠new here, so the PKs differ and the new write can't collide with
                // the row we then delete. Mirrors ReindexUserAsync's "write current FIRST (no login gap), then
                // drop legacy".
                // The new binding is CLAIMED, not written over: if another user already holds this
                // address the claim throws and the old binding is left alone, so the caller's
                // check-then-act gap cannot end in one user owning another's login identifier.
                //
                // The profile row is already committed by the time we get here, so a lost claim has to
                // undo it — the same trade CreateAsync makes, and it was missing on this path. Without it
                // the profile asserts an address whose index row names a DIFFERENT user: the account
                // becomes findable only by its old address while claiming the new one, and every gate
                // that reads user.Email rather than resolving through the index reads the address the
                // claim just refused.
                try
                {
                    await ClaimEmailIndexAsync(_partitioner.PK(newEmailToken!()), newNormalizedEmail, user.Id, ct);
                }
                catch
                {
                    try
                    {
                        // Conditional on the ETag THIS call wrote, and an Update rather than an Upsert.
                        //
                        // It was an unconditional full-entity Upsert of a snapshot, which has two
                        // consequences the project has already treated as defects elsewhere. First, any write
                        // landing between our Replace and this revert was silently undone — IsActive (undoing
                        // a SCIM deprovision), SecurityStamp (undoing a reset's session invalidation),
                        // RolesJson (undoing a role revocation), PasswordHash, an active lockout. That is
                        // verbatim the defect fixed for RecordSuccessfulLoginAsync. Second, Upsert CREATES the
                        // row when absent, so an account deleted during the window — SCIM deprovision, admin
                        // delete, GDPR erasure — was RESURRECTED with its password hash, roles and MFA flag.
                        //
                        // 412 means someone else owns the row now and 404 means it is gone; in both cases the
                        // right action is to leave it alone. Compensation is best-effort by design, and doing
                        // nothing is strictly better than reverting someone else's write.
                        if (writtenETag is { } expected)
                        {
                            var revert = UserEntity.FromModel(storedModel);
                            revert.PartitionKey = _partitioner.PK(revert.PartitionKey);
                            await EncryptEntityAsync(revert, ct);
                            await usersTable.UpdateEntityAsync(revert, expected, TableUpdateMode.Replace, ct);
                        }
                    }
                    catch (RequestFailedException ex) when (ex.Status is 412 or 404)
                    {
                        // The row moved on (412) or went away (404). Leave it: reverting would undo a write
                        // that came after ours, or recreate an account someone deleted. The claim failure that
                        // follows is the diagnostic the caller sees.
                        _ = ex;
                    }
                    catch
                    {
                        // Best effort. The claim failure is the one worth surfacing; reporting a cleanup
                        // failure instead would hide why the write was refused.
                    }

                    // A user deleted while this was being refused: a delete that read the new values left the
                    // old ones' rows, and the old address would stay taken.
                    try
                    {
                        if (await ReadProfileOrNullAsync(_partitioner.PK(TableKey.ForUserId(user.Id)), CancellationToken.None) is null)
                        {
                            var old = new ProfileIndexValues(
                                oldNormalizedEmail, oldFirst, oldLast, oldRoles ?? [],
                                string.IsNullOrWhiteSpace(storedModel.OrganizationId) ? null : storedModel.OrganizationId);
                            await RemoveProfileIndexesAsync(old, keep: null, user.Id, CancellationToken.None);
                        }
                    }
                    catch (Exception ex)
                    {
                        // The row keys hold the address and names, and the exception's message may too.
                        Logger?.LogWarning(
                            "Index rows of deleted user {UserId} were not removed after a refused address change "
                            + "({Error}).", user.Id, ex.GetType().Name);
                    }

                    throw;
                }

                await DeleteEmailIndexAsync(oldNormalizedEmail, oldEmailToken!(), user.Id, ct);

                // Local-part prefix index: keyed on the bit before '@', so rewrite when THAT changed
                // (a@acme → a@other keeps it; alistair@acme → wendy@acme moves it). Independent of the
                // domain check below — a same-domain local-part change still has to move the prefix rows.
                // Write-before-delete as above.
                if (localChanged)
                {
                    if (newLocalTokens is not null) await WriteEmailLocalPrefixIndexAsync(newLocalTokens(), user.Id, ct);
                    if (oldLocalTokens is not null) await DeleteEmailLocalPrefixIndexAsync(Without(oldLocalTokens(), newLocalTokens?.Invoke())!, user.Id, ct);
                }

                // Domain index: only rewrite when the domain part actually changed (a@acme → b@acme keeps it).
                // Same write-before-delete ordering.
                if (domainChanged)
                {
                    if (newDomainToken is not null) await WriteDomainIndexAsync(newDomainToken(), user.Id, ct);
                    if (oldDomainToken is not null) await DeleteDomainIndexAsync(oldDomain!, oldDomainToken(), user.Id, ct);
                }
            }

            // Names: write the new prefix rows before dropping the old (write-before-delete, as above) so a
            // mid-call throw never leaves the user unsearchable by name.
            if (firstChanged)
            {
                if (newFirst is not null) await WriteNameIndexAsync(userFirstNamesTable!, newFirstTokens?.Invoke(), "UserFirstNames", newFirst, user.Id, ct);
                if (oldFirst is not null) await DeleteNameIndexAsync(userFirstNamesTable!, Without(oldFirstTokens?.Invoke(), newFirstTokens?.Invoke()), oldFirst, user.Id, "UserFirstNames", ct, keptName: newFirst);
            }
            if (lastChanged)
            {
                if (newLast is not null) await WriteNameIndexAsync(userLastNamesTable!, newLastTokens?.Invoke(), "UserLastNames", newLast, user.Id, ct);
                if (oldLast is not null) await DeleteNameIndexAsync(userLastNamesTable!, Without(oldLastTokens?.Invoke(), newLastTokens?.Invoke()), oldLast, user.Id, "UserLastNames", ct, keptName: newLast);
            }

            await SyncRoleIndexAsync(oldRoles, user.Roles, user.Id, ct);
            // Read the old value from the STORED entity for the same reason oldRoles is: the caller may
            // have mutated the instance it read, so the incoming model can already hold the new value.
            await SyncOrganizationIndexAsync(storedModel.OrganizationId, user.OrganizationId, user.Id, ct);

            // A delete that landed while these rows were being written may have swept before some of them
            // existed, so they are removed here.
            var reindexed = emailChanged || firstChanged || lastChanged
                || !(oldRoles ?? []).SequenceEqual(user.Roles ?? [])
                || !string.Equals(storedModel.OrganizationId, user.OrganizationId, StringComparison.Ordinal);
            if (reindexed && await ReadProfileOrNullAsync(_partitioner.PK(TableKey.ForUserId(user.Id)), ct) is null)
            {
                var written = new ProfileIndexValues(
                    newNormalizedEmail, newFirst, newLast, user.Roles ?? [],
                    string.IsNullOrWhiteSpace(user.OrganizationId) ? null : user.OrganizationId);
                await RemoveProfileIndexesAsync(written, keep: null, user.Id, ct);
                throw new UserNotFoundException(user.Id);
            }
        }
        catch (RequestFailedException ex) when (ex.Status == 404 && !stored)
        {
            // An update never creates: a row that is not there was deleted, and writing the caller's
            // snapshot back would restore the account with its password hash and roles.
            throw new UserNotFoundException(user.Id, ex);
        }
    }

    public async Task DeleteAsync(string userId, CancellationToken ct = default)
    {
        var pk = _partitioner.PK(TableKey.ForUserId(userId));
        // Every attempt's removals are kept: a change of address between two attempts leaves rows under either.
        var removals = new List<Func<Task>>();

        for (var attempt = 1; attempt <= ContendedWriteAttempts; attempt++)
        {
            // Get user to find email for index cleanup
            UserEntity existing;
            try
            {
                existing = (await usersTable.GetEntityAsync<UserEntity>(pk, UserEntity.ProfileRowKey, cancellationToken: ct)).Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404) { break; }

            // Decrypt first: the stored email/names must be plaintext to recompute the index keys to remove.
            await DecryptEntityAsync(existing, ct);
            var indexed = ProfileIndexValues.Of(existing, _partitioner);

            // Email, domain, name, role and organization rows — otherwise a deleted account keeps answering
            // "who administers this" and "who is in this organization".
            var removeIndexes = await PlanIndexRemovalAsync(indexed, keep: null, userId, ct);
            removals.Add(removeIndexes);
            await removeIndexes();

            // The directory's binding goes with the account. Left behind it names nobody, refuses a later create
            // under that externalId, and would resolve to an account later made under the same id.
            if (existing is { ScimProvisionedByClientId: { Length: > 0 } client, ExternalId: { Length: > 0 } externalId })
            {
                Func<Task> unbind = () => RemoveExternalIdAsync(userId, client, externalId, ct);
                removals.Add(unbind);
                await unbind();
            }

            // Delete all external login entries for this user — independent row pairs, so remove them
            // concurrently instead of one blocking round-trip each.
            var logins = await GetLoginsAsync(userId, ct);
            await Task.WhenAll(logins.Select(login => RemoveLoginAsync(userId, login.Provider, login.ProviderKey, ct)));

            // Delete user profile — tombstone-first (F24e): a crash between the delete and the
            // tombstone would drop the delete from every backup, and restore would resurrect the
            // (possibly GDPR-erased) account.
            // Repeated on every attempt: the change log keeps one row per key, so an update that beat the last
            // attempt has recorded an upsert over its delete.
            if (tombstoneWriter is not null)
                await tombstoneWriter.WriteAsync("Users", pk, UserEntity.ProfileRowKey, ct);

            // Delete only the profile the removals were planned from, so an update in between is read and
            // cleaned up too. The last attempt does not ask: failed sign-ins write this row as well, and must
            // not be able to hold a delete off.
            try
            {
                await usersTable.DeleteEntityAsync(pk, UserEntity.ProfileRowKey,
                    attempt < ContendedWriteAttempts ? existing.ETag : ETag.All, ct);
                break;
            }
            catch (RequestFailedException ex) when (ex.Status == 404) { break; }
            catch (RequestFailedException ex) when (ex.Status == 412) { }
        }

        // Sweep again: an update or the at-rest backfill may have written index rows while the profile still
        // existed. Any they write from here on, they remove themselves on finding the profile gone.
        foreach (var removeIndexes in removals)
            await removeIndexes();
    }

    /// <summary>The profile values the derived index rows are keyed on, in plaintext.</summary>
    private sealed record ProfileIndexValues(
        string NormalizedEmail, string? First, string? Last, IReadOnlyList<string> Roles, string? OrganizationId)
    {
        public static ProfileIndexValues Of(UserEntity decrypted, EnvPartitioner partitioner) => new(
            decrypted.NormalizedEmail, Normalize(decrypted.FirstName), Normalize(decrypted.LastName),
            decrypted.ToModel(partitioner).Roles,
            string.IsNullOrWhiteSpace(decrypted.OrganizationId) ? null : decrypted.OrganizationId);

        public bool SameKeysAs(ProfileIndexValues other) =>
            string.Equals(NormalizedEmail, other.NormalizedEmail, StringComparison.Ordinal)
            && string.Equals(First, other.First, StringComparison.Ordinal)
            && string.Equals(Last, other.Last, StringComparison.Ordinal)
            && string.Equals(OrganizationId, other.OrganizationId, StringComparison.Ordinal)
            && Roles.SequenceEqual(other.Roles, StringComparer.Ordinal);
    }

    /// <summary>
    /// Removes the index rows <paramref name="indexed"/> describes that <paramref name="keep"/> does not
    /// also describe; every one of them when <paramref name="keep"/> is null (the user is gone). The email
    /// row is removed only while it still names this user.
    /// </summary>
    private async Task RemoveProfileIndexesAsync(
        ProfileIndexValues indexed, ProfileIndexValues? keep, string userId, CancellationToken ct)
        => await (await PlanIndexRemovalAsync(indexed, keep, userId, ct))();

    /// <summary>
    /// Computes the index keys once, and returns the removal itself so a caller can run it more than once.
    /// </summary>
    private async Task<Func<Task>> PlanIndexRemovalAsync(
        ProfileIndexValues indexed, ProfileIndexValues? keep, string userId, CancellationToken ct)
    {
        var dropEmail = keep is null || !string.Equals(indexed.NormalizedEmail, keep.NormalizedEmail, StringComparison.Ordinal);
        var dropFirst = indexed.First is not null && userFirstNamesTable is not null
            && (keep is null || !string.Equals(indexed.First, keep.First, StringComparison.Ordinal));
        var dropLast = indexed.Last is not null && userLastNamesTable is not null
            && (keep is null || !string.Equals(indexed.Last, keep.Last, StringComparison.Ordinal));

        // Every index key the cleanup needs, computed in ONE tokenizer round-trip.
        var batch = new TokenBatch(_tokenizer);
        var emailToken = dropEmail ? batch.Add(indexed.NormalizedEmail) : null;
        var domain = !dropEmail || userEmailDomainsTable is null ? null : UserEmailDomainEntity.DomainOf(indexed.NormalizedEmail);
        var domainToken = domain is null ? null : batch.Add(domain);
        var localPrefixTokens = dropEmail ? ReserveLocalPrefixTokens(batch, indexed.NormalizedEmail) : null;
        var firstTokens = dropFirst ? ReserveNameTokens(batch, userFirstNamesTable, indexed.First) : null;
        var lastTokens = dropLast ? ReserveNameTokens(batch, userLastNamesTable, indexed.Last) : null;
        await batch.RunAsync(ct);

        return async () =>
        {
            // Email index (tokenized + any legacy plaintext row) + the domain-index row
            if (emailToken is not null)
            {
                var tokenPk = _partitioner.PK(emailToken());
                await TryDeleteEarlierEmailIndexAsync(indexed.NormalizedEmail, userId, ct);
                await TryDeleteOwnedEmailIndexAsync(tokenPk, userId, ct);
                var plainPk = _partitioner.PK(indexed.NormalizedEmail);
                if (_indexTokenized && !string.Equals(plainPk, tokenPk, StringComparison.Ordinal))
                    await TryDeleteOwnedEmailIndexAsync(plainPk, userId, ct);
            }
            if (domainToken is not null)
                await DeleteDomainIndexAsync(domain!, domainToken(), userId, ct);
            if (localPrefixTokens is not null)
                await DeleteEmailLocalPrefixIndexAsync(localPrefixTokens(), userId, ct);

            // Name indexes (all prefix-token rows + any legacy row)
            if (dropFirst)
                await DeleteNameIndexAsync(userFirstNamesTable!, firstTokens?.Invoke(), indexed.First!, userId, "UserFirstNames", ct, keptName: keep?.First);
            if (dropLast)
                await DeleteNameIndexAsync(userLastNamesTable!, lastTokens?.Invoke(), indexed.Last!, userId, "UserLastNames", ct, keptName: keep?.Last);

            await SyncRoleIndexAsync([.. indexed.Roles], keep is null ? null : [.. keep.Roles], userId, ct);
            await SyncOrganizationIndexAsync(indexed.OrganizationId, keep?.OrganizationId, userId, ct);
        };
    }

    public async Task ReindexUserAsync(string userId, CancellationToken ct = default)
    {
        var pk = _partitioner.PK(TableKey.ForUserId(userId));
        // What this call last wrote index rows for, so rows for a value that has since gone can be removed.
        ProfileIndexValues? written = null;

        // Re-read and retry rather than skip on a lost race: a login stamp moves the ETag without
        // protecting or indexing anything, and UpdateAsync indexes only the fields it changed.
        for (var attempt = 0; attempt < ContendedWriteAttempts; attempt++)
        {
            if (attempt > 0) await Task.Delay(Random.Shared.Next(2, 12), ct);

            var entity = await ReadProfileOrNullAsync(pk, ct);
            if (entity is null)
            {
                if (written is not null) await RemoveProfileIndexesAsync(written, keep: null, userId, ct);
                return;
            }

            // Read plaintext (passthrough if a field is already plaintext) — index keys derive from plaintext.
            await DecryptEntityAsync(entity, ct);
            // Captured BEFORE EncryptEntityAsync below rewrites these fields to ciphertext in place.
            var current = ProfileIndexValues.Of(entity, _partitioner);
            if (written is not null) await RemoveProfileIndexesAsync(written, current, userId, ct);

            // 1. Re-encrypt the profile in place (plaintext → ciphertext under the current cipher;
            //    idempotent), only if the row is still the one read: an unconditional write would revert
            //    a concurrent deactivation or password change, and re-create a deleted user.
            await EncryptEntityAsync(entity, ct);
            Azure.ETag writtenETag;
            try
            {
                var response = await usersTable.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace, ct);
                writtenETag = response.Headers.ETag!.Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 412) { continue; }
            catch (RequestFailedException ex) when (ex.Status == 404) { continue; } // Deleted: the re-read cleans up.
            await LogUpsertAsync("Users", entity.PartitionKey, entity.RowKey, ct);

            // 2-4. Rewrite the profile-derived indexes (email lookup, domain, name prefixes) under the current
            //       keys, dropping any legacy plaintext-keyed rows. Shared with CreateAsync (dropLegacy:false).
            await WriteProfileIndexesAsync(current.NormalizedEmail, current.First, current.Last, userId, dropLegacy: true, ct);

            // 5. Role membership. This is what backfills the index onto users who existed before it did —
            //    without it the index only ever describes accounts touched since it shipped, and a role
            //    granted years ago is invisible. Upsert-only: reindex adds what the user holds now and
            //    never removes, so it cannot race a concurrent grant into deleting a live membership.
            foreach (var role in current.Roles)
            {
                await WriteRoleIndexAsync(role, userId, ct);
            }

            // 6. Organization membership, on the same upsert-only terms and for the same reason: the index
            //    would otherwise describe only accounts touched since it shipped.
            if (current.OrganizationId is not null)
                await WriteOrganizationIndexAsync(current.OrganizationId, userId, ct);
            written = current;

            // The rows just written must not outlive a delete or a change that landed while writing them.
            var after = await ReadProfileOrNullAsync(pk, ct);
            if (after is null) continue;
            if (after.ETag == writtenETag) return;
            await DecryptEntityAsync(after, ct);
            if (ProfileIndexValues.Of(after, _partitioner).SameKeysAs(written)) return;
        }

        throw new InvalidOperationException(
            $"User '{userId}' kept changing while being re-indexed. Run the backfill again.");
    }

    private async Task<UserEntity?> ReadProfileOrNullAsync(string pk, CancellationToken ct)
    {
        try
        {
            return (await usersTable.GetEntityAsync<UserEntity>(pk, UserEntity.ProfileRowKey, cancellationToken: ct)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <summary>
    /// Re-key the <c>UserExternalIds</c> forward index from legacy plaintext-keyed rows
    /// (PK = "{clientId}|{externalId}") to blind-index tokens. This index is invisible to
    /// <see cref="ReindexUserAsync"/> — there is no userId→externalId reverse index to drive a per-user
    /// rewrite — so it is migrated by scanning the table directly. A migrated row's key is the HMAC token
    /// (lowercase hex, no separator); a legacy row's key is the plaintext composite, which always contains
    /// '|'. That makes the classification exact (a token can never contain '|'), independent of the digest
    /// length. Write-before-delete keeps <see cref="FindByExternalIdAsync"/> resolving throughout, and the
    /// scan is idempotent (token rows are skipped, so re-runs move 0). No-op when tokenization is off —
    /// plaintext keys ARE the current scheme then.
    /// </summary>
    public async Task<int> MigrateExternalIdIndexAsync(bool dryRun, CancellationToken ct = default)
    {
        if (!_indexTokenized) return 0;

        // Env-scoped scan, same shape as EnumerateUserIdsAsync: live has no range filter; a sandbox env
        // restricts to its "{env}|" PartitionKey range so the sweep never crosses env isolation.
        var range = _partitioner.RangeForEnv();
        var query = range is null
            ? userExternalIdsTable.QueryAsync<UserExternalIdEntity>(
                e => e.RowKey == UserExternalIdEntity.LookupRowKey, cancellationToken: ct)
            : userExternalIdsTable.QueryAsync<UserExternalIdEntity>(
                e => e.PartitionKey.CompareTo(range.Value.Low) >= 0
                     && e.PartitionKey.CompareTo(range.Value.High) < 0
                     && e.RowKey == UserExternalIdEntity.LookupRowKey, cancellationToken: ct);

        var count = 0;
        await foreach (var row in query)
        {
            var stored = _partitioner.Strip(row.PartitionKey);
            var composite = TableKey.Decode(stored);
            if (!composite.Contains('|')) continue; // already a token — nothing to migrate
            count++;
            if (dryRun) continue;

            // An earlier version keyed the id as it stood, which decoding would change. Its account says which it is.
            if (!string.Equals(stored, composite, StringComparison.Ordinal)
                && (await GetAsync(row.UserId, ct))?.ExternalId is { } held
                && stored.EndsWith($"|{held}", StringComparison.Ordinal))
                composite = stored;

            // Tokenize the whole "{clientId}|{externalId}" composite — the exact input ExternalIdIndexPkAsync
            // hashes on the write path — then move the row: write the token PK first, drop the legacy PK after.
            var tokenPk = _partitioner.PK(TableKey.Encode(await _tokenizer.TokenizeAsync(composite, ct)));
            if (string.Equals(tokenPk, row.PartitionKey, StringComparison.Ordinal)) continue; // defensive
            await userExternalIdsTable.UpsertEntityAsync(
                new UserExternalIdEntity { PartitionKey = tokenPk, RowKey = UserExternalIdEntity.LookupRowKey, UserId = row.UserId },
                TableUpdateMode.Replace, ct);
            await LogUpsertAsync("UserExternalIds", tokenPk, UserExternalIdEntity.LookupRowKey, ct);
            await TryDeleteExternalIdAsync(row.PartitionKey, row.UserId, ct);
        }
        return count;
    }

    /// <summary>
    /// Re-key + encrypt legacy <c>UserLogins</c> rows to the blind-index scheme. Both row shapes are
    /// scanned: the forward lookup (RK=<c>lookup</c>, legacy PK = the plaintext "{provider}|{providerKey}"
    /// composite) and the reverse per-user list (RK = <c>login|{provider}|{providerKey}</c>). A migrated
    /// row's key is the HMAC token (forward PK = token; reverse RK = <c>login|{token}</c>) — the token is
    /// hex, so a legacy key is one that still contains '|' or is the digest of an unstorable composite. For each legacy row the
    /// Provider/ProviderKey columns, decrypted, drive the token and are then encrypted. A row that cannot be
    /// decrypted is left as it is and not counted. Write-before-delete; idempotent (token-keyed rows skipped).
    /// No-op when tokenization off.
    /// </summary>
    public async Task<int> MigrateUserLoginsAsync(bool dryRun, CancellationToken ct = default)
    {
        if (!_indexTokenized) return 0;

        var range = _partitioner.RangeForEnv();
        var query = range is null
            ? userLoginsTable.QueryAsync<UserLoginEntity>(cancellationToken: ct)
            : userLoginsTable.QueryAsync<UserLoginEntity>(
                e => e.PartitionKey.CompareTo(range.Value.Low) >= 0 && e.PartitionKey.CompareTo(range.Value.High) < 0, cancellationToken: ct);

        var count = 0;
        await foreach (var row in query)
        {
            var isForward = row.RowKey == UserLoginEntity.LookupRowKey;
            var isReverse = row.RowKey.StartsWith(UserLoginEntity.LoginRowKeyPrefix, StringComparison.Ordinal);
            if (!isForward && !isReverse) continue;

            // Legacy iff the key still carries the plaintext composite (contains '|') or its digest; a token is pure hex.
            var key = isForward
                ? _partitioner.Strip(row.PartitionKey)
                : row.RowKey[UserLoginEntity.LoginRowKeyPrefix.Length..];
            if (!key.Contains('|') && !key.StartsWith(HashedLoginKeyPrefix, StringComparison.Ordinal)) continue;
            // The key of a legacy row is plaintext, but its columns are ciphertext when a cipher was on before
            // the tokenizer. The token is of the plaintext.
            try
            {
                await DecryptLoginAsync(row, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // The row key holds the provider key and the cipher's message may too, so neither is logged.
                Logger?.LogWarning(
                    "Login of user {UserId} at provider {Provider} was not migrated: it could not be decrypted "
                    + "({Error}).", row.UserId, row.Provider, ex.GetType().Name);
                continue;
            }
            count++;
            if (dryRun) continue;

            var token = await LoginTokenAsync(row.Provider, row.ProviderKey, ct);
            // A list entry for a subject that is someone else's now is dropped, not carried over.
            if (isReverse)
            {
                var link = await TryGetLoginAsync(_partitioner.PK(token), ct)
                    ?? await TryGetLoginAsync(_partitioner.PK(key), ct);
                if (link is not null && link.UserId != row.UserId)
                {
                    await TryDeleteLoginAsync(row.PartitionKey, row.RowKey, ct);
                    continue;
                }
            }
            var moved = new UserLoginEntity
            {
                PartitionKey = isForward ? _partitioner.PK(token) : row.PartitionKey,
                RowKey = isForward ? UserLoginEntity.LookupRowKey : LoginReverseRk(token),
                UserId = row.UserId,
                Provider = row.Provider,
                ProviderKey = row.ProviderKey,
                DisplayName = row.DisplayName,
            };
            await EncryptLoginAsync(moved, ct);
            // Write new first, and only where there is none: a row already under the token is newer than this one.
            // One for the same user is recorded too, as an earlier run may have stopped between the two.
            var written = true;
            try { await userLoginsTable.AddEntityAsync(moved, ct); }
            catch (RequestFailedException ex) when (ex.Status == 409) { written = false; }
            if (written || !isForward || (await TryGetLoginAsync(moved.PartitionKey, ct))?.UserId == row.UserId)
                await LogUpsertAsync("UserLogins", moved.PartitionKey, moved.RowKey, ct);
            await TryDeleteLoginAsync(row.PartitionKey, row.RowKey, ct);                  // then drop legacy
        }
        return count;
    }

    public async Task<bool> ExistsAsync(string userId, CancellationToken ct = default)
    {
        try
        {
            await usersTable.GetEntityAsync<UserEntity>(
                _partitioner.PK(TableKey.ForUserId(userId)), UserEntity.ProfileRowKey, cancellationToken: ct);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    public async Task<AuthUser?> FindByExternalIdAsync(string clientId, string externalId, CancellationToken ct = default)
    {
        // Tokenized lookup; migration-window fallback to the legacy plaintext key for un-backfilled rows.
        var pk = await ExternalIdIndexPkAsync(clientId, externalId, ct);
        var userId = await TryGetExternalIdUserIdAsync(pk, ct);
        if (userId is null && _indexTokenized)
        {
            pk = _partitioner.PK(TableKey.Encode($"{clientId}|{externalId}"));
            userId = await TryGetExternalIdUserIdAsync(pk, ct);
        }

        if (userId is null) return await FindByEarlierExternalIdKeyAsync(clientId, externalId, ct);

        var user = await GetAsync(userId, ct);
        // An earlier version keyed an id as it stood, so the escaped form of one id can be the earlier row of another.
        if (user?.ExternalId is { } held && !string.Equals(held, externalId, StringComparison.Ordinal)
            && string.Equals(pk, _partitioner.PK($"{clientId}|{held}"), StringComparison.Ordinal))
            return await FindByEarlierExternalIdKeyAsync(clientId, externalId, ct);

        return user;
    }

    public async Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> ListAsync(
        string? organizationId, int startIndex, int count, CancellationToken ct = default)
    {
        if (organizationId is not null && await OrganizationIndexIsAuthoritativeAsync(ct))
            return await ListByOrganizationOffsetAsync(organizationId, startIndex, count, ct);

        var results = new List<AuthUser>();
        var skipped = 0;
        var start = Math.Max(0, startIndex);

        // Live env: scan the dedicated live table (no env prefix needed).
        // Sandbox env: scan only this env's rows in the shared sandbox table
        // by ranging PartitionKey on "{env}|" prefix.
        var range = _partitioner.RangeForEnv();
        var query = range is null
            ? usersTable.QueryAsync<UserEntity>(
                e => e.RowKey == UserEntity.ProfileRowKey,
                maxPerPage: count + 1, cancellationToken: ct)
            : usersTable.QueryAsync<UserEntity>(
                e => e.PartitionKey.CompareTo(range.Value.Low) >= 0
                     && e.PartitionKey.CompareTo(range.Value.High) < 0
                     && e.RowKey == UserEntity.ProfileRowKey,
                maxPerPage: count + 1, cancellationToken: ct);

        await foreach (var entity in query)
        {
            AuthUser user;
            try
            {
                await DecryptEntityAsync(entity, ct);
                user = entity.ToModel(_partitioner);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One undecryptable/corrupt row (e.g. a key whose min_decryption_version was raised
                // before this row was reindexed) must not fail the whole tenant's user list — skip it
                // and keep enumerating the rest of the page.
                continue;
            }
            if (organizationId is not null &&
                !string.Equals(user.OrganizationId, organizationId, StringComparison.Ordinal))
                continue;

            if (skipped < start)
            {
                skipped++;
                continue;
            }

            results.Add(user);

            // Fetch one extra to determine hasMore, then stop
            if (results.Count > count)
                break;
        }

        var hasMore = results.Count > count;
        if (hasMore)
            results.RemoveAt(results.Count - 1);

        return (results, hasMore);
    }

    public async Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> ListByScimClientAsync(
        string scimClientId, int startIndex, int count, CancellationToken ct = default)
    {
        var results = new List<AuthUser>();
        var skipped = 0;
        var start = Math.Max(0, startIndex);

        // Azure Table caps page size at 1000. Callers (the SCIM list endpoint) pass
        // int.MaxValue to mean "all rows", so count + 1 would overflow to a negative
        // maxPerPage and the service rejects it with 400 InvalidInput. Clamp with a
        // widening cast; the async enumerable still pages through every result.
        var pageSize = (int)Math.Min((long)count + 1, 1000);
        var range = _partitioner.RangeForEnv();
        var query = range is null
            ? usersTable.QueryAsync<UserEntity>(
                e => e.RowKey == UserEntity.ProfileRowKey && e.ScimProvisionedByClientId == scimClientId,
                maxPerPage: pageSize, cancellationToken: ct)
            : usersTable.QueryAsync<UserEntity>(
                e => e.PartitionKey.CompareTo(range.Value.Low) >= 0
                     && e.PartitionKey.CompareTo(range.Value.High) < 0
                     && e.RowKey == UserEntity.ProfileRowKey
                     && e.ScimProvisionedByClientId == scimClientId,
                maxPerPage: pageSize, cancellationToken: ct);

        await foreach (var entity in query)
        {
            AuthUser user;
            try
            {
                await DecryptEntityAsync(entity, ct);
                user = entity.ToModel(_partitioner);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Skip a row we can't decrypt rather than failing the entire SCIM sync (see ListAsync).
                continue;
            }

            if (skipped < start)
            {
                skipped++;
                continue;
            }

            results.Add(user);

            // Fetch one extra to determine hasMore, then stop
            if (results.Count > count)
                break;
        }

        var hasMore = results.Count > count;
        if (hasMore)
            results.RemoveAt(results.Count - 1);

        return (results, hasMore);
    }

    public async Task<UserPage> ListPageAsync(string? organizationId, int count, string? continuationToken, CancellationToken ct = default)
    {
        if (organizationId is not null && await OrganizationIndexIsAuthoritativeAsync(ct))
            return await ListByOrganizationPageAsync(organizationId, count, continuationToken, ct);

        var range = _partitioner.RangeForEnv();
        var query = range is null
            ? usersTable.QueryAsync<UserEntity>(
                e => e.RowKey == UserEntity.ProfileRowKey,
                maxPerPage: count, cancellationToken: ct)
            : usersTable.QueryAsync<UserEntity>(
                e => e.PartitionKey.CompareTo(range.Value.Low) >= 0
                     && e.PartitionKey.CompareTo(range.Value.High) < 0
                     && e.RowKey == UserEntity.ProfileRowKey,
                maxPerPage: count, cancellationToken: ct);
        return await ReadPageAsync(query, organizationId, count, continuationToken, ct);
    }

    public async Task<UserPage> ListByScimClientPageAsync(string scimClientId, int count, string? continuationToken, CancellationToken ct = default)
    {
        var range = _partitioner.RangeForEnv();
        var query = range is null
            ? usersTable.QueryAsync<UserEntity>(
                e => e.RowKey == UserEntity.ProfileRowKey && e.ScimProvisionedByClientId == scimClientId,
                maxPerPage: count, cancellationToken: ct)
            : usersTable.QueryAsync<UserEntity>(
                e => e.PartitionKey.CompareTo(range.Value.Low) >= 0
                     && e.PartitionKey.CompareTo(range.Value.High) < 0
                     && e.RowKey == UserEntity.ProfileRowKey
                     && e.ScimProvisionedByClientId == scimClientId,
                maxPerPage: count, cancellationToken: ct);
        return await ReadPageAsync(query, organizationId: null, count, continuationToken, ct);
    }

    /// <summary>
    /// True when the organization index may be used to ANSWER a query rather than merely maintained.
    /// </summary>
    /// <remarks>
    /// Gated on the coverage marker (see <see cref="UserOrganizationEntity.CoverageMarkerKey"/>), because
    /// an index that only describes accounts touched since it shipped would turn a slow-but-correct
    /// listing into a fast and quietly incomplete one. Until the backfill has run, callers keep the scan.
    /// The marker never clears, so the positive is cached; the negative is re-read, which costs one point
    /// read per listing on tenants that have not been backfilled yet.
    /// </remarks>
    private async Task<bool> OrganizationIndexIsAuthoritativeAsync(CancellationToken ct)
    {
        if (userOrganizationsTable is null) return false;
        if (_organizationIndexComplete) return true;

        try
        {
            await userOrganizationsTable.GetEntityAsync<TableEntity>(
                _partitioner.PK(UserOrganizationEntity.CoverageMarkerKey),
                UserOrganizationEntity.CoverageMarkerRowKey, cancellationToken: ct);
            _organizationIndexComplete = true;
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    /// <summary>
    /// Cursor page of one organization's members, read from the index: a single-partition query that
    /// touches exactly the rows it returns, then a point read per user.
    /// </summary>
    /// <remarks>
    /// The continuation token is the INDEX query's token, not the user table's. Both are opaque to the
    /// caller and both come back through the same <see cref="UserPage"/>, so a caller cannot tell them
    /// apart — but a token minted while the index was authoritative and fed back after it was not (or
    /// the reverse) would be handed to the wrong query. That cannot happen here: the marker never
    /// clears, so a listing cannot cross from the index path to the scan path mid-pagination.
    /// <para>
    /// A membership row whose user has since vanished is skipped rather than erroring, on the same terms
    /// as the role index: the index is a convenience over the user store, never the authority on who
    /// exists.
    /// </para>
    /// </remarks>
    private async Task<UserPage> ListByOrganizationPageAsync(
        string organizationId, int count, string? continuationToken, CancellationToken ct)
    {
        var pk = _partitioner.PK(UserOrganizationEntity.KeyFor(organizationId));
        var query = userOrganizationsTable!.QueryAsync<UserOrganizationEntity>(
            e => e.PartitionKey == pk, maxPerPage: count, cancellationToken: ct);

        var results = new List<AuthUser>();
        string? nextToken = null;

        await foreach (var page in query.AsPages(continuationToken))
        {
            foreach (var row in page.Values)
            {
                var user = await GetAsync(row.UserId, ct);
                if (user is not null) results.Add(user);
            }

            nextToken = page.ContinuationToken;
            // Tokens are only valid at page boundaries, so pages are never split and count is a hint.
            // Keep consuming while a page yields nothing but the listing continues — an organization
            // whose members were all deleted would otherwise return an empty page with a token and look
            // exhausted to a caller that stops on an empty result.
            if (results.Count >= count || nextToken is null) break;
        }

        return new UserPage(results, nextToken);
    }

    /// <summary>Offset-paged variant for the legacy <see cref="ListAsync"/> contract.</summary>
    private async Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> ListByOrganizationOffsetAsync(
        string organizationId, int startIndex, int count, CancellationToken ct)
    {
        var pk = _partitioner.PK(UserOrganizationEntity.KeyFor(organizationId));
        var query = userOrganizationsTable!.QueryAsync<UserOrganizationEntity>(
            e => e.PartitionKey == pk, cancellationToken: ct);

        var results = new List<AuthUser>();
        var skipped = 0;
        var start = Math.Max(0, startIndex);

        await foreach (var row in query.WithCancellation(ct))
        {
            // Skip on the INDEX row, before the point read: the whole gain over the scan is not
            // fetching (and not decrypting) the users being paged past.
            if (skipped < start) { skipped++; continue; }

            var user = await GetAsync(row.UserId, ct);
            if (user is null) continue;

            results.Add(user);
            if (results.Count > count) break;
        }

        var hasMore = results.Count > count;
        if (hasMore) results.RemoveAt(results.Count - 1);
        return (results, hasMore);
    }

    /// <summary>
    /// Write the organization-index rows for users that predate the index, and mark it authoritative.
    /// </summary>
    /// <remarks>
    /// A table scan, like <see cref="MigrateExternalIdIndexAsync"/> and for a related reason: the rows
    /// are derivable per user, but nothing knows WHICH users are missing one without looking at them
    /// all. Idempotent — an already-indexed user is re-upserted to the same row — so re-runs are free
    /// and a partial run resumes simply by running again.
    /// <para>
    /// Returns the number of users carrying an organization id that were (or, on
    /// <paramref name="dryRun"/>, would be) written. A dry run is a preflight count and NOT an
    /// "outstanding work" figure: it counts every organization member, indexed or not, because
    /// establishing which rows already exist would cost the same reads as writing them. The completion
    /// signal is the marker, not a zero.
    /// </para>
    /// <para>
    /// The marker is written only by a live run that reached the end of the scan. A run that throws
    /// part-way leaves it absent, so reads keep taking the correct scan path rather than trusting a
    /// half-built index.
    /// </para>
    /// </remarks>
    public async Task<int> MigrateOrganizationIndexAsync(bool dryRun, CancellationToken ct = default)
    {
        if (userOrganizationsTable is null) return 0;

        // Env-scoped, same shape as EnumerateUserIdsAsync: live has no range filter; a sandbox env
        // restricts to its "{env}|" PartitionKey range so the sweep never crosses env isolation.
        // Project the two columns this needs and read them off a raw TableEntity, exactly as
        // EnumerateUserIdsAsync does: a projected UserEntity would have to satisfy its required members
        // from columns deliberately not selected.
        string[] columns = ["PartitionKey", "RowKey", "OrganizationId"];
        var range = _partitioner.RangeForEnv();
        var query = range is null
            ? usersTable.QueryAsync<TableEntity>(
                e => e.RowKey == UserEntity.ProfileRowKey,
                select: columns, cancellationToken: ct)
            : usersTable.QueryAsync<TableEntity>(
                e => e.PartitionKey.CompareTo(range.Value.Low) >= 0
                     && e.PartitionKey.CompareTo(range.Value.High) < 0
                     && e.RowKey == UserEntity.ProfileRowKey,
                select: columns, cancellationToken: ct);

        var written = 0;
        await foreach (var entity in query.WithCancellation(ct))
        {
            // OrganizationId is stored in the clear, so the projection is enough — no profile decrypt,
            // which is what keeps this affordable on a large tenant.
            var organizationId = entity.GetString("OrganizationId");
            if (string.IsNullOrWhiteSpace(organizationId)) continue;

            var userId = TableKey.UserIdOf(_partitioner.Strip(entity.PartitionKey));
            if (!dryRun) await WriteOrganizationIndexAsync(organizationId, userId, ct);
            written++;
        }

        if (!dryRun) await MarkOrganizationIndexCompleteAsync(ct);
        return written;
    }

    /// <summary>
    /// Assert that the organization index covers every user, so reads may trust it.
    /// </summary>
    /// <remarks>
    /// Called at the end of a completed backfill, and directly at tenant creation — a tenant with no
    /// users has a complete index by construction, and without this it would take the scan path until
    /// someone ran a sweep it never needed.
    /// </remarks>
    public async Task MarkOrganizationIndexCompleteAsync(CancellationToken ct = default)
    {
        if (userOrganizationsTable is null) return;

        var marker = new TableEntity(
            _partitioner.PK(UserOrganizationEntity.CoverageMarkerKey),
            UserOrganizationEntity.CoverageMarkerRowKey)
        {
            ["CompletedAt"] = DateTimeOffset.UtcNow,
        };
        await userOrganizationsTable.UpsertEntityAsync(marker, TableUpdateMode.Replace, ct);
        await LogUpsertAsync("UserOrganizations", marker.PartitionKey, marker.RowKey, ct);
        _organizationIndexComplete = true;
    }

    /// <summary>
    /// F26 cursor paging core: resume from the SDK's opaque continuation token, decrypt ONLY the
    /// returned rows, and stop at a page boundary once at least <paramref name="count"/> rows are
    /// collected (a server-filtered page can come back short — or even empty with a token — so keep
    /// consuming pages until there's something to return or the listing is exhausted). Tokens are
    /// only valid at page boundaries, so pages are never split; the count is a hint.
    /// </summary>
    private async Task<UserPage> ReadPageAsync(
        Azure.AsyncPageable<UserEntity> query, string? organizationId, int count, string? continuationToken, CancellationToken ct)
    {
        var results = new List<AuthUser>();
        string? nextToken = null;
        var pagesConsumed = 0;

        await foreach (var page in query.AsPages(continuationToken))
        {
            foreach (var entity in page.Values)
            {
                AuthUser user;
                try
                {
                    await DecryptEntityAsync(entity, ct);
                    user = entity.ToModel(_partitioner);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One undecryptable/corrupt row must not fail the page — skip it (see ListAsync).
                    continue;
                }
                if (organizationId is not null &&
                    !string.Equals(user.OrganizationId, organizationId, StringComparison.Ordinal))
                    continue;

                results.Add(user);
            }

            nextToken = page.ContinuationToken;
            // The page cap bounds one call's work when a client-side filter (organizationId)
            // matches almost nothing — return a short page with a token rather than scanning the
            // whole tenant in a single request.
            if (results.Count >= count || nextToken is null || ++pagesConsumed >= 10)
                break;
        }

        return new UserPage(results, nextToken);
    }

    public async IAsyncEnumerable<string> EnumerateUserIdsAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        // Id-only stream for the cold-row backfill: select just the keys — no PII columns, so no per-row
        // decryption — and let the Tables SDK page via continuation tokens. O(N), unlike ListAsync's
        // offset re-scan that also decrypts every skipped row. One profile row per user.
        var range = _partitioner.RangeForEnv();
        var query = range is null
            ? usersTable.QueryAsync<TableEntity>(
                e => e.RowKey == UserEntity.ProfileRowKey,
                select: ["PartitionKey", "RowKey"], cancellationToken: ct)
            : usersTable.QueryAsync<TableEntity>(
                e => e.PartitionKey.CompareTo(range.Value.Low) >= 0
                     && e.PartitionKey.CompareTo(range.Value.High) < 0
                     && e.RowKey == UserEntity.ProfileRowKey,
                select: ["PartitionKey", "RowKey"], cancellationToken: ct);

        await foreach (var entity in query)
            yield return TableKey.UserIdOf(_partitioner.Strip(entity.PartitionKey));
    }

    public async IAsyncEnumerable<UserLoginState> EnumerateLoginStatesAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        // Same shape as EnumerateUserIdsAsync, projecting only the plaintext login-state columns —
        // no encrypted field is selected, so a whole-population retention sweep never touches Vault.
        string[] columns = ["PartitionKey", "RowKey", "CreatedAt", "LastLoginAt", "IsActive"];
        var range = _partitioner.RangeForEnv();
        var query = range is null
            ? usersTable.QueryAsync<TableEntity>(
                e => e.RowKey == UserEntity.ProfileRowKey,
                select: columns, cancellationToken: ct)
            : usersTable.QueryAsync<TableEntity>(
                e => e.PartitionKey.CompareTo(range.Value.Low) >= 0
                     && e.PartitionKey.CompareTo(range.Value.High) < 0
                     && e.RowKey == UserEntity.ProfileRowKey,
                select: columns, cancellationToken: ct);

        await foreach (var entity in query)
        {
            yield return new UserLoginState(
                TableKey.UserIdOf(_partitioner.Strip(entity.PartitionKey)),
                entity.GetDateTimeOffset("CreatedAt") ?? default,
                entity.GetDateTimeOffset("LastLoginAt"),
                entity.GetBoolean("IsActive") ?? true);
        }
    }

    public async Task<IReadOnlyList<AuthUser>> SearchAsync(
        string query, int maxResults = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        query = query.Trim();
        var results = new List<AuthUser>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Longer than a key can be, so it is no id and no address: a name is all it can still match.
        var canBeExact = query.Length <= TableKey.MaxLength;
        var idCanBeKey = TableKey.ForUserId(query).Length <= TableKey.MaxLength;

        // 1. Try exact userId match (point read)
        var byId = idCanBeKey ? await GetAsync(query, ct) : null;
        if (byId is not null && seen.Add(byId.Id))
            results.Add(byId);

        // 2. Try exact email match
        var byEmail = canBeExact ? await FindByEmailAsync(query, ct) : null;
        if (byEmail is not null && seen.Add(byEmail.Id))
            results.Add(byEmail);

        if (results.Count >= maxResults)
            return results;

        // 3. Prefix search — run email, first-name, and last-name range queries in parallel,
        //    then point-read the matching user ids (deduped) up to maxResults.
        var prefix = query.ToUpperInvariant();
        var prefixEnd = prefix + "\uffff";
        // For sandbox env, prefix the partition keys with "{env}|" so the range
        // queries stay within this env's slice of the shared sandbox tables.
        // Email prefix range scan works only on plaintext keys. With blind-index tokenization on, email keys
        // are unordered HMAC tokens so prefix search over them is impossible — email search degrades to exact
        // match (already handled above via FindByEmailAsync). Name prefix search is unaffected here.
        var emailLo = _partitioner.PK(TableKey.Encode(prefix));
        var emailHi = _partitioner.PK(TableKey.Encode(prefixEnd));

        // Tokenized: compute the (≤2) prefix-lookup tokens — email local-part and name — in ONE
        // round-trip instead of one per index; the three index queries below still run in parallel.
        string? localPrefixPk = null, namePrefixPk = null;
        if (_indexTokenized)
        {
            var batch = new TokenBatch(_tokenizer);
            Func<string>? localToken = null, nameToken = null;
            var local = LocalPartOf(prefix) ?? prefix;
            // Counted and cut in runes, exactly as NamePrefixesOf writes them (see TextPrefix). Cutting
            // at code unit 16 instead splits a surrogate pair, so the token looked up here is an HMAC
            // over a string the write side never produced.
            if (userEmailLocalPrefixesTable is not null && TextPrefix.RuneCount(local) >= NamePrefixMin)
                localToken = batch.Add(TextPrefix.Take(local, NamePrefixMax));
            if ((userFirstNamesTable ?? userLastNamesTable) is not null && TextPrefix.RuneCount(prefix) >= NamePrefixMin)
                nameToken = batch.Add(TextPrefix.Take(prefix, NamePrefixMax));
            await batch.RunAsync(ct);
            localPrefixPk = localToken is null ? null : _partitioner.PK(localToken());
            namePrefixPk = nameToken is null ? null : _partitioner.PK(nameToken());
        }

        // Tokenized: HMAC keys are unordered, so email prefix search uses the local-part prefix index
        // (exact-match on HMAC(prefix)). Off: the ordered range scan on the exact-email index works.
        var emailTask = _indexTokenized
            ? SearchEmailLocalPrefixAsync(localPrefixPk, maxResults, ct)
            : CollectUserIdsAsync(
                userEmailsTable.QueryAsync<UserEmailEntity>(
                    e => e.PartitionKey.CompareTo(emailLo) >= 0 && e.PartitionKey.CompareTo(emailHi) < 0,
                    cancellationToken: ct),
                e => e.UserId, maxResults, ct);

        // Name search needs a query of at least NamePrefixMin chars (admin search UIs enforce this).
        // SearchNameIndexAsync picks the scheme per row: legacy range scan when off, exact prefix-token
        // lookup (+ legacy fallback for un-backfilled rows) when tokenized. Email prefix search is dropped
        // when tokenized (unordered keys) — exact email match is handled above via FindByEmailAsync.
        var firstNameTask = SearchNameIndexAsync(userFirstNamesTable, namePrefixPk, prefix, prefixEnd, maxResults, ct);
        var lastNameTask = SearchNameIndexAsync(userLastNamesTable, namePrefixPk, prefix, prefixEnd, maxResults, ct);

        await Task.WhenAll(emailTask, firstNameTask, lastNameTask);

        // Interleave: email hits first, then first-name, then last-name. Point-read the deduped candidates
        // in parallel (each is an independent read + decrypt round-trip) instead of one at a time; every
        // candidate list is capped at maxResults, so the fan-out is bounded.
        var candidateIds = emailTask.Result.Concat(firstNameTask.Result).Concat(lastNameTask.Result)
            .Where(id => seen.Add(id)).ToList();
        var fetched = await Task.WhenAll(candidateIds.Select(id => GetAsync(id, ct)));
        foreach (var user in fetched)
        {
            if (user is null) continue;
            results.Add(user);
            if (results.Count >= maxResults)
                break;
        }

        return results;
    }

    public async Task<IReadOnlyList<AuthUser>> SearchByEmailDomainAsync(string domain, int maxResults = 50, CancellationToken ct = default)
    {
        if (userEmailDomainsTable is null || string.IsNullOrWhiteSpace(domain))
            return [];

        var normDomain = domain.Trim().ToUpperInvariant();
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        async Task CollectAsync(string pk)
        {
            if (ids.Count >= maxResults) return;
            var query = userEmailDomainsTable.QueryAsync<UserEmailDomainEntity>(e => e.PartitionKey == pk, cancellationToken: ct);
            await foreach (var e in query.WithCancellation(ct))
            {
                if (seen.Add(e.UserId)) ids.Add(e.UserId);
                if (ids.Count >= maxResults) break;
            }
        }

        var basePk = await DomainIndexPkAsync(normDomain, ct);
        // Members are bucketed, so fan out over the buckets (bounded by maxResults).
        for (var b = 0; b < DomainBuckets && ids.Count < maxResults; b++)
            await CollectAsync($"{basePk}-{b:x}");
        // Migration windows: unbucketed tokenized rows (pre-bucketing), then plaintext rows (pre-tokenization).
        await CollectAsync(basePk);
        if (_indexTokenized && ids.Count < maxResults)
            await CollectAsync(_partitioner.PK(TableKey.Encode(normDomain)));

        var results = new List<AuthUser>();
        foreach (var id in ids)
        {
            var user = await GetAsync(id, ct);
            if (user is not null)
                results.Add(user);
            if (results.Count >= maxResults)
                break;
        }
        return results;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A single-partition query — role membership is partitioned by role, so this reads exactly the
    /// rows it returns rather than scanning users and filtering. The index key is the role name
    /// itself (see <see cref="UserRoleEntity"/>), so there is no tokenizer round-trip and no
    /// migration window to search across.
    /// <para>
    /// A membership row whose user has since vanished is skipped rather than erroring: the index is a
    /// convenience over the user store, never the authority on who exists.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<AuthUser>> ListUsersInRoleAsync(string roleName, int maxResults = 200, CancellationToken ct = default)
    {
        if (userRolesTable is null)
            throw new NotSupportedException(
                "The role membership index is not configured on this store, so the users in a role cannot be listed.");

        if (string.IsNullOrWhiteSpace(roleName)) return [];

        var pk = _partitioner.PK(UserRoleEntity.Normalize(roleName));
        var ids = await CollectUserIdsAsync(
            userRolesTable.QueryAsync<UserRoleEntity>(e => e.PartitionKey == pk, cancellationToken: ct),
            e => e.UserId, maxResults, ct);

        var results = new List<AuthUser>(ids.Count);
        foreach (var id in ids)
        {
            var user = await GetAsync(id, ct);
            if (user is not null)
                results.Add(user);
        }
        return results;
    }

    private static async Task<List<string>> CollectUserIdsAsync<T>(
        Azure.AsyncPageable<T> query,
        Func<T, string> extractUserId,
        int cap,
        CancellationToken ct) where T : class
    {
        var ids = new List<string>();
        await foreach (var entity in query.WithCancellation(ct))
        {
            ids.Add(extractUserId(entity));
            if (ids.Count >= cap) break;
        }
        return ids;
    }

    /// <summary>
    /// Binds (clientId, externalId) to a user, refusing to take a binding another user already holds.
    /// </summary>
    /// <remarks>
    /// The row is a single (clientId, externalId) → userId mapping and it was written with a blind
    /// Replace, so assigning user B an externalId user A already held repointed it: A's own record still
    /// claimed the value, but the index — and therefore the connector's `externalId eq` lookup and its
    /// "update A" write — resolved to B. The SCIM endpoints now check first, but that is a
    /// check-then-act; the store is the only layer that can make it stick.
    /// </remarks>
    public async Task SetExternalIdAsync(string userId, string clientId, string externalId, CancellationToken ct = default)
    {
        var entity = UserExternalIdEntity.Create(clientId, externalId, userId);
        entity.PartitionKey = await ExternalIdIndexPkAsync(clientId, externalId, ct);

        var holder = await FindByEarlierExternalIdKeyAsync(clientId, externalId, ct);
        if (holder is not null && !string.Equals(holder.Id, userId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The externalId is already assigned to a different user.");

        try
        {
            await userExternalIdsTable.AddEntityAsync(entity, ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            // Re-asserting a user's own binding is ordinary (a retried sync, a no-op PUT) and must stay
            // idempotent; a different user holding it is the collision this exists to catch.
            var existing = await TryGetExternalIdUserIdAsync(entity.PartitionKey, ct);
            if (existing is not null && !string.Equals(existing, userId, StringComparison.Ordinal))
            {
                // A row naming an account that is gone (a delete before rows went with it) holds nothing.
                // Removed only as it was read, and written only into an empty place, so one claim of it wins.
                var taken = $"The externalId is already assigned to a different user ({entity.PartitionKey}).";
                if (await ExistsAsync(existing, ct))
                    throw new InvalidOperationException(taken);
                await TryDeleteExternalIdAsync(entity.PartitionKey, existing, ct);
                try
                {
                    await userExternalIdsTable.AddEntityAsync(entity, ct);
                }
                catch (RequestFailedException again) when (again.Status == 409)
                {
                    throw new InvalidOperationException(taken, again);
                }
            }
            else
            {
                await userExternalIdsTable.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct);
            }
        }

        await LogUpsertAsync("UserExternalIds", entity.PartitionKey, UserExternalIdEntity.LookupRowKey, ct);
    }

    public async Task RemoveExternalIdAsync(string userId, string clientId, string externalId, CancellationToken ct = default)
    {
        // Delete the tokenized row and, while tokenization is on, any legacy plaintext row too.
        var tokenPk = await ExternalIdIndexPkAsync(clientId, externalId, ct);
        await TryDeleteExternalIdAsync(tokenPk, userId, ct);
        if (_indexTokenized)
        {
            var plainPk = _partitioner.PK(TableKey.Encode($"{clientId}|{externalId}"));
            if (!string.Equals(plainPk, tokenPk, StringComparison.Ordinal))
                await TryDeleteExternalIdAsync(plainPk, userId, ct);
        }
        await TryDeleteEarlierExternalIdAsync(userId, clientId, externalId, ct);
    }

    // ── External-login index crypto (mirrors the email index) ──────────────────────────────────────
    // The lookup KEYS are blind-index tokens: forward PK = token(provider|providerKey), reverse RK =
    // "login|{token}". The recoverable VALUE columns (ProviderKey — a SAML NameId is usually an email — and
    // DisplayName — a person's name) are encrypted; Provider + UserId stay plaintext. All passthrough when
    // the tokenizer/cipher are the Null defaults, so the key stays the historical "{provider}|{providerKey}"
    // composite and columns stay plaintext (single-tenant hosts unchanged, and legacy rows keep resolving).
    //
    // The service refuses some characters in a key and caps its length, and the provider key is whatever the
    // IdP sends (DOMAIN\user). A key it would refuse is replaced by its digest; every reader takes Provider
    // and ProviderKey from the columns, never from the key.
    private async Task<string> LoginTokenAsync(string provider, string providerKey, CancellationToken ct)
        => LoginKey(await _tokenizer.TokenizeAsync($"{provider}|{providerKey}", ct));

    private const string HashedLoginKeyPrefix = "~sha256~";
    private const int MaxKeyLength = 1024;

    // A value that already starts with the digest prefix is digested too, so no raw key can name another
    // key's rows. The encoding throws on an unpaired surrogate: replacing it would map two keys to one digest.
    private string LoginKey(string key)
    {
        if (!key.StartsWith(HashedLoginKeyPrefix, StringComparison.Ordinal)
            && !key.Any(c => char.IsControl(c) || StorageKeyCharacters.IsKeyHostile(c))
            && _partitioner.PK(key).Length <= MaxKeyLength
            && LoginReverseRk(key).Length <= MaxKeyLength)
            return key;

        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetBytes(key);
        return HashedLoginKeyPrefix + Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static string LoginReverseRk(string token) => $"{UserLoginEntity.LoginRowKeyPrefix}{token}";

    private async Task EncryptLoginAsync(UserLoginEntity e, CancellationToken ct)
    {
        e.ProviderKey = await _cipher.ProtectAsync(e.ProviderKey, ct);
        if (!string.IsNullOrEmpty(e.DisplayName)) e.DisplayName = await _cipher.ProtectAsync(e.DisplayName, ct);
    }

    private async Task DecryptLoginAsync(UserLoginEntity e, CancellationToken ct)
    {
        e.ProviderKey = await _cipher.ResolveAsync(e.ProviderKey, ct);
        if (!string.IsNullOrEmpty(e.DisplayName)) e.DisplayName = await _cipher.ResolveAsync(e.DisplayName, ct);
    }

    private async Task<UserLoginEntity?> TryGetLoginAsync(string pk, CancellationToken ct)
    {
        try { return (await userLoginsTable.GetEntityAsync<UserLoginEntity>(pk, UserLoginEntity.LookupRowKey, cancellationToken: ct)).Value; }
        catch (RequestFailedException ex) when (ex.Status == 404) { return null; }
    }

    private async Task TryDeleteLoginAsync(string pk, string rk, CancellationToken ct)
    {
        if (tombstoneWriter is not null)
            await tombstoneWriter.WriteAsync("UserLogins", pk, rk, ct);
        try
        {
            await userLoginsTable.DeleteEntityAsync(pk, rk, cancellationToken: ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { }
    }

    /// <summary>
    /// Removes a sign-in link only while it names <paramref name="userId"/>: the subject may since have been
    /// linked to someone else, whose link this is then. The delete is recorded before it is made (F24e), is
    /// conditional on the ETag the owner was read at, and nothing on the row is decrypted to decide.
    /// </summary>
    private async Task DeleteOwnedLoginAsync(string pk, string userId, CancellationToken ct)
    {
        var recorded = false;
        for (var attempt = 0; attempt < ContendedWriteAttempts; attempt++)
        {
            // Once the delete is recorded, the read that may have to take it back outlives the caller.
            if (await TryGetLoginAsync(pk, recorded ? CancellationToken.None : ct) is not { } existing) return;
            if (!string.Equals(existing.UserId, userId, StringComparison.Ordinal))
            {
                // The log keeps one row per key, so ours now says a live link of theirs was deleted.
                if (recorded)
                    await LogUpsertAsync("UserLogins", pk, UserLoginEntity.LookupRowKey, CancellationToken.None);
                return;
            }

            if (tombstoneWriter is not null)
                await tombstoneWriter.WriteAsync("UserLogins", pk, UserLoginEntity.LookupRowKey, ct);
            recorded = true;
            try
            {
                await userLoginsTable.DeleteEntityAsync(pk, UserLoginEntity.LookupRowKey, existing.ETag, ct);
                return;
            }
            catch (RequestFailedException ex) when (ex.Status == 404) { return; }
            catch (RequestFailedException ex) when (ex.Status == 412) { }
        }

        // No attempt is left to read what refused the last delete.
        if (await TryGetLoginAsync(pk, CancellationToken.None) is { } left
            && !string.Equals(left.UserId, userId, StringComparison.Ordinal))
            await LogUpsertAsync("UserLogins", pk, UserLoginEntity.LookupRowKey, CancellationToken.None);

        throw new InvalidOperationException($"A login of user '{userId}' kept changing while being removed.");
    }

    public async Task AddLoginAsync(ExternalLoginInfo login, CancellationToken ct = default)
    {
        var token = await LoginTokenAsync(login.Provider, login.ProviderKey, ct);

        var forward = UserLoginEntity.FromModelForward(login);
        forward.PartitionKey = _partitioner.PK(token);           // tokenized lookup key

        var reverse = UserLoginEntity.FromModelReverse(login);
        reverse.PartitionKey = _partitioner.PK(TableKey.ForUserId(login.UserId));
        reverse.RowKey = LoginReverseRk(token);                  // "login|{token}"

        // Encrypt ProviderKey (+ DisplayName) ONCE and share the ciphertext across the forward and
        // reverse rows — one batch round-trip instead of four singles. Decrypt-equivalent: AES-GCM
        // ciphertext is randomized, but nothing requires the two rows' ciphertexts to differ.
        var toProtect = new List<string> { forward.ProviderKey };
        if (!string.IsNullOrEmpty(forward.DisplayName)) toProtect.Add(forward.DisplayName);
        var ciphertexts = await _cipher.ProtectManyAsync(toProtect, ct);
        forward.ProviderKey = reverse.ProviderKey = ciphertexts[0];
        if (ciphertexts.Count > 1) forward.DisplayName = reverse.DisplayName = ciphertexts[1];

        await userLoginsTable.UpsertEntityAsync(forward, TableUpdateMode.Replace, ct);
        await userLoginsTable.UpsertEntityAsync(reverse, TableUpdateMode.Replace, ct);
        await LogUpsertAsync("UserLogins", forward.PartitionKey, forward.RowKey, ct);
        await LogUpsertAsync("UserLogins", reverse.PartitionKey, reverse.RowKey, ct);
    }

    public async Task RemoveLoginAsync(string userId, string provider, string providerKey, CancellationToken ct = default)
    {
        var token = await LoginTokenAsync(provider, providerKey, ct);
        var reversePk = _partitioner.PK(TableKey.ForUserId(userId));

        await DeleteOwnedLoginAsync(_partitioner.PK(token), userId, ct);                        // forward
        await TryDeleteLoginAsync(reversePk, LoginReverseRk(token), ct);                        // reverse
        if (_indexTokenized)
        {
            // Also drop any not-yet-migrated legacy rows keyed on the plaintext composite.
            var legacy = LoginKey($"{provider}|{providerKey}");
            await DeleteOwnedLoginAsync(_partitioner.PK(legacy), userId, ct);
            await TryDeleteLoginAsync(reversePk, LoginReverseRk(legacy), ct);
        }
    }

    public async Task<ExternalLoginInfo?> FindLoginAsync(string provider, string providerKey, CancellationToken ct = default)
    {
        var token = await LoginTokenAsync(provider, providerKey, ct);
        var entity = await TryGetLoginAsync(_partitioner.PK(token), ct);
        // Migration-window fallback: a not-yet-re-keyed row still lives at its untokenized PK.
        if (entity is null && _indexTokenized)
            entity = await TryGetLoginAsync(_partitioner.PK(LoginKey($"{provider}|{providerKey}")), ct);
        if (entity is null) return null;
        await DecryptLoginAsync(entity, ct);
        return entity.ToModel();
    }

    public async Task<IReadOnlyList<ExternalLoginInfo>> GetLoginsAsync(string userId, CancellationToken ct = default)
    {
        var pk = _partitioner.PK(TableKey.ForUserId(userId));
        var results = new List<ExternalLoginInfo>();
        var query = userLoginsTable.QueryAsync<UserLoginEntity>(
            e => e.PartitionKey == pk && e.RowKey.CompareTo(UserLoginEntity.LoginRowKeyPrefix) >= 0
                 && e.RowKey.CompareTo("login\uffff") < 0,
            cancellationToken: ct);

        await foreach (var entity in query)
        {
            await DecryptLoginAsync(entity, ct);
            results.Add(entity.ToModel());
        }

        return results;
    }
}
