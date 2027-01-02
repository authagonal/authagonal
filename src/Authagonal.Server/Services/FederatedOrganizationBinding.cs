using System.Security.Claims;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services.OrganizationEvents;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// What an ORG-SCOPED SSO connection does to the session it establishes: it names the organisation,
/// and it makes the person a member of it.
/// </summary>
/// <remarks>
/// Shared by the SAML ACS and the OIDC callback because the two must agree exactly. They already
/// diverged once over the cookie's IdP bound — one applied it, the other did not — and this is the
/// same shape of thing: a rule that is only correct if both halves of federation implement it
/// identically.
/// </remarks>
public static class FederatedOrganizationBinding
{
    private const int MaxAttempts = 5;

    /// <summary>
    /// Ensures this user holds an active membership of <paramref name="organizationId"/>, creating one
    /// if they hold none and accepting a pending invitation, and returns the claim that binds the
    /// session to it.
    /// </summary>
    /// <remarks>
    /// Signing in through a connection that belongs to an organisation IS the assertion of belonging:
    /// the organisation's own administrator configured the IdP, and the IdP vouched for this person. So
    /// the membership is created rather than demanded — otherwise every user of a self-service SSO
    /// connection would authenticate successfully and then be refused a token by
    /// <see cref="Organization.RequireMembershipForTokens"/>, with nothing in the product able to
    /// create the row they are missing.
    /// <para>
    /// An <see cref="MembershipStatus.Invited"/> row is ACCEPTED: the organisation invited this person
    /// and its own IdP has now vouched for them, which is a stronger proof than the emailed link the
    /// invitation was waiting on. Leaving it pending stranded exactly the users an operator meant to
    /// let in: invited into an organisation that signs in through SSO, they never set a password, so
    /// the link that would have activated them is never used, and every sign-in ended in a refused
    /// token. Who invited them, when, and the roles they were offered are kept, the same acceptance
    /// <see cref="OrganizationSelector"/> performs for a verified email domain.
    /// </para>
    /// <para>
    /// A <see cref="MembershipStatus.Suspended"/> row is never re-activated, and that is the security half.
    /// Suspension is how an administrator revokes access without destroying the record; re-activating
    /// it here would mean anyone suspended could restore their own access simply by signing in again,
    /// which is the one thing suspension has to prevent. Where its invitation was still open, the sign-in
    /// accepts it, which stamps JoinedAt and changes nothing else (<c>OpenInvitations</c>). These public
    /// overloads end an invitation on the membership only; the library's own callback and ACS also drop
    /// what the account records of it.
    /// </para>
    /// </remarks>
    public static Task<Claim> BindAsync(
        IOrganizationMembershipStore memberships,
        string organizationId,
        string userId,
        string connectionId,
        ILogger logger,
        CancellationToken ct = default) =>
        BindAsync(memberships, organizationId, userId, connectionId, logger, null, ct);

    /// <inheritdoc cref="BindAsync(IOrganizationMembershipStore, string, string, string, ILogger, CancellationToken)"/>
    public static Task<Claim> BindAsync(
        IOrganizationMembershipStore memberships,
        string organizationId,
        string userId,
        string connectionId,
        ILogger logger,
        OrganizationGroupRoles? groupRoles,
        CancellationToken ct = default) =>
        BindAsync(memberships, null, organizationId, userId, connectionId, logger, groupRoles, ct);

    /// <summary>
    /// The binding for a callback, which reads the account once more afterwards: returns, with the claim, how to take
    /// back what was written here for a sign-in refused by then. <paramref name="account"/> is the account as read
    /// just before. A membership made of an organisation that has been deleted is taken back here. The claim is
    /// returned all the same, so that authorization refuses the session as for any connection whose organisation is
    /// gone.
    /// </summary>
    internal static async Task<(Claim Claim, Func<Task> UndoAsync)> BindUndoablyAsync(
        IOrganizationStore organizations,
        IOrganizationMembershipStore memberships,
        IUserStore users,
        string organizationId,
        AuthUser account,
        string connectionId,
        ILogger logger,
        OrganizationGroupRoles? groupRoles,
        CancellationToken ct = default)
    {
        var recorded = new Recorded(memberships);
        var claim = await BindAsync(recorded, users, organizationId, account.Id, connectionId, logger, groupRoles, ct);
        if (recorded.Writes.FirstOrDefault(w => w.Before is null).Written is { } made)
            await OrganizationOperations.TakeBackIfDeletedAsync(organizations, users, memberships, made, logger);
        return (claim, () => UndoAsync(memberships, users, organizationId, account, recorded.Writes, logger));
    }

    /// <summary>
    /// For a sign-in refused after <c>RestoreTagAsync</c> ran, once its membership has been taken back: where no active
    /// membership is left, the notes that call dropped go back on the account and the tag it put there comes off.
    /// <paramref name="before"/> is the account as read just before it. A tag the account had then, or a different one
    /// set since, stays.
    /// </summary>
    internal static async Task TakeBackRestoredTagAsync(
        IOrganizationStore organizations,
        IOrganizationMembershipStore memberships,
        IUserStore users,
        string organizationId,
        AuthUser before,
        ILogger logger)
    {
        var cleared = OrganizationOperations.ClearedTagAttribute + organizationId;
        var had = OrganizationOperations.DirectoryHadAttribute + organizationId;
        try
        {
            if ((await memberships.GetAsync(organizationId, before.Id, CancellationToken.None))?.Status
                == MembershipStatus.Active)
                return;

            // What RestoreTagAsync puts on the tag for this organisation's note: its id, where the noted value no
            // longer names it.
            string? put = null;
            if (before.CustomAttributes.TryGetValue(cleared, out var noted))
            {
                put = OrganizationOperations.NotedValue(noted);
                if (await organizations.GetAsync(organizationId, CancellationToken.None) is { } organization
                    && !await OrganizationOperations.TagNamesAsync(
                        organizations, put, organizationId, organization, CancellationToken.None))
                    put = organizationId;
            }

            await OrganizationOperations.ChangeAccountAsync(users, before.Id, stored =>
            {
                var changed = false;
                foreach (var (key, value) in before.CustomAttributes)
                {
                    if (stored.CustomAttributes.ContainsKey(key))
                        continue;
                    // The note the tag was filled from: this organisation's own, or, where it had none, another's
                    // that names it too.
                    var tagNote = key == cleared
                        || put is null
                        && key.StartsWith(OrganizationOperations.ClearedTagAttribute, StringComparison.Ordinal)
                        && OrganizationOperations.NotedValue(value) == stored.OrganizationId;
                    if (!tagNote && key != had)
                        continue;

                    changed |= OwnMarks.TryAdd(stored, key, value, logger);
                    if (tagNote && string.IsNullOrEmpty(before.OrganizationId)
                        && stored.OrganizationId == (put ?? OrganizationOperations.NotedValue(value)))
                    {
                        stored.OrganizationId = null;
                        changed = true;
                    }
                }

                return changed;
            }, CancellationToken.None);

            // Added back meanwhile: the tag is theirs again.
            await OrganizationOperations.RestoreTagAsync(
                organizations, users, memberships, organizationId, before.Id, logger, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Could not take the tag of organization {OrganizationId} off the account of {UserId} again after a "
                + "refused sign-in", organizationId, before.Id);
        }
    }

    // Best effort and on no caller's token, as other rollbacks are: the sign-in is refused either way.
    private static async Task UndoAsync(
        IOrganizationMembershipStore memberships,
        IUserStore users,
        string organizationId,
        AuthUser account,
        IReadOnlyList<(OrganizationMembership? Before, OrganizationMembership Written)> writes,
        ILogger logger)
    {
        try
        {
            // A row that now says somebody else joined them, as one removed and added again does, is theirs: it is
            // left, and the note stays dropped.
            var now = await memberships.GetAsync(organizationId, account.Id, CancellationToken.None);
            if (writes is [.., var last] && now?.JoinedAt is { } joined && joined != last.Written.JoinedAt)
                return;

            // The account's note of the invitation went with the acceptance. It goes back first, so that a failure
            // on the row leaves the invitation open.
            var note = OpenInvitations.NoteAttribute + organizationId;
            if (account.CustomAttributes.TryGetValue(note, out var noted))
            {
                await OrganizationOperations.ChangeAccountAsync(users, account.Id,
                    stored => !stored.CustomAttributes.ContainsKey(note) && OwnMarks.TryAdd(stored, note, noted, logger),
                    CancellationToken.None);
            }

            foreach (var (before, written) in writes.Reverse())
                await TakeBackAsync(memberships, before, written);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Could not take back what a refused sign-in wrote to {UserId}'s membership of organization "
                + "{OrganizationId}", account.Id, organizationId);
        }
    }

    // Of a row made here, only one still as written goes. Of an acceptance, the acceptance alone comes off, whatever
    // has been written since: no session came of the sign-in, so an administrator who set the same member active in
    // that instant has to set them active again.
    private static async Task TakeBackAsync(
        IOrganizationMembershipStore memberships, OrganizationMembership? before, OrganizationMembership written)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var current = await memberships.GetAsync(written.OrganizationId, written.UserId, CancellationToken.None);
            if (current is null)
                return;
            var next = OrganizationEventDiff.Clone(current)!;

            if (before is null)
            {
                // Made here. Group roles are worked out apart, and do not make the row anybody else's.
                next.GroupRoles = written.GroupRoles;
                if (next.IsSameRowAs(written))
                    await memberships.DeleteAsync(written.OrganizationId, written.UserId, CancellationToken.None);
                return;
            }

            // Accepted here: the stamp says whose acceptance it is.
            if (next.JoinedAt != written.JoinedAt)
                return;
            next.JoinedAt = before.JoinedAt;
            if (before.Status == MembershipStatus.Invited && next.Status == MembershipStatus.Active)
                next.Status = MembershipStatus.Invited;
            if (next.UpdatedAt == written.UpdatedAt)
                next.UpdatedAt = before.UpdatedAt;
            if (await memberships.ReplaceIfUnchangedAsync(current, next, CancellationToken.None))
                return;
        }
    }

    // With the account store, the invitation is ended on the account as well as on the row.
    internal static async Task<Claim> BindAsync(
        IOrganizationMembershipStore memberships,
        IUserStore? users,
        string organizationId,
        string userId,
        string connectionId,
        ILogger logger,
        OrganizationGroupRoles? groupRoles,
        CancellationToken ct = default)
    {
        // Written only where the row is still the one read: a directory or an administrator may have suspended,
        // removed or made it since, and that stands. Bounded; a row that never holds still is left as it is.
        var existing = await memberships.GetAsync(organizationId, userId, ct);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            if (await TryBindAsync(existing))
                break;

            var current = await memberships.GetAsync(organizationId, userId, ct);
            if (current is null)
            {
                logger.LogInformation(
                    "{UserId}'s membership of organization {OrganizationId} was removed as they signed in, and stays removed",
                    userId, organizationId);
                break;
            }
            existing = current;
        }

        // Signing in through the organisation's own connection accepts its invitation, whether that made the row,
        // found the invitation waiting, or found it switched on or off by the directory.
        if ((await OpenInvitations.CloseAsync(memberships, users, userId, organizationId, logger, ct)).Count > 0)
        {
            logger.LogInformation(
                "Accepted {UserId}'s invitation to organization {OrganizationId}: they signed in through "
                + "organization-scoped connection {ConnectionId}",
                userId, organizationId, connectionId);

            // The invitation was read before it was saved back, with whatever group roles it held then.
            if (groupRoles is not null)
            {
                try
                {
                    await groupRoles.RefreshMemberAsync(organizationId, userId, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Could not check the group roles of {UserId} in organization {OrganizationId}",
                        userId, organizationId);
                }
            }
        }

        return new Claim(CookieSignInHelper.ConnectionOrganizationClaim, organizationId);

        async Task<bool> TryBindAsync(OrganizationMembership? existing)
        {
            if (existing is null)
            {
                var now = DateTimeOffset.UtcNow;
                var written = await memberships.ReplaceIfUnchangedAsync(null, new OrganizationMembership
                {
                    OrganizationId = organizationId,
                    UserId = userId,
                    Status = MembershipStatus.Active,
                    JoinedAt = now,
                    CreatedAt = now,
                }, ct);
                if (!written)
                    return false;

                logger.LogInformation(
                    "Created an active membership of organization {OrganizationId} for {UserId}, who signed in "
                    + "through organization-scoped connection {ConnectionId}",
                    organizationId, userId, connectionId);
            }
            else if (existing.Status is not (MembershipStatus.Active or MembershipStatus.Invited))
            {
                // Left exactly as it is — see the remarks. Logged because the sign-in succeeds and the
                // token mint then refuses, which is otherwise an unexplained access_denied.
                logger.LogInformation(
                    "{UserId} signed in through organization-scoped connection {ConnectionId} but their "
                    + "membership of organization {OrganizationId} is '{Status}', which authorises no token",
                    userId, connectionId, organizationId, existing.Status);
            }

            return true;
        }
    }

    /// <summary>The memberships, noting each row the binding writes, with the row it replaced.</summary>
    private sealed class Recorded(IOrganizationMembershipStore inner) : IOrganizationMembershipStore
    {
        public List<(OrganizationMembership? Before, OrganizationMembership Written)> Writes { get; } = [];

        public async Task<bool> ReplaceIfUnchangedAsync(
            OrganizationMembership? expected, OrganizationMembership membership, CancellationToken ct = default)
        {
            // Copied first: a store may hand out, and keep, the instances it is given.
            var before = OrganizationEventDiff.Clone(expected);
            var written = OrganizationEventDiff.Clone(membership)!;
            if (!await inner.ReplaceIfUnchangedAsync(expected, membership, ct))
                return false;
            Writes.Add((before, written));
            return true;
        }

        public Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default) =>
            inner.GetAsync(organizationId, userId, ct);

        public Task<IReadOnlyList<OrganizationMembership>> ListByUserAsync(string userId, CancellationToken ct = default) =>
            inner.ListByUserAsync(userId, ct);

        public Task<IReadOnlyList<OrganizationMembership>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default) =>
            inner.ListByOrganizationAsync(organizationId, ct);

        public Task<OrganizationMembershipPage> ListByOrganizationPageAsync(
            string organizationId, string? cursor, int limit, CancellationToken ct = default) =>
            inner.ListByOrganizationPageAsync(organizationId, cursor, limit, ct);

        public Task UpsertAsync(OrganizationMembership membership, CancellationToken ct = default) =>
            inner.UpsertAsync(membership, ct);

        public Task<bool> SetGroupRolesAsync(
            string organizationId, string userId, IReadOnlyList<string> groupRoles, DateTimeOffset updatedAt,
            CancellationToken ct = default) =>
            inner.SetGroupRolesAsync(organizationId, userId, groupRoles, updatedAt, ct);

        public Task DeleteAsync(string organizationId, string userId, CancellationToken ct = default) =>
            inner.DeleteAsync(organizationId, userId, ct);
    }
}
