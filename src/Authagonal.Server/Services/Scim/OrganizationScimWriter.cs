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

    /// <summary>The account; for one being made, the row to create.</summary>
    internal required AuthUser Account { get; set; }

    /// <summary>The membership of <see cref="Organization"/>; null while the person is not a member.</summary>
    internal OrganizationMembership? Membership { get; set; }

    /// <summary>Whether this write makes the account.</summary>
    internal bool Makes { get; init; }

    /// <summary>Whether an account that already existed was written.</summary>
    internal bool AccountChanged { get; set; }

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
/// two; the directory then sends it again, and every step here does nothing when it is already done.
/// </para>
/// </remarks>
internal sealed class OrganizationScimWriter(
    IUserStore users,
    IOrganizationMembershipStore memberships,
    SignInRuleService signInRules,
    IProvisioningOrchestrator provisioning,
    IGrantStore grants,
    IConfiguration configuration,
    IOptions<ScimOptions> options,
    ILogger<OrganizationScimWriter> logger,
    IRevokedTokenStore? revokedTokens = null,
    IUserProvisionStore? provisions = null,
    IScimGroupStore? groups = null)
{
    // A stale write is refused by the store and decided again on the row as it then is. Three is two more than
    // a directory's own traffic needs.
    private const int MaxAttempts = 3;

    /// <summary>
    /// Whether <paramref name="organization"/> holds <paramref name="email"/>'s domain: its verified domain is
    /// the longest match, so a longer one another organisation verified under it is not this one's.
    /// </summary>
    internal async Task<bool> HoldsDomainAsync(Organization organization, string? email, CancellationToken ct) =>
        await signInRules.DomainHolderAsync(email, ct) == organization.Id;

    /// <summary>
    /// Whether the organisation manages the person's account, and so closes and opens it: the account's address
    /// is in its domain; or it is in nobody else's, and the account was made for this organisation.
    /// </summary>
    private async Task<bool> ManagesAsync(
        Organization organization, AuthUser account, bool madeByDirectory, CancellationToken ct) =>
        await signInRules.DomainHolderAsync(account.Email, ct) is { } holder
            ? holder == organization.Id
            : madeByDirectory || account.OrganizationId == organization.Id;

    /// <summary>
    /// Whether the organisation may write the person's name, language and address: the address, and the new one
    /// if there is one, are in its domain; or its directory made the account and no other organisation has the
    /// person.
    /// </summary>
    private async Task<bool> MayWriteProfileAsync(
        OrganizationScimWrite write, AuthUser account, string? newEmail, CancellationToken ct)
    {
        if (await HoldsDomainAsync(write.Organization, account.Email, ct)
            && (newEmail is null || await HoldsDomainAsync(write.Organization, newEmail, ct)))
            return true;

        return write.Membership?.Scim is { CreatedAccount: true }
            && (await memberships.ListByUserAsync(account.Id, ct)).All(m => m.OrganizationId == write.Organization.Id);
    }

    /// <summary>
    /// The one way a write that adds a person or changes one is carried out. Where it lets somebody in, the host's
    /// apps are asked first and nothing is written until they have agreed; the account of somebody new is made
    /// before, because the apps are asked about it by id, and removed again if anything after it fails.
    /// </summary>
    /// <exception cref="ScimRefusal">The write is refused, by an app or by the rows as they are now.</exception>
    internal async Task SaveAsync(OrganizationScimWrite write, CancellationToken ct)
    {
        var letsIn = await LetsInAsync(write, ct);
        if (write.Makes)
            await MakeAccountAsync(write, ct);

        try
        {
            if (letsIn)
                await provisioning.ProvisionAsync(write.Account, ct);
            await CommitAsync(write, putBack: letsIn && !write.Makes, ct);
        }
        catch (Exception ex) when (write.Makes || ex is ProvisioningException)
        {
            if (write.Makes)
                await RollBackAsync(write);
            if (ex is not ProvisioningException)
                throw;

            logger.LogWarning(ex, "Provisioning rejected SCIM user {UserId}", write.Account.Id);
            // The app's own words are for the host, so the directory is told only where to look.
            throw ScimRefusal.Invalid(
                "The directory rejected this user. Check the request against the provisioning rules for this client.");
        }
    }

    /// <summary>
    /// Takes the person out of the organisation: closes the account where the host has that on and the
    /// organisation manages it, then empties their places in its groups, then removes the membership with its
    /// link. The account is never deleted. The membership goes last because it is what a repeated DELETE is
    /// allowed by.
    /// </summary>
    internal async Task RemoveAsync(OrganizationScimWrite write, CancellationToken ct)
    {
        await SaveAccountAsync(write, ct);

        var organizationId = write.Organization.Id;
        if (groups is not null)
        {
            var owner = ScimClaims.OwnerKeyOf(organizationId);
            foreach (var group in await groups.GetGroupsByUserIdAsync(write.Account.Id, ct))
            {
                if (group.OrganizationId != owner || group.MemberUserIds.RemoveAll(id => id == write.Account.Id) == 0)
                    continue;
                group.UpdatedAt = DateTimeOffset.UtcNow;
                await groups.UpdateAsync(group, ct);
            }
        }

        await memberships.DeleteAsync(organizationId, write.Account.Id, ct);
    }

    // An active membership that was not one, or a closed account opened. A write that says nothing about `active`
    // lets nobody in, except a POST that adds somebody, who is active unless it says otherwise.
    private async Task<bool> LetsInAsync(OrganizationScimWrite write, CancellationToken ct)
    {
        var active = write.Request.Active ?? (write.Membership is null && write.Verb == OrganizationScimVerb.Create);
        if (!active)
            return false;
        return write.Membership?.Status != MembershipStatus.Active
            || (write.Request.Active is true && !write.Account.IsActive && await TurnsAccountAsync(write, write.Account, ct));
    }

    /// <summary>Whether this write's <c>active</c> is also the account's: the host has that on, and the organisation manages it.</summary>
    private async Task<bool> TurnsAccountAsync(OrganizationScimWrite write, AuthUser account, CancellationToken ct) =>
        options.Value.DeactivateAccounts
        && write.Request.Active is not null
        && await ManagesAsync(write.Organization, account, write.Makes || write.Membership?.Scim is { CreatedAccount: true }, ct);

    private async Task MakeAccountAsync(OrganizationScimWrite write, CancellationToken ct)
    {
        var account = write.Account;
        if (await TurnsAccountAsync(write, account, ct))
            Turn(account, write.Request.Active is true, write.Undo);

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

    private async Task RollBackAsync(OrganizationScimWrite write)
    {
        try
        {
            // Whether or not this request got as far as writing it: a second request for the same person may have
            // joined them to the account while the apps were being asked.
            await memberships.DeleteAsync(write.Organization.Id, write.Account.Id, CancellationToken.None);
        }
        finally
        {
            await ProvisioningRollback.RollBackAsync(write.Account, users, provisions);
        }
    }

    private async Task CommitAsync(OrganizationScimWrite write, bool putBack, CancellationToken ct)
    {
        OrganizationMembership? before = null;
        var membershipTried = false;
        try
        {
            if (!write.Makes)
                await SaveAccountAsync(write, ct);

            // Read again, whatever it was when the request was judged: asking the apps takes seconds.
            var row = await memberships.GetAsync(write.Organization.Id, write.Account.Id, ct);
            if (row is null && write.Verb != OrganizationScimVerb.Create)
                throw ScimRefusal.NotFound(write.Account.Id);
            if (row?.Scim is not null && write is { Verb: OrganizationScimVerb.Create, Makes: false })
                throw ScimRefusal.Taken("This user is already provisioned to the organization");

            var next = Edited(write, row);
            write.Membership = next ?? row;
            if (next is null)
                return;

            before = row;
            membershipTried = true;
            await memberships.UpsertAsync(next, ct);
        }
        catch when (putBack)
        {
            await PutBackAsync(write, before, membershipTried);
            throw;
        }
    }

    /// <summary>
    /// Undoes a half-made admission, so that nobody is let in who was not admitted. Its own failures are logged
    /// and the first failure is the one reported: the directory sends the request again either way.
    /// </summary>
    private async Task PutBackAsync(OrganizationScimWrite write, OrganizationMembership? before, bool membershipTried)
    {
        try
        {
            // A failed write may still have landed.
            if (membershipTried && before is not null)
                await memberships.UpsertAsync(before, CancellationToken.None);
            else if (membershipTried)
                await memberships.DeleteAsync(write.Organization.Id, write.Account.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not put back the membership of {UserId} in organization {OrganizationId} after a failed SCIM write",
                write.Account.Id, write.Organization.Id);
        }

        try
        {
            if (write.Undo.Count > 0 && await users.GetAsync(write.Account.Id, CancellationToken.None) is { } account)
            {
                foreach (var undo in write.Undo)
                    undo(account);
                account.UpdatedAt = DateTimeOffset.UtcNow;
                await users.UpdateAsync(account, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not put back the account {UserId} after a failed SCIM write in organization {OrganizationId}",
                write.Account.Id, write.Organization.Id);
        }
    }

    /// <summary>Writes what of the request reaches the account, and ends its sessions when it is closed.</summary>
    private async Task SaveAccountAsync(OrganizationScimWrite write, CancellationToken ct)
    {
        var closes = false;
        for (var attempt = 1; ; attempt++)
        {
            write.Account = await users.GetAsync(write.Account.Id, ct) ?? throw ScimRefusal.NotFound(write.Account.Id);
            write.Undo.Clear();

            // Judged on the account as it is, before this request gives it another address.
            var turns = await TurnsAccountAsync(write, write.Account, ct);
            closes = turns && write.Request.Active is false;

            if (write.Verb != OrganizationScimVerb.Delete)
                await EditProfileAsync(write, write.Account, ct);
            if (turns)
                Turn(write.Account, write.Request.Active is true, write.Undo);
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
        // further.
        if (closes)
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
        var email = NewAddress(write, account);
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

        var (oldEmail, oldNormalized, oldConfirmed) = (account.Email, account.NormalizedEmail, account.EmailConfirmed);
        write.Undo.Add(a => (a.Email, a.NormalizedEmail, a.EmailConfirmed) = (oldEmail, oldNormalized, oldConfirmed));
        account.Email = email;
        account.NormalizedEmail = email.ToUpperInvariant();
        // The organisation vouches for addresses in its own domain and for no others.
        account.EmailConfirmed = await HoldsDomainAsync(write.Organization, email, ct);

        bool Changes() =>
            email is not null || givenName != account.FirstName || familyName != account.LastName || locale != account.Locale;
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
    /// The address the request would move the account to, unchecked, or null when it moves it nowhere: the one it
    /// sends, else the new userName where the old one was the address.
    /// </summary>
    private static string? NewAddress(OrganizationScimWrite write, AuthUser account)
    {
        // A create found the account by its address.
        if (write.Verb == OrganizationScimVerb.Create)
            return null;

        var follows = string.Equals(write.Membership?.Scim?.UserName ?? account.Email, account.Email, StringComparison.OrdinalIgnoreCase);
        var email = (write.Request.Email ?? (follows ? write.Request.UserName : null))?.ToLowerInvariant();
        return string.Equals(email, account.Email, StringComparison.OrdinalIgnoreCase) || (email is not null && !write.MayUseAddress(email))
            ? null
            : email;
    }

    /// <summary>The membership after the write, or null when it stays as it is.</summary>
    private OrganizationMembership? Edited(OrganizationScimWrite write, OrganizationMembership? row)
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

        if (request.Active is { } active)
            next.Status = active ? MembershipStatus.Active : MembershipStatus.Suspended;
        if (next.Status == MembershipStatus.Active && row?.Status != MembershipStatus.Active)
            next.JoinedAt ??= now;

        next.Scim = Link(write, row?.Scim);
        next.Roles = Roles(write, next.Roles);

        if (row is null)
            return next;
        if (next.Status == row.Status
            && next.Scim?.UserName == row.Scim?.UserName
            && next.Scim?.ExternalId == row.Scim?.ExternalId
            && next.Scim?.CreatedAccount == row.Scim?.CreatedAccount
            && next.Roles.ToHashSet(StringComparer.Ordinal).SetEquals(row.Roles))
            return null;

        next.UpdatedAt = now;
        return next;
    }

    // A PUT or a PATCH of somebody the directory never claimed links them only when it says what it calls them:
    // turning a person off does not take them under its management.
    private static OrganizationMembershipScim? Link(OrganizationScimWrite write, OrganizationMembershipScim? held)
    {
        var request = write.Request;
        if (held is null && write.Verb != OrganizationScimVerb.Create
            && request.UserName is null && request.ExternalId.Value is null)
            return null;

        return new OrganizationMembershipScim
        {
            UserName = request.UserName ?? held?.UserName,
            ExternalId = request.ExternalId.Given || write.Verb == OrganizationScimVerb.Replace
                ? request.ExternalId.Value
                : held?.ExternalId,
            CreatedAccount = write.Makes || held is { CreatedAccount: true },
        };
    }

    private List<string> Roles(OrganizationScimWrite write, List<string> held)
    {
        if (write.Request.Roles.Count == 0 && write.Verb != OrganizationScimVerb.Create)
            return held;

        var mapping = OrganizationScimRoles.For(write.Organization, configuration);
        return write.Request.Roles.Count == 0
            ? mapping.WithDefault(held)
            : mapping.Apply(held, write.Request.Roles, unmapped => logger.LogWarning(
                "SCIM role {Role} is not in the role map of organization {OrganizationId}; ignored",
                LogSafe.Text(unmapped), write.Organization.Id));
    }
}
