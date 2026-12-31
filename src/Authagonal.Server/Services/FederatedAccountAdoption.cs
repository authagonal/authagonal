using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Endpoints;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// What one sign-in through a company connection may do with an account that already has the address it asserts. The
/// OIDC callback and the SAML ACS ask the same thing, at two moments: a login never seen before wants to be attached
/// to the account, and one already on it signs in to an account a directory has moved to the address
/// (<see cref="MovedAddress"/>).
/// </summary>
/// <param name="protocol">"OIDC" or "SAML", for the log.</param>
/// <param name="provider">The provider name of this connection's logins, <c>oidc:{id}</c> or <c>saml:{id}</c>.</param>
/// <param name="domainAllowed">The connection's <c>AllowedDomains</c> lists the address's domain.</param>
/// <param name="linksByAddress">The connection attaches itself to accounts without listing their domain.</param>
/// <param name="email">The address asserted, in lower case.</param>
/// <param name="disownedAsync">Whether the provider says the address is not verified. It may ask the provider, so it
/// is asked only where the answer decides something.</param>
internal sealed class FederatedAccountAdoption(
    string protocol,
    string connectionId,
    string? connectionOrganizationId,
    string provider,
    IReadOnlyCollection<string>? allowedDomains,
    bool domainAllowed,
    bool linksByAddress,
    string email,
    string emailDomain,
    Func<Task<bool>> disownedAsync,
    IUserStore users,
    IOrganizationStore organizations,
    IOrganizationMembershipStore memberships,
    ISsoDomainStore routes,
    SignInRuleService rules,
    IGrantStore grants,
    IRevokedTokenStore? revokedTokens,
    ILogger logger)
{
    private const string BelongsToAnAccount =
        "This email already belongs to an account. Contact your administrator to link it.";

    /// <param name="Adoption">What the connection is trusted for, where it may adopt the account.</param>
    /// <param name="Refusal">What the browser is told where it may not, else null.</param>
    /// <param name="Evicted">The logins of other connections that adopting the account takes off it.</param>
    internal sealed record Decision(
        FederatedDomainTrust.Adoption Adoption, string? Refusal, IReadOnlyList<ExternalLoginInfo> Evicted);

    /// <summary>
    /// Whether a login never seen before may be attached to <paramref name="account"/>, which has the address asserted.
    /// Nothing is written. A refusal is logged.
    /// </summary>
    /// <remarks>
    /// The connection must be explicitly authorised for the address's domain: AllowedDomains vouches that the provider
    /// owns it, and an OIDC connection may be set to link by address without. email_verified is the provider's own word
    /// and is not enough to be given an account that exists already.
    /// </remarks>
    public async Task<Decision> DecideAsync(AuthUser account, CancellationToken ct)
    {
        if (!domainAllowed && !linksByAddress)
        {
            logger.LogWarning("{Protocol} login rejected: email {Email} matches an existing account but connection {ConnectionId} is not authorised for its domain", protocol, email, connectionId);
            return Refused(BelongsToAnAccount);
        }

        // Adoption also needs an upstream that has not disowned the address, a connection that may speak for its
        // domain given which organisation has verified it, and, for an organisation's own connection, an account that
        // is not another organisation's.
        var disowned = await disownedAsync();
        var adoption = disowned
            ? FederatedDomainTrust.Adoption.Refused
            : await FederatedDomainTrust.MayAdoptAsync(
                organizations, memberships, connectionId, connectionOrganizationId,
                allowedDomains, emailDomain, account, logger, ct);
        if (adoption == FederatedDomainTrust.Adoption.Refused)
        {
            logger.LogWarning("{Protocol} adoption rejected: connection {ConnectionId} may not adopt the existing account for {Email} (upstream disowned the address: {Denied})", protocol, connectionId, email, disowned);
            return Refused(BelongsToAnAccount);
        }

        // AllowedDomains (and more so AutoLinkExistingByEmail) is this connection's own claim about which domains it
        // speaks for, and adoption is the step that hands it a pre-existing account — so a claim is not enough when
        // the routing table says the domain belongs to someone else. The same gate as where each endpoint creates an
        // account, whichever connection created this one.
        var adoptDomain = email.Split('@').Last().ToLowerInvariant();
        var owner = await FederatedDomainTrust.RouteOfAsync(routes, adoptDomain, ct);
        if (owner is not null && !string.Equals(owner.ConnectionId, connectionId, StringComparison.Ordinal))
        {
            logger.LogWarning(
                "{Protocol} adoption rejected: domain {Domain} is routed to connection {Owner}, not {ConnectionId}",
                protocol, adoptDomain, owner.ConnectionId, connectionId);
            return Refused("This email domain is managed by a different identity provider. Contact your administrator.");
        }

        // The check above asks whether this connection owns the domain. It cannot ask who else can already sign in to
        // this account: a login attached before the domain had a route at all passed every check of its day. See
        // FederationAdoptionPolicy.
        var foreign = FederationAdoptionPolicy.ForeignBindings(await users.GetLoginsAsync(account.Id, ct), provider);
        switch (FederationAdoptionPolicy.Evaluate(domainAllowed || owner is not null, foreign.Count))
        {
            case FederationAdoptionPolicy.Decision.Refuse:
                logger.LogWarning(
                    "{Protocol} adoption rejected: account {Email} carries {Count} federation binding(s) from "
                    + "other connection(s) and {ConnectionId} is not the authority for domain {Domain}",
                    protocol, email, foreign.Count, connectionId, adoptDomain);
                return Refused("This email already belongs to an account linked to a different identity provider. "
                    + "Contact your administrator.");

            case FederationAdoptionPolicy.Decision.EvictForeignBindingsThenAdopt:
                return new Decision(adoption, null, foreign);

            default:
                return new Decision(adoption, null, []);
        }
    }

    /// <summary>Takes off the account the logins that adopting it, as <paramref name="decided"/>, does not leave.</summary>
    public async Task EvictAsync(Decision decided, CancellationToken ct)
    {
        foreach (var stale in decided.Evicted)
        {
            logger.LogWarning(
                "{Protocol} adoption evicting federation binding {Provider} from account {Email}: "
                + "connection {ConnectionId} is the authority for domain {Domain}",
                protocol, stale.Provider, email, connectionId, emailDomain);
            await users.RemoveLoginAsync(stale.UserId, stale.Provider, stale.ProviderKey, ct);
        }
    }

    /// <summary>
    /// For a login already on <paramref name="account"/>, which a directory moved to an address nobody has proven
    /// since. Where this sign-in proves it, the mark is taken off, every way to sign in on the account is kept, and the
    /// account is returned as it now stands. Otherwise nothing is written and the browser is told <c>Error</c>.
    /// </summary>
    /// <remarks>
    /// It proves the address wherever a login never seen before, from the same connection and asserting the same
    /// address, could adopt the account now, and wherever a later sign-in records its address as accepted. The second
    /// lets in what the first does not for a connection that neither lists the domain nor links by address: one whose
    /// organization has verified the domain, and one with no organization and no AllowedDomains, at a domain that no
    /// organization has verified and that is not routed to another connection. For the latter nothing but the provider's
    /// word stands behind the address, also where an OIDC provider does not say whether it verified it, so a login of
    /// its already on the account opens one that it could not be given.
    /// </remarks>
    /// <param name="writeError">The error for an account that changed while this was being written.</param>
    public async Task<(AuthUser? Account, string? Error, string? Description)> OpenMovedAsync(
        AuthUser account, string writeError, CancellationToken ct)
    {
        if (!await ProvesAddressAsync(account, ct))
        {
            logger.LogWarning(
                "{Protocol} login of user {UserId} through connection {ConnectionId} refused: a directory changed the "
                + "account's address and this sign-in does not prove the new one", protocol, account.Id, connectionId);
            var (code, message) = await MovedAddress.RefusalAsync(
                account, MovedAddress.CompanyLoginMessage, routes, rules, ct);
            return (null, code, message);
        }

        // The move ended the account's grants after it was stored. One it left behind, by failing there or because it was
        // being redeemed just then, counts again once the mark is off, so they are ended first: where that fails, the
        // mark stays and the next sign-in does it again. Nobody could sign in since the move, so nobody loses one of
        // theirs. The password links mailed to the new address stay, as an invitation is one.
        await FederatedAdoptionReset.RevokeAllButMailedPasswordLinksAsync(account.Id, grants, revokedTokens, logger, ct);

        // On the account as stored, and only while it has this address: moved again meanwhile, it keeps the mark. The
        // stamp is another where somebody new has proven the address meanwhile, or is about to: this login goes, or
        // has gone, with everything else from before.
        var startedAfresh = false;
        var (outcome, current) = await FederatedSignInWrite.ApplyAsync(users, account, stored =>
        {
            startedAfresh = !AuthEndpoints.SameStamp(stored.SecurityStamp, account.SecurityStamp);
            if (startedAfresh || !MovedAddress.Clear(stored))
                return false;
            stored.UpdatedAt = DateTimeOffset.UtcNow;
            return true;
        }, ct);
        if (current is null || startedAfresh)
        {
            logger.LogWarning("{Protocol} login for user {UserId} stopped while its address was being proven: {Outcome}", protocol, account.Id, outcome);
            return (null, writeError, FederatedSignInWrite.Stopped(outcome));
        }

        return (current, null, null);
    }

    private async Task<bool> ProvesAddressAsync(AuthUser account, CancellationToken ct) =>
        string.Equals(account.Email, email, StringComparison.OrdinalIgnoreCase)
        && ((await FederatedDomainTrust.MayRecordLaterSignInAsync(
                rules, organizations, routes, connectionId, connectionOrganizationId, allowedDomains, emailDomain, logger, ct)
                && !await disownedAsync())
            || await DecideAsync(account, ct) is { Refusal: null });

    private static Decision Refused(string description) =>
        new(FederatedDomainTrust.Adoption.Refused, description, []);
}
