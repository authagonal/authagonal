using System.Runtime.CompilerServices;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Logging;
using Authagonal.SqlProvider.Sql;

namespace Authagonal.SqlProvider.Stores;

/// <summary>
/// SQL <see cref="IUserStore"/> — the largest store. Layout mirrors the other backends: a primary
/// "Users" table plus email / external-id / login indexes, optional first/last-name prefix indexes,
/// and optional email-domain + email-local-part-prefix indexes.
///
/// <para>
/// At-rest crypto goes through the same Core seams: the whole <see cref="AuthUser"/> document is
/// encrypted via <see cref="IFieldCipher"/>, and lookup keys become blind-index tokens via
/// <see cref="IIndexTokenizer"/> with a plaintext-key dual-read for rows written before tokenization
/// was switched on. Both default to passthrough, so an unconfigured host keeps a plain layout — and
/// the dual-read plus <see cref="ReindexUserAsync"/> are what let a running deployment turn
/// encryption on without downtime.
/// </para>
///
/// <para>
/// Non-PII fields the queries and login paths need are promoted to attributes: <c>org</c> and
/// <c>scimClient</c> back the list filters, <c>created</c>/<c>active</c> back the login-state scan,
/// and the mutable login-state group (<c>failedCount</c>, <c>lockoutEnd</c>, <c>lastLogin</c>,
/// <c>updated</c>, <c>pwd</c>, <c>lockEnabled</c>) is stamped attribute-only by
/// <see cref="RecordSuccessfulLoginAsync"/>/<see cref="RecordFailedLoginAsync"/> — the document is
/// neither read nor written, so zero cipher round-trips on the hot path — and overlaid onto the
/// document on read.
/// </para>
/// </summary>
public sealed class SqlUserStore(
    SqlTable users,
    SqlTable userEmails,
    SqlTable userLogins,
    SqlTable userExternalIds,
    SqlTable? userFirstNames,
    SqlTable? userLastNames,
    EnvPartitioner partitioner,
    IChangeWriter? tombstones = null,
    SqlTable? userEmailDomains = null,
    SqlTable? userEmailLocalPrefixes = null,
    IFieldCipher? fieldCipher = null,
    IIndexTokenizer? indexTokenizer = null) : IUserStore
{
    private const string Profile = "profile";
    private const string Lookup = "lookup";
    private const string LoginPrefix = "login|";
    // New on every write of an email index row, so a replacement can name the exact write it read.
    private const string Revision = "rev";

    /// <summary>Where a row the login migration had to leave behind is reported.</summary>
    public ILogger? Logger { get; init; }

    private readonly IFieldCipher _cipher = fieldCipher ?? NullFieldCipher.Instance;
    private readonly IIndexTokenizer _tokenizer = indexTokenizer ?? NullIndexTokenizer.Instance;
    // Tokenization "on" means dual-read fallbacks and per-prefix token rows; the Null default keeps
    // the plaintext key scheme byte-for-byte (same rule as the other backends).
    private readonly bool _indexTokenized = indexTokenizer is not null;

    // Same prefix-index bounds as the other stores: queries shorter than Min don't hit the index;
    // prefixes longer than Max match on their first Max chars.
    private const int NamePrefixMin = 2;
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
        => Authagonal.Core.Services.BlindIndexPadding.Pad(prefixes, value, NamePrefixCount);

    /// <summary>
    /// How many times a full-document write retries a row that keeps moving under it.
    /// </summary>
    /// <remarks>
    /// Generous on purpose: the writer it loses to is usually a login stamp, which an attacker in the
    /// reported password-reset race is free to generate in a tight loop. Giving up too early would hand
    /// them a way to fail an administrative write instead of merely reverting it, which is not an
    /// improvement. Each pass re-checks the caller's revision, so a long budget never lets a genuinely
    /// stale write through.
    /// </remarks>
    private const int ContendedWriteAttempts = 25;

    // An instance the caller built itself carries no token — refusing those would break the paths that
    // hand UpdateAsync a freshly constructed model — so an absent token means "unguarded", and only a
    // token that no longer describes the stored record is a conflict.
    private static bool IsStale(string? concurrencyToken, AuthUser stored)
        => concurrencyToken is { Length: > 0 }
           && !string.Equals(concurrencyToken, stored.ConcurrencyToken, StringComparison.Ordinal);

    // A domain's members are bucketed so one big-domain tenant doesn't funnel every index write into a
    // single partition. Must stay identical to the other backends' constants/hash so semantics (and
    // tests) agree. Bucket = stable FNV-1a of the userId (string.GetHashCode is not stable across
    // processes).
    private const int DomainBuckets = 16;

    private static int DomainBucketOf(string userId)
    {
        uint h = 2166136261u;
        foreach (var ch in userId) { h ^= ch; h *= 16777619u; }
        return (int)(h % (uint)DomainBuckets);
    }

    private static string Bucketed(string basePk, string userId) => $"{basePk}-{DomainBucketOf(userId):x}";

    private static string? Normalize(string? name)
        => string.IsNullOrWhiteSpace(name) ? null : name.Trim().ToUpperInvariant();

    private static string? DomainOf(string? normalizedEmail)
    {
        if (string.IsNullOrEmpty(normalizedEmail)) return null;
        var at = normalizedEmail.LastIndexOf('@');
        return at >= 0 && at < normalizedEmail.Length - 1 ? normalizedEmail[(at + 1)..] : null;
    }

    private static string? LocalPartOf(string? normalizedEmail)
    {
        if (string.IsNullOrEmpty(normalizedEmail)) return null;
        var at = normalizedEmail.IndexOf('@');
        var local = at > 0 ? normalizedEmail[..at] : normalizedEmail;
        return string.IsNullOrEmpty(local) ? null : local;
    }

    /// <remarks>
    /// Sliced on rune boundaries, not UTF-16 code units — see <see cref="TextPrefix"/> for why, and
    /// note that the read side (<see cref="SearchAsync"/>) has to slice the same way or the two
    /// halves of the index never meet.
    /// </remarks>
    private static IReadOnlyList<string> NamePrefixesOf(string normalizedName)
    {
        var boundaries = TextPrefix.Boundaries(normalizedName);

        if (boundaries.Count < NamePrefixMin) return PadToFixedCount([normalizedName], normalizedName);

        var hi = Math.Min(boundaries.Count, NamePrefixMax);
        var prefixes = new List<string>(NamePrefixCount);
        for (var runes = NamePrefixMin; runes <= hi; runes++)
            prefixes.Add(normalizedName[..boundaries[runes - 1]]);
        // Padded, like the Azure and AWS stores: an unpadded set writes one row per prefix, so the row
        // count in a dump equals the length of the name it indexed — the length channel the padding
        // exists to close. Only the short-name branch above was padded here, which left every name of
        // two runes or more leaking its length on this backend alone.
        return PadToFixedCount(prefixes, normalizedName);
    }

    // Collects every value a write needs tokens for and computes them in ONE TokenizeBatchAsync call
    // (one Vault HMAC round-trip in Cloud) instead of one call per index. Token COMPUTATION only —
    // write/delete ordering (write-before-delete) is unchanged.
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
            => _tokens = _values.Count == 0 ? [] : await tokenizer.TokenizeBatchAsync(_values, ct).ConfigureAwait(false);
    }

    private Func<IReadOnlyList<string>>? ReserveLocalPrefixTokens(TokenBatch batch, string? normalizedEmail)
    {
        if (userEmailLocalPrefixes is null || !_indexTokenized) return null;
        var local = LocalPartOf(normalizedEmail);
        return local is null ? null : batch.AddRange(NamePrefixesOf(local));
    }

    // A rename that keeps the start of a name shares prefix rows with the old one. Those were just
    // written for the new name, so they are not the old name's to remove.
    private static IReadOnlyList<string>? Without(IReadOnlyList<string>? old, IReadOnlyList<string>? kept)
        => old is null || kept is null ? old : old.Except(kept, StringComparer.Ordinal).ToList();

    private Func<IReadOnlyList<string>>? ReserveNameTokens(TokenBatch batch, SqlTable? table, string? normalizedName)
        => table is not null && normalizedName is not null && _indexTokenized
            ? batch.AddRange(NamePrefixesOf(normalizedName))
            : null;

    // Change-log capture for incremental backups — upsert-side mirror of the tombstone writes, same
    // table set as the other backends. Login-state-only stamps are deliberately NOT logged (hot path,
    // low-value fields; the periodic full-scan backstop covers them).
    private Task LogUpsertAsync(string changeTable, string pk, string sk, CancellationToken ct)
        => tombstones?.WriteUpsertAsync(changeTable, pk, sk, ct) ?? Task.CompletedTask;

    private Task LogUpsertBatchAsync(string changeTable, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct)
        => tombstones?.WriteUpsertBatchAsync(changeTable, keys, ct) ?? Task.CompletedTask;

    // ── document crypto + login-state overlay ────────────────────────────────────

    private async Task<SqlRow> UserRowAsync(AuthUser user, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(user, SqlJsonContext.Default.AuthUser);
        var row = new SqlRow(partitioner.PK(user.Id), Profile)
        {
            Data = await _cipher.ProtectAsync(json, ct).ConfigureAwait(false),
        };
        row.PutS("org", user.OrganizationId);
        row.PutS("scimClient", user.ScimProvisionedByClientId);
        // Non-PII projections: created/active back the login-state scan; the failedCount group is the
        // attribute-only login-stamp target (see Record*LoginAsync) and is overlaid on read. Every full
        // write stamps the whole group, which is the invariant the overlay and the stamps rely on.
        row.PutDate("created", user.CreatedAt);
        row.PutBool("active", user.IsActive);
        row.PutBool("lockEnabled", user.LockoutEnabled);
        row.PutN("failedCount", user.AccessFailedCount);
        row.PutDate("lockoutEnd", user.LockoutEnd);
        row.PutDate("lastLogin", user.LastLoginAt);
        row.PutDate("updated", user.UpdatedAt);
        row.PutS("pwd", user.PasswordHash);
        row.PutS("pwdPending", user.PendingPasswordHash);
        return row;
    }

    private async Task<AuthUser> ReadUserAsync(SqlRow row, CancellationToken ct)
    {
        // ResolveAsync passes plaintext JSON through unchanged, so rows written before encryption was
        // enabled keep deserializing — the lazy-migration contract shared with the other backends.
        var json = await _cipher.ResolveAsync(row.DataOrEmpty, ct).ConfigureAwait(false);
        var user = JsonSerializer.Deserialize(json, SqlJsonContext.Default.AuthUser)!;

        // Login-state overlay: Record*LoginAsync stamp only these attributes (never the document), so
        // when the marker is present the attributes are at least as new as the document.
        if (row.Has("failedCount"))
        {
            user.AccessFailedCount = (int)row.GetN("failedCount");
            user.LockoutEnd = row.GetDateOrNull("lockoutEnd");
            user.LastLoginAt = row.GetDateOrNull("lastLogin");
            if (row.GetDateOrNull("updated") is { } updated) user.UpdatedAt = updated;
            user.PasswordHash = row.GetS("pwd");
            user.PendingPasswordHash = row.GetS("pwdPending");
        }

        // The revision the caller is holding. UpdateAsync refuses a write whose token no longer matches
        // the stored state, so a stale snapshot cannot revert what landed in between.
        user.ConcurrencyToken = UserRevision.Of(user);
        return user;
    }

    // ── point reads ──────────────────────────────────────────────────────────────

    public async Task<AuthUser?> GetAsync(string userId, CancellationToken ct = default)
    {
        var row = await users.GetAsync(partitioner.PK(userId), Profile, ct: ct).ConfigureAwait(false);
        return row is null ? null : await ReadUserAsync(row, ct).ConfigureAwait(false);
    }

    public async Task<bool> ExistsAsync(string userId, CancellationToken ct = default)
        => await users.GetAsync(partitioner.PK(userId), Profile, includeData: false, ct).ConfigureAwait(false) is not null;

    public async Task<AuthUser?> FindByEmailAsync(string email, CancellationToken ct = default)
    {
        var normalized = email.ToUpperInvariant();
        // Blind-index point read on the tokenized key; during migration fall back to the plaintext key
        // for rows not yet backfilled (only meaningful while tokenization is on).
        var idx = await userEmails.GetAsync(
            partitioner.PK(await _tokenizer.TokenizeAsync(normalized, ct).ConfigureAwait(false)), Lookup, ct: ct).ConfigureAwait(false);
        if (idx is null && _indexTokenized)
            idx = await userEmails.GetAsync(partitioner.PK(normalized), Lookup, ct: ct).ConfigureAwait(false);
        return idx is null ? null : await GetAsync(idx.GetStr("userId"), ct).ConfigureAwait(false);
    }

    public async Task<AuthUser?> FindByExternalIdAsync(string clientId, string externalId, CancellationToken ct = default)
    {
        var composite = $"{clientId}|{externalId}";
        var idx = await userExternalIds.GetAsync(
            partitioner.PK(await _tokenizer.TokenizeAsync(composite, ct).ConfigureAwait(false)), Lookup, ct: ct).ConfigureAwait(false);
        if (idx is null && _indexTokenized)
            idx = await userExternalIds.GetAsync(partitioner.PK(composite), Lookup, ct: ct).ConfigureAwait(false);
        return idx is null ? null : await GetAsync(idx.GetStr("userId"), ct).ConfigureAwait(false);
    }

    // ── create / update / delete ─────────────────────────────────────────────────

    /// <summary>
    /// Insert-only: refuses to replace an existing user rather than silently overwriting one.
    /// </summary>
    /// <remarks>
    /// This used to be a plain <c>PutAsync</c> (<c>INSERT … ON CONFLICT DO UPDATE</c>), so creating a user
    /// whose id already existed replaced that account's password hash, roles, MFA flag and email wholesale.
    /// The Azure provider has always failed closed here via <c>AddEntityAsync</c> (409); the divergence bit
    /// hardest on the one call site that does not generate its own id — OIDC JIT federation with
    /// <c>UseUpstreamSubjectAsUserId</c>, where the id is the upstream <c>sub</c>.
    /// </remarks>
    public async Task CreateAsync(AuthUser user, CancellationToken ct = default)
    {
        // A random start, so a writer holding a version read from an earlier user under this id does not match this one.
        var inserted = await users.PutIfAbsentAsync(
            await UserRowAsync(user, ct).ConfigureAwait(false), Random.Shared.NextInt64(1, 1L << 52), ct).ConfigureAwait(false);
        if (!inserted)
            throw new InvalidOperationException(
                $"A user with id '{user.Id}' already exists. CreateAsync will not overwrite an existing user.");
        // Hand the caller the revision it now holds, so a create-then-update chain writes guarded
        // instead of falling back to an unguarded write.
        user.ConcurrencyToken = UserRevision.Of(user);
        // The profile row is durable from here. If a later write fails, take back every row written so
        // far: a profile without its indexes cannot be found by email, and an email row without its
        // profile keeps the address from ever being used again.
        var created = new CreatedRows();
        try
        {
            await LogUpsertAsync("Users", partitioner.PK(user.Id), Profile, ct).ConfigureAwait(false);
            await WriteProfileIndexesAsync(user.NormalizedEmail, Normalize(user.FirstName), Normalize(user.LastName), user.Id, dropLegacy: false, ct, created).ConfigureAwait(false);
        }
        catch
        {
            await RemoveCreatedRowsAsync(created, user.Id).ConfigureAwait(false);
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
    private async Task RemoveCreatedRowsAsync(CreatedRows created, string userId)
    {
        var ct = CancellationToken.None;
        foreach (var remove in created.Secondary)
        {
            try { await remove(ct).ConfigureAwait(false); }
            catch { }
        }

        if (created.Email is not null)
        {
            try { await created.Email(ct).ConfigureAwait(false); }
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
            if (tombstones is not null)
                await tombstones.WriteAsync("Users", partitioner.PK(userId), Profile, ct).ConfigureAwait(false);
        }
        catch { }

        try { await users.DeleteAsync(partitioner.PK(userId), Profile, ct).ConfigureAwait(false); }
        catch { }
    }

    // Removes an email lookup row only while it still names this user. The tombstone follows the delete,
    // as for the external-id index, so that one is never written for a row somebody else holds.
    private async Task DeleteOwnedEmailIndexAsync(string pk, string ownerUserId, CancellationToken ct)
    {
        if (!await userEmails.DeleteIfAttrEqualsAsync(pk, Lookup, "userId", ownerUserId, ct).ConfigureAwait(false))
            return;
        try
        {
            if (tombstones is not null)
                await tombstones.WriteAsync("UserEmails", pk, Lookup, ct).ConfigureAwait(false);
        }
        catch { }
    }

    /// <summary>
    /// Write the current-scheme profile-derived index rows — email lookup, email-domain, local-part
    /// prefixes, and first/last name prefixes. Shared by <see cref="CreateAsync"/> and
    /// <see cref="ReindexUserAsync"/>; <paramref name="dropLegacy"/> (the reindex path) also removes
    /// the matching plaintext-keyed rows once tokenization is on. Email is written before any legacy
    /// drop, so there is no lookup gap.
    /// </summary>
    private async Task WriteProfileIndexesAsync(
        string normalizedEmail, string? normalizedFirst, string? normalizedLast, string userId, bool dropLegacy, CancellationToken ct,
        CreatedRows? created = null)
    {
        var batch = new TokenBatch(_tokenizer);
        var emailToken = batch.Add(normalizedEmail);
        var domain = userEmailDomains is null ? null : DomainOf(normalizedEmail);
        var domainToken = domain is null ? null : batch.Add(domain);
        var localPrefixTokens = ReserveLocalPrefixTokens(batch, normalizedEmail);
        var firstTokens = ReserveNameTokens(batch, userFirstNames, normalizedFirst);
        var lastTokens = ReserveNameTokens(batch, userLastNames, normalizedLast);
        await batch.RunAsync(ct).ConfigureAwait(false);

        // Email lookup — claimed, not overwritten. See ClaimEmailIndexAsync.
        var emailPk = partitioner.PK(emailToken());
        // Each removal is noted before its write, so a write that only partly happened is covered too.
        if (created is not null)
            created.Email = c => DeleteOwnedEmailIndexAsync(emailPk, userId, c);
        if (created is null)
        {
            await ClaimEmailIndexAsync(emailPk, userId, ct).ConfigureAwait(false);
        }
        else
        {
            await ClaimEmailIndexForNewUserAsync(emailPk, userId, ct).ConfigureAwait(false);
            created.EmailClaimed = true;
        }
        if (dropLegacy && _indexTokenized)
        {
            var plainPk = partitioner.PK(normalizedEmail);
            if (!string.Equals(plainPk, emailPk, StringComparison.Ordinal))
                await TryDeleteRowAsync(userEmails, plainPk, Lookup, "UserEmails", ct).ConfigureAwait(false);
        }

        // Email-domain + local-part prefix indexes.
        if (domainToken is not null)
        {
            created?.Secondary.Add(c => DeleteDomainIndexAsync(domain!, domainToken(), userId, c));
            await WriteDomainIndexAsync(domainToken(), userId, ct).ConfigureAwait(false);
            if (dropLegacy && _indexTokenized)
            {
                var plainDomPk = partitioner.PK(domain!);
                if (!string.Equals(plainDomPk, partitioner.PK(domainToken()), StringComparison.Ordinal))
                {
                    await TryDeleteRowAsync(userEmailDomains!, Bucketed(plainDomPk, userId), userId, "UserEmailDomains", ct).ConfigureAwait(false);
                    await TryDeleteRowAsync(userEmailDomains!, plainDomPk, userId, "UserEmailDomains", ct).ConfigureAwait(false);
                }
            }
        }
        if (localPrefixTokens is not null)
        {
            created?.Secondary.Add(c => DeleteEmailLocalPrefixIndexAsync(localPrefixTokens(), userId, c));
            await WriteEmailLocalPrefixIndexAsync(localPrefixTokens(), userId, ct).ConfigureAwait(false);
        }

        // Name prefix indexes.
        if (normalizedFirst is not null && userFirstNames is not null)
        {
            created?.Secondary.Add(c => DeleteNameIndexAsync(userFirstNames, firstTokens?.Invoke(), normalizedFirst, userId, "UserFirstNames", c));
            await WriteNameIndexAsync(userFirstNames, firstTokens?.Invoke(), "UserFirstNames", normalizedFirst, userId, ct).ConfigureAwait(false);
            if (dropLegacy && _indexTokenized)
                await TryDeleteRowAsync(userFirstNames, LegacyNamePk(normalizedFirst), $"{normalizedFirst}|{userId}", "UserFirstNames", ct).ConfigureAwait(false);
        }
        if (normalizedLast is not null && userLastNames is not null)
        {
            created?.Secondary.Add(c => DeleteNameIndexAsync(userLastNames, lastTokens?.Invoke(), normalizedLast, userId, "UserLastNames", c));
            await WriteNameIndexAsync(userLastNames, lastTokens?.Invoke(), "UserLastNames", normalizedLast, userId, ct).ConfigureAwait(false);
            if (dropLegacy && _indexTokenized)
                await TryDeleteRowAsync(userLastNames, LegacyNamePk(normalizedLast), $"{normalizedLast}|{userId}", "UserLastNames", ct).ConfigureAwait(false);
        }
    }

    public async Task UpdateAsync(AuthUser user, CancellationToken ct = default)
    {
        // Read → check the caller's revision → conditional write, retried as a unit. The retry is for
        // this store's OWN microsecond window: a login stamp landing between the read and the write
        // loses the version race, and re-reading is safe because the caller's revision is re-checked
        // against the fresh row each time. Without it an ordinary sign-in would fail an unrelated
        // administrative write.
        AuthUser? old = null;
        var stored = false;
        // Version of the profile row as this call left it, for a conditional compensating revert.
        long? writtenVersion = null;
        for (var attempt = 0; attempt < ContendedWriteAttempts && !stored; attempt++)
        {
            if (attempt > 0) await Task.Delay(Random.Shared.Next(2, 12), ct).ConfigureAwait(false);

            // An update never creates: a row that is not there was deleted, and writing the caller's
            // snapshot back would restore the account with its password hash and roles.
            var row = await users.GetAsync(partitioner.PK(user.Id), Profile, ct: ct).ConfigureAwait(false)
                ?? throw new UserNotFoundException(user.Id);

            // Old plaintext values drive old-index-key removal.
            old = await ReadUserAsync(row, ct).ConfigureAwait(false);

            // The row is written whole, so a stale snapshot puts every column back as it stood when the
            // CALLER read — silently reverting a password reset and its security-stamp rotation, a
            // deactivation, a role revocation, an active lockout. The version check alone covered only
            // this store's read-to-write gap; the caller's is the one an admin reset actually races with
            // and the only one an attacker can widen by authenticating in a loop.
            if (IsStale(user.ConcurrencyToken, old))
                throw new InvalidOperationException(
                    $"Concurrent update to user '{user.Id}': the record changed between read and write. " +
                    "Re-read and retry.");

            // Someone writing between our read and our write costs an attempt. If they changed anything
            // that decides something, the revision check above turns the next pass into a refusal.
            stored = await users.PutIfVersionAsync(
                await UserRowAsync(user, ct).ConfigureAwait(false), row.Version, ct).ConfigureAwait(false);

            // The version this write produced, so a compensating revert below can be conditional on it.
            // PutIfVersionAsync increments on success.
            if (stored) writtenVersion = row.Version + 1;
        }

        if (!stored || old is null)
            throw new InvalidOperationException(
                $"Concurrent update to user '{user.Id}': the record kept changing between read and " +
                "write. Re-read and retry.");

        user.ConcurrencyToken = UserRevision.Of(user);
        await LogUpsertAsync("Users", partitioner.PK(user.Id), Profile, ct).ConfigureAwait(false);

        var emailChanged = !string.Equals(old.NormalizedEmail, user.NormalizedEmail, StringComparison.Ordinal);
        var localChanged = emailChanged && !string.Equals(LocalPartOf(old.NormalizedEmail), LocalPartOf(user.NormalizedEmail), StringComparison.Ordinal);
        var oldDomain = DomainOf(old.NormalizedEmail);
        var newDomain = DomainOf(user.NormalizedEmail);
        var domainChanged = emailChanged && !string.Equals(oldDomain, newDomain, StringComparison.Ordinal);
        var oldFirst = Normalize(old.FirstName);
        var newFirst = Normalize(user.FirstName);
        var firstChanged = userFirstNames is not null && !string.Equals(oldFirst, newFirst, StringComparison.Ordinal);
        var oldLast = Normalize(old.LastName);
        var newLast = Normalize(user.LastName);
        var lastChanged = userLastNames is not null && !string.Equals(oldLast, newLast, StringComparison.Ordinal);

        // Every index key the changed fields need — old-side and new-side — in one tokenizer round
        // trip, computed before any index write (a tokenizer throw leaves every existing lookup row
        // intact). Write-before-delete per field.
        var batch = new TokenBatch(_tokenizer);
        Func<string>? newEmailToken = null, oldEmailToken = null, newDomainToken = null, oldDomainToken = null;
        Func<IReadOnlyList<string>>? newLocalTokens = null, oldLocalTokens = null;
        if (emailChanged)
        {
            newEmailToken = batch.Add(user.NormalizedEmail);
            oldEmailToken = batch.Add(old.NormalizedEmail);
            if (localChanged)
            {
                newLocalTokens = ReserveLocalPrefixTokens(batch, user.NormalizedEmail);
                oldLocalTokens = ReserveLocalPrefixTokens(batch, old.NormalizedEmail);
            }
            if (domainChanged && userEmailDomains is not null)
            {
                newDomainToken = newDomain is null ? null : batch.Add(newDomain);
                oldDomainToken = oldDomain is null ? null : batch.Add(oldDomain);
            }
        }
        var newFirstTokens = firstChanged ? ReserveNameTokens(batch, userFirstNames, newFirst) : null;
        var oldFirstTokens = firstChanged ? ReserveNameTokens(batch, userFirstNames, oldFirst) : null;
        var newLastTokens = lastChanged ? ReserveNameTokens(batch, userLastNames, newLast) : null;
        var oldLastTokens = lastChanged ? ReserveNameTokens(batch, userLastNames, oldLast) : null;
        await batch.RunAsync(ct).ConfigureAwait(false);

        if (emailChanged)
        {
            // Write-before-delete, and the new binding is CLAIMED rather than written over: if another
            // user already holds this address the claim throws and the old binding is left alone, so the
            // caller's check-then-act gap cannot end in one user owning another's login identifier.
            //
            // The profile row is already committed by the time we get here, so a lost claim has to undo
            // it — the same trade CreateAsync makes, and it was missing on this path. Without it the
            // profile asserts an address whose index row names a DIFFERENT user: the account becomes
            // findable only by its old address while claiming the new one, and every gate that reads
            // user.Email rather than resolving through the index (forced-SSO domain matching,
            // AutoConfirmEmailDomains, anything keyed on the address) reads the address the claim just
            // refused. Losing the whole update is correct — the update failed, so none of it should stand.
            try
            {
                await ClaimEmailIndexAsync(partitioner.PK(newEmailToken!()), user.Id, ct).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    // Conditional on the version THIS call wrote, and update-only.
                    //
                    // It was an unconditional PutAsync of a snapshot, with the same two consequences as the
                    // Azure sibling: any write landing between our write and this revert was silently undone
                    // (IsActive, SecurityStamp, RolesJson, PasswordHash, an active lockout), and Put CREATES
                    // the row, so an account deleted during the window was resurrected with its password hash
                    // and roles. PutIfVersionAsync never inserts and matches on version, so a false return
                    // means someone else owns the row now — and doing nothing is strictly better than
                    // reverting their write.
                    if (writtenVersion is { } expected)
                    {
                        await users.PutIfVersionAsync(
                            await UserRowAsync(old, ct).ConfigureAwait(false), expected, ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Best effort. The claim failure is the one worth surfacing; reporting a cleanup
                    // failure instead would hide why the write was refused.
                }

                // A user deleted while this was being refused: a delete that read the new values left the old
                // ones' rows, and the old address would stay taken.
                try
                {
                    if (await users.GetAsync(partitioner.PK(user.Id), Profile, ct: CancellationToken.None).ConfigureAwait(false) is null)
                        await RemoveProfileIndexesAsync(ProfileIndexValues.Of(old), keep: null, user.Id, CancellationToken.None).ConfigureAwait(false);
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

            await DeleteEmailIndexAsync(old.NormalizedEmail, oldEmailToken!(), user.Id, ct).ConfigureAwait(false);

            if (localChanged)
            {
                if (newLocalTokens is not null) await WriteEmailLocalPrefixIndexAsync(newLocalTokens(), user.Id, ct).ConfigureAwait(false);
                if (oldLocalTokens is not null) await DeleteEmailLocalPrefixIndexAsync(Without(oldLocalTokens(), newLocalTokens?.Invoke())!, user.Id, ct).ConfigureAwait(false);
            }
            if (domainChanged)
            {
                if (newDomainToken is not null) await WriteDomainIndexAsync(newDomainToken(), user.Id, ct).ConfigureAwait(false);
                if (oldDomainToken is not null) await DeleteDomainIndexAsync(oldDomain!, oldDomainToken(), user.Id, ct).ConfigureAwait(false);
            }
        }

        if (firstChanged)
        {
            if (newFirst is not null) await WriteNameIndexAsync(userFirstNames!, newFirstTokens?.Invoke(), "UserFirstNames", newFirst, user.Id, ct).ConfigureAwait(false);
            if (oldFirst is not null) await DeleteNameIndexAsync(userFirstNames!, Without(oldFirstTokens?.Invoke(), newFirstTokens?.Invoke()), oldFirst, user.Id, "UserFirstNames", ct).ConfigureAwait(false);
        }
        if (lastChanged)
        {
            if (newLast is not null) await WriteNameIndexAsync(userLastNames!, newLastTokens?.Invoke(), "UserLastNames", newLast, user.Id, ct).ConfigureAwait(false);
            if (oldLast is not null) await DeleteNameIndexAsync(userLastNames!, Without(oldLastTokens?.Invoke(), newLastTokens?.Invoke()), oldLast, user.Id, "UserLastNames", ct).ConfigureAwait(false);
        }

        // A delete that landed while these rows were being written may have swept before some of them existed,
        // so they are removed here.
        if ((emailChanged || firstChanged || lastChanged)
            && await users.GetAsync(partitioner.PK(user.Id), Profile, ct: ct).ConfigureAwait(false) is null)
        {
            var removeWritten = await PlanIndexRemovalAsync(ProfileIndexValues.Of(user), keep: null, user.Id, ct).ConfigureAwait(false);
            await removeWritten().ConfigureAwait(false);
            throw new UserNotFoundException(user.Id);
        }
    }

    public async Task DeleteAsync(string userId, CancellationToken ct = default)
    {
        var pk = partitioner.PK(userId);
        // Every attempt's removals are kept: a change of address between two attempts leaves rows under either.
        var removals = new List<Func<Task>>();

        for (var attempt = 1; attempt <= ContendedWriteAttempts; attempt++)
        {
            var existing = await users.GetAsync(pk, Profile, ct: ct).ConfigureAwait(false);
            if (existing is null) break;

            var user = await ReadUserAsync(existing, ct).ConfigureAwait(false);
            var indexed = ProfileIndexValues.Of(user);

            var removeIndexes = await PlanIndexRemovalAsync(indexed, keep: null, userId, ct).ConfigureAwait(false);
            removals.Add(removeIndexes);
            await removeIndexes().ConfigureAwait(false);

            // The directory's binding goes with the account. Left behind it names nobody, refuses a later create
            // under that externalId, and would resolve to an account later made under the same id.
            if (user is { ScimProvisionedByClientId: { Length: > 0 } client, ExternalId: { Length: > 0 } externalId })
            {
                Func<Task> unbind = () => RemoveExternalIdAsync(userId, client, externalId, ct);
                removals.Add(unbind);
                await unbind().ConfigureAwait(false);
            }

            foreach (var login in await GetLoginsAsync(userId, ct).ConfigureAwait(false))
                await RemoveLoginAsync(userId, login.Provider, login.ProviderKey, ct).ConfigureAwait(false);

            // Tombstone-first (F24e): a crash between delete and tombstone would drop the delete from every
            // backup, and a restore would resurrect the (possibly GDPR-erased) account.
            // Repeated on every attempt: the change log keeps one row per key, so an update that beat the last
            // attempt has recorded an upsert over its delete.
            if (tombstones is not null)
                await tombstones.WriteAsync("Users", pk, Profile, ct).ConfigureAwait(false);

            // Delete only the profile the removals were planned from, so an update in between is read and
            // cleaned up too. The last attempt does not ask: failed sign-ins write this row as well, and must
            // not be able to hold a delete off.
            if (attempt == ContendedWriteAttempts)
                await users.DeleteAsync(pk, Profile, ct).ConfigureAwait(false);
            else if (await users.DeleteIfVersionAsync(pk, Profile, existing.Version, ct).ConfigureAwait(false))
                break;
        }

        // Sweep again: an update or the at-rest backfill may have written index rows while the profile still
        // existed. Any they write from here on, they remove themselves on finding the profile gone.
        foreach (var removeIndexes in removals)
            await removeIndexes().ConfigureAwait(false);
    }

    /// <summary>The profile values the derived index rows are keyed on, in plaintext.</summary>
    private sealed record ProfileIndexValues(string NormalizedEmail, string? First, string? Last)
    {
        public static ProfileIndexValues Of(AuthUser user) =>
            new(user.NormalizedEmail, Normalize(user.FirstName), Normalize(user.LastName));
    }

    /// <summary>
    /// Removes the index rows <paramref name="indexed"/> describes that <paramref name="keep"/> does not
    /// also describe; every one of them when <paramref name="keep"/> is null (the user is gone). The email
    /// row is removed only while it still names this user.
    /// </summary>
    private async Task RemoveProfileIndexesAsync(
        ProfileIndexValues indexed, ProfileIndexValues? keep, string userId, CancellationToken ct)
        => await (await PlanIndexRemovalAsync(indexed, keep, userId, ct).ConfigureAwait(false))().ConfigureAwait(false);

    /// <summary>
    /// Computes the index keys once, and returns the removal itself so a caller can run it more than once.
    /// </summary>
    private async Task<Func<Task>> PlanIndexRemovalAsync(
        ProfileIndexValues indexed, ProfileIndexValues? keep, string userId, CancellationToken ct)
    {
        var dropEmail = keep is null || !string.Equals(indexed.NormalizedEmail, keep.NormalizedEmail, StringComparison.Ordinal);
        var dropFirst = indexed.First is not null && userFirstNames is not null
            && (keep is null || !string.Equals(indexed.First, keep.First, StringComparison.Ordinal));
        var dropLast = indexed.Last is not null && userLastNames is not null
            && (keep is null || !string.Equals(indexed.Last, keep.Last, StringComparison.Ordinal));

        var batch = new TokenBatch(_tokenizer);
        var emailToken = dropEmail ? batch.Add(indexed.NormalizedEmail) : null;
        var domain = !dropEmail || userEmailDomains is null ? null : DomainOf(indexed.NormalizedEmail);
        var domainToken = domain is null ? null : batch.Add(domain);
        var localPrefixTokens = dropEmail ? ReserveLocalPrefixTokens(batch, indexed.NormalizedEmail) : null;
        var firstTokens = dropFirst ? ReserveNameTokens(batch, userFirstNames, indexed.First) : null;
        var lastTokens = dropLast ? ReserveNameTokens(batch, userLastNames, indexed.Last) : null;
        await batch.RunAsync(ct).ConfigureAwait(false);

        return async () =>
        {
            if (emailToken is not null)
            {
                // Tokenized row + any legacy plaintext row, each only while it names this user.
                var tokenPk = partitioner.PK(emailToken());
                await TryDeleteOwnedEmailIndexAsync(tokenPk, userId, ct).ConfigureAwait(false);
                var plainPk = partitioner.PK(indexed.NormalizedEmail);
                if (_indexTokenized && !string.Equals(plainPk, tokenPk, StringComparison.Ordinal))
                    await TryDeleteOwnedEmailIndexAsync(plainPk, userId, ct).ConfigureAwait(false);
            }
            if (domainToken is not null)
                await DeleteDomainIndexAsync(domain!, domainToken(), userId, ct).ConfigureAwait(false);
            if (localPrefixTokens is not null)
                await DeleteEmailLocalPrefixIndexAsync(localPrefixTokens(), userId, ct).ConfigureAwait(false);

            if (dropFirst)
                await DeleteNameIndexAsync(userFirstNames!, firstTokens?.Invoke(), indexed.First!, userId, "UserFirstNames", ct).ConfigureAwait(false);
            if (dropLast)
                await DeleteNameIndexAsync(userLastNames!, lastTokens?.Invoke(), indexed.Last!, userId, "UserLastNames", ct).ConfigureAwait(false);
        };
    }

    private async Task TryDeleteOwnedEmailIndexAsync(string pk, string ownerUserId, CancellationToken ct)
    {
        // The tombstone follows the delete here, unlike TryDeleteRowAsync: one written for a row another
        // user owns would delete their live binding on restore.
        if (!await userEmails.DeleteIfAttrEqualsAsync(pk, Lookup, "userId", ownerUserId, ct).ConfigureAwait(false))
            return;
        if (tombstones is not null)
            await tombstones.WriteAsync("UserEmails", pk, Lookup, ct).ConfigureAwait(false);
    }

    // ── login-state stamps (attribute-only; no document rewrite, no cipher round-trips) ──

    public async Task RecordSuccessfulLoginAsync(string userId, string? rehashedPassword = null, CancellationToken ct = default)
    {
        var pk = partitioner.PK(userId);
        var stamped = await users.UpdateAttrsAsync(pk, Profile, row =>
        {
            // A row missing the promoted group can only come from outside this store (a restore that
            // wrote raw rows). Stamping it partially would leave the overlay reading half-populated
            // attributes — and clearing the password hash with them — so bail out and rewrite the whole
            // profile below instead.
            if (!row.Has("failedCount")) return false;

            var now = DateTimeOffset.UtcNow;
            row.PutN("failedCount", 0);
            row.Attrs.Remove("lockoutEnd");
            row.PutDate("lastLogin", now);
            row.PutDate("updated", now);
            if (rehashedPassword is not null) row.PutS("pwd", rehashedPassword);
            return true;
        }, ct: ct).ConfigureAwait(false);

        if (stamped) return;

        var profile = await users.GetAsync(pk, Profile, ct: ct).ConfigureAwait(false);
        if (profile is null) return; // deleted between auth and stamp — nothing to record
        var user = await ReadUserAsync(profile, ct).ConfigureAwait(false);
        user.AccessFailedCount = 0;
        user.LockoutEnd = null;
        user.LastLoginAt = DateTimeOffset.UtcNow;
        user.UpdatedAt = DateTimeOffset.UtcNow;
        if (rehashedPassword is not null) user.PasswordHash = rehashedPassword;
        // Conditional, never an upsert: a lost race drops the stamp rather than undoing the other write.
        await users.PutIfVersionAsync(await UserRowAsync(user, ct).ConfigureAwait(false), profile.Version, ct).ConfigureAwait(false);
    }

    /// <remarks>
    /// The version of the row whose hash was compared guards the write, which is an update only, so a password
    /// changed or a user deleted in between refuses it and the next pass sees why. The profile is written whole,
    /// which keeps the hash in the document and the one promoted beside it the same.
    /// </remarks>
    public async Task RecordPasswordRehashAsync(
        string userId, string verifiedPasswordHash, string rehashedPassword, CancellationToken ct = default)
    {
        var pk = partitioner.PK(userId);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var row = await users.GetAsync(pk, Profile, ct: ct).ConfigureAwait(false);
            if (row is null) return;

            var user = await ReadUserAsync(row, ct).ConfigureAwait(false);
            if (!string.Equals(user.PasswordHash, verifiedPasswordHash, StringComparison.Ordinal)) return;
            user.PasswordHash = rehashedPassword;
            user.UpdatedAt = DateTimeOffset.UtcNow;

            if (await users.UpdateIfVersionAsync(
                    await UserRowAsync(user, ct).ConfigureAwait(false), row.Version, ct).ConfigureAwait(false))
            {
                await LogUpsertAsync("Users", pk, Profile, ct).ConfigureAwait(false);
                return;
            }
        }

        // Sustained contention. The old hash still verifies, so the next sign-in tries again.
    }

    public async Task<bool> RecordFailedLoginAsync(string userId, int maxAttempts, TimeSpan lockoutDuration, CancellationToken ct = default)
    {
        var pk = partitioner.PK(userId);
        const int attempts = 5;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            // The database does the increment in one statement, so concurrent failures are all counted.
            var count = await users.CountFailedLoginAsync(
                pk, Profile, maxAttempts, DateTimeOffset.UtcNow.Add(lockoutDuration), ct).ConfigureAwait(false);
            if (count is not null) return count == 0;

            // No row, or one without the promoted group. In the second case rewrite the profile, only if it
            // is still unchanged, so that the group exists, and count against that.
            var row = await users.GetAsync(pk, Profile, ct: ct).ConfigureAwait(false);
            if (row is null) return false;
            if (row.Has("failedCount") && row.Has("lockEnabled")) continue;

            var user = await ReadUserAsync(row, ct).ConfigureAwait(false);
            await users.UpdateIfVersionAsync(await UserRowAsync(user, ct).ConfigureAwait(false), row.Version, ct).ConfigureAwait(false);
        }

        throw new FailedLoginNotRecordedException(userId, attempts);
    }

    // ── listing ──────────────────────────────────────────────────────────────────

    public Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> ListAsync(
        string? organizationId, int startIndex, int count, CancellationToken ct = default)
        => PageProfilesAsync(
            SqlFilters.Config(partitioner, Profile), startIndex, count,
            u => organizationId is null || string.Equals(u.OrganizationId, organizationId, StringComparison.Ordinal), ct);

    public Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> ListByScimClientAsync(
        string scimClientId, int startIndex, int count, CancellationToken ct = default)
        => PageProfilesAsync(
            SqlFilters.Config(partitioner, Profile).WithAttr("scimClient", scimClientId), startIndex, count, _ => true, ct);

    public Task<UserPage> ListPageAsync(string? organizationId, int count, string? continuationToken, CancellationToken ct = default)
        => ReadPageAsync(
            SqlFilters.Config(partitioner, Profile),
            u => organizationId is null || string.Equals(u.OrganizationId, organizationId, StringComparison.Ordinal),
            count, continuationToken, ct);

    public Task<UserPage> ListByScimClientPageAsync(string scimClientId, int count, string? continuationToken, CancellationToken ct = default)
        => ReadPageAsync(
            SqlFilters.Config(partitioner, Profile).WithAttr("scimClient", scimClientId), _ => true, count, continuationToken, ct);

    // Native-continuation cursor page: resumes the scan from the token's key, so page N costs one page
    // instead of re-walking (and re-decrypting) every skipped row — the exact O(N²) the offset
    // emulation had. The page cap bounds one call's work when a client-side filter matches almost
    // nothing.
    private async Task<UserPage> ReadPageAsync(
        SqlKeyFilter filter, Func<AuthUser, bool> keep, int count, string? continuationToken, CancellationToken ct)
    {
        var results = new List<AuthUser>();
        var token = continuationToken;
        var pagesConsumed = 0;

        while (true)
        {
            // The caller's count is a page-size HINT (see IUserStore.ListPageAsync), and it became the scan
            // page size verbatim — so ?count=10000000 on the admin listing asked the database for ten
            // million rows, and decrypted every one, in a single call. Clamped at both ends: the floor
            // keeps a filtered scan from crawling, the ceiling keeps one call's working set bounded.
            var (rows, next) = await users.ScanPageAsync(filter, token, Math.Clamp(count, 25, 500), ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                AuthUser user;
                try
                {
                    user = await ReadUserAsync(row, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    continue; // one undecryptable/corrupt row must not fail the page
                }
                if (keep(user)) results.Add(user);
            }

            token = next;
            if (token is null) break;
            if (results.Count >= count || ++pagesConsumed >= 10) break;
        }

        return new UserPage(results, token);
    }

    private async Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> PageProfilesAsync(
        SqlKeyFilter filter, int startIndex, int count, Func<AuthUser, bool> keep, CancellationToken ct)
    {
        var results = new List<AuthUser>();
        var skipped = 0;
        var start = Math.Max(0, startIndex);

        await foreach (var row in users.QueryAsync(filter, ct).ConfigureAwait(false))
        {
            var user = await ReadUserAsync(row, ct).ConfigureAwait(false);
            if (!keep(user)) continue;
            if (skipped < start) { skipped++; continue; }
            results.Add(user);
            if (results.Count > count) break; // one extra → hasMore
        }

        var hasMore = results.Count > count;
        if (hasMore) results.RemoveAt(results.Count - 1);
        return (results, hasMore);
    }

    // ── whole-population streams ─────────────────────────────────────────────────

    public async IAsyncEnumerable<string> EnumerateUserIdsAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        // Key-only projection — the document column is not selected, so no ciphertext is read and
        // nothing is decrypted, and the walk is O(N) rather than the offset re-scan's O(N²).
        var filter = SqlFilters.Config(partitioner, Profile) with { IncludeData = false };
        await foreach (var row in users.QueryAsync(filter, ct).ConfigureAwait(false))
            yield return partitioner.Strip(row.Pk);
    }

    public async IAsyncEnumerable<UserLoginState> EnumerateLoginStatesAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var filter = SqlFilters.Config(partitioner, Profile) with { IncludeData = false };
        await foreach (var row in users.QueryAsync(filter, ct).ConfigureAwait(false))
        {
            var id = partitioner.Strip(row.Pk);
            if (row.Has("created"))
            {
                yield return new UserLoginState(id, row.GetDate("created"), row.GetDateOrNull("lastLogin"), row.GetBool("active"));
                continue;
            }
            // A row without the promoted group (an out-of-band restore) — fall back to the document.
            var user = await GetAsync(id, ct).ConfigureAwait(false);
            if (user is not null)
                yield return new UserLoginState(id, user.CreatedAt, user.LastLoginAt, user.IsActive);
        }
    }

    // ── search ───────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<AuthUser>> SearchAsync(string query, int maxResults = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        query = query.Trim();

        // A search term is free text off an admin/API request and it goes on to build key ranges. One
        // that is not well-formed UTF-16 — a lone surrogate, trivially typed as %ED%A0%80 — matches no
        // stored key (none can hold one) and previously cost a full range scan to establish that,
        // because the prefix had no computable upper bound. Refuse it at the door.
        if (!TextPrefix.IsWellFormed(query)) return [];

        var results = new List<AuthUser>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var byId = await GetAsync(query, ct).ConfigureAwait(false);
        if (byId is not null && seen.Add(byId.Id)) results.Add(byId);

        var byEmail = await FindByEmailAsync(query, ct).ConfigureAwait(false);
        if (byEmail is not null && seen.Add(byEmail.Id)) results.Add(byEmail);

        if (results.Count >= maxResults) return results;

        var prefix = query.ToUpperInvariant();

        // Tokenized: compute the (≤2) prefix-lookup tokens — email local-part and name — in one round
        // trip. HMAC keys are unordered, so email prefix search uses the local-part prefix index; with
        // tokenization off, the ordered prefix scan on the exact-email index works.
        string? localPrefixPk = null, namePrefixPk = null;
        if (_indexTokenized)
        {
            var batch = new TokenBatch(_tokenizer);
            Func<string>? localToken = null, nameToken = null;
            var local = LocalPartOf(prefix) ?? prefix;
            // Counted and cut in runes, exactly as NamePrefixesOf writes them. Cutting at code unit 16
            // instead splits a surrogate pair, so the token this looks up is an HMAC over a string the
            // write side never produced — a search for an emoji-bearing name silently found nothing.
            if (userEmailLocalPrefixes is not null && TextPrefix.RuneCount(local) >= NamePrefixMin)
                localToken = batch.Add(TextPrefix.Take(local, NamePrefixMax));
            if ((userFirstNames ?? userLastNames) is not null && TextPrefix.RuneCount(prefix) >= NamePrefixMin)
                nameToken = batch.Add(TextPrefix.Take(prefix, NamePrefixMax));
            await batch.RunAsync(ct).ConfigureAwait(false);
            localPrefixPk = localToken is null ? null : partitioner.PK(localToken());
            namePrefixPk = nameToken is null ? null : partitioner.PK(nameToken());
        }

        var emailTask = _indexTokenized
            ? CollectPartitionUserIdsAsync(userEmailLocalPrefixes, localPrefixPk, maxResults, ct)
            : CollectAsync(userEmails.QueryAsync(
                new SqlKeyFilter { Sk = Lookup, PkPrefix = partitioner.PK(prefix) }, ct), maxResults, ct);

        var firstTask = SearchNameIndexAsync(userFirstNames, namePrefixPk, prefix, maxResults, ct);
        var lastTask = SearchNameIndexAsync(userLastNames, namePrefixPk, prefix, maxResults, ct);

        await Task.WhenAll(emailTask, firstTask, lastTask).ConfigureAwait(false);

        var candidateIds = emailTask.Result.Concat(firstTask.Result).Concat(lastTask.Result)
            .Where(id => seen.Add(id)).ToList();
        var fetched = await Task.WhenAll(candidateIds.Select(id => GetAsync(id, ct))).ConfigureAwait(false);
        foreach (var user in fetched)
        {
            if (user is null) continue;
            results.Add(user);
            if (results.Count >= maxResults) break;
        }

        return results;
    }

    public async Task<IReadOnlyList<AuthUser>> SearchByEmailDomainAsync(string domain, int maxResults = 50, CancellationToken ct = default)
    {
        if (userEmailDomains is null || string.IsNullOrWhiteSpace(domain)) return [];

        var normDomain = domain.Trim().ToUpperInvariant();
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        async Task CollectPartitionAsync(string pk)
        {
            if (ids.Count >= maxResults) return;
            await foreach (var row in userEmailDomains.QueryPartitionAsync(pk, ct).ConfigureAwait(false))
            {
                if (seen.Add(row.GetStr("userId"))) ids.Add(row.GetStr("userId"));
                if (ids.Count >= maxResults) break;
            }
        }

        var basePk = partitioner.PK(await _tokenizer.TokenizeAsync(normDomain, ct).ConfigureAwait(false));
        for (var b = 0; b < DomainBuckets && ids.Count < maxResults; b++)
            await CollectPartitionAsync($"{basePk}-{b:x}").ConfigureAwait(false);
        // Migration windows: unbucketed tokenized rows, then plaintext rows (pre-tokenization).
        await CollectPartitionAsync(basePk).ConfigureAwait(false);
        if (_indexTokenized && ids.Count < maxResults)
            await CollectPartitionAsync(partitioner.PK(normDomain)).ConfigureAwait(false);

        var results = new List<AuthUser>();
        foreach (var id in ids)
        {
            var user = await GetAsync(id, ct).ConfigureAwait(false);
            if (user is not null) results.Add(user);
            if (results.Count >= maxResults) break;
        }
        return results;
    }

    // Collect userIds whose name starts with `prefix`. Tokenized: exact-match on the prefix token, plus
    // the plaintext range scan for migration-window rows. Off: the plaintext scheme only.
    private async Task<List<string>> SearchNameIndexAsync(SqlTable? table, string? tokenPk, string prefix, int maxResults, CancellationToken ct)
    {
        if (table is null || TextPrefix.RuneCount(prefix) < NamePrefixMin) return [];

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (tokenPk is not null)
        {
            await foreach (var row in table.QueryPartitionAsync(tokenPk, ct).ConfigureAwait(false))
            {
                if (seen.Add(row.GetStr("userId"))) ids.Add(row.GetStr("userId"));
                if (ids.Count >= maxResults) break;
            }
            if (ids.Count >= maxResults) return ids;
        }

        // Plaintext scheme (the only scheme when tokenization is off): 2-char bucket partition,
        // sk = "{name}|{userId}", prefix via a sort-key range.
        var filter = SqlKeyFilter.Partition(LegacyNamePk(prefix)) with { SkPrefix = prefix };
        await foreach (var row in table.QueryAsync(filter, ct).ConfigureAwait(false))
        {
            if (seen.Add(row.GetStr("userId"))) ids.Add(row.GetStr("userId"));
            if (ids.Count >= maxResults) break;
        }
        return ids;
    }

    private async Task<List<string>> CollectPartitionUserIdsAsync(SqlTable? table, string? pk, int cap, CancellationToken ct)
    {
        if (table is null || pk is null) return [];
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var row in table.QueryPartitionAsync(pk, ct).ConfigureAwait(false))
        {
            if (seen.Add(row.GetStr("userId"))) ids.Add(row.GetStr("userId"));
            if (ids.Count >= cap) break;
        }
        return ids;
    }

    private static async Task<List<string>> CollectAsync(IAsyncEnumerable<SqlRow> query, int cap, CancellationToken ct)
    {
        var ids = new List<string>();
        await foreach (var row in query.WithCancellation(ct).ConfigureAwait(false))
        {
            ids.Add(row.GetStr("userId"));
            if (ids.Count >= cap) break;
        }
        return ids;
    }

    // ── reindex + migrations (the cold-row encryption backfill surface) ─────────

    public async Task ReindexUserAsync(string userId, CancellationToken ct = default)
    {
        var pk = partitioner.PK(userId);
        // What this call last wrote index rows for, so rows for a value that has since gone can be removed.
        ProfileIndexValues? written = null;

        // Re-read and retry rather than skip on a lost race: a login stamp moves the version without
        // protecting or indexing anything, and UpdateAsync indexes only the fields it changed.
        for (var attempt = 0; attempt < ContendedWriteAttempts; attempt++)
        {
            if (attempt > 0) await Task.Delay(Random.Shared.Next(2, 12), ct).ConfigureAwait(false);

            var row = await users.GetAsync(pk, Profile, ct: ct).ConfigureAwait(false);
            if (row is null)
            {
                if (written is not null) await RemoveProfileIndexesAsync(written, keep: null, userId, ct).ConfigureAwait(false);
                return;
            }

            var user = await ReadUserAsync(row, ct).ConfigureAwait(false);
            var current = ProfileIndexValues.Of(user);
            if (written is not null) await RemoveProfileIndexesAsync(written, current, userId, ct).ConfigureAwait(false);

            // 1. Re-write the profile under the current cipher (plaintext → ciphertext; idempotent), only if
            //    the row is still the one read: an unconditional write would revert a concurrent
            //    deactivation or password change, and re-create a deleted user.
            if (!await users.PutIfVersionAsync(await UserRowAsync(user, ct).ConfigureAwait(false), row.Version, ct).ConfigureAwait(false))
                continue;
            await LogUpsertAsync("Users", pk, Profile, ct).ConfigureAwait(false);

            // 2. Rewrite the profile-derived indexes under the current keys, dropping the old rows.
            await WriteProfileIndexesAsync(
                current.NormalizedEmail, current.First, current.Last, userId, dropLegacy: true, ct).ConfigureAwait(false);
            written = current;

            // The rows just written must not outlive a delete or a change that landed while writing them.
            var after = await users.GetAsync(pk, Profile, ct: ct).ConfigureAwait(false);
            if (after is null) continue;
            if (after.Version == row.Version + 1) return;
            if (ProfileIndexValues.Of(await ReadUserAsync(after, ct).ConfigureAwait(false)) == written) return;
        }

        throw new InvalidOperationException(
            $"User '{userId}' kept changing while being re-indexed. Run the backfill again.");
    }

    public async Task<int> MigrateExternalIdIndexAsync(bool dryRun, CancellationToken ct = default)
    {
        if (!_indexTokenized) return 0;

        var count = 0;
        await foreach (var row in userExternalIds.QueryAsync(SqlFilters.Config(partitioner, Lookup), ct).ConfigureAwait(false))
        {
            var composite = partitioner.Strip(row.Pk);
            if (!composite.Contains('|')) continue; // already a token (tokens are hex — never contain '|')
            count++;
            if (dryRun) continue;

            var tokenPk = partitioner.PK(await _tokenizer.TokenizeAsync(composite, ct).ConfigureAwait(false));
            if (string.Equals(tokenPk, row.Pk, StringComparison.Ordinal)) continue; // defensive
            await userExternalIds.PutAsync(LookupRow(tokenPk, row.GetStr("userId")), ct).ConfigureAwait(false);
            await LogUpsertAsync("UserExternalIds", tokenPk, Lookup, ct).ConfigureAwait(false);
            await DeleteOwnedExternalIdAsync(row.Pk, row.GetStr("userId"), ct).ConfigureAwait(false);
        }
        return count;
    }

    public async Task<int> MigrateUserLoginsAsync(bool dryRun, CancellationToken ct = default)
    {
        if (!_indexTokenized) return 0;

        var count = 0;
        await foreach (var row in userLogins.QueryAsync(SqlFilters.Env(partitioner), ct).ConfigureAwait(false))
        {
            var sk = row.Sk;
            var isForward = sk == Lookup;
            var isReverse = sk.StartsWith(LoginPrefix, StringComparison.Ordinal);
            if (!isForward && !isReverse) continue;

            // Legacy iff the key still carries the plaintext composite (contains '|'); a token is hex.
            var legacy = isForward
                ? partitioner.Strip(row.Pk).Contains('|')
                : sk[LoginPrefix.Length..].Contains('|');
            if (!legacy) continue;
            // The key of a legacy row is plaintext, but its columns are ciphertext when a cipher was on before
            // the tokenizer. The token is of the plaintext.
            ExternalLoginInfo login;
            try
            {
                login = await ReadLoginAsync(row, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // The row key holds the provider key and the cipher's message may too, so neither is logged.
                Logger?.LogWarning(
                    "Login of user {UserId} at provider {Provider} was not migrated: it could not be decrypted "
                    + "({Error}).", row.GetStr("userId"), row.GetStr("provider"), ex.GetType().Name);
                continue;
            }
            count++;
            if (dryRun) continue;

            var token = await _tokenizer.TokenizeAsync($"{login.Provider}|{login.ProviderKey}", ct).ConfigureAwait(false);
            // A list entry for a subject that is someone else's now is dropped, not carried over.
            if (isReverse)
            {
                var link = await userLogins.GetAsync(partitioner.PK(token), Lookup, ct: ct).ConfigureAwait(false)
                    ?? await userLogins.GetAsync(partitioner.PK(sk[LoginPrefix.Length..]), Lookup, ct: ct).ConfigureAwait(false);
                if (link is not null && link.GetStr("userId") != login.UserId)
                {
                    await TryDeleteRowAsync(userLogins, row.Pk, sk, "UserLogins", ct).ConfigureAwait(false);
                    continue;
                }
            }
            var moved = await EncryptedLoginRowAsync(
                isForward ? partitioner.PK(token) : row.Pk,
                isForward ? Lookup : $"{LoginPrefix}{token}",
                login, ct).ConfigureAwait(false);
            // Write new first, and only where there is none: a row already under the token is newer than this one.
            // One for the same user is recorded too, as an earlier run may have stopped between the two.
            if (await userLogins.PutIfAbsentAsync(moved, ct).ConfigureAwait(false)
                || (await userLogins.GetAsync(moved.Pk, moved.Sk, ct: ct).ConfigureAwait(false))?.GetStr("userId") == login.UserId)
                await LogUpsertAsync("UserLogins", moved.Pk, moved.Sk, ct).ConfigureAwait(false);
            await TryDeleteRowAsync(userLogins, row.Pk, sk, "UserLogins", ct).ConfigureAwait(false);      // then drop legacy
        }
        return count;
    }

    // ── external ids ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Binds (clientId, externalId) to a user, refusing to take a binding another user already holds.
    /// </summary>
    /// <remarks>
    /// The row is a single (clientId, externalId) → userId mapping and it was written with a blind
    /// upsert, so assigning user B an externalId user A already held repointed it: A's own record still
    /// claimed the value, but the index — and therefore the connector's `externalId eq` lookup and its
    /// "update A" write — resolved to B. The SCIM endpoints now check first, but that is a
    /// check-then-act; the store is the only layer that can make it stick.
    /// </remarks>
    public async Task SetExternalIdAsync(string userId, string clientId, string externalId, CancellationToken ct = default)
    {
        var pk = partitioner.PK(await _tokenizer.TokenizeAsync($"{clientId}|{externalId}", ct).ConfigureAwait(false));
        if (!await userExternalIds.PutIfAbsentAsync(LookupRow(pk, userId), ct).ConfigureAwait(false))
        {
            // Re-asserting a user's own binding is ordinary (a retried sync, a no-op PUT) and must stay
            // idempotent; a different user holding it is the collision this exists to catch.
            var existing = await userExternalIds.GetAsync(pk, Lookup, includeData: false, ct).ConfigureAwait(false);
            var owner = existing?.GetS("userId");
            if (owner is { Length: > 0 } && !string.Equals(owner, userId, StringComparison.Ordinal))
            {
                // A row naming an account that is gone (a delete before rows went with it) holds nothing.
                // Taken only as it was read, and only into an empty place, so one claim of it wins.
                if (await ExistsAsync(owner, ct).ConfigureAwait(false)
                    || !await userExternalIds.DeleteIfAttrEqualsAsync(pk, Lookup, "userId", owner, ct).ConfigureAwait(false)
                    || !await userExternalIds.PutIfAbsentAsync(LookupRow(pk, userId), ct).ConfigureAwait(false))
                    throw new InvalidOperationException(
                        $"The externalId is already assigned to a different user ({pk}).");
            }
            else
            {
                await userExternalIds.PutAsync(LookupRow(pk, userId), ct).ConfigureAwait(false);
            }
        }
        await LogUpsertAsync("UserExternalIds", pk, Lookup, ct).ConfigureAwait(false);
    }

    public async Task RemoveExternalIdAsync(string userId, string clientId, string externalId, CancellationToken ct = default)
    {
        var composite = $"{clientId}|{externalId}";
        var tokenPk = partitioner.PK(await _tokenizer.TokenizeAsync(composite, ct).ConfigureAwait(false));
        await DeleteOwnedExternalIdAsync(tokenPk, userId, ct).ConfigureAwait(false);
        if (_indexTokenized)
        {
            var plainPk = partitioner.PK(composite);
            if (!string.Equals(plainPk, tokenPk, StringComparison.Ordinal))
                await DeleteOwnedExternalIdAsync(plainPk, userId, ct).ConfigureAwait(false);
        }
    }

    // Removes the lookup row only when it still names <paramref name="ownerUserId"/>. It used to delete
    // by key alone, so once an externalId had been repointed at another user, the ORIGINAL holder's next
    // externalId change deleted the row that now belonged to the new one — and the connector's
    // deprovisioning lookup for that user then returned nothing, silently, forever.
    //
    // Note the ordering is delete-then-tombstone here, the reverse of the unconditional deletes: a
    // tombstone written for a row we turn out not to own would delete a live index row on restore.
    private async Task DeleteOwnedExternalIdAsync(string pk, string ownerUserId, CancellationToken ct)
    {
        if (!await userExternalIds.DeleteIfAttrEqualsAsync(pk, Lookup, "userId", ownerUserId, ct).ConfigureAwait(false))
            return;
        if (tombstones is not null)
            await tombstones.WriteAsync("UserExternalIds", pk, Lookup, ct).ConfigureAwait(false);
    }

    // ── external logins ──────────────────────────────────────────────────────────
    // Lookup KEYS are blind-index tokens: forward pk = token(provider|providerKey), reverse
    // sk = "login|{token}". The recoverable VALUE columns (providerKey — a SAML NameId is usually an
    // email — and displayName) are encrypted; provider + userId stay plaintext. All passthrough when
    // the seams are the Null defaults.

    public async Task AddLoginAsync(ExternalLoginInfo login, CancellationToken ct = default)
    {
        var token = await _tokenizer.TokenizeAsync($"{login.Provider}|{login.ProviderKey}", ct).ConfigureAwait(false);
        var forward = await EncryptedLoginRowAsync(partitioner.PK(token), Lookup, login, ct).ConfigureAwait(false);
        var reverse = new SqlRow(partitioner.PK(login.UserId), $"{LoginPrefix}{token}")
        {
            Data = forward.Data,
            Attrs = new Dictionary<string, string>(forward.Attrs),
        };
        await userLogins.PutAsync(forward, ct).ConfigureAwait(false);
        await userLogins.PutAsync(reverse, ct).ConfigureAwait(false);
        await LogUpsertBatchAsync("UserLogins", [(forward.Pk, forward.Sk), (reverse.Pk, reverse.Sk)], ct).ConfigureAwait(false);
    }

    public async Task RemoveLoginAsync(string userId, string provider, string providerKey, CancellationToken ct = default)
    {
        var token = await _tokenizer.TokenizeAsync($"{provider}|{providerKey}", ct).ConfigureAwait(false);
        var reversePk = partitioner.PK(userId);

        await DeleteOwnedLoginAsync(partitioner.PK(token), userId, ct).ConfigureAwait(false);
        await TryDeleteRowAsync(userLogins, reversePk, $"{LoginPrefix}{token}", "UserLogins", ct).ConfigureAwait(false);
        if (_indexTokenized)
        {
            // Also drop any not-yet-migrated rows keyed on the plaintext composite.
            await DeleteOwnedLoginAsync(partitioner.PK($"{provider}|{providerKey}"), userId, ct).ConfigureAwait(false);
            await TryDeleteRowAsync(userLogins, reversePk, $"{LoginPrefix}{provider}|{providerKey}", "UserLogins", ct).ConfigureAwait(false);
        }
    }

    public async Task<ExternalLoginInfo?> FindLoginAsync(string provider, string providerKey, CancellationToken ct = default)
    {
        var token = await _tokenizer.TokenizeAsync($"{provider}|{providerKey}", ct).ConfigureAwait(false);
        var row = await userLogins.GetAsync(partitioner.PK(token), Lookup, ct: ct).ConfigureAwait(false);
        if (row is null && _indexTokenized)
            row = await userLogins.GetAsync(partitioner.PK($"{provider}|{providerKey}"), Lookup, ct: ct).ConfigureAwait(false);
        return row is null ? null : await ReadLoginAsync(row, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExternalLoginInfo>> GetLoginsAsync(string userId, CancellationToken ct = default)
    {
        var results = new List<ExternalLoginInfo>();
        var filter = SqlKeyFilter.Partition(partitioner.PK(userId)) with { SkPrefix = LoginPrefix };
        await foreach (var row in userLogins.QueryAsync(filter, ct).ConfigureAwait(false))
            results.Add(await ReadLoginAsync(row, ct).ConfigureAwait(false));
        return results;
    }

    // ── index-row helpers ────────────────────────────────────────────────────────

    private static SqlRow LookupRow(string pk, string userId)
    {
        var row = new SqlRow(pk, Lookup);
        row.PutS("userId", userId);
        return row;
    }

    private static SqlRow EmailIndexRow(string pk, string userId)
    {
        var row = LookupRow(pk, userId);
        row.PutS(Revision, Guid.NewGuid().ToString("N"));
        return row;
    }

    /// <summary>
    /// Writes the email→userId binding with an insert-if-absent, and accepts an existing row only when
    /// it already names this user.
    /// </summary>
    /// <remarks>
    /// This row is the authority for <see cref="FindByEmailAsync"/> — password login, password reset,
    /// SCIM matching and federated account linking all resolve an identity through it. Every write of
    /// it was an unconditional upsert, so it would happily repoint an existing binding at a different
    /// user; uniqueness rested entirely on callers doing a FindByEmailAsync first, which is a
    /// check-then-act with several round trips of gap. Two concurrent registrations for one address
    /// could therefore both pass their check and the second silently take ownership of the first's
    /// login identifier. There is no UNIQUE constraint on this table to fall back on — the schema is
    /// one generic key-value shape shared by every store — so the claim has to be the enforcer.
    /// </remarks>
    private async Task ClaimEmailIndexAsync(string emailPk, string userId, CancellationToken ct)
    {
        if (!await userEmails.PutIfAbsentAsync(EmailIndexRow(emailPk, userId), ct).ConfigureAwait(false))
        {
            // Already bound. Re-registering the same user's own address is ordinary (a reindex, a
            // retried write, a no-op profile update) and must stay idempotent; a different user holding
            // it is the collision this exists to catch.
            var existing = await userEmails.GetAsync(emailPk, Lookup, includeData: false, ct).ConfigureAwait(false);
            var owner = existing?.GetS("userId");
            if (owner is { Length: > 0 } && !string.Equals(owner, userId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"The email address is already registered to a different user ({emailPk}).");

            // Same user, or a row with no usable userId — rewrite so the binding is well-formed.
            await userEmails.PutAsync(EmailIndexRow(emailPk, userId), ct).ConfigureAwait(false);
        }

        await LogUpsertAsync("UserEmails", emailPk, Lookup, ct).ConfigureAwait(false);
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
    private async Task ClaimEmailIndexForNewUserAsync(string emailPk, string userId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (await userEmails.PutIfAbsentAsync(EmailIndexRow(emailPk, userId), ct).ConfigureAwait(false))
            {
                await LogUpsertAsync("UserEmails", emailPk, Lookup, ct).ConfigureAwait(false);
                return;
            }

            var existing = await userEmails.GetAsync(emailPk, Lookup, includeData: false, ct).ConfigureAwait(false);
            if (existing is null) continue;

            var owner = existing.GetS("userId");
            var anotherUser = !string.IsNullOrEmpty(owner) && !string.Equals(owner, userId, StringComparison.Ordinal);
            if (anotherUser && await users.GetAsync(partitioner.PK(owner!), Profile, includeData: false, ct).ConfigureAwait(false) is not null)
                break;

            if (!await userEmails.UpdateIfAttrsMatchAsync(
                    EmailIndexRow(emailPk, userId),
                    [new("userId", owner), new(Revision, existing.GetS(Revision))], ct).ConfigureAwait(false))
                continue;

            if (anotherUser)
                Logger?.LogInformation("Replaced an email index row whose user {MissingUserId} has no profile", owner);
            await LogUpsertAsync("UserEmails", emailPk, Lookup, ct).ConfigureAwait(false);
            return;
        }

        throw new InvalidOperationException(
            $"The email address is already registered to a different user ({emailPk}).");
    }

    // Drops an address the user has moved off. Another account can hold it by now, if this user was deleted
    // part-way through the update, and its row is left to it.
    private async Task DeleteEmailIndexAsync(string normalizedEmail, string emailToken, string ownerUserId, CancellationToken ct)
    {
        var tokenPk = partitioner.PK(emailToken);
        await DeleteOldEmailRowAsync(tokenPk, ownerUserId, ct).ConfigureAwait(false);
        if (_indexTokenized)
        {
            var plainPk = partitioner.PK(normalizedEmail);
            if (!string.Equals(plainPk, tokenPk, StringComparison.Ordinal))
                await DeleteOldEmailRowAsync(plainPk, ownerUserId, ct).ConfigureAwait(false);
        }
    }

    // Tombstone first, as for any delete an update makes, and conditional on the owner.
    private async Task DeleteOldEmailRowAsync(string pk, string ownerUserId, CancellationToken ct)
    {
        var existing = await userEmails.GetAsync(pk, Lookup, ct: ct).ConfigureAwait(false);
        if (existing is null) return;
        if (existing.GetS("userId") is { Length: > 0 } owner && !string.Equals(owner, ownerUserId, StringComparison.Ordinal))
            return;

        if (tombstones is not null)
            await tombstones.WriteAsync("UserEmails", pk, Lookup, ct).ConfigureAwait(false);
        await userEmails.DeleteIfAttrEqualsAsync(pk, Lookup, "userId", ownerUserId, ct).ConfigureAwait(false);
    }

    private async Task WriteDomainIndexAsync(string domainToken, string userId, CancellationToken ct)
    {
        var pk = Bucketed(partitioner.PK(domainToken), userId);
        var row = new SqlRow(pk, userId);
        row.PutS("userId", userId);
        await userEmailDomains!.PutAsync(row, ct).ConfigureAwait(false);
        await LogUpsertAsync("UserEmailDomains", pk, userId, ct).ConfigureAwait(false);
    }

    private async Task DeleteDomainIndexAsync(string domain, string domainToken, string userId, CancellationToken ct)
    {
        var tokenPk = partitioner.PK(domainToken);
        await TryDeleteRowAsync(userEmailDomains!, Bucketed(tokenPk, userId), userId, "UserEmailDomains", ct).ConfigureAwait(false); // current: bucketed
        await TryDeleteRowAsync(userEmailDomains!, tokenPk, userId, "UserEmailDomains", ct).ConfigureAwait(false);                   // legacy: unbucketed
        if (_indexTokenized)
        {
            var plainPk = partitioner.PK(domain);
            if (!string.Equals(plainPk, tokenPk, StringComparison.Ordinal))
            {
                await TryDeleteRowAsync(userEmailDomains!, Bucketed(plainPk, userId), userId, "UserEmailDomains", ct).ConfigureAwait(false); // legacy: plaintext
                await TryDeleteRowAsync(userEmailDomains!, plainPk, userId, "UserEmailDomains", ct).ConfigureAwait(false);                   // legacy: plaintext, unbucketed
            }
        }
    }

    private async Task WriteEmailLocalPrefixIndexAsync(IReadOnlyList<string> tokens, string userId, CancellationToken ct)
    {
        foreach (var token in tokens)
        {
            var row = new SqlRow(partitioner.PK(token), userId);
            row.PutS("userId", userId);
            await userEmailLocalPrefixes!.PutAsync(row, ct).ConfigureAwait(false);
        }
        await LogUpsertBatchAsync("UserEmailLocalPrefixes", tokens.Select(t => (partitioner.PK(t), userId)), ct).ConfigureAwait(false);
    }

    private async Task DeleteEmailLocalPrefixIndexAsync(IReadOnlyList<string> tokens, string userId, CancellationToken ct)
    {
        foreach (var token in tokens)
            await TryDeleteRowAsync(userEmailLocalPrefixes!, partitioner.PK(token), userId, "UserEmailLocalPrefixes", ct).ConfigureAwait(false);
    }

    // Tokenized: one row per name prefix, pk = HMAC(prefix), sk = userId — "starts with p" becomes an
    // exact partition lookup. Off: the single plaintext row (2-char bucket pk, sk = "{name}|{userId}").
    // The two shapes never collide, so both coexist during migration; search reads both.
    private async Task WriteNameIndexAsync(
        SqlTable table, IReadOnlyList<string>? tokens, string changeTable, string normalizedName, string userId, CancellationToken ct)
    {
        if (tokens is not null)
        {
            foreach (var token in tokens)
            {
                var tokenRow = new SqlRow(partitioner.PK(token), userId);
                tokenRow.PutS("userId", userId);
                await table.PutAsync(tokenRow, ct).ConfigureAwait(false);
            }
            await LogUpsertBatchAsync(changeTable, tokens.Select(t => (partitioner.PK(t), userId)), ct).ConfigureAwait(false);
            return;
        }

        var row = new SqlRow(LegacyNamePk(normalizedName), $"{normalizedName}|{userId}");
        row.PutS("userId", userId);
        await table.PutAsync(row, ct).ConfigureAwait(false);
        await LogUpsertAsync(changeTable, LegacyNamePk(normalizedName), $"{normalizedName}|{userId}", ct).ConfigureAwait(false);
    }

    private async Task DeleteNameIndexAsync(
        SqlTable table, IReadOnlyList<string>? tokens, string normalizedName, string userId, string tombstoneTable, CancellationToken ct)
    {
        if (tokens is not null)
        {
            foreach (var token in tokens)
                await TryDeleteRowAsync(table, partitioner.PK(token), userId, tombstoneTable, ct).ConfigureAwait(false);
            // Migration window: also remove any plaintext row for this name.
        }
        await TryDeleteRowAsync(table, LegacyNamePk(normalizedName), $"{normalizedName}|{userId}", tombstoneTable, ct).ConfigureAwait(false);
    }

    // Two runes, not two code units: a name whose second character is non-BMP ("A😀…") sliced at two
    // code units yields a bare high surrogate as the partition key.
    private string LegacyNamePk(string normalizedName)
        => partitioner.PK(TextPrefix.Take(normalizedName, NamePrefixMin));

    /// <summary>Removes a sign-in link only while it names <paramref name="userId"/>: the subject may since
    /// have been linked to someone else, whose link this is then. The delete is recorded before it is made
    /// (F24e).</summary>
    private async Task DeleteOwnedLoginAsync(string pk, string userId, CancellationToken ct)
    {
        var row = await userLogins.GetAsync(pk, Lookup, ct: ct).ConfigureAwait(false);
        if (row is null || !string.Equals(row.GetStr("userId"), userId, StringComparison.Ordinal)) return;

        if (tombstones is not null)
            await tombstones.WriteAsync("UserLogins", pk, Lookup, ct).ConfigureAwait(false);
        if (await userLogins.DeleteIfAttrEqualsAsync(pk, Lookup, "userId", userId, ct).ConfigureAwait(false)) return;

        // The log keeps one row per key, so ours now says a live link of the new holder's was deleted.
        var left = await userLogins.GetAsync(pk, Lookup, ct: CancellationToken.None).ConfigureAwait(false);
        if (left is not null && !string.Equals(left.GetStr("userId"), userId, StringComparison.Ordinal))
            await LogUpsertAsync("UserLogins", pk, Lookup, CancellationToken.None).ConfigureAwait(false);
    }

    // Tombstone-first (F24e), then an unconditional delete (succeeds even if the row is already gone).
    private async Task TryDeleteRowAsync(SqlTable table, string pk, string sk, string tombstoneTable, CancellationToken ct)
    {
        if (tombstones is not null)
            await tombstones.WriteAsync(tombstoneTable, pk, sk, ct).ConfigureAwait(false);
        await table.DeleteAsync(pk, sk, ct).ConfigureAwait(false);
    }

    private async Task<SqlRow> EncryptedLoginRowAsync(string pk, string sk, ExternalLoginInfo login, CancellationToken ct)
    {
        // Encrypt providerKey (+ displayName) once per call; passthrough under the Null cipher.
        var toProtect = new List<string> { login.ProviderKey };
        if (!string.IsNullOrEmpty(login.DisplayName)) toProtect.Add(login.DisplayName);
        var ciphertexts = await _cipher.ProtectManyAsync(toProtect, ct).ConfigureAwait(false);

        var row = new SqlRow(pk, sk);
        row.PutS("userId", login.UserId);
        row.PutS("provider", login.Provider);
        row.PutS("providerKey", ciphertexts[0]);
        row.PutS("displayName", ciphertexts.Count > 1 ? ciphertexts[1] : login.DisplayName);
        return row;
    }

    private async Task<ExternalLoginInfo> ReadLoginAsync(SqlRow row, CancellationToken ct)
    {
        var providerKey = await _cipher.ResolveAsync(row.GetStr("providerKey"), ct).ConfigureAwait(false);
        var displayName = row.GetS("displayName");
        if (!string.IsNullOrEmpty(displayName))
            displayName = await _cipher.ResolveAsync(displayName, ct).ConfigureAwait(false);
        return new ExternalLoginInfo
        {
            UserId = row.GetStr("userId"),
            Provider = row.GetStr("provider"),
            ProviderKey = providerKey,
            DisplayName = displayName,
        };
    }
}
