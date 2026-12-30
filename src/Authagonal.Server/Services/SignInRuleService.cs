using System.Security.Claims;
using System.Text.Json.Serialization;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol;

namespace Authagonal.Server.Services;

/// <summary>
/// Finds the <see cref="OrganizationSignInRules"/> that hold an email address and judges a sign-in against
/// it: the one place every way in asks whether a method is allowed, and the answer of the anonymous
/// <c>GET /api/auth/sign-in-methods</c> lookup.
/// </summary>
/// <remarks>
/// <para>
/// <b>Finding.</b> An address is held by the rule of the organisation whose verified domain is the longest
/// match for the address's domain, walking up its labels: <c>p@eng.acme.com</c> is held by a verified
/// <c>eng.acme.com</c> before a verified <c>acme.com</c>. Only an organisation that has a rule takes part,
/// and only through a domain it has verified; whether the organisation is enabled does not matter. The
/// organisations are read through <see cref="SignInRuleSnapshots"/>, so a sign-in reads no organisation
/// store until the snapshot ages out, and none at all after that while no organisation has a rule.
/// </para>
/// <para>
/// <b>Judging.</b> No rule: allowed. A method not in the rule's methods: <see cref="SignInRuleOutcome.NotAllowed"/>.
/// A connection in the rule's tenant pins whose token carries no <c>tid</c>, or one not in its list
/// (compared ignoring case), and a connection in its hosted-domain pins whose token carries no <c>hd</c>, or
/// one that is not a verified domain of the organisation: <see cref="SignInRuleOutcome.NotManaged"/>.
/// Otherwise allowed. Tenants are given in the rule, never looked up.
/// </para>
/// <para>
/// <b>Wording.</b> A refusal carries a code (<see cref="NotAllowedError"/> or <see cref="NotManagedError"/>),
/// an English sentence for <c>error_description</c> (<see cref="SignInRuleMessages"/>), and the methods the
/// rule allows, each with the display name of its connection read from the OIDC and SAML connection stores.
/// Those stores are read only for a refusal or a lookup, never for an allowed sign-in.
/// </para>
/// <para>
/// Scoped, like the stores it reads, which a multi-tenant host resolves per request. Every method is safe to
/// call for an address under no rule, and answers as if rules did not exist.
/// </para>
/// </remarks>
public sealed class SignInRuleService(
    IOrganizationStore organizations,
    IOidcProviderStore oidcConnections,
    ISamlProviderStore samlConnections,
    ITenantContext tenant,
    SignInRuleSnapshots snapshots)
{
    /// <summary>The refusal code for a method the rule does not allow.</summary>
    public const string NotAllowedError = "sign_in_method_not_allowed";

    /// <summary>The refusal code for an allowed connection whose token is not from the pinned tenant or hosted domain.</summary>
    public const string NotManagedError = "sign_in_account_not_managed";

    /// <summary>
    /// The rule that holds <paramref name="email"/>, or null when none does (no organisation has verified the
    /// address's domain or a parent of it, none that has has a rule, or the address has no domain).
    /// </summary>
    public async Task<SignInRuleMatch?> FindAsync(string? email, CancellationToken ct = default)
    {
        var domain = DomainOf(email);
        if (domain is null)
            return null;

        var snapshot = await snapshots.GetAsync(organizations, tenant, ct).ConfigureAwait(false);
        return snapshot.IsEmpty ? null : snapshot.Find(domain);
    }

    /// <summary>
    /// The id of the organisation whose verified domain is the longest match for <paramref name="email"/>'s
    /// domain, whether or not it has a rule or is enabled; null when nobody has verified that domain or a parent
    /// of it, or the address has no domain. From the same snapshot as the rules, so a domain verified on this
    /// process counts at once and one verified on another within the snapshot's age.
    /// </summary>
    public async Task<string?> DomainHolderAsync(string? email, CancellationToken ct = default) =>
        DomainOf(email) is { } domain
            ? (await snapshots.GetAsync(organizations, tenant, ct).ConfigureAwait(false)).HolderOf(domain)
            : null;

    /// <summary>
    /// <see cref="DomainHolderAsync"/> for admitting somebody: null as well where the claim that holds the address's
    /// domain has lapsed (<see cref="OrganizationDomain.LapsedAt"/>).
    /// </summary>
    internal async Task<string?> AdmittingDomainHolderAsync(string? email, CancellationToken ct = default) =>
        DomainOf(email) is { } domain
            ? (await snapshots.GetAsync(organizations, tenant, ct).ConfigureAwait(false)).AdmittingHolderOf(domain)
            : null;

    /// <summary>
    /// <see cref="SignInRuleSnapshot.VerifiedClaimOn"/>, from the snapshot the rules are judged by, so up to its age
    /// out of date.
    /// </summary>
    internal async Task<(string OrganizationId, bool Lapsed)?> VerifiedClaimAsync(string domain, CancellationToken ct) =>
        (await snapshots.GetAsync(organizations, tenant, ct).ConfigureAwait(false)).VerifiedClaimOn(domain);

    /// <summary>
    /// Whether the person at <paramref name="email"/> may sign in by <paramref name="method"/>, and when not,
    /// why, in words.
    /// </summary>
    /// <param name="email">The address the rule is found by: the stored user's, or the one the sign-in carries
    /// when there is no user yet.</param>
    /// <param name="method"><see cref="OrganizationSignInRules.Password"/>, <see cref="OrganizationSignInRules.Passkey"/>,
    /// or the id of the OIDC or SAML connection the sign-in came through.</param>
    /// <param name="tenantId">The token's <c>tid</c> claim, for a connection with a tenant pin; null when absent.</param>
    /// <param name="hostedDomain">The token's <c>hd</c> claim, for a connection with a hosted-domain pin; null when absent.</param>
    public Task<SignInRuleDecision> EvaluateAsync(
        string? email, string method, string? tenantId = null, string? hostedDomain = null, CancellationToken ct = default) =>
        EvaluateCoreAsync(email, method, tenantId, hostedDomain, connectionOrganizationId: null, ct);

    /// <summary>
    /// <see cref="EvaluateAsync"/> for a sign-in through a connection the caller has loaded. A connection the
    /// rule's organisation cannot use, one since moved to another organisation, is a method the rule does not allow.
    /// </summary>
    internal Task<SignInRuleDecision> EvaluateConnectionAsync(
        string? email, string connectionId, string? connectionOrganizationId,
        string? tenantId = null, string? hostedDomain = null, CancellationToken ct = default) =>
        EvaluateCoreAsync(email, ConnectionMethod(connectionId), tenantId, hostedDomain, connectionOrganizationId, ct);

    private async Task<SignInRuleDecision> EvaluateCoreAsync(
        string? email, string method, string? tenantId, string? hostedDomain, string? connectionOrganizationId,
        CancellationToken ct)
    {
        var rule = await FindAsync(email, ct).ConfigureAwait(false);
        if (rule is null)
            return SignInRuleDecision.NoRule;

        var outcome = UsableBy(connectionOrganizationId, rule.OrganizationId)
            ? Judge(rule, method, tenantId, hostedDomain)
            : SignInRuleOutcome.NotAllowed;
        if (outcome == SignInRuleOutcome.Allowed)
            return SignInRuleDecision.AllowedBy(rule);

        var allowed = await DescribeAllowedMethodsAsync(rule, ct).ConfigureAwait(false);
        if (outcome == SignInRuleOutcome.NotAllowed)
            return SignInRuleDecision.Refused(rule, outcome, NotAllowedError, SignInRuleMessages.NotAllowed(allowed), allowed);

        // Not managed: the method is one the rule allows, so telling them to use it would not help (they just
        // did). The sentence names the account to use instead.
        var name = allowed.FirstOrDefault(m => m.Id == method)?.Name
            ?? await ConnectionNameAsync(method, ct).ConfigureAwait(false)
            ?? method;
        return SignInRuleDecision.Refused(rule, outcome, NotManagedError, SignInRuleMessages.NotManaged(name), allowed);
    }

    /// <summary>
    /// What registration answers for <paramref name="email"/> (D-7's registration, then D-9): the rule first, then
    /// the tenant-level connections' registration domains.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A rule that leaves password out sends the address to its one external connection when it allows exactly
    /// one (counted among the methods <see cref="DescribeAllowedMethodsAsync"/> lists, so a connection the stores
    /// no longer hold does not count), and refuses it otherwise. A rule that allows password decides on its own:
    /// the address registers, whatever registration domains say.
    /// </para>
    /// <para>
    /// Under no rule, <see cref="FindRegistrationConnectionAsync"/> decides: the address is sent to the connection
    /// that lists its domain, or registers when none does. With no rule and no registration domains anywhere the
    /// answer is always <see cref="SignInRuleRegistration.Open"/>.
    /// </para>
    /// </remarks>
    public async Task<SignInRuleRegistration> EvaluateRegistrationAsync(string? email, CancellationToken ct = default)
    {
        var decision = await EvaluateAsync(email, OrganizationSignInRules.Password, ct: ct).ConfigureAwait(false);
        if (!decision.IsAllowed)
        {
            var external = decision.AllowedMethods
                .Where(m => m.Type is SignInMethodOption.Oidc or SignInMethodOption.Saml)
                .ToList();
            return external.Count == 1
                ? SignInRuleRegistration.SendTo(external[0])
                : SignInRuleRegistration.Refused(decision);
        }

        if (decision.Rule is not null)
            return SignInRuleRegistration.Open;

        var connection = await FindRegistrationConnectionAsync(email, ct).ConfigureAwait(false);
        return connection is null ? SignInRuleRegistration.Open : SignInRuleRegistration.SendTo(connection);
    }

    /// <summary>
    /// The tenant-level connection whose <c>RegistrationDomains</c> lists <paramref name="email"/>'s domain or a
    /// parent of it (D-9), or null when none does.
    /// </summary>
    /// <remarks>
    /// The longest match wins, as it does for verified domains: <c>s@student.northfield.edu.au</c> goes to a
    /// connection listing <c>student.northfield.edu.au</c> before one listing <c>northfield.edu.au</c>. Two connections
    /// listing the same domain are a configuration the admin API does not refuse; the OIDC connection is taken
    /// before the SAML one, and among each the lowest connection id, so the answer does not move between
    /// requests. An organisation's own connection never takes part, whatever its stored row says.
    /// </remarks>
    public async Task<SignInMethodOption?> FindRegistrationConnectionAsync(string? email, CancellationToken ct = default)
    {
        var domain = DomainOf(email);
        if (domain is null)
            return null;

        var oidc = (await oidcConnections.GetAllAsync(ct).ConfigureAwait(false))
            .Where(c => string.IsNullOrWhiteSpace(c.OrganizationId) && c.RegistrationDomains is { Count: > 0 })
            .OrderBy(c => c.ConnectionId, StringComparer.Ordinal)
            .ToList();
        var saml = (await samlConnections.GetAllAsync(ct).ConfigureAwait(false))
            .Where(c => string.IsNullOrWhiteSpace(c.OrganizationId) && c.RegistrationDomains is { Count: > 0 })
            .OrderBy(c => c.ConnectionId, StringComparer.Ordinal)
            .ToList();
        if (oidc.Count == 0 && saml.Count == 0)
            return null;

        foreach (var candidate in DomainAndParents(domain))
        {
            if (oidc.FirstOrDefault(c => Lists(c.RegistrationDomains, candidate)) is { } o)
                return new SignInMethodOption { Id = o.ConnectionId, Type = SignInMethodOption.Oidc, Name = NameOr(o.ConnectionName, o.ConnectionId) };
            if (saml.FirstOrDefault(c => Lists(c.RegistrationDomains, candidate)) is { } s)
                return new SignInMethodOption { Id = s.ConnectionId, Type = SignInMethodOption.Saml, Name = NameOr(s.ConnectionName, s.ConnectionId) };
        }

        return null;

        static bool Lists(IEnumerable<string> domains, string candidate) =>
            domains.Any(d => !string.IsNullOrWhiteSpace(d)
                && string.Equals(OrganizationDomain.Normalize(d), candidate, StringComparison.Ordinal));
    }

    /// <summary>
    /// The anonymous lookup's answer for <paramref name="email"/>: whether a rule holds it and, when one does,
    /// the methods it allows. An address under no rule, or one with no domain, answers unrestricted with no
    /// methods. Tells nothing of whether an account exists: only the address's domain is read.
    /// </summary>
    public async Task<SignInMethodsResponse> GetSignInMethodsAsync(string? email, CancellationToken ct = default)
    {
        var rule = await FindAsync(email, ct).ConfigureAwait(false);
        return rule is null
            ? new SignInMethodsResponse { Restricted = false, Methods = [] }
            : new SignInMethodsResponse { Restricted = true, Methods = await DescribeAllowedMethodsAsync(rule, ct).ConfigureAwait(false) };
    }

    /// <summary>
    /// The methods <paramref name="rule"/> allows, as the lookup and a refusal list them: its connections first,
    /// in the rule's order, then the passkey, then password last. A connection the stores no longer hold, or
    /// one that now belongs to another organisation, is left out: there is no button it could be.
    /// </summary>
    public async Task<IReadOnlyList<SignInMethodOption>> DescribeAllowedMethodsAsync(SignInRuleMatch rule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rule);

        var result = new List<SignInMethodOption>();
        foreach (var method in rule.Methods)
        {
            if (method is OrganizationSignInRules.Password or OrganizationSignInRules.Passkey
                // No session through such a connection satisfies the rule, so there is no button it could be.
                || ConnectionMethod(method) != method)
                continue;

            if (await oidcConnections.GetAsync(method, ct).ConfigureAwait(false) is { } oidc)
            {
                if (UsableBy(oidc.OrganizationId, rule.OrganizationId))
                {
                    result.Add(new SignInMethodOption { Id = method, Type = SignInMethodOption.Oidc, Name = NameOr(oidc.ConnectionName, method) });
                    continue;
                }
            }

            if (await samlConnections.GetAsync(method, ct).ConfigureAwait(false) is { } saml
                && UsableBy(saml.OrganizationId, rule.OrganizationId))
                result.Add(new SignInMethodOption { Id = method, Type = SignInMethodOption.Saml, Name = NameOr(saml.ConnectionName, method) });
        }

        if (rule.Allows(OrganizationSignInRules.Passkey))
            result.Add(new SignInMethodOption { Id = OrganizationSignInRules.Passkey, Type = SignInMethodOption.PasskeyType, Name = "Passkey" });
        if (rule.Allows(OrganizationSignInRules.Password))
            result.Add(new SignInMethodOption { Id = OrganizationSignInRules.Password, Type = SignInMethodOption.PasswordType, Name = "Email and password" });

        return result;
    }

    /// <summary>
    /// Discards this tenant's snapshot on this process, so the next sign-in reads the organisation store again.
    /// The organisation operations call it after every write that can change which rule holds an address; a host
    /// writing <see cref="IOrganizationStore"/> by another route calls it too, or waits out the snapshot's age.
    /// </summary>
    public void Invalidate() => snapshots.Drop(tenant);

    /// <summary>
    /// The <see cref="OidcSubject.SignInMethod"/> of a token an administrator minted for a user
    /// (<c>POST /api/v1/token</c>). Such a token's refreshes are not checked against the rule (D-5, D-6); the
    /// exemption is made where a refresh is resolved, not here. Never set on a cookie. A value no connection is
    /// seeded under (<see cref="IsReservedMethodId"/>), because a connection id is a session's sign-in method too.
    /// </summary>
    public const string AdminSignInMethod = "urn:authagonal:admin-token";

    /// <summary>
    /// Whether <paramref name="id"/> is a mark only this server writes: <see cref="AdminSignInMethod"/>, or one
    /// <see cref="ConnectionMethod"/> makes. No connection is seeded under one.
    /// </summary>
    public static bool IsReservedMethodId(string? id) =>
        string.Equals(id, AdminSignInMethod, StringComparison.OrdinalIgnoreCase)
        || (id is not null && id.StartsWith(ConnectionMethodPrefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The sign-in method a session through the connection <paramref name="connectionId"/> carries: the id,
    /// unless it is <c>password</c> or <c>passkey</c>, which a rule's method list already means the built-in
    /// method by. Such a connection's sessions carry a mark no list names, so a rule refuses them.
    /// </summary>
    public static string ConnectionMethod(string connectionId) =>
        string.Equals(connectionId, OrganizationSignInRules.Password, StringComparison.OrdinalIgnoreCase)
        || string.Equals(connectionId, OrganizationSignInRules.Passkey, StringComparison.OrdinalIgnoreCase)
            ? ConnectionMethodPrefix + connectionId.ToLowerInvariant()
            : connectionId;

    /// <summary>The most characters a domain name has (RFC 1035).</summary>
    private const int MaxDomainLength = 253;

    private const string ConnectionMethodPrefix = "urn:authagonal:connection:";

    /// <summary>
    /// Whether any organisation of this tenant has a rule, from the snapshot: false means every address
    /// answers <see cref="SignInRuleDecision.NoRule"/>, so a caller can skip reading what it would judge.
    /// </summary>
    public async Task<bool> AnyRuleAsync(CancellationToken ct = default) =>
        !(await snapshots.GetAsync(organizations, tenant, ct).ConfigureAwait(false)).IsEmpty;

    /// <summary>
    /// The method a session or subject counts as (D-5): its recorded <paramref name="signInMethod"/>; for one
    /// from before methods were recorded, the connection of its <paramref name="upstreamConnectionId"/> when it
    /// has one, else <see cref="OrganizationSignInRules.Password"/>.
    /// </summary>
    public static string SessionMethod(string? signInMethod, string? upstreamConnectionId) =>
        !string.IsNullOrWhiteSpace(signInMethod) ? signInMethod
        : !string.IsNullOrWhiteSpace(upstreamConnectionId) ? ConnectionMethod(upstreamConnectionId)
        : OrganizationSignInRules.Password;

    /// <summary>
    /// D-6's re-check of a cookie session: whether the person at <paramref name="email"/> may still be signed in
    /// the way <paramref name="session"/> records (<see cref="CookieSignInHelper.SignInMethodClaim"/>, counted as
    /// <see cref="SessionMethod"/> says), with the <c>tid</c> and <c>hd</c> its federated sign-in carried as
    /// <c>federated:tid</c> and <c>federated:hd</c>.
    /// </summary>
    /// <param name="email">The stored user's address, which is what the rule is found by.</param>
    public Task<SignInRuleDecision> EvaluateSessionAsync(string? email, ClaimsPrincipal session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return EvaluateAsync(
            email,
            SessionMethod(session.FindFirstValue(CookieSignInHelper.SignInMethodClaim), session.FindFirstValue(UpstreamConnectionClaim)),
            session.FindFirstValue(FederatedTenantIdClaimType),
            session.FindFirstValue(FederatedHostedDomainClaimType),
            ct);
    }

    /// <summary>
    /// D-6's re-check of a refresh: whether the person at <paramref name="email"/> may still be signed in the way
    /// <paramref name="subject"/> records (<see cref="OidcSubject.SignInMethod"/>, counted as
    /// <see cref="SessionMethod"/> says, from <see cref="OidcSubject.UpstreamConnectionId"/>), with the
    /// <c>tid</c> and <c>hd</c> of its <see cref="OidcSubject.FederationClaims"/>, or where it has none of them
    /// <see cref="OidcSubject.SignInTenantId"/> and <see cref="OidcSubject.SignInHostedDomain"/> (a device grant,
    /// which has no federation claims). Makes no exemption for
    /// <see cref="AdminSignInMethod"/>: the caller does.
    /// </summary>
    /// <param name="email">The stored user's address, which is what the rule is found by.</param>
    public Task<SignInRuleDecision> EvaluateSessionAsync(string? email, OidcSubject subject, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        return EvaluateAsync(
            email,
            SessionMethod(subject.SignInMethod, subject.UpstreamConnectionId),
            subject.FederationClaims?.GetValueOrDefault(TenantIdClaim) ?? subject.SignInTenantId,
            subject.FederationClaims?.GetValueOrDefault(HostedDomainClaim) ?? subject.SignInHostedDomain,
            ct);
    }

    // The names the OIDC callback records them under (OidcEndpoints: `upstream_connection_id`, and every upstream
    // claim as `federated:<name>`), which UserStoreOidcSubjectResolver strips into OidcSubject.FederationClaims.
    private const string UpstreamConnectionClaim = "upstream_connection_id";
    private const string FederatedClaimPrefix = "federated:";
    private const string TenantIdClaim = "tid";
    private const string HostedDomainClaim = "hd";

    /// <summary>The cookie claim holding the <c>tid</c> a federated sign-in carried.</summary>
    internal const string FederatedTenantIdClaimType = FederatedClaimPrefix + TenantIdClaim;

    /// <summary>The cookie claim holding the <c>hd</c> a federated sign-in carried.</summary>
    internal const string FederatedHostedDomainClaimType = FederatedClaimPrefix + HostedDomainClaim;

    /// <summary>
    /// D-3's judgement of one sign-in against a rule that holds it, with nothing read: the outcome alone.
    /// </summary>
    public static SignInRuleOutcome Judge(SignInRuleMatch rule, string method, string? tenantId, string? hostedDomain)
    {
        ArgumentNullException.ThrowIfNull(rule);

        if (string.IsNullOrEmpty(method) || !rule.Allows(method))
            return SignInRuleOutcome.NotAllowed;

        if (rule.TenantPins.TryGetValue(method, out var tenants))
        {
            var tid = tenantId?.Trim();
            if (string.IsNullOrEmpty(tid) || !tenants.Contains(tid))
                return SignInRuleOutcome.NotManaged;
        }

        if (rule.HostedDomainPins.Contains(method))
        {
            var hd = hostedDomain is null ? "" : OrganizationDomain.Normalize(hostedDomain);
            if (hd.Length == 0 || !rule.VerifiedDomains.Contains(hd))
                return SignInRuleOutcome.NotManaged;
        }

        return SignInRuleOutcome.Allowed;
    }

    /// <summary>
    /// The domain a rule is found by: the part of <paramref name="email"/> after its last <c>@</c>, normalised as
    /// <see cref="OrganizationDomain.Normalize"/> normalises a claimed domain; null when there is none.
    /// </summary>
    public static string? DomainOf(string? email)
    {
        var domain = EmailDomain.Of(email);
        if (domain is null)
            return null;
        // The user stores look an address up by ToUpperInvariant, which reads some letters (the long s, U+017F) as
        // an ASCII one that lowercasing alone leaves as they are. Fold as far as they do, or such a spelling
        // finds the account and no rule.
        domain = OrganizationDomain.Normalize(domain.ToUpperInvariant());
        return domain.Length == 0 ? null : domain;
    }

    /// <summary>
    /// <paramref name="domain"/> and each parent of it, longest first: <c>a.b.c</c>, <c>b.c</c>, <c>c</c>. Those
    /// longer than a domain name can be are left out, as nothing can list one; the walk is bounded whatever the
    /// address holds.
    /// </summary>
    public static IEnumerable<string> DomainAndParents(string domain)
    {
        var candidate = domain;
        if (candidate.Length > MaxDomainLength)
        {
            var first = candidate.IndexOf('.', candidate.Length - MaxDomainLength - 1);
            candidate = first < 0 ? "" : candidate[(first + 1)..];
        }

        while (candidate.Length > 0)
        {
            yield return candidate;
            var dot = candidate.IndexOf('.');
            if (dot < 0)
                yield break;
            candidate = candidate[(dot + 1)..];
        }
    }

    private async Task<string?> ConnectionNameAsync(string connectionId, CancellationToken ct)
    {
        if (await oidcConnections.GetAsync(connectionId, ct).ConfigureAwait(false) is { } oidc)
            return NameOr(oidc.ConnectionName, connectionId);
        if (await samlConnections.GetAsync(connectionId, ct).ConfigureAwait(false) is { } saml)
            return NameOr(saml.ConnectionName, connectionId);
        return null;
    }

    private static bool UsableBy(string? connectionOrganizationId, string organizationId) =>
        string.IsNullOrWhiteSpace(connectionOrganizationId) || string.Equals(connectionOrganizationId, organizationId, StringComparison.Ordinal);

    private static string NameOr(string? name, string fallback) => string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
}

/// <summary>The rule that holds an address: a copy of one organisation's <see cref="OrganizationSignInRules"/>, as found.</summary>
public sealed class SignInRuleMatch
{
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> NoPins =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);

    private SignInRuleMatch(
        string organizationId,
        IReadOnlyList<string> methods,
        IReadOnlyDictionary<string, IReadOnlySet<string>> tenantPins,
        IReadOnlySet<string> hostedDomainPins,
        IReadOnlySet<string> verifiedDomains)
    {
        OrganizationId = organizationId;
        Methods = methods;
        TenantPins = tenantPins;
        HostedDomainPins = hostedDomainPins;
        VerifiedDomains = verifiedDomains;
    }

    /// <summary>The organisation whose rule it is.</summary>
    public string OrganizationId { get; }

    /// <summary>The allowed method ids, in the rule's order.</summary>
    public IReadOnlyList<string> Methods { get; }

    /// <summary>Connection id to the tenant ids (<c>tid</c>) it admits, compared ignoring case.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> TenantPins { get; }

    /// <summary>Connection ids admitted only for a token whose <c>hd</c> is one of <see cref="VerifiedDomains"/>.</summary>
    public IReadOnlySet<string> HostedDomainPins { get; }

    /// <summary>Every domain the organisation has verified, normalised.</summary>
    public IReadOnlySet<string> VerifiedDomains { get; }

    /// <summary>Whether <paramref name="method"/> is one of <see cref="Methods"/> (ordinal).</summary>
    public bool Allows(string method) => Methods.Contains(method, StringComparer.Ordinal);

    /// <summary>A copy of <paramref name="rule"/>, so a later change to the stored organisation cannot reach it.</summary>
    internal static SignInRuleMatch From(string organizationId, OrganizationSignInRules rule, IReadOnlySet<string> verifiedDomains)
    {
        var methods = (rule.Methods ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var tenantPins = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var (connectionId, tenants) in rule.TenantPins ?? [])
        {
            if (string.IsNullOrWhiteSpace(connectionId))
                continue;
            // A pin with no tenant admits nobody (the admin API refuses one; a store may still hold it).
            tenantPins[connectionId.Trim()] = (tenants ?? [])
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        var hostedDomainPins = (rule.HostedDomainPins ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .ToHashSet(StringComparer.Ordinal);

        return new SignInRuleMatch(
            organizationId,
            methods,
            tenantPins.Count == 0 ? NoPins : tenantPins,
            hostedDomainPins,
            verifiedDomains.ToHashSet(StringComparer.Ordinal));
    }
}

/// <summary>What <see cref="SignInRuleService.Judge"/> decided.</summary>
public enum SignInRuleOutcome
{
    /// <summary>No rule holds the address, or its rule allows the method.</summary>
    Allowed,

    /// <summary>The rule does not allow the method.</summary>
    NotAllowed,

    /// <summary>The rule allows the connection, but the token is not from a pinned tenant or hosted domain.</summary>
    NotManaged,
}

/// <summary>
/// The answer to whether one sign-in may go ahead, and for a refusal everything a way in answers with:
/// <see cref="Error"/>, <see cref="ErrorDescription"/> and <see cref="AllowedMethods"/>.
/// </summary>
public sealed class SignInRuleDecision
{
    private SignInRuleDecision(
        SignInRuleOutcome outcome, SignInRuleMatch? rule, string? error, string? errorDescription, IReadOnlyList<SignInMethodOption> allowedMethods)
    {
        Outcome = outcome;
        Rule = rule;
        Error = error;
        ErrorDescription = errorDescription;
        AllowedMethods = allowedMethods;
    }

    /// <summary>Allowed, because no rule holds the address.</summary>
    public static SignInRuleDecision NoRule { get; } = new(SignInRuleOutcome.Allowed, null, null, null, []);

    internal static SignInRuleDecision AllowedBy(SignInRuleMatch rule) => new(SignInRuleOutcome.Allowed, rule, null, null, []);

    internal static SignInRuleDecision Refused(
        SignInRuleMatch rule, SignInRuleOutcome outcome, string error, string description, IReadOnlyList<SignInMethodOption> allowed) =>
        new(outcome, rule, error, description, allowed);

    /// <summary>The outcome.</summary>
    public SignInRuleOutcome Outcome { get; }

    /// <summary>True when the sign-in may go ahead.</summary>
    public bool IsAllowed => Outcome == SignInRuleOutcome.Allowed;

    /// <summary>The rule that holds the address; null when none does.</summary>
    public SignInRuleMatch? Rule { get; }

    /// <summary>For a refusal, <see cref="SignInRuleService.NotAllowedError"/> or <see cref="SignInRuleService.NotManagedError"/>; else null.</summary>
    public string? Error { get; }

    /// <summary>For a refusal, the English sentence of <see cref="SignInRuleMessages"/>; else null.</summary>
    public string? ErrorDescription { get; }

    /// <summary>For a refusal, the methods the rule allows (<see cref="SignInRuleService.DescribeAllowedMethodsAsync"/>); else empty.</summary>
    public IReadOnlyList<SignInMethodOption> AllowedMethods { get; }
}

/// <summary>What registration answers for an address: register it, send it to a connection, or refuse it.</summary>
public sealed class SignInRuleRegistration
{
    private SignInRuleRegistration(SignInMethodOption? connection, SignInRuleDecision? refusal)
    {
        Connection = connection;
        Refusal = refusal;
    }

    /// <summary>The address registers as it does without rules.</summary>
    public static SignInRuleRegistration Open { get; } = new(null, null);

    internal static SignInRuleRegistration SendTo(SignInMethodOption connection) => new(connection, null);

    internal static SignInRuleRegistration Refused(SignInRuleDecision refusal) => new(null, refusal);

    /// <summary>True when the address registers.</summary>
    public bool IsOpen => Connection is null && Refusal is null;

    /// <summary>The OIDC or SAML connection the address is sent to, answered as that connection's <c>sso_required</c>; else null.</summary>
    public SignInMethodOption? Connection { get; }

    /// <summary>The rule's refusal, answered as password login's 403; else null.</summary>
    public SignInRuleDecision? Refusal { get; }
}

/// <summary>One sign-in method as the lookup and a refusal list it.</summary>
public sealed class SignInMethodOption
{
    /// <summary><see cref="Type"/> of <see cref="OrganizationSignInRules.Password"/>.</summary>
    public const string PasswordType = "password";

    /// <summary><see cref="Type"/> of <see cref="OrganizationSignInRules.Passkey"/>.</summary>
    public const string PasskeyType = "passkey";

    /// <summary><see cref="Type"/> of an OIDC connection.</summary>
    public const string Oidc = "oidc";

    /// <summary><see cref="Type"/> of a SAML connection.</summary>
    public const string Saml = "saml";

    /// <summary>The method id: <c>password</c>, <c>passkey</c>, or a connection id.</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    /// <summary><c>password</c>, <c>passkey</c>, <c>oidc</c> or <c>saml</c>.</summary>
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    /// <summary>A connection's display name; <c>Passkey</c> or <c>Email and password</c> for the other two.</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }
}

/// <summary>The body of <c>GET /api/auth/sign-in-methods</c>.</summary>
public sealed class SignInMethodsResponse
{
    /// <summary>Whether an organisation's rule holds the address.</summary>
    [JsonPropertyName("restricted")]
    public bool Restricted { get; init; }

    /// <summary>The methods the rule allows; empty when <see cref="Restricted"/> is false.</summary>
    [JsonPropertyName("methods")]
    public IReadOnlyList<SignInMethodOption> Methods { get; init; } = [];
}

/// <summary>
/// The English sentences of a refusal. The login app shows its own translation of the code;
/// these are the API's <c>error_description</c>.
/// </summary>
public static class SignInRuleMessages
{
    /// <summary>
    /// "Your organization requires you to sign in with Acme Entra, a passkey or your email and password." Each
    /// allowed method by name: connections first in the order given, then "a passkey", then "your email and
    /// password"; joined "A, B or C"; "a method your organization allows" when there are none.
    /// </summary>
    public static string NotAllowed(IReadOnlyList<SignInMethodOption> allowed)
    {
        ArgumentNullException.ThrowIfNull(allowed);

        var names = allowed
            .OrderBy(m => m.Type switch { SignInMethodOption.PasswordType => 2, SignInMethodOption.PasskeyType => 1, _ => 0 })
            .Select(m => m.Type switch
            {
                SignInMethodOption.PasswordType => "your email and password",
                SignInMethodOption.PasskeyType => "a passkey",
                _ => m.Name,
            })
            .ToList();

        var list = names.Count switch
        {
            0 => "a method your organization allows",
            1 => names[0],
            _ => string.Join(", ", names.Take(names.Count - 1)) + " or " + names[^1],
        };

        return $"Your organization requires you to sign in with {list}.";
    }

    /// <summary>"Your organization requires you to sign in with your organization's Acme Entra account."</summary>
    public static string NotManaged(string connectionName) =>
        $"Your organization requires you to sign in with your organization's {connectionName} account.";
}
