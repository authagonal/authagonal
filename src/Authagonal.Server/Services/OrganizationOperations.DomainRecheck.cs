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

    /// <summary>
    /// Looks up the TXT record of every verified domain that is due, a page of organisations at a time.
    /// A record that is found keeps the domain confirmed and lifts a lapse. A check that does not find it is a
    /// miss, and the domain lapses (<see cref="OrganizationDomain.LapsedAt"/>) once it has not been found for
    /// the grace period over at least <see cref="MinMissedChecksToLapse"/> checks. A claim with no verification
    /// token has no record to look for and is left alone.
    /// </summary>
    /// <remarks>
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
            {
                // Copied out before any lookup: a lookup takes a while, and what is written afterwards is
                // checked against what was looked up.
                // A stored list can hold a null, which is no claim.
                var due = org.Domains.Where(d => d is not null && IsDueForRecheck(org.Id, d, options))
                    .Select(ClaimAsRead.Of).ToList();
                foreach (var claim in due)
                    await RecheckClaimAsync(org.Id, claim, options, run, ct);
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null && run.Lookups < options.MaxLookupsPerRun);

        return run.Result(cursor);
    }

    private bool IsDueForRecheck(string organizationId, OrganizationDomain claim, OrganizationDomainRecheckOptions options)
    {
        if (claim.VerifiedAt is not { } verifiedAt || string.IsNullOrWhiteSpace(claim.VerificationToken))
            return false;

        var last = claim.LastMissedAt ?? claim.LastConfirmedAt ?? verifiedAt;
        return _clock.GetUtcNow() - last >= Jittered(TimeSpan.FromHours(options.IntervalHours), organizationId, claim.Domain, last);
    }

    // Up to a tenth either side, fixed for one claim and one previous check, so that domains first looked up
    // together drift apart.
    private static TimeSpan Jittered(TimeSpan interval, string organizationId, string domain, DateTimeOffset last)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{organizationId}\n{domain}\n{last.UtcTicks}"));
        return interval * (0.9 + 0.2 * (BinaryPrimitives.ReadUInt32LittleEndian(hash) / (double)uint.MaxValue));
    }

    private async Task RecheckClaimAsync(
        string organizationId, ClaimAsRead read, OrganizationDomainRecheckOptions options, RecheckRun run,
        CancellationToken ct)
    {
        run.Lookups++;
        try
        {
            var (found, lookupFailure) = await LookUpRecordAsync(read, options.ControlName, run, ct);
            await RecordRecheckAsync(organizationId, read, found, lookupFailure, options, run, ct);
        }
        catch (StoreItemTooLargeException ex) when (!ct.IsCancellationRequested)
        {
            run.Failed++;

            // Once for the organisation in a run: every one of its domains is refused alike.
            if (!run.Full.Add(organizationId)) return;
            logger.LogWarning(ex,
                "Organization {OrganizationId} has no room in the store to record a domain check, so its domains are "
                + "not marked as confirmed or missed and do not lapse. Remove domains it no longer needs, or shorten "
                + "its metadata or branding.", organizationId);
        }
        catch (OutcomeUnknownException ex) when (!ct.IsCancellationRequested)
        {
            run.Failed++;
            WarnAboutCheck(ex.InnerException, organizationId, read,
                "may have been recorded: the store failed and could not then be read to tell, and a check that "
                + "was not recorded is tried again");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            run.Failed++;
            WarnAboutCheck(ex, organizationId, read, "did not complete: the domain is unchanged and is tried again");
        }
    }

    // One line for each domain whose check went wrong, in every run, so that one which keeps failing is seen by
    // name, and by how long it has been since it was confirmed.
    private void WarnAboutCheck(Exception? error, string organizationId, ClaimAsRead read, string outcome)
    {
        var confirmed = read.LastConfirmedAt ?? read.VerifiedAt!.Value;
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

    private async Task RecordRecheckAsync(
        string organizationId, ClaimAsRead read, bool found, Exception? lookupFailure,
        OrganizationDomainRecheckOptions options, RecheckRun run, CancellationToken ct)
    {
        OrganizationDomain? claim = null;
        var wasMissing = false;
        var wasLapsed = false;

        // The row is replaced whole, so it is edited as it is stored now and not written over a change made since
        // then. Only the re-check's own fields change, and nothing is written when the claim is no longer the one
        // that was looked up.
        var written = await TryRecordAsync(organizationId, org =>
        {
            var stored = org.Domains.FirstOrDefault(d => d?.Domain == read.Domain);
            if (stored is null || ClaimAsRead.Of(stored) != read) return false;

            var now = _clock.GetUtcNow();
            claim = stored;
            wasMissing = stored.FirstMissedAt is not null;
            wasLapsed = stored.LapsedAt is not null;

            if (found)
            {
                MarkConfirmed(stored, now);
            }
            else
            {
                // Nothing is known of a gap longer than the grace period, so the misses before it do not count
                // towards this run of them. A grace period of nothing has no gap to measure.
                var grace = TimeSpan.FromDays(options.GraceDays);
                if (stored.LapsedAt is null && grace > TimeSpan.Zero && now - stored.LastMissedAt > grace)
                {
                    stored.FirstMissedAt = null;
                    stored.MissedChecks = 0;
                }

                stored.FirstMissedAt ??= now;
                stored.LastMissedAt = now;
                stored.MissedChecks++;
                if (stored.LapsedAt is null
                    && stored.MissedChecks >= MinMissedChecksToLapse
                    && now - stored.FirstMissedAt >= grace)
                {
                    stored.LapsedAt = now;
                }
            }

            // UpdatedAt moves when what the domain admits changes, not on every check.
            if (wasLapsed != (stored.LapsedAt is not null)) org.UpdatedAt = now;
            return true;
        }, () => claim, ct);

        // A store can answer false for a write it made, as when the reply is lost and the retry finds the row
        // already changed. When the edit is there, the check is recorded like any other.
        if (!written && !(claim is not null && await WasRecordedAsync(organizationId, ClaimAsRead.Of(claim), null, ct)))
        {
            // Also false when the organisation or the claim has gone or changed, which leaves nothing to record.
            if (!await IsStoredAsync(organizationId, read, ct)) return;
            run.Failed++;
            WarnAboutCheck(null, organizationId, read,
                "was not recorded, because the store did not take the write: the domain is unchanged and is tried again");
            return;
        }

        if (claim is null) return;
        if (wasLapsed != (claim.LapsedAt is not null)) DropSignInRuleSnapshot();

        if (found)
        {
            if (!wasMissing && !wasLapsed) return;
            run.Recovered++;
            logger.LogInformation(
                "The record of domain {Domain} of organization {OrganizationId} was found again", claim.Domain, organizationId);
            await AuditRecheckAsync("organization.domain_recovered", organizationId, claim.Domain, ct);
            return;
        }

        run.Missed++;
        if (lookupFailure is not null)
        {
            WarnAboutCheck(lookupFailure, organizationId, read,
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
                claim.Domain, organizationId, OrganizationDomainRecord.Name(claim.Domain), problem, claim.FirstMissedAt);
            await AuditRecheckAsync("organization.domain_lapsed", organizationId, claim.Domain, ct);
        }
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

    private static void MarkConfirmed(OrganizationDomain claim, DateTimeOffset now)
    {
        claim.LastConfirmedAt = now;
        claim.FirstMissedAt = null;
        claim.LastMissedAt = null;
        claim.MissedChecks = 0;
        claim.LapsedAt = null;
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
        public readonly HashSet<string> Full = new(StringComparer.Ordinal);

        public DomainRecheckResult Result(string? nextCursor) =>
            new(Lookups, Missed, Lapsed, Recovered, Failed, nextCursor);
    }
}
