using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Options;

namespace Authagonal.Server.Services.Scim;

/// <summary>
/// Writes an organisation's groups for its directory: who may be in one, what the host's apps say to it, and
/// that a change is made whole or not at all.
/// </summary>
/// <remarks>
/// <para>
/// A group belongs to the organisation whose credential made it, and only the organisation's own people can be in
/// it. Every credential of the organisation writes the same groups.
/// </para>
/// <para>
/// The order is every app's try, the write, every app's confirm, the audit row, and then the roles the group
/// gives (<see cref="OrganizationGroupRoles"/>). The roles come last so that a change taken back never gave
/// anybody a role. Everything a request needs is decided on the group as it was read, and written only while the
/// group is still that one: asking the apps takes seconds, and a directory sends the members of a large group in
/// batches, several at once.
/// </para>
/// <para>
/// A request answered 503 can be sent again as it is. Either nothing of it was kept, and it starts afresh; or
/// everything was except the roles, and sent again it changes nothing and works them out; a new group's repeat is
/// answered 409 once they are. A new group that was kept with no externalId is not answered 503 for its roles.
/// </para>
/// <para>
/// The group itself records what was written and not yet confirmed (<see cref="ScimGroup.Unconfirmed"/>), so that
/// where the process stopped in between, or the change could not be put back, the request sent again asks the apps
/// and confirms with them although it has nothing to write.
/// </para>
/// </remarks>
internal sealed class OrganizationScimGroupWriter(
    IScimGroupStore groups,
    IOrganizationMembershipStore memberships,
    OrganizationGroupRoles groupRoles,
    OrganizationGroupCallbacks callbacks,
    IAuditLogger audit,
    IOptions<AuthOptions> options,
    ILogger<OrganizationScimGroupWriter> logger)
{
    // How often the apps are asked anew because the group became another one while they were being asked.
    private const int MaxRounds = 3;

    // How often a write is made again on the group somebody else wrote first. Losing is another write landing, and
    // a directory has a few requests for one group in flight.
    private const int MaxWrites = 20;

    // Up to here people are looked up one by one; past it the organisation's members are read once.
    private const int MaxLookups = 10;

    /// <summary>Makes a group of <paramref name="organization"/>. All or nothing.</summary>
    internal async Task<ScimGroup> CreateAsync(Organization organization, ScimGroup group, string actor, CancellationToken ct)
    {
        group.OrganizationId = ScimClaims.OwnerKeyOf(organization.Id);
        var made = await CarryOutAsync(organization, "scim.group_created", actor, partial: false, JudgeAsync, ct);
        return made.Group;

        async Task<OrganizationGroupChange> JudgeAsync(CancellationToken judgeCt)
        {
            try
            {
                await RefuseUnusableAsync(null, group, judgeCt);
            }
            catch (ScimRefusal taken) when (taken.Status == 409)
            {
                // The request before this one may have made it and got no further.
                await RefreshRolesAsync(organization);
                throw;
            }

            // One row is asked for: the total is what is read, and it does not depend on the page.
            var (_, owned) = await groups.ListAsync(group.OrganizationId, 1, 1, judgeCt);
            if (owned >= options.Value.MaxScimGroupsPerClient)
                throw new ScimRefusal(403, "invalidValue",
                    $"This organization already has the maximum of {options.Value.MaxScimGroupsPerClient} groups.");
            return new OrganizationGroupChange(null, group);
        }
    }

    /// <summary>
    /// Changes one of the organisation's groups as <paramref name="edit"/> says, which may run more than once,
    /// each time on the group as it then is.
    /// </summary>
    /// <param name="organization">The organisation the credential is confined to.</param>
    /// <param name="id">The group.</param>
    /// <param name="edit">Makes the group what the request asks for.</param>
    /// <param name="partial">
    /// Whether the rest is applied when some members are refused, and the refusal answered after. Otherwise one
    /// refused member refuses the whole request.
    /// </param>
    /// <param name="action">What the change is recorded as.</param>
    /// <param name="actor">Whose doing it is recorded as.</param>
    /// <param name="ct">Cancels the request until every app has agreed.</param>
    internal async Task<ScimGroup> ChangeAsync(
        Organization organization, string id, Action<ScimGroup> edit, bool partial, string action, string actor, CancellationToken ct)
    {
        var changed = await CarryOutAsync(organization, action, actor, partial, async judgeCt =>
        {
            var before = await FindAsync(organization, id, judgeCt);
            var after = OrganizationGroupChange.Copy(before);
            edit(after);
            await RefuseUnusableAsync(before, after, judgeCt);
            return new OrganizationGroupChange(before, after);
        }, ct);
        return changed.Group;
    }

    /// <summary>Deletes one of the organisation's groups.</summary>
    internal async Task DeleteAsync(Organization organization, string id, string actor, CancellationToken ct) =>
        await CarryOutAsync(organization, "scim.group_deleted", actor, partial: false, async judgeCt =>
        {
            try
            {
                var group = await FindAsync(organization, id, judgeCt, deleting: true);
                // A deletion an earlier request did not finish is told as it was then.
                if (group.Unconfirmed is { Deleted: true } pending)
                    group.ExternalId = pending.ExternalId;
                return new OrganizationGroupChange(group, null);
            }
            catch (ScimRefusal)
            {
                // The request before this one may have deleted it and got no further.
                await RefreshRolesAsync(organization);
                throw;
            }
        }, ct);

    private async Task<ScimGroup> FindAsync(Organization organization, string id, CancellationToken ct, bool deleting = false) =>
        await groups.GetAsync(id, ct) is { } group && group.OrganizationId == ScimClaims.OwnerKeyOf(organization.Id)
            && (deleting || !group.IsBeingDeleted)
            ? group
            : throw new ScimRefusal(404, "invalidValue", $"Group '{id}' not found");

    private async Task<OrganizationGroupChange> CarryOutAsync(
        Organization organization, string action, string actor, bool partial,
        Func<CancellationToken, Task<OrganizationGroupChange>> judge, CancellationToken ct)
    {
        async Task<OrganizationGroupChange> JudgeAsync(CancellationToken judgeCt) => (await judge(judgeCt)).Resuming();

        for (var round = 1; round <= MaxRounds; round++)
        {
            var change = await JudgeAsync(ct);
            var refused = await StrangersAsync(organization, change.Added, ct);
            var withdrawn = refused.Count > 0 && await WithdrawAsync(organization, change, Ids(refused));
            if (refused.Count > 0 && !partial)
                throw Refusal(refused);
            if (withdrawn)
                continue;
            change = change.Without(refused);

            if (!change.IsEmpty)
            {
                OrganizationGroupCallbacks.Transaction transaction;
                try
                {
                    transaction = await callbacks.AskAsync(organization.Id, change, ct);
                }
                catch (ScimRefusal refusal) when (refusal.Status == 400)
                {
                    // Refused whole. Where the request changes something of its own, that may be all the refusal is
                    // about, so what an earlier one wrote is withdrawn only when nothing else was asked. A
                    // deletion is all an earlier one's or has nothing to withdraw.
                    if (change.After is null || change.OnlyTellsAgain)
                        await WithdrawAsync(organization, change, null);
                    throw;
                }
                refused.AddRange(transaction.Refused);
                if (transaction.Refused.Count > 0)
                {
                    withdrawn = await WithdrawAsync(organization, change, Ids(transaction.Refused));
                    if (withdrawn || !partial)
                        await transaction.CancelAsync();
                    if (!partial)
                        throw Refusal(refused);
                    // Judged and asked about again, on the group without it.
                    if (withdrawn)
                        continue;
                }
                if (await WriteAsync(organization, transaction, change.Without(transaction.Refused), JudgeAsync, refused) is not { } written)
                    continue;
                change = written;
            }

            // The group is what was asked for from here on, whether or not the one who asked is still there. A
            // group that already was is recorded too, as a request that was carried out, but one that did
            // nothing because everybody in it was refused was not.
            if (!change.IsEmpty || refused.Count == 0)
            {
                await audit.LogAsync(new AuditEntry(
                    actor, action, "scim_group", change.Group.Id,
                    change.Before is null || change.After is null ? change.Group.DisplayName : $"{change.Group.MemberUserIds.Count} member(s)",
                    OrganizationId: organization.Id), CancellationToken.None);
                logger.LogInformation("SCIM {Action} group {GroupId} in organization {OrganizationId}: {Added} added, {Removed} removed",
                    action, change.Group.Id, organization.Id, change.Added.Count, change.Removed.Count);
            }
            // Where nothing changed, the request before this one may have, under another name even.
            Task WorkOutRolesAsync() => change.IsEmpty || change.Resumed is not null
                ? RefreshRolesAsync(organization)
                : RefreshRolesAsync(organization, change);
            try
            {
                await WorkOutRolesAsync();
            }
            catch (ScimRefusal) when (change is { Before: null, IsEmpty: false } && change.Group.ExternalId is null)
            {
                // A new group that was kept is answered as made. The directory never got its id, and with no
                // externalId to tell it by, sent again it is another group. So the roles are tried once more here,
                // and after that the next refresh works them out.
                try
                {
                    await WorkOutRolesAsync();
                }
                catch (ScimRefusal)
                {
                }
            }

            return refused.Count == 0 ? change : throw Refusal(refused);
        }

        logger.LogWarning("A SCIM group of organization {OrganizationId} kept changing while the provisioning apps were asked about it", organization.Id);
        throw ScimRefusal.Unavailable();
    }

    /// <summary>
    /// Writes the group without what the apps have refused of an earlier request's unconfirmed change: a refused
    /// add out of it, a refused removal back in.
    /// </summary>
    /// <param name="organization">The organisation.</param>
    /// <param name="change">The change that was put to the apps.</param>
    /// <param name="refused">Those refused, or null when all of it was.</param>
    /// <returns>Whether there was anything to withdraw.</returns>
    private async Task<bool> WithdrawAsync(Organization organization, OrganizationGroupChange change, IReadOnlySet<string>? refused)
    {
        if (change is { After: null, Before: { IsBeingDeleted: true } deleted })
        {
            await UndeleteAsync(organization, deleted);
            await RefreshRolesAsync(organization);
            return true;
        }

        if (change is not { Resumed: { } resumed, Before: { } before, After: { } after })
            return false;

        bool Refused(string id) => refused is null || refused.Contains(id);
        var added = resumed.AddedUserIds.Where(id => Refused(id) && before.MemberUserIds.Contains(id) && after.MemberUserIds.Contains(id)).ToHashSet(StringComparer.Ordinal);
        var removed = resumed.RemovedUserIds.Where(id => Refused(id) && !before.MemberUserIds.Contains(id) && !after.MemberUserIds.Contains(id)).ToList();
        if (added.Count == 0 && removed.Count == 0)
            return false;

        try
        {
            var staying = await MembersStillAsync(organization, removed);
            for (var attempt = 1; attempt <= MaxWrites; attempt++)
            {
                if (await groups.GetAsync(before.Id, CancellationToken.None) is not { Unconfirmed: { } pending } group)
                    break;
                var dropped = pending.AddedUserIds.Where(added.Contains).ToHashSet(StringComparer.Ordinal);
                var back = pending.RemovedUserIds.Where(removed.Contains).ToHashSet(StringComparer.Ordinal);
                if (dropped.Count == 0 && back.Count == 0)
                    break;

                group.MemberUserIds.RemoveAll(dropped.Contains);
                group.MemberUserIds.AddRange(staying.Where(id => back.Contains(id) && !group.MemberUserIds.Contains(id)));
                pending.AddedUserIds.RemoveAll(dropped.Contains);
                pending.RemovedUserIds.RemoveAll(back.Contains);
                if (pending is { AddedUserIds.Count: 0, RemovedUserIds.Count: 0, Renamed: false })
                    group.Unconfirmed = null;
                group.UpdatedAt = DateTimeOffset.UtcNow;
                if (await groups.TryUpdateAsync(group, CancellationToken.None))
                    break;
                if (attempt == MaxWrites)
                    throw new InvalidOperationException($"Group {before.Id} kept changing while a refused change was being withdrawn.");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not withdraw what the apps refused of SCIM group {GroupId}", before.Id);
            throw ScimRefusal.Unavailable();
        }

        await RefreshRolesAsync(organization);
        return true;
    }

    // The deletion an earlier request wrote has been refused, so the group is as it was before it.
    private async Task UndeleteAsync(Organization organization, ScimGroup view)
    {
        try
        {
            for (var attempt = 1; attempt <= MaxWrites; attempt++)
            {
                if (await groups.GetAsync(view.Id, CancellationToken.None) is not { IsBeingDeleted: true } row)
                    return;
                var before = OrganizationGroupChange.Copy(view);
                before.Unconfirmed = null;
                await RestoreAsync(organization, row, before);
                row.UpdatedAt = DateTimeOffset.UtcNow;
                if (await groups.TryUpdateAsync(row, CancellationToken.None))
                    return;
            }
            throw new InvalidOperationException($"Group {view.Id} kept changing while its refused deletion was being withdrawn.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not withdraw the refused deletion of SCIM group {GroupId}", view.Id);
            throw ScimRefusal.Unavailable();
        }
    }

    private async Task<List<string>> MembersStillAsync(Organization organization, IReadOnlyList<string> userIds)
    {
        var gone = Ids(await StrangersAsync(organization, userIds, CancellationToken.None));
        return [.. userIds.Where(id => !gone.Contains(id))];
    }

    private static HashSet<string> Ids(IEnumerable<RefusedMember> refused) =>
        refused.Select(member => member.UserId).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Writes the change the apps agreed to and tells them of it. Once it has begun it is not cancelled: half of it
    /// would be left.
    /// </summary>
    /// <returns>
    /// What was written, which is less than was agreed to when somebody else did part of it first and empty when
    /// they did all of it; or null when the group has become one the apps were not asked about.
    /// </returns>
    private async Task<OrganizationGroupChange?> WriteAsync(
        Organization organization, OrganizationGroupCallbacks.Transaction transaction, OrganizationGroupChange agreed,
        Func<CancellationToken, Task<OrganizationGroupChange>> judge, IReadOnlyCollection<RefusedMember> refused)
    {
        OrganizationGroupChange? written = null;
        try
        {
            // Asking takes seconds, in which somebody may have left the organisation.
            var stands = transaction.Asked.Count == 0
                || (await StrangersAsync(organization, agreed.Added, CancellationToken.None)).Count == 0;

            var change = agreed;
            for (var attempt = 1; stands && !change.IsEmpty; attempt++)
            {
                // The same request may have been sent again before this one was answered, and got here first.
                if (change.After is { } after && after.ExternalId != change.Before?.ExternalId)
                    await RefuseTakenAsync(after, CancellationToken.None);

                written = change;
                // A group being deleted is kept until the apps have confirmed, where there are any to.
                var row = change.After ?? (transaction.Asked.Count == 0 ? null : BeingDeleted(change.Before!));
                if (row is not null)
                {
                    row.Unconfirmed = transaction.Asked.Count == 0 ? null : change.Unconfirmed();
                    if (row.Unconfirmed is { } mark)
                    {
                        mark.Owner = transaction.Id;
                        if (change.After is null)
                            (mark.Deleted, mark.ExternalId) = (true, change.Before!.ExternalId);
                    }
                }
                if (await TryWriteAsync(change, row) || await LandedAsync(row))
                {
                    await transaction.ConfirmAsync(change);
                    if (transaction.Asked.Count > 0)
                        await SettleAsync(change);
                    return change;
                }
                written = null;

                if (attempt == MaxWrites)
                    throw new InvalidOperationException($"Group {change.Group.Id} kept changing while it was being written.");
                change = (await judge(CancellationToken.None)).Without(refused);
                stands = agreed.Covers(change);
            }

            // Nothing was written under this transaction, so nothing is what the apps are told.
            await transaction.CancelAsync();
            return stands ? change : null;
        }
        catch (Exception ex)
        {
            if (written is not null)
                await PutBackAsync(organization, written, transaction.Asked.Count == 0 ? null : transaction.Id);
            await transaction.CancelAsync();
            if (written is null && ex is ScimRefusal)
                throw;

            logger.LogError(ex, "A change to SCIM group {GroupId} in organization {OrganizationId} could not be carried out",
                agreed.Group.Id, organization.Id);
            // Normally nothing to do. Another request may have worked the roles out while the change stood.
            if (written is not null)
                await RefreshRolesAsync(organization, written);
            throw ScimRefusal.Unavailable();
        }
    }

    private static ScimGroup BeingDeleted(ScimGroup before)
    {
        var row = OrganizationGroupChange.Copy(before);
        row.ExternalId = null;
        return row;
    }

    /// <summary>One write of the group, or false when it is no longer the one the change was decided on.</summary>
    /// <param name="change">The change.</param>
    /// <param name="row">What it writes, or null when it removes the row.</param>
    private async Task<bool> TryWriteAsync(OrganizationGroupChange change, ScimGroup? row)
    {
        if (change.Before is not { } before)
        {
            await groups.CreateAsync(change.Group, CancellationToken.None);
            return true;
        }

        if (row is not null)
        {
            row.UpdatedAt = DateTimeOffset.UtcNow;
            return await groups.TryUpdateAsync(row, CancellationToken.None);
        }

        // No store deletes a row only as it was read, so it is looked at once more.
        if (await groups.GetAsync(before.Id, CancellationToken.None) is not { } now || now.ConcurrencyToken != before.ConcurrencyToken)
            return false;
        await groups.DeleteAsync(before.Id, CancellationToken.None);
        return true;
    }

    // A write refused as stale may have been this one: cancelling it would leave the group changed and the apps
    // told that nothing came of it, and no request sent again would tell them otherwise.
    private async Task<bool> LandedAsync(ScimGroup? row) =>
        row is { UpdatedAt: not null }
        && await groups.GetAsync(row.Id, CancellationToken.None) is { } now && now.IsSameWriteAs(row);

    // Takes what the apps have now had confirmed off the group's mark. A failure leaves it there, which only has
    // the apps told once more: it is no reason to take back what they were told.
    private async Task SettleAsync(OrganizationGroupChange confirmed)
    {
        try
        {
            if (confirmed.After is not { } after)
            {
                // Every app has heard of the deletion, so the row has nothing left to be kept for. Nor has one that
                // a repeat of it, refused meanwhile, made a group again.
                if (await groups.GetAsync(confirmed.Group.Id, CancellationToken.None) is not null)
                    await groups.DeleteAsync(confirmed.Group.Id, CancellationToken.None);
                return;
            }

            for (var attempt = 1; attempt <= MaxWrites; attempt++)
            {
                if (await groups.GetAsync(after.Id, CancellationToken.None) is not { Unconfirmed: { } pending } group)
                    return;

                pending.AddedUserIds.RemoveAll(confirmed.Added.Contains);
                pending.RemovedUserIds.RemoveAll(confirmed.Removed.Contains);
                if (OrganizationGroupChange.SameNames(group, after))
                    pending.Renamed = false;
                if (pending is { AddedUserIds.Count: 0, RemovedUserIds.Count: 0, Renamed: false })
                    group.Unconfirmed = null;
                if (await groups.TryUpdateAsync(group, CancellationToken.None))
                    return;
            }
            throw new InvalidOperationException($"Group {after.Id} kept changing while its confirmed change was being recorded.");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record that SCIM group {GroupId} was confirmed", confirmed.Group.Id);
        }
    }

    /// <summary>
    /// Takes one change back, on the group as it is by then: what another request did to it since stays. Its own
    /// failure is logged, and the first one is what the request is answered with.
    /// </summary>
    /// <param name="organization">The organisation, whose people alone are put back.</param>
    /// <param name="change">The change as written.</param>
    /// <param name="owner">
    /// The transaction it was written under, when apps were asked. The change is taken back only while the group's
    /// mark is still that one's: otherwise it was never written, or a later request has taken it up.
    /// </param>
    private async Task PutBackAsync(Organization organization, OrganizationGroupChange change, string? owner)
    {
        var id = change.Group.Id;
        // Only what this request wrote: what it was telling the apps of for an earlier one stays, and stays marked.
        var own = new OrganizationGroupChange(change.Before, change.After);
        var (added, removed) = (own.Added.ToHashSet(StringComparer.Ordinal), own.Removed.ToHashSet(StringComparer.Ordinal));
        try
        {
            if (change.Before is not { } before)
            {
                if (owner is null || await groups.GetAsync(id, CancellationToken.None) is { Unconfirmed.Owner: var holder } && holder == owner)
                    await groups.DeleteAsync(id, CancellationToken.None);
                return;
            }

            // Somebody who has left the organisation since the change was written has left the group too.
            var back = await MembersStillAsync(organization, change.After is null ? before.MemberUserIds : own.Removed);

            for (var attempt = 1; attempt <= MaxWrites; attempt++)
            {
                if (await groups.GetAsync(id, CancellationToken.None) is not { } group)
                {
                    // Deleted: by this change, or by another request since, and then it stays so. One whose apps
                    // were asked keeps its row, so another request has finished it.
                    if (change.After is null && owner is null)
                    {
                        var again = OrganizationGroupChange.Copy(before);
                        again.MemberUserIds = back;
                        await groups.CreateAsync(again, CancellationToken.None);
                    }
                    return;
                }

                if (owner is not null && group.Unconfirmed?.Owner != owner)
                    return;

                if (change.After is null && owner is not null)
                {
                    if (before.IsBeingDeleted)
                        // Deleted before this request came: it goes back to the one that did it.
                        group.Unconfirmed!.Owner = before.Unconfirmed!.Owner;
                    else
                        await RestoreAsync(organization, group, before);
                    group.UpdatedAt = DateTimeOffset.UtcNow;
                }

                // A deletion that failed can have left the group and taken its external id, which a write restores.
                if (change.After is { } after)
                {
                    var stands = OrganizationGroupChange.Copy(group);
                    group.MemberUserIds.RemoveAll(member => added.Contains(member) || removed.Contains(member));
                    group.MemberUserIds.AddRange(back);
                    if (group.DisplayName == after.DisplayName)
                        group.DisplayName = before.DisplayName;
                    if (group.ExternalId == after.ExternalId)
                        group.ExternalId = before.ExternalId;
                    var marked = Unmark(group, before, [.. added, .. removed]);
                    if (new OrganizationGroupChange(stands, group).IsEmpty && !marked)
                        return;
                    group.UpdatedAt = DateTimeOffset.UtcNow;
                }
                if (await groups.TryUpdateAsync(group, CancellationToken.None))
                    return;
            }
            throw new InvalidOperationException($"Group {id} kept changing while a change to it was being taken back.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not put back SCIM group {GroupId} after a failed change", id);
        }
    }

    // A group being deleted is made a group again, with the external id and the mark it had. Who left the
    // organisation meanwhile has left it too.
    private async Task RestoreAsync(Organization organization, ScimGroup row, ScimGroup before)
    {
        row.MemberUserIds = await MembersStillAsync(organization, row.MemberUserIds);
        row.ExternalId = before.ExternalId;
        row.Unconfirmed = OrganizationGroupChange.Copy(before).Unconfirmed;
        // Another group may have been made under the external id meanwhile, and keeps it.
        if (row.ExternalId is { } externalId
            && await groups.FindByExternalIdAsync(row.OrganizationId!, externalId, CancellationToken.None) is { } other && other.Id != row.Id)
            row.ExternalId = null;
    }

    // Puts the mark back to what it was before the change for those the change touched. True when that altered it.
    private static bool Unmark(ScimGroup group, ScimGroup before, HashSet<string> touched)
    {
        if (group.Unconfirmed is not { } pending)
            return false;

        var earlier = before.Unconfirmed;
        var altered = pending.AddedUserIds.RemoveAll(touched.Contains) + pending.RemovedUserIds.RemoveAll(touched.Contains) > 0;
        // What was taken up from an earlier request is that one's again.
        if (pending.Owner != earlier?.Owner)
            (pending.Owner, altered) = (earlier?.Owner, true);
        pending.AddedUserIds.AddRange((earlier?.AddedUserIds ?? []).Where(touched.Contains));
        pending.RemovedUserIds.AddRange((earlier?.RemovedUserIds ?? []).Where(touched.Contains));
        if (OrganizationGroupChange.SameNames(group, before) && pending.Renamed != (earlier?.Renamed ?? false))
            (pending.Renamed, altered) = (earlier?.Renamed ?? false, true);
        if (pending is { AddedUserIds.Count: 0, RemovedUserIds.Count: 0, Renamed: false })
            group.Unconfirmed = null;
        return altered;
    }

    private async Task RefuseUnusableAsync(ScimGroup? before, ScimGroup group, CancellationToken ct)
    {
        group.MemberUserIds = [.. group.MemberUserIds.Distinct(StringComparer.Ordinal)];
        if (string.IsNullOrEmpty(group.ExternalId))
            group.ExternalId = null;

        if (string.IsNullOrWhiteSpace(group.DisplayName))
            throw ScimRefusal.Invalid("displayName is required");
        if (group.MemberUserIds.Count > options.Value.MaxScimGroupMembers)
            throw ScimRefusal.Invalid($"A group may carry at most {options.Value.MaxScimGroupMembers} members.");
        if (group.ExternalId is null || group.ExternalId == before?.ExternalId)
            return;

        if (!StorageKeySafety.IsUsableExternalId(group.ExternalId))
            throw ScimRefusal.Invalid(StorageKeySafety.ExternalIdRefusal);
        await RefuseTakenAsync(group, ct);
    }

    // Two groups under one external id would each take part of what the directory sends for it.
    private async Task RefuseTakenAsync(ScimGroup group, CancellationToken ct)
    {
        if (group.ExternalId is { } externalId
            && await groups.FindByExternalIdAsync(group.OrganizationId!, externalId, ct) is { } other && other.Id != group.Id)
            throw ScimRefusal.Taken($"Group with externalId '{externalId}' already exists");
    }

    /// <summary>
    /// Those of <paramref name="userIds"/> who are not the organisation's people. A suspended member is one: a
    /// directory suspends somebody and keeps them in their groups.
    /// </summary>
    private async Task<List<RefusedMember>> StrangersAsync(Organization organization, IReadOnlyList<string> userIds, CancellationToken ct)
    {
        var strangers = new List<RefusedMember>();
        var members = userIds.Count <= MaxLookups
            ? null
            : (await memberships.ListByOrganizationAsync(organization.Id, ct)).Select(row => row.UserId).ToHashSet(StringComparer.Ordinal);
        foreach (var id in userIds)
        {
            // An id no store could hold is nobody's, and asking for it would be an error rather than an answer.
            var known = members?.Contains(id)
                ?? (id.Length is > 0 and <= 255 && !id.Any(c => char.IsControl(c) || StorageKeySafety.IsKeyHostile(c))
                    && await memberships.GetAsync(organization.Id, id, ct) is not null);
            if (!known)
                strangers.Add(new RefusedMember(id, "not a member of this organization"));
        }
        return strangers;
    }

    private static ScimRefusal Refusal(IEnumerable<RefusedMember> refused) =>
        ScimRefusal.Invalid("These members were refused: "
            + string.Join("; ", refused.Select(member => $"'{member.UserId}' ({member.Reason})")));

    private Task RefreshRolesAsync(Organization organization, OrganizationGroupChange change) =>
        RefreshRolesAsync(organization, [.. new[] { change.Before, change.After }.OfType<ScimGroup>().Select(group => group.DisplayName)]);

    private async Task RefreshRolesAsync(Organization organization, params string[] displayNames)
    {
        try
        {
            await groupRoles.RefreshAfterGroupChangeAsync(organization.Id, displayNames, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not work out the roles the groups of organization {OrganizationId} give", organization.Id);
            throw ScimRefusal.Unavailable();
        }
    }
}
