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
    /// A <see cref="MembershipStatus.Suspended"/> row is never modified, and that is the security half.
    /// Suspension is how an administrator revokes access without destroying the record; re-activating
    /// it here would mean anyone suspended could restore their own access simply by signing in again,
    /// which is the one thing suspension has to prevent.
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
    public static async Task<Claim> BindAsync(
        IOrganizationMembershipStore memberships,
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
            if (current is null && existing is not null)
            {
                logger.LogInformation(
                    "{UserId}'s membership of organization {OrganizationId} was removed as they signed in, and stays removed",
                    userId, organizationId);
                break;
            }
            existing = current;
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
            else if (existing is { Status: MembershipStatus.Active, InvitedAt: not null, JoinedAt: null })
            {
                // An invitation a directory switched on: signing in through the organization's own connection is
                // the person accepting it.
                var accepted = OrganizationEventDiff.Clone(existing)!;
                accepted.JoinedAt = accepted.UpdatedAt = DateTimeOffset.UtcNow;
                return await memberships.ReplaceIfUnchangedAsync(existing, accepted, ct);
            }
            else if (string.Equals(existing.Status, MembershipStatus.Invited, StringComparison.Ordinal))
            {
                var now = DateTimeOffset.UtcNow;
                var written = await memberships.ReplaceIfUnchangedAsync(existing, new OrganizationMembership
                {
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
                }, ct);
                if (!written)
                    return false;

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
            else if (!string.Equals(existing.Status, MembershipStatus.Active, StringComparison.Ordinal))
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
}
