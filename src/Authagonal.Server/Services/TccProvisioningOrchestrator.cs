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
/// account the user has today. An app whose approved Try answers <c>alreadyExists</c> is treated the same for that
/// transaction, though the provision record is still written and removed as for any other.
/// </para>
/// <para>
/// <b>Transactions for one person can overlap.</b> Each holds an app's account (<see cref="ProvisionHold"/>) before
/// it confirms there, and one that fails only cancels where another holds it. It lets go of its own holds before
/// it looks for others', so that of two that fail together at least one sends the DELETE. One that stands down
/// because another holds the account leaves the DELETE owed, for the other to clear when it succeeds.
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
        HashSet<string> settledBefore;
        var apps = new Dictionary<string, AppConfig>(StringComparer.OrdinalIgnoreCase);
        try
        {
            provisionStore = GetProvisionStore();

            // What the user holds when the transaction begins. A forced reprovision re-runs every app even
            // when already provisioned — the downstream relationship changed (e.g. guest → standard-user
            // upgrade) and the app must react again — and those apps are the ones compensation must never
            // send DELETE to: the account there predates this transaction.
            var existing = await provisionStore.GetByUserAsync(user.Id, ct);
            var onRecord = existing.Select(p => p.AppId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            appsToProvision = forceReprovision
                ? requiredAppIds.ToList()
                : requiredAppIds.Where(id => !onRecord.Contains(id)).ToList();

            if (appsToProvision.Count == 0)
                return;

            // A hold settled by now is an account the records above already speak for. A record another
            // transaction has yet to succeed with is not one of them.
            var holds = await provisionStore.GetHoldsAsync(user.Id, ct);
            alreadyHad = Proven(existing, holds);
            settledBefore = holds
                .Where(hold => hold.Settled).Select(hold => hold.TransactionId).ToHashSet(StringComparer.Ordinal);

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
        // Apps that say they held the person already: never sent DELETE. Kept apart from alreadyHad, which also keeps
        // the record of a failed transaction.
        var heldByApp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = false;
        // What the answers themselves gave, which is all that is merged onto the stored user.
        var given = new Given();

        // ── Phase 1: Try ──────────────────────────────────────────────
        foreach (var appId in appsToProvision)
        {
            string? refusal = null;
            Exception? failure = null;
            try
            {
                var result = await TryAsync(apps[appId], transactionId, user, given, admission, ct);
                // TryAsync merges the response into `user` in place; record that so phase 3 knows
                // there is something to persist.
                merged = true;
                if (result.Approved)
                {
                    succeededTries.Add(appId);
                    if (result.AlreadyExists == true)
                        heldByApp.Add(appId);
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
        // The debts cleared before a confirm, to be put back for an app this transaction turns out not to delete from.
        var cleared = new List<OwedCompensation>();
        for (var i = 0; i < appsToProvision.Count; i++)
        {
            var appId = appsToProvision[i];
            try
            {
                // This transaction is about to (re)make the account, so a DELETE an earlier transaction owes
                // for this user and app is superseded: left owed, the retrier could come due between the
                // confirm and the record write below and delete the account this transaction just made. If
                // the confirm fails, the failure path deletes or owes it again under this transaction, and where
                // it will not delete from the app, puts the debt back as it was.
                // Held first: whoever is about to delete this account either sees the hold and does not, or
                // has marked the delete, which is waited out before the confirm makes the account again.
                await provisionStore.HoldAsync(Hold(user.Id, appId, transactionId, settled: false), ct);
                await DeleteMarks.WaitAsync(provisionStore, user.Id, appId, _time, ct);
                if (await ClearOwedAsync(user.Id, appId) is { } debt)
                    cleared.Add(debt);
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
                await MarkDeletesAsync(provisionStore, user.Id, transactionId, mayHoldAccount);
                var (heldByOthers, succeededElsewhere) = await ReleaseAndReadOthersAsync(provisionStore, user.Id, transactionId, mayHoldAccount, settledBefore);
                var elsewhere = await WithRecordedSinceAsync(provisionStore, user.Id, alreadyHad);
                var spared = new HashSet<string>(elsewhere.Concat(heldByOthers).Concat(heldByApp), StringComparer.OrdinalIgnoreCase);
                await CompensateAsync(user.Id, transactionId, apps, spared, notConfirmed, mayHoldAccount, provisionStore, settledBefore);
                await RestoreOwedAsync(cleared.Where(debt => spared.Contains(debt.AppId)));
                await OweStoodDownAsync(provisionStore, user.Id, transactionId, settledBefore, mayHoldAccount.Where(app =>
                    heldByOthers.Contains(app) && !succeededElsewhere.Contains(app) && !elsewhere.Contains(app) && !heldByApp.Contains(app)));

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
        async Task<bool> SucceededSinceAsync(string appId) =>
            (await ReleaseAndReadOthersAsync(provisionStore, user.Id, transactionId, [], settledBefore)).Succeeded.Contains(appId);
        var recordsWritten = false;
        var committing = false;
        Action<AuthUser>? unmerge = null;
        // Read before this transaction writes its own records, which would cover another's.
        var others = await WithRecordedSinceAsync(provisionStore, user.Id, alreadyHad);
        var stamp = _time.GetUtcNow();
        try
        {
            await StoreProvisionRecordsAsync(provisionStore, user.Id, confirmedApps, stamp,
                app => others.Contains(app) ? null : transactionId, finish);
            recordsWritten = true;
            if (merged)
                unmerge = await PersistMergeAsync(user, given, finish);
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

            await MarkDeletesAsync(provisionStore, user.Id, transactionId, confirmedApps);
            var (heldByOthers, succeededElsewhere) = await ReleaseAndReadOthersAsync(provisionStore, user.Id, transactionId, confirmedApps, settledBefore);

            // Where another transaction holds the person, what the apps gave may be what it let them in with.
            if (unmerge is not null && heldByOthers.Count == 0)
                await UndoMergeAsync(user.Id, unmerge);

            var spared = new HashSet<string>(others.Concat(heldByOthers).Concat(heldByApp), StringComparer.OrdinalIgnoreCase);
            await CompensateAsync(user.Id, transactionId, apps, spared,
                notConfirmed: [], mayHoldAccount: Enumerable.Reverse(confirmedApps).ToList(), provisionStore, settledBefore);

            // The records this transaction wrote claim accounts it did not make good. An app the user already had,
            // or that another transaction has recorded them in, keeps its record, and one another has succeeded
            // with keeps it as proven. Where another is only under way, it writes its own if it succeeds.
            foreach (var appId in confirmedApps.Where(a => !others.Contains(a)))
            {
                try
                {
                    // Another may have succeeded while the apps were being told, so who has is read again here.
                    var succeeded = succeededElsewhere.Contains(appId) || await SucceededSinceAsync(appId);
                    if (!succeeded && (await provisionStore.GetByUserAsync(user.Id, CancellationToken.None))
                            .Any(p => string.Equals(p.AppId, appId, StringComparison.OrdinalIgnoreCase)
                                && (p.TransactionId ?? transactionId) == transactionId))
                    {
                        await provisionStore.RemoveAsync(user.Id, appId, CancellationToken.None);
                        // It settles before it writes its record, so one that wrote before the removal shows now.
                        succeeded = await SucceededSinceAsync(appId);
                    }
                    if (succeeded)
                        await StoreProvisionRecordsAsync(provisionStore, user.Id, [appId], stamp, _ => null, CancellationToken.None);
                }
                catch (Exception removeEx)
                {
                    logger.LogError(removeEx,
                        "Could not remove the provision record of user {UserId} for app {AppId} after compensating " +
                        "transaction {TransactionId}; the record no longer describes an account", user.Id, appId, transactionId);
                }
            }

            // After the records have gone: the retrier drops a debt older than a record.
            await RestoreOwedAsync(cleared.Where(debt => spared.Contains(debt.AppId)));
            await OweStoodDownAsync(provisionStore, user.Id, transactionId, settledBefore, confirmedApps.Where(app =>
                heldByOthers.Contains(app) && !succeededElsewhere.Contains(app) && !others.Contains(app) && !heldByApp.Contains(app)));

            if (committing)
                throw;
            throw new ProvisioningException(string.Join(",", confirmedApps),
                recordsWritten ? "Persisting the provisioning merge failed" : "Writing the provision records failed", ex);
        }

        await SettleHoldsAsync(provisionStore, user.Id, transactionId, confirmedApps, settledBefore);
        // The account is wanted now, whatever one that failed beside this left owed. Settled first: one that owes
        // from here on sees that.
        foreach (var appId in confirmedApps)
            await ClearOwedAsync(user.Id, appId);
        try
        {
            // Proven now. A transaction that failed beside this one may also have removed the record.
            await StoreProvisionRecordsAsync(provisionStore, user.Id,
                confirmedApps.Where(a => !others.Contains(a)).ToList(), stamp, _ => null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not mark the provision records of transaction {TransactionId} as succeeded", transactionId);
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
        IReadOnlyList<string> mayHoldAccount,
        IUserProvisionStore provisionStore,
        IReadOnlySet<string> settledBefore)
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

        // Nothing will be deleted from these, so nobody need wait for them.
        foreach (var appId in mayHoldAccount.Where(a => !delete.Contains(a)))
            await ClearDeleteMarkAsync(provisionStore, userId, appId, transactionId);

        // Renewed as the calls go by: each app's cancel can take twice its timeout.
        await CancelAllAsync(apps, cancel, transactionId,
            () => MarkDeletesAsync(provisionStore, userId, transactionId, delete));

        for (var i = 0; i < delete.Count; i++)
        {
            var appId = delete[i];
            // Only the apps not yet dealt with: marking one again after its mark is cleared would leave it behind.
            await MarkDeletesAsync(provisionStore, userId, transactionId, delete.Skip(i));
            await DeleteOrOweAsync(userId, appId, apps[appId], transactionId, provisionStore, settledBefore);
            // The record is dealt with by the caller, but a later transaction writes its own after its confirm.
            await ClearDeleteMarkAsync(provisionStore, userId, appId, transactionId);
        }
    }

    /// <summary>Marks the accounts this transaction may delete. Never throws: the compensation goes ahead unmarked.</summary>
    private async Task MarkDeletesAsync(
        IUserProvisionStore store, string userId, string transactionId, IEnumerable<string> appIds)
    {
        try
        {
            foreach (var appId in appIds)
                await DeleteMarks.MarkAsync(store, userId, appId, transactionId, _time);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not mark the accounts of user {UserId} as being deleted", userId);
        }
    }

    private async Task ClearDeleteMarkAsync(IUserProvisionStore store, string userId, string appId, string transactionId)
    {
        try
        {
            await DeleteMarks.ClearAsync(store, userId, appId, transactionId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not clear the delete mark of user {UserId} in app {AppId}", userId, appId);
        }
    }

    /// <summary>
    /// Clears the DELETE owed for a user and app, and answers with it, or null where there was none. Never throws:
    /// a store that cannot be read leaves the debt.
    /// </summary>
    private async Task<OwedCompensation?> ClearOwedAsync(string userId, string appId)
    {
        var owedStore = TryGetOwedStore();
        if (owedStore is null) return null;
        try
        {
            var debt = await owedStore.GetAsync(userId, appId, CancellationToken.None);
            await owedStore.RemoveAsync(userId, appId, CancellationToken.None);
            return debt;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not clear the DELETE owed for user {UserId} from app {AppId} before confirming it", userId, appId);
            return null;
        }
    }

    /// <summary>Puts back debts cleared for apps that are not deleted from after all, unless a newer one is there.</summary>
    private async Task RestoreOwedAsync(IEnumerable<OwedCompensation> debts)
    {
        if (TryGetOwedStore() is not { } owedStore) return;
        foreach (var debt in debts)
        {
            try
            {
                if (await owedStore.GetAsync(debt.UserId, debt.AppId, CancellationToken.None) is null)
                    await owedStore.RecordAsync(debt, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Could not put back the DELETE owed for user {UserId} from app {AppId} (transaction {TransactionId}); " +
                    "that app account must be removed by hand", debt.UserId, debt.AppId, debt.TransactionId);
            }
        }
    }

    /// <summary>
    /// Leaves owed the DELETE of each account this transaction may have made and does not delete only because
    /// another has taken it up. That one, told by the app that it held the person already, will only ever cancel
    /// there if it fails too; where it succeeds it clears the debt, and the retrier waits while it is under way.
    /// Never throws.
    /// </summary>
    private async Task OweStoodDownAsync(
        IUserProvisionStore store, string userId, string transactionId, IReadOnlySet<string> settledBefore,
        IEnumerable<string> appIds)
    {
        if (TryGetOwedStore() is not { } owedStore) return;
        foreach (var appId in appIds.ToList())
        {
            try
            {
                if (await owedStore.GetAsync(userId, appId, CancellationToken.None) is not null) continue;
                var now = _time.GetUtcNow();
                await owedStore.RecordAsync(new OwedCompensation
                {
                    UserId = userId,
                    AppId = appId,
                    TransactionId = transactionId,
                    OwedSince = now,
                    NextAttemptAt = now + OwedCompensationRetrier.InitialDelay,
                    LastError = "not done: another transaction held the account",
                }, CancellationToken.None);
                // It may have succeeded, and cleared what was owed, before this was recorded.
                var (_, succeeded) = await ReleaseAndReadOthersAsync(store, userId, transactionId, [], settledBefore);
                if (succeeded.Contains(appId))
                    await owedStore.RemoveAsync(userId, appId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Could not record the owed DELETE of user {UserId} from app {AppId} (transaction {TransactionId}); " +
                    "if no other sign-in completes, that app account must be removed by hand", userId, appId, transactionId);
            }
        }
    }

    /// <summary>
    /// Sends the compensating DELETE, once more at once if it is not done, and records it as owed if it is
    /// still not done. Never throws: the caller is reporting the failure that made this necessary.
    /// </summary>
    /// <remarks>
    /// Another transaction may take the account up at any point, so who holds or has recorded it is read again
    /// around every attempt. Once one has, no more is sent, and a DELETE not yet done is left owed until that one
    /// succeeds; and where a DELETE has already gone, answered or not, the record is removed, so that the next
    /// sign-in asks the app again.
    /// </remarks>
    private async Task DeleteOrOweAsync(
        string userId, string appId, AppConfig app, string transactionId,
        IUserProvisionStore provisionStore, IReadOnlySet<string> settledBefore)
    {
        // Stamped before the attempts, so a transaction that records this user and app while they run is
        // "later" than the debt, and the retrier drops the debt rather than delete that transaction's account.
        var owedSince = _time.GetUtcNow();
        var client = httpClientFactory.CreateClient(ProvisioningCallbacks.ClientName);
        ProvisioningCallbacks.DeleteOutcome outcome = default;
        // The record as it stands now is at most this transaction's own; a different one later is another's.
        var before = await ReadRecordAsync(provisionStore, userId, appId);
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            if (await TakenUpAsync())
            {
                if (attempt > 1) await ForgetAsync();
                await OweAsync();
                return;
            }

            outcome = await ProvisioningCallbacks.DeleteUserAsync(
                client, app.CallbackUrl, app.ApiKey, userId, logger, allowlist, CancellationToken.None);
            if (await TakenUpAsync())
            {
                await ForgetAsync();
                if (!outcome.Done) await OweAsync();
                return;
            }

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

        // The one that took the account up may only ever cancel there if it fails too.
        Task OweAsync() => OweStoodDownAsync(provisionStore, userId, transactionId, settledBefore, [appId]);

        async Task<bool> TakenUpAsync()
        {
            try
            {
                var abandoned = _time.GetUtcNow() - AbandonedHold;
                var held = (await provisionStore.GetHoldsAsync(userId, CancellationToken.None)).Any(hold =>
                    hold.TransactionId != transactionId && !settledBefore.Contains(hold.TransactionId)
                    && !DeleteMarks.IsMark(hold)
                    && string.Equals(hold.AppId, appId, StringComparison.OrdinalIgnoreCase)
                    && (hold.Settled || hold.HeldAt > abandoned));
                if (held) return true;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not read who else holds the accounts of user {UserId}", userId);
            }

            // A record with this transaction's own id is never another's, even where `before` could not be read.
            return await ReadRecordAsync(provisionStore, userId, appId) is { } now
                && now.TransactionId != transactionId
                && (before is null || now.ProvisionedAt != before.ProvisionedAt || now.TransactionId != before.TransactionId);
        }

        async Task ForgetAsync()
        {
            logger.LogWarning(
                "Another transaction took up the account of user {UserId} in app {AppId} while transaction " +
                "{TransactionId} was deleting it; removing the provision record, so that the next sign-in makes it again",
                userId, appId, transactionId);
            try
            {
                await provisionStore.RemoveAsync(userId, appId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not remove the provision record of user {UserId} for app {AppId}", userId, appId);
            }
        }
    }

    /// <summary>The user's record for an app, or null where there is none or it cannot be read.</summary>
    private async Task<UserProvision?> ReadRecordAsync(IUserProvisionStore store, string userId, string appId)
    {
        try
        {
            return (await store.GetByUserAsync(userId, CancellationToken.None))
                .FirstOrDefault(p => string.Equals(p.AppId, appId, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not read the provision records of user {UserId}", userId);
            return null;
        }
    }

    public async Task AbandonAllAsync(string userId, CancellationToken ct = default)
    {
        var store = GetProvisionStore();
        var records = await store.GetByUserAsync(userId, ct);
        if (records.Count == 0) return;

        var transactionId = Guid.NewGuid().ToString("N");
        var settledBefore = (await store.GetHoldsAsync(userId, ct))
            .Where(hold => hold.Settled).Select(hold => hold.TransactionId).ToHashSet();
        foreach (var record in records)
        {
            if (await GetAppConfigAsync(record.AppId, null, ct) is { } app)
                await DeleteOrOweAsync(userId, record.AppId, app, transactionId, store, settledBefore);
            else
                logger.LogError("Cannot delete user {UserId} from app {AppId}: app not configured", userId, record.AppId);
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

        // The accounts the holds spoke for are gone, those of transactions that never ended among them.
        foreach (var hold in await GetProvisionStore().GetHoldsAsync(userId, ct))
            await GetProvisionStore().ReleaseHoldAsync(userId, hold.AppId, hold.TransactionId, ct);
    }

    // ── Internals ─────────────────────────────────────────────────────

    /// <summary>
    /// The apps <paramref name="records"/> speak for: a record that is a transaction's claim counts once that
    /// transaction has succeeded, or has stopped without ending.
    /// </summary>
    private HashSet<string> Proven(IReadOnlyList<UserProvision> records, IReadOnlyList<ProvisionHold> holds)
    {
        var abandoned = _time.GetUtcNow() - AbandonedHold;
        return records
            .Where(p => p.TransactionId is null || holds.Any(hold => hold.TransactionId == p.TransactionId
                && string.Equals(hold.AppId, p.AppId, StringComparison.OrdinalIgnoreCase)
                && (hold.Settled || hold.HeldAt <= abandoned)))
            .Select(p => p.AppId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// <paramref name="had"/> and every app the user is on proven record in by now. Read before this transaction
    /// writes its own records, so any there are another's. Never throws: with a store that cannot be read the transaction
    /// goes by what it knew.
    /// </summary>
    private async Task<IReadOnlySet<string>> WithRecordedSinceAsync(
        IUserProvisionStore store, string userId, IReadOnlySet<string> had)
    {
        var held = new HashSet<string>(had, StringComparer.OrdinalIgnoreCase);
        try
        {
            var records = await store.GetByUserAsync(userId, CancellationToken.None);
            held.UnionWith(Proven(records, await store.GetHoldsAsync(userId, CancellationToken.None)));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not read the provision records of user {UserId} again", userId);
        }
        return held;
    }

    // A transaction that never finished stops counting after this: none takes so long between its confirms and its end.
    private static readonly TimeSpan AbandonedHold = TimeSpan.FromMinutes(10);

    private ProvisionHold Hold(string userId, string appId, string transactionId, bool settled) => new()
    {
        UserId = userId,
        AppId = appId,
        TransactionId = transactionId,
        HeldAt = _time.GetUtcNow(),
        Settled = settled,
    };

    /// <summary>
    /// Lets go of this transaction's holds, and answers with the apps where another still holds the person: one
    /// under way, or one that succeeded since this one began, and with those of them where one has succeeded.
    /// Never throws.
    /// </summary>
    private async Task<(IReadOnlySet<string> Held, IReadOnlySet<string> Succeeded)> ReleaseAndReadOthersAsync(
        IUserProvisionStore store, string userId, string transactionId, IReadOnlyList<string> ownApps,
        IReadOnlySet<string> settledBefore)
    {
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var succeeded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var appId in ownApps)
                await store.ReleaseHoldAsync(userId, appId, transactionId, CancellationToken.None);
            var abandoned = _time.GetUtcNow() - AbandonedHold;
            var theirs = (await store.GetHoldsAsync(userId, CancellationToken.None))
                .Where(hold => hold.TransactionId != transactionId && !settledBefore.Contains(hold.TransactionId)
                    && !DeleteMarks.IsMark(hold)
                    && (hold.Settled || hold.HeldAt > abandoned))
                .ToList();
            held.UnionWith(theirs.Select(hold => hold.AppId));
            succeeded.UnionWith(theirs.Where(hold => hold.Settled).Select(hold => hold.AppId));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not read who else holds the accounts of user {UserId}", userId);
        }
        return (held, succeeded);
    }

    /// <summary>
    /// Marks this transaction's holds as succeeded and drops those that had succeeded before it began, which it
    /// stands for. One that succeeded since stays: a third transaction, begun between the two, goes by it. Never
    /// throws: a hold left under way only spares an account for a while.
    /// </summary>
    private async Task SettleHoldsAsync(
        IUserProvisionStore store, string userId, string transactionId, IReadOnlyList<string> appIds,
        IReadOnlySet<string> settledBefore)
    {
        try
        {
            foreach (var appId in appIds)
                await store.HoldAsync(Hold(userId, appId, transactionId, settled: true), CancellationToken.None);
            foreach (var hold in await store.GetHoldsAsync(userId, CancellationToken.None))
            {
                if (hold.Settled && settledBefore.Contains(hold.TransactionId)
                    && appIds.Contains(hold.AppId, StringComparer.OrdinalIgnoreCase))
                    await store.ReleaseHoldAsync(userId, hold.AppId, hold.TransactionId, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not settle the holds of transaction {TransactionId} on user {UserId}", transactionId, userId);
        }
    }

    private async Task StoreProvisionRecordsAsync(
        IUserProvisionStore store, string userId, List<string> appIds, DateTimeOffset now,
        Func<string, string?> claimedBy, CancellationToken ct)
    {
        foreach (var appId in appIds)
        {
            await store.StoreAsync(new UserProvision
            {
                UserId = userId,
                AppId = appId,
                ProvisionedAt = now,
                TransactionId = claimedBy(appId)
            }, ct);
        }
    }

    // Without the server's own marks: its bookkeeping, not something about the person.
    private static Dictionary<string, string>? SentAttributes(AuthUser user)
    {
        var sent = user.CustomAttributes
            .Where(a => !OwnMarks.Is(a.Key))
            .ToDictionary(a => a.Key, a => a.Value);
        return sent.Count > 0 ? sent : null;
    }

    // The account's own value outlives a suspension or removal, and an app told it would take the person to be
    // in that organisation still.
    private async Task<string?> AccountOrganizationAsync(AuthUser user, CancellationToken ct)
    {
        if (user.OrganizationId is not { Length: > 0 } organizationId
            || httpContextAccessor.HttpContext?.RequestServices.GetService<OrganizationSelector>() is not { } selector)
            return user.OrganizationId;

        return await selector.IsSetOutOfAsync(organizationId, user.Id, ct) ? null : organizationId;
    }

    private async Task<TryResponse> TryAsync(
        AppConfig app, string transactionId, AuthUser user, Given given, Admission? admission, CancellationToken ct)
    {
        var url = app.CallbackUrl.TrimEnd('/') + "/try";
        var payload = new TryRequest
        {
            TransactionId = transactionId,
            UserId = user.Id,
            Email = user.Email,
            FirstName = user.FirstName,
            LastName = user.LastName,
            OrganizationId = admission?.OrganizationId ?? await AccountOrganizationAsync(user, ct),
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
            MergeIntoUser(user, response, given);

        return response;
    }

    private const int MaxMergeWrites = 3;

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
    private async Task<Action<AuthUser>?> PersistMergeAsync(AuthUser user, Given given, CancellationToken ct)
    {
        var userStore = TryGetUserStore();
        if (userStore is null) return null;

        // Re-read and re-apply rather than writing the in-hand instance: it was loaded before the
        // provisioning round-trips, and overwriting the row wholesale would clobber anything
        // written in between (a login stamp, a lockout reset).
        Action<AuthUser>? undo;
        AuthUser? current;
        for (var attempt = 1; ; attempt++)
        {
            current = await userStore.GetAsync(user.Id, ct);
            if (current is null) return null;

            undo = null;

            // Only what the answers gave is written. The copy in hand was read before the apps were asked, and anything
            // else it carries may have been changed or removed since.

            // An app assigns an organization only to somebody who has none. An admission's apps assign none at all.
            if (given.OrganizationId is not null && string.IsNullOrWhiteSpace(current.OrganizationId))
            {
                var before = current.OrganizationId;
                undo += row => row.OrganizationId = before;
                current.OrganizationId = given.OrganizationId;
            }

            // Only the vouch direction: a downstream app may confirm an address, never un-confirm one.
            if (given.EmailVerified && !current.EmailConfirmed)
            {
                undo += row => row.EmailConfirmed = false;
                current.EmailConfirmed = true;
            }

            foreach (var (key, value) in given.Attributes)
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
            try
            {
                await userStore.UpdateAsync(current, ct);
                break;
            }
            // The row was written between the read and the write, so it is read again.
            catch (InvalidOperationException) when (attempt < MaxMergeWrites)
            {
            }
        }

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

    private static void MergeIntoUser(AuthUser user, TryResponse response, Given given)
    {
        // A downstream app can only assign OrganizationId if the user doesn't
        // have one yet. Later apps in the same transaction see the earlier
        // assignment and don't overwrite it.
        if (!string.IsNullOrWhiteSpace(response.OrganizationId) &&
            string.IsNullOrWhiteSpace(user.OrganizationId))
        {
            user.OrganizationId = given.OrganizationId = response.OrganizationId;
        }

        if (response.CustomAttributes is { Count: > 0 })
        {
            foreach (var kvp in response.CustomAttributes)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key) || OwnMarks.Is(kvp.Key)) continue;
                user.CustomAttributes[kvp.Key] = given.Attributes[kvp.Key] = kvp.Value;
            }
        }

        if (response.EmailVerified == true)
            user.EmailConfirmed = given.EmailVerified = true;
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
        string transactionId,
        Func<Task>? beforeEach = null)
    {
        foreach (var appId in appIds)
        {
            var url = apps[appId].CallbackUrl.TrimEnd('/') + "/cancel";
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                if (beforeEach is not null) await beforeEach();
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
    // be forgotten, and the guard now travels inside SafeOutboundHttp's send methods where no send can miss it.

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Provisioning payloads are polymorphic external contracts")]
    private async Task<T?> PostAsync<T>(
        AppConfig app, string url, object payload, TimeSpan timeout, bool readable, CancellationToken ct) where T : class
    {
        using var response = await SendPostAsync(app, url, payload, timeout, statusOnly: false, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Provisioning callback failed: HTTP {(int)response.StatusCode} — {body}",
                inner: null, response.StatusCode);

        // An empty answer says nothing against the user. A body that is there and cannot be read says nothing at
        // all, a proxy's error page for one: where a place is being asked for (`readable`) that is no agreement.
        if (string.IsNullOrWhiteSpace(body)) return null;
        try { return JsonSerializer.Deserialize<T>(body, JsonOptions); }
        catch (JsonException) when (!readable) { return null; }
    }

    private async Task PostAsync(
        AppConfig app, string url, object payload, TimeSpan timeout, CancellationToken ct)
    {
        using var response = await SendPostAsync(app, url, payload, timeout, statusOnly: true, ct);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"Provisioning callback failed: HTTP {(int)response.StatusCode} — {body}");
        }
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Provisioning payloads are polymorphic external contracts")]
    private Task<HttpResponseMessage> SendPostAsync(
        AppConfig app, string url, object payload, TimeSpan timeout, bool statusOnly, CancellationToken ct) =>
        ProvisioningCallbacks.PostAsync(
            httpClientFactory.CreateClient(ProvisioningCallbacks.ClientName), url, app.ApiKey,
            JsonSerializer.Serialize(payload, JsonOptions), timeout, statusOnly, logger, allowlist, ct);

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

    private sealed class Given
    {
        public string? OrganizationId { get; set; }
        public bool EmailVerified { get; set; }
        public Dictionary<string, string> Attributes { get; } = [];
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

        // The app held this person before this transaction, so compensation must not delete the account.
        public bool? AlreadyExists { get; init; }
    }
}

/// <summary>Owed DELETEs dropped because the app has made the account itself.</summary>
internal static class OwedDeletes
{
    /// <summary>
    /// Removes every DELETE owed for the user, as a confirm does: held first, so that a retrier either sees the
    /// hold or has marked its delete, which is waited out.
    /// </summary>
    public static async Task DischargeAsync(
        string userId, IOwedCompensationStore owed, IUserProvisionStore? provisions, TimeProvider time, CancellationToken ct)
    {
        foreach (var debt in (await owed.ListAsync(ct)).Where(d => string.Equals(d.UserId, userId, StringComparison.Ordinal)))
        {
            if (provisions is null)
            {
                await owed.RemoveAsync(userId, debt.AppId, ct);
                continue;
            }

            var holder = Guid.NewGuid().ToString("N");
            await provisions.HoldAsync(new ProvisionHold
            {
                UserId = userId, AppId = debt.AppId, TransactionId = holder, HeldAt = time.GetUtcNow(),
            }, ct);
            try
            {
                await DeleteMarks.WaitAsync(provisions, userId, debt.AppId, time, ct);
                await owed.RemoveAsync(userId, debt.AppId, ct);
            }
            finally
            {
                await provisions.ReleaseHoldAsync(userId, debt.AppId, holder, CancellationToken.None);
            }
        }
    }
}

/// <summary>
/// The mark a compensating DELETE leaves while it may still reach an app: a hold under an id of its own, which
/// claims no account. A transaction holds the account and then looks for the mark; whoever deletes marks and then
/// looks for holds; so one of the two sees the other.
/// </summary>
internal static class DeleteMarks
{
    private const string Prefix = "deleting-";

    /// <summary>A mark older than this was left by a process that stopped: a DELETE is given up well before.</summary>
    internal static readonly TimeSpan Life = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);

    public static bool IsMark(ProvisionHold hold) => hold.TransactionId.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Writes, or renews, the mark <paramref name="owner"/> has on the user's account in the app.</summary>
    public static Task MarkAsync(IUserProvisionStore store, string userId, string appId, string owner, TimeProvider time) =>
        store.HoldAsync(new ProvisionHold
        {
            UserId = userId,
            AppId = appId,
            TransactionId = Prefix + owner,
            HeldAt = time.GetUtcNow(),
        }, CancellationToken.None);

    public static Task ClearAsync(IUserProvisionStore store, string userId, string appId, string owner) =>
        store.ReleaseHoldAsync(userId, appId, Prefix + owner, CancellationToken.None);

    /// <summary>Returns once no live mark is on the user's account in the app.</summary>
    public static async Task WaitAsync(
        IUserProvisionStore store, string userId, string appId, TimeProvider time, CancellationToken ct)
    {
        while ((await store.GetHoldsAsync(userId, ct)).Any(hold => IsMark(hold)
            && string.Equals(hold.AppId, appId, StringComparison.OrdinalIgnoreCase)
            && hold.HeldAt > time.GetUtcNow() - Life))
        {
            await Task.Delay(Poll, ct);
        }
    }
}
