using Authagonal.Core.Clustering;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

/// <summary>
/// Sends the compensating DELETEs that <see cref="TccProvisioningOrchestrator"/> could not make, until each
/// app answers 2xx or 404, then removes the owed record.
/// </summary>
/// <remarks>
/// <para>
/// A delete that is not done is sent again after a delay that doubles from <see cref="InitialDelay"/> up to
/// <see cref="Ceiling"/> and stays there: it is never given up, because a user left in an app is the outcome
/// the transaction exists to prevent. Every attempt is logged with what the app answered.
/// </para>
/// <para>
/// Runs outside any request, so it resolves its stores and the app provider from a scope of its own. It sends
/// on the same "Provisioning" client and through the same <see cref="SafeOutboundHttp"/> guard and allowlist
/// as the orchestrator. On a cluster it runs on the leader only; a standalone node is always the leader. A
/// host whose provider registers no <see cref="IOwedCompensationStore"/> has nothing owed, and the retrier
/// stops at once. One with no provisioning app configured never reads the owed store. One with apps and an empty
/// store reads one partition every <see cref="IdlePoll"/> and calls nothing.
/// </para>
/// <para>
/// An owed delete is dropped unsent when the user has since been provisioned into that app again (a
/// provision record newer than the debt): sending it then would delete the account the later transaction
/// made. While that record is the claim of a transaction still under way, the debt is kept and looked at again. A transaction still between its confirm and its record write is not seen by that check, so a
/// transaction clears the debt for an app (<c>IOwedCompensationStore.RemoveAsync</c>) just before it confirms
/// the app, and the retrier reads the debt again before it sends and compares it again before it removes or
/// reschedules it: a debt that is gone or replaced since the pass listed it is not the one it worked.
/// </para>
/// <para>
/// <c>AddAuthagonal</c> registers it. A host that composes with <c>AddAuthagonalCore</c> and registers its own
/// stores registers it with <c>AddHostedService&lt;OwedCompensationRetrier&gt;()</c> where its owed store can be
/// resolved outside a request.
/// </para>
/// </remarks>
/// <param name="allowlist">
/// The operator's internal-destination allowlist, the same list the orchestrator and the "Provisioning"
/// client's connect callback are given.
/// </param>
public sealed class OwedCompensationRetrier(
    IServiceScopeFactory scopes,
    IHttpClientFactory httpClientFactory,
    ILogger<OwedCompensationRetrier> logger,
    OutboundAllowlist? allowlist = null,
    TimeProvider? timeProvider = null,
    ILeaderElection? election = null) : BackgroundService
{
    /// <summary>How long after a delete becomes owed the retrier first sends it.</summary>
    internal static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(1);

    /// <summary>The longest wait between two attempts at one owed delete.</summary>
    internal static readonly TimeSpan Ceiling = TimeSpan.FromHours(1);

    /// <summary>How often the owed store is read when nothing is due sooner.</summary>
    internal static readonly TimeSpan IdlePoll = TimeSpan.FromMinutes(5);

    /// <summary>The shortest wait between passes, so a store that keeps failing cannot spin the loop.</summary>
    private static readonly TimeSpan MinimumWait = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>The wait after the <paramref name="attempts"/>-th failed attempt: doubling, held at the ceiling.</summary>
    internal static TimeSpan BackoffAfter(int attempts)
    {
        var exponent = Math.Clamp(attempts, 0, 30);
        var ticks = InitialDelay.Ticks * Math.Pow(2, exponent);
        return ticks >= Ceiling.Ticks ? Ceiling : TimeSpan.FromTicks((long)ticks);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                var next = await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                if (next is null)
                {
                    logger.LogDebug("No IOwedCompensationStore is registered; the owed-compensation retrier has nothing to do");
                    return;
                }
                wait = next.Value;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Owed-compensation pass failed; trying again in {Wait}", IdlePoll);
                wait = IdlePoll;
            }

            try
            {
                await Task.Delay(wait < MinimumWait ? MinimumWait : wait, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// One pass over the owed records: sends every one that is due. Returns how long to wait before the next
    /// pass, or null when the host registers no owed store.
    /// </summary>
    internal async Task<TimeSpan?> RunOnceAsync(CancellationToken ct)
    {
        // Leader only: two nodes sending the same delete buys nothing.
        if (election is not null && !election.IsLeader)
            return IdlePoll;

        using var scope = scopes.CreateScope();
        var owedStore = scope.ServiceProvider.GetService<IOwedCompensationStore>();
        if (owedStore is null)
            return null;

        // The apps first: a host with none is not asked for access to the owed table. Debts left from before stay
        // stored and are worked once an app is configured.
        var appProvider = scope.ServiceProvider.GetService<IProvisioningAppProvider>();
        IReadOnlyList<ProvisioningApp> apps = appProvider is null
            ? []
            : await appProvider.GetAppsAsync(ct).ConfigureAwait(false);
        if (apps.Count == 0)
            return IdlePoll;

        var owed = await owedStore.ListAsync(ct).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var nextPass = now + IdlePoll;
        if (owed.Count == 0)
            return IdlePoll;

        var provisions = scope.ServiceProvider.GetService<IUserProvisionStore>();

        foreach (var debt in owed)
        {
            if (debt.NextAttemptAt > now)
            {
                if (debt.NextAttemptAt < nextPass) nextPass = debt.NextAttemptAt;
                continue;
            }

            DateTimeOffset? rescheduled;
            try
            {
                rescheduled = await AttemptAsync(debt, apps, owedStore, provisions, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One record that cannot be worked (its store write failed, say)
                // does not stop the others; it comes round again after the usual backoff.
                logger.LogError(ex, "Could not work the owed DELETE of user {UserId} from app {AppId}", debt.UserId, debt.AppId);
                rescheduled = now + BackoffAfter(debt.Attempts + 1);
            }

            if (rescheduled is { } at && at < nextPass) nextPass = at;
        }

        return nextPass - _time.GetUtcNow();
    }

    /// <summary>Works one due record. Returns when it is next due, or null when it is settled and removed.</summary>
    private async Task<DateTimeOffset?> AttemptAsync(
        OwedCompensation debt, IReadOnlyList<ProvisioningApp> apps, IOwedCompensationStore owedStore,
        IUserProvisionStore? provisions, CancellationToken ct)
    {
        if (provisions is not null)
        {
            var current = await provisions.GetByUserAsync(debt.UserId, ct).ConfigureAwait(false);
            var later = current.FirstOrDefault(p =>
                string.Equals(p.AppId, debt.AppId, StringComparison.OrdinalIgnoreCase) && p.ProvisionedAt > debt.OwedSince);
            var proven = later is not null;
            if (later?.TransactionId is { } claimedBy)
            {
                // A transaction's claim proves nothing until it has succeeded, or has stopped without ending: one
                // that fails lets go of its hold first and removes the record only after it has told the apps.
                var abandoned = _time.GetUtcNow() - AbandonedHold;
                var hold = (await provisions.GetHoldsAsync(debt.UserId, ct).ConfigureAwait(false)).FirstOrDefault(h =>
                    h.TransactionId == claimedBy && string.Equals(h.AppId, debt.AppId, StringComparison.OrdinalIgnoreCase));
                proven = hold is not null && (hold.Settled || hold.HeldAt <= abandoned);
                if (!proven && (hold is not null || later.ProvisionedAt > abandoned))
                {
                    logger.LogInformation(
                        "The record of user {UserId} in app {AppId} is from a transaction still under way; keeping the owed DELETE",
                        debt.UserId, debt.AppId);
                    return _time.GetUtcNow() + InitialDelay;
                }
            }

            if (proven)
            {
                logger.LogInformation(
                    "User {UserId} was provisioned into app {AppId} again at {ProvisionedAt}, after the DELETE owed since " +
                    "{OwedSince}; dropping the owed DELETE unsent", debt.UserId, debt.AppId, later!.ProvisionedAt, debt.OwedSince);
                // Only this debt: one recorded since the pass listed it is a later transaction's, and stays.
                await owedStore.RemoveIfUnchangedAsync(debt, ct).ConfigureAwait(false);
                return null;
            }
        }

        // Marked from here until the debt is dealt with, so that a sign-in waits to confirm until the app has
        // answered. One already holding the account may be past that look, so it keeps the DELETE back.
        var mark = Guid.NewGuid().ToString("N");
        if (provisions is not null)
            await DeleteMarks.MarkAsync(provisions, debt.UserId, debt.AppId, mark, _time).ConfigureAwait(false);
        try
        {
            return await SendAsync(debt, apps, owedStore, provisions, ct).ConfigureAwait(false);
        }
        finally
        {
            if (provisions is not null)
                await DeleteMarks.ClearAsync(provisions, debt.UserId, debt.AppId, mark).ConfigureAwait(false);
        }
    }

    // A transaction that never finished stops keeping a DELETE back after this.
    private static readonly TimeSpan AbandonedHold = TimeSpan.FromMinutes(10);

    private async Task<DateTimeOffset?> SendAsync(
        OwedCompensation debt, IReadOnlyList<ProvisioningApp> apps, IOwedCompensationStore owedStore,
        IUserProvisionStore? provisions, CancellationToken ct)
    {
        if (provisions is not null)
        {
            var abandoned = _time.GetUtcNow() - AbandonedHold;
            var underWay = (await provisions.GetHoldsAsync(debt.UserId, ct).ConfigureAwait(false)).Any(hold =>
                !hold.Settled && !DeleteMarks.IsMark(hold) && hold.HeldAt > abandoned
                && string.Equals(hold.AppId, debt.AppId, StringComparison.OrdinalIgnoreCase));
            if (underWay)
            {
                logger.LogInformation(
                    "A transaction for user {UserId} is under way in app {AppId}; not sending the owed DELETE yet",
                    debt.UserId, debt.AppId);
                return _time.GetUtcNow() + InitialDelay;
            }
        }

        // The pass listed this debt some time ago. A transaction that has since cleared it (it is about to make,
        // or has just made, the account) or replaced it with a newer one is not owed this delete.
        var live = await owedStore.GetAsync(debt.UserId, debt.AppId, ct).ConfigureAwait(false);
        if (live is null || live.TransactionId != debt.TransactionId || live.OwedSince != debt.OwedSince)
        {
            logger.LogInformation(
                "The DELETE owed for user {UserId} from app {AppId} was cleared or replaced since the pass listed it; not sending it",
                debt.UserId, debt.AppId);
            return null;
        }

        var app = apps.FirstOrDefault(a => string.Equals(a.AppId, debt.AppId, StringComparison.OrdinalIgnoreCase));
        string answer;
        if (app is null)
        {
            answer = "the app is not configured";
        }
        else
        {
            var outcome = await ProvisioningCallbacks.DeleteUserAsync(
                httpClientFactory.CreateClient(ProvisioningCallbacks.ClientName),
                app.CallbackUrl, app.ApiKey, debt.UserId, logger, allowlist, ct).ConfigureAwait(false);
            if (outcome.Done)
            {
                logger.LogInformation(
                    "Owed DELETE of user {UserId} from app {AppId} done ({Answer}) after {Attempts} retries; removing it",
                    debt.UserId, debt.AppId, outcome.Describe(), debt.Attempts + 1);
                // Only this debt: a newer one recorded under the same key while the DELETE was in flight is a
                // different transaction's, and stays.
                if (!await owedStore.RemoveIfUnchangedAsync(debt, ct).ConfigureAwait(false))
                    await ForgetProvisionAsync(debt, provisions).ConfigureAwait(false);
                return null;
            }
            answer = outcome.Describe();
        }

        // Reschedule only the debt that was worked: recording over a newer one would replace it with this one,
        // so the store replaces it only if it is still the one the pass listed.
        var rescheduled = new OwedCompensation
        {
            UserId = debt.UserId,
            AppId = debt.AppId,
            TransactionId = debt.TransactionId,
            OwedSince = debt.OwedSince,
            Attempts = debt.Attempts + 1,
            LastError = answer,
        };
        rescheduled.NextAttemptAt = _time.GetUtcNow() + BackoffAfter(rescheduled.Attempts);
        if (!await owedStore.ReplaceIfUnchangedAsync(debt, rescheduled, ct).ConfigureAwait(false))
        {
            // An unanswered or refused DELETE may still have been acted on.
            if (app is not null)
                await ForgetProvisionAsync(debt, provisions).ConfigureAwait(false);
            return null;
        }

        logger.LogWarning(
            "Owed DELETE of user {UserId} from app {AppId} not done on retry {Attempts}: {Answer}; next attempt at {NextAttemptAt}",
            debt.UserId, debt.AppId, rescheduled.Attempts, answer, rescheduled.NextAttemptAt);
        return rescheduled.NextAttemptAt;
    }

    /// <summary>
    /// For a debt that went while its DELETE was on the way: a transaction has since confirmed the app, and the
    /// DELETE may have reached the app after that and removed the account. Without the record that says the account
    /// is there, the next sign-in makes it again.
    /// </summary>
    private async Task ForgetProvisionAsync(OwedCompensation debt, IUserProvisionStore? provisions)
    {
        logger.LogWarning(
            "The debt for user {UserId} in app {AppId} was cleared or replaced while its DELETE was being sent; " +
            "taking the account for lost and removing the provision record, so that the next sign-in makes it again",
            debt.UserId, debt.AppId);
        if (provisions is not null)
            // Not on the pass's token: the DELETE has gone, whether or not the host is stopping.
            await provisions.RemoveAsync(debt.UserId, debt.AppId, CancellationToken.None).ConfigureAwait(false);
    }
}
