using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// How far a federated connection's assertion about an email address is taken, given who has verified the
/// address's domain. Shared by the SAML ACS and the OIDC callback so the two cannot drift.
/// </summary>
/// <remarks>
/// An organisation that has verified a domain holds it. A connection that belongs to another organisation
/// does not vouch for an address there, whatever its own <c>AllowedDomains</c> says. A connection that
/// belongs to no organisation vouches for such a domain only when its <c>AllowedDomains</c> lists it. A
/// domain that no organisation has verified is outside this rule.
/// <para>
/// An organisation's own connection also may not adopt an account that belongs to another organisation
/// unless its organisation has verified the address's domain and that claim has not lapsed: see
/// <see cref="MayAdoptAsync"/>.
/// </para>
/// </remarks>
public static class FederatedDomainTrust
{
    public enum Standing
    {
        /// <summary>The connection may adopt an existing account and create a confirmed one.</summary>
        Vouches,
        /// <summary>The connection may create an unconfirmed account and may not adopt an existing one.</summary>
        UnconfirmedOnly,
        /// <summary>The connection may neither adopt nor create.</summary>
        Refused,
    }

    /// <summary>Whether a connection may adopt an existing account, and what that says about its address.</summary>
    public enum Adoption
    {
        Refused,
        /// <summary>
        /// The connection is trusted for the address: it belongs to no organisation, or its organisation has
        /// verified the domain and that claim has not lapsed.
        /// </summary>
        Trusted,
        /// <summary>
        /// An organisation's connection at a domain nobody has verified, its own organisation included, or that its
        /// own organisation holds on a lapsed claim.
        /// </summary>
        ForItsOrganizationOnly,
    }

    /// <summary>
    /// Decides what a connection may do with an address in <paramref name="emailDomain"/>. Asked on a
    /// first-time federated sign-in, and for an account already linked to the upstream subject, confirmed or not,
    /// while it has no acceptance on record for its address (<see cref="IsTrustedForAsync"/>). It reads the whole
    /// organisation list, so the second asks first what can refuse without it
    /// (<see cref="MayRecordLaterSignInAsync"/>). When that list cannot be read, the domain is treated as held by
    /// another organisation.
    /// </summary>
    /// <param name="connectionOrganizationId">The organisation the connection belongs to, or null.</param>
    public static async Task<Standing> EvaluateAsync(
        IOrganizationStore organizations,
        string? connectionOrganizationId,
        IReadOnlyCollection<string>? allowedDomains,
        string emailDomain,
        ILogger logger,
        CancellationToken ct = default)
    {
        var organizationScoped = !string.IsNullOrWhiteSpace(connectionOrganizationId);
        var domain = NormalizeDomain(emailDomain);

        if (!organizationScoped && Lists(allowedDomains, domain))
            return Standing.Vouches;

        return Decide(await ListAsync(organizations, domain, logger, ct), connectionOrganizationId, domain);
    }

    private static bool Lists(IReadOnlyCollection<string>? allowedDomains, string domain) =>
        allowedDomains?.Any(d => NormalizeDomain(d) == domain) == true;

    // Null when the list cannot be read, which Decide takes as the domain being held by another organisation.
    private static async Task<IReadOnlyList<Organization>?> ListAsync(
        IOrganizationStore organizations, string domain, ILogger logger, CancellationToken ct)
    {
        try
        {
            return await organizations.ListAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not list organizations to check who has verified domain {Domain}", domain);
            return null;
        }
    }

    private static Standing Decide(IReadOnlyList<Organization>? all, string? connectionOrganizationId, string domain)
    {
        var heldElsewhere = all is null || all.Any(o =>
            !string.Equals(o.Id, connectionOrganizationId, StringComparison.Ordinal) && HasVerified(o, domain));

        if (!heldElsewhere)
            return Standing.Vouches;

        return string.IsNullOrWhiteSpace(connectionOrganizationId) ? Standing.UnconfirmedOnly : Standing.Refused;
    }

    /// <summary>
    /// Whether a connection is trusted for addresses in <paramref name="emailDomain"/>, as
    /// <see cref="Adoption.Trusted"/> has it, for an account it needs no leave to adopt: one it has just made, or is
    /// already linked to. False when the organizations cannot be read.
    /// </summary>
    public static async Task<bool> IsTrustedForAsync(
        IOrganizationStore organizations,
        string? connectionOrganizationId,
        IReadOnlyCollection<string>? allowedDomains,
        string emailDomain,
        ILogger logger,
        CancellationToken ct = default)
    {
        var domain = NormalizeDomain(emailDomain);
        if (await EvaluateAsync(organizations, connectionOrganizationId, allowedDomains, domain, logger, ct)
            != Standing.Vouches)
            return false;
        if (string.IsNullOrWhiteSpace(connectionOrganizationId))
            return true;

        try
        {
            return HoldsToday(await organizations.GetAsync(connectionOrganizationId, ct), domain);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not read organization {OrganizationId} to check who holds domain {Domain}",
                connectionOrganizationId, domain);
            return false;
        }
    }

    /// <summary>
    /// Whether a later sign-in, of an account already linked to the connection, may record the account's address in
    /// <paramref name="emailDomain"/> as accepted: <see cref="IsTrustedForAsync"/>, at a domain not routed to another
    /// connection. Asked at every such sign-in while no record is there, so what can refuse without listing the
    /// organizations is asked first. <paramref name="rules"/>' copy of who has verified what only refuses here: a
    /// domain verified since the copy was taken is recorded by a later sign-in. False too where a store throws: the
    /// record is a side note to the sign-in, which goes on without it.
    /// </summary>
    internal static async Task<bool> MayRecordLaterSignInAsync(
        SignInRuleService rules,
        IOrganizationStore organizations,
        ISsoDomainStore routes,
        string connectionId,
        string? connectionOrganizationId,
        IReadOnlyCollection<string>? allowedDomains,
        string emailDomain,
        ILogger logger,
        CancellationToken ct = default)
    {
        try
        {
            var domain = NormalizeDomain(emailDomain);
            if (!string.IsNullOrWhiteSpace(connectionOrganizationId))
            {
                if (await rules.VerifiedClaimAsync(domain, ct) is not { Lapsed: false } claim
                    || !string.Equals(claim.OrganizationId, connectionOrganizationId, StringComparison.Ordinal))
                    return false;
            }
            else if (!Lists(allowedDomains, domain) && await rules.VerifiedClaimAsync(domain, ct) is not null)
            {
                return false;
            }

            return !await IsRoutedElsewhereAsync(routes, connectionId, emailDomain, ct)
                && await IsTrustedForAsync(organizations, connectionOrganizationId, allowedDomains, domain, logger, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Could not check whether a sign-in through connection {ConnectionId} may record its address; nothing "
                + "is recorded and the sign-in goes on", connectionId);
            return false;
        }
    }

    /// <summary>
    /// Whether the tenant's routing gives <paramref name="emailDomain"/> to a connection other than this one, which
    /// then neither adopts nor creates an account there, and records no address there.
    /// </summary>
    public static async Task<bool> IsRoutedElsewhereAsync(
        ISsoDomainStore routes, string connectionId, string emailDomain, CancellationToken ct = default) =>
        await RouteOfAsync(routes, emailDomain, ct) is { } route
        && !string.Equals(route.ConnectionId, connectionId, StringComparison.Ordinal);

    /// <summary>The tenant's route for <paramref name="emailDomain"/>, or null when it has none.</summary>
    internal static async Task<SsoDomain?> RouteOfAsync(
        ISsoDomainStore routes, string emailDomain, CancellationToken ct = default) =>
        // An address with no domain is routed nowhere, and DynamoDB refuses an empty key.
        emailDomain.Length > 0 ? await routes.GetAsync(emailDomain.ToLowerInvariant(), ct) : null;

    // Not one whose claim has lapsed: its DNS record is gone, so it proves nothing today.
    private static bool HoldsToday(Organization? organization, string domain) =>
        organization?.Domains.Any(d =>
            d.VerifiedAt is not null && d.LapsedAt is null && NormalizeDomain(d.Domain) == domain) == true;

    private static bool HasVerified(Organization organization, string domain) =>
        organization.Domains.Any(d => d.VerifiedAt is not null && NormalizeDomain(d.Domain) == domain);

    /// <summary>
    /// Whether a connection may adopt the existing account <paramref name="account"/> by its address.
    /// <see cref="EvaluateAsync"/> would have to answer <see cref="Standing.Vouches"/>, and an organisation's own
    /// connection must not be reaching for an account that belongs to another organisation.
    /// </summary>
    /// <remarks>
    /// An account belongs to another organisation when it has an active, suspended or invited membership of one,
    /// or its <see cref="AuthUser.OrganizationId"/> tag is anything other than this organisation's id or the
    /// legacy value it was migrated from. A domain this organisation has verified, and whose claim has not lapsed,
    /// lifts that; an invitation to this organisation does not. A connection that belongs to no organisation is not asked. When the
    /// organisations or the memberships cannot be read, the answer is no.
    /// </remarks>
    public static async Task<Adoption> MayAdoptAsync(
        IOrganizationStore organizations,
        IOrganizationMembershipStore memberships,
        string connectionId,
        string? connectionOrganizationId,
        IReadOnlyCollection<string>? allowedDomains,
        string emailDomain,
        AuthUser account,
        ILogger logger,
        CancellationToken ct = default)
    {
        var organizationScoped = !string.IsNullOrWhiteSpace(connectionOrganizationId);
        var domain = NormalizeDomain(emailDomain);

        if (!organizationScoped && Lists(allowedDomains, domain))
            return Adoption.Trusted;

        // One listing for the whole adoption.
        var all = await ListAsync(organizations, domain, logger, ct);
        if (all is null || Decide(all, connectionOrganizationId, domain) != Standing.Vouches)
            return Adoption.Refused;

        if (!organizationScoped)
            return Adoption.Trusted;

        try
        {
            var own = all.FirstOrDefault(o => string.Equals(o.Id, connectionOrganizationId, StringComparison.Ordinal));
            if (HoldsToday(own, domain))
                return Adoption.Trusted;

            var held = await memberships.ListByUserAsync(account.Id, ct);
            var memberElsewhere = held.Any(m =>
                !string.Equals(m.OrganizationId, connectionOrganizationId, StringComparison.Ordinal)
                && m.Status is MembershipStatus.Active or MembershipStatus.Suspended or MembershipStatus.Invited);
            if (!memberElsewhere && !IsTaggedElsewhere(account.OrganizationId, connectionOrganizationId!, own, all))
                return Adoption.ForItsOrganizationOnly;

            logger.LogWarning(
                "Connection {ConnectionId} may not adopt account {UserId}: the account belongs to another "
                + "organization and organization {OrganizationId} has not verified {Domain}",
                connectionId, account.Id, connectionOrganizationId, domain);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Connection {ConnectionId} may not adopt account {UserId}: which organizations it belongs to "
                + "could not be read",
                connectionId, account.Id);
        }

        return Adoption.Refused;
    }

    // A tag is this organisation's when it is its id, or its legacy value and nobody else's id or legacy
    // value. Every other tag is another party's, whether or not an organisation answers to it.
    private static bool IsTaggedElsewhere(
        string? tag, string organizationId, Organization? own, IReadOnlyList<Organization> all) =>
        !string.IsNullOrWhiteSpace(tag)
        && !string.Equals(tag, organizationId, StringComparison.Ordinal)
        && (own is null
            || !LegacyOrganizationValue.Matches(own, tag)
            || all.Any(o => !string.Equals(o.Id, organizationId, StringComparison.Ordinal)
                && (string.Equals(o.Id, tag, StringComparison.Ordinal)
                    || LegacyOrganizationValue.Matches(o, tag))));

    /// <summary>
    /// True when the upstream says in so many words that the address is not verified. An absent or
    /// unreadable claim is not that.
    /// </summary>
    public static bool IsExplicitlyUnverified(object? emailVerifiedClaim) =>
        emailVerifiedClaim is bool value
            ? !value
            : bool.TryParse(emailVerifiedClaim?.ToString(), out var parsed) && !parsed;

    // Trimmed first: callers pass the text after the last @ as the provider sent it.
    private static string NormalizeDomain(string domain) =>
        EmailDomain.Normalize(domain.Trim().TrimEnd('.'));
}
