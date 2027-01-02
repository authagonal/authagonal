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
    internal const int MaxWrites = 20;

    // Longer than any request takes to have its change confirmed: each app is given seconds.
    private static readonly TimeSpan LongestConfirm = TimeSpan.FromMinutes(5);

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
                // One this request made before and got no confirm for is finished, not refused.
                if (await UnfinishedAsync(organization, group.ExternalId, judgeCt) is { } unfinished)
                {
                    var finished = OrganizationGroupChange.Copy(unfinished);
                    (finished.DisplayName, finished.MemberUserIds) = (group.DisplayName, [.. group.MemberUserIds]);
                    return new OrganizationGroupChange(unfinished, finished);
                }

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

    // The group whose making under this external id no app was confirmed in, if there is one.
    private async Task<ScimGroup?> UnfinishedAsync(Organization organization, string? externalId, CancellationToken ct) =>
        externalId is not null
        && await groups.FindByExternalIdAsync(ScimClaims.OwnerKeyOf(organization.Id), externalId, ct) is { } held
        && await groups.GetAsync(held.Id, ct) is { IsBeingDeleted: false } group
        && group.Unconfirmed?.Changes.Any(change => change.Created) == true
            ? group
            : null;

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
            OrganizationGroupChange change;
            List<RefusedMember> refused;
            try
            {
                change = await JudgeAsync(ct);
                refused = await StrangersAsync(organization, change.Added, ct);
            }
            catch (Exception ex) when (ex is not ScimRefusal && !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "A change to a SCIM group of organization {OrganizationId} could not be judged", organization.Id);
                throw ScimRefusal.Unavailable();
            }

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
                    // Otherwise it is put to the apps on its own: refused, it is withdrawn and the request is judged
                    // again without it.
                    else if (await RefusesResumedAsync(organization, change, ct))
                        continue;
                    throw;
                }
                refused.AddRange(transaction.Refused);
                if (transaction.Refused.Count > 0)
                {
                    try
                    {
                        withdrawn = await WithdrawAsync(organization, change, Ids(transaction.Refused));
                    }
                    catch
                    {
                        // Whatever comes of the withdrawal, the apps that agreed hear that nothing came of this.
                        await transaction.CancelAsync();
                        throw;
                    }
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

    // Whether the apps refuse what an earlier request left unconfirmed, asked about without this one's own part,
    // and it has been taken back.
    private async Task<bool> RefusesResumedAsync(Organization organization, OrganizationGroupChange change, CancellationToken ct)
    {
        if (change is not { Resumed: { } resumed, Before: { } before })
            return false;

        var alone = new OrganizationGroupChange(before, OrganizationGroupChange.Copy(before), resumed);
        if (alone.IsEmpty)
            return false;

        OrganizationGroupCallbacks.Transaction probe;
        try
        {
            probe = await callbacks.AskAsync(organization.Id, alone, ct);
        }
        catch (ScimRefusal refusal) when (refusal.Status == 400)
        {
            return await WithdrawAsync(organization, alone, null);
        }

        await probe.CancelAsync();
        return probe.Refused.Count > 0 && await WithdrawAsync(organization, alone, Ids(probe.Refused));
    }

    /// <summary>
    /// Writes the group without what the apps have refused of an earlier request's unconfirmed change: a refused
    /// add out of it, a refused removal back in, a refused name the old one, a refused group gone. Only what no
    /// request still under way may yet confirm is withdrawn.
    /// </summary>
    /// <param name="organization">The organisation.</param>
    /// <param name="change">The change that was put to the apps.</param>
    /// <param name="refused">Those refused, or null when all of it was.</param>
    /// <returns>Whether there was anything to withdraw.</returns>
    private async Task<bool> WithdrawAsync(Organization organization, OrganizationGroupChange change, IReadOnlySet<string>? refused)
    {
        // A refused deletion is withdrawn alone: what was unconfirmed before it stands.
        var deletion = change.After is null;
        if (change.Before is not { Unconfirmed: not null } before || (deletion && !before.IsBeingDeleted))
            return false;
        if (!deletion && change.Resumed is null)
            return false;

        var (added, removed) = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        if (change.After is { } after && refused is not null)
        {
            added.UnionWith(change.Resumed!.AddedUserIds.Where(id => refused.Contains(id) && before.MemberUserIds.Contains(id) && after.MemberUserIds.Contains(id)));
            removed.UnionWith(change.Resumed.RemovedUserIds.Where(id => refused.Contains(id) && !before.MemberUserIds.Contains(id) && !after.MemberUserIds.Contains(id)));
            if (added.Count == 0 && removed.Count == 0)
                return false;
        }

        var withdrawn = false;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                if (await groups.GetAsync(before.Id, CancellationToken.None) is not { Unconfirmed: { } pending } group)
                    break;

                // Everything up to the last change still under way may be confirmed with it.
                var first = pending.Changes.FindLastIndex(IsUnderWay) + 1;
                var (altered, gone) = (false, false);
                if (deletion)
                {
                    // One that is only old may have been confirmed: taking it back would bring its members back.
                    while (pending.Changes.Count > first && pending.Changes[^1] is { Deleted: true, GaveUp: true })
                    {
                        await TakeBackLastAsync(organization, group);
                        altered = true;
                    }
                }
                else if (refused is null)
                {
                    altered = pending.Changes.Count > first;
                    gone = await TakeBackFromAsync(organization, group, first);
                }
                else
                {
                    var abandoned = pending.Changes.Skip(first).ToList();
                    var dropped = abandoned.SelectMany(c => c.AddedUserIds).Where(added.Contains).ToHashSet(StringComparer.Ordinal);
                    var forgotten = abandoned.SelectMany(c => c.RemovedUserIds).Where(removed.Contains).ToHashSet(StringComparer.Ordinal);
                    // Only a change given up puts somebody back: one that is only old may have been confirmed.
                    var back = abandoned.Where(c => c.GaveUp).SelectMany(c => c.RemovedUserIds).Where(forgotten.Contains).Distinct().ToList();
                    altered = dropped.Count > 0 || forgotten.Count > 0;
                    group.MemberUserIds.RemoveAll(dropped.Contains);
                    group.MemberUserIds.AddRange((await MembersStillAsync(organization, back)).Where(id => !group.MemberUserIds.Contains(id)));
                    foreach (var entry in abandoned)
                    {
                        entry.AddedUserIds.RemoveAll(dropped.Contains);
                        entry.RemovedUserIds.RemoveAll(forgotten.Contains);
                    }
                }

                if (!altered)
                    break;
                if (gone)
                {
                    await groups.DeleteAsync(group.Id, CancellationToken.None);
                    withdrawn = true;
                    break;
                }

                Prune(group);
                group.UpdatedAt = DateTimeOffset.UtcNow;
                if (await groups.TryUpdateAsync(group, CancellationToken.None))
                {
                    withdrawn = true;
                    break;
                }
                if (attempt == MaxWrites)
                    throw new InvalidOperationException($"Group {before.Id} kept changing while a refused change was being withdrawn.");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not withdraw what the apps refused of SCIM group {GroupId}", before.Id);
            throw ScimRefusal.Unavailable();
        }

        if (withdrawn)
            await RefreshRolesAsync(organization);
        return withdrawn;
    }

    // Whether the request that wrote this may still have it confirmed.
    private static bool IsUnderWay(ScimGroupUnconfirmedChange change) =>
        !change.GaveUp && change.At > DateTimeOffset.UtcNow - LongestConfirm;

    // Takes back every change from the newest down to the one at the index. True when that unmakes the group.
    private async Task<bool> TakeBackFromAsync(Organization organization, ScimGroup group, int first)
    {
        while (group.Unconfirmed is { } pending && pending.Changes.Count > first)
        {
            if (pending.Changes[^1] is { Created: true, GaveUp: true })
                return true;
            await TakeBackLastAsync(organization, group);
        }

        return false;
    }

    // Undoes the newest change of the mark on the group. What was done to the group since and confirmed stays, and
    // so does a removal not given up: it is only old, and may have been confirmed.
    private async Task TakeBackLastAsync(Organization organization, ScimGroup group)
    {
        var changes = group.Unconfirmed!.Changes;
        var entry = changes[^1];
        changes.RemoveAt(changes.Count - 1);

        if (entry.Deleted)
        {
            // Back a group again once no deletion of it is left.
            if (!changes.Any(c => c.Deleted))
            {
                group.MemberUserIds = await MembersStillAsync(organization, group.MemberUserIds);
                group.ExternalId = await FreeExternalIdAsync(group, entry.ExternalIdBefore);
            }
        }
        else
        {
            group.MemberUserIds.RemoveAll(entry.AddedUserIds.Contains);
            if (entry.GaveUp)
                group.MemberUserIds.AddRange((await MembersStillAsync(organization, entry.RemovedUserIds)).Where(id => !group.MemberUserIds.Contains(id)));
            if (entry.Renamed)
            {
                if (group.DisplayName == entry.NameAfter && entry.NameBefore is { } name)
                    group.DisplayName = name;
                // A creation that is kept had no external id before it, only the one it was made with.
                if (!entry.Created && group.ExternalId == entry.ExternalIdAfter && entry.ExternalIdBefore != entry.ExternalIdAfter)
                    group.ExternalId = await FreeExternalIdAsync(group, entry.ExternalIdBefore);
            }
        }

        if (changes.Count == 0)
            group.Unconfirmed = null;
    }

    // Another group may have been made under the external id meanwhile, and keeps it.
    private async Task<string?> FreeExternalIdAsync(ScimGroup group, string? externalId) =>
        externalId is not null
        && await groups.FindByExternalIdAsync(group.OrganizationId!, externalId, CancellationToken.None) is { } other && other.Id != group.Id
            ? null
            : externalId;

    private static bool Says(ScimGroupUnconfirmedChange c) =>
        c.Deleted || c.Renamed || c.AddedUserIds.Count > 0 || c.RemovedUserIds.Count > 0;

    // A mark with nothing left to tell is no mark.
    private static void Prune(ScimGroup group)
    {
        if (group.Unconfirmed is not { } pending)
            return;

        var first = pending.Changes.FindIndex(Says);
        if (first < 0)
            group.Unconfirmed = null;
        else
            pending.Changes.RemoveRange(0, first);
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
                    row.Unconfirmed = transaction.Asked.Count == 0 ? null : change.Unconfirmed(transaction.Id);
                }
                if (await TryWriteAsync(change, row) || await LandedAsync(row))
                {
                    await transaction.ConfirmAsync(change);
                    if (transaction.Asked.Count > 0)
                        await SettleAsync(change, transaction.Id);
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
        // Refused whole for its size, so nothing was written and there is nothing to put back. A deletion's mark
        // that does not fit falls through: it is not the request that is too large.
        catch (StoreItemTooLargeException ex) when (written is { After: { } tooLarge })
        {
            await transaction.CancelAsync();
            throw ScimRefusal.Invalid(
                $"A group of {tooLarge.MemberUserIds.Count} members is too large to store. {ex.Message}");
        }
        catch (Exception ex)
        {
            if (written is not null)
            {
                if (transaction.Asked.Count == 0)
                    await PutBackAsync(organization, written);
                else
                    await GiveUpAsync(organization, written, transaction.Id);
            }
            await transaction.CancelAsync();
            if (written is null && ex is ScimRefusal)
                throw;

            logger.LogError(ex, "A change to SCIM group {GroupId} in organization {OrganizationId} could not be carried out",
                agreed.Group.Id, organization.Id);
            // Normally nothing to do. Another request may have worked the roles out while the change stood. A change that
            // resumed others may have had their renames taken back with it, whose names this one does not hold, so then
            // every mapped name is worked out again.
            if (written is { Resumed: null })
                await RefreshRolesAsync(organization, written);
            else if (written is not null)
                await RefreshRolesAsync(organization);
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

    // Takes what the apps have now had confirmed off the group's mark. A failure leaves it there, not given up, which
    // has the apps told once more. Should they refuse that after LongestConfirm, whoever it added can be taken out
    // and a name it gave put back, but nobody it removed returns, and a group it made or deleted stays made or deleted.
    private async Task SettleAsync(OrganizationGroupChange confirmed, string transaction)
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

            var told = confirmed.Added.Concat(confirmed.Removed).ToHashSet(StringComparer.Ordinal);
            for (var attempt = 1; attempt <= MaxWrites; attempt++)
            {
                if (await groups.GetAsync(after.Id, CancellationToken.None) is not { Unconfirmed: { } pending } group)
                    return;

                // What this transaction told of is its own change and those before it, not one written since.
                var own = pending.Changes.FindIndex(c => c.Transaction == transaction);
                if (own < 0)
                    return;
                foreach (var entry in pending.Changes.Take(own + 1))
                {
                    entry.AddedUserIds.RemoveAll(told.Contains);
                    entry.RemovedUserIds.RemoveAll(told.Contains);
                    (entry.Renamed, entry.Created) = (false, false);
                }

                // This one is confirmed, so with nothing left to tell it protects nothing, and left on the mark it
                // would count as under way (IsUnderWay) and keep an older, abandoned change from being withdrawn.
                if (!Says(pending.Changes[own]))
                    pending.Changes.RemoveAt(own);
                Prune(group);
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
    /// Says in the group's mark that a transaction will not be confirmed, and takes back every change that no
    /// request still under way may yet confirm: its own, unless a later one has taken it up, and then whichever
    /// earlier ones were given up. Its own failure is logged, and the first one is what the request is answered with.
    /// </summary>
    private async Task GiveUpAsync(Organization organization, OrganizationGroupChange change, string transaction)
    {
        var id = change.Group.Id;
        try
        {
            for (var attempt = 1; attempt <= MaxWrites; attempt++)
            {
                // A write that never landed, or one a later request has had confirmed since, has no entry.
                if (await groups.GetAsync(id, CancellationToken.None) is not { Unconfirmed: { } pending } group
                    || pending.Changes.Find(c => c.Transaction == transaction) is not { } own)
                    return;

                own.GaveUp = true;
                var first = pending.Changes.FindLastIndex(c => !c.GaveUp) + 1;
                if (await TakeBackFromAsync(organization, group, first))
                {
                    await groups.DeleteAsync(id, CancellationToken.None);
                    return;
                }

                Prune(group);
                group.UpdatedAt = DateTimeOffset.UtcNow;
                if (await groups.TryUpdateAsync(group, CancellationToken.None))
                    return;
            }
            throw new InvalidOperationException($"Group {id} kept changing while a change to it was being taken back.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not put back SCIM group {GroupId} after a failed change", id);
            await RecordGivenUpAsync(id, transaction);
        }
    }

    // Where the change could not be taken back, that it is given up is still worth recording, so that a refusal of
    // it sent again can take it back.
    private async Task RecordGivenUpAsync(string groupId, string transaction)
    {
        try
        {
            if (await groups.GetAsync(groupId, CancellationToken.None) is { Unconfirmed: { } pending } group
                && pending.Changes.Find(c => c.Transaction == transaction) is { } own)
            {
                own.GaveUp = true;
                await groups.TryUpdateAsync(group, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not record that a change to SCIM group {GroupId} was given up", groupId);
        }
    }

    /// <summary>
    /// Takes one change back where no app was asked, and only off a row that still shows this request's own write:
    /// one that never landed, or that another request has written over, is left alone.
    /// </summary>
    private async Task PutBackAsync(Organization organization, OrganizationGroupChange change)
    {
        var id = change.Group.Id;
        try
        {
            if (change.Before is not { } before)
            {
                if (await groups.GetAsync(id, CancellationToken.None) is { } made && made.IsSameWriteAs(change.Group))
                    await groups.DeleteAsync(id, CancellationToken.None);
                return;
            }

            if (change.After is { } after && after.WriteId == before.WriteId)
                return;

            // Somebody who has left the organisation since the change was written has left the group too.
            var back = await MembersStillAsync(organization, before.MemberUserIds);
            var current = await groups.GetAsync(id, CancellationToken.None);
            var again = OrganizationGroupChange.Copy(before);
            again.MemberUserIds = back;
            again.ExternalId = await FreeExternalIdAsync(again, again.ExternalId);
            again.UpdatedAt = DateTimeOffset.UtcNow;

            // A deletion that failed can have left the group and taken its external id, which a write restores. A row
            // that is gone stays gone: nothing tells this request's own delete from another's that was answered as
            // done. So the write is conditional, for a delete that lands after this read.
            if (current is null
                || !(change.After is { } wrote ? current.IsSameWriteAs(wrote) : current.WriteId == before.WriteId))
                return;
            again.ConcurrencyToken = current.ConcurrencyToken;
            await groups.TryUpdateAsync(again, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not put back SCIM group {GroupId} after a failed change", id);
        }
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
            : (await memberships.ListByOrganizationAsync(organization.Id, ct))
                .Where(row => row.Status != MembershipStatus.Removed)
                .Select(row => row.UserId).ToHashSet(StringComparer.Ordinal);
        foreach (var id in userIds)
        {
            // An id no store could hold is nobody's, and asking for it would be an error rather than an answer.
            var known = members?.Contains(id)
                ?? (id.Length is > 0 and <= 255 && !id.Any(c => char.IsControl(c) || StorageKeySafety.IsKeyHostile(c))
                    && await memberships.GetAsync(organization.Id, id, ct) is { Status: not MembershipStatus.Removed });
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
