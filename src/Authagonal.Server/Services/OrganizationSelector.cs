using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Server.Services.OrganizationEvents;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// Decides which <see cref="Organization"/> an authorization request is for, and whether the user
/// and client are allowed it. One place, because the answer has to be identical at
/// <c>/connect/authorize</c>, on every refresh rotation and on the device grant — a request that
/// switched organisation across a refresh would hand a relying party another customer's data.
/// </summary>
/// <remarks>
/// Precedence, highest first:
/// <list type="number">
///   <item>On a refresh, the organisation the grant was issued for.</item>
///   <item>The organisation an ORG-SCOPED SSO connection authenticated this session for — the
///   <c>connection_org_id</c> cookie claim. It outranks everything a caller can ask for, because it is
///   the one source that was PROVEN: the user authenticated at an IdP that belongs to exactly one
///   organisation. A request that names a different one is refused rather than downgraded.</item>
///   <item>The <c>organization</c> authorize parameter, resolved as a slug and then as an id.</item>
///   <item><see cref="OAuthClient.RestrictedToOrganizationIds"/> when it holds exactly one entry — a
///   per-customer application names its organisation once, in registration, and its relying party
///   never sends a parameter.</item>
///   <item><see cref="AuthUser.OrganizationId"/>, the account's own stored organisation.</item>
/// </list>
/// <para>
/// The third rule is what makes this change invisible to a deployment that has no organisations. A
/// stored organization id that resolves to no record is passed through verbatim as <c>org_id</c> —
/// exactly what the server did before this type existed — with no slug, no name and no membership
/// check. Organisations become load-bearing only once someone creates one.
/// </para>
/// <para>
/// Membership is demanded only for an EXPLICIT selection (rules 1 to 4). When the organisation came
/// from the account's own record, that record is the assertion of belonging, and demanding a second
/// one would lock out every pre-existing user the moment an operator created the matching
/// organisation. A SUSPENDED membership row outranks the account's record, whether that holds the
/// organisation's id or the legacy value it was backfilled from: nothing is inherited from it for that
/// organisation. (A removed membership leaves no row, so <c>OrganizationOperations</c> clears the
/// account's record when it removes one.) <see cref="Organization.Enabled"/> and the client restriction
/// are enforced however the organisation was chosen.
/// </para>
/// <para>
/// An explicit selection is also where <see cref="Organization.AllowAutoMembership"/> is enforced: a
/// user with no active membership whose CONFIRMED email is under one of the organisation's VERIFIED
/// <see cref="Organization.Domains"/> (exact match) is made a member before the gate runs, on authorize
/// and on refresh alike. A suspended membership is never promoted, so suspension — not deletion — is
/// how an administrator keeps a qualifying user out. The account-tag fallback (rule 5) never
/// auto-joins.
/// </para>
/// <para>
/// At a person's own sign-in, automatic membership that takes them, or finds them already a member, also
/// accepts their invitation to that organisation, as its own connection does. A refresh and a token an
/// administrator asks for sign nobody in, and accept nothing.
/// </para>
/// </remarks>
public sealed class OrganizationSelector(
    IOrganizationStore organizations,
    IOrganizationMembershipStore memberships,
    ILogger<OrganizationSelector> logger,
    OrganizationGroupRoles? groupRoles = null,
    IUserStore? users = null)
{
    /// <summary>
    /// Resolve and authorise the organisation for this request.
    /// </summary>
    /// <param name="requestedOrganization">
    /// The <c>organization</c> authorize parameter's value. Caller-supplied and of unknown shape, so
    /// it is resolved as a SLUG first and then as an id. Null when the request named none.
    /// </param>
    /// <param name="carriedOrganizationId">
    /// The organisation a prior grant was issued for, carried across a refresh rotation. Resolved by
    /// ID ONLY, in a single point read.
    /// </param>
    /// <param name="connectionOrganizationId">
    /// The organisation an org-scoped SSO connection authenticated this session for, off the
    /// <c>connection_org_id</c> cookie claim. An id this server stored on the connection, so it is
    /// resolved by id only. Outranks <paramref name="requestedOrganization"/> and the client
    /// restriction; a request that names a different organisation is refused.
    /// </param>
    /// <exception cref="OrganizationAccessDeniedException">
    /// The request named an organisation that does not exist, is disabled, is not permitted for this
    /// client, or that the user is not an active member of.
    /// </exception>
    /// <remarks>
    /// The id-only rule for everything that is already an id is not an optimisation, it is
    /// correctness. A slug-first lookup asks "is this value some organisation's slug?" before asking
    /// "is it this organisation's id?" — so once any organisation takes the slug <c>A1</c>, a grant
    /// issued long before for the organisation whose ID is <c>A1</c> silently re-points at it on its
    /// next refresh. The same applies to a legacy account tag and to a client's restricted list: all
    /// three hold ids that this server minted, and an id is looked up as an id. Only the authorize
    /// parameter is ambiguous, because only it comes from the caller.
    /// </remarks>
    public Task<OrganizationSelection> SelectAsync(
        AuthUser user,
        OAuthClient? client,
        string? requestedOrganization,
        string? carriedOrganizationId = null,
        CancellationToken ct = default,
        string? connectionOrganizationId = null) =>
        SelectAsync(true, user, client, requestedOrganization, carriedOrganizationId, connectionOrganizationId, ct);

    /// <summary>
    /// The same, for the person's own sign-in (<paramref name="signingIn"/>) or for a token issued with nobody
    /// signing in, which accepts no invitation.
    /// </summary>
    internal async Task<OrganizationSelection> SelectAsync(
        bool signingIn,
        AuthUser user,
        OAuthClient? client,
        string? requestedOrganization,
        string? carriedOrganizationId,
        string? connectionOrganizationId,
        CancellationToken ct)
    {
        var restricted = client?.RestrictedToOrganizationIds ?? [];

        Organization? organization = null;
        string? legacyOrganizationId = null;
        var explicitlySelected = false;

        if (!string.IsNullOrWhiteSpace(carriedOrganizationId))
        {
            // Refresh: an id this server minted and put on a prior token. One point read, by id.
            explicitlySelected = true;
            organization = await organizations.GetAsync(carriedOrganizationId, ct);
            if (organization is null)
            {
                // The organisation behind a live grant is gone. Refuse this refresh rather than fall
                // back to the account default, which would silently move the session to another
                // customer.
                logger.LogDebug(
                    "Refusing refresh for {SubjectId}: carried organization {OrganizationId} no longer exists",
                    user.Id, carriedOrganizationId);
                throw new OrganizationAccessDeniedException(
                    OidcRejection.AccessDenied,
                    "The organization this grant was issued for is no longer available.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(connectionOrganizationId))
        {
            // The session was authenticated at an IdP belonging to exactly one organisation, so this is
            // the only source here that was proven rather than asserted by a caller. Treated as an
            // explicit selection: the membership gate applies (the connection's own callback created the
            // membership, so an active member passes and a SUSPENDED one is correctly refused), and it
            // rides the grant so a refresh cannot silently re-derive a different organisation.
            explicitlySelected = true;
            organization = await organizations.GetAsync(connectionOrganizationId, ct);
            if (organization is null)
            {
                // The organisation behind the connection that authenticated this session is gone.
                // Refusing beats falling back to the account default, which would move the session to
                // another customer without an error.
                logger.LogInformation(
                    "Refusing authorization for {SubjectId}: organization {OrganizationId}, which the "
                    + "connection that authenticated this session belongs to, no longer exists",
                    user.Id, connectionOrganizationId);
                throw new OrganizationAccessDeniedException(
                    OidcRejection.AccessDenied,
                    "The organization this session was authenticated for is no longer available.");
            }

            // A request naming a DIFFERENT organisation is a conflict, not a choice: this session can
            // only act for the organisation whose IdP vouched for it.
            if (!string.IsNullOrWhiteSpace(requestedOrganization))
            {
                var requested = await ResolveBySlugThenIdAsync(requestedOrganization, ct);
                if (requested is null || !string.Equals(requested.Id, organization.Id, StringComparison.Ordinal))
                {
                    logger.LogInformation(
                        "Refusing authorization for {SubjectId} on client {ClientId}: the request named an "
                        + "organization other than the one this session was authenticated for ({OrganizationId})",
                        user.Id, client?.ClientId, organization.Id);
                    throw new OrganizationAccessDeniedException(
                        OidcRejection.AccessDenied,
                        $"This session is authenticated for organization '{organization.Slug}' and may not be issued a token for another.");
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(requestedOrganization))
        {
            explicitlySelected = true;
            organization = await ResolveBySlugThenIdAsync(requestedOrganization, ct);
            if (organization is null)
            {
                // Named and absent is a refusal, never a silent fall-through to the account default:
                // a relying party that asked for organisation A must not be handed a token for B.
                //
                // The value is caller-supplied, so it is logged at Debug and NOT reflected into the
                // error: an error_description travels to the relying party, into its logs and often
                // onto a screen, and echoing an attacker-chosen string there makes this endpoint a
                // reflection surface for no diagnostic gain the Debug line does not already give.
                logger.LogDebug(
                    "No organization matches the requested value {RequestedOrganization} for {SubjectId}",
                    requestedOrganization, user.Id);
                logger.LogInformation(
                    "Refusing authorization for {SubjectId} on client {ClientId}: the requested organization does not exist",
                    user.Id, client?.ClientId);
                throw new OrganizationAccessDeniedException(
                    OidcRejection.AccessDenied,
                    "The requested organization does not exist or is not available to this client.");
            }
        }
        else if (restricted.Count == 1)
        {
            // A client's restricted list holds ids, so it is read as one.
            explicitlySelected = true;
            organization = await organizations.GetAsync(restricted[0], ct);
            if (organization is null)
            {
                throw new OrganizationAccessDeniedException(
                    OidcRejection.AccessDenied,
                    $"Client '{client?.ClientId}' is restricted to an organization that does not exist.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(user.OrganizationId))
        {
            // The account's own tag is an id — written by TCC provisioning, a SCIM token binding or
            // the admin API, never by a caller — so it is resolved by id in ONE point read. Reading it
            // slug-first would let a newly created organisation whose SLUG happens to equal some
            // account's stored id capture every one of those accounts.
            organization = await organizations.GetAsync(user.OrganizationId, ct);
            if (organization is null)
            {
                // The tag is a bare string with no record under that id: a pre-organizations account, or
                // one whose value the backfill turned into an organisation with an id of its own. Emit it
                // as org_id and gate nothing, which is what this server has always done with the field,
                // unless the account is suspended in or removed from that backfilled organisation. On a
                // deployment with no organisations at all the mint makes two store reads: the lookup above
                // and the account's own membership list, which is empty.
                if (!await HasLegacyMembershipAgainstTagAsync(user.OrganizationId, user.Id, ct))
                    legacyOrganizationId = user.OrganizationId;
            }
            // The tag needs no membership row behind it, but a suspended or removed row for the same
            // organisation is an answer about this account and outranks the tag: nothing is inherited.
            else if (organization.Enabled && await HasMembershipAgainstTagAsync(organization.Id, user.Id, ct))
                organization = null;
        }

        if (organization is null && legacyOrganizationId is null)
        {
            // A client that serves several named organisations cannot be told which one by silence.
            // account_selection_required is the OIDC code for exactly this, and it is actionable: the
            // relying party retries with an organization parameter.
            if (restricted.Count > 1)
            {
                throw new OrganizationAccessDeniedException(
                    OidcRejection.AccountSelectionRequired,
                    $"Client '{client?.ClientId}' serves several organizations and the request named none.");
            }

            return OrganizationSelection.None;
        }

        if (legacyOrganizationId is not null)
        {
            RequireClientPermits(client, restricted, legacyOrganizationId, legacyOrganizationId);
            return new OrganizationSelection { OrganizationId = legacyOrganizationId };
        }

        // A named organisation that resolved is only reached below; `explicitlySelected` is already set.

        if (!organization!.Enabled)
        {
            throw new OrganizationAccessDeniedException(
                OidcRejection.AccessDenied,
                $"Organization '{organization.Slug}' is disabled.");
        }

        RequireClientPermits(client, restricted, organization.Id, organization.Slug);

        // Read once, for two purposes. The gate needs it when RequireMembershipForTokens is on; the
        // roles claim needs it whether or not the gate is — fetching it only for the gated case would
        // mean an organisation that chose not to gate could never grant a role, which is not what
        // turning the gate off says.
        //
        // Only for an EXPLICIT selection, the same asymmetry the gate has. An organisation inherited
        // from the account was never proven to be the one this request acts for, so its roles are not
        // this request's authority.
        OrganizationMembership? membership = null;
        if (explicitlySelected)
            membership = await memberships.GetAsync(organization.Id, user.Id, ct);

        var activeMember = membership is not null &&
            string.Equals(membership.Status, MembershipStatus.Active, StringComparison.Ordinal);

        // Auto-membership: an explicitly selected organisation that admits users from a verified email
        // domain makes a qualifying non-member a member here, before the gate, so everything below
        // (the gate, the roles union) sees the row exactly as if an administrator had written it.
        if (explicitlySelected && !activeMember && QualifiesForAutoMembership(organization, user, membership))
        {
            (var gone, membership) = await AutoJoinAsync(organization, user, membership, signingIn, ct);
            // Deleted as they joined: resolved afresh, which answers as for any organisation that is not there.
            if (gone)
                return await SelectAsync(
                    signingIn, user, client, requestedOrganization, carriedOrganizationId, connectionOrganizationId, ct);
            activeMember = membership is not null &&
                string.Equals(membership.Status, MembershipStatus.Active, StringComparison.Ordinal);
        }

        // The domain is one the organisation has proved, and the person signing in holds the address under it.
        if (signingIn && explicitlySelected && activeMember && AdmitsByDomain(organization, user))
            await AcceptInvitationAsync(organization.Id, user, membership!, ct);

        if (explicitlySelected && organization.RequireMembershipForTokens && !activeMember)
        {
            throw new OrganizationAccessDeniedException(
                OidcRejection.AccessDenied,
                $"User is not an active member of organization '{organization.Slug}'.");
        }

        return new OrganizationSelection
        {
            OrganizationId = organization.Id,
            Slug = organization.Slug,
            DisplayName = organization.DisplayName,
            ExplicitlySelected = explicitlySelected,
            // An invited-but-unaccepted or suspended membership grants nothing, exactly as it
            // authorises nothing. The roles come off the row keyed by THIS organisation, so a role
            // held in one organisation cannot reach a token issued for another.
            MembershipRoles = activeMember ? GrantableRoles(membership!, organization, user) : null,
        };
    }

    /// <summary>
    /// Whether a refresh would still issue <paramref name="client"/> a token naming
    /// <paramref name="organizationId"/>, and the roles the membership would add to it. Reads only: nobody is joined.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two cases differ from <c>SelectAsync</c> for an explicitly selected organisation, at authorize and on refresh.
    /// A suspended or removed row answers no even where <see cref="Organization.RequireMembershipForTokens"/> is off,
    /// while a token naming the organisation is still issued then.
    /// </para>
    /// <para>
    /// Where it is on, an account tagged with the organisation answers yes with no active membership (its row deleted
    /// and the account tagged again, say), while the token is refused unless automatic membership admits the account.
    /// </para>
    /// </remarks>
    internal async Task<(bool Stands, IReadOnlyList<string> MembershipRoles)> PeekStandingAsync(
        AuthUser user, OAuthClient? client, string organizationId, CancellationToken ct = default)
    {
        var restricted = client?.RestrictedToOrganizationIds ?? [];
        if (restricted.Count > 0 && !restricted.Contains(organizationId, StringComparer.Ordinal))
            return (false, []);

        var organization = await organizations.GetAsync(organizationId, ct);
        if (organization is null)
        {
            // A value with no record behind it is only ever the account's own.
            var held = string.Equals(user.OrganizationId, organizationId, StringComparison.Ordinal)
                && !await HasLegacyMembershipAgainstTagAsync(organizationId, user.Id, ct);
            return (held, []);
        }

        if (!organization.Enabled)
            return (false, []);

        var membership = await memberships.GetAsync(organization.Id, user.Id, ct);
        if (OutranksTag(membership?.Status))
            return (false, []);

        var active = string.Equals(membership?.Status, MembershipStatus.Active, StringComparison.Ordinal);
        var stands = active
            || !organization.RequireMembershipForTokens
            || string.Equals(user.OrganizationId, organization.Id, StringComparison.Ordinal)
            || QualifiesForAutoMembership(organization, user, membership);
        return (stands, active ? GrantableRoles(membership!, organization, user) ?? [] : []);
    }

    /// <summary>
    /// Whether the user is suspended in or removed from the organisation that <paramref name="organizationId"/>,
    /// an account's own value, names: by its id, or as a legacy value. Reads only.
    /// </summary>
    internal async Task<bool> IsSetOutOfAsync(string organizationId, string userId, CancellationToken ct = default) =>
        await organizations.GetAsync(organizationId, ct) is null
            ? await HasLegacyMembershipAgainstTagAsync(organizationId, userId, ct)
            : await HasMembershipAgainstTagAsync(organizationId, userId, ct);

    private static bool OutranksTag(string? status) =>
        status is MembershipStatus.Suspended or MembershipStatus.Removed;

    private async Task<bool> HasMembershipAgainstTagAsync(string organizationId, string userId, CancellationToken ct) =>
        OutranksTag((await memberships.GetAsync(organizationId, userId, ct))?.Status);

    /// <summary>
    /// Whether the user is suspended in or removed from an organisation that <paramref name="legacyValue"/> names
    /// (see <see cref="LegacyOrganizationValue"/>), and is an active member of none that it names. Reads only the
    /// user's own memberships, and an organisation only for a suspended or removed one, then for an active one
    /// where there was such a row.
    /// </summary>
    private async Task<bool> HasLegacyMembershipAgainstTagAsync(string legacyValue, string userId, CancellationToken ct)
    {
        var listed = await memberships.ListByUserAsync(userId, ct);
        var against = false;
        foreach (var membership in listed.Where(m => OutranksTag(m.Status)))
        {
            var organization = await organizations.GetAsync(membership.OrganizationId, ct);
            if (organization is not null && LegacyOrganizationValue.Matches(organization, legacyValue))
            {
                against = true;
                break;
            }
        }

        if (!against)
            return false;

        // A suspension counts in the organisation it is in: where the value names two, the other one still has them.
        foreach (var membership in listed.Where(m => !OutranksTag(m.Status)))
        {
            var organization = await organizations.GetAsync(membership.OrganizationId, ct);
            if (organization is not null && LegacyOrganizationValue.Matches(organization, legacyValue)
                && (await memberships.GetAsync(organization.Id, userId, ct))?.Status == MembershipStatus.Active)
                return false;
        }

        return true;
    }

    /// <summary>
    /// The roles the token minted for this authorize request will gain from an explicitly selected
    /// organisation, found by a READ-ONLY lookup, for the role gate at <c>/connect/authorize</c>.
    /// </summary>
    /// <remarks>
    /// Resolves the organisation by precedence rules 2 to 4 (the organisation an organisation-scoped SSO
    /// connection authenticated this session for, the <c>organization</c> parameter, a single-entry
    /// <see cref="OAuthClient.RestrictedToOrganizationIds"/>) with the same lookups <see cref="SelectAsync"/>
    /// makes, and returns that organisation's <see cref="GrantableRoles"/> for the user's ACTIVE membership.
    /// It never writes (no auto-join, no upsert), never refuses and never throws. A membership that is
    /// missing or invited, for a user who <see cref="QualifiesForAutoMembership"/> (which
    /// <see cref="SelectAsync"/> will then auto-join), counts the roles the joined row will carry,
    /// computed in memory from <see cref="Joined"/> (none for a missing row, the offered roles for an
    /// invited one). An organisation that does not
    /// resolve, is disabled, is not permitted for the client, names a different organisation than the
    /// connection's, or a membership that is missing, invited or suspended and not auto-joinable, adds no role, and the request
    /// goes on to <see cref="SelectAsync"/> (at subject resolution) exactly as before, which is where any
    /// refusal and any auto-join happen. An organisation inherited from the account contributes none.
    /// </remarks>
    public async Task<IReadOnlyList<string>> PeekGrantableRolesAsync(
        AuthUser user,
        OAuthClient? client,
        string? requestedOrganization,
        string? connectionOrganizationId = null,
        CancellationToken ct = default)
    {
        try
        {
            var restricted = client?.RestrictedToOrganizationIds ?? [];
            Organization? organization;

            if (!string.IsNullOrWhiteSpace(connectionOrganizationId))
            {
                organization = await organizations.GetAsync(connectionOrganizationId, ct);
                if (organization is not null && !string.IsNullOrWhiteSpace(requestedOrganization))
                {
                    var requested = await ResolveBySlugThenIdAsync(requestedOrganization, ct);
                    if (requested is null || !string.Equals(requested.Id, organization.Id, StringComparison.Ordinal))
                        return [];
                }
            }
            else if (!string.IsNullOrWhiteSpace(requestedOrganization))
                organization = await ResolveBySlugThenIdAsync(requestedOrganization, ct);
            else if (restricted.Count == 1)
                organization = await organizations.GetAsync(restricted[0], ct);
            else
                return [];

            if (organization is null || !organization.Enabled) return [];
            if (restricted.Count > 0 && !restricted.Contains(organization.Id, StringComparer.Ordinal)) return [];

            var membership = await memberships.GetAsync(organization.Id, user.Id, ct);
            if (membership is null || !string.Equals(membership.Status, MembershipStatus.Active, StringComparison.Ordinal))
            {
                // A user SelectAsync will auto-join carries the joined row's roles on the token, so the
                // gate counts them too; the row is built in memory and nothing is written.
                if (!QualifiesForAutoMembership(organization, user, membership)) return [];
                membership = Joined(organization, user, membership, DateTimeOffset.UtcNow);
            }

            return GrantableRoles(membership, organization, user) ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Organization role lookup for the scope gate failed for {SubjectId}; no role added", user.Id);
            return [];
        }
    }

    /// <summary>
    /// The caller-supplied <c>organization</c> parameter: slug first, then id. Used for that parameter
    /// and nothing else — every other source already holds an id (see the remarks on
    /// <see cref="SelectAsync"/>).
    /// </summary>
    /// <remarks>
    /// The slug attempt is lowercased, because slugs are stored lowercase by
    /// <see cref="OrganizationSlug"/> and a relying party that sends <c>Acme</c> means <c>acme</c>. The
    /// id attempt is NOT: an id is opaque and compared ordinally, so lowercasing it would resolve a
    /// different organisation from the one named.
    /// </remarks>
    private Task<Organization?> ResolveBySlugThenIdAsync(string slugOrId, CancellationToken ct)
        => ResolveBySlugThenIdAsync(organizations, slugOrId, ct);

    /// <summary>
    /// <inheritdoc cref="ResolveBySlugThenIdAsync(string, CancellationToken)" path="/summary"/>
    /// </summary>
    /// <remarks>
    /// Static and public because <see cref="PreAuthOrganizationResolver"/> resolves the very same
    /// caller-supplied parameter before anyone has signed in, and two copies of this rule would be two
    /// chances for the pre- and post-authentication answers to disagree about which organisation a
    /// request named.
    /// </remarks>
    public static async Task<Organization?> ResolveBySlugThenIdAsync(
        IOrganizationStore organizations, string slugOrId, CancellationToken ct = default)
    {
        // A value carrying any uppercase character CANNOT be a slug: slugs are lowercase-only by
        // OrganizationSlug, which every store enforces at write time. Lowercasing it and asking the
        // slug index anyway is worse than wasteful — it asks "is some organisation's slug the
        // lowercased form of this id?", and if one is, a caller naming an id would be handed that
        // other organisation instead. So a mixed-case value resolves by id, exactly, and once.
        if (slugOrId.Any(char.IsUpper))
            return await organizations.GetAsync(slugOrId, ct);

        // All-lowercase: it could be either. Slug first, because that is what a relying party sends,
        // then id. Unambiguous because the store refuses to let an id and a slug share a value.
        return await organizations.GetBySlugAsync(slugOrId, ct)
            ?? await organizations.GetAsync(slugOrId, ct);
    }

    /// <summary>
    /// The membership's roles minus anything claiming a reserved namespace.
    /// </summary>
    /// <remarks>
    /// A membership row is customer-scoped data — written by a customer's own administrator once
    /// delegated administration exists, and by whatever provisioning connector a customer points at
    /// the tenant before then. A role list able to carry <c>tenant:admin</c> would turn "may manage my
    /// own organisation" into "may administer the tenant", which is the escalation this product's
    /// whole role split exists to prevent. Stripped rather than refused so a stray entry cannot lock a
    /// customer out of their own login, and logged at Warning because a membership carrying one is
    /// either a misconfiguration or an attempt.
    /// </remarks>
    private IReadOnlyList<string>? GrantableRoles(
        OrganizationMembership membership, Organization organization, AuthUser user)
    {
        var held = membership.EffectiveRoles();
        if (held.Count == 0) return null;

        List<string>? grantable = null;
        List<string>? stripped = null;

        foreach (var role in held)
        {
            if (ReservedRolePrefixes.IsReserved(role)) (stripped ??= []).Add(role);
            else (grantable ??= []).Add(role);
        }

        if (stripped is not null)
        {
            logger.LogWarning(
                "Dropping {Count} reserved role(s) from the membership of {SubjectId} in organization "
                + "{OrganizationId}: a membership may not grant tenant- or platform-scoped authority. Roles: {Roles}",
                stripped.Count, user.Id, organization.Id, string.Join(',', stripped));
        }

        return grantable;
    }

    /// <summary>
    /// Whether <paramref name="user"/> may join <paramref name="organization"/> without an invitation:
    /// see <see cref="Organization.AllowAutoMembership"/> for the rule this implements.
    /// </summary>
    /// <remarks>
    /// Only a missing row or an <see cref="MembershipStatus.Invited"/> one can be promoted. A
    /// <see cref="MembershipStatus.Suspended"/> or <see cref="MembershipStatus.Removed"/> row is a decision
    /// to keep this person out, and an auto-join that overrode it would make the decision meaningless; any
    /// status this version does not recognise is left alone for the same reason.
    /// </remarks>
    private static bool QualifiesForAutoMembership(
        Organization organization, AuthUser user, OrganizationMembership? existing) =>
        (existing is null || string.Equals(existing.Status, MembershipStatus.Invited, StringComparison.Ordinal))
        && AdmitsByDomain(organization, user);

    // Automatic membership is on, and the address is confirmed and under a verified domain that has not lapsed.
    private static bool AdmitsByDomain(Organization organization, AuthUser user)
    {
        if (!organization.Enabled || !organization.AllowAutoMembership) return false;

        // An unconfirmed address proves nothing about who controls it: anyone can register as
        // ceo@acme.com.
        if (!user.EmailConfirmed) return false;

        var emailDomain = EmailDomainOf(user.Email);
        if (emailDomain is null) return false;

        // EXACT match only. A subdomain may be delegated to someone the organisation does not control.
        foreach (var domain in organization.Domains)
        {
            // A lapsed domain is still the organisation's, but its proof is too old to admit anyone new.
            if (domain.VerifiedAt is not null && domain.LapsedAt is null &&
                string.Equals(domain.Domain, emailDomain, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>The part of <paramref name="email"/> after its last <c>@</c>, lowercased; null if none.</summary>
    private static string? EmailDomainOf(string? email)
    {
        if (string.IsNullOrEmpty(email)) return null;
        var at = email.LastIndexOf('@');
        if (at < 0 || at == email.Length - 1) return null;
        return email[(at + 1)..].ToLowerInvariant();
    }

    /// <summary>
    /// The membership an auto-join produces, built without writing: a missing row becomes Active with
    /// no roles; an Invited row becomes Active keeping who invited them, when, its roles and its SCIM link. Shared by
    /// <see cref="AutoJoinAsync"/> (which stores it) and <see cref="PeekGrantableRolesAsync"/> (which
    /// only reads the roles off it), so the gate and the token cannot disagree.
    /// </summary>
    private static OrganizationMembership Joined(
        Organization organization, AuthUser user, OrganizationMembership? existing, DateTimeOffset now)
        =>
        existing is null
            ? new OrganizationMembership
            {
                OrganizationId = organization.Id,
                UserId = user.Id,
                Status = MembershipStatus.Active,
                Roles = [],
                InvitedByUserId = null,
                JoinedAt = now,
                CreatedAt = now,
            }
            : new OrganizationMembership
            {
                // An accepted invitation: keep who invited them, when, and the roles they were offered.
                OrganizationId = existing.OrganizationId,
                UserId = existing.UserId,
                Status = MembershipStatus.Active,
                Roles = [.. existing.Roles],
                GroupRoles = [.. existing.GroupRoles],
                Scim = existing.Scim,
                InvitedByUserId = existing.InvitedByUserId,
                InvitedAt = existing.InvitedAt,
                JoinedAt = now,
                CreatedAt = existing.CreatedAt,
                UpdatedAt = now,
            };

    // Ends the invitation the membership holds, or one the account notes from a membership that has gone. A failure
    // is logged and refuses nobody: it stays open, and the next sign-in ends it.
    private async Task AcceptInvitationAsync(
        string organizationId, AuthUser user, OrganizationMembership membership, CancellationToken ct)
    {
        if (!OpenInvitations.IsOpen(membership)
            && !user.CustomAttributes.ContainsKey(OpenInvitations.NoteAttribute + organizationId))
            return;

        try
        {
            await OpenInvitations.CloseAsync(memberships, users, user.Id, organizationId, logger, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not accept the invitation of {SubjectId} to organization {OrganizationId}",
                user.Id, organizationId);
        }
    }

    // The membership as it now stands: the one joined, or what was written since the caller read, which stands. Gone
    // where the organisation was deleted as they joined, and the join has been taken back.
    private async Task<(bool Gone, OrganizationMembership? Membership)> AutoJoinAsync(
        Organization organization, AuthUser user, OrganizationMembership? existing, bool signingIn,
        CancellationToken ct)
    {
        async Task<OrganizationMembership> JoinAsync()
        {
            var next = Joined(organization, user, existing, DateTimeOffset.UtcNow);
            // Somebody removed while invited is invited still, until a sign-in accepts it.
            if (existing is null && OpenInvitations.Since(user, null, organization.Id) is { } invited)
                next.InvitedAt = invited;
            if (signingIn)
                return next;

            // With nobody signing in, joining accepts nothing.
            OpenInvitations.KeepOpen(next, existing);
            if (existing is null && next.InvitedAt is not null)
                next.JoinedAt = null;
            return next;
        }

        var joined = await JoinAsync();

        // Bounded: a row that never holds still is answered as it was last read, unjoined.
        for (var attempt = 1; !await memberships.ReplaceIfUnchangedAsync(existing, joined, ct); attempt++)
        {
            var current = await memberships.GetAsync(organization.Id, user.Id, ct);
            // No row is one removed under the write, which a second write would make again.
            if (current is null || attempt >= 5 || !QualifiesForAutoMembership(organization, user, current)
                || string.Equals(current.Status, MembershipStatus.Active, StringComparison.Ordinal))
                return (false, current);

            existing = current;
            joined = await JoinAsync();
        }

        if (users is not null && await OrganizationOperations.TakeBackIfDeletedAsync(
                organizations, users, memberships, joined, logger))
            return (true, null);

        logger.LogInformation(
            "Auto-joined {SubjectId} to organization {OrganizationId} through a verified email domain ({PriorStatus})",
            user.Id, organization.Id, existing is null ? "no prior membership" : "invitation accepted");

        // Somebody removed and now joined again gets back what the removal took off their account.
        if (users is not null
            && OrganizationOperations.HasClearedTag(user))
            await OrganizationOperations.RestoreTagAsync(
                organizations, users, memberships, organization.Id, user.Id, logger, CancellationToken.None);

        // A new row carries no group roles. An invitation was read before it was saved back.
        if (existing is null || groupRoles is null)
            return (false, joined);

        IReadOnlyList<string>? given;
        try
        {
            given = await groupRoles.RefreshMemberAsync(organization.Id, user.Id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check the group roles of {SubjectId} in organization {OrganizationId}; signing in without them",
                user.Id, organization.Id);
            given = [];
        }

        if (given is null)
            return (false, joined);
        // A copy: a store may still hold the instance it was handed.
        var checkedRow = OrganizationEventDiff.Clone(joined)!;
        checkedRow.GroupRoles = [.. given];
        return (false, checkedRow);
    }

    private static void RequireClientPermits(
        OAuthClient? client, IReadOnlyList<string> restricted, string organizationId, string label)
    {
        if (restricted.Count == 0) return;
        if (restricted.Contains(organizationId, StringComparer.Ordinal)) return;

        throw new OrganizationAccessDeniedException(
            OidcRejection.AccessDenied,
            $"Client '{client?.ClientId}' is not permitted for organization '{label}'.");
    }
}

/// <summary>
/// The organisation an authorization request resolved to, and the values it puts on a token.
/// <see cref="None"/> when the request selected none — the state every request was in before
/// organisations existed.
/// </summary>
public sealed record OrganizationSelection
{
    /// <summary>The <c>org_id</c> claim. Null when no organisation was selected.</summary>
    public string? OrganizationId { get; init; }

    /// <summary>The <c>org_slug</c> claim. Null for a legacy organization id with no record behind
    /// it — there is no slug to emit, and inventing one would be a claim the server cannot back.</summary>
    public string? Slug { get; init; }

    /// <summary>The <c>org_name</c> claim. Null for the same reason as <see cref="Slug"/>.</summary>
    public string? DisplayName { get; init; }

    /// <summary>
    /// True when the request NAMED this organisation rather than inheriting it from the account.
    /// Rides onto <see cref="OidcSubject.OrganizationExplicitlySelected"/> so a refresh rotation can
    /// tell a selection it must preserve and re-check from one it should re-derive.
    /// </summary>
    public bool ExplicitlySelected { get; init; }

    /// <summary>
    /// Roles the user holds WITHIN this organisation, from their active membership row. Null when the
    /// organisation was not explicitly selected, when there is no active membership, or when the
    /// membership grants none.
    /// </summary>
    /// <remarks>
    /// Unioned into the subject's effective roles alongside the directly-assigned and
    /// SCIM-group-granted sets, so they reach the <c>roles</c> claim under the same <c>roles</c> scope
    /// gate as everything else in it. A resource server reading <c>roles</c> therefore does not have to
    /// know whether a role was granted tenant-wide or per organisation — but it does have to read
    /// <c>org_id</c> alongside, because the same role name means "in this organisation" here.
    /// </remarks>
    public IReadOnlyList<string>? MembershipRoles { get; init; }

    /// <summary>No organisation. Emits no org claims at all.</summary>
    public static readonly OrganizationSelection None = new();
}

/// <summary>
/// The request may not be issued a token for the organisation it resolved to. Carries the OIDC error
/// the authorize endpoint should reflect to the relying party.
/// </summary>
/// <remarks>
/// An exception rather than a result type because it is thrown from
/// <c>UserStoreOidcSubjectResolver.BuildSubjectAsync</c>, whose return type is the subject itself and
/// is called directly by the device grant as well as through the two resolver entry points. Every one
/// of those three call sites turns it into a refusal; none of them can proceed without a subject.
/// </remarks>
public sealed class OrganizationAccessDeniedException(OidcRejection rejection, string description)
    : Exception(description)
{
    /// <summary>The OIDC error to reflect — <c>access_denied</c>, or
    /// <c>account_selection_required</c> when the client serves several organisations and the request
    /// named none.</summary>
    public OidcRejection Rejection { get; } = rejection;
}
