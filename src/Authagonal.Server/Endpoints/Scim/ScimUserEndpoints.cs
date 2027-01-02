using System.Security.Cryptography;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol.Services;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Scim;
using Authagonal.Server.Services.Cluster;

namespace Authagonal.Server.Endpoints.Scim;

public static class ScimUserEndpoints
{
    public static IEndpointRouteBuilder MapScimUserEndpoints(this IEndpointRouteBuilder app)
    {
        foreach (var prefix in new[] { "/scim/v2/Users", "/scim/Users" })
        {
            var group = app.MapGroup(prefix)
                .RequireAuthorization("ScimProvisioning");

            // An organisation-scoped credential is answered by OrganizationScimUserEndpoints on every route, so the
            // handlers below only ever see a client.
            group.MapGet("/", ListUsersAsync).WithOrganizationScope(OrganizationScimUserEndpoints.ListAsync);
            group.MapGet("/{id}", GetUserAsync).WithOrganizationScope(OrganizationScimUserEndpoints.GetAsync);
            group.MapPost("/", CreateUserAsync).DisableAntiforgery().WithOrganizationScope(OrganizationScimUserEndpoints.CreateAsync);
            group.MapPut("/{id}", ReplaceUserAsync).DisableAntiforgery().WithOrganizationScope(OrganizationScimUserEndpoints.ReplaceAsync);
            group.MapPatch("/{id}", PatchUserAsync).DisableAntiforgery().WithOrganizationScope(OrganizationScimUserEndpoints.PatchAsync);
            group.MapDelete("/{id}", DeleteUserAsync).WithOrganizationScope(OrganizationScimUserEndpoints.DeleteAsync);
        }

        return app;
    }

    private static string GetClientId(HttpContext ctx) =>
        ctx.User.FindFirst("client_id")?.Value ?? "";

    /// <summary>
    /// Whether this provisioning client may see the record at all: it must own it, and it must not
    /// have deleted it.
    /// </summary>
    /// <remarks>
    /// RFC 7644 §3.6 permits keeping the row after a DELETE, but then the provider "MUST return 404
    /// for all operations associated with the previously deleted resource" and MUST omit it from
    /// query results. Only the ownership half was checked, so a deleted user stayed readable,
    /// listable and — because it kept the email index entry — still answered 409 on a re-create. That
    /// last one wedges provisioning permanently: a leaver who is re-hired can never be re-created,
    /// and the connector cannot even see why, because the resource reads as present and fine.
    /// </remarks>
    private static bool IsVisibleTo(AuthUser? user, string clientId) =>
        user is not null
        && user.ScimDeletedAt is null
        && string.Equals(user.ScimProvisionedByClientId, clientId, StringComparison.Ordinal);

    private static string GetBaseUrl(Authagonal.Core.Services.ITenantContext tenantContext) =>
        tenantContext.Issuer;

    /// <summary>
    /// True when the whole filter is <c>userName eq "..."</c> or <c>externalId eq "..."</c> — the shape
    /// every IdP provisioning agent sends before a create, and the only one that maps to a blind-index
    /// point lookup. Anything richer is evaluated in memory over a paged scan.
    /// </summary>
    internal static bool TryIndexedEquality(
        ScimFilterExpression? expression, out string attribute, out string value)
    {
        attribute = "";
        value = "";
        if (expression is not ScimFilterExpression.Comparison
            {
                Operator: ComparisonOperator.Eq,
                Path: { ValueFilter: null, Segments.Count: 1 } path,
                Value.String: { } stringValue,
            })
            return false;

        var name = path.Segments[0].ToLowerInvariant();
        if (name is not ("username" or "externalid"))
            return false;

        attribute = name;
        value = stringValue;
        return true;
    }

    private static async Task<IResult> ListUsersAsync(
        HttpContext httpContext,
        IUserStore userStore,
        IEnumerable<IAuthHook> authHooks,
        IAuditLogger audit,
        Authagonal.Core.Services.ITenantContext tenantContext,
        IRateLimiter rateLimiter,
        int? startIndex,
        int? count,
        string? filter,
        string? cursor,
        string? attributes,
        string? excludedAttributes,
        CancellationToken ct)
    {
        var clientId = GetClientId(httpContext);
        if (await rateLimiter.IsRateLimitedAsync($"scim|{clientId}", 200, TimeSpan.FromMinutes(1), ct))
            return ScimResults.Error(429, "tooMany", "Too many SCIM requests. Please try again later.");

        // Honoured or refused, never dropped — same rule the filter parameter already follows.
        if (!ScimProjection.TryCreate(attributes, excludedAttributes, out var projection, out var projectionError))
            return ScimResults.Error(400, "invalidValue", projectionError);

        var baseUrl = GetBaseUrl(tenantContext);

        // RFC 7644 §3.4.2.4: a negative count is invalid, and count=0 means "tell me the total, send
        // no resources". Both were passed straight through as the store page size, where a
        // non-positive value is meaningless — the Azure provider answers it with a 500.
        if (count is < 0)
            return ScimResults.Error(400, "invalidValue", "count must not be negative.");

        var countOnly = count == 0;
        var pageSize = Math.Clamp(count ?? 100, 1, 200);

        // A filter is honoured or refused, never quietly dropped: ServiceProviderConfig advertises filter
        // support, and a caller whose filter is ignored is answered a question they did not ask.
        if (!ScimFilterParser.TryParse(filter, out var filterExpression, out var filterError))
            return ScimResults.Error(400, "invalidFilter", filterError!);

        // Equality on an indexed attribute — the query IdP provisioning agents (Entra/Okta) hit before
        // every create/update — resolves via a point lookup (blind index), never a tenant scan.
        if (TryIndexedEquality(filterExpression, out var indexedAttribute, out var indexedValue))
        {
            var match = indexedAttribute == "username"
                ? await userStore.FindByEmailAsync(indexedValue, ct)
                : await userStore.FindByExternalIdAsync(clientId, indexedValue, ct);
            // Same scoping as the listing: only users this SCIM client provisioned.
            // A row its user no longer agrees with does not answer for them.
            var resources = IsVisibleTo(match, clientId)
                && (indexedAttribute == "username" || string.Equals(match!.ExternalId, indexedValue, StringComparison.Ordinal))
                ? new List<ScimUserResource> { ScimUserResource.FromUser(match!, baseUrl) }
                : [];
            return ScimResults.Success(new ScimListResponse<object>
            {
                TotalResults = resources.Count,
                StartIndex = 1,
                ItemsPerPage = resources.Count,
                Resources = ScimProjection.ApplyAll(resources, projection),
            });
        }

        // F26: listing is cursor-paginated (draft-ietf-scim-cursor-pagination) — the old
        // implementation materialized and decrypted the ENTIRE client population on every request
        // to emulate startIndex. Offset pagination past the first page is no longer offered.
        if ((startIndex ?? 1) > 1)
            return ScimResults.Error(400, "invalidValue",
                "startIndex pagination is not supported; page with cursor/nextCursor instead "
                + "(pass the response's nextCursor back as ?cursor=).");

        var resourcesOut = new List<ScimUserResource>();
        var nextCursor = cursor;
        // Anything that isn't an indexed equality is evaluated in memory, against the resource as the
        // client would receive it. Keep consuming pages (bounded) so a sparse match can't return an
        // empty first page with a cursor and mislead the caller.
        for (var pages = 0; pages < 10; pages++)
        {
            var page = await userStore.ListByScimClientPageAsync(clientId, pageSize, nextCursor, ct);
            // Tombstones are dropped here rather than in the store: the provider-side filter is a
            // projected attribute on the row, and every backend would need the same new projection.
            IEnumerable<ScimUserResource> pageResources = page.Users
                .Where(u => u.ScimDeletedAt is null)
                .Select(u => ScimUserResource.FromUser(u, baseUrl));
            if (filterExpression is not null)
                pageResources = pageResources.Where(r => ScimFilterEvaluator.Matches(filterExpression, r));

            resourcesOut.AddRange(pageResources);
            nextCursor = page.ContinuationToken;
            if (filterExpression is null || resourcesOut.Count >= pageSize || nextCursor is null)
                break;
        }

        return ScimResults.Success(new ScimListResponse<object>
        {
            // Only a COMPLETED listing has a knowable total. When nextCursor is present, omit it rather
            // than reporting the page size — see ScimListResponse.TotalResults.
            TotalResults = nextCursor is null ? resourcesOut.Count : null,
            StartIndex = 1,
            // count=0 asks for the total without the resources (§3.4.2.4).
            ItemsPerPage = countOnly ? 0 : resourcesOut.Count,
            Resources = countOnly ? [] : ScimProjection.ApplyAll(resourcesOut, projection),
            NextCursor = nextCursor,
        });
    }

    private static async Task<IResult> GetUserAsync(
        string id,
        HttpContext httpContext,
        IUserStore userStore,
        IEnumerable<IAuthHook> authHooks,
        IAuditLogger audit,
        Authagonal.Core.Services.ITenantContext tenantContext,
        IRateLimiter rateLimiter,
        string? attributes,
        string? excludedAttributes,
        CancellationToken ct)
    {
        if (!ScimProjection.TryCreate(attributes, excludedAttributes, out var projection, out var projectionError))
            return ScimResults.Error(400, "invalidValue", projectionError);

        var clientId = GetClientId(httpContext);
        if (await rateLimiter.IsRateLimitedAsync($"scim|{clientId}", 200, TimeSpan.FromMinutes(1), ct))
            return ScimResults.Error(429, "tooMany", "Too many SCIM requests. Please try again later.");

        var user = await userStore.GetAsync(id, ct);
        if (!IsVisibleTo(user, clientId))
            return ScimResults.NotFound($"User '{id}' not found");
        user = user!;

        var baseUrl = GetBaseUrl(tenantContext);
        return ScimResults.Success(ScimProjection.Apply(ScimUserResource.FromUser(user, baseUrl), projection));
    }

    /// <summary>
    /// A deliberately conservative address check: one '@' with non-empty local and domain parts, a dot in
    /// the domain, and no whitespace or control characters. Not RFC 5322 — the point is to refuse values
    /// that are not addresses at all, since a SCIM userName is stored as a PRE-VERIFIED email and becomes a
    /// storage key, a blind-index entry, and the input to email-based account linking.
    /// </summary>
    /// <summary>
    /// The provisioning client may only own addresses in domains it is authorised for. Returns the
    /// refusal result when it may not, or null when the address is permitted.
    /// </summary>
    /// <remarks>
    /// Enforced on create, PUT and PATCH alike. It used to run on create only, which made a rename the
    /// way around it: create <c>user@a-domain-i-own.example</c>, then <c>PUT</c> or <c>PATCH</c> the
    /// userName to <c>ceo@someone-else.example</c>. The update paths re-checked plausibility and the
    /// global email index but never the domain, so the account kept <c>EmailConfirmed = true</c> and
    /// <c>ScimProvisionedByClientId</c> pointing at the attacker's connector — which then owns that
    /// account object permanently, while the domain's real connector gets 404/409 forever, and the
    /// owner's first federated sign-in binds to the squatted record.
    /// </remarks>
    /// <remarks>
    /// Two sources, INTERSECTED. <c>Scim:Clients:{clientId}:AllowedEmailDomains</c> is the operator's
    /// configuration bound; <see cref="ScimToken.AllowedEmailDomains"/> is the credential's own, set when the
    /// token is minted. Either may be empty, meaning "no bound from this source" — so both empty is
    /// unrestricted, which is the historical default and what an upgrade keeps. When both are set and share
    /// no domain, every address is refused (<see cref="ScimDomainBound"/>).
    /// <para>
    /// Intersection rather than override, so minting a token can only narrow an existing configuration bound
    /// and never widen it. Overriding would make the admin API a way around the operator's own setting.
    /// </para>
    /// <para>
    /// The token half exists because the config key was the ONLY way to reach this control, no document
    /// mentioned it, and <c>POST /api/v1/scim/tokens</c> — the documented way to mint a SCIM credential —
    /// could not write it. The shipped path therefore produced an unrestricted directory-wide credential.
    /// </para>
    /// </remarks>
    internal static IResult? EmailDomainRefusal(
        HttpContext httpContext, string email, string clientId, IConfiguration configuration, ILogger logger)
    {
        var fromToken = httpContext.User
            .FindAll(Authagonal.Server.Services.ScimClaims.AllowedEmailDomain)
            .Select(c => c.Value)
            .ToArray();

        // null is unrestricted; an empty list permits nothing.
        // The operator's bound is per client, so it follows the token's own client, which an organisation-scoped
        // token still has although it does not own by it. An external issuer's token has none.
        var effective = ScimDomainBound.Effective(configuration, httpContext.User.FindFirst("client_id")?.Value, fromToken);
        if (effective is null)
            return null;

        var scimDomain = email.Split('@').Last();
        if (effective.Contains(scimDomain, StringComparer.OrdinalIgnoreCase))
            return null;

        logger.LogWarning(
            "SCIM client {ClientId} attempted to provision {Email} outside its allowed domains", clientId, email);
        return ScimResults.BadRequest($"Domain '{scimDomain}' is not permitted for this provisioning client");
    }

    private static bool IsPlausibleEmail(string value) => StorageKeySafety.IsPlausibleEmail(value);

    /// <summary>
    /// Characters no supported backend accepts inside a key. Azure Table forbids all four outright;
    /// the others reserve them in composite keys.
    /// </summary>
    /// <remarks>
    /// This is not cosmetic. With the default non-tokenizing configuration the normalized email IS
    /// the email index's PartitionKey, and the profile row is written before the index rows — so a
    /// key the storage service rejects fails AFTER the user is durably created, leaving a record no
    /// lookup can reach. None of these characters can appear in an unquoted addr-spec anyway, so
    /// refusing them costs nothing an IdP would legitimately send.
    /// </remarks>
    private static bool IsKeyHostile(char c) => StorageKeySafety.IsKeyHostile(c);

    /// <summary>
    /// externalId is the other SCIM-supplied string that becomes a key — it is a component of the
    /// (clientId, externalId) index — so it carries the same constraints, plus a length bound.
    /// </summary>
    /// <remarks>
    /// Lives in <see cref="ScimKeySafety"/> now because the GROUP write paths needed the identical rule and
    /// had none: there, externalId is the PartitionKey of the group external-id index outright, not merely a
    /// component of one.
    /// </remarks>
    private static bool IsUsableExternalId(string value) => StorageKeySafety.IsUsableExternalId(value);

    private static async Task<IResult> CreateUserAsync(
        ScimCreateUserRequest request,
        HttpContext httpContext,
        IUserStore userStore,
        IEnumerable<IAuthHook> authHooks,
        IAuditLogger audit,
        IProvisioningOrchestrator provisioning,
        Authagonal.Core.Services.ITenantContext tenantContext,
        IRateLimiter rateLimiter,
        IConfiguration configuration,
        ILogger<Program> logger,
        IMfaStore? mfaStore,
        IScimGroupStore? scimGroupStore,
        IOrganizationStore? organizations,
        IOrganizationMembershipStore? memberships,
        CancellationToken ct)
    {
        var clientId = GetClientId(httpContext);
        if (await rateLimiter.IsRateLimitedAsync($"scim|{clientId}", 200, TimeSpan.FromMinutes(1), ct))
            return ScimResults.Error(429, "tooMany", "Too many SCIM requests. Please try again later.");

        var baseUrl = GetBaseUrl(tenantContext);

        // Extract email from userName or emails array
        var email = request.UserName;
        if (string.IsNullOrEmpty(email) && request.Emails?.Length > 0)
            email = request.Emails.FirstOrDefault(e => e.Primary)?.Value ?? request.Emails[0].Value;

        if (string.IsNullOrWhiteSpace(email))
            return ScimResults.BadRequest("userName is required");

        email = email.ToLowerInvariant();

        // A SCIM-provisioned user is created with EmailConfirmed = true, so the address it names is treated
        // as proven from that moment on — which makes it the input to email-based account linking and to
        // password reset. Two guards follow from that.
        //
        // First, it must actually be an address. An unparseable userName would otherwise be stored as a
        // pre-verified email and become a storage key and an index entry.
        if (!IsPlausibleEmail(email))
            return ScimResults.BadRequest("userName must be a valid email address");

        if (!string.IsNullOrEmpty(request.ExternalId) && !IsUsableExternalId(request.ExternalId))
            return ScimResults.BadRequest("externalId contains characters that cannot be stored, or is too long");

        // Second, the provisioning client may only create users in domains it is authorised for. Without
        // this, ANY SCIM token could mint a pre-verified account for any address — including a domain
        // belonging to another tenant — and that account then feeds federation auto-linking and (before
        // the SSO-only guard on forgot-password) a local password reset.
        if (EmailDomainRefusal(httpContext, email, clientId, configuration, logger) is { } domainRefusal)
            return domainRefusal;

        // Check if user already exists
        var existing = await userStore.FindByEmailAsync(email, ct);

        // A record this client already deleted is not a conflict — RFC 7644 §3.6 says a deleted
        // resource SHOULD NOT be considered when determining resource conflicts. It still owns the
        // email index entry, though, so the only way to honour that is to reclaim the row in place
        // rather than create a second one behind the same address.
        var reclaiming = existing is not null
            && existing.ScimDeletedAt is not null
            && string.Equals(existing.ScimProvisionedByClientId, clientId, StringComparison.Ordinal);

        if (existing is not null && !reclaiming)
        {
            // Also the same POST again, after one that stopped between the record and the externalId row. It is
            // still a conflict, and the row is written so that a filter on externalId finds the account.
            if (!string.IsNullOrEmpty(request.ExternalId)
                && string.Equals(existing.ScimProvisionedByClientId, clientId, StringComparison.Ordinal)
                && string.Equals(existing.ExternalId, request.ExternalId, StringComparison.Ordinal))
            {
                var holder = await HolderOfExternalIdAsync(userStore, clientId, request.ExternalId, ct);
                await IndexExternalIdAsync(userStore, existing, clientId, existing, holder, ct);
            }
            return ScimResults.Conflict($"User with userName '{email}' already exists");
        }

        // Check externalId uniqueness
        if (!string.IsNullOrEmpty(request.ExternalId))
        {
            var byExtId = await HolderOfExternalIdAsync(userStore, clientId, request.ExternalId, ct);
            if (byExtId is not null && (!reclaiming || byExtId.Id != existing!.Id))
                return ScimResults.Conflict($"User with externalId '{request.ExternalId}' already exists");
        }

        var firstName = request.Name?.GivenName;
        var lastName = request.Name?.FamilyName;

        // Fall back to displayName for name parsing
        if (string.IsNullOrEmpty(firstName) && !string.IsNullOrEmpty(request.DisplayName))
        {
            var parts = request.DisplayName.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            firstName = parts.Length > 0 ? parts[0] : null;
            lastName = parts.Length > 1 ? parts[1] : null;
        }

        var user = new AuthUser
        {
            // A FRESH id, even when reclaiming. RFC 7643 §3.1 requires `id` to be "a stable, non-reassignable
            // identifier", and this one is the OIDC `sub`: reusing it issued the departed employee's subject to
            // whoever next held the address, so at every relying party the new person WAS the old one —
            // inheriting their documents, permissions and audit identity, with nothing in the IdP recording a
            // change of human.
            //
            // Reclaim-in-place existed to keep the email index consistent, and the comment here claimed that a
            // fresh SecurityStamp and no password hash meant "nothing the deleted account held survives". That
            // was false in three ways: MFA credentials are keyed on the id and were never deleted, SCIM group
            // membership is a list of ids on the group row that the delete never touched, and the passwordless
            // sign-in path resolves the account from the credential without consulting MfaEnabled. The
            // credentials and memberships are purged on delete now (AccountArtefactPurge) and again below for
            // rows tombstoned by an earlier version; the identifier itself is no longer recycled.
            Id = Guid.NewGuid().ToString("N"),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = true, // SCIM-provisioned users are pre-confirmed (SSO-only)
            FirstName = firstName,
            LastName = lastName,
            ExternalId = request.ExternalId,
            IsActive = request.ActiveOnCreate,
            Locale = Locales.Normalize(request.PreferredLanguageOrLocale),
            ScimProvisionedByClientId = clientId,
            // The organization the authenticating CREDENTIAL was minted for, so a connector can say which
            // customer it is syncing. SCIM itself cannot: core has no organization attribute and the
            // enterprise extension is not implemented here. Absent claim leaves this null, which is what
            // every existing token does. Set only at creation, so a later sync never silently re-tags an
            // account, and it precedes provisioning so a /try response (which only fills an EMPTY
            // organization) cannot override an explicit binding.
            OrganizationId = httpContext.User.FindFirst(ScimClaims.OrganizationId)?.Value,
            ScimDeletedAt = null,
            LockoutEnabled = true,
            SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            CreatedAt = DateTimeOffset.UtcNow,
        };

        if (reclaiming)
        {
            // Making the person again accepts nothing for them, and the purge below takes the rows.
            if (memberships is not null)
                await OpenInvitations.CarryAsync(memberships, existing!, user, logger, ct);

            // Purge again before the old row goes: a row tombstoned by a version that did not clean up still
            // carries the previous holder's passkeys and group memberships, and this is the moment they would
            // otherwise become the new resource's.
            await AccountArtefactPurge.PurgeAsync(existing!.Id, mfaStore, scimGroupStore, memberships, ct);

            // The tombstone is removed rather than updated in place, because the new resource has its own id
            // and the old row owns the email index entry the new one needs. Delete clears that entry (and the
            // external logins); the create below writes it against the new id.
            await userStore.DeleteAsync(existing.Id, ct);
            await userStore.CreateAsync(user, ct);
        }
        else
        {
            await userStore.CreateAsync(user, ct);
        }

        // Store externalId index
        if (!string.IsNullOrEmpty(request.ExternalId))
        {
            await userStore.SetExternalIdAsync(user.Id, clientId, request.ExternalId, ct);
        }

        // Trigger TCC provisioning
        // Provision to downstream apps (TCC)
        try
        {
            await provisioning.ProvisionAsync(user, ct);
        }
        catch (ProvisioningException ex)
        {
            await ProvisioningRollback.RollBackAsync(user, userStore, httpContext.RequestServices.GetService<IUserProvisionStore>());
            logger.LogWarning(ex, "Provisioning rejected SCIM user {UserId}", user.Id);

            // The record of an invitation never accepted was carried onto the account just removed: the deleted one
            // goes back holding it, for the next create to carry.
            var noted = user.CustomAttributes
                .Where(a => a.Key.StartsWith(OpenInvitations.NoteAttribute, StringComparison.Ordinal))
                .ToList();
            if (reclaiming && noted.Count > 0)
            {
                foreach (var (key, value) in noted)
                    existing!.CustomAttributes[key] = value;
                await userStore.CreateAsync(existing!, CancellationToken.None);
            }

            // A SCIM error body, not an ad-hoc one, and with a fixed message. The exception text comes
            // from a downstream provisioning app, so echoing it returned an internal message to an
            // external provisioning client — and it was the one response on this endpoint that was not
            // SCIM-shaped, which a conforming client cannot parse either.
            return ScimResults.Error(400, "invalidValue",
                "The directory rejected this user. Check the request against the provisioning rules for this client.");
        }

        // A credential bound to an organisation that EXISTS makes the person a member of it, not just tagged
        // with its id. The tag alone left a synced user outside the organisation in every place that reads
        // memberships: absent from its member list, and refused a token by any relying party that names the
        // organisation, because an explicit selection demands an active membership and SCIM never wrote one.
        // Active, not invited: the organisation's own directory provisioned them, which is the same
        // assertion of belonging an org-scoped SSO connection makes (FederatedOrganizationBinding). After
        // provisioning, so a rejected create leaves no membership behind; an id that names no organisation
        // stays the bare tag it has always been.
        if (user.OrganizationId is { } boundOrganizationId
            && organizations is not null && memberships is not null
            && await organizations.GetAsync(boundOrganizationId, ct) is { } organization)
        {
            var joinedAt = DateTimeOffset.UtcNow;
            var membership = new OrganizationMembership
            {
                OrganizationId = organization.Id,
                UserId = user.Id,
                Status = MembershipStatus.Active,
                JoinedAt = joinedAt,
                CreatedAt = joinedAt,
            };
            await memberships.UpsertAsync(membership, ct);
            if (!await OrganizationOperations.TakeBackIfDeletedAsync(organizations, userStore, memberships, membership, logger))
                await audit.LogAsync(new AuditEntry(
                    ScimActor.Of(httpContext), "scim.organization_member_added", "organization", organization.Id, user.Id,
                    OrganizationId: organization.Id), ct);
        }

        logger.LogInformation("SCIM user created: {UserId} ({Email}) by client {ClientId}", user.Id, email, clientId);

        // The SCIM write surface fired no IAuthHook and wrote no audit row — the whole surface, on every path.
        // IAuthHook's own parameter docs name "scim" as an origin value it receives, and docs/extensibility.md
        // shows an audit-logger hook as its worked example, so an operator who registered one to mirror
        // identities downstream and feed a SIEM got nothing: 500 accounts provisioned by Entra never appeared
        // in the downstream directory, and a deactivation — which revokes every grant — produced no SIEM event.
        // "Who deactivated this user, and when" had nowhere to look, while the same trail faithfully records an
        // admin renaming a client.
        await authHooks.RunOnUserCreatedAsync(user.Id, email, "scim", ct);
        await audit.LogAsync(
            ScimActor.Of(httpContext), "scim.user_created", "user", user.Id, email, ct);

        var resource = ScimUserResource.FromUser(user, baseUrl);
        // meta.location is already computed on the resource; pass it so the 201 carries it.
        return ScimResults.Created(resource, resource.Meta?.Location);
    }

    private static async Task<IResult> ReplaceUserAsync(
        string id,
        ScimCreateUserRequest request,
        HttpContext httpContext,
        IUserStore userStore,
        IEnumerable<IAuthHook> authHooks,
        IAuditLogger audit,
        IGrantStore grantStore,
        IRevokedTokenStore? revokedTokenStore,
        Authagonal.Core.Services.ITenantContext tenantContext,
        IRateLimiter rateLimiter,
        IConfiguration configuration,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var clientId = GetClientId(httpContext);
        if (await rateLimiter.IsRateLimitedAsync($"scim|{clientId}", 200, TimeSpan.FromMinutes(1), ct))
            return ScimResults.Error(429, "tooMany", "Too many SCIM requests. Please try again later.");

        var baseUrl = GetBaseUrl(tenantContext);

        var user = await userStore.GetAsync(id, ct);
        if (!IsVisibleTo(user, clientId))
            return ScimResults.NotFound($"User '{id}' not found");
        user = user!;

        // Extract email
        var email = request.UserName;
        if (string.IsNullOrEmpty(email) && request.Emails?.Length > 0)
            email = request.Emails.FirstOrDefault(e => e.Primary)?.Value ?? request.Emails[0].Value;

        if (!string.IsNullOrEmpty(request.ExternalId) && !IsUsableExternalId(request.ExternalId))
            return ScimResults.BadRequest("externalId contains characters that cannot be stored, or is too long");

        if (!string.IsNullOrWhiteSpace(email))
        {
            email = email.ToLowerInvariant();
            if (!IsPlausibleEmail(email))
                return ScimResults.BadRequest("userName must be a valid email address");
            if (!string.Equals(email, user.Email, StringComparison.OrdinalIgnoreCase))
            {
                // The domain allowlist binds the ADDRESS, not the moment of creation — otherwise a
                // rename is simply the way around it.
                if (EmailDomainRefusal(httpContext, email, clientId, configuration, logger) is { } domainRefusal)
                    return domainRefusal;

                // Re-check the global email index so an email change can't repoint another account's
                // email at this record (account-takeover via email-index clobber).
                var collision = await userStore.FindByEmailAsync(email, ct);
                if (collision is not null && !string.Equals(collision.Id, user.Id, StringComparison.Ordinal))
                    return ScimResults.Conflict($"User with userName '{email}' already exists");
            }
            user.Email = email;
            user.NormalizedEmail = email.ToUpperInvariant();
        }

        user.FirstName = request.Name?.GivenName;
        user.LastName = request.Name?.FamilyName;

        // Omitted `active` leaves the flag alone. Assigning a defaulted-true value here meant a PUT that
        // never mentioned `active` silently reactivated a deprovisioned user.
        var wasActive = user.IsActive;
        if (request.Active is { } activeRequested)
            user.IsActive = activeRequested;
        // PUT replaces the whole resource — a missing preferredLanguage clears the stored locale.
        user.Locale = Locales.Normalize(request.PreferredLanguageOrLocale);

        // Same uniqueness rule as create and PATCH: an update must not repoint another user's
        // (clientId, externalId) mapping at this record.
        // The record as it stands, to put back if the externalId is taken while this is being written.
        if (await userStore.GetAsync(id, ct) is not { } before)
            return ScimResults.NotFound($"User '{id}' not found");
        user.ExternalId = request.ExternalId;

        AuthUser? externalIdOwner = null;
        if (!string.IsNullOrEmpty(request.ExternalId))
        {
            externalIdOwner = await HolderOfExternalIdAsync(userStore, clientId, request.ExternalId, ct);
            if (IsTaken(externalIdOwner, before, request.ExternalId))
                return ScimResults.Conflict($"User with externalId '{request.ExternalId}' already exists");
        }

        user.UpdatedAt = DateTimeOffset.UtcNow;
        // The address, the mark that nobody has proven it yet and the end of the sessions are one write.
        if (!NoteMoveOrKeepAddress(user, before, logger))
            return ScimResults.Error(400, "invalidValue", MovedAddress.NoRoomMessage);
        await userStore.UpdateAsync(user, ct);

        // Before anything acts on the change: a lost race for the externalId takes the change back.
        if (await IndexExternalIdAsync(userStore, user, clientId, before, externalIdOwner, ct) is { } taken)
            return taken;

        await authHooks.RunOnUserUpdatedAsync(user.Id, user.Email, "scim", ct);
        await audit.LogAsync(
            ScimActor.Of(httpContext), "scim.user_replaced", "user", user.Id,
            user.IsActive ? "active" : "deactivated", ct);

        // Deactivating must REVOKE, not merely mark. PATCH and DELETE already do this; PUT did not, so
        // deprovisioning through the replace path left every refresh token and stored consent live and the
        // user kept working until each token expired on its own.
        // A change of address revokes too: whether the new one is the same person's is not known yet.
        if (await EndGrantsAsync(grantStore, revokedTokenStore, before, user, ct) && wasActive)
            logger.LogInformation(
                "SCIM user {UserId} {Change} via PUT by client {ClientId}; grants revoked",
                user.Id, user.IsActive ? "moved to another address" : "deactivated", clientId);

        return ScimResults.Success(ScimUserResource.FromUser(user, baseUrl));
    }

    private static async Task<IResult> PatchUserAsync(
        string id,
        ScimPatchRequest request,
        HttpContext httpContext,
        IUserStore userStore,
        IEnumerable<IAuthHook> authHooks,
        IAuditLogger audit,
        IGrantStore grantStore,
        IRevokedTokenStore? revokedTokenStore,
        Authagonal.Core.Services.ITenantContext tenantContext,
        IRateLimiter rateLimiter,
        IConfiguration configuration,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var clientId = GetClientId(httpContext);
        if (await rateLimiter.IsRateLimitedAsync($"scim|{clientId}", 200, TimeSpan.FromMinutes(1), ct))
            return ScimResults.Error(429, "tooMany", "Too many SCIM requests. Please try again later.");

        var baseUrl = GetBaseUrl(tenantContext);

        var user = await userStore.GetAsync(id, ct);
        if (!IsVisibleTo(user, clientId))
            return ScimResults.NotFound($"User '{id}' not found");
        user = user!;

        // The record as it stands, to put back if the externalId is taken while this is being written.
        if (await userStore.GetAsync(id, ct) is not { } before)
            return ScimResults.NotFound($"User '{id}' not found");
        var wasActive = user.IsActive;
        var oldEmail = user.Email;

        var operations = request.Operations
            .Select(o => new ScimPatchApplier.PatchOperation(o.Op, o.Path, o.Value))
            .ToList();

        // Report what could not be applied instead of answering 200 regardless. `patch.supported = true` is
        // advertised, so a silently-dropped operation left the directory believing a write had landed.
        IReadOnlyList<string> unsupported;
        try
        {
            unsupported = ScimPatchApplier.ApplyToUser(user, operations);
        }
        catch (ScimPatchException ex)
        {
            // A value the applier cannot read is refused rather than coerced. `active` is the case
            // that mattered: an unparseable value used to read as false and deprovision the user.
            return ScimResults.Error(400, ex.ScimType, ex.Message);
        }
        if (unsupported.Count > 0)
            return ScimResults.Error(400, "invalidPath",
                "Unsupported PATCH operation(s): " + string.Join("; ", unsupported));

        // The applier writes straight onto the model, so the same key constraints the create path
        // enforces have to be re-checked here — otherwise PATCH is the way around them.
        if (!IsPlausibleEmail(user.Email))
            return ScimResults.Error(400, "invalidValue", "userName must be a valid email address");
        if (!string.IsNullOrEmpty(user.ExternalId) && !IsUsableExternalId(user.ExternalId))
            return ScimResults.Error(400, "invalidValue",
                "externalId contains characters that cannot be stored, or is too long");

        // A PATCH that renames the account is subject to the same domain allowlist a create is; the
        // applier writes straight onto the model, so this is the only place left to enforce it.
        if (!string.Equals(oldEmail, user.Email, StringComparison.OrdinalIgnoreCase)
            && EmailDomainRefusal(httpContext, user.Email, clientId, configuration, logger) is { } patchDomainRefusal)
            return patchDomainRefusal;

        // If the patch changed the email, re-check the global index BEFORE persisting so it can't
        // repoint another account's email→userId mapping at this record (account-takeover clobber).
        if (!string.Equals(oldEmail, user.Email, StringComparison.OrdinalIgnoreCase))
        {
            var collision = await userStore.FindByEmailAsync(user.Email, ct);
            if (collision is not null && !string.Equals(collision.Id, user.Id, StringComparison.Ordinal))
                return ScimResults.Conflict($"User with userName '{user.Email}' already exists");
        }

        // Update externalId index if changed
        // externalId uniqueness is enforced on this path too, not only on create.
        //
        // POST checks it and 409s; PUT and PATCH did not, so an update could point the
        // (clientId, externalId) index at THIS user while another user still believed it owned that
        // mapping — after which the provisioning client's next lookup by externalId resolved to the
        // wrong account, and a deprovision aimed at one user hit another.
        AuthUser? externalIdOwner = null;
        if (!string.IsNullOrEmpty(user.ExternalId))
        {
            externalIdOwner = await HolderOfExternalIdAsync(userStore, clientId, user.ExternalId, ct);
            if (IsTaken(externalIdOwner, before, user.ExternalId))
                return ScimResults.Conflict($"User with externalId '{user.ExternalId}' already exists");
        }

        user.UpdatedAt = DateTimeOffset.UtcNow;
        // The address, the mark that nobody has proven it yet and the end of the sessions are one write.
        if (!NoteMoveOrKeepAddress(user, before, logger))
            return ScimResults.Error(400, "invalidValue", MovedAddress.NoRoomMessage);
        await userStore.UpdateAsync(user, ct);

        // Before anything acts on the change: a lost race for the externalId takes the change back.
        if (await IndexExternalIdAsync(userStore, user, clientId, before, externalIdOwner, ct) is { } taken)
            return taken;

        await authHooks.RunOnUserUpdatedAsync(user.Id, user.Email, "scim", ct);
        await audit.LogAsync(
            ScimActor.Of(httpContext), "scim.user_patched", "user", user.Id,
            user.IsActive ? "active" : "deactivated", ct);

        // If deactivated or moved to another address, revoke all grants.
        if (await EndGrantsAsync(grantStore, revokedTokenStore, before, user, ct) && wasActive)
            logger.LogInformation("SCIM {Change} user {UserId}, grants revoked",
                user.IsActive ? "changed the address of" : "deactivated", user.Id);

        return ScimResults.Success(ScimUserResource.FromUser(user, baseUrl));
    }

    /// <summary>
    /// Notes a change of address on the account (<see cref="MovedAddress.TryNote"/>). Where there is no room for the
    /// mark, an account the request leaves inactive keeps the address it had, so that turning somebody off is not
    /// refused for it. False where the request is to be refused.
    /// </summary>
    private static bool NoteMoveOrKeepAddress(AuthUser user, AuthUser before, ILogger logger)
    {
        if (MovedAddress.TryNote(user, before.Email, before.EmailConfirmed, logger))
            return true;
        if (user.IsActive)
            return false;

        (user.Email, user.NormalizedEmail) = (before.Email, before.NormalizedEmail);
        return true;
    }

    /// <summary>
    /// Ends the grants of an account that a request closed, or moved to another address, once that is stored. A closed
    /// account's are ended again by the same request sent again, which finishes one that stopped part-way. A moved
    /// account's are not: by then a link may be on its way to the new address, and while the mark stands nothing
    /// issued before is honoured anyway.
    /// </summary>
    private static async Task<bool> EndGrantsAsync(
        IGrantStore grantStore, IRevokedTokenStore? revokedTokenStore, AuthUser before, AuthUser user, CancellationToken ct)
    {
        if (user.IsActive && string.Equals(before.NormalizedEmail, user.NormalizedEmail, StringComparison.Ordinal))
            return false;

        await GrantRevocation.RevokeAllSubjectGrantsAsync(grantStore, revokedTokenStore, user.Id, null, ct);
        return true;
    }

    /// <summary>
    /// The account that holds an externalId. The record says whose it is; the index row is only how to find
    /// it. A row its user does not agree with, left by a write that stopped part-way or by a delete, holds
    /// nothing and is removed, so the externalId can be used again.
    /// </summary>
    private static async Task<AuthUser?> HolderOfExternalIdAsync(
        IUserStore userStore, string clientId, string externalId, CancellationToken ct)
    {
        var found = await userStore.FindByExternalIdAsync(clientId, externalId, ct);
        if (found is null)
            return null;
        if (found.ScimDeletedAt is null
            && string.Equals(found.ScimProvisionedByClientId, clientId, StringComparison.Ordinal)
            && string.Equals(found.ExternalId, externalId, StringComparison.Ordinal))
            return found;

        await userStore.RemoveExternalIdAsync(found.Id, clientId, externalId, ct);
        return null;
    }

    // Somebody else's, and not one this account already carries: a change that leaves the externalId alone is
    // not refused for it, or an account left naming another's could not even be deactivated.
    private static bool IsTaken(AuthUser? holder, AuthUser before, string? externalId)
        => holder is not null && !string.Equals(holder.Id, before.Id, StringComparison.Ordinal)
            && !string.Equals(before.ExternalId, externalId, StringComparison.Ordinal);

    /// <summary>
    /// Brings the externalId index into line with a record that has just been written. Always after the
    /// record: a change answered 404, or one that stops part-way, then leaves no row for an externalId the
    /// account does not carry. The old row goes last.
    /// </summary>
    private static async Task<IResult?> IndexExternalIdAsync(
        IUserStore userStore, AuthUser user, string clientId, AuthUser before, AuthUser? holder,
        CancellationToken ct)
    {
        var oldExternalId = before.ExternalId;
        var externalId = user.ExternalId;
        var changed = !string.Equals(oldExternalId, externalId, StringComparison.Ordinal);

        // Also with no change and no row: the same request again finishes one that stopped part-way.
        if (!string.IsNullOrEmpty(externalId) && (changed || holder is null))
        {
            try
            {
                await userStore.SetExternalIdAsync(user.Id, clientId, externalId, ct);
            }
            catch (InvalidOperationException)
            {
                // Taken since it was checked. A change of externalId is refused, and the whole record goes back to
                // what it was. One that leaves it alone is not refused for a row it did not get: the record is
                // written, and what follows from it, grants and hooks, is still owed.
                if (!changed)
                    return null;
                before.ConcurrencyToken = user.ConcurrencyToken;
                await userStore.UpdateAsync(before, CancellationToken.None);
                return ScimResults.Conflict($"User with externalId '{externalId}' already exists");
            }

            // A delete that landed since the record was written did not see this row.
            if (await userStore.GetAsync(user.Id, ct) is null or { ScimDeletedAt: not null })
                await userStore.RemoveExternalIdAsync(user.Id, clientId, externalId, ct);
        }

        if (changed && !string.IsNullOrEmpty(oldExternalId))
            await userStore.RemoveExternalIdAsync(user.Id, clientId, oldExternalId, ct);
        return null;
    }

    private static async Task<IResult> DeleteUserAsync(
        string id,
        HttpContext httpContext,
        IUserStore userStore,
        IEnumerable<IAuthHook> authHooks,
        IAuditLogger audit,
        IGrantStore grantStore,
        IRevokedTokenStore? revokedTokenStore,
        IProvisioningOrchestrator provisioning,
        IRateLimiter rateLimiter,
        ILogger<Program> logger,
        IMfaStore? mfaStore,
        IScimGroupStore? scimGroupStore,
        IOrganizationMembershipStore? memberships,
        CancellationToken ct)
    {
        var clientId = GetClientId(httpContext);
        if (await rateLimiter.IsRateLimitedAsync($"scim|{clientId}", 200, TimeSpan.FromMinutes(1), ct))
            return ScimResults.Error(429, "tooMany", "Too many SCIM requests. Please try again later.");

        var user = await userStore.GetAsync(id, ct);
        if (!IsVisibleTo(user, clientId))
            return ScimResults.NotFound($"User '{id}' not found");
        user = user!;

        // The delete accepts nothing for the person, and the purge below takes the membership rows: an invitation
        // not yet accepted is noted on the account first. Read again, or the write below would lose the note.
        if (memberships is not null)
        {
            await OpenInvitations.RememberAllAsync(memberships, userStore, user.Id, logger, ct);
            user = await userStore.GetAsync(user.Id, ct);
            if (!IsVisibleTo(user, clientId))
                return ScimResults.NotFound($"User '{id}' not found");
            user = user!;
        }

        // Second factors and group memberships do not survive the delete. Both are keyed on the user id, the
        // create path reclaims this row, and RetainOwnedMembersAsync deliberately keeps tombstoned members —
        // so without this a re-provision inherited the departed user's passkeys AND every role-mapped group
        // they occupied. See AccountArtefactPurge. Done before the tombstone so a failure leaves the account
        // intact rather than tombstoned-but-credentialed.
        await AccountArtefactPurge.PurgeAsync(user.Id, mfaStore, scimGroupStore, memberships, ct);

        // Soft delete: deactivate AND tombstone. The deactivation is what kills the sessions; the
        // tombstone is what makes the resource gone, which deactivation on its own never did.
        user.IsActive = false;
        user.ScimDeletedAt = DateTimeOffset.UtcNow;
        // The organisation tag goes in the same write. The purge above took the membership rows, a suspended
        // one included, so a tag left here would give a reactivated account the organisation back with
        // nothing to refuse it. A re-provision tags the new resource from its own credential.
        user.OrganizationId = null;
        user.UpdatedAt = DateTimeOffset.UtcNow;
        await userStore.UpdateAsync(user, ct);

        await authHooks.RunOnUserDeletedAsync(user.Id, user.Email, "scim", ct);
        await audit.LogAsync(
            ScimActor.Of(httpContext), "scim.user_deleted", "user", user.Id, user.Email, ct);

        // The externalId index is dropped so a re-provision can bind the same externalId to the new
        // resource. The email index is deliberately kept — it is what lets the create path find the
        // tombstone and reclaim it in place, instead of stranding a second row behind the address.
        if (!string.IsNullOrEmpty(user.ExternalId))
            await userStore.RemoveExternalIdAsync(user.Id, clientId, user.ExternalId, ct);

        // Revoke all grants
        await GrantRevocation.RevokeAllSubjectGrantsAsync(grantStore, revokedTokenStore, user.Id, null, ct);

        // Trigger deprovisioning
        try
        {
            await provisioning.DeprovisionAllAsync(user.Id, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SCIM deprovisioning failed for user {UserId}", user.Id);
        }

        logger.LogInformation("SCIM soft-deleted user {UserId} by client {ClientId}", user.Id, clientId);

        return ScimResults.NoContent();
    }
}
