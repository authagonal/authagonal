using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

/// <summary>What one <see cref="OrganizationOperations.RevalidateDomainsAsync"/> run did.</summary>
/// <param name="Lookups">Domains looked up.</param>
/// <param name="Missed">Checks that did not find the record: the lookup was answered without it, or it failed
/// while <see cref="OrganizationDomainRecheckOptions.ControlName"/> was answered.</param>
/// <param name="Lapsed">Domains that stopped admitting new members in this run.</param>
/// <param name="Recovered">Missing or lapsed domains whose record was found again.</param>
/// <param name="Failed">Checks that did not complete: the lookup failed and the control name could not be looked
/// up either, or a read or write failed. Those domains are unchanged and still due.</param>
/// <param name="NextCursor">Where the next run carries on; null when this one reached the last organisation.</param>
public sealed record DomainRecheckResult(
    int Lookups, int Missed, int Lapsed, int Recovered, int Failed, string? NextCursor);

public sealed partial class OrganizationOperations
{
    /// <summary>The checks in a row that must miss before a domain can lapse, however short the grace period.</summary>
    public const int MinMissedChecksToLapse = 3;

    /// <summary>The actor on the audit rows the re-check writes.</summary>
    public const string DomainRecheckActor = "system:domain-recheck";

    private const int RecheckPageSize = 50;

    // The domains of one organisation a run names when there is no room to record their misses; the rest are counted.
    private const int MaxNamedWithoutRoom = 10;

    // The claims a run dates one by one because their checks did not complete. With more than this the resolver or
    // the store is failing, and nothing is stamped: a date on each claim would grow the row.
    private const int MaxIncompleteToDate = 10;

    /// <summary>
    /// Looks up the TXT record of every verified domain that is due, a page of organisations at a time.
    /// A record that is found keeps the domain confirmed and lifts a lapse. A check that does not find it is a
    /// miss, and the domain lapses (<see cref="OrganizationDomain.LapsedAt"/>) once it has not been found for
    /// the grace period over at least <see cref="MinMissedChecksToLapse"/> checks. A claim with no verification
    /// token has no record to look for and is left alone.
    /// </summary>
    /// <remarks>
    /// An organisation's healthy domains are looked up together: when one of them is due, all of them are, and one
    /// write then sets <see cref="Organization.DomainsCheckedAt"/> to when those lookups started. A record that is
    /// found writes nothing to its claim, so healthy checks take no room from the domains. A healthy claim whose
    /// check did not complete is given its own <see cref="OrganizationDomain.LastConfirmedAt"/> in that write, what
    /// it showed before, and one that has its own date is due by it and makes no other claim due. A missing or
    /// lapsed domain is due by its own <see cref="OrganizationDomain.LastMissedAt"/>.
    /// <para/>
    /// A miss is a lookup answered without the record, or one that fails while the resolver still answers for
    /// <see cref="OrganizationDomainRecheckOptions.ControlName"/>: whoever runs a domain's DNS can make its
    /// lookup fail for good, and that must not keep it admitting. When the control name cannot be looked up
    /// either, the failure says nothing about the domain and nothing changes.
    /// <para/>
    /// <c>AddAuthagonal</c> runs this from a hosted service on the leader. A multi-tenant host
    /// (<c>AddAuthagonalCore</c>) calls it itself, on one node, in each tenant's scope, and passes each tenant's
    /// <see cref="DomainRecheckResult.NextCursor"/> back on that tenant's next run.
    /// </remarks>
    public async Task<DomainRecheckResult> RevalidateDomainsAsync(
        OrganizationDomainRecheckOptions options, string? cursor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        var run = new RecheckRun();
        if (!options.Enabled) return run.Result(nextCursor: null);

        do
        {
            var page = await orgStore.ListPageAsync(cursor, RecheckPageSize, ct);
            foreach (var org in page.Items)
                await RecheckOrganizationAsync(org, options, run, ct);

            cursor = page.NextCursor;
        }
        while (cursor is not null && run.Lookups < options.MaxLookupsPerRun);

        return run.Result(cursor);
    }

    private async Task RecheckOrganizationAsync(
        Organization org, OrganizationDomainRecheckOptions options, RecheckRun run, CancellationToken ct)
    {
        // A stored list can hold a null, which is no claim.
        var claims = org.Domains.Where(d => d is not null && HasRecordToLookFor(d)).ToList();
        // The healthy claims the stamp speaks for: those with no date of their own.
        var together = claims.Where(d => IsHealthy(d) && d.LastConfirmedAt is null).ToList();
        var togetherAreDue = together.Any(d => IsHealthyClaimDue(org, d, options));

        // Copied out before any lookup: a lookup takes a while, and what is written afterwards is checked against
        // what was looked up.
        var due = claims
            .Where(d => IsHealthy(d)
                ? togetherAreDue || (d.LastConfirmedAt is not null && IsDatedClaimDue(d, options))
                : IsMissingClaimDue(org.Id, d, options))
            .Select(d => (Claim: ClaimAsRead.Of(d), Healthy: IsHealthy(d),
                Confirmed: LastConfirmed(d, org.DomainsCheckedAt) ?? d.VerifiedAt!.Value))
            .ToList();

        var startedAt = _clock.GetUtcNow();
        var found = new HashSet<(string Domain, string Token)>();
        var incomplete = new Dictionary<(string Domain, string Token), DateTimeOffset>();
        var refused = 0;
        var withoutRoom = 0;
        foreach (var (claim, healthy, confirmed) in due)
        {
            var check = await RecheckClaimAsync(
                org.Id, claim, healthy, confirmed, nameIfNoRoom: withoutRoom < MaxNamedWithoutRoom, options, run, ct);
            if (check == ClaimCheck.NoRoom) withoutRoom++;
            if (!healthy) continue;
            if (check == ClaimCheck.Found) found.Add((claim.Domain, claim.Token));
            else if (check == ClaimCheck.NoRoom) refused++;
            else if (check == ClaimCheck.Incomplete) incomplete[(claim.Domain, claim.Token)] = confirmed;
        }

        if (withoutRoom > MaxNamedWithoutRoom)
        {
            logger.LogWarning(
                "Organization {OrganizationId} has no room in the store to record that the DNS records of {Count} more "
                + "domains were not found, so those do not lapse either. Remove domains that are no longer needed.",
                org.Id, withoutRoom - MaxNamedWithoutRoom);
        }

        // Where none was found there is nothing to write, unless every check completed and a miss was refused for
        // room: with no stamp, those of them with no date of their own would be looked up again at every sweep.
        // Where every claim has a date of its own the stamp speaks for none, and a refused miss writes nothing.
        if ((found.Count > 0 || (refused > 0 && incomplete.Count == 0 && together.Count > 0))
            && incomplete.Count <= MaxIncompleteToDate)
        {
            // A stamp speaks for every claim with no date of its own, so only a run that looked those up, or an
            // organisation that has none, may move it.
            await StampDomainsCheckedAsync(
                org.Id, startedAt, stamp: togetherAreDue || together.Count == 0, found, incomplete, run, ct);
        }
    }

    private static bool HasRecordToLookFor(OrganizationDomain claim) =>
        claim.VerifiedAt is not null && !string.IsNullOrWhiteSpace(claim.VerificationToken);

    private static bool IsHealthy(OrganizationDomain claim) =>
        HasRecordToLookFor(claim) && claim.FirstMissedAt is null && claim.LapsedAt is null;

    // When the claim's record was last found. A date on the claim says it; a healthy claim with none was found
    // when it was verified or when the organisation was last stamped, whichever is later.
    internal static DateTimeOffset? LastConfirmed(OrganizationDomain claim, DateTimeOffset? domainsCheckedAt)
    {
        if (claim.LastConfirmedAt is { } own) return own;
        if (!IsHealthy(claim)) return null;

        var last = claim.VerifiedAt!.Value;
        if (domainsCheckedAt > last) last = domainsCheckedAt.Value;
        return last;
    }

    // Jittered by organisation and stamp, so that organisations first looked up together drift apart while the
    // domains of one stay together.
    private bool IsHealthyClaimDue(Organization org, OrganizationDomain claim, OrganizationDomainRecheckOptions options) =>
        _clock.GetUtcNow() - LastConfirmed(claim, org.DomainsCheckedAt)!.Value >= Jittered(
            TimeSpan.FromHours(options.IntervalHours), org.Id, "", org.DomainsCheckedAt ?? default);

    // The least the jitter allows, so that a claim looked up with the others whose check did not complete is due
    // again on the next run.
    private bool IsDatedClaimDue(OrganizationDomain claim, OrganizationDomainRecheckOptions options) =>
        _clock.GetUtcNow() - claim.LastConfirmedAt!.Value >= TimeSpan.FromHours(options.IntervalHours) * 0.9;

    private bool IsMissingClaimDue(
        string organizationId, OrganizationDomain claim, OrganizationDomainRecheckOptions options)
    {
        var last = claim.LastMissedAt ?? claim.LastConfirmedAt ?? claim.VerifiedAt!.Value;
        return _clock.GetUtcNow() - last >= Jittered(TimeSpan.FromHours(options.IntervalHours), organizationId, claim.Domain, last);
    }

    // One write for the organisation says when its healthy domains were looked up. A claim found with them needs no
    // date of its own from then on, so it goes; one whose check did not complete is given one, or the stamp would
    // speak for it too. Without a stamp, the claims found say when on themselves.
    private async Task StampDomainsCheckedAsync(
        string organizationId, DateTimeOffset startedAt, bool stamp, HashSet<(string Domain, string Token)> found,
        Dictionary<(string Domain, string Token), DateTimeOffset> incomplete, RecheckRun run, CancellationToken ct)
    {
        try
        {
            // The store refuses a write when the row changes underneath it, and the stamp is then tried again.
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var changed = false;
                var written = await orgStore.TryUpdateAsync(organizationId, org =>
                {
                    changed = false;
                    if (stamp && org.DomainsCheckedAt >= startedAt) return false;
                    foreach (var claim in org.Domains)
                    {
                        if (claim is null || !IsHealthy(claim)) continue;
                        var key = (claim.Domain, claim.VerificationToken);
                        if (found.Contains(key))
                        {
                            DateTimeOffset? date = stamp ? null : startedAt;
                            if (claim.LastConfirmedAt <= startedAt)
                            {
                                claim.LastConfirmedAt = date;
                                changed = true;
                            }
                        }
                        else if (stamp && incomplete.TryGetValue(key, out var shown))
                        {
                            claim.LastConfirmedAt ??= shown;
                        }
                    }

                    if (stamp)
                    {
                        org.DomainsCheckedAt = startedAt;
                        changed = true;
                    }

                    return changed;
                }, ct);

                // Nothing to change when the organisation has gone, or holds this stamp or a later one.
                if (written || !changed) return;
            }

            run.Failed += found.Count;
            logger.LogWarning(
                "Organization {OrganizationId}: the store did not take the time its domains were checked, so they are "
                + "looked up again on the next run.", organizationId);
        }
        catch (StoreItemTooLargeException) when (stamp && incomplete.Count > 0 && !ct.IsCancellationRequested)
        {
            // The dates for the checks that did not complete take room too. Without them the stamp speaks for those
            // claims as well, which is better than no date moving while any one check fails.
            await StampDomainsCheckedAsync(organizationId, startedAt, stamp, found, [], run, ct);
        }
        catch (StoreItemTooLargeException ex) when (!ct.IsCancellationRequested)
        {
            run.Failed += found.Count;
            logger.LogWarning(ex,
                "Organization {OrganizationId} has no room in the store to record when its domains were checked, so "
                + "they are looked up again on every run. Remove domains that are no longer needed.", organizationId);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            run.Failed += found.Count;
            logger.LogWarning(ex,
                "Organization {OrganizationId}: the time its domains were checked could not be recorded, so they are "
                + "looked up again on the next run.", organizationId);
        }
    }

    // Up to a tenth either side, fixed for one claim and one previous check, so that domains first looked up
    // together drift apart.
    private static TimeSpan Jittered(TimeSpan interval, string organizationId, string domain, DateTimeOffset last)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{organizationId}\n{domain}\n{last.UtcTicks}"));
        return interval * (0.9 + 0.2 * (BinaryPrimitives.ReadUInt32LittleEndian(hash) / (double)uint.MaxValue));
    }

    private async Task<ClaimCheck> RecheckClaimAsync(
        string organizationId, ClaimAsRead read, bool healthy, DateTimeOffset confirmed, bool nameIfNoRoom,
        OrganizationDomainRecheckOptions options, RecheckRun run, CancellationToken ct)
    {
        run.Lookups++;
        var found = false;
        try
        {
            (found, var lookupFailure) = await LookUpRecordAsync(read, options.ControlName, run, ct);

            // A healthy claim whose record is there has nothing to write: the organisation's stamp speaks for it.
            if (found && healthy) return ClaimCheck.Found;

            return await RecordRecheckAsync(organizationId, read, confirmed, found, lookupFailure, options, run, ct);
        }
        catch (StoreItemTooLargeException ex) when (!found && !ct.IsCancellationRequested)
        {
            run.Failed++;

            // The claim stays as it was, and does not hold the organisation's stamp back: nothing would ever set it
            // on a full row.
            if (nameIfNoRoom)
            {
                logger.LogWarning(ex,
                    "Organization {OrganizationId} has no room in the store to record that the DNS record for {Domain} "
                    + "was not found, so that domain does not lapse. Remove domains that are no longer needed.",
                    organizationId, read.Domain);
            }

            return ClaimCheck.NoRoom;
        }
        catch (OutcomeUnknownException ex) when (!ct.IsCancellationRequested)
        {
            run.Failed++;
            WarnAboutCheck(ex.InnerException, organizationId, read, confirmed,
                "may have been recorded: the store failed and could not then be read to tell, and a check that "
                + "was not recorded is tried again");
            return ClaimCheck.Incomplete;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            run.Failed++;
            WarnAboutCheck(ex, organizationId, read, confirmed,
                "did not complete: the domain is unchanged and is tried again");
            return ClaimCheck.Incomplete;
        }
    }

    // One line for each domain whose check went wrong, in every run, so that one which keeps failing is seen by
    // name, and by how long it has been since it was confirmed.
    private void WarnAboutCheck(
        Exception? error, string organizationId, ClaimAsRead read, DateTimeOffset confirmed, string outcome)
    {
        logger.LogWarning(error,
            "The re-check of domain {Domain} of organization {OrganizationId} {Outcome}. It was last confirmed "
            + "{LastConfirmedAt}, {DaysSinceConfirmed} days ago.",
            read.Domain, organizationId, outcome, confirmed, (int)(_clock.GetUtcNow() - confirmed).TotalDays);
    }

    // Whether the claim's record was found. A lookup that fails counts as not finding it when the control name
    // is answered, since then only this name fails; otherwise the failure is thrown on.
    private async Task<(bool Found, Exception? LookupFailure)> LookUpRecordAsync(
        ClaimAsRead read, string controlName, RecheckRun run, CancellationToken ct)
    {
        var name = OrganizationDomainRecord.Name(read.Domain);
        IReadOnlyList<string> values;
        try
        {
            values = await txtResolver.ResolveTxtAsync(name, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (!await ResolverAnswersAsync(controlName, run, ct)) throw;
            return (false, ex);
        }

        return (CarriesToken(values, read.Token), null);
    }

    // Asked after a lookup has failed, with or without records in the answer. One failure here settles it for
    // the rest of the run; an answer does not, since the resolver may go down afterwards.
    private async Task<bool> ResolverAnswersAsync(string controlName, RecheckRun run, CancellationToken ct)
    {
        if (run.ControlLookupFailed) return false;
        try
        {
            await txtResolver.ResolveTxtAsync(controlName, ct);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            run.ControlLookupFailed = true;
            logger.LogDebug(ex, "The control name {ControlName} could not be looked up either", controlName);
            return false;
        }
    }

    private async Task<ClaimCheck> RecordRecheckAsync(
        string organizationId, ClaimAsRead read, DateTimeOffset confirmed, bool found, Exception? lookupFailure,
        OrganizationDomainRecheckOptions options, RecheckRun run, CancellationToken ct)
    {
        OrganizationDomain? claim = null;
        DateTimeOffset? firstMissed = null;
        var wasMissing = false;
        var wasLapsed = false;
        var smallest = false;

        // The row is replaced whole, so it is edited as it is stored now and not written over a change made since
        // then. Only the re-check's own fields change, and nothing is written when the claim is no longer the one
        // that was looked up.
        bool Edit(Organization org)
        {
            var stored = org.Domains.FirstOrDefault(d => d?.Domain == read.Domain);
            if (stored is null || ClaimAsRead.Of(stored) != read) return false;

            var now = _clock.GetUtcNow();
            claim = stored;
            wasMissing = stored.FirstMissedAt is not null || stored.LapsedAt is not null;
            wasLapsed = stored.LapsedAt is not null;

            if (found)
            {
                // Dated on the claim, being later than the organisation's stamp, until a stamp whose run finds it.
                MarkConfirmed(stored, now);
            }
            else
            {
                // At the first miss the claim leaves what the stamp speaks for, and keeps its own date.
                if (!wasMissing && !wasLapsed) stored.LastConfirmedAt = LastConfirmed(stored, org.DomainsCheckedAt);

                // Nothing is known of a gap this long, so the misses before it do not count towards this run of them.
                // Twice the interval at least: jitter and the sweep put ordinary checks more than one interval apart.
                // A grace period of nothing has no gap to measure.
                var grace = TimeSpan.FromDays(options.GraceDays);
                var interval = TimeSpan.FromHours(options.IntervalHours);
                var longestGap = grace > 2 * interval ? grace : 2 * interval;
                if (stored.LapsedAt is null && grace > TimeSpan.Zero && now - stored.LastMissedAt > longestGap)
                {
                    stored.FirstMissedAt = null;
                    stored.MissedChecks = 0;
                }

                // A lapse recorded in its smallest form kept no first miss and no count, and is given neither again.
                if (!wasLapsed || stored.FirstMissedAt is not null)
                {
                    stored.FirstMissedAt ??= now;
                    stored.MissedChecks++;
                }

                stored.LastMissedAt = now;
                if (stored.LapsedAt is null
                    && stored.MissedChecks >= MinMissedChecksToLapse
                    && now - stored.FirstMissedAt >= grace)
                {
                    stored.LapsedAt = now;
                }

                firstMissed = stored.FirstMissedAt;

                // The smallest form, for a row with no room for the whole of it: a miss goes without the date the
                // record was last found, and a lapse keeps only when it happened and when it was last missed, which
                // takes less than the miss recorded before it.
                if (smallest)
                {
                    stored.LastConfirmedAt = null;
                    if (stored.LapsedAt is not null)
                    {
                        stored.FirstMissedAt = null;
                        stored.MissedChecks = 0;
                    }
                }
            }

            // UpdatedAt moves when what the domain admits changes, not on every check.
            if (wasLapsed != (stored.LapsedAt is not null)) org.UpdatedAt = now;
            return true;
        }

        bool written;
        try
        {
            written = await TryRecordAsync(organizationId, Edit, () => claim, ct);
        }
        catch (StoreItemTooLargeException) when (!found && !ct.IsCancellationRequested)
        {
            // Once more in the smallest form; a row with no room for that either records nothing.
            smallest = true;
            claim = null;
            written = await TryRecordAsync(organizationId, Edit, () => claim, ct);
        }

        // A store can answer false for a write it made, as when the reply is lost and the retry finds the row
        // already changed. When the edit is there, the check is recorded like any other.
        if (!written && !(claim is not null && await WasRecordedAsync(organizationId, ClaimAsRead.Of(claim), null, ct)))
        {
            // Also false when the organisation or the claim has gone or changed, which leaves nothing to record.
            if (!await IsStoredAsync(organizationId, read, ct)) return ClaimCheck.Recorded;
            run.Failed++;
            WarnAboutCheck(null, organizationId, read, confirmed,
                "was not recorded, because the store did not take the write: the domain is unchanged and is tried again");
            return ClaimCheck.Incomplete;
        }

        if (claim is null) return ClaimCheck.Recorded;
        if (wasLapsed != (claim.LapsedAt is not null)) DropSignInRuleSnapshot();

        if (found)
        {
            if (!wasMissing && !wasLapsed) return ClaimCheck.Recorded;
            run.Recovered++;
            logger.LogInformation(
                "The record of domain {Domain} of organization {OrganizationId} was found again", claim.Domain, organizationId);
            await AuditRecheckAsync("organization.domain_recovered", organizationId, claim.Domain, ct);
            return ClaimCheck.Recorded;
        }

        run.Missed++;
        if (lookupFailure is not null)
        {
            WarnAboutCheck(lookupFailure, organizationId, read, confirmed,
                "was counted as a miss: the record could not be looked up although other names can");
        }

        var problem = lookupFailure is null ? "was not found" : "could not be looked up although other names can";
        if (!wasMissing)
        {
            logger.LogWarning(
                "The record {Record} of organization {OrganizationId} {Problem}. If it is not found for "
                + "{GraceDays} days the domain stops admitting new members.",
                OrganizationDomainRecord.Name(claim.Domain), organizationId, problem, options.GraceDays);
            await AuditRecheckAsync("organization.domain_missed", organizationId, claim.Domain, ct);
        }

        if (!wasLapsed && claim.LapsedAt is not null)
        {
            run.Lapsed++;
            logger.LogWarning(
                "Domain {Domain} of organization {OrganizationId} has lapsed: its record {Record} {Problem}, and "
                + "has not been found since {FirstMissedAt}. It admits no new members until the record is found again.",
                claim.Domain, organizationId, OrganizationDomainRecord.Name(claim.Domain), problem, firstMissed);
            await AuditRecheckAsync("organization.domain_lapsed", organizationId, claim.Domain, ct);
        }

        return ClaimCheck.Recorded;
    }

    // Whether the re-check's write was made. A store can also throw after making it, as when its change log fails,
    // and the check is then counted and audited like any other. The edited claim is null until the change has run.
    private async Task<bool> TryRecordAsync(
        string organizationId, Func<Organization, bool> change, Func<OrganizationDomain?> edited, CancellationToken ct)
    {
        try
        {
            return await orgStore.TryUpdateAsync(organizationId, change, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (edited() is not { } claim
                || !await WasRecordedAsync(organizationId, ClaimAsRead.Of(claim), ex, ct)) throw;
            logger.LogError(ex,
                "The re-check of domain {Domain} of organization {OrganizationId} is recorded, but the store failed "
                + "after writing it.", claim.Domain, organizationId);
            return true;
        }
    }

    // Read back after a write the store did not confirm. Where the read fails too, nothing can be said either way.
    private async Task<bool> WasRecordedAsync(
        string organizationId, ClaimAsRead claim, Exception? writeFailure, CancellationToken ct)
    {
        try
        {
            return await IsStoredAsync(organizationId, claim, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw new OutcomeUnknownException(writeFailure ?? ex);
        }
    }

    private sealed class OutcomeUnknownException(Exception inner)
        : Exception("Whether the re-check was recorded is not known.", inner);

    // Whether the organisation is stored with a claim that reads as given.
    private async Task<bool> IsStoredAsync(string organizationId, ClaimAsRead claim, CancellationToken ct)
    {
        var organization = await orgStore.GetAsync(organizationId, ct);
        return organization?.Domains.Any(d => d is not null && ClaimAsRead.Of(d) == claim) == true;
    }

    // The row is already written by now, so an audit that fails does not make the check one that did not
    // complete, and no later run would write the row. The log carries what it would have said.
    private async Task AuditRecheckAsync(string action, string organizationId, string domain, CancellationToken ct)
    {
        try
        {
            await audit.LogAsync(new AuditEntry(DomainRecheckActor, action, "organization", organizationId,
                $"domain={domain}", OrganizationId: organizationId), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex,
                "The audit row {Action} of organization {OrganizationId} for domain {Domain} was not written. The "
                + "re-check itself is recorded.", action, organizationId, domain);
        }
    }

    private static void MarkConfirmed(OrganizationDomain claim, DateTimeOffset? confirmedAt)
    {
        claim.LastConfirmedAt = confirmedAt;
        claim.FirstMissedAt = null;
        claim.LastMissedAt = null;
        claim.MissedChecks = 0;
        claim.LapsedAt = null;
    }

    // What one claim's check left, as far as the organisation's stamp is concerned.
    private enum ClaimCheck
    {
        // The record of a healthy claim is there, and the organisation's stamp is to say so.
        Found,

        // The row had no room for what the check found, so the claim reads as it did.
        NoRoom,

        // A miss or a recovery was written, or there was nothing left to write.
        Recorded,

        // A lookup or a write failed, so the claim is still due.
        Incomplete,
    }

    /// <summary>What a re-check read from a claim before its lookup.</summary>
    private sealed record ClaimAsRead(
        string Domain, string Token, DateTimeOffset? VerifiedAt, DateTimeOffset? LastConfirmedAt,
        DateTimeOffset? LastMissedAt, DateTimeOffset? LapsedAt)
    {
        public static ClaimAsRead Of(OrganizationDomain claim) => new(
            claim.Domain, claim.VerificationToken, claim.VerifiedAt, claim.LastConfirmedAt,
            claim.LastMissedAt, claim.LapsedAt);
    }

    private sealed class RecheckRun
    {
        public int Lookups;
        public int Missed;
        public int Lapsed;
        public int Recovered;
        public int Failed;
        public bool ControlLookupFailed;

        public DomainRecheckResult Result(string? nextCursor) =>
            new(Lookups, Missed, Lapsed, Recovered, Failed, nextCursor);
    }
}
