using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Server;

/// <summary>
/// Single-tenant server-side storage for the auth host's cookie SSO session (an <see cref="ITicketStore"/>).
/// The signed cookie carries only an opaque session id; the authentication ticket lives in a
/// <c>Sessions</c> table, so sessions are <b>instantly revocable</b> (delete the row and the session is dead
/// on the next request) and enumerable per user via a <c>SessionsByUser</c> index. Also implements
/// <see cref="IUserSessionRegistry"/> so the login SPA's "active sessions" section + the
/// <c>/api/auth/sessions</c> endpoints light up. The multi-tenant cloud has its own tenant-sharded
/// equivalent; this is the flavour a self-hosted single-tenant host uses.
/// </summary>
internal sealed class TableTicketStore(
    TableClient sessions,
    TableClient sessionsByUser,
    EnvPartitioner partitioner,
    IHttpContextAccessor httpContextAccessor,
    IServiceProvider? services = null) : ITicketStore, IUserSessionRegistry
{
    internal const string Partition = "session";

    /// <summary><c>HttpContext.Items</c> key for the session the cookie handler signed out on this request.</summary>
    private const string SignedOutItem = "Authagonal.Sessions.SignedOut";

    /// <summary><c>HttpContext.Items</c> key for the sessions a login on this request gave a new id, as the id the
    /// cookie handler holds to the id the session has now.</summary>
    internal const string ReplacedKeysItem = "Authagonal.Sessions.ReplacedKeys";

    /// <summary><c>HttpContext.Items</c> key set when the cookie handler authenticates a session on this request.</summary>
    internal const string AuthenticatedItem = "Authagonal.Sessions.Authenticated";

    /// <summary><c>HttpContext.Items</c> key set when a sign-in on this request raises <c>SigningIn</c>.</summary>
    internal const string SigningInItem = "Authagonal.Sessions.SigningIn";

    /// <summary><c>HttpContext.Items</c> key set when the cookie handler's renewal found no session to renew, or could
    /// not write it, so that <see cref="SessionCookieManager"/> sends no cookie for it.</summary>
    internal const string SessionGoneItem = "Authagonal.Sessions.Gone";

    /// <summary><c>HttpContext.Items</c> key set when the session this request's cookie names was signed over by a
    /// sign-in, so that <see cref="SessionCookieManager"/> does not delete the cookie that took its place.</summary>
    internal const string SignedOverItem = "Authagonal.Sessions.SignedOver";

    // A sign-in leaves this mark for the session it signs over. It is wanted only while a request sent with the old
    // cookie can still be under way; the expiry sweep takes the rows.
    private const string SignedOverPartition = "signed-over";
    private static readonly TimeSpan SignedOverMarkLifetime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// At-rest protection for the serialized ticket. Passthrough when no <see cref="IFieldCipher"/> is
    /// registered, which is the historical layout and keeps an existing deployment reading its own rows.
    /// </summary>
    /// <remarks>
    /// The <c>Data</c> column is the WHOLE authentication ticket, base64 of everything on the principal: the
    /// user's email, name and phone, every federated:* claim, <c>saml_name_id</c>, and — for a connection with
    /// <c>RevalidateOnRefresh</c> — the upstream IdP's refresh token, which is a live credential for another
    /// provider. It was stored in the clear.
    /// <para>
    /// The adversary is the one <c>IFieldCipher</c> and <c>TableSigningKeyStore</c> already name: "a leaked
    /// read-only role, a copied backup, a snapshot, a support export". An operator who registers a cipher is
    /// told PII and upstream tokens are encrypted at rest; every store that holds them honoured that seam
    /// except this one, so the deployment that opted in was the one silently excluded.
    /// </para>
    /// Resolved lazily from the service provider rather than taken as a constructor parameter, because a host
    /// may register its cipher either side of <c>AddAuthagonalServerSideSessions</c> — the same ordering
    /// problem that made the DataProtection check read resolved options rather than configuration.
    /// </remarks>
    private IFieldCipher Cipher =>
        services?.GetService(typeof(IFieldCipher)) as IFieldCipher ?? NullFieldCipher.Instance;

    private ILogger Logger =>
        services?.GetService<ILogger<TableTicketStore>>() ?? (ILogger)NullLogger.Instance;

    private string SessionPk => partitioner.PK(Partition);
    private string UserPk(string userId) => partitioner.PK(Authagonal.AzureProvider.TableKey.ForUserId(userId));

    public async Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        var key = NewKey();
        await WriteAsync(key, ticket, isNew: true);
        return key;
    }

    /// <summary><c>HttpContext.Items</c> key for the session the request's cookie named and this store did not
    /// open.</summary>
    private const string UnopenedKeyItem = "Authagonal.Sessions.Unopened";

    /// <summary>The overload the cookie handler calls.</summary>
    /// <remarks>
    /// The handler does not know the key of a session it was not given, so a login over one that cannot be read
    /// arrives here as a new session. The old row goes with it: kept, a copy of the old cookie would open it once
    /// it could be read again. It goes without being read, and the login succeeds whether or not it goes: it waits
    /// <see cref="SignedOverRemovalLimit"/> for it and no longer.
    /// </remarks>
    public async Task<string> StoreAsync(
        AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var key = await StoreAsync(ticket);
        // This sign-in sends a cookie of its own, which a sign-out later on the request clears.
        httpContext.Items.Remove(SignedOverItem);
        if (httpContext.Items[UnopenedKeyItem] is string unopened)
        {
            await RemoveUnopenedAsync(unopened, UserIdOf(ticket.Principal), cancellationToken);
            httpContext.Items.Remove(UnopenedKeyItem);
        }

        return key;
    }

    // Its upstream refresh token stays, as for any replaced session. Its index row can be named only under the
    // user signing in; where it was another user's, the index row goes when it expires or is revoked from the list.
    private async Task RemoveUnopenedAsync(string key, string userId, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(SignedOverRemovalLimit);
        try
        {
            // The wait is bounded as well as the calls: one that does not return on cancellation would hold the
            // login all the same.
            await DeleteRowsAsync(limit.Token).WaitAsync(limit.Token);
        }
        catch (Exception ex)
        {
            LogFailure(ex, key,
                "was signed in over and could not be removed; its cookie opens it again if it can be read before it expires");
        }

        async Task DeleteRowsAsync(CancellationToken ct)
        {
            await MarkSignedOverAsync(key, ct);
            // The session first: where it stays, so does its index row, and it can still be listed and revoked.
            await DeleteIfExistsAsync(sessions, SessionPk, key, ct);
            if (userId.Length > 0) await DeleteIfExistsAsync(sessionsByUser, UserPk(userId), key, ct);
        }
    }

    private static readonly TimeSpan SignedOverRemovalLimit = TimeSpan.FromSeconds(2);

    // Renewal keeps the same key: refresh the ticket + touch last-seen, but preserve the created-at. It only
    // updates a session that still exists, so one revoked while the request was running stays revoked. A ticket
    // marked as a completed login (CookieSignInHelper.MarkCompletedLogin) is written whether or not the session
    // is still there.
    public Task RenewAsync(string key, AuthenticationTicket ticket) => WriteAsync(key, ticket, isNew: false);

    // The handler also calls this, not StoreAsync, for a sign-in on a request whose cookie named a session, so a
    // login arrives here too: one marked as completed, or one after a sign-out of this key on the same request (a
    // cookie that fails revalidation does that). A login is a new session under a new key, so that a copy of the
    // old cookie does not open it. The handler cannot be told the new key and goes on using the old one, so the
    // pair is recorded: SessionKeyTicketFormat puts the new key in the cookie, and later calls here follow it.
    public async Task RenewAsync(string key, AuthenticationTicket ticket, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var current = CurrentKey(httpContext, key);
        httpContext.Items.Remove(SessionGoneItem);
        httpContext.Items.Remove(SignedOverItem);
        if (httpContext.Items[SignedOutItem] as string != key && !CookieSignInHelper.IsCompletedLogin(ticket.Properties))
        {
            var written = false;
            try
            {
                // Removed while this request was running: a sign-in elsewhere in the browser gave the session a new
                // id, or it was revoked. The handler goes on to send the cookie of the old id, which would replace
                // whatever cookie the browser holds by now.
                if (!await WriteAsync(current, ticket, isNew: false, stands => written = stands))
                    httpContext.Items[SessionGoneItem] = true;
            }
            // The handler renews a session it authenticated as the response starts, so a throw here answers 500 to
            // every request with this cookie for as long as writes fail. A SignInAsync has something to report, and
            // still throws.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && httpContext.Items.ContainsKey(AuthenticatedItem) && !httpContext.Items.ContainsKey(SigningInItem))
            {
                // No cookie: a newer sign-in may have replaced this session, and the old cookie would replace that
                // one's. The browser keeps what it has. Where the session itself was written and only its entry in
                // the user's list was not, the renewal happened, so this one sends it, but only once the session is
                // seen to stand still: a sign-in may have removed it since the write.
                if (!written || !await IsSeenToStandAsync(current, cancellationToken))
                    httpContext.Items[SessionGoneItem] = true;
                LogFailure(ex, current, written
                    ? "was renewed, but its entry in the user's session list could not be written"
                    : "could not be renewed; a later request tries again");
            }

            return;
        }

        httpContext.Items.Remove(SignedOutItem);
        var replacement = NewKey();
        // Written before the old one goes, so a write that fails leaves the old session as it was. A removal that
        // fails fails the login: its cookie is not sent, and signing in again works.
        await WriteAsync(replacement, ticket, isNew: true);
        await RemoveReplacedAsync(current);

        if (httpContext.Items[ReplacedKeysItem] is not Dictionary<string, string> replaced)
            httpContext.Items[ReplacedKeysItem] = replaced = [];
        replaced[key] = replacement;
        if (httpContext.Items.ContainsKey(IUserSessionRegistry.CurrentSessionItem))
            httpContext.Items[IUserSessionRegistry.CurrentSessionItem] = replacement;
    }

    // A read that fails does not show the session standing, so no cookie goes. The browser keeps the one it has, which
    // opens the session at least as long as it did before: the renewal has only moved the row's expiry later.
    private async Task<bool> IsSeenToStandAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            return (await sessions.GetEntityIfExistsAsync<SessionEntity>(
                SessionPk, key, cancellationToken: cancellationToken)).HasValue;
        }
        catch (Exception ex)
        {
            LogFailure(ex, key, "could not be read back after its renewal, so no cookie is sent for it");
            return false;
        }
    }

    // A removal still running at the limit is left to finish and the login goes ahead, as over a session that cannot
    // be read. Where it then fails, the old cookie opens the old session until it expires or is revoked from the list.
    private async Task RemoveReplacedAsync(string key)
    {
        // Its upstream refresh token stays: relying parties' refresh grants from it still read and rotate that token.
        var removal = SignOverAsync();
        try
        {
            await removal.WaitAsync(SignedOverRemovalLimit);
        }
        catch (TimeoutException ex) when (!removal.IsFaulted)
        {
            LogFailure(ex, key, "was signed in over and is still being removed; its cookie opens it until that is done");
            _ = removal.ContinueWith(
                failed => LogFailure(failed.Exception!.GetBaseException(), key,
                    "was signed in over and could not be removed; its cookie opens it until it expires or is revoked"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }

        // Marked before it goes, so that a request that no longer finds it finds the mark.
        async Task SignOverAsync()
        {
            await MarkSignedOverAsync(key);
            await RemoveSessionAsync(key, dropUpstreamToken: false);
        }
    }

    // A mark that cannot be written does not fail the sign-in: without it, a request still using the old cookie can
    // sign the browser out.
    private async Task MarkSignedOverAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            var mark = new TableEntity(partitioner.PK(SignedOverPartition), key)
            {
                ["ExpiresUtc"] = DateTimeOffset.UtcNow + SignedOverMarkLifetime,
            };
            await sessions.UpsertEntityAsync(mark, TableUpdateMode.Replace, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailure(ex, key, "was signed in over, and that could not be recorded");
        }
    }

    // Where this cannot tell, the request is treated as any other, and its sign-out clears the cookie.
    private async Task NoteSignedOverAsync(string key, HttpContext httpContext, CancellationToken cancellationToken)
    {
        try
        {
            var mark = await sessions.GetEntityIfExistsAsync<TableEntity>(
                partitioner.PK(SignedOverPartition), key, cancellationToken: cancellationToken);
            if (mark.HasValue && mark.Value!.GetDateTimeOffset("ExpiresUtc") > DateTimeOffset.UtcNow)
                httpContext.Items[SignedOverItem] = true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailure(ex, key, "could not be looked up as signed in over");
        }
    }

    // Only the cookie handler calls this overload. A revocation from the session list calls RemoveAsync(key),
    // which leaves no mark, so a renewal pending on that request writes nothing.
    public async Task RemoveAsync(string key, HttpContext httpContext, CancellationToken cancellationToken)
    {
        httpContext.Items[SignedOutItem] = key;
        var current = CurrentKey(httpContext, key);
        // A sign-in in the same browser may have signed the session over since this request was authenticated.
        await NoteSignedOverAsync(current, httpContext, cancellationToken);
        await RemoveAsync(current);
    }

    private static string NewKey() => Guid.NewGuid().ToString("N");

    private static string UserIdOf(ClaimsPrincipal principal) =>
        principal.FindFirst("sub")?.Value ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "";

    private static string CurrentKey(HttpContext httpContext, string key) =>
        httpContext.Items[ReplacedKeysItem] is Dictionary<string, string> replaced
            && replaced.TryGetValue(key, out var current) ? current : key;

    public Task<AuthenticationTicket?> RetrieveAsync(string key) => RetrieveAsync(key, CancellationToken.None);

    public Task<AuthenticationTicket?> RetrieveAsync(string key, CancellationToken cancellationToken) =>
        ReadAsync(key, httpContextAccessor.HttpContext, cancellationToken);

    /// <summary>The overload the cookie handler calls.</summary>
    public async Task<AuthenticationTicket?> RetrieveAsync(
        string key, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var ticket = await ReadAsync(key, httpContext, cancellationToken);
        if (ticket is null) httpContext.Items[UnopenedKeyItem] = key;
        return ticket;
    }

    /// <summary>A session that cannot be read is answered as signed out.</summary>
    /// <remarks>
    /// The cookie handler does not catch what this throws, and authentication runs ahead of every route and
    /// static file, so an exception here is a 500 on whatever was asked for, for as long as the cause lasts.
    /// No failure to read removes the row. It reads again after a cipher or storage failure, and a row this node
    /// cannot decode may be one a newer node can; a login over it removes it, and the expiry sweep takes it otherwise.
    /// </remarks>
    private async Task<AuthenticationTicket?> ReadAsync(
        string key, HttpContext? httpContext, CancellationToken cancellationToken)
    {
        try
        {
            SessionEntity row;
            try
            {
                row = (await sessions.GetEntityAsync<SessionEntity>(
                    SessionPk, key, cancellationToken: cancellationToken)).Value;
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                // No row. A 404 from anything later, the cipher's key lookup for one, is a failure to read it.
                // The handler removes no session it was not given, so a sign-out over this cookie is noted here.
                if (httpContext is not null) await NoteSignedOverAsync(key, httpContext, cancellationToken);
                return null;
            }

            var data = await Cipher.ResolveAsync(row.Data, cancellationToken);

            var bytes = new byte[data.Length];
            var decoded = Convert.TryFromBase64String(data, bytes, out var length);
            // A cipher's token (vault:v1:...) holds a ':' and base64 never does. Such a value was written through a
            // cipher this node has not registered, and reads again on a node that has it.
            if (!decoded && data.Contains(':'))
            {
                Logger.LogWarning(
                    "Session {Session} is encrypted and no registered IFieldCipher recognises it; treated as signed out",
                    LogHash(key));
                // Past its expiry it is an ended session, and signing out of it ends nothing else.
                if (httpContext is not null && !(row.ExpiresUtc < DateTimeOffset.UtcNow))
                    SessionReadState.MarkUndecodable(httpContext, key, row.UserId);
                return null;
            }

            var ticket = decoded ? TryDeserialize(bytes[..length]) : null;
            if (ticket is null)
            {
                Logger.LogWarning(
                    "Session {Session} holds a ticket that cannot be decoded; treated as signed out and the row is kept",
                    LogHash(key));
                // Past its expiry it is an ended session, and signing out of it ends nothing else.
                if (httpContext is not null && !(row.ExpiresUtc < DateTimeOffset.UtcNow))
                    SessionReadState.MarkUndecodable(httpContext, key, row.UserId);
                return null;
            }

            if (ticket.Properties.ExpiresUtc is { } expires && expires < DateTimeOffset.UtcNow)
            {
                await TryRemoveAsync(key);
                return null;
            }

            // Stash the current session id under the shared library convention so the self-service
            // endpoints can flag / protect "this session".
            if (httpContext is not null) httpContext.Items[IUserSessionRegistry.CurrentSessionItem] = key;
            return ticket;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (httpContext is not null) SessionReadState.MarkUnreadable(httpContext);
            LogFailure(ex, key, "could not be read; treated as signed out and the row is kept");
            return null;
        }
    }

    private static AuthenticationTicket? TryDeserialize(byte[] bytes)
    {
        try { return TicketSerializer.Default.Deserialize(bytes); }
        catch (Exception) { return null; }
    }

    private async Task TryRemoveAsync(string key)
    {
        try { await RemoveAsync(key); }
        catch (Exception ex) { LogFailure(ex, key, "could not be removed; a later read retries"); }
    }

    // The exception is logged as its type and message, with the key cut out: a storage error can quote the row it
    // was asked for, and the key is the credential the cookie carries.
    private void LogFailure(Exception ex, string key, string outcome) =>
        Logger.LogWarning(
            "Session {Session} {Outcome}. {ExceptionType}: {Reason}",
            LogHash(key), outcome, ex.GetType().Name, ex.Message.Replace(key, "[session]"));

    private static string LogHash(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12];

    public Task RemoveAsync(string key) => RemoveSessionAsync(key, dropUpstreamToken: true);

    private async Task RemoveSessionAsync(string key, bool dropUpstreamToken)
    {
        // Read the row first to learn the user id, so the index row (PK = userId) can also be removed —
        // and to recover the ticket, which is what makes the upstream cleanup below possible at all.
        string? userId = null;
        AuthenticationTicket? ticket = null;
        try
        {
            var row = (await sessions.GetEntityAsync<SessionEntity>(SessionPk, key)).Value;
            userId = row.UserId;
            try
            {
                ticket = TicketSerializer.Default.Deserialize(
                    Convert.FromBase64String(await Cipher.ResolveAsync(row.Data)));
            }
            catch (Exception) { /* unreadable ticket — the session still goes */ }
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { /* already gone */ }

        // The upstream IdP's refresh token for this federated session dies with the session.
        //
        // The sign-out paths handled it by reading the key off the CURRENT principal, which left every
        // other way a session ends — revoking one from the account page, "sign out everywhere", the
        // expiry sweep — leaving a live bearer credential for another identity provider behind for up
        // to its own seven-day bound. Those paths were previously described as unfixable because
        // IUserSessionRegistry exposes neither the connection id nor the sid the key needs. It does not
        // have to: the ticket is stored right here, so the principal that established the session is
        // available at exactly the moment it is destroyed, whoever destroyed it.
        if (dropUpstreamToken && ticket is not null) await RemoveUpstreamTokenAsync(ticket.Principal);

        // Both deletes swallow 404: a double logout / revoke race (or an already-swept expired row) must
        // not surface as a 500 on the cookie-auth hot path, and must not abort a bulk RevokeOthersAsync.
        await DeleteIfExistsAsync(sessions, SessionPk, key);
        if (!string.IsNullOrEmpty(userId))
            await DeleteIfExistsAsync(sessionsByUser, UserPk(userId), key);
    }

    /// <summary>
    /// Drops the upstream refresh token belonging to a session that is ending. Best effort — a session
    /// must still be revocable when the store is unreachable.
    /// </summary>
    private async Task RemoveUpstreamTokenAsync(ClaimsPrincipal principal)
    {
        var store = services?.GetService<IUpstreamRefreshTokenStore>();
        if (store is null) return;

        var userId = principal.FindFirst("sub")?.Value ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var connectionId = principal.FindFirst("upstream_connection_id")?.Value;
        var sid = principal.FindFirst("sid")?.Value;

        // All three are part of the key. A session with no upstream connection was not federated with
        // revalidation on, so there is nothing to remove.
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(connectionId) || string.IsNullOrEmpty(sid))
            return;

        try { await store.RemoveAsync(userId, connectionId, sid); }
        catch (Exception) { /* the row expires on its own; revoking the session is what matters */ }
    }

    private static async Task DeleteIfExistsAsync(
        TableClient table, string pk, string rowKey, CancellationToken ct = default)
    {
        try { await table.DeleteEntityAsync(pk, rowKey, ETag.All, ct); }
        catch (RequestFailedException ex) when (ex.Status == 404) { /* already gone */ }
    }

    /// <returns>False when a renewal found the session gone.</returns>
    private async Task<bool> WriteAsync(
        string key, AuthenticationTicket ticket, bool isNew, Action<bool>? sessionStands = null)
    {
        // Taken off before the ticket is serialised: it describes this write, not the session.
        var completedLogin = CookieSignInHelper.TakeCompletedLogin(ticket.Properties);
        var userId = UserIdOf(ticket.Principal);
        var now = DateTimeOffset.UtcNow;

        var session = new SessionEntity
        {
            PartitionKey = SessionPk,
            RowKey = key,
            Data = await Cipher.ProtectAsync(
                Convert.ToBase64String(TicketSerializer.Default.Serialize(ticket))),
            UserId = userId,
            ExpiresUtc = ticket.Properties.ExpiresUtc,
            IssuedUtc = ticket.Properties.IssuedUtc,
        };

        if (isNew || completedLogin)
            await sessions.UpsertEntityAsync(session, TableUpdateMode.Replace);
        else if (!await UpdateIfExistsAsync(sessions, session, TableUpdateMode.Replace))
            return false;

        sessionStands?.Invoke(true);
        if (string.IsNullOrEmpty(userId)) return true;

        var ctx = httpContextAccessor.HttpContext;
        var indexEntity = new SessionIndexEntity
        {
            PartitionKey = UserPk(userId),
            RowKey = key,
            LastSeenAt = now,
            ExpiresUtc = ticket.Properties.ExpiresUtc,
            Sid = ticket.Principal.FindFirst("sid")?.Value,
            Ip = ctx?.Connection.RemoteIpAddress?.ToString() ?? "",
            UserAgent = Truncate(ctx?.Request.Headers.UserAgent.ToString() ?? "", 512),
        };
        if (isNew)
        {
            indexEntity.CreatedAt = now;
            await sessionsByUser.UpsertEntityAsync(indexEntity, TableUpdateMode.Replace);
        }
        // Merge on renew preserves CreatedAt (set only when the row is first written).
        else if (!await UpdateIfExistsAsync(sessionsByUser, indexEntity, TableUpdateMode.Merge))
        {
            // No row for this user: the session was revoked a moment ago, or this renewal is a sign-in as a
            // different user over a live session. Write it, then take it back out if the session has gone.
            indexEntity.CreatedAt = now;
            try
            {
                await sessionsByUser.UpsertEntityAsync(indexEntity, TableUpdateMode.Replace);
            }
            catch (Exception)
            {
                // Written but not listed is still renewed, unless the session has gone meanwhile.
                if ((await sessions.GetEntityIfExistsAsync<SessionEntity>(SessionPk, key)).HasValue) throw;
                return false;
            }

            if (!(await sessions.GetEntityIfExistsAsync<SessionEntity>(SessionPk, key)).HasValue)
            {
                try { await DeleteIfExistsAsync(sessionsByUser, indexEntity.PartitionKey, key); }
                catch (Exception ex)
                {
                    LogFailure(ex, key, "is gone, but its entry in the user's session list could not be removed");
                }

                return false;
            }
        }

        // A new session (login) is the trigger to reap this user's expired ones — cheap, no background
        // job, and off the per-request renew path.
        if (isNew) await SweepExpiredForUserAsync(userId);
        return true;
    }

    // If-Match: * — the write lands only on a row that is still there.
    private static async Task<bool> UpdateIfExistsAsync<T>(TableClient table, T entity, TableUpdateMode mode)
        where T : ITableEntity
    {
        try
        {
            await table.UpdateEntityAsync(entity, ETag.All, mode);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    // Lazily reap a user's expired sessions when they establish a new one — Azure Table has no native
    // TTL, so abandoned sessions would otherwise accumulate forever in both tables. Best-effort: a sweep
    // failure never blocks the login that triggered it.
    private async Task SweepExpiredForUserAsync(string userId)
    {
        try
        {
            var pk = UserPk(userId);
            var now = DateTimeOffset.UtcNow;
            var expired = new List<string>();
            await foreach (var e in sessionsByUser.QueryAsync<SessionIndexEntity>(x => x.PartitionKey == pk))
                if (e.ExpiresUtc is { } exp && exp < now) expired.Add(e.RowKey);
            foreach (var sid in expired) await RemoveAsync(sid);
        }
        catch (Exception)
        {
            // Opportunistic — the next login retries.
        }
    }

    // --- IUserSessionRegistry: self-service listing / revocation for the current user ---

    public async Task<IReadOnlyList<SessionDescriptor>> ListAsync(string userId, string? currentSessionId, CancellationToken ct = default)
    {
        var pk = UserPk(userId);
        var results = new List<SessionDescriptor>();
        await foreach (var e in sessionsByUser.QueryAsync<SessionIndexEntity>(x => x.PartitionKey == pk, cancellationToken: ct))
        {
            // Don't surface an expired session as active — Azure Table has no TTL, so a stale index row
            // can outlive its session until the lazy sweep (SweepExpiredForUserAsync) reaps it.
            if (e.ExpiresUtc is { } exp && exp < DateTimeOffset.UtcNow) continue;
            results.Add(new SessionDescriptor(
                e.RowKey,
                currentSessionId is not null && e.RowKey == currentSessionId,
                e.CreatedAt ?? e.LastSeenAt,
                e.LastSeenAt,
                e.ExpiresUtc,
                e.Ip,
                e.UserAgent)
            {
                GrantSessionId = e.Sid ?? await SidInTicketAsync(e.RowKey, ct),
            });
        }
        return results.OrderByDescending(s => s.LastSeenAt).ToList();
    }

    // For a session indexed before the sid was: it is in the ticket, where that can be read.
    private async Task<string?> SidInTicketAsync(string key, CancellationToken ct)
    {
        try
        {
            var row = (await sessions.GetEntityAsync<SessionEntity>(SessionPk, key, cancellationToken: ct)).Value;
            var ticket = TryDeserialize(Convert.FromBase64String(await Cipher.ResolveAsync(row.Data, ct)));
            return ticket?.Principal.FindFirst("sid")?.Value;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<bool> RevokeAsync(string userId, string sessionId, CancellationToken ct = default)
    {
        // Verify the session belongs to this user (via the index) before killing it.
        try { _ = await sessionsByUser.GetEntityAsync<SessionIndexEntity>(UserPk(userId), sessionId, cancellationToken: ct); }
        catch (RequestFailedException ex) when (ex.Status == 404) { return false; }
        await RevokeListedAsync(userId, sessionId);
        return true;
    }

    public async Task<int> RevokeOthersAsync(string userId, string? keepSessionId, CancellationToken ct = default)
    {
        var pk = UserPk(userId);
        var toRemove = new List<string>();
        await foreach (var e in sessionsByUser.QueryAsync<SessionIndexEntity>(x => x.PartitionKey == pk, cancellationToken: ct))
            if (e.RowKey != keepSessionId) toRemove.Add(e.RowKey);
        foreach (var sid in toRemove) await RevokeListedAsync(userId, sid);
        return toRemove.Count;
    }

    // An index row can outlive its session row, and RemoveAsync then has no user id to find it by.
    private async Task RevokeListedAsync(string userId, string sessionId)
    {
        await RemoveAsync(sessionId);
        await DeleteIfExistsAsync(sessionsByUser, UserPk(userId), sessionId);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>A stored SSO session: the serialized auth ticket. RowKey is the opaque session id in the cookie.</summary>
internal sealed class SessionEntity : ITableEntity
{
    public string PartitionKey { get; set; } = TableTicketStore.Partition;
    public string RowKey { get; set; } = "";
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }
    public string Data { get; set; } = "";
    public string UserId { get; set; } = "";
    public DateTimeOffset? ExpiresUtc { get; set; }
    public DateTimeOffset? IssuedUtc { get; set; }
}

/// <summary>Per-user session index for listing + revocation. PK = userId so a user's sessions are a single
/// point query; RowKey is the session id. Carries display metadata (never the ticket itself).</summary>
internal sealed class SessionIndexEntity : ITableEntity
{
    public string PartitionKey { get; set; } = "";
    public string RowKey { get; set; } = "";
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }
    /// <summary>Nullable so that on a Merge (session renew) it is OMITTED from the payload rather than sent
    /// as <c>DateTimeOffset.MinValue</c> (0001-01-01), which Azure Table rejects as OutOfRangeInput; the
    /// existing value is preserved. Set only on the first (Replace) store.</summary>
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? ExpiresUtc { get; set; }
    /// <summary>The <c>sid</c> the session's grants carry. Null on a row written before it was recorded.</summary>
    public string? Sid { get; set; }
    public string Ip { get; set; } = "";
    public string UserAgent { get; set; } = "";
}
