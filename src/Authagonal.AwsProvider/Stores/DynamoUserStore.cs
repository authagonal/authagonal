using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Logging;

namespace Authagonal.AwsProvider.Stores;

/// <summary>
/// DynamoDB <see cref="IUserStore"/> — the largest store. Layout mirrors the Azure one: a primary
/// "Users" table plus email / external-id / login indexes, optional first/last-name prefix indexes,
/// and (like Azure) optional email-domain + email-local-part-prefix indexes.
///
/// At-rest crypto mirrors <c>TableUserStore</c> through the same Core seams, adapted to the
/// document layout: the whole <see cref="AuthUser"/> JSON document is encrypted via
/// <see cref="IFieldCipher"/> (Azure encrypts per column; here the document IS the column), and the
/// lookup keys become blind-index tokens via <see cref="IIndexTokenizer"/> with a plaintext-key
/// dual-read for un-migrated rows. Both default to passthrough, so unconfigured hosts keep the
/// historical plaintext layout unchanged.
///
/// Non-PII fields the queries and login paths need are promoted to item attributes: <c>org</c> and
/// <c>scimClient</c> back the list filters, <c>created</c>/<c>active</c> back the login-state scan,
/// and the mutable login-state group (<c>failedCount</c>, <c>lockoutEnd</c>, <c>lastLogin</c>,
/// <c>updated</c>, <c>pwd</c>, <c>lockEnabled</c>) is stamped attribute-only by
/// <see cref="RecordSuccessfulLoginAsync"/>/<see cref="RecordFailedLoginAsync"/> — no document
/// rewrite, so zero cipher round-trips on the hot path — and overlaid onto the document on read.
/// A numeric <c>_v</c> version backs optimistic full-document writes.
/// </summary>
public sealed class DynamoUserStore(
    DynamoTable users,
    DynamoTable userEmails,
    DynamoTable userLogins,
    DynamoTable userExternalIds,
    DynamoTable? userFirstNames,
    DynamoTable? userLastNames,
    EnvPartitioner partitioner,
    IChangeWriter? tombstones = null,
    DynamoTable? userEmailDomains = null,
    DynamoTable? userEmailLocalPrefixes = null,
    IFieldCipher? fieldCipher = null,
    IIndexTokenizer? indexTokenizer = null) : IUserStore
{
    private const string Profile = "profile";
    private const string Lookup = "lookup";
    private const string LoginPrefix = "login|";
    // New on every write of an email index item, so a replacement can name the exact write it read.
    private const string Revision = "rev";
    private const string DataAttr = "data";

    /// <summary>Where a row the login migration had to leave behind is reported.</summary>
    public ILogger? Logger { get; init; }

    private readonly IFieldCipher _cipher = fieldCipher ?? NullFieldCipher.Instance;
    private readonly IIndexTokenizer _tokenizer = indexTokenizer ?? NullIndexTokenizer.Instance;
    // Tokenization "on" means dual-read fallbacks and per-prefix token rows; the Null default keeps
    // the historical plaintext key scheme byte-for-byte (same rule as the Azure store).
    private readonly bool _indexTokenized = indexTokenizer is not null;

    // Same prefix-index bounds as the Azure store: queries shorter than Min don't hit the index;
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

    // A domain's members are bucketed so one big-domain tenant doesn't funnel every index write into
    // a single partition. Must stay identical to the Azure constants/hash so semantics (and tests)
    // agree. Bucket = stable FNV-1a of the userId (string.GetHashCode is not stable across processes).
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
    /// Sliced on rune boundaries, not UTF-16 code units — see <see cref="TextPrefix"/>. The three
    /// backends' prefix schemes have to agree key-for-key, so this has to slice where the SQL and
    /// Azure stores slice.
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

    private static string Iso(DateTimeOffset v) => v.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    // Collects every value a write needs tokens for and computes them in ONE TokenizeBatchAsync call
    // (one Vault HMAC round-trip in Cloud) instead of one call per index. Same helper as the Azure
    // store; token COMPUTATION only — write/delete ordering (write-before-delete) is unchanged.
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

    private Func<IReadOnlyList<string>>? ReserveNameTokens(TokenBatch batch, DynamoTable? table, string? normalizedName)
        => table is not null && normalizedName is not null && _indexTokenized
            ? batch.AddRange(NamePrefixesOf(normalizedName))
            : null;

    // Change-log capture for incremental backups — upsert-side mirror of the tombstone writes, same
    // table set as Azure. Login-state-only stamps are deliberately NOT logged (hot path, low-value
    // fields; the periodic full-scan backstop covers them).
    private Task LogUpsertAsync(string changeTable, string pk, string sk, CancellationToken ct)
        => tombstones?.WriteUpsertAsync(changeTable, pk, sk, ct) ?? Task.CompletedTask;

    private Task LogUpsertBatchAsync(string changeTable, IEnumerable<(string PartitionKey, string RowKey)> keys, CancellationToken ct)
        => tombstones?.WriteUpsertBatchAsync(changeTable, keys, ct) ?? Task.CompletedTask;

    // ── document crypto + login-state overlay ────────────────────────────────────

    private async Task<Dictionary<string, AttributeValue>> UserItemAsync(AuthUser user, long version, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(user, AwsJsonContext.Default.AuthUser);
        var item = Dyn.Item(partitioner.PK(user.Id), Profile);
        item.PutS(DataAttr, await _cipher.ProtectAsync(json, ct).ConfigureAwait(false));
        item.PutS("org", user.OrganizationId);
        item.PutS("scimClient", user.ScimProvisionedByClientId);
        item.PutN("_v", version);
        // Non-PII projections: created/active back the login-state scan; the failedCount group is the
        // attribute-only login-stamp target (see Record*LoginAsync) and is overlaid on read.
        item.PutDate("created", user.CreatedAt);
        item.PutBool("active", user.IsActive);
        item.PutBool("lockEnabled", user.LockoutEnabled);
        item.PutN("failedCount", user.AccessFailedCount);
        item.PutDate("lockoutEnd", user.LockoutEnd);
        item.PutDate("lastLogin", user.LastLoginAt);
        item.PutDate("updated", user.UpdatedAt);
        item.PutS("pwd", user.PasswordHash);
        item.PutS("pwdPending", user.PendingPasswordHash);
        return item;
    }

    private async Task<AuthUser> ReadUserAsync(Dictionary<string, AttributeValue> item, CancellationToken ct)
    {
        // ResolveAsync passes legacy plaintext JSON through unchanged, so pre-encryption rows keep
        // deserializing — the same lazy-migration contract as the Azure column crypto.
        var json = await _cipher.ResolveAsync(item.GetStr(DataAttr), ct).ConfigureAwait(false);
        var user = JsonSerializer.Deserialize(json, AwsJsonContext.Default.AuthUser)!;

        // Login-state overlay: Record*LoginAsync stamp only these attributes (never the document), so
        // when the marker is present the attributes are at least as new as the document.
        if (item.ContainsKey("failedCount"))
        {
            user.AccessFailedCount = (int)item.GetN("failedCount");

            // lockoutEnd is read unconditionally on purpose: the success stamp REMOVEs it to clear a lockout,
            // so absence genuinely means "not locked".
            user.LockoutEnd = item.GetDateOrNull("lockoutEnd");

            // lastLogin is NOT written by the failed-login stamp, so its absence alongside a materialised
            // group means "unknown", not "never" — reading it unconditionally discarded the document's value.
            if (item.GetDateOrNull("lastLogin") is { } lastLogin) user.LastLoginAt = lastLogin;
            if (item.GetDateOrNull("updated") is { } updated) user.UpdatedAt = updated;

            // PER ATTRIBUTE for the two password fields, not on the failedCount marker.
            //
            // The marker was treated as proof that the whole promoted group was authoritative, and both
            // login stamps CREATE failedCount on a row that lacks it while writing no `pwd`: the failed-login
            // stamp materialises the group deliberately (see its !hasCount branch) and the success stamp adds
            // `pwd` only when a rehash was supplied. So one login attempt against a row missing the group
            // published `PasswordHash = null`, and AuthEndpoints forces a Failed verify whenever the stored
            // hash is empty — the account could never log in again, and forgot-password issues no reset for an
            // account with no local password, so self-service recovery was closed too. A restore is the way
            // rows arrive without the group, which makes this reachable in exactly the situation where an
            // operator is least able to absorb it.
            //
            // A full write is a PutItem, so it replaces the whole item: `pwd` absent there genuinely means
            // "no password". Falling back to the document when the attribute is absent is therefore correct in
            // both cases — and it REPAIRS rows already damaged, rather than only preventing new damage.
            //
            // SqlUserStore refuses the partial stamp instead, with a comment naming this exact failure. The
            // two providers now both handle it; this one also heals.
            if (item.ContainsKey("pwd")) user.PasswordHash = item.GetS("pwd");
            if (item.ContainsKey("pwdPending")) user.PendingPasswordHash = item.GetS("pwdPending");
        }

        // The revision the caller is holding. UpdateAsync refuses a write whose token no longer matches
        // the stored state, so a stale snapshot cannot revert what landed in between.
        user.ConcurrencyToken = UserRevision.Of(user);
        return user;
    }

    /// <summary>
    /// How many times a full-document write retries an item that keeps moving under it.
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

    // ── point reads ──────────────────────────────────────────────────────────────

    public async Task<AuthUser?> GetAsync(string userId, CancellationToken ct = default)
    {
        var item = await users.GetAsync(partitioner.PK(userId), Profile, ct).ConfigureAwait(false);
        return item is null ? null : await ReadUserAsync(item, ct).ConfigureAwait(false);
    }

    public async Task<bool> ExistsAsync(string userId, CancellationToken ct = default)
        => await users.GetAsync(partitioner.PK(userId), Profile, ct).ConfigureAwait(false) is not null;

    public async Task<AuthUser?> FindByEmailAsync(string email, CancellationToken ct = default)
    {
        var normalized = email.ToUpperInvariant();
        // Blind-index point read on the tokenized key; during migration fall back to the legacy
        // plaintext key for rows not yet backfilled (only meaningful while tokenization is on).
        var idx = await userEmails.GetAsync(
            partitioner.PK(await _tokenizer.TokenizeAsync(normalized, ct).ConfigureAwait(false)), Lookup, ct).ConfigureAwait(false);
        if (idx is null && _indexTokenized)
            idx = await userEmails.GetAsync(partitioner.PK(normalized), Lookup, ct).ConfigureAwait(false);
        return idx is null ? null : await GetAsync(idx.GetStr("userId"), ct).ConfigureAwait(false);
    }

    public async Task<AuthUser?> FindByExternalIdAsync(string clientId, string externalId, CancellationToken ct = default)
    {
        var composite = $"{clientId}|{externalId}";
        var idx = await userExternalIds.GetAsync(
            partitioner.PK(await _tokenizer.TokenizeAsync(composite, ct).ConfigureAwait(false)), Lookup, ct).ConfigureAwait(false);
        if (idx is null && _indexTokenized)
            idx = await userExternalIds.GetAsync(partitioner.PK(composite), Lookup, ct).ConfigureAwait(false);
        return idx is null ? null : await GetAsync(idx.GetStr("userId"), ct).ConfigureAwait(false);
    }

    // ── create / update / delete ─────────────────────────────────────────────────

    /// <summary>
    /// Insert-only: refuses to replace an existing user rather than silently overwriting one.
    /// </summary>
    /// <remarks>
    /// This used to be a plain <c>PutItem</c>, which replaces. Creating a user whose id already existed
    /// therefore overwrote that account's password hash, roles, MFA flag and email. The Azure provider has
    /// always failed closed here via <c>AddEntityAsync</c> (409); the divergence bit hardest on the one
    /// call site that does not generate its own id — OIDC JIT federation with
    /// <c>UseUpstreamSubjectAsUserId</c>, where the id is the upstream <c>sub</c>.
    /// </remarks>
    public async Task CreateAsync(AuthUser user, CancellationToken ct = default)
    {
        // A random start, so a writer holding a version read from an earlier user under this id does not match this one.
        var version = Random.Shared.NextInt64(1, 1L << 52);
        var inserted = await users.PutIfAbsentAsync(await UserItemAsync(user, version, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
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
    /// the matching legacy plaintext-keyed rows once tokenization is on. Email is written before any
    /// legacy drop, so there is no lookup gap.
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
                await TryDeleteRowAsync(userFirstNames, LegacyNamePk(normalizedFirst), LegacyNameSk(normalizedFirst, userId), "UserFirstNames", ct).ConfigureAwait(false);
        }
        if (normalizedLast is not null && userLastNames is not null)
        {
            created?.Secondary.Add(c => DeleteNameIndexAsync(userLastNames, lastTokens?.Invoke(), normalizedLast, userId, "UserLastNames", c));
            await WriteNameIndexAsync(userLastNames, lastTokens?.Invoke(), "UserLastNames", normalizedLast, userId, ct).ConfigureAwait(false);
            if (dropLegacy && _indexTokenized)
                await TryDeleteRowAsync(userLastNames, LegacyNamePk(normalizedLast), LegacyNameSk(normalizedLast, userId), "UserLastNames", ct).ConfigureAwait(false);
        }
    }

    public async Task UpdateAsync(AuthUser user, CancellationToken ct = default)
    {
        // Read → check the caller's revision → conditional write, retried as a unit. The retry is for
        // this store's OWN microsecond window: a login stamp landing between the read and the write
        // bumps `_v` and loses the condition, and re-reading is safe because the caller's revision is
        // re-checked against the fresh item each time. Without it an ordinary sign-in would fail an
        // unrelated administrative write.
        AuthUser? old = null;
        var stored = false;
        // Version of the profile item as this call left it, for a conditional compensating revert.
        long writtenVersion = 0;
        for (var attempt = 0; attempt < ContendedWriteAttempts && !stored; attempt++)
        {
            if (attempt > 0) await Task.Delay(Random.Shared.Next(2, 12), ct).ConfigureAwait(false);

            // An update never creates: an item that is not there was deleted, and writing the caller's
            // snapshot back would restore the account with its password hash and roles.
            var item = await users.GetAsync(partitioner.PK(user.Id), Profile, ct).ConfigureAwait(false)
                ?? throw new UserNotFoundException(user.Id);

            // Old plaintext values drive old-index-key removal.
            old = await ReadUserAsync(item, ct).ConfigureAwait(false);

            // The document is written whole, so a stale snapshot puts every field back as it stood when
            // the CALLER read — reverting a password reset and its security-stamp rotation, a
            // deactivation, or an active lockout (UserItemAsync rewrites the login-state attribute group
            // too, and an omitted null DELETES lockoutEnd outright). Matching `_v` alone covered only
            // this store's read-to-write gap, which is not the window an admin reset races with.
            if (IsStale(user.ConcurrencyToken, old))
                throw new InvalidOperationException(
                    $"Concurrent update to user '{user.Id}': the record changed between read and write. " +
                    "Re-read and retry.");

            // Someone writing between our read and our write costs an attempt. If they changed anything
            // that decides something, the revision check above turns the next pass into a refusal.
            var version = VersionOf(item);
            writtenVersion = (version ?? 0) + 1;
            stored = await users.UpdateIfVersionAsync(
                await UserItemAsync(user, writtenVersion, ct).ConfigureAwait(false), version, ct).ConfigureAwait(false);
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

        // Every index key the changed fields need — old-side and new-side — in one tokenizer
        // round-trip, computed before any index write (a tokenizer throw leaves every existing lookup
        // row intact). Write-before-delete per field, mirroring the Azure store.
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
            // The profile item is already committed by the time we get here, so a lost claim has to undo
            // it — the same trade CreateAsync makes, and it was missing on this path. Without it the
            // profile asserts an address whose index item names a DIFFERENT user: the account becomes
            // findable only by its old address while claiming the new one, and every gate that reads
            // user.Email rather than resolving through the index reads the address the claim just refused.
            try
            {
                await ClaimEmailIndexAsync(partitioner.PK(newEmailToken!()), user.Id, ct).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    // Conditional on the version THIS call wrote, and update-only: a write that landed
                    // since (a deactivation, a password reset) is left standing, and a deleted user
                    // stays deleted.
                    await users.UpdateIfVersionAsync(
                        await UserItemAsync(old, writtenVersion + 1, ct).ConfigureAwait(false),
                        writtenVersion, ct).ConfigureAwait(false);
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
                    if (await users.GetAsync(partitioner.PK(user.Id), Profile, CancellationToken.None).ConfigureAwait(false) is null)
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
            if (oldFirst is not null) await DeleteNameIndexAsync(userFirstNames!, Without(oldFirstTokens?.Invoke(), newFirstTokens?.Invoke()), oldFirst, user.Id, "UserFirstNames", ct, keptName: newFirst).ConfigureAwait(false);
        }
        if (lastChanged)
        {
            if (newLast is not null) await WriteNameIndexAsync(userLastNames!, newLastTokens?.Invoke(), "UserLastNames", newLast, user.Id, ct).ConfigureAwait(false);
            if (oldLast is not null) await DeleteNameIndexAsync(userLastNames!, Without(oldLastTokens?.Invoke(), newLastTokens?.Invoke()), oldLast, user.Id, "UserLastNames", ct, keptName: newLast).ConfigureAwait(false);
        }

        // A delete that landed while these rows were being written may have swept before some of them existed,
        // so they are removed here.
        if ((emailChanged || firstChanged || lastChanged)
            && await users.GetAsync(partitioner.PK(user.Id), Profile, ct).ConfigureAwait(false) is null)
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
            var existing = await users.GetAsync(pk, Profile, ct).ConfigureAwait(false);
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
            else if (await users.DeleteIfVersionAsync(pk, Profile, VersionOf(existing), ct).ConfigureAwait(false))
                break;
        }

        // Sweep again: an update or the at-rest backfill may have written index rows while the profile still
        // existed. Any they write from here on, they remove themselves on finding the profile gone.
        foreach (var removeIndexes in removals)
            await removeIndexes().ConfigureAwait(false);
    }

    /// <summary>The profile values the derived index items are keyed on, in plaintext.</summary>
    private sealed record ProfileIndexValues(string NormalizedEmail, string? First, string? Last)
    {
        public static ProfileIndexValues Of(AuthUser user) =>
            new(user.NormalizedEmail, Normalize(user.FirstName), Normalize(user.LastName));
    }

    /// <summary>
    /// Removes the index items <paramref name="indexed"/> describes that <paramref name="keep"/> does not
    /// also describe; every one of them when <paramref name="keep"/> is null (the user is gone). The email
    /// item is removed only while it still names this user.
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
                // Tokenized item + any legacy plaintext item, each only while it names this user.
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
                await DeleteNameIndexAsync(userFirstNames!, firstTokens?.Invoke(), indexed.First!, userId, "UserFirstNames", ct, keptName: keep?.First).ConfigureAwait(false);
            if (dropLast)
                await DeleteNameIndexAsync(userLastNames!, lastTokens?.Invoke(), indexed.Last!, userId, "UserLastNames", ct, keptName: keep?.Last).ConfigureAwait(false);
        };
    }

    private async Task TryDeleteOwnedEmailIndexAsync(string pk, string ownerUserId, CancellationToken ct)
    {
        // The tombstone follows the delete here, unlike TryDeleteRowAsync: one written for an item another
        // user owns would delete their live binding on restore.
        if (!await userEmails.DeleteIfAttrEqualsAsync(pk, Lookup, "userId", ownerUserId, ct).ConfigureAwait(false))
            return;
        if (tombstones is not null)
            await tombstones.WriteAsync("UserEmails", pk, Lookup, ct).ConfigureAwait(false);
    }

    /// <summary>The item's <c>_v</c>, or null on an item written before it was versioned.</summary>
    private static long? VersionOf(Dictionary<string, AttributeValue> item)
        => item.ContainsKey("_v") ? item.GetN("_v") : null;

    // ── login-state stamps (attribute-only; no document rewrite, no cipher round-trips) ──

    public async Task RecordSuccessfulLoginAsync(string userId, string? rehashedPassword = null, CancellationToken ct = default)
    {
        var now = Iso(DateTimeOffset.UtcNow);
        var values = new Dictionary<string, AttributeValue>
        {
            [":zero"] = new() { N = "0" },
            [":now"] = new() { S = now },
            [":one"] = new() { N = "1" },
        };
        var set = "SET failedCount = :zero, lastLogin = :now, updated = :now";
        if (rehashedPassword is not null)
        {
            set += ", pwd = :pwd";
            values[":pwd"] = new AttributeValue { S = rehashedPassword };
        }

        // This stamp CREATES failedCount on a row that lacks it and carries `pwd` only on a rehash, which is
        // how a successful login published PasswordHash = null and locked the account out of itself for good.
        // The fix is in the read overlay, which now consults each attribute rather than trusting the
        // failedCount marker for the whole group — so this stays a plain stamp and keeps recording lastLogin on
        // every row, including one whose group does not exist yet.

        try
        {
            await users.Client.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = users.Name,
                Key = KeyOf(partitioner.PK(userId), Profile),
                // ADD _v: the stamp writes attributes the full-document write also carries, so it has to
                // move the version too. Without it a full write built from a snapshot taken BEFORE this
                // stamp still matches the condition and reverts the columns below — a login rehash, or
                // (via RecordFailedLoginAsync) an active lockout.
                UpdateExpression = set + " REMOVE lockoutEnd ADD #v :one",
                ConditionExpression = "attribute_exists(pk)",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#v"] = "_v" },
                ExpressionAttributeValues = values,
            }, ct).ConfigureAwait(false);
        }
        catch (ConditionalCheckFailedException)
        {
            // User deleted between auth and stamp — nothing to record.
        }
    }

    /// <remarks>
    /// The version of the item whose hash was compared guards the write, which never inserts, so a password
    /// changed or a user deleted in between refuses it and the next pass sees why. The item is written whole,
    /// which keeps the hash in the document and the one promoted beside it the same.
    /// </remarks>
    public async Task RecordPasswordRehashAsync(
        string userId, string verifiedPasswordHash, string rehashedPassword, CancellationToken ct = default)
    {
        var pk = partitioner.PK(userId);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var item = await users.GetAsync(pk, Profile, ct).ConfigureAwait(false);
            if (item is null) return;

            var user = await ReadUserAsync(item, ct).ConfigureAwait(false);
            if (!string.Equals(user.PasswordHash, verifiedPasswordHash, StringComparison.Ordinal)) return;
            user.PasswordHash = rehashedPassword;
            user.UpdatedAt = DateTimeOffset.UtcNow;

            long? version = item.ContainsKey("_v") ? item.GetN("_v") : null;
            if (await users.UpdateIfVersionAsync(
                    await UserItemAsync(user, (version ?? 0) + 1, ct).ConfigureAwait(false), version, ct).ConfigureAwait(false))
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

        // The count at which the next failure locks the account.
        var last = new AttributeValue { N = (maxAttempts - 1).ToString(CultureInfo.InvariantCulture) };
        var one = new AttributeValue { N = "1" };

        const int attempts = 50;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            var now = new AttributeValue { S = Iso(DateTimeOffset.UtcNow) };

            // Below the threshold: DynamoDB does the increment, so concurrent failures are all counted.
            if (await StampAsync(
                    pk,
                    "SET updated = :now ADD failedCount :one, #v :one",
                    "attribute_exists(failedCount) AND (lockEnabled = :off OR (lockEnabled = :on AND failedCount < :last))",
                    new()
                    {
                        [":now"] = now,
                        [":one"] = one,
                        [":last"] = last,
                        [":on"] = new() { BOOL = true },
                        [":off"] = new() { BOOL = false },
                    }, ct).ConfigureAwait(false))
                return false;

            // At the threshold: this failure locks the account and starts the count again.
            if (await StampAsync(
                    pk,
                    "SET failedCount = :zero, lockoutEnd = :end, updated = :now ADD #v :one",
                    "lockEnabled = :on AND failedCount >= :last",
                    new()
                    {
                        [":now"] = now,
                        [":one"] = one,
                        [":last"] = last,
                        [":on"] = new() { BOOL = true },
                        [":zero"] = new() { N = "0" },
                        [":end"] = new() { S = Iso(DateTimeOffset.UtcNow.Add(lockoutDuration)) },
                    }, ct).ConfigureAwait(false))
                return true;

            // Neither applied: the user is gone, the row lacks the promoted group, or another writer moved
            // the count between the two.
            var item = await users.GetAsync(pk, Profile, ct).ConfigureAwait(false);
            if (item is null) return false;
            if (!item.ContainsKey("failedCount") || !item.ContainsKey("lockEnabled"))
                await PromoteLoginStateAsync(pk, item, ct).ConfigureAwait(false);
        }

        throw new FailedLoginNotRecordedException(userId, attempts);
    }

    /// <summary>
    /// Writes the promoted login-state attributes a row lacks, from its document, without counting anything.
    /// Writes nothing if the row changed since <paramref name="item"/> was read.
    /// </summary>
    private async Task PromoteLoginStateAsync(string pk, Dictionary<string, AttributeValue> item, CancellationToken ct)
    {
        var document = await ReadUserAsync(item, ct).ConfigureAwait(false);
        var values = new Dictionary<string, AttributeValue>
        {
            [":le"] = new() { BOOL = document.LockoutEnabled },
            [":now"] = new() { S = Iso(DateTimeOffset.UtcNow) },
            [":one"] = new() { N = "1" },
        };
        var set = "SET lockEnabled = :le, updated = :now";
        string condition;

        if (item.ContainsKey("failedCount"))
        {
            // A successful login's stamp leaves a count and nothing else: only the lockout switch is missing.
            condition = "attribute_exists(pk) AND failedCount = :old AND attribute_not_exists(lockEnabled)";
            values[":old"] = new AttributeValue { N = item.GetN("failedCount").ToString(CultureInfo.InvariantCulture) };
        }
        else
        {
            // Materialising the group means materialising ALL of it. Writing failedCount without `pwd` made
            // the read overlay publish PasswordHash = null for that account — see ReadUserAsync. The overlay
            // now checks each attribute, so this is belt and braces, but a half-written group is a trap for
            // the next reader and the values are already in hand on this branch.
            condition = "attribute_exists(pk) AND attribute_not_exists(failedCount)";
            set += ", failedCount = :fc";
            values[":fc"] = new AttributeValue { N = document.AccessFailedCount.ToString(CultureInfo.InvariantCulture) };
            if (document.LockoutEnd is { } end)
            {
                set += ", lockoutEnd = :end";
                values[":end"] = new AttributeValue { S = Iso(end) };
            }
            if (document.PasswordHash is { } hash)
            {
                set += ", pwd = :pwd";
                values[":pwd"] = new AttributeValue { S = hash };
            }
            if (document.PendingPasswordHash is { } pending)
            {
                set += ", pwdPending = :pwdPending";
                values[":pwdPending"] = new AttributeValue { S = pending };
            }
        }

        await StampAsync(pk, set + " ADD #v :one", condition, values, ct).ConfigureAwait(false);
    }

    /// <summary>One conditional update of the profile row; false when the condition does not hold.</summary>
    private async Task<bool> StampAsync(
        string pk, string update, string condition, Dictionary<string, AttributeValue> values, CancellationToken ct)
    {
        try
        {
            await users.Client.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = users.Name,
                Key = KeyOf(pk, Profile),
                // Every update here ADDs _v, so a lockout it wrote cannot be reverted by a full-document
                // write built from a snapshot taken before it: an unrelated profile update would
                // otherwise unlock a locked account.
                UpdateExpression = update,
                ConditionExpression = condition,
                ExpressionAttributeNames = new Dictionary<string, string> { ["#v"] = "_v" },
                ExpressionAttributeValues = values,
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    // ── listing ──────────────────────────────────────────────────────────────────

    public async Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> ListAsync(
        string? organizationId, int startIndex, int count, CancellationToken ct = default)
    {
        var (filter, values) = DynamoClientStore.ConfigScanFilter(partitioner, Profile);
        return await PageProfilesAsync(filter, values, startIndex, count,
            u => organizationId is null || string.Equals(u.OrganizationId, organizationId, StringComparison.Ordinal), ct).ConfigureAwait(false);
    }

    public async Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> ListByScimClientAsync(
        string scimClientId, int startIndex, int count, CancellationToken ct = default)
    {
        var (filter, values) = DynamoClientStore.ConfigScanFilter(partitioner, Profile);
        var v = new Dictionary<string, AttributeValue>(values) { [":sc"] = new() { S = scimClientId } };
        return await PageProfilesAsync($"{filter} AND scimClient = :sc", v, startIndex, count, _ => true, ct).ConfigureAwait(false);
    }

    public Task<UserPage> ListPageAsync(string? organizationId, int count, string? continuationToken, CancellationToken ct = default)
    {
        var (filter, values) = DynamoClientStore.ConfigScanFilter(partitioner, Profile);
        return ReadPageAsync(filter, values,
            u => organizationId is null || string.Equals(u.OrganizationId, organizationId, StringComparison.Ordinal),
            count, continuationToken, ct);
    }

    public Task<UserPage> ListByScimClientPageAsync(string scimClientId, int count, string? continuationToken, CancellationToken ct = default)
    {
        var (filter, values) = DynamoClientStore.ConfigScanFilter(partitioner, Profile);
        var v = new Dictionary<string, AttributeValue>(values) { [":sc"] = new() { S = scimClientId } };
        return ReadPageAsync($"{filter} AND scimClient = :sc", v, _ => true, count, continuationToken, ct);
    }

    // Native-continuation cursor page: resumes the scan from the token's ExclusiveStartKey, so page N
    // costs one scan segment instead of re-walking (and re-decrypting) every skipped row — the exact
    // O(N²) the offset emulation had. The page cap bounds one call's work when a client-side filter
    // matches almost nothing.
    private async Task<UserPage> ReadPageAsync(
        string filter, IReadOnlyDictionary<string, AttributeValue> values, Func<AuthUser, bool> keep,
        int count, string? continuationToken, CancellationToken ct)
    {
        var results = new List<AuthUser>();
        var startKey = DecodeContinuation(continuationToken);
        string? nextToken = null;
        var pagesConsumed = 0;

        while (true)
        {
            // The caller's count is a page-size HINT (see IUserStore.ListPageAsync), and it became the scan
            // page size verbatim — so a caller asking for ten million rows asked DynamoDB for them in one
            // segment. Clamped at both ends: the floor keeps a filtered scan from crawling, the ceiling
            // keeps one call's working set bounded regardless of what the caller asked for.
            var (items, lastKey) = await users.ScanPageAsync(filter, values, startKey, Math.Clamp(count, 25, 500), ct).ConfigureAwait(false);
            foreach (var item in items)
            {
                AuthUser user;
                try
                {
                    user = await ReadUserAsync(item, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    continue; // one undecryptable/corrupt row must not fail the page
                }
                if (keep(user)) results.Add(user);
            }

            if (lastKey is null) { nextToken = null; break; }
            startKey = lastKey;
            nextToken = EncodeContinuation(lastKey);
            if (results.Count >= count || ++pagesConsumed >= 10) break;
        }

        return new UserPage(results, nextToken);
    }

    private static string? EncodeContinuation(Dictionary<string, AttributeValue>? lastKey)
    {
        if (lastKey is null) return null;
        var flat = lastKey.ToDictionary(kv => kv.Key, kv => kv.Value.S ?? string.Empty);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(flat, AwsJsonContext.Default.DictionaryStringString)));
    }

    private static Dictionary<string, AttributeValue>? DecodeContinuation(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        try
        {
            var flat = JsonSerializer.Deserialize(
                Encoding.UTF8.GetString(Convert.FromBase64String(token)), AwsJsonContext.Default.DictionaryStringString);
            return flat?.ToDictionary(kv => kv.Key, kv => new AttributeValue { S = kv.Value });
        }
        catch (FormatException) { return null; } // malformed token → restart from the beginning
        catch (JsonException) { return null; }
    }

    private async Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> PageProfilesAsync(
        string filter, IReadOnlyDictionary<string, AttributeValue> values, int startIndex, int count, Func<AuthUser, bool> keep, CancellationToken ct)
    {
        var results = new List<AuthUser>();
        var skipped = 0;
        var start = Math.Max(0, startIndex);

        await foreach (var item in users.ScanAsync(filter, values, ct).ConfigureAwait(false))
        {
            var user = await ReadUserAsync(item, ct).ConfigureAwait(false);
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
        // Key-only projection — no document attribute, so no per-row decryption; DynamoDB pages via
        // its native continuation. O(N), unlike the offset re-scan.
        var (filter, values) = DynamoClientStore.ConfigScanFilter(partitioner, Profile);
        await foreach (var item in users.ScanProjectedAsync("pk", filter, values, ct: ct).ConfigureAwait(false))
            yield return partitioner.Strip(item.GetStr("pk"));
    }

    public async IAsyncEnumerable<UserLoginState> EnumerateLoginStatesAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        // Project the promoted non-PII attributes; rows written before the attribute promotion fall
        // back to the document (which is plaintext on such legacy rows — ResolveAsync passthrough).
        var (filter, values) = DynamoClientStore.ConfigScanFilter(partitioner, Profile);
        await foreach (var item in users.ScanProjectedAsync(
            "pk, created, lastLogin, active, failedCount, #d", filter, values,
            names: new Dictionary<string, string> { ["#d"] = DataAttr }, ct: ct).ConfigureAwait(false))
        {
            var id = partitioner.Strip(item.GetStr("pk"));
            if (item.ContainsKey("created"))
            {
                yield return new UserLoginState(id, item.GetDate("created"), item.GetDateOrNull("lastLogin"), item.GetBool("active"));
                continue;
            }
            var user = await ReadUserAsync(item, ct).ConfigureAwait(false);
            yield return new UserLoginState(id, user.CreatedAt, user.LastLoginAt, user.IsActive);
        }
    }

    // ── search ───────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<AuthUser>> SearchAsync(string query, int maxResults = 20, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        query = query.Trim();

        var results = new List<AuthUser>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var byId = await GetAsync(query, ct).ConfigureAwait(false);
        if (byId is not null && seen.Add(byId.Id)) results.Add(byId);

        var byEmail = await FindByEmailAsync(query, ct).ConfigureAwait(false);
        if (byEmail is not null && seen.Add(byEmail.Id)) results.Add(byEmail);

        if (results.Count >= maxResults) return results;

        var prefix = query.ToUpperInvariant();

        // Tokenized: compute the (≤2) prefix-lookup tokens — email local-part and name — in one
        // round-trip. HMAC keys are unordered, so email prefix search uses the local-part prefix
        // index; with tokenization off, the ordered begins_with scan on the exact-email index works.
        string? localPrefixPk = null, namePrefixPk = null;
        if (_indexTokenized)
        {
            var batch = new TokenBatch(_tokenizer);
            Func<string>? localToken = null, nameToken = null;
            var local = LocalPartOf(prefix) ?? prefix;
            // Counted and cut in runes, exactly as NamePrefixesOf writes them (see TextPrefix); cutting
            // at code unit 16 splits a surrogate pair and looks up a token the write side never made.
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
            : CollectAsync(userEmails.ScanAsync(
                "sk = :lk AND begins_with(pk, :p)",
                new Dictionary<string, AttributeValue> { [":lk"] = new() { S = Lookup }, [":p"] = new() { S = partitioner.PK(prefix) } },
                ct), maxResults, ct);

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
            await foreach (var item in userEmailDomains.QueryAsync(pk, ct: ct).ConfigureAwait(false))
            {
                if (seen.Add(item.GetStr("userId"))) ids.Add(item.GetStr("userId"));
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

    // Collect userIds whose name starts with `prefix`. Tokenized: exact-match on the prefix token,
    // plus the legacy range scan for migration-window rows. Off: legacy scheme only. A text longer than a sort key
    // holds begins no name key, and DynamoDB refuses it as a begins_with value.
    private async Task<List<string>> SearchNameIndexAsync(DynamoTable? table, string? tokenPk, string prefix, int maxResults, CancellationToken ct)
    {
        if (table is null || TextPrefix.RuneCount(prefix) < NamePrefixMin
            || Encoding.UTF8.GetByteCount(prefix) > MaxSortKeyBytes)
            return [];

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (tokenPk is not null)
        {
            await foreach (var item in table.QueryAsync(tokenPk, ct: ct).ConfigureAwait(false))
            {
                if (seen.Add(item.GetStr("userId"))) ids.Add(item.GetStr("userId"));
                if (ids.Count >= maxResults) break;
            }
            if (ids.Count >= maxResults) return ids;
        }

        // Legacy scheme (the only scheme when tokenization is off): 2-char bucket partition,
        // sk = "{name}|{userId}", prefix via begins_with.
        await foreach (var item in table.QueryAsync(
            LegacyNamePk(prefix),
            sortKeyCondition: "begins_with(sk, :p)",
            values: new Dictionary<string, AttributeValue> { [":p"] = new() { S = prefix } },
            ct: ct).ConfigureAwait(false))
        {
            if (seen.Add(item.GetStr("userId"))) ids.Add(item.GetStr("userId"));
            if (ids.Count >= maxResults) break;
        }
        return ids;
    }

    private async Task<List<string>> CollectPartitionUserIdsAsync(DynamoTable? table, string? pk, int cap, CancellationToken ct)
    {
        if (table is null || pk is null) return [];
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var item in table.QueryAsync(pk, ct: ct).ConfigureAwait(false))
        {
            if (seen.Add(item.GetStr("userId"))) ids.Add(item.GetStr("userId"));
            if (ids.Count >= cap) break;
        }
        return ids;
    }

    private static async Task<List<string>> CollectAsync(IAsyncEnumerable<Dictionary<string, AttributeValue>> query, int cap, CancellationToken ct)
    {
        var ids = new List<string>();
        await foreach (var item in query.WithCancellation(ct).ConfigureAwait(false))
        {
            ids.Add(item.GetStr("userId"));
            if (ids.Count >= cap) break;
        }
        return ids;
    }

    // ── reindex + migrations (the cold-row encryption backfill surface) ─────────

    public async Task ReindexUserAsync(string userId, CancellationToken ct = default)
    {
        var pk = partitioner.PK(userId);
        // What this call last wrote index items for, so items for a value that has since gone can be removed.
        ProfileIndexValues? written = null;

        // Re-read and retry rather than skip on a lost race: a login stamp moves `_v` without protecting
        // or indexing anything, and UpdateAsync indexes only the fields it changed.
        for (var attempt = 0; attempt < ContendedWriteAttempts; attempt++)
        {
            if (attempt > 0) await Task.Delay(Random.Shared.Next(2, 12), ct).ConfigureAwait(false);

            var item = await users.GetAsync(pk, Profile, ct).ConfigureAwait(false);
            if (item is null)
            {
                if (written is not null) await RemoveProfileIndexesAsync(written, keep: null, userId, ct).ConfigureAwait(false);
                return;
            }

            var user = await ReadUserAsync(item, ct).ConfigureAwait(false);
            var current = ProfileIndexValues.Of(user);
            if (written is not null) await RemoveProfileIndexesAsync(written, current, userId, ct).ConfigureAwait(false);

            // 1. Re-write the profile under the current cipher (plaintext → ciphertext; idempotent), only if
            //    the item is still the one read. Update-only, so a deleted user is not re-created.
            var version = VersionOf(item);
            var writtenVersion = (version ?? 0) + 1;
            if (!await users.UpdateIfVersionAsync(
                    await UserItemAsync(user, writtenVersion, ct).ConfigureAwait(false), version, ct).ConfigureAwait(false))
                continue;
            await LogUpsertAsync("Users", pk, Profile, ct).ConfigureAwait(false);

            // 2. Rewrite the profile-derived indexes under the current keys, dropping legacy rows.
            await WriteProfileIndexesAsync(
                current.NormalizedEmail, current.First, current.Last, userId, dropLegacy: true, ct).ConfigureAwait(false);
            written = current;

            // The items just written must not outlive a delete or a change that landed while writing them.
            var after = await users.GetAsync(pk, Profile, ct).ConfigureAwait(false);
            if (after is null) continue;
            if (VersionOf(after) == writtenVersion) return;
            if (ProfileIndexValues.Of(await ReadUserAsync(after, ct).ConfigureAwait(false)) == written) return;
        }

        throw new InvalidOperationException(
            $"User '{userId}' kept changing while being re-indexed. Run the backfill again.");
    }

    public async Task<int> MigrateExternalIdIndexAsync(bool dryRun, CancellationToken ct = default)
    {
        if (!_indexTokenized) return 0;

        var (filter, values) = LookupScanFilter();
        var count = 0;
        await foreach (var item in userExternalIds.ScanAsync(filter, values, ct).ConfigureAwait(false))
        {
            var composite = partitioner.Strip(item.GetStr("pk"));
            if (!composite.Contains('|')) continue; // already a token (tokens are hex — never contain '|')
            count++;
            if (dryRun) continue;

            var tokenPk = partitioner.PK(await _tokenizer.TokenizeAsync(composite, ct).ConfigureAwait(false));
            if (string.Equals(tokenPk, item.GetStr("pk"), StringComparison.Ordinal)) continue; // defensive
            await userExternalIds.PutAsync(LookupItem(tokenPk, item.GetStr("userId")), ct).ConfigureAwait(false);
            await LogUpsertAsync("UserExternalIds", tokenPk, Lookup, ct).ConfigureAwait(false);
            await DeleteOwnedExternalIdAsync(item.GetStr("pk"), item.GetStr("userId"), ct).ConfigureAwait(false);
        }
        return count;
    }

    public async Task<int> MigrateUserLoginsAsync(bool dryRun, CancellationToken ct = default)
    {
        if (!_indexTokenized) return 0;

        var range = partitioner.RangeForEnv();
        var (filter, values) = range is null
            ? ((string?)null, (IReadOnlyDictionary<string, AttributeValue>?)null)
            : ("pk >= :lo AND pk < :hi", new Dictionary<string, AttributeValue>
            {
                [":lo"] = new() { S = range.Value.Low },
                [":hi"] = new() { S = range.Value.High },
            });

        var count = 0;
        await foreach (var item in userLogins.ScanAsync(filter, values, ct).ConfigureAwait(false))
        {
            var sk = item.GetStr("sk");
            var isForward = sk == Lookup;
            var isReverse = sk.StartsWith(LoginPrefix, StringComparison.Ordinal);
            if (!isForward && !isReverse) continue;

            // Legacy iff the key still carries the plaintext composite (contains '|'); a token is hex.
            var legacy = isForward
                ? partitioner.Strip(item.GetStr("pk")).Contains('|')
                : sk[LoginPrefix.Length..].Contains('|');
            if (!legacy) continue;
            // The key of a legacy row is plaintext, but its columns are ciphertext when a cipher was on before
            // the tokenizer. The token is of the plaintext.
            ExternalLoginInfo login;
            try
            {
                login = await ReadLoginAsync(item, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // The row key holds the provider key and the cipher's message may too, so neither is logged.
                Logger?.LogWarning(
                    "Login of user {UserId} at provider {Provider} was not migrated: it could not be decrypted "
                    + "({Error}).", item.GetStr("userId"), item.GetStr("provider"), ex.GetType().Name);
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
                    await TryDeleteRowAsync(userLogins, item.GetStr("pk"), sk, "UserLogins", ct).ConfigureAwait(false);
                    continue;
                }
            }
            var moved = await EncryptedLoginItemAsync(
                isForward ? partitioner.PK(token) : item.GetStr("pk"),
                isForward ? Lookup : $"{LoginPrefix}{token}",
                login, ct).ConfigureAwait(false);
            // Write new first, and only where there is none: a row already under the token is newer than this one.
            // One for the same user is recorded too, as an earlier run may have stopped between the two.
            if (await userLogins.PutIfAbsentAsync(moved, ct).ConfigureAwait(false)
                || (await userLogins.GetAsync(moved.GetStr("pk"), moved.GetStr("sk"), ct: ct).ConfigureAwait(false))?.GetStr("userId") == login.UserId)
                await LogUpsertAsync("UserLogins", moved.GetStr("pk"), moved.GetStr("sk"), ct).ConfigureAwait(false);
            await TryDeleteRowAsync(userLogins, item.GetStr("pk"), sk, "UserLogins", ct).ConfigureAwait(false); // then drop legacy
        }
        return count;
    }

    // ── external ids ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Binds (clientId, externalId) to a user, refusing to take a binding another user already holds.
    /// </summary>
    /// <remarks>
    /// The row is a single (clientId, externalId) → userId mapping and it was written with a blind
    /// PutItem, so assigning user B an externalId user A already held repointed it: A's own record still
    /// claimed the value, but the index — and therefore the connector's `externalId eq` lookup and its
    /// "update A" write — resolved to B. The SCIM endpoints now check first, but that is a
    /// check-then-act; the store is the only layer that can make it stick.
    /// </remarks>
    public async Task SetExternalIdAsync(string userId, string clientId, string externalId, CancellationToken ct = default)
    {
        var pk = partitioner.PK(await _tokenizer.TokenizeAsync($"{clientId}|{externalId}", ct).ConfigureAwait(false));
        if (!await userExternalIds.PutIfAbsentAsync(LookupItem(pk, userId), ct).ConfigureAwait(false))
        {
            // Re-asserting a user's own binding is ordinary (a retried sync, a no-op PUT) and must stay
            // idempotent; a different user holding it is the collision this exists to catch.
            var existing = await userExternalIds.GetAsync(pk, Lookup, ct).ConfigureAwait(false);
            var owner = existing?.GetS("userId");
            if (owner is { Length: > 0 } && !string.Equals(owner, userId, StringComparison.Ordinal))
            {
                // A row naming an account that is gone (a delete before rows went with it) holds nothing.
                // Taken only as it was read, and only into an empty place, so one claim of it wins.
                if (await ExistsAsync(owner, ct).ConfigureAwait(false)
                    || !await userExternalIds.DeleteIfAttrEqualsAsync(pk, Lookup, "userId", owner, ct).ConfigureAwait(false)
                    || !await userExternalIds.PutIfAbsentAsync(LookupItem(pk, userId), ct).ConfigureAwait(false))
                    throw new InvalidOperationException(
                        $"The externalId is already assigned to a different user ({pk}).");
            }
            else
            {
                await userExternalIds.PutAsync(LookupItem(pk, userId), ct).ConfigureAwait(false);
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
    // the seams are the Null defaults, so single-tenant hosts keep the historical layout.

    public async Task AddLoginAsync(ExternalLoginInfo login, CancellationToken ct = default)
    {
        var token = await _tokenizer.TokenizeAsync($"{login.Provider}|{login.ProviderKey}", ct).ConfigureAwait(false);
        var forward = await EncryptedLoginItemAsync(partitioner.PK(token), Lookup, login, ct).ConfigureAwait(false);
        var reverse = new Dictionary<string, AttributeValue>(forward)
        {
            [Dyn.Pk] = new AttributeValue { S = partitioner.PK(login.UserId) },
            [Dyn.Sk] = new AttributeValue { S = $"{LoginPrefix}{token}" },
        };
        await userLogins.PutAsync(forward, ct).ConfigureAwait(false);
        await userLogins.PutAsync(reverse, ct).ConfigureAwait(false);
        await LogUpsertBatchAsync("UserLogins", [
            (forward.GetStr("pk"), forward.GetStr("sk")),
            (reverse.GetStr("pk"), reverse.GetStr("sk")),
        ], ct).ConfigureAwait(false);
    }

    public async Task RemoveLoginAsync(string userId, string provider, string providerKey, CancellationToken ct = default)
    {
        var token = await _tokenizer.TokenizeAsync($"{provider}|{providerKey}", ct).ConfigureAwait(false);
        var reversePk = partitioner.PK(userId);

        await DeleteOwnedLoginAsync(partitioner.PK(token), userId, ct).ConfigureAwait(false);
        await TryDeleteRowAsync(userLogins, reversePk, $"{LoginPrefix}{token}", "UserLogins", ct).ConfigureAwait(false);
        if (_indexTokenized)
        {
            // Also drop any not-yet-migrated legacy rows keyed on the plaintext composite.
            await DeleteOwnedLoginAsync(partitioner.PK($"{provider}|{providerKey}"), userId, ct).ConfigureAwait(false);
            await TryDeleteRowAsync(userLogins, reversePk, $"{LoginPrefix}{provider}|{providerKey}", "UserLogins", ct).ConfigureAwait(false);
        }
    }

    public async Task<ExternalLoginInfo?> FindLoginAsync(string provider, string providerKey, CancellationToken ct = default)
    {
        var token = await _tokenizer.TokenizeAsync($"{provider}|{providerKey}", ct).ConfigureAwait(false);
        var item = await userLogins.GetAsync(partitioner.PK(token), Lookup, ct).ConfigureAwait(false);
        if (item is null && _indexTokenized)
            item = await userLogins.GetAsync(partitioner.PK($"{provider}|{providerKey}"), Lookup, ct).ConfigureAwait(false);
        return item is null ? null : await ReadLoginAsync(item, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ExternalLoginInfo>> GetLoginsAsync(string userId, CancellationToken ct = default)
    {
        var results = new List<ExternalLoginInfo>();
        await foreach (var item in userLogins.QueryAsync(
            partitioner.PK(userId),
            sortKeyCondition: "begins_with(sk, :p)",
            values: new Dictionary<string, AttributeValue> { [":p"] = new() { S = LoginPrefix } },
            ct: ct).ConfigureAwait(false))
        {
            results.Add(await ReadLoginAsync(item, ct).ConfigureAwait(false));
        }
        return results;
    }

    // ── index-row helpers ────────────────────────────────────────────────────────

    private static Dictionary<string, AttributeValue> LookupItem(string pk, string userId)
    {
        var item = Dyn.Item(pk, Lookup);
        item.PutS("userId", userId);
        return item;
    }

    private static Dictionary<string, AttributeValue> EmailIndexItem(string pk, string userId)
    {
        var item = LookupItem(pk, userId);
        item.PutS(Revision, Guid.NewGuid().ToString("N"));
        return item;
    }

    /// <summary>
    /// Writes the email→userId binding with an insert-if-absent, and accepts an existing row only when
    /// it already names this user.
    /// </summary>
    /// <remarks>
    /// This row is the authority for <see cref="FindByEmailAsync"/> — password login, password reset,
    /// SCIM matching and federated account linking all resolve an identity through it. Every write of
    /// it was an unconditional PutItem, so it would happily repoint an existing binding at a different
    /// user; uniqueness rested entirely on callers doing a FindByEmailAsync first, which is a
    /// check-then-act with several round trips of gap. Two concurrent registrations for one address
    /// could therefore both pass their check and the second silently take ownership of the first's
    /// login identifier. The Azure store was given this guarantee; this is the same one, on the
    /// backend that was left behind.
    /// </remarks>
    private async Task ClaimEmailIndexAsync(string emailPk, string userId, CancellationToken ct)
    {
        var item = EmailIndexItem(emailPk, userId);
        if (!await userEmails.PutIfAbsentAsync(item, ct).ConfigureAwait(false))
        {
            // Already bound. Re-registering the same user's own address is ordinary (a reindex, a
            // retried write, a no-op profile update) and must stay idempotent; a different user holding
            // it is the collision this exists to catch.
            var existing = await userEmails.GetAsync(emailPk, Lookup, ct).ConfigureAwait(false);
            var owner = existing?.GetS("userId");
            if (owner is { Length: > 0 } && !string.Equals(owner, userId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"The email address is already registered to a different user ({emailPk}).");

            // Same user, or a row with no usable userId — rewrite so the binding is well-formed.
            await userEmails.PutAsync(item, ct).ConfigureAwait(false);
        }

        await LogUpsertAsync("UserEmails", emailPk, Lookup, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The claim <see cref="CreateAsync"/> makes: as <see cref="ClaimEmailIndexAsync"/>, except that an
    /// item naming a user who has no profile is replaced, since no account can be reached through it.
    /// </summary>
    /// <remarks>
    /// The index item is read first and the profile second. A create writes its profile before it claims,
    /// so in that order a create in progress never reads as a missing user. The replacement applies only
    /// to the item as read; if it changed in between, the claim runs once more from the start.
    /// </remarks>
    private async Task ClaimEmailIndexForNewUserAsync(string emailPk, string userId, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var item = EmailIndexItem(emailPk, userId);
            if (await userEmails.PutIfAbsentAsync(item, ct).ConfigureAwait(false))
            {
                await LogUpsertAsync("UserEmails", emailPk, Lookup, ct).ConfigureAwait(false);
                return;
            }

            var existing = await userEmails.GetAsync(emailPk, Lookup, ct).ConfigureAwait(false);
            if (existing is null) continue;

            var owner = existing.GetS("userId");
            var anotherUser = !string.IsNullOrEmpty(owner) && !string.Equals(owner, userId, StringComparison.Ordinal);
            if (anotherUser && await users.GetAsync(partitioner.PK(owner!), Profile, ct).ConfigureAwait(false) is not null)
                break;

            if (!await userEmails.PutIfAttrsMatchAsync(
                    item, [new("userId", owner), new(Revision, existing.GetS(Revision))], ct).ConfigureAwait(false))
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
        var existing = await userEmails.GetAsync(pk, Lookup, ct).ConfigureAwait(false);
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
        var item = Dyn.Item(pk, userId);
        item.PutS("userId", userId);
        await userEmailDomains!.PutAsync(item, ct).ConfigureAwait(false);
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
        await Task.WhenAll(tokens.Select(token =>
        {
            var item = Dyn.Item(partitioner.PK(token), userId);
            item.PutS("userId", userId);
            return userEmailLocalPrefixes!.PutAsync(item, ct);
        })).ConfigureAwait(false);
        await LogUpsertBatchAsync("UserEmailLocalPrefixes", tokens.Select(t => (partitioner.PK(t), userId)), ct).ConfigureAwait(false);
    }

    private async Task DeleteEmailLocalPrefixIndexAsync(IReadOnlyList<string> tokens, string userId, CancellationToken ct)
    {
        foreach (var token in tokens)
            await TryDeleteRowAsync(userEmailLocalPrefixes!, partitioner.PK(token), userId, "UserEmailLocalPrefixes", ct).ConfigureAwait(false);
    }

    // Tokenized: one row per name prefix, pk = HMAC(prefix), sk = userId — "starts with p" becomes an
    // exact partition lookup. Off: the legacy single row (2-char bucket pk, sk = "{name}|{userId}").
    // The two shapes never collide, so both coexist during migration; search reads both.
    private async Task WriteNameIndexAsync(DynamoTable table, IReadOnlyList<string>? tokens, string changeTable, string normalizedName, string userId, CancellationToken ct)
    {
        if (tokens is not null)
        {
            await Task.WhenAll(tokens.Select(token =>
            {
                var item = Dyn.Item(partitioner.PK(token), userId);
                item.PutS("userId", userId);
                return table.PutAsync(item, ct);
            })).ConfigureAwait(false);
            await LogUpsertBatchAsync(changeTable, tokens.Select(t => (partitioner.PK(t), userId)), ct).ConfigureAwait(false);
            return;
        }
        var item = Dyn.Item(LegacyNamePk(normalizedName), LegacyNameSk(normalizedName, userId));
        item.PutS("userId", userId);
        await table.PutAsync(item, ct).ConfigureAwait(false);
        await LogUpsertAsync(changeTable, LegacyNamePk(normalizedName), LegacyNameSk(normalizedName, userId), ct).ConfigureAwait(false);
    }

    // keptName is the name the account holds now: two long names can be cut to one row key, and that row is
    // then the kept name's.
    private async Task DeleteNameIndexAsync(DynamoTable table, IReadOnlyList<string>? tokens, string normalizedName, string userId, string tombstoneTable, CancellationToken ct, string? keptName = null)
    {
        if (tokens is not null)
        {
            foreach (var token in tokens)
                await TryDeleteRowAsync(table, partitioner.PK(token), userId, tombstoneTable, ct).ConfigureAwait(false);
            // Migration window: also remove any legacy row for this name.
        }
        var pk = LegacyNamePk(normalizedName);
        var sk = LegacyNameSk(normalizedName, userId);
        // Where the key is cut only for the change log's sake, a save from before names were cut could write the row
        // under the whole name and then fail on the log. The log cannot hold that key, so the row goes unrecorded.
        var whole = $"{normalizedName}|{userId}";
        if (sk != whole && Encoding.UTF8.GetByteCount(whole) <= MaxSortKeyBytes)
            await table.DeleteAsync(pk, whole, ct).ConfigureAwait(false);
        if (keptName is not null && pk == LegacyNamePk(keptName) && sk == LegacyNameSk(keptName, userId))
            return;
        await TryDeleteRowAsync(table, pk, sk, tombstoneTable, ct).ConfigureAwait(false);
    }

    // Two runes, not two code units: a name whose second character is non-BMP ("A😀…") sliced at two
    // code units yields a bare high surrogate as the partition key.
    private string LegacyNamePk(string normalizedName)
        => partitioner.PK(TextPrefix.Take(normalizedName, NamePrefixMin));

    // DynamoDB's limit on a sort key, in bytes of UTF-8.
    private const int MaxSortKeyBytes = 1024;

    // "{name}|{userId}", the name cut on a whole character where the key would not fit. The change log keys this row
    // by its pk and sk joined with a separator, so where there is one the joined key has to fit too.
    private string LegacyNameSk(string normalizedName, string userId)
    {
        var room = MaxSortKeyBytes - Encoding.UTF8.GetByteCount(userId) - 1;
        if (tombstones is not null) room -= Encoding.UTF8.GetByteCount(LegacyNamePk(normalizedName)) + 1;

        var end = 0;
        foreach (var rune in normalizedName.EnumerateRunes())
        {
            room -= rune.Utf8SequenceLength;
            if (room < 0) break;
            end += rune.Utf16SequenceLength;
        }

        return $"{normalizedName[..end]}|{userId}";
    }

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
    private async Task TryDeleteRowAsync(DynamoTable table, string pk, string sk, string tombstoneTable, CancellationToken ct)
    {
        if (tombstones is not null)
            await tombstones.WriteAsync(tombstoneTable, pk, sk, ct).ConfigureAwait(false);
        await table.DeleteAsync(pk, sk, ct).ConfigureAwait(false);
    }

    private (string? Filter, IReadOnlyDictionary<string, AttributeValue>? Values) LookupScanFilter()
    {
        var range = partitioner.RangeForEnv();
        if (range is null)
            return ("sk = :lk", new Dictionary<string, AttributeValue> { [":lk"] = new() { S = Lookup } });
        return ("sk = :lk AND pk >= :lo AND pk < :hi", new Dictionary<string, AttributeValue>
        {
            [":lk"] = new() { S = Lookup },
            [":lo"] = new() { S = range.Value.Low },
            [":hi"] = new() { S = range.Value.High },
        });
    }

    private async Task<Dictionary<string, AttributeValue>> EncryptedLoginItemAsync(string pk, string sk, ExternalLoginInfo login, CancellationToken ct)
    {
        // Encrypt providerKey (+ displayName) once per call; passthrough under the Null cipher.
        var toProtect = new List<string> { login.ProviderKey };
        if (!string.IsNullOrEmpty(login.DisplayName)) toProtect.Add(login.DisplayName);
        var ciphertexts = await _cipher.ProtectManyAsync(toProtect, ct).ConfigureAwait(false);

        var item = Dyn.Item(pk, sk);
        item.PutS("userId", login.UserId);
        item.PutS("provider", login.Provider);
        item.PutS("providerKey", ciphertexts[0]);
        item.PutS("displayName", ciphertexts.Count > 1 ? ciphertexts[1] : login.DisplayName);
        return item;
    }

    private async Task<ExternalLoginInfo> ReadLoginAsync(Dictionary<string, AttributeValue> item, CancellationToken ct)
    {
        var providerKey = await _cipher.ResolveAsync(item.GetStr("providerKey"), ct).ConfigureAwait(false);
        var displayName = item.GetS("displayName");
        if (!string.IsNullOrEmpty(displayName))
            displayName = await _cipher.ResolveAsync(displayName, ct).ConfigureAwait(false);
        return new ExternalLoginInfo
        {
            UserId = item.GetStr("userId"),
            Provider = item.GetStr("provider"),
            ProviderKey = providerKey,
            DisplayName = displayName,
        };
    }

    private static Dictionary<string, AttributeValue> KeyOf(string pk, string sk) => new()
    {
        [Dyn.Pk] = new AttributeValue { S = pk },
        [Dyn.Sk] = new AttributeValue { S = sk },
    };
}
