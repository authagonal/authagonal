using System.Text.Json;
using System.Text.Json.Serialization;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

/// <summary>
/// Provisions a user into the configured downstream apps with try/confirm/cancel, so the user ends up in
/// every app of the transaction or in none.
/// </summary>
/// <remarks>
/// <para>
/// <b>A failed Try</b> (refused, an HTTP failure, a timeout) sends <c>/cancel</c> to that app and to every app
/// whose Try succeeded: the failing app may have done its work before the refusal or the failure reached us.
/// </para>
/// <para>
/// <b>A failed <c>/confirm</c></b> sends <c>/cancel</c> to the failing app and to every app not yet confirmed,
/// then <c>DELETE {callback}/users/{id}</c> to the failing app (its confirm may have landed before the
/// failure reached us) and to every app confirmed before it. <b>A failure after the confirms</b>, writing the
/// provision records or persisting the merge, deletes from every confirmed app the same way.
/// </para>
/// <para>
/// <b>A compensating DELETE</b> is done when the app answers 2xx or 404. One that is not done is sent again at
/// once; if that is not done either it is <i>owed</i>: recorded in <see cref="IOwedCompensationStore"/>, a
/// store of its own that is never read as a provision record, and <see cref="OwedCompensationRetrier"/> sends
/// it until the app answers. A <c>/cancel</c> that fails is sent again once and then logged, since the app's
/// own expiry of unconfirmed work covers it.
/// </para>
/// <para>
/// <b>An app the user already had</b> a provision record for when the transaction began (only a forced
/// reprovision runs one) is never sent DELETE, only <c>/cancel</c>: a failed reprovision must not take away an
/// account the user has today.
/// </para>
/// <para>
/// <b>An admission to an organisation</b> (<see cref="ProvisionOrganizationMemberAsync"/>) is a forced reprovision
/// whose last step is the caller's own write, after the confirms and the records. That write failing is a failure
/// after the confirms like any other.
/// </para>
/// <para>
/// Every failure inside provisioning, a store read before the first Try included, reaches the caller as a
/// <see cref="ProvisioningException"/>, so the caller's rollback runs. The one exception is what an admission's own
/// write throws, which is the caller's and reaches it as it was thrown.
/// </para>
/// </remarks>
/// <param name="allowlist">
/// The operator's internal-destination allowlist (<c>Auth:AllowedInternalTargets</c>). A provisioning app
/// that runs inside the operator's own network is an ordinary deployment, and the callback URL comes from
/// configuration or the admin API rather than from a registrant — so unlike a jwks_uri it can be permitted.
/// Optional, and absent means every internal callback is refused, which is what this did before the
/// allowlist existed. Must be the same list the "Provisioning" client's connect callback was given.
/// </param>
/// <param name="timeProvider">The clock owed compensations and provision records are stamped with.</param>
public sealed class TccProvisioningOrchestrator(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    IProvisioningAppProvider appProvider,
    ILogger<TccProvisioningOrchestrator> logger,
    OutboundAllowlist? allowlist = null,
    TimeProvider? timeProvider = null) : IProvisioningOrchestrator
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    private IUserProvisionStore GetProvisionStore() =>
        httpContextAccessor.HttpContext?.RequestServices.GetRequiredService<IUserProvisionStore>()
        ?? throw new InvalidOperationException("UserProvisionStore requires an active HTTP request");

    /// <summary>Optional — a host outside a request scope simply skips the merge persist.</summary>
    private IUserStore? TryGetUserStore() =>
        httpContextAccessor.HttpContext?.RequestServices.GetService<IUserStore>();

    /// <summary>Optional — a host that registers none can only log a delete it could not make.</summary>
    private IOwedCompensationStore? TryGetOwedStore() =>
        httpContextAccessor.HttpContext?.RequestServices.GetService<IOwedCompensationStore>();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public Task ProvisionAsync(AuthUser user, CancellationToken ct = default)
        => ProvisionAllAsync(user, forceReprovision: false, ct);

    public Task ReprovisionAsync(AuthUser user, CancellationToken ct = default)
        => ProvisionAllAsync(user, forceReprovision: true, ct);

    public Task ProvisionOrganizationMemberAsync(
        AuthUser user, string organizationId, Func<CancellationToken, Task> commit, CancellationToken ct = default)
        => ProvisionAllAsync(user, forceReprovision: true, ct, new Admission(organizationId, commit));

    /// <summary>What a transaction that admits somebody to an organisation adds to a forced reprovision.</summary>
    /// <param name="OrganizationId">The organisation the apps are asked about, whichever one the user carries.</param>
    /// <param name="Commit">The caller's own write, the last step of the transaction.</param>
    private sealed record Admission(string OrganizationId, Func<CancellationToken, Task> Commit);

    private async Task ProvisionAllAsync(
        AuthUser user, bool forceReprovision, CancellationToken ct, Admission? admission = null)
    {
        IReadOnlyList<ProvisioningApp> provisioningApps;
        try
        {
            provisioningApps = await appProvider.GetAppsAsync(ct);
        }
        catch (Exception ex)
        {
            throw new ProvisioningException("(all)", "Could not read the provisioning apps", ex);
        }

        // No provisioning app configured: nothing is called, nothing is read, nothing is owed.
        if (provisioningApps.Count == 0)
        {
            if (admission is not null)
                await admission.Commit(ct);
            return;
        }

        var appIds = provisioningApps.Select(a => a.AppId).ToList();
        // Resolved app configs are threaded through the call chain — never stored thread-static,
        // which bled across requests and was lost across awaits.
        var resolved = provisioningApps.ToDictionary(
            a => a.AppId,
            a => new AppConfig(a.CallbackUrl, a.ApiKey, a.TryTimeoutSeconds),
            StringComparer.OrdinalIgnoreCase);

        await ProvisionInternalAsync(user, appIds, resolved, ct, forceReprovision, admission);
    }

    public Task ProvisionAsync(AuthUser user, IReadOnlyList<string> requiredAppIds, CancellationToken ct = default)
        => ProvisionInternalAsync(user, requiredAppIds, resolvedApps: null, ct);

    private async Task ProvisionInternalAsync(
        AuthUser user, IReadOnlyList<string> requiredAppIds,
        IReadOnlyDictionary<string, AppConfig>? resolvedApps, CancellationToken ct,
        bool forceReprovision = false, Admission? admission = null)
    {
        if (requiredAppIds.Count == 0)
            return;

        // ── Preparation: nothing has been called yet, so nothing is compensated ──
        IUserProvisionStore provisionStore;
        List<string> appsToProvision;
        HashSet<string> alreadyHad;
        var apps = new Dictionary<string, AppConfig>(StringComparer.OrdinalIgnoreCase);
        try
        {
            provisionStore = GetProvisionStore();

            // What the user holds when the transaction begins. A forced reprovision re-runs every app even
            // when already provisioned — the downstream relationship changed (e.g. guest → standard-user
            // upgrade) and the app must react again — and those apps are the ones compensation must never
            // send DELETE to: the account there predates this transaction.
            var existing = await provisionStore.GetByUserAsync(user.Id, ct);
            alreadyHad = existing.Select(p => p.AppId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            appsToProvision = forceReprovision
                ? requiredAppIds.ToList()
                : requiredAppIds.Where(id => !alreadyHad.Contains(id)).ToList();

            if (appsToProvision.Count == 0)
                return;

            // Resolve app configs up front, so an app with no configuration fails before any call is made.
            foreach (var appId in appsToProvision)
            {
                var appConfig = await GetAppConfigAsync(appId, resolvedApps, ct)
                    ?? throw new ProvisioningException(appId, $"Provisioning app '{appId}' is not configured");
                apps[appId] = appConfig;
            }
        }
        catch (ProvisioningException) { throw; }
        catch (Exception ex)
        {
            throw new ProvisioningException(string.Join(",", requiredAppIds),
                "Could not prepare provisioning (reading the user's provision records or the app configuration)", ex);
        }

        var transactionId = Guid.NewGuid().ToString("N");
        var succeededTries = new List<string>();
        var merged = false;

        // ── Phase 1: Try ──────────────────────────────────────────────
        foreach (var appId in appsToProvision)
        {
            string? refusal = null;
            Exception? failure = null;
            try
            {
                var result = await TryAsync(apps[appId], transactionId, user, admission, ct);
                // TryAsync merges the response into `user` in place; record that so phase 3 knows
                // there is something to persist.
                merged = true;
                if (result.Approved)
                {
                    succeededTries.Add(appId);
                    continue;
                }
                refusal = result.Reason ?? "Provisioning rejected";
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            // The failing app is cancelled with every app whose Try succeeded. Cancelling only the
            // succeeded ones left the failing app holding whatever its Try did before it refused, failed
            // or timed out — a timed-out Try in particular may well have finished on the app's side.
            await CancelAllAsync(apps, [.. succeededTries, appId], transactionId);
            throw failure is null
                ? new ProvisioningException(appId, refusal) { Refused = true }
                : new ProvisioningException(appId, "Try callback failed", failure);
        }

        // ── Phase 2: Confirm ──────────────────────────────────────────
        var confirmedApps = new List<string>();
        for (var i = 0; i < appsToProvision.Count; i++)
        {
            var appId = appsToProvision[i];
            try
            {
                // This transaction is about to (re)make the account, so a DELETE an earlier transaction owes
                // for this user and app is superseded: left owed, the retrier could come due between the
                // confirm and the record write below and delete the account this transaction just made. If
                // the confirm fails, the failure path deletes or owes it again under this transaction.
                await ClearOwedAsync(user.Id, appId);
                await ConfirmAsync(apps[appId], transactionId, ct);
                confirmedApps.Add(appId);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Confirm failed for app {AppId}, transaction {TransactionId}. Cancelling the apps not yet " +
                    "confirmed and deleting the user from the apps that may hold an account.", appId, transactionId);

                // Not yet confirmed: the failing app and every app after it get /cancel.
                //
                // The failing app gets DELETE too: its confirm may have landed before the failure reached us
                // (a timeout, a connection dropped on the answer), and /cancel is a no-op for an app past
                // confirm. The apps confirmed before it get DELETE, in reverse order.
                //
                // No provision record is written for any of them. Every caller answers a ProvisioningException
                // by rolling the user back, so the records would point at a user that no longer exists —
                // and a delete that cannot be made now is owed in its own store, not left as a provision record.
                var notConfirmed = appsToProvision.Skip(i).ToList();
                var mayHoldAccount = new List<string> { appId };
                mayHoldAccount.AddRange(Enumerable.Reverse(confirmedApps));
                await CompensateAsync(user.Id, transactionId, apps,
                    await WithRecordedSinceAsync(provisionStore, user.Id, alreadyHad, ownStamp: null),
                    notConfirmed, mayHoldAccount);

                throw new ProvisioningException(appId, "Confirm callback failed", ex);
            }
        }

        // ── Phase 3: Persist provision records and the merge ──────────
        //
        // MergeIntoUser mutates the in-memory AuthUser only: it sets OrganizationId, unions
        // CustomAttributes and can set EmailConfirmed (the documented "downstream vouches it verified
        // this address" contract). Exactly ONE caller saved afterwards — self-service registration.
        // Admin create, SAML JIT, OIDC JIT and SCIM create all call CreateAsync BEFORE provisioning
        // and never update after, and /authorize re-reads the user through the subject resolver
        // immediately afterwards, so the merge was thrown away there too. And because the provision
        // records mark the app as provisioned, /try is never repeated — the values were lost
        // permanently, not for one request. For the admin path that included EmailConfirmed, which is
        // what made an admin-created user unable to log in.
        //
        // Either write failing is a failure of the transaction: the apps hold accounts the records do not
        // describe, or accounts built on values the user will never carry. Every confirmed app is deleted.
        //
        // An admission's own write comes last, so that nothing can fail once somebody has been let in. From here
        // it no longer matters whether the one who asked is still waiting: every app has said yes and holds a
        // place, and to finish is as good an end as to undo, without a write cut off half way.
        var finish = admission is null ? ct : CancellationToken.None;
        var recordsWritten = false;
        var committing = false;
        Action<AuthUser>? unmerge = null;
        // Read before this transaction writes its own records, which would cover another's.
        var others = await WithRecordedSinceAsync(provisionStore, user.Id, alreadyHad, ownStamp: null);
        var stamp = _time.GetUtcNow();
        IReadOnlyDictionary<string, DateTimeOffset>? keptStamps = null;
        try
        {
            await StoreProvisionRecordsAsync(provisionStore, user.Id, confirmedApps, stamp, finish);
            recordsWritten = true;
            keptStamps = await KeptStampsAsync(provisionStore, user.Id, stamp);
            if (merged)
                unmerge = await PersistMergeAsync(user, admission, finish);
            if (admission is not null)
            {
                committing = true;
                await admission.Commit(finish);
            }
        }
        catch (Exception ex)
        {
            var what = committing ? "admitting the user to the organization"
                : recordsWritten ? "persisting the provisioning merge"
                : "writing the provision records";
            logger.LogError(ex,
                "Provisioning failed after the confirms ({What}) for user {UserId}, transaction {TransactionId}. " +
                "Deleting the user from every confirmed app.", what, user.Id, transactionId);

            if (unmerge is not null)
                await UndoMergeAsync(user.Id, unmerge);

            others = await WithRecordedSinceAsync(provisionStore, user.Id, others, stamp, keptStamps);
            await CompensateAsync(user.Id, transactionId, apps, others,
                notConfirmed: [], mayHoldAccount: Enumerable.Reverse(confirmedApps).ToList());

            // The records this transaction wrote describe accounts that are now deleted (or owed a delete).
            // An app the user already had, or that another transaction has recorded them in, keeps its record.
            foreach (var appId in confirmedApps.Where(a => !others.Contains(a)))
            {
                try
                {
                    await provisionStore.RemoveAsync(user.Id, appId, CancellationToken.None);
                }
                catch (Exception removeEx)
                {
                    logger.LogError(removeEx,
                        "Could not remove the provision record of user {UserId} for app {AppId} after compensating " +
                        "transaction {TransactionId}; the record no longer describes an account", user.Id, appId, transactionId);
                }
            }

            if (committing)
                throw;
            throw new ProvisioningException(string.Join(",", confirmedApps),
                recordsWritten ? "Persisting the provisioning merge failed" : "Writing the provision records failed", ex);
        }

        logger.LogInformation(
            "User {UserId} provisioned into apps [{Apps}], transaction {TransactionId}",
            user.Id, string.Join(", ", appsToProvision), transactionId);
    }

    /// <summary>
    /// Undoes ONE transaction: <c>/cancel</c> to <paramref name="notConfirmed"/>, then DELETE to
    /// <paramref name="mayHoldAccount"/>, leaving provisioning from other transactions alone.
    /// </summary>
    /// <remarks>
    /// An app in <paramref name="alreadyHad"/>, which holds the user from before or by another transaction, is sent
    /// <c>/cancel</c> and never DELETE. Runs on
    /// <see cref="CancellationToken.None"/>: the request that triggered this has already failed, and a
    /// cancelled compensation leaves app accounts behind — the outcome the rollback exists to prevent.
    /// </remarks>
    private async Task CompensateAsync(
        string userId,
        string transactionId,
        IReadOnlyDictionary<string, AppConfig> apps,
        IReadOnlySet<string> alreadyHad,
        IReadOnlyList<string> notConfirmed,
        IReadOnlyList<string> mayHoldAccount)
    {
        var cancel = notConfirmed.ToList();
        var delete = new List<string>();
        foreach (var appId in mayHoldAccount)
        {
            if (!alreadyHad.Contains(appId))
                delete.Add(appId);
            else if (!cancel.Contains(appId, StringComparer.OrdinalIgnoreCase))
                cancel.Add(appId);
        }

        await CancelAllAsync(apps, cancel, transactionId);

        foreach (var appId in delete)
            await DeleteOrOweAsync(userId, appId, apps[appId], transactionId);
    }

    /// <summary>Clears the DELETE owed for a user and app. Never throws: a store that cannot be read leaves the debt.</summary>
    private async Task ClearOwedAsync(string userId, string appId)
    {
        var owedStore = TryGetOwedStore();
        if (owedStore is null) return;
        try
        {
            await owedStore.RemoveAsync(userId, appId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not clear the DELETE owed for user {UserId} from app {AppId} before confirming it", userId, appId);
        }
    }

    /// <summary>
    /// Sends the compensating DELETE, once more at once if it is not done, and records it as owed if it is
    /// still not done. Never throws: the caller is reporting the failure that made this necessary.
    /// </summary>
    private async Task DeleteOrOweAsync(string userId, string appId, AppConfig app, string transactionId)
    {
        // Stamped before the attempts, so a transaction that records this user and app while they run is
        // "later" than the debt, and the retrier drops the debt rather than delete that transaction's account.
        var owedSince = _time.GetUtcNow();
        var client = httpClientFactory.CreateClient(ProvisioningCallbacks.ClientName);
        ProvisioningCallbacks.DeleteOutcome outcome = default;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            outcome = await ProvisioningCallbacks.DeleteUserAsync(
                client, app.CallbackUrl, app.ApiKey, userId, logger, allowlist, CancellationToken.None);
            if (outcome.Done)
            {
                logger.LogInformation(
                    "Compensated transaction {TransactionId}: deleted user {UserId} from app {AppId} ({Answer})",
                    transactionId, userId, appId, outcome.Describe());
                return;
            }

            logger.LogWarning(
                "Compensating DELETE of user {UserId} from app {AppId} (transaction {TransactionId}) was not done " +
                "on attempt {Attempt}: {Answer}", userId, appId, transactionId, attempt, outcome.Describe());
        }

        var owedStore = TryGetOwedStore();
        if (owedStore is null)
        {
            logger.LogError(
                "No IOwedCompensationStore is registered, so the DELETE of user {UserId} from app {AppId} " +
                "(transaction {TransactionId}) cannot be retried and must be made by hand", userId, appId, transactionId);
            return;
        }

        try
        {
            await owedStore.RecordAsync(new OwedCompensation
            {
                UserId = userId,
                AppId = appId,
                TransactionId = transactionId,
                OwedSince = owedSince,
                Attempts = 0,
                NextAttemptAt = owedSince + OwedCompensationRetrier.InitialDelay,
                LastError = outcome.Describe(),
            }, CancellationToken.None);
            logger.LogWarning(
                "The DELETE of user {UserId} from app {AppId} (transaction {TransactionId}) is owed; the retrier " +
                "sends it until the app answers", userId, appId, transactionId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Could not record the owed DELETE of user {UserId} from app {AppId} (transaction {TransactionId}); " +
                "that app account must be removed by hand", userId, appId, transactionId);
        }
    }

    public async Task DeprovisionAllAsync(string userId, CancellationToken ct = default)
    {
        var provisions = await GetProvisionStore().GetByUserAsync(userId, ct);

        foreach (var provision in provisions)
        {
            var appConfig = await GetAppConfigAsync(provision.AppId, null, ct);
            if (appConfig is null)
            {
                logger.LogWarning(
                    "Cannot deprovision user {UserId} from app {AppId}: app not configured",
                    userId, provision.AppId);
            }
            else
            {
                try
                {
                    await DeprovisionAsync(appConfig, userId, provision.AppId, ct);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex,
                        "Failed to deprovision user {UserId} from app {AppId}",
                        userId, provision.AppId);
                }
            }

            await GetProvisionStore().RemoveAsync(userId, provision.AppId, ct);
        }
    }

    // ── Internals ─────────────────────────────────────────────────────

    /// <summary>
    /// <paramref name="had"/> and every app the user is on record in by now, other than by this transaction's own
    /// records, those stamped <paramref name="ownStamp"/>. Two admissions of one person can overlap, and the
    /// app account the second was let in with is not the first's to delete. Never throws: with a store that cannot
    /// be read the transaction goes by what it knew.
    /// </summary>
    /// <param name="keptStamps">
    /// The time the store gave back for each of this transaction's records, where it could be read.
    /// </param>
    private async Task<IReadOnlySet<string>> WithRecordedSinceAsync(
        IUserProvisionStore store, string userId, IReadOnlySet<string> had, DateTimeOffset? ownStamp,
        IReadOnlyDictionary<string, DateTimeOffset>? keptStamps = null)
    {
        var held = new HashSet<string>(had, StringComparer.OrdinalIgnoreCase);
        try
        {
            var records = await store.GetByUserAsync(userId, CancellationToken.None);
            held.UnionWith(records
                .Where(p => ownStamp is not { } own
                    || !(keptStamps is not null && keptStamps.TryGetValue(p.AppId, out var kept)
                        ? p.ProvisionedAt == kept
                        : IsAsKept(p.ProvisionedAt, own)))
                .Select(p => p.AppId));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not read the provision records of user {UserId} again", userId);
        }
        return held;
    }

    /// <summary>
    /// What the store gives back for the records just written with <paramref name="stamp"/>: a host's store may keep
    /// a time less finely than it was given. Never throws; null when the store cannot be read.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, DateTimeOffset>?> KeptStampsAsync(
        IUserProvisionStore store, string userId, DateTimeOffset stamp)
    {
        try
        {
            var records = await store.GetByUserAsync(userId, CancellationToken.None);
            var kept = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in records.Where(p => IsAsKept(p.ProvisionedAt, stamp)))
                kept[record.AppId] = record.ProvisionedAt;
            return kept;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read back the provision records of user {UserId}", userId);
            return null;
        }
    }

    // Whole seconds is the coarsest a database's time column is taken to keep.
    private static bool IsAsKept(DateTimeOffset kept, DateTimeOffset stamp) =>
        (kept - stamp).Duration() < TimeSpan.FromSeconds(1);

    private async Task StoreProvisionRecordsAsync(
        IUserProvisionStore store, string userId, List<string> appIds, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var appId in appIds)
        {
            await store.StoreAsync(new UserProvision
            {
                UserId = userId,
                AppId = appId,
                ProvisionedAt = now
            }, ct);
        }
    }

    // The mark of an unfinished SCIM create is this server's own bookkeeping, not something about the person.
    private static Dictionary<string, string>? SentAttributes(AuthUser user)
    {
        var sent = user.CustomAttributes
            .Where(a => a.Key != Scim.OrganizationScimWriter.PendingCreateAttribute)
            .ToDictionary(a => a.Key, a => a.Value);
        return sent.Count > 0 ? sent : null;
    }

    private async Task<TryResponse> TryAsync(
        AppConfig app, string transactionId, AuthUser user, Admission? admission, CancellationToken ct)
    {
        var url = app.CallbackUrl.TrimEnd('/') + "/try";
        var payload = new TryRequest
        {
            TransactionId = transactionId,
            UserId = user.Id,
            Email = user.Email,
            FirstName = user.FirstName,
            LastName = user.LastName,
            OrganizationId = admission?.OrganizationId ?? user.OrganizationId,
            CustomAttributes = SentAttributes(user)
        };

        var seconds = app.TryTimeoutSeconds ?? ProvisioningCallbacks.DefaultTryTimeoutSeconds;
        // Only an organisation member's Try has the whole of it. A sign-up or sign-in, some of them open to anybody,
        // holds its request no longer than it ever has.
        if (admission is null)
            seconds = Math.Min(seconds, ProvisioningCallbacks.UserTryCapSeconds);
        var timeout = TimeSpan.FromSeconds(seconds);
        var response = await PostAsync<TryResponse>(app, url, payload, timeout, readable: admission is not null, ct)
            ?? new TryResponse { Approved = true };

        // An admission is to an organisation the app was told, so there is none for it to give. An app that only
        // repeats the id would otherwise make somebody else's account that organisation's own, which is more than
        // letting its holder in.
        if (admission is not null)
            response = response with { OrganizationId = null };

        if (response.Approved)
            MergeIntoUser(user, response);

        return response;
    }

    /// <summary>
    /// Writes the merged in-memory user back to the store, so the values a downstream app supplied at
    /// /try survive the request that fetched them.
    /// </summary>
    /// <remarks>
    /// A failure throws, and the transaction is compensated: the apps were provisioned on the strength of
    /// values (an organization, attributes, a vouched address) the stored user would never carry. It was best
    /// effort, logged and swallowed, which left the user in every app with a profile none of them agreed to.
    /// A host with no user store in scope, or a user not in it, has nothing to persist.
    /// </remarks>
    /// <returns>What takes each merged value off the stored user again, or null when nothing was written.</returns>
    private async Task<Action<AuthUser>?> PersistMergeAsync(AuthUser user, Admission? admission, CancellationToken ct)
    {
        var userStore = TryGetUserStore();
        if (userStore is null) return null;

        // Re-read and re-apply rather than writing the in-hand instance: it was loaded before the
        // provisioning round-trips, and overwriting the row wholesale would clobber anything
        // written in between (a login stamp, a lockout reset).
        var current = await userStore.GetAsync(user.Id, ct);
        if (current is null) return null;

        Action<AuthUser>? undo = null;

        // Not on an admission, whose apps assign none: what is in hand is what the row held before they were asked.
        if (admission is null
            && !string.IsNullOrWhiteSpace(user.OrganizationId)
            && !string.Equals(current.OrganizationId, user.OrganizationId, StringComparison.Ordinal))
        {
            var before = current.OrganizationId;
            undo += row => row.OrganizationId = before;
            current.OrganizationId = user.OrganizationId;
        }

        // Only the vouch direction: a downstream app may confirm an address, never un-confirm one.
        if (user.EmailConfirmed && !current.EmailConfirmed)
        {
            undo += row => row.EmailConfirmed = false;
            current.EmailConfirmed = true;
        }

        foreach (var (key, value) in user.CustomAttributes)
        {
            if (current.CustomAttributes.TryGetValue(key, out var existing)
                && string.Equals(existing, value, StringComparison.Ordinal))
                continue;
            undo += existing is null
                ? row => row.CustomAttributes.Remove(key)
                : row => row.CustomAttributes[key] = existing;
            current.CustomAttributes[key] = value;
        }

        if (undo is null) return null;

        current.UpdatedAt = DateTimeOffset.UtcNow;
        await userStore.UpdateAsync(current, ct);

        // Keep the caller's instance consistent with what was stored — several callers go on to
        // build a subject or a response from it.
        //
        // The revision is deliberately NOT copied. It was, so that a caller updating its own instance
        // straight afterwards would not be refused — but that made the guard useless instead of
        // satisfying it. The instance being written was read before the provisioning round-trip, so
        // handing it a current revision let a stale PasswordHash, lockout state or profile be written
        // over whatever landed during that round-trip, while the store saw a revision it had no reason
        // to reject. Finding #115 is exactly that lost update, and this is the same defect one layer up.
        //
        // A caller that needs to write after this must re-read (see ConfirmEmailAsync, which rebases
        // onto the stored row and re-applies only the fields it decides). Being refused by the store is
        // the correct outcome for a stale instance, not a problem to work around here.
        user.OrganizationId = current.OrganizationId;
        user.EmailConfirmed = current.EmailConfirmed;
        user.CustomAttributes = current.CustomAttributes;
        return undo;
    }

    /// <summary>
    /// Takes the merged values off the stored user again, when the admission they came with was not made. Never
    /// throws: the caller is reporting the failure that made this necessary.
    /// </summary>
    private async Task UndoMergeAsync(string userId, Action<AuthUser> undo)
    {
        try
        {
            if (TryGetUserStore() is not { } userStore
                || await userStore.GetAsync(userId, CancellationToken.None) is not { } row)
                return;
            undo(row);
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await userStore.UpdateAsync(row, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Could not take the values the provisioning apps gave off user {UserId} after their admission failed", userId);
        }
    }

    private static void MergeIntoUser(AuthUser user, TryResponse response)
    {
        // A downstream app can only assign OrganizationId if the user doesn't
        // have one yet. Later apps in the same transaction see the earlier
        // assignment and don't overwrite it.
        if (!string.IsNullOrWhiteSpace(response.OrganizationId) &&
            string.IsNullOrWhiteSpace(user.OrganizationId))
        {
            user.OrganizationId = response.OrganizationId;
        }

        if (response.CustomAttributes is { Count: > 0 })
        {
            foreach (var kvp in response.CustomAttributes)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key)) continue;
                user.CustomAttributes[kvp.Key] = kvp.Value;
            }
        }

        if (response.EmailVerified == true)
            user.EmailConfirmed = true;
    }

    private async Task ConfirmAsync(AppConfig app, string transactionId, CancellationToken ct)
    {
        var url = app.CallbackUrl.TrimEnd('/') + "/confirm";
        await PostAsync(app, url, new TransactionRequest { TransactionId = transactionId },
            TimeSpan.FromSeconds(ProvisioningCallbacks.ShortPhaseTimeoutSeconds), ct);
    }

    /// <summary>
    /// Sends <c>/cancel</c> to each app, once more if it fails, then logs it: the app's own expiry of
    /// unconfirmed work covers a cancel that never lands, so it is never owed.
    /// </summary>
    private async Task CancelAllAsync(
        IReadOnlyDictionary<string, AppConfig> apps,
        IReadOnlyList<string> appIds,
        string transactionId)
    {
        foreach (var appId in appIds)
        {
            var url = apps[appId].CallbackUrl.TrimEnd('/') + "/cancel";
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    await PostAsync(apps[appId], url,
                        new TransactionRequest { TransactionId = transactionId },
                        TimeSpan.FromSeconds(ProvisioningCallbacks.ShortPhaseTimeoutSeconds), CancellationToken.None);
                    break;
                }
                catch (Exception ex) when (attempt == 1)
                {
                    logger.LogWarning(ex,
                        "Cancel failed for app {AppId}, transaction {TransactionId}; sending it once more",
                        appId, transactionId);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex,
                        "Cancel failed twice for app {AppId}, transaction {TransactionId}; left to the app's own " +
                        "expiry of unconfirmed work", appId, transactionId);
                }
            }
        }
    }

    private async Task DeprovisionAsync(AppConfig app, string userId, string appId, CancellationToken ct)
    {
        var outcome = await ProvisioningCallbacks.DeleteUserAsync(
            httpClientFactory.CreateClient(ProvisioningCallbacks.ClientName),
            app.CallbackUrl, app.ApiKey, userId, logger, allowlist, ct);
        if (outcome.Done)
            logger.LogInformation("Deprovision user {UserId} from app {AppId}: {Answer}", userId, appId, outcome.Describe());
        else
            logger.LogError("Failed to deprovision user {UserId} from app {AppId}: {Answer}", userId, appId, outcome.Describe());
    }

    private async Task<AppConfig?> GetAppConfigAsync(
        string appId, IReadOnlyDictionary<string, AppConfig>? resolvedApps, CancellationToken ct)
    {
        // Prefer the configs resolved for this operation.
        if (resolvedApps?.TryGetValue(appId, out var resolved) == true)
            return resolved;

        // Fall back to a provider lookup (per-client app-id calls / deprovision).
        var apps = await appProvider.GetAppsAsync(ct);
        var app = apps.FirstOrDefault(a => string.Equals(a.AppId, appId, StringComparison.OrdinalIgnoreCase));
        return app is not null ? new AppConfig(app.CallbackUrl, app.ApiKey, app.TryTimeoutSeconds) : null;
    }

    // ── HTTP helpers ──────────────────────────────────────────────────

    // There is deliberately no separate "check this callback URL" method any more. It existed, every send
    // site called it, and that was still the wrong shape: a checker that can be called is a checker that can
    // be forgotten, and the guard now travels inside SafeOutboundHttp.SendAsync where no send can miss it.

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Provisioning payloads are polymorphic external contracts")]
    private async Task<T?> PostAsync<T>(
        AppConfig app, string url, object payload, TimeSpan timeout, bool readable, CancellationToken ct) where T : class
    {
        using var response = await SendPostAsync(app, url, payload, timeout, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Provisioning callback failed: HTTP {(int)response.StatusCode} — {body}");

        // An empty answer says nothing against the user. A body that is there and cannot be read says nothing at
        // all, a proxy's error page for one: where a place is being asked for (`readable`) that is no agreement.
        if (string.IsNullOrWhiteSpace(body)) return null;
        try { return JsonSerializer.Deserialize<T>(body, JsonOptions); }
        catch (JsonException) when (!readable) { return null; }
    }

    private async Task PostAsync(
        AppConfig app, string url, object payload, TimeSpan timeout, CancellationToken ct)
    {
        using var response = await SendPostAsync(app, url, payload, timeout, ct);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"Provisioning callback failed: HTTP {(int)response.StatusCode} — {body}");
        }
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Provisioning payloads are polymorphic external contracts")]
    private Task<HttpResponseMessage> SendPostAsync(
        AppConfig app, string url, object payload, TimeSpan timeout, CancellationToken ct) =>
        ProvisioningCallbacks.PostAsync(
            httpClientFactory.CreateClient(ProvisioningCallbacks.ClientName), url, app.ApiKey,
            JsonSerializer.Serialize(payload, JsonOptions), timeout, logger, allowlist, ct);

    // ── DTOs ──────────────────────────────────────────────────────────

    private sealed record AppConfig(string CallbackUrl, string? ApiKey, int? TryTimeoutSeconds);

    private sealed record TryRequest
    {
        public required string TransactionId { get; init; }
        public required string UserId { get; init; }
        public required string Email { get; init; }
        public string? FirstName { get; init; }
        public string? LastName { get; init; }
        public string? OrganizationId { get; init; }
        public Dictionary<string, string>? CustomAttributes { get; init; }
    }

    private sealed record TransactionRequest
    {
        public required string TransactionId { get; init; }
    }

    private sealed record TryResponse
    {
        public bool Approved { get; init; } = true;
        public string? Reason { get; init; }
        // When the downstream app provisions a new organization (or resolves an
        // existing one) for this user, it returns the org id here. The
        // orchestrator merges it onto AuthUser.OrganizationId, and it flows
        // onto tokens as the standard org_id claim.
        public string? OrganizationId { get; init; }
        // Downstream-assigned product-level attributes (e.g. org_role).
        // Merged into AuthUser.CustomAttributes; emitted on tokens via scope
        // UserClaims configuration.
        public Dictionary<string, string>? CustomAttributes { get; init; }

        // The downstream app vouches that it VERIFIED the registrant's email address as part of
        // approving this Try — e.g. an invite redemption where the app enforced that the
        // authenticated email equals the emailed invite's recipient. The orchestrator marks the
        // account EmailConfirmed, and registration skips the verification email entirely:
        // possession of the emailed invite IS the verification.
        public bool? EmailVerified { get; init; }
    }
}
