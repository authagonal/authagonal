using System.Globalization;
using System.Security.Cryptography;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol.Services;
using Authagonal.Server.Services.OrganizationEvents;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Authagonal.Server.Services.Scim;

/// <summary>What a write asks for: the verb decides what an attribute left out means.</summary>
internal enum OrganizationScimVerb
{
    /// <summary>POST: the person comes under the directory's management.</summary>
    Create,

    /// <summary>PUT: a name, language or external id left out is cleared.</summary>
    Replace,

    /// <summary>PATCH: what is left out stays.</summary>
    Patch,

    /// <summary>DELETE.</summary>
    Delete,
}

/// <summary>
/// One organisation-scoped write to one person: what was asked, the rows it was decided on, and, once done, the
/// rows as they are.
/// </summary>
internal sealed class OrganizationScimWrite
{
    internal required Organization Organization { get; init; }

    internal required OrganizationScimVerb Verb { get; init; }

    internal required OrganizationScimUserRequest Request { get; init; }

    /// <summary>Whether the credential's own domain bound lets it give a person this address.</summary>
    internal Func<string, bool> MayUseAddress { get; init; } = _ => true;

    /// <summary>
    /// Whether the request gives, as userName, an address the account was not moved to, where the userName until now
    /// was the account's address. The link then keeps the earlier userName and remembers this one: the answer says
    /// what is stored, and the same request still moves the address once it may.
    /// </summary>
    internal bool KeepsUserName { get; set; }

    /// <summary>
    /// Whether that userName is another account's address: it is that person's, so it is not remembered for this one.
    /// </summary>
    internal bool UserNameIsAnothers { get; set; }

    /// <summary>The account; for one being made, the row to create.</summary>
    internal required AuthUser Account { get; set; }

    /// <summary>The membership of <see cref="Organization"/>; null while the person is not a member.</summary>
    internal OrganizationMembership? Membership { get; set; }

    /// <summary>Whether this write makes the account.</summary>
    internal bool Makes { get; init; }

    /// <summary>
    /// Whether the account is one an earlier POST of this organisation's made and never finished with, which this
    /// write takes up.
    /// </summary>
    internal bool Resumes { get; init; }

    /// <summary>
    /// Whether the removed row this write replaces says that this organisation's directory made the account.
    /// </summary>
    internal bool MadeBefore { get; set; }

    /// <summary>
    /// Whether this is an update of somebody who is no member yet and whom it may not take in: a POST's checks
    /// refuse their address or a name of theirs. One it turns off is kept as never admitted, so that no later
    /// request takes them for a member.
    /// </summary>
    internal bool NotAdmissible { get; init; }

    /// <summary>
    /// Whether the host is still to be told of the account as a new one: this write made it or took it up, and no
    /// other request has said so since.
    /// </summary>
    internal bool Created { get; set; }

    /// <summary>Whether this is a POST for somebody who was no member when it was judged.</summary>
    internal bool Joins { get; set; }

    /// <summary>
    /// What the write makes of <c>active</c>, or null where it leaves it as it is. A POST that adds somebody and
    /// says nothing about it means true: the person takes a seat, and one who then could not sign in would hold it
    /// for nothing. One who was turned off before they were ever let in stays off.
    /// </summary>
    internal bool? Active => Request.Active ?? (Joins && !KeptOff ? true : null);

    /// <summary>
    /// Whether this is a POST that says nothing about <c>active</c>, for somebody a directory turned off while it
    /// could not have taken them in.
    /// </summary>
    internal bool KeptOff => Verb == OrganizationScimVerb.Create && Request.Active is null
        && Membership is { NeverAdmitted: true, Scim.TurnedOff: true };

    /// <summary>Whether an account that already existed was written, and the change stands.</summary>
    internal bool AccountChanged { get; set; }

    /// <summary>
    /// Whether this write made the membership, or may have: one that failed can still have landed. False where
    /// another request made it first.
    /// </summary>
    internal bool MadeMembership { get; set; }

    /// <summary>
    /// The membership row this write last tried to store, which it may or may not have: the only one it may put
    /// back or remove.
    /// </summary>
    internal OrganizationMembership? Written { get; set; }

    /// <summary>Whether this write removed the account's earlier sign-in methods, which nothing puts back.</summary>
    internal bool RemovedSignInMethods { get; set; }

    /// <summary>Whether this write put the unfinished-admission mark on the account.</summary>
    internal bool MarkedAdmission { get; set; }

    /// <summary>Puts back, on a fresh copy of the account, each thing this write changed on it.</summary>
    internal List<Action<AuthUser>> Undo { get; } = [];
}

/// <summary>
/// Writes an organisation's people for its directory: what of a request may reach the account, in which order the
/// account and the membership are written, and the one point where a person is let in.
/// </summary>
/// <remarks>
/// <para>
/// An account belongs to a person and may be a member of several organisations; a membership belongs to one. The
/// membership is this organisation's to write. The account is not, except where the organisation has shown the
/// person is its own (<see cref="ManagesAsync"/>, <see cref="MayWriteProfileAsync"/>), and a request that
/// reaches too far is applied without the part that does, never refused for it: a directory sends a name beside
/// a deactivation, and refusing one would lose the other.
/// </para>
/// <para>
/// The account is written before the membership. No store writes both at once, so a request can fail between the
/// two; the directory then sends it again, and every step here does nothing when it is already done. A write that
/// lets somebody in is put back instead, because the apps are then told that the person is not coming.
/// </para>
/// </remarks>
internal sealed class OrganizationScimWriter(
    IUserStore users,
    IOrganizationMembershipStore memberships,
    SignInRuleService signInRules,
    IProvisioningOrchestrator provisioning,
    IGrantStore grants,
    IMfaStore factors,
    IConfiguration configuration,
    IOptions<ScimOptions> options,
    IOrganizationStore organizations,
    ILogger<OrganizationScimWriter> logger,
    IRevokedTokenStore? revokedTokens = null,
    IUserProvisionStore? provisions = null,
    IScimGroupStore? groups = null,
    OrganizationGroupRoles? groupRoles = null)
{
    // A stale write is refused by the store and decided again on the row as it then is. Three is two more than
    // a directory's own traffic needs.
    private const int MaxAttempts = 3;

    private const int RetryAfterSeconds = 30;

    // A Try has a minute unless its app says otherwise, so a request that made an account is seldom still asking
    // the apps about it this long after. One that is finds the account gone before it writes a membership.
    private static readonly TimeSpan MakingAtMost = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The custom attribute naming the organisation whose POST made the account, there until that person is its
    /// member. A create the process did not live to finish or take back leaves it, and the same POST sent again
    /// takes the account up by it. It makes nobody a member and signs nobody in as the organisation's.
    /// </summary>
    internal const string PendingCreateAttribute = OwnMarks.Record + "scim_pending_organization";

    // Followed by the organisation's id, on the account of somebody it is letting in: there from before the first
    // write of an admission until the last has succeeded. While it is, a request that turns them on asks the apps,
    // whatever the rows say: a failed admission that could not be put back leaves rows that say they are in.
    private const string PendingAdmissionPrefix = OwnMarks.Record + "scim_pending_admission:";

    private static string PendingAdmissionAttribute(OrganizationScimWrite write) => PendingAdmissionPrefix + write.Organization.Id;

    /// <summary>
    /// Whether <paramref name="row"/> is a linked member whose admission was never finished: one that failed and
    /// could not be put back, so that the rows say they are in and the apps were told they are not. The same POST
    /// sent again takes it up and asks them.
    /// </summary>
    internal static bool IsUnfinishedAdmission(Organization organization, AuthUser account, OrganizationMembership? row) =>
        row is { Status: MembershipStatus.Active, Scim: not null }
        && account.CustomAttributes.ContainsKey(PendingAdmissionPrefix + organization.Id);

    /// <summary>
    /// Whether the person is already a member <paramref name="organization"/> has admitted: active or suspended,
    /// by an admission that was finished, or one an administrator has since made active
    /// (<see cref="MarkAdmittedByAdministrator"/>). Adding them to the directory's list then admits nobody.
    /// </summary>
    internal static bool IsAdmittedMember(Organization organization, AuthUser? account, OrganizationMembership? row) =>
        account is not null
        && row is { NeverAdmitted: false, Status: MembershipStatus.Active or MembershipStatus.Suspended }
        && (!account.CustomAttributes.TryGetValue(PendingAdmissionPrefix + organization.Id, out var mark)
            || mark == AdmittedByAdministrator(row));

    /// <summary>
    /// Says on the mark of a directory's unfinished add that an administrator has since made the person an active
    /// member on <paramref name="row"/>, so that for as long as that row is theirs they count as let in
    /// (<see cref="IsAdmittedMember"/>). The mark stays: the directory turning them on again, or sending the create
    /// again, still takes the add up and asks the apps; where they were not removed in between, it announces an account
    /// the add made. Where the directory turns them off first, turning them back on asks the
    /// apps and announces nobody.
    /// </summary>
    internal static bool MarkAdmittedByAdministrator(AuthUser account, OrganizationMembership row)
    {
        var mark = PendingAdmissionPrefix + row.OrganizationId;
        var word = AdmittedByAdministrator(row);
        if (!account.CustomAttributes.TryGetValue(mark, out var held) || held == word)
            return false;
        account.CustomAttributes[mark] = word;
        return true;
    }

    // Names the row, so that it says nothing of one written after that row is removed.
    private static string AdmittedByAdministrator(OrganizationMembership row) =>
        "administrator:" + row.CreatedAt.UtcTicks.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether <paramref name="account"/> was left by an unfinished create of <paramref name="organizationId"/>'s,
    /// and nobody has made it theirs since.
    /// </summary>
    internal async Task<bool> IsUnfinishedCreateAsync(string organizationId, AuthUser account, CancellationToken ct) =>
        account.CustomAttributes.GetValueOrDefault(PendingCreateAttribute) == organizationId
        && account is { PasswordHash: null, LastLoginAt: null, ScimDeletedAt: null }
        && (await memberships.ListByUserAsync(account.Id, ct))
            .All(m => m.Status == MembershipStatus.Removed || (m.OrganizationId == organizationId && m.NeverAdmitted))
        // Federated and social sign-ins record neither of the two above.
        && (await users.GetLoginsAsync(account.Id, ct)).Count == 0;

    /// <summary>
    /// Whether <paramref name="organization"/> holds <paramref name="email"/>'s domain: its verified domain is
    /// the longest match, so a longer one another organisation verified under it is not this one's.
    /// </summary>
    internal async Task<bool> HoldsDomainAsync(Organization organization, string? email, CancellationToken ct) =>
        await signInRules.DomainHolderAsync(email, ct) == organization.Id;

    /// <summary>
    /// Whether <paramref name="organization"/> may take somebody in, or vouch for them, by <paramref name="email"/>:
    /// it holds the domain (<see cref="HoldsDomainAsync"/>) and its claim has not lapsed. Managing the people it
    /// already has asks only whether it holds the domain.
    /// </summary>
    internal async Task<bool> AdmitsAddressAsync(Organization organization, string? email, CancellationToken ct) =>
        await signInRules.AdmittingDomainHolderAsync(email, ct) == organization.Id;

    /// <summary>
    /// Whether <paramref name="email"/> is in a domain another organisation holds. An address nobody holds is not.
    /// </summary>
    internal async Task<bool> IsAnothersAddressAsync(Organization organization, string? email, CancellationToken ct) =>
        await signInRules.DomainHolderAsync(email, ct) is { } holder && holder != organization.Id;

    /// <summary>
    /// Whether the organisation manages the person's account, and so closes and opens it: the account's address
    /// is in its domain; or it is in nobody else's, and the account was made for this organisation. Where the claim
    /// on the domain has lapsed, the domain alone does not reach an account with an invitation to the organisation
    /// that nobody has accepted: it may be the domain's new holder's.
    /// </summary>
    private async Task<bool> ManagesAsync(
        OrganizationScimWrite write, AuthUser account, bool madeByDirectory, CancellationToken ct)
    {
        var organization = write.Organization;
        var madeForIt = madeByDirectory || account.OrganizationId == organization.Id;
        if (await signInRules.DomainHolderAsync(account.Email, ct) is not { } holder)
            return madeForIt;

        return holder == organization.Id
            && (madeForIt
                || OpenInvitations.Since(account, write.Membership, organization.Id) is null
                || await AdmitsAddressAsync(organization, account.Email, ct));
    }

    /// <summary>
    /// Whether the organisation may write the person's name, language and address: the address, and the new one
    /// if there is one, are in its domain; or its directory made the account, neither address is in another
    /// organisation's domain, and no other organisation has the person. An address is moved on the domain alone
    /// only while the claim on the present address's domain has not lapsed. In no case is the address moved of
    /// somebody with an open invitation (<see cref="OpenInvitations"/>): nobody has shown that the account is theirs,
    /// and moving its address hands it to whoever reads the new one.
    /// </summary>
    private async Task<bool> MayWriteProfileAsync(
        OrganizationScimWrite write, AuthUser account, string? newEmail, CancellationToken ct)
    {
        if (newEmail is not null && await OpenInvitations.AnyAsync(memberships, organizations, users, account, write.Membership, ct))
            return false;

        // Taking up an unfinished create, it is the directory's account before there is a link to say so.
        var madeByDirectory = write.Resumes || WasMadeHere(write, account);
        if (await HoldsDomainAsync(write.Organization, account.Email, ct)
            && (newEmail is null || await HoldsDomainAsync(write.Organization, newEmail, ct)))
            return newEmail is null || madeByDirectory
                || await AdmitsAddressAsync(write.Organization, account.Email, ct);

        return madeByDirectory
            && !await IsAnothersAddressAsync(write.Organization, account.Email, ct)
            && !await IsAnothersAddressAsync(write.Organization, newEmail, ct)
            && (await memberships.ListByUserAsync(account.Id, ct))
                .All(m => m.OrganizationId == write.Organization.Id || m.Status == MembershipStatus.Removed);
    }

    /// <summary>
    /// The one way a write that adds a person or changes one is carried out. Where it lets somebody in, the host's
    /// apps are asked first and nothing is written until they have all agreed; the account of somebody new is made
    /// before, because the apps are asked about it by id, and removed again if anything after it fails.
    /// </summary>
    /// <exception cref="ScimRefusal">
    /// The write is refused: by an app, in its own words; or by the rows as they are now; or, for any other reason
    /// somebody could not be let in, to be sent again.
    /// </exception>
    internal async Task SaveAsync(OrganizationScimWrite write, CancellationToken ct)
    {
        write.Joins = write.Verb == OrganizationScimVerb.Create
            && (write.Membership is null or { NeverAdmitted: true }
                || IsUnfinishedAdmission(write.Organization, write.Account, write.Membership));
        // A removed row is no membership, and still says who made the account.
        if (write is { Verb: OrganizationScimVerb.Create, Membership: null, Makes: false })
            write.MadeBefore = (await memberships.GetAsync(write.Organization.Id, write.Account.Id, ct))?.Scim
                is { CreatedAccount: true };
        var letsIn = await LetsInAsync(write, ct);
        if (letsIn && write.Verb != OrganizationScimVerb.Create)
            await RefuseBeforeAskingAsync(write, ct);

        try
        {
            if (write.Makes)
            {
                // Marked from the start, so that a create whose roll back fails too is known by it.
                if (letsIn)
                    OwnMarks.TryAdd(write.Account, PendingAdmissionAttribute(write), "true", logger);
                await MakeAccountAsync(write, ct);
            }
            if (letsIn)
                await provisioning.ProvisionOrganizationMemberAsync(
                    write.Account, write.Organization.Id, commitCt => CommitAsync(write, admitted: true, commitCt), ct);
            else
                await CommitAsync(write, admitted: false, ct);
            if (write.Makes || write.Resumes)
                write.Created = await ClearMarkAsync(write.Account, PendingCreateAttribute);
            if (letsIn)
                await ClearMarkAsync(write.Account, PendingAdmissionAttribute(write));
        }
        catch (Exception ex) when (write.Makes || letsIn)
        {
            // A create taken up and refused leaves as little as one refused at once, unless the request that made
            // the account may still be at work on it.
            var removes = write.Makes
                || (write.Resumes && ex is ProvisioningException { Refused: true }
                    && DateTimeOffset.UtcNow - write.Account.CreatedAt > MakingAtMost);
            var undone = !removes || await RollBackAsync(write);
            if (!letsIn || (undone && ex is ScimRefusal))
                throw;

            if (undone && ex is ProvisioningException { Refused: true } refused)
            {
                logger.LogWarning(ex, "Provisioning app {AppId} refused SCIM user {UserId} in organization {OrganizationId}",
                    refused.AppId, write.Account.Id, write.Organization.Id);
                throw ScimRefusal.Invalid(string.IsNullOrWhiteSpace(refused.Reason) ? "The user was refused." : refused.Reason);
            }

            // What went wrong is for the host to read: it can name an app, its address or what it answered.
            logger.LogError(ex, "SCIM user {UserId} could not be let into organization {OrganizationId}",
                write.Account.Id, write.Organization.Id);
            throw ScimRefusal.Unavailable();
        }
    }

    /// <returns>Whether this put it there: false where an earlier request had, and never finished.</returns>
    private async Task<bool> MarkAdmissionAsync(OrganizationScimWrite write, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (await users.GetAsync(write.Account.Id, ct) is not { } account
                || account.CustomAttributes.ContainsKey(PendingAdmissionAttribute(write))
                || !OwnMarks.TryAdd(account, PendingAdmissionAttribute(write), "true", logger))
                return false;
            account.UpdatedAt = DateTimeOffset.UtcNow;
            try
            {
                await users.UpdateAsync(account, ct);
                return true;
            }
            catch (InvalidOperationException) when (attempt < MaxAttempts)
            {
                // Written by somebody else since it was read.
            }
        }
    }

    /// <summary>
    /// Takes one of this server's marks off the account. Its failure is logged and fails nothing: what the mark was
    /// for is done.
    /// </summary>
    /// <returns>False where it was gone already, another request having finished the write.</returns>
    private async Task<bool> ClearMarkAsync(AuthUser written, string mark)
    {
        written.CustomAttributes.Remove(mark);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                if (await users.GetAsync(written.Id, CancellationToken.None) is not { } account
                    || !account.CustomAttributes.Remove(mark))
                    return false;
                account.UpdatedAt = DateTimeOffset.UtcNow;
                try
                {
                    await users.UpdateAsync(account, CancellationToken.None);
                    return true;
                }
                catch (InvalidOperationException) when (attempt < MaxAttempts)
                {
                    // Written by somebody else since it was read.
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not take the mark {Mark} off account {UserId}", mark, written.Id);
            return true;
        }
    }

    /// <summary>
    /// Follows a write that saved a membership it had read: a group may have given or taken a role in between. To
    /// be called once the write is done and recorded, and also when there was nothing to change, so that the same
    /// request sent again gets here.
    /// </summary>
    internal Task RefreshGroupRolesAsync(OrganizationScimWrite write) =>
        // A row this write made was not read before it, and a POST for it sent again is answered by the other method.
        write.MadeMembership
            ? Task.CompletedTask
            : RefreshGroupRolesAsync(write.Organization.Id, write.Account.Id);

    /// <summary>The same for a member by id.</summary>
    /// <exception cref="ScimRefusal">
    /// The roles could not be worked out. What was written stays, admission and all: only the request is to be sent
    /// again.
    /// </exception>
    internal async Task RefreshGroupRolesAsync(string organizationId, string userId)
    {
        if (groupRoles is null)
            return;
        try
        {
            await groupRoles.RefreshMemberAsync(organizationId, userId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check the group roles of {UserId} in organization {OrganizationId} after a SCIM write",
                userId, organizationId);
            throw ScimRefusal.Unavailable(RetryAfterSeconds);
        }
    }

    /// <summary>
    /// Writes the row listed by user again where it is not the member's row, for the POST that is refused because an
    /// earlier one linked them: that one may have got no further.
    /// </summary>
    /// <exception cref="ScimRefusal">It could not be done: the request is to be sent again.</exception>
    internal async Task RepairListedRowAsync(string organizationId, string userId)
    {
        try
        {
            // A row changed since it was read here is left to the request that changed it.
            if (await memberships.GetAsync(organizationId, userId, CancellationToken.None) is { } row)
                await ListAsStoredAsync(row, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check the listed membership of {UserId} in organization {OrganizationId} after a SCIM write",
                userId, organizationId);
            throw ScimRefusal.Unavailable(RetryAfterSeconds);
        }
    }

    // The row listed by user is written after the row itself, so a write can store one and not the other. False
    // where it was to be written again and the row has changed since it was read.
    private async Task<bool> ListAsStoredAsync(OrganizationMembership row, CancellationToken ct) =>
        (await memberships.ListByUserAsync(row.UserId, ct)).Any(row.IsSameRowAs)
        || await memberships.ReplaceIfUnchangedAsync(row, row, ct);

    /// <summary>
    /// Takes the person out of the organisation: closes the account where the host has that on and the
    /// organisation manages it, then empties their places in its groups, then removes the membership with its
    /// link. The account is never deleted. The membership goes last because it is what a repeated DELETE is
    /// allowed by. Where something would still put the person in without it, a
    /// <see cref="MembershipStatus.Removed"/> row takes its place.
    /// </summary>
    internal async Task RemoveAsync(OrganizationScimWrite write, CancellationToken ct)
    {
        await SaveAccountAsync(write, admitted: false, ct);

        var organizationId = write.Organization.Id;
        // Left by a finish that could not take it off: it must not outlive the membership it was for.
        if (write.Account.CustomAttributes.ContainsKey(PendingCreateAttribute))
            await ClearMarkAsync(write.Account, PendingCreateAttribute);
        if (write.Account.CustomAttributes.ContainsKey(PendingAdmissionAttribute(write)))
            await ClearMarkAsync(write.Account, PendingAdmissionAttribute(write));
        if (groups is not null)
            await AccountArtefactPurge.RemoveFromGroupsAsync(
                write.Account.Id, groups, ScimClaims.OwnerKeyOf(organizationId), ct);
        // Before the row goes: it is what says an invitation was never accepted, and that the directory made the
        // account, which creating them again keeps.
        if ((await memberships.GetAsync(organizationId, write.Account.Id, ct) ?? write.Membership) is { } going)
        {
            await OpenInvitations.RememberAsync(users, going, logger, ct);
            if (going.Scim is { CreatedAccount: true })
                await OrganizationOperations.RememberDirectoryMadeAsync(
                    users, organizationId, write.Account.Id, logger, ct);
        }
        // The account's tag goes with the row, or it would go on naming the organisation by itself. It stays on an
        // address outside the organisation's domains, where it is what says the account was made for it: there a
        // removed row outranks it. In the domains, the next sign-in that named an organisation with auto-membership
        // on would take the person straight back in, so a removed row is left there too.
        if (await HoldsDomainAsync(write.Organization, write.Account.Email, ct))
        {
            if (write.Organization.AllowAutoMembership)
            {
                await OrganizationOperations.ClearTagAsync(
                    organizations, users, memberships, organizationId, write.Account.Id, logger, ct);
                await MarkRemovedAsync(write, ct);
                // An add or a change of the member may have run between the two, and put the tag back.
                await OrganizationOperations.SettleRemovedRowAsync(
                    organizations, users, memberships, organizationId, write.Account.Id, logger);
            }
            else
            {
                await OrganizationOperations.DeleteMembershipAsync(
                    organizations, users, memberships, organizationId, write.Account.Id, logger, ct);
            }
        }
        else if (write.Account.OrganizationId is { } tag
            && await OrganizationOperations.TagNamesAsync(organizations, tag, organizationId, write.Organization, ct))
        {
            await MarkRemovedAsync(write, ct);
        }
        else
        {
            await OrganizationOperations.DeleteMembershipAsync(
                organizations, users, memberships, organizationId, write.Account.Id, logger, ct);
        }

        if (groups is null)
            return;

        // Again, for a group they were put in between the two, by somebody who still saw a member. Not on the
        // caller's token, and its failure does not fail the removal: the membership is gone, so none can be repeated.
        try
        {
            await AccountArtefactPurge.RemoveFromGroupsAsync(
                write.Account.Id, groups, ScimClaims.OwnerKeyOf(organizationId), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check the groups of {UserId} after their removal from organization {OrganizationId}",
                write.Account.Id, organizationId);
        }
    }

    // The removed row has a record only where the directory had linked the person, which a create that adds them
    // again asks, and it keeps whether the directory made the account.
    private async Task MarkRemovedAsync(OrganizationScimWrite write, CancellationToken ct)
    {
        var (organizationId, userId) = (write.Organization.Id, write.Account.Id);
        // Written only over the row as read: one changed meanwhile is read again, and one removed stays gone.
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (await memberships.GetAsync(organizationId, userId, ct) is not { } row)
            {
                // Whatever the other removal, or an earlier DELETE, left listed by user goes too.
                await OrganizationOperations.DeleteMembershipAsync(
                    organizations, users, memberships, organizationId, userId, logger, ct);
                return;
            }

            // A DELETE sent again can find the removed row the first one wrote: its record is carried on as it is.
            var linked = row.Status == MembershipStatus.Removed ? row.Scim is not null : row.Scim is { Unlinked: false };
            var removed = new OrganizationMembership
            {
                OrganizationId = organizationId,
                UserId = userId,
                Status = MembershipStatus.Removed,
                Scim = linked ? new OrganizationMembershipScim { Unlinked = true, CreatedAccount = row.Scim!.CreatedAccount } : null,
                InvitedByUserId = row.InvitedByUserId,
                InvitedAt = row.InvitedAt,
                JoinedAt = row.JoinedAt,
                CreatedAt = row.CreatedAt,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            OpenInvitations.KeepOpen(removed, row);
            if (await memberships.ReplaceIfUnchangedAsync(row, removed, ct))
                return;
        }

        throw ScimRefusal.Unavailable();
    }

    // A create that links an account whose address was never confirmed, where nothing says this organisation's
    // directory linked it before: whoever could sign in to it until now was never shown to hold the address.
    // `stored` is the row as it is, a removed one included, which is where a deleted person's earlier link shows.
    private static bool LinksAnUnconfirmedAccount(OrganizationScimWrite write, OrganizationMembership? stored) =>
        write is { Verb: OrganizationScimVerb.Create, Makes: false, Resumes: false, Account.EmailConfirmed: false }
        && !FederatedAdoptionReset.IsSpared(write.Account, write.Organization.Id)
        && !write.Account.CustomAttributes.ContainsKey(OrganizationOperations.DirectoryHadAttribute + write.Organization.Id)
        && stored is not ({ Scim.Unlinked: false } or { Status: MembershipStatus.Removed, Scim: not null });

    // Before the link is written and never after, so that there is no moment with a link and the old methods. A
    // failure throws with nothing linked, and the create sent again runs it again.
    private async Task RemoveEarlierSignInMethodsAsync(
        OrganizationScimWrite write, OrganizationMembership? stored, CancellationToken ct)
    {
        write.Account = await FederatedAdoptionReset.AdoptAsync(
            // Trusted for the address only where the organisation may still vouch for it: a lapsed claim does not.
            write.Account, await AdmitsAddressAsync(write.Organization, write.Account.Email, ct), write.Organization.Id,
            users, factors, grants, revokedTokens, logger, provesAddress: false,
            // An invitation is accepted with the link mailed to the address, which stays good.
            keepMailedPasswordLinks: stored?.Status == MembershipStatus.Invited, ct);
        write.RemovedSignInMethods = write.AccountChanged = true;
    }

    // An active membership that was not one, or a closed account opened.
    private async Task<bool> LetsInAsync(OrganizationScimWrite write, CancellationToken ct) =>
        write.Active is true
        && (write.Membership?.Status != MembershipStatus.Active
            || write.Account.CustomAttributes.ContainsKey(PendingAdmissionAttribute(write))
            || (!write.Account.IsActive && await TurnsAccountAsync(write, write.Account, ct)));

    /// <summary>Whether this write's <c>active</c> is also the account's: the host has that on, and the organisation manages it.</summary>
    private async Task<bool> TurnsAccountAsync(OrganizationScimWrite write, AuthUser account, CancellationToken ct) =>
        options.Value.DeactivateAccounts
        && write.Active is not null
        && await ManagesAsync(write, account, write.Makes || write.Resumes || WasMadeHere(write, account), ct);

    // Whether this organisation's directory made the account, by the member's link or by what a removal left of it.
    private static bool WasMadeHere(OrganizationScimWrite write, AuthUser account) =>
        write.Membership?.Scim is { CreatedAccount: true }
        || write.MadeBefore
        || account.CustomAttributes.ContainsKey(OrganizationOperations.DirectoryMadeAttribute + write.Organization.Id);

    private async Task MakeAccountAsync(OrganizationScimWrite write, CancellationToken ct)
    {
        var account = write.Account;
        if (await TurnsAccountAsync(write, account, ct))
            Turn(account, write.Active is true, write.Undo);

        try
        {
            await users.CreateAsync(account, ct);
        }
        catch (InvalidOperationException)
        {
            // The store refuses a second account for one address. If there is one by now, somebody made it since
            // this request looked, most likely this directory asking twice.
            if (await users.FindByEmailAsync(account.Email, ct) is not { } other || other.Id == account.Id)
                throw;
            throw ScimRefusal.Taken("A user with this email address already exists");
        }
    }

    // An address the request may not have is found out on a copy of the account, and not by the write once the apps
    // have made room for somebody who then does not come.
    private async Task RefuseBeforeAskingAsync(OrganizationScimWrite write, CancellationToken ct)
    {
        if (await users.GetAsync(write.Account.Id, ct) is { } copy)
            await EditProfileAsync(write, copy, ct);
        write.Undo.Clear();
    }

    // Throws while the row is still there, so that its account is kept. Nobody was let in, so it is left suspended,
    // and without the directory's link: the same POST sent again then takes it up and asks the apps.
    private async Task RemoveMadeMembershipAsync(string organizationId, string userId)
    {
        try
        {
            await memberships.DeleteAsync(organizationId, userId, CancellationToken.None);
        }
        catch (Exception)
        {
            // A delete can land and still fail.
            if (await memberships.GetAsync(organizationId, userId, CancellationToken.None) is not { } row)
                return;
            (row.Status, row.Scim, row.UpdatedAt) = (MembershipStatus.Suspended, null, DateTimeOffset.UtcNow);
            row.NeverAdmitted = true;
            await memberships.UpsertAsync(row, CancellationToken.None);
            throw;
        }
    }

    // Whether the row is still the one this write stored. Group roles are written apart from it, at any moment,
    // and writing them moves the row's time. With the same group roles the time still tells this write from a
    // second request's identical one.
    private static bool IsAsWritten(OrganizationMembership row, OrganizationMembership written)
    {
        var expected = OrganizationEventDiff.Clone(written)!;
        if (!row.GroupRoles.SequenceEqual(written.GroupRoles, StringComparer.Ordinal))
            (expected.GroupRoles, expected.UpdatedAt) = (row.GroupRoles, row.UpdatedAt);
        return row.IsSameRowAs(expected);
    }

    /// <summary>
    /// Removes the account this write made, and the membership if it made that. An account that another request has
    /// made a member of since stays: a directory that got no answer in time asks again while the apps are still
    /// being asked, and that request finds the account and is judged by itself. So does one whose membership could
    /// not be removed, which would otherwise be left with nobody behind it.
    /// </summary>
    /// <returns>Whether nothing of this write is left.</returns>
    private async Task<bool> RollBackAsync(OrganizationScimWrite write)
    {
        var (organizationId, userId) = (write.Organization.Id, write.Account.Id);
        try
        {
            if (write.MadeMembership
                && await memberships.GetAsync(organizationId, userId, CancellationToken.None) is { } row)
            {
                // Somebody else's since: the member and their account are that request's now.
                if (!IsAsWritten(row, write.Written!))
                    return false;
                await RemoveMadeMembershipAsync(organizationId, userId);
            }

            var others = (await memberships.ListByUserAsync(userId, CancellationToken.None))
                .Where(m => !write.MadeMembership || m.OrganizationId != organizationId);
            if (!others.Any())
            {
                // An account taken up may be recorded in apps by the request that made it and stopped.
                if (write.Resumes && provisions is not null)
                    await provisioning.AbandonAllAsync(userId, CancellationToken.None);
                await ProvisioningRollback.RollBackAsync(write.Account, users, provisions);
            }
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not remove the account {UserId} after a failed SCIM create in organization {OrganizationId}",
                userId, organizationId);
            return false;
        }
    }

    /// <summary>Writes what the request asks for: the account, then the membership.</summary>
    /// <param name="write">The write.</param>
    /// <param name="admitted">
    /// Whether the apps have agreed to let the person in. Then whatever this wrote is put back when it fails, so
    /// that nobody is in who was not admitted; and without it, this lets nobody in.
    /// </param>
    /// <param name="ct">Cancels the write.</param>
    private async Task CommitAsync(OrganizationScimWrite write, bool admitted, CancellationToken ct)
    {
        OrganizationMembership? before = null;
        try
        {
            // A create was marked when its account was made.
            if (admitted && !write.Makes)
                write.MarkedAdmission = await MarkAdmissionAsync(write, ct);
            if (!write.Makes)
                await SaveAccountAsync(write, admitted, ct);

            // Saved only over the row it was made from: what another request does to the member meanwhile is
            // judged, and not undone.
            for (var attempt = 1; ; attempt++)
            {
                // Read again, whatever it was when the request was judged: asking the apps takes seconds. A removed
                // row is no membership: the write starts from none, and replaces it.
                var stored = await memberships.GetAsync(write.Organization.Id, write.Account.Id, ct);
                var row = stored?.Status == MembershipStatus.Removed ? null : stored;
                if (row is null && write.Verb != OrganizationScimVerb.Create)
                    throw ScimRefusal.NotFound(write.Account.Id);
                // Unless it is this same request, sent again before it was answered: both of them are then answered
                // with the one member they made.
                if (row?.Scim is { Unlinked: false } link && write is { Verb: OrganizationScimVerb.Create, Makes: false }
                    && !(string.Equals(link.UserName, write.Request.UserName, StringComparison.OrdinalIgnoreCase)
                        && link.ExternalId == write.Request.ExternalId.Value))
                    throw ScimRefusal.Taken("This user is already provisioned to the organization");

                var next = Edited(write, row, stored);
                // Suspended or removed since the request was judged, so that what let nobody in would now.
                if (!admitted && next?.Status == MembershipStatus.Active && row?.Status != MembershipStatus.Active)
                    throw ScimRefusal.Unavailable();
                write.Membership = next ?? row;
                if (next is null)
                {
                    // Nothing to change, but for a row listed by user that an earlier write never reached.
                    if (row is null || await ListAsStoredAsync(row, ct))
                        return;
                }
                else
                {
                    // Deleted since the request was let in: a membership of it would be one nothing can remove.
                    if (row is null && await organizations.GetAsync(write.Organization.Id, ct) is null)
                        throw ScimRefusal.NotFound(write.Account.Id);

                    // The account too: a second request that took this create up and was refused may have removed it,
                    // the apps having been slower than it allows for. Failing here tells them nobody is coming.
                    if (row is null && await users.GetAsync(write.Account.Id, ct) is null)
                        throw ScimRefusal.Unavailable(RetryAfterSeconds);

                    if (!write.RemovedSignInMethods && LinksAnUnconfirmedAccount(write, stored))
                        await RemoveEarlierSignInMethodsAsync(write, stored, ct);

                    before = stored;
                    write.MadeMembership = row is null;
                    write.Written = next;
                    if (await memberships.ReplaceIfUnchangedAsync(stored, next, ct))
                    {
                        if (row is null && await OrganizationOperations.TakeBackIfDeletedAsync(
                                organizations, users, memberships, next, logger))
                        {
                            (before, write.MadeMembership) = (null, false);
                            throw ScimRefusal.NotFound(write.Account.Id);
                        }

                        return;
                    }

                    (before, write.MadeMembership) = (null, false);
                }

                // Removed under a create's write: going round would find no row, and make it again. Any other request
                // answers for that itself.
                if (write.Verb == OrganizationScimVerb.Create
                    && await memberships.GetAsync(write.Organization.Id, write.Account.Id, ct) is null)
                    throw ScimRefusal.Unavailable(RetryAfterSeconds);

                if (attempt == MaxAttempts)
                    throw ScimRefusal.Unavailable();
            }
        }
        catch when (admitted && !write.Makes)
        {
            await PutBackAsync(write, before);
            throw;
        }
    }

    /// <summary>
    /// Undoes a half-made admission, so that nobody is let in who was not admitted. Its own failures are logged
    /// and the first failure is the one reported: the directory sends the request again either way.
    /// </summary>
    /// <param name="write">The write.</param>
    /// <param name="before">The membership it was about to replace, or null when it made one or got no further.</param>
    private async Task PutBackAsync(OrganizationScimWrite write, OrganizationMembership? before)
    {
        var whole = true;
        try
        {
            if (before is not null || write.MadeMembership)
                whole = await PutBackRowAsync(write, before);
        }
        catch (Exception ex)
        {
            whole = false;
            logger.LogError(ex, "Could not put back the membership of {UserId} in organization {OrganizationId} after a failed SCIM write",
                write.Account.Id, write.Organization.Id);
        }

        // What was put back was read before the write, so a group may have changed it since. Its failure is
        // logged there, and the first failure stays the one reported.
        if (before is not null)
        {
            try
            {
                await RefreshGroupRolesAsync(write.Organization.Id, write.Account.Id);
            }
            catch (ScimRefusal)
            {
            }
        }

        try
        {
            for (var attempt = 1; write.Undo.Count > 0; attempt++)
            {
                if (await users.GetAsync(write.Account.Id, CancellationToken.None) is not { } account)
                    break;
                foreach (var undo in write.Undo)
                    undo(account);
                account.UpdatedAt = DateTimeOffset.UtcNow;
                try
                {
                    await users.UpdateAsync(account, CancellationToken.None);
                    // As it was, so there is no change to tell anybody of, unless sign-in methods were removed.
                    write.AccountChanged = write.RemovedSignInMethods;
                    break;
                }
                catch (InvalidOperationException) when (attempt < MaxAttempts)
                {
                    // Written by somebody else since it was read.
                }
            }
        }
        catch (Exception ex)
        {
            whole = false;
            logger.LogError(ex, "Could not put back the account {UserId} after a failed SCIM write in organization {OrganizationId}",
                write.Account.Id, write.Organization.Id);
        }

        // Where something could not be put back the mark stays, so that the request sent again asks the apps.
        if (whole && write.MarkedAdmission)
            await ClearMarkAsync(write.Account, PendingAdmissionAttribute(write));
    }

    // Only what this write stored is undone: a row another request has written or removed since stays as it is.
    // Answers false where that row says they are in, so that the request sent again asks the apps.
    private async Task<bool> PutBackRowAsync(OrganizationScimWrite write, OrganizationMembership? before)
    {
        var (organizationId, userId) = (write.Organization.Id, write.Account.Id);
        for (var attempt = 1; ; attempt++)
        {
            if (await memberships.GetAsync(organizationId, userId, CancellationToken.None) is not { } row)
                return true;
            if (write.Written is not { } written || !IsAsWritten(row, written))
                return row.Status != MembershipStatus.Active || (before is not null && row.IsSameRowAs(before));
            if (before is null)
            {
                await RemoveMadeMembershipAsync(organizationId, userId);
                return true;
            }
            if (await memberships.ReplaceIfUnchangedAsync(row, before, CancellationToken.None))
                return true;
            if (attempt == MaxAttempts)
                return false;
        }
    }

    /// <summary>
    /// Writes what of the request reaches the account, and ends its sessions when it is closed or moved to another
    /// address.
    /// </summary>
    private async Task SaveAccountAsync(OrganizationScimWrite write, bool admitted, CancellationToken ct)
    {
        var closes = false;
        var moves = false;
        for (var attempt = 1; ; attempt++)
        {
            // A create finds nobody only when the request that made the account has just taken it back.
            write.Account = await users.GetAsync(write.Account.Id, ct)
                ?? throw (write.Verb == OrganizationScimVerb.Create ? ScimRefusal.Unavailable() : ScimRefusal.NotFound(write.Account.Id));
            write.Undo.Clear();

            // Judged on the account as it is, before this request gives it another address.
            var turns = await TurnsAccountAsync(write, write.Account, ct);
            closes = turns && write.Active is false;
            // Closed since the request was judged.
            if (turns && !closes && !write.Account.IsActive && !admitted)
                throw ScimRefusal.Unavailable();

            var address = write.Account.NormalizedEmail;
            if (write.Verb != OrganizationScimVerb.Delete)
                await EditProfileAsync(write, write.Account, ct);
            moves = !string.Equals(address, write.Account.NormalizedEmail, StringComparison.Ordinal);
            if (turns)
                Turn(write.Account, write.Active is true, write.Undo);
            if (write.Undo.Count == 0)
                break;

            write.Account.UpdatedAt = DateTimeOffset.UtcNow;
            try
            {
                await users.UpdateAsync(write.Account, ct);
                write.AccountChanged = true;
                break;
            }
            catch (InvalidOperationException)
            {
                // Written by somebody else since it was read, or the address was taken: nothing of this was
                // stored, so there is nothing to put back, and it is decided again.
                write.Undo.Clear();
                if (attempt == MaxAttempts)
                    throw;
            }
        }

        // Also when the account was closed already: the request before this one may have closed it and got no
        // further. Not so for a move made already: a link may be on its way to the new address by then, and nothing
        // issued before the move is honoured while its mark stands.
        if (closes || moves)
            await GrantRevocation.RevokeAllSubjectGrantsAsync(grants, revokedTokens, write.Account.Id, null, ct);
    }

    /// <summary>
    /// Closes or opens an account, for every verb. Closing also replaces the security stamp, which ends the
    /// cookie sessions; the caller revokes the grants once the closed account is stored.
    /// </summary>
    private static void Turn(AuthUser account, bool open, List<Action<AuthUser>> undo)
    {
        if (account.IsActive == open)
            return;

        var deletedAt = account.ScimDeletedAt;
        undo.Add(a => (a.IsActive, a.ScimDeletedAt) = (!open, deletedAt));

        account.IsActive = open;
        if (open)
            // A client-scoped delete leaves this beside the closed account, and the next create there takes a
            // marked row for its own to replace.
            account.ScimDeletedAt = null;
        else
            account.SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    }

    private async Task EditProfileAsync(OrganizationScimWrite write, AuthUser account, CancellationToken ct)
    {
        var request = write.Request;
        var replaces = write.Verb == OrganizationScimVerb.Replace;

        var givenName = Name(request.GivenName, request.WholeGivenName, account.FirstName, replaces);
        var familyName = Name(request.FamilyName, request.WholeFamilyName, account.LastName, replaces);
        var locale = request.Language.Given || replaces ? Locales.Normalize(request.Language.Value) : account.Locale;
        var (asked, follows) = AskedAddress(write, account);
        // Until the address is moved below.
        write.KeepsUserName = follows && asked is not null && string.Equals(request.UserName, asked, StringComparison.OrdinalIgnoreCase);
        write.UserNameIsAnothers = write.KeepsUserName && StorageKeySafety.IsPlausibleEmail(asked!)
            && await users.FindByEmailAsync(asked!, ct) is { } holder && holder.Id != account.Id;
        var email = asked is not null && write.MayUseAddress(asked) ? asked : null;
        if (!Changes())
            return;

        // The permission comes before anything is said of the address. Refused first, a request about somebody this
        // organisation may not write would lose the part of it that does apply, and would tell its sender which
        // addresses have an account.
        if (!await MayWriteProfileAsync(write, account, null, ct))
            return;
        if (email is not null)
        {
            // Turning somebody off is not refused for an address they can no longer use.
            var turnsOff = request.Active is false;
            if (!StorageKeySafety.IsPlausibleEmail(email))
                email = turnsOff ? null : throw ScimRefusal.Invalid("The email address must be a valid one");
            else if (!await MayWriteProfileAsync(write, account, email, ct))
                return;
            else if (await users.FindByEmailAsync(email, ct) is { } other && other.Id != account.Id)
                email = turnsOff ? null : throw ScimRefusal.Taken("A user with this email address already exists");
            if (!Changes())
                return;
        }

        var (oldGiven, oldFamily, oldLocale) = (account.FirstName, account.LastName, account.Locale);
        write.Undo.Add(a => (a.FirstName, a.LastName, a.Locale) = (oldGiven, oldFamily, oldLocale));
        (account.FirstName, account.LastName, account.Locale) = (givenName, familyName, locale);

        if (email is null)
            return;

        // The organisation vouches for addresses in its own domain, while that has not lapsed, and for no others.
        var confirmed = await AdmitsAddressAsync(write.Organization, email, ct);
        var (oldEmail, oldConfirmed) = (account.Email, account.EmailConfirmed);
        if (!TryMove(account, email, confirmed))
        {
            // Nor is turning somebody off refused for want of room to record the move.
            if (request.Active is false)
                return;
            throw ScimRefusal.Invalid(MovedAddress.NoRoomMessage);
        }
        // Put back as a move of its own, from whatever the account has become: a proof of the address given in the
        // meantime is none of the old one's. Where that leaves no room either, the address stays as it then is.
        write.Undo.Add(a => TryMove(a, oldEmail, oldConfirmed));
        write.KeepsUserName = false;

        bool Changes() =>
            email is not null || givenName != account.FirstName || familyName != account.LastName || locale != account.Locale;
    }

    // The address, the mark that nobody has proven it yet and the end of the sessions, for one write. False, with the
    // account as it was, where it has no room for the mark.
    private bool TryMove(AuthUser account, string email, bool confirmed)
    {
        var (oldEmail, oldNormalized, oldConfirmed) = (account.Email, account.NormalizedEmail, account.EmailConfirmed);
        (account.Email, account.NormalizedEmail, account.EmailConfirmed) = (email, email.ToUpperInvariant(), confirmed);
        if (MovedAddress.TryNote(account, oldEmail, oldConfirmed, logger))
            return true;
        (account.Email, account.NormalizedEmail, account.EmailConfirmed) = (oldEmail, oldNormalized, oldConfirmed);
        return false;
    }

    private static string? Name(OrganizationScimUserRequest.Sent sent, string? fromWhole, string? held, bool replaces)
    {
        if (sent.Value is { } value)
            return value;
        if (sent.Given || replaces)
            return fromWhole;
        return string.IsNullOrEmpty(held) ? fromWhole ?? held : held;
    }

    /// <summary>
    /// The address the request would move the account to, unchecked, or null when it names none but the present
    /// one: the one it sends, else the new userName where the old one was the address. <c>Follows</c> is whether the
    /// old userName was the address.
    /// </summary>
    private static (string? Address, bool Follows) AskedAddress(OrganizationScimWrite write, AuthUser account)
    {
        // A create found the account by its address.
        if (write.Verb == OrganizationScimVerb.Create)
            return (null, false);

        var follows = string.Equals(write.Membership?.Scim?.UserName ?? account.Email, account.Email, StringComparison.OrdinalIgnoreCase);
        var email = (write.Request.Email ?? (follows ? write.Request.UserName : null))?.ToLowerInvariant();
        return (string.Equals(email, account.Email, StringComparison.OrdinalIgnoreCase) ? null : email, follows);
    }

    /// <summary>The membership after the write, or null when it stays as it is.</summary>
    private OrganizationMembership? Edited(
        OrganizationScimWrite write, OrganizationMembership? row, OrganizationMembership? stored)
    {
        var request = write.Request;
        var now = DateTimeOffset.UtcNow;
        // A copy, so that `row` is what to put back.
        var next = OrganizationEventDiff.Clone(row) ?? new OrganizationMembership
        {
            OrganizationId = write.Organization.Id,
            UserId = write.Account.Id,
            Status = MembershipStatus.Active,
            CreatedAt = now,
        };

        // Somebody removed while invited is invited still: adding them again is not their accepting.
        if (row is null && OpenInvitations.Since(write.Account, stored, write.Organization.Id) is { } invited)
            next.InvitedAt = invited;
        if (write.Active is { } active)
            next.Status = active ? MembershipStatus.Active : MembershipStatus.Suspended;
        // An invitation the directory switches on or off is not one its person has accepted: the row goes on saying
        // it is open, and JoinedAt waits for the person.
        OpenInvitations.KeepOpen(next, row);
        if (next.Status == MembershipStatus.Active && row?.Status != MembershipStatus.Active && next.InvitedAt is null)
            next.JoinedAt ??= now;

        next.Scim = Link(write, row?.Scim);
        // Only what decides something about the person ends their being one never admitted: a status, or the link.
        // Somebody a directory turned off before they ever were is different: that decided they stay off, so only
        // being turned on ends it. Neither a link nor being told again that they are off does.
        if (write.Active is true
            || (row is not { NeverAdmitted: true, Scim.TurnedOff: true }
                && (write.Active is false || (next.Scim is { Unlinked: false } && row?.Scim is not { Unlinked: false }))))
            next.NeverAdmitted = false;
        // Turned off while it could not take them in, somebody who was never a member does not become one by it: a
        // suspended member is one the directory may turn on again without those questions.
        if (write.NotAdmissible && next.Status == MembershipStatus.Suspended
            && !IsAdmittedMember(write.Organization, write.Account, row))
        {
            next.NeverAdmitted = true;
            // Nobody suspended them, so only this says that a directory has turned them off.
            if (request.Active is false)
                next.Scim = TurnedOff(next.Scim);
        }
        next.Roles = Roles(write, next.Roles, next.Scim);

        if (row is null)
            return next;
        if (next.Status == row.Status
            && next.NeverAdmitted == row.NeverAdmitted
            && next.Scim?.Unlinked == row.Scim?.Unlinked
            && next.Scim?.UserName == row.Scim?.UserName
            && next.Scim?.RefusedUserName == row.Scim?.RefusedUserName
            && next.Scim?.ExternalId == row.Scim?.ExternalId
            && next.Scim?.CreatedAccount == row.Scim?.CreatedAccount
            && next.Scim?.TurnedOff == row.Scim?.TurnedOff
            && (next.Scim?.RoleNames is { } names
                ? row.Scim?.RoleNames is { } was && names.ToHashSet(StringComparer.Ordinal).SetEquals(was)
                : row.Scim?.RoleNames is null)
            && next.Roles.ToHashSet(StringComparer.Ordinal).SetEquals(row.Roles))
            return null;

        next.UpdatedAt = now;
        return next;
    }

    // A copy, the link given being the stored row's where the request changed none of it.
    private static OrganizationMembershipScim TurnedOff(OrganizationMembershipScim? held) => new()
    {
        UserName = held?.UserName,
        RefusedUserName = held?.RefusedUserName,
        ExternalId = held?.ExternalId,
        CreatedAccount = held is { CreatedAccount: true },
        RoleNames = held?.RoleNames,
        Unlinked = held?.Unlinked ?? true,
        TurnedOff = true,
    };

    // A PUT or a PATCH of somebody the directory never claimed links them only when it says what it calls them:
    // turning a person off does not take them under its management.
    private static OrganizationMembershipScim? Link(OrganizationScimWrite write, OrganizationMembershipScim? held)
    {
        var request = write.Request;
        // Taking up an unfinished create links them too: the link is what records that the account was made.
        if (held is not { Unlinked: false } && write.Verb != OrganizationScimVerb.Create && !write.Resumes
            && request.UserName is null && request.ExternalId.Value is null)
        {
            // The names it assigns are kept all the same, or a later removal could not tell what they gave.
            return request.Roles.Count == 0
                ? held
                : new OrganizationMembershipScim { Unlinked = true, RoleNames = held?.RoleNames, TurnedOff = held is { TurnedOff: true } };
        }

        return new OrganizationMembershipScim
        {
            UserName = write.KeepsUserName ? held?.UserName : request.UserName ?? held?.UserName,
            // Remembered while refused, so that the directory still finds the person by it.
            RefusedUserName = write.KeepsUserName ? (write.UserNameIsAnothers ? null : request.UserName)
                : request.UserName is null ? held?.RefusedUserName : null,
            ExternalId = request.ExternalId.Given || write.Verb == OrganizationScimVerb.Replace
                ? request.ExternalId.Value
                : held?.ExternalId,
            CreatedAccount = write.Makes || write.Resumes || held is { CreatedAccount: true }
                || WasMadeHere(write, write.Account),
            RoleNames = held?.RoleNames,
            TurnedOff = held is { TurnedOff: true },
        };
    }

    // The names the request leaves assigned are recorded on `link`; a row with none keeps no record of them.
    private List<string> Roles(OrganizationScimWrite write, List<string> held, OrganizationMembershipScim? link)
    {
        if (write.Request.Roles.Count == 0 && write.Verb != OrganizationScimVerb.Create)
            return held;

        var mapping = OrganizationScimRoles.For(write.Organization, configuration);
        if (write.Request.Roles.Count == 0)
            return mapping.WithDefault(held);

        // A copy: the list the link came with is the stored row's, which may have to be put back.
        var assigned = link?.RoleNames is { } recorded ? recorded.ToList() : [.. mapping.Shown(held)];
        var roles = mapping.Apply(held, write.Request.Roles, unmapped => logger.LogWarning(
            "SCIM role {Role} is not in the role map of organization {OrganizationId}; ignored",
            LogSafe.Text(unmapped), write.Organization.Id), assigned);
        if (link is not null)
            link.RoleNames = assigned;
        return roles;
    }
}
