using System.Runtime.CompilerServices;
using Authagonal.Core.Models;

namespace Authagonal.Core.Stores;

public interface IUserStore
{
    Task<AuthUser?> GetAsync(string userId, CancellationToken ct = default);
    Task<AuthUser?> FindByEmailAsync(string email, CancellationToken ct = default);
    Task CreateAsync(AuthUser user, CancellationToken ct = default);

    /// <summary>
    /// Writes an existing user. It never creates one: when the user is not there (deleted since the caller
    /// read it) an implementation throws <see cref="UserNotFoundException"/>.
    /// </summary>
    Task UpdateAsync(AuthUser user, CancellationToken ct = default);

    /// <summary>
    /// Removes the user and what points at them: the address and name indexes, the external logins, and the
    /// externalId row a directory bound (<see cref="AuthUser.ScimProvisionedByClientId"/> with
    /// <see cref="AuthUser.ExternalId"/>), so an account later created under the same id inherits none of them.
    /// </summary>
    Task DeleteAsync(string userId, CancellationToken ct = default);

    /// <summary>
    /// Atomically record a failed login: increment AccessFailedCount and, when it reaches
    /// <paramref name="maxAttempts"/>, set the lockout window and reset the counter. Returns true if
    /// the account is now locked. Implementations should use optimistic concurrency so concurrent
    /// failures aren't lost — a plain read-modify-write lets an attacker exceed the lockout threshold
    /// with parallel requests. The default is that non-atomic read-modify-write (correct for
    /// single-process stores); durable backends override it with an increment made by the database, or a
    /// conditional update + retry.
    /// </summary>
    /// <exception cref="FailedLoginNotRecordedException">
    /// An implementation gave up without writing this failure. It must not return false for that.
    /// </exception>
    async Task<bool> RecordFailedLoginAsync(string userId, int maxAttempts, TimeSpan lockoutDuration, CancellationToken ct = default)
    {
        var user = await GetAsync(userId, ct);
        if (user is null)
            return false;

        user.AccessFailedCount++;
        var locked = false;
        if (user.LockoutEnabled && user.AccessFailedCount >= maxAttempts)
        {
            user.LockoutEnd = DateTimeOffset.UtcNow.Add(lockoutDuration);
            user.AccessFailedCount = 0;
            locked = true;
        }
        user.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await UpdateAsync(user, ct);
        }
        catch (UserNotFoundException)
        {
            return false; // Deleted since the read: nothing to lock.
        }
        return locked;
    }

    /// <summary>
    /// Record a successful login: reset the lockout counter, stamp the login time, and optionally store a
    /// rehashed password. This exists as a separate method from <see cref="UpdateAsync"/> so an encrypting
    /// store can persist ONLY these plaintext auth columns without decrypting and re-encrypting every PII
    /// field (which a full update does) just to write a timestamp on the hottest path. The default is the
    /// straightforward read-modify-write; encrypting backends override it to skip the crypto round-trips.
    /// </summary>
    /// <remarks>
    /// Re-reads and retries when the write is refused for concurrency. <see cref="UpdateAsync"/> refuses a
    /// write whose <c>ConcurrencyToken</c> no longer matches the stored record, deliberately: it cannot know
    /// which of two conflicting intents should win, and merging an admin's edit with a login would be a
    /// guess. That reasoning does not reach this method. Everything it writes is login state with
    /// last-writer-wins semantics — the failure counter goes to zero, the lockout clears, the timestamps
    /// move forward — so re-reading and reapplying is not a guess, it is the same answer against a fresher
    /// record.
    ///
    /// Without the retry the refusal escapes as an unhandled exception on a login that has ALREADY
    /// SUCCEEDED. Observed on <c>POST /api/auth/mfa/verify</c>: the second factor verified, this threw while
    /// stamping the login, and the user was returned to the challenge screen with <c>server_error</c> — a
    /// correct code, rejected, on the step that exists to let them in. The password path races less and so
    /// hid it.
    ///
    /// Bounded at three attempts and then rethrown: a persistent refusal means something is genuinely
    /// contending for the record, and swallowing it would trade a visible failure for a silently unrecorded
    /// login.
    /// </remarks>
    async Task RecordSuccessfulLoginAsync(string userId, string? rehashedPassword = null, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var user = await GetAsync(userId, ct);
            if (user is null) return;
            user.AccessFailedCount = 0;
            user.LockoutEnd = null;
            user.LastLoginAt = DateTimeOffset.UtcNow;
            user.UpdatedAt = DateTimeOffset.UtcNow;
            if (rehashedPassword is not null) user.PasswordHash = rehashedPassword;

            try
            {
                await UpdateAsync(user, ct);
                return;
            }
            catch (InvalidOperationException) when (attempt < 2)
            {
                // The next pass re-reads, picking up the token the winning writer left behind.
            }
            catch (UserNotFoundException)
            {
                return; // Deleted since the read: nothing to record.
            }
        }
    }

    /// <summary>
    /// Replace <paramref name="verifiedPasswordHash"/>, the hash a password was just verified against, with
    /// <paramref name="rehashedPassword"/>, and nothing else: the failed-login count, the lockout and the login
    /// time stay as they are. Writes only while the user exists and still holds the verified hash. A password
    /// changed since, or a user deleted since, is left as it is and the call returns normally.
    /// </summary>
    /// <remarks>
    /// The default re-reads, compares and writes through <see cref="UpdateAsync"/>, retrying a refused write. An
    /// override should make it one conditional write, on the version of the row the compared hash was read from,
    /// that, like <see cref="UpdateAsync"/>, never creates a row. Compare the hash as the store's own read
    /// returns it, not as it is held at rest.
    /// </remarks>
    async Task RecordPasswordRehashAsync(
        string userId, string verifiedPasswordHash, string rehashedPassword, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var user = await GetAsync(userId, ct);
            if (user is null || !string.Equals(user.PasswordHash, verifiedPasswordHash, StringComparison.Ordinal))
                return;

            user.PasswordHash = rehashedPassword;
            user.UpdatedAt = DateTimeOffset.UtcNow;

            try
            {
                await UpdateAsync(user, ct);
                return;
            }
            catch (UserNotFoundException)
            {
                return; // Deleted since the read: nothing to upgrade.
            }
            catch (InvalidOperationException) when (attempt < 2)
            {
                // The next pass re-reads, picking up the token the winning writer left behind.
            }
        }
    }

    Task<bool> ExistsAsync(string userId, CancellationToken ct = default);

    Task<AuthUser?> FindByExternalIdAsync(string clientId, string externalId, CancellationToken ct = default);
    Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> ListAsync(string? organizationId, int startIndex, int count, CancellationToken ct = default);
    Task<(IReadOnlyList<AuthUser> Users, bool HasMore)> ListByScimClientAsync(string scimClientId, int startIndex, int count, CancellationToken ct = default);

    /// <summary>
    /// Cursor-paged user list (F26): resumes from an opaque continuation token instead of an offset,
    /// so page N of a large tenant costs one storage page — offset paging re-enumerates (and, with
    /// field encryption on, re-DECRYPTS) every skipped row on every page, quadratic over a pagination
    /// pass. <paramref name="count"/> is a page-size hint, not a guarantee (a server-filtered page
    /// may return fewer, or slightly more when short pages are coalesced). A null
    /// <see cref="UserPage.ContinuationToken"/> means the listing is exhausted. Default: emulates
    /// over the offset <see cref="ListAsync"/> (token = numeric index) for non-table stores;
    /// table-backed stores override with native continuation tokens.
    /// </summary>
    async Task<UserPage> ListPageAsync(string? organizationId, int count, string? continuationToken, CancellationToken ct = default)
    {
        var start = int.TryParse(continuationToken, out var s) ? s : 0;
        var (users, hasMore) = await ListAsync(organizationId, start, count, ct);
        return new UserPage(users, hasMore ? (start + users.Count).ToString() : null);
    }

    /// <summary>Cursor-paged variant of <see cref="ListByScimClientAsync"/> — see
    /// <see cref="ListPageAsync"/> for the token contract.</summary>
    async Task<UserPage> ListByScimClientPageAsync(string scimClientId, int count, string? continuationToken, CancellationToken ct = default)
    {
        var start = int.TryParse(continuationToken, out var s) ? s : 0;
        var (users, hasMore) = await ListByScimClientAsync(scimClientId, start, count, ct);
        return new UserPage(users, hasMore ? (start + users.Count).ToString() : null);
    }
    Task<IReadOnlyList<AuthUser>> SearchAsync(string query, int maxResults = 20, CancellationToken ct = default);

    /// <summary>
    /// Find users whose email is at <paramref name="domain"/> (e.g. "acme.com") — backed by the
    /// email-domain blind index. Default returns empty for stores that don't implement it.
    /// </summary>
    Task<IReadOnlyList<AuthUser>> SearchByEmailDomainAsync(string domain, int maxResults = 50, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<AuthUser>>([]);

    /// <summary>
    /// The users holding <paramref name="roleName"/>, backed by the role membership index.
    /// </summary>
    /// <remarks>
    /// Throws rather than returning empty on a store with no such index, because an empty answer to
    /// "who holds this role" is indistinguishable from "nobody does" — and code acting on that
    /// distinction is deciding who administers something. A caller that would rather degrade than
    /// fail can catch it; a caller that silently believed an empty list could not.
    /// </remarks>
    /// <exception cref="NotSupportedException">The store does not index role membership.</exception>
    Task<IReadOnlyList<AuthUser>> ListUsersInRoleAsync(string roleName, int maxResults = 200, CancellationToken ct = default)
        => throw new NotSupportedException(
            $"{GetType().Name} does not index role membership, so it cannot list the users in a role.");

    /// <summary>
    /// Re-write one user to the current at-rest scheme: re-encrypt the profile's PII and rewrite the
    /// profile-derived index rows (email, domain, first/last name) under the current keys, removing any
    /// legacy-keyed rows. Idempotent — the cold-row backfill for enabling encryption. Default is a no-op.
    /// </summary>
    Task ReindexUserAsync(string userId, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Stream every user's id for this store, cheaply: id-only (no PII decryption) and paged via the
    /// backend's native continuation, so it is O(N) rather than the O(N²) offset re-scan of
    /// <see cref="ListAsync"/> that also decrypts every skipped row. Used by the cold-row encryption
    /// backfill, which only needs ids to feed <see cref="ReindexUserAsync"/>. Default yields nothing.
    /// </summary>
    async IAsyncEnumerable<string> EnumerateUserIdsAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        yield break;
    }

    /// <summary>
    /// Re-key legacy plaintext-keyed <c>UserExternalIds</c> forward-index rows to blind-index tokens.
    /// Unlike the profile-derived indexes (email/domain/name), externalId rows are NOT reachable from
    /// <see cref="ReindexUserAsync"/> — there is no userId→externalId reverse index — so migrating them
    /// requires a standalone table scan. Idempotent (already-tokenized rows are skipped); write-before-delete
    /// keeps lookups live. No-op when tokenization is off. Returns the number of legacy rows found
    /// (<paramref name="dryRun"/>) or migrated (live run) — a live-run 0 means the index is fully tokenized.
    /// Default: no-op (non-tokenizing / non-table stores).
    /// </summary>
    Task<int> MigrateExternalIdIndexAsync(bool dryRun, CancellationToken ct = default) => Task.FromResult(0);

    /// <summary>
    /// Re-key + encrypt legacy plaintext <c>UserLogins</c> rows (forward lookup + reverse per-user list) to
    /// the blind-index scheme: HMAC-token lookup keys, encrypted ProviderKey/DisplayName columns. Like
    /// <see cref="MigrateExternalIdIndexAsync"/> it is a standalone table scan (no reverse index to drive a
    /// per-user rewrite), write-before-delete, idempotent. Returns rows found (<paramref name="dryRun"/>) /
    /// migrated (live run); a row whose columns cannot be decrypted is left as it is and in neither count.
    /// Default: no-op.
    /// </summary>
    Task<int> MigrateUserLoginsAsync(bool dryRun, CancellationToken ct = default) => Task.FromResult(0);

    /// <summary>
    /// Write the organization-membership index rows for users that predate the index, then mark it
    /// authoritative so <see cref="ListAsync"/> and <see cref="ListPageAsync"/> answer an
    /// organization filter from the index instead of scanning and filtering every user.
    /// </summary>
    /// <remarks>
    /// Returns the number of organization members written (or, on <paramref name="dryRun"/>, that would
    /// be). Idempotent, so re-runs are safe and a partial run resumes by running again. Until a live run
    /// completes, an organization filter keeps taking the correct-but-slow scan path — the index is
    /// maintained from the moment it is configured, but it is not TRUSTED until something has confirmed
    /// it covers accounts created before then. Default: no-op for stores with no such index, which
    /// leaves them permanently on their existing filter and is the right answer for them.
    /// </remarks>
    Task<int> MigrateOrganizationIndexAsync(bool dryRun, CancellationToken ct = default) => Task.FromResult(0);

    /// <summary>
    /// Assert that the organization index already covers every user, without scanning. For a store
    /// whose users were all created after the index existed — a freshly provisioned tenant — the index
    /// is complete by construction, and this is what stops it taking the scan path until someone runs a
    /// backfill it never needed. Default: no-op.
    /// </summary>
    Task MarkOrganizationIndexCompleteAsync(CancellationToken ct = default) => Task.CompletedTask;

    Task SetExternalIdAsync(string userId, string clientId, string externalId, CancellationToken ct = default);
    Task RemoveExternalIdAsync(string userId, string clientId, string externalId, CancellationToken ct = default);

    Task AddLoginAsync(ExternalLoginInfo login, CancellationToken ct = default);
    /// <summary>
    /// Unlinks the external login from this user. The user's own entry for it is always removed; the sign-in
    /// link is removed only if it names this user, so unlinking a subject that another user holds leaves theirs.
    /// </summary>
    Task RemoveLoginAsync(string userId, string provider, string providerKey, CancellationToken ct = default);
    Task<ExternalLoginInfo?> FindLoginAsync(string provider, string providerKey, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalLoginInfo>> GetLoginsAsync(string userId, CancellationToken ct = default);

    /// <summary>
    /// Streams every user's non-PII login-state snapshot (id, created, last login, active) — for
    /// retention-style sweeps that must evaluate the whole population without decrypting profiles or
    /// materializing the table. Default: per-id <see cref="GetAsync"/> fallback (correct but decrypts);
    /// table-backed stores override with a column-projected scan that touches no encrypted field.
    /// </summary>
    async IAsyncEnumerable<UserLoginState> EnumerateLoginStatesAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var id in EnumerateUserIdsAsync(ct))
        {
            var user = await GetAsync(id, ct);
            if (user is not null)
                yield return new UserLoginState(user.Id, user.CreatedAt, user.LastLoginAt, user.IsActive);
        }
    }
}

/// <summary>A user's non-PII login-state columns, as streamed by
/// <see cref="IUserStore.EnumerateLoginStatesAsync"/>.</summary>
public sealed record UserLoginState(string Id, DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, bool IsActive);

/// <summary>One cursor page of users. <see cref="ContinuationToken"/> is opaque — feed it back to
/// the same List*PageAsync call verbatim; null means no further pages.</summary>
public sealed record UserPage(IReadOnlyList<AuthUser> Users, string? ContinuationToken);
