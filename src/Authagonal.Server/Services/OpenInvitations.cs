using System.Globalization;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services.OrganizationEvents;

namespace Authagonal.Server.Services;

/// <summary>
/// The invitations their person has not accepted: what says an account has one, and what ends it. An organisation's
/// directory moves a person's address only where they have none, of any organisation.
/// </summary>
/// <remarks>
/// <para>
/// An invitation is open from the invite until the person accepts it. Removal by a directory or an administrator and
/// adding them again leave it open, and so does deleting the organisation, but for an account with an acceptance on
/// record or one an organisation's directory made and is still linked to (<see cref="RememberDeletedAsync"/>). A note
/// left from before the deletion is read by the same rule, and a sign-in (<see cref="AnyAsync"/>).
/// <see cref="CloseAsync"/> ends it, and is called by the person following a mailed link (all of the account's), by a
/// sign-in through the organisation's own connection (that organisation's), and by an administrator adding the member
/// or setting them active (that organisation's). Nothing a directory does ends one.
/// </para>
/// <para>
/// A membership row holds an open invitation when its status is invited, or it has an InvitedAt and no JoinedAt.
/// JoinedAt alone says nothing: a directory's create stamps it. A row that goes while open leaves a note on the
/// account (<see cref="RememberAsync"/>).
/// </para>
/// </remarks>
internal static class OpenInvitations
{
    // Followed by an organisation's id, on the account of somebody whose membership there went while its invitation
    // was open: "{when it went, in ticks}|{when they were invited, in ticks}".
    internal const string NoteAttribute = OwnMarks.Record + "never_accepted:";

    /// <summary>Whether the row holds an invitation its person has not accepted.</summary>
    internal static bool IsOpen(OrganizationMembership row) =>
        row.Status == MembershipStatus.Invited || row is { InvitedAt: not null, JoinedAt: null };

    /// <summary>
    /// Whether the account has an open invitation, of any organisation. <paramref name="row"/> is the membership at
    /// hand, where there is one. A note of an organisation that has since been deleted counts only for an account
    /// that is not yet somebody's: one no directory made, with no acceptance on record and no sign-in.
    /// </summary>
    internal static async Task<bool> AnyAsync(
        IOrganizationMembershipStore memberships, IOrganizationStore? organizations, IUserStore users,
        AuthUser account, OrganizationMembership? row, CancellationToken ct)
    {
        if (row is not null && IsOpen(row))
            return true;

        var rows = await memberships.ListByUserAsync(account.Id, ct);
        if (rows.Any(IsOpen))
            return true;

        var noted = account.CustomAttributes.Keys
            .Where(k => k.StartsWith(NoteAttribute, StringComparison.Ordinal))
            .ToList();
        if (noted.Count == 0)
            return false;

        if (organizations is null
            || !(UserInviteOperations.HasAccepted(account) || account.LastLoginAt is not null || MadeByDirectory(account, rows)
                // Federated and social sign-ins record neither of the first two.
                || (await users.GetLoginsAsync(account.Id, ct)).Count > 0))
            return true;

        foreach (var key in noted)
        {
            if (await organizations.GetAsync(key[NoteAttribute.Length..], ct) is not null)
                return true;
        }

        return false;
    }

    // Whether an organisation's directory made the account and is still linked to it: by the member's link, or, where
    // an administrator has removed them and added them again, which makes a row with no link, by the account's own
    // record of whose directory made it. A row still "invited" does not count: a directory's removal leaves that
    // record too.
    private static bool MadeByDirectory(AuthUser account, IEnumerable<OrganizationMembership> rows) =>
        rows.Any(m => m.Scim is { CreatedAccount: true, Unlinked: false }
            || (m.Scim is null && !IsOpen(m)
                && account.CustomAttributes.ContainsKey(OrganizationOperations.DirectoryMadeAttribute + m.OrganizationId)));

    /// <summary>
    /// The person, or somebody who may answer for them, has accepted: ends the open invitations of
    /// <paramref name="organizationId"/>, or all of the account's when it is null. A row still "invited" becomes
    /// active. Returns the organisations whose rows did, and runs <paramref name="onActivated"/> for each as soon as
    /// its row has, so that a failure on a later row leaves nothing undone for an earlier one.
    /// </summary>
    /// <remarks>
    /// The rows first, then the notes, so that a failure leaves an invitation open and never half ended. A note that
    /// cannot be dropped is logged and does not fail the caller: the next event that ends the invitation drops it.
    /// </remarks>
    internal static async Task<IReadOnlyList<string>> CloseAsync(
        IOrganizationMembershipStore memberships, IUserStore? users, string userId, string? organizationId,
        ILogger logger, CancellationToken ct, Func<string, Task>? onActivated = null)
    {
        var activated = new List<string>();
        IReadOnlyList<OrganizationMembership> rows = organizationId is null
            ? [.. await memberships.ListByUserAsync(userId, ct)]
            : await memberships.GetAsync(organizationId, userId, ct) is { } own ? [own] : [];
        foreach (var row in rows)
        {
            if (!await CloseRowAsync(memberships, row, ct))
                continue;

            activated.Add(row.OrganizationId);
            if (onActivated is not null)
                await onActivated(row.OrganizationId);
        }

        if (users is null)
            return activated;

        try
        {
            await OrganizationOperations.ChangeAccountAsync(users, userId, account =>
            {
                var noted = account.CustomAttributes.Keys
                    .Where(k => organizationId is null
                        ? k.StartsWith(NoteAttribute, StringComparison.Ordinal)
                        : string.Equals(k, NoteAttribute + organizationId, StringComparison.Ordinal))
                    .ToList();
                foreach (var key in noted)
                    account.CustomAttributes.Remove(key);
                return noted.Count > 0;
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Could not drop the note of an open invitation from the account of {UserId}; it reads as open until "
                + "the next event that ends it", userId);
        }

        return activated;
    }

    // Written only where the row is still the one read: a suspension or a removal made since stands. Returns whether
    // the row went from invited to active.
    private static async Task<bool> CloseRowAsync(
        IOrganizationMembershipStore memberships, OrganizationMembership? read, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5 && read is not null && IsOpen(read); attempt++)
        {
            // A copy: a store may hand out the instance it holds, which is what the write compares against.
            var next = OrganizationEventDiff.Clone(read)!;
            var now = DateTimeOffset.UtcNow;
            var activates = next.Status == MembershipStatus.Invited;
            if (activates)
                next.Status = MembershipStatus.Active;
            next.JoinedAt ??= now;
            next.UpdatedAt = now;
            if (await memberships.ReplaceIfUnchangedAsync(read, next, ct))
                return activates;

            read = await memberships.GetAsync(read.OrganizationId, read.UserId, ct);
        }
        return false;
    }

    /// <summary>
    /// Records on the account what would be lost with <paramref name="row"/>, for when it is about to go: an open
    /// invitation is noted, and an accepted one drops an earlier note.
    /// </summary>
    internal static Task RememberAsync(
        IUserStore users, OrganizationMembership row, ILogger logger, CancellationToken ct) =>
        OrganizationOperations.ChangeAccountAsync(users, row.UserId, account =>
            IsOpen(row)
                ? OrganizationOperations.NoteRemoval(account, NoteAttribute, row.OrganizationId, Invited(row), logger)
                : row is { InvitedAt: not null, JoinedAt: not null }
                    && account.CustomAttributes.Remove(NoteAttribute + row.OrganizationId), ct);

    /// <summary>
    /// For an open invitation whose row is going with its organisation. It stays noted for somebody who was only ever
    /// invited. An account with an acceptance on record for its address, or one that an organisation's directory made
    /// and is still linked to (this one's or another's), goes back to what it was before the invitation: no note of
    /// this organisation's.
    /// </summary>
    internal static async Task RememberDeletedAsync(
        IOrganizationMembershipStore memberships, IUserStore users, OrganizationMembership row, ILogger logger,
        CancellationToken ct)
    {
        var rows = (await memberships.ListByUserAsync(row.UserId, ct)).Append(row).ToList();
        await OrganizationOperations.ChangeAccountAsync(users, row.UserId, account =>
            UserInviteOperations.HasAccepted(account) || MadeByDirectory(account, rows)
                ? account.CustomAttributes.Remove(NoteAttribute + row.OrganizationId)
                : OrganizationOperations.NoteRemoval(account, NoteAttribute, row.OrganizationId, Invited(row), logger), ct);
    }

    /// <summary><see cref="RememberAsync"/> for every membership of the account, for when all of them are about to
    /// go.</summary>
    internal static async Task RememberAllAsync(
        IOrganizationMembershipStore memberships, IUserStore users, string userId, ILogger logger,
        CancellationToken ct)
    {
        foreach (var row in await memberships.ListByUserAsync(userId, ct))
            await RememberAsync(users, row, logger, ct);
    }

    /// <summary>
    /// For an account about to be replaced by <paramref name="next"/>, not yet stored: carries its open invitations
    /// over, from the notes on it and from the rows still there.
    /// </summary>
    internal static async Task CarryAsync(
        IOrganizationMembershipStore memberships, AuthUser replaced, AuthUser next, ILogger logger,
        CancellationToken ct)
    {
        foreach (var (key, value) in replaced.CustomAttributes)
        {
            if (key.StartsWith(NoteAttribute, StringComparison.Ordinal))
                OwnMarks.TryAdd(next, key, value, logger);
        }

        foreach (var row in await memberships.ListByUserAsync(replaced.Id, ct))
        {
            if (IsOpen(row))
                OrganizationOperations.NoteRemoval(next, NoteAttribute, row.OrganizationId, Invited(row), logger);
        }
    }

    private static string Invited(OrganizationMembership row) =>
        (row.InvitedAt ?? row.CreatedAt).UtcTicks.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// When the person was invited to the organisation, where that invitation is open and the row for it has gone or
    /// is the removed row <paramref name="held"/>: what a membership made again carries on. Null otherwise.
    /// </summary>
    internal static DateTimeOffset? Since(AuthUser account, OrganizationMembership? held, string organizationId)
    {
        if (account.CustomAttributes.TryGetValue(NoteAttribute + organizationId, out var note)
            && long.TryParse(OrganizationOperations.NotedValue(note), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
            return new DateTimeOffset(ticks, TimeSpan.Zero);
        return held is not null && IsOpen(held) ? held.InvitedAt ?? held.CreatedAt : null;
    }

    /// <summary>
    /// For a write that is not an acceptance and takes <paramref name="row"/> off "invited", from
    /// <paramref name="was"/>: the row goes on saying the invitation is open.
    /// </summary>
    internal static void KeepOpen(OrganizationMembership row, OrganizationMembership? was)
    {
        if (was?.Status != MembershipStatus.Invited || row.Status == MembershipStatus.Invited)
            return;

        row.InvitedAt ??= was.CreatedAt;
        row.JoinedAt = null;
    }

    /// <summary>
    /// For an administrator setting the member "invited", before the status is changed: a new invitation, where the
    /// row holds none that is open. JoinedAt is empty while one is.
    /// </summary>
    internal static void Reopen(OrganizationMembership row)
    {
        if (IsOpen(row))
            return;

        row.InvitedAt = DateTimeOffset.UtcNow;
        row.JoinedAt = null;
    }
}
