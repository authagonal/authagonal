using System.Globalization;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services.OrganizationEvents;
using Authagonal.Server.Services.Scim;

namespace Authagonal.Server.Services;

/// <summary>
/// Organisation and membership administration as operations rather than HTTP handlers, so the library's
/// admin endpoints and any host surface doing the same job (a portal route, a tool) run the same code
/// and write the same audit rows.
/// </summary>
/// <remarks>
/// Each method returns an <see cref="OperationResult{T}"/> carrying the outcome kind and a stable error
/// code, never an HTTP type; the caller maps the kind to its own status. Every successful write records
/// one row through <see cref="IAuditLogger"/>, attributed to the <c>actor</c> the caller names.
/// </remarks>
public sealed partial class OrganizationOperations(
    IOrganizationStore orgStore,
    IOrganizationMembershipStore membershipStore,
    IUserStore userStore,
    IAuditLogger audit,
    ITxtResolver txtResolver,
    ILogger<OrganizationOperations> logger,
    SignInRuleSnapshots? signInRuleSnapshots = null,
    ITenantContext? tenantContext = null,
    IScimGroupStore? groupStore = null,
    IScimTokenStore? tokenStore = null,
    IClientStore? clientStore = null,
    OrganizationGroupRoles? groupRoles = null,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Discards this tenant's snapshot of the organisations' sign-in rules on this process
    /// (<see cref="SignInRuleSnapshots"/>), so a change to an organisation, its domains or its existence holds at
    /// the next sign-in rather than when the snapshot ages out. Called after every write that can change which
    /// rule holds an address; creating an organisation (here and in the backfill) writes one with no rule and no
    /// verified domain, which changes none. A host that builds these operations without the snapshots (the
    /// optional parameters) gets the snapshot's age instead.
    /// </summary>
    private void DropSignInRuleSnapshot() => signInRuleSnapshots?.Drop(tenantContext);

    /// <summary>Page size when the caller names none.</summary>
    public const int DefaultPageSize = 50;

    private const int GroupDeletionPageSize = 100;

    internal const string InvalidCursorMessage =
        "The cursor is not one this listing issued. Start again without a cursor, then pass each page's nextCursor unchanged.";

    /// <summary>
    /// One page of the organisations, in id order. <paramref name="cursor"/> is the <c>nextCursor</c> of the
    /// previous page (null for the first); the last page answers a null <c>nextCursor</c>. The store clamps
    /// <paramref name="limit"/> to 1..200.
    /// </summary>
    public async Task<OperationResult<ResultPage<OrganizationDto>>> ListPageAsync(
        string? cursor, int? limit, CancellationToken ct)
    {
        OrganizationPage page;
        try
        {
            page = await orgStore.ListPageAsync(NullIfEmpty(cursor), limit ?? DefaultPageSize, ct);
        }
        catch (ArgumentException)
        {
            // The store's documented signal for a cursor it did not mint (IOrganizationStore.ListPageAsync).
            return OperationResult<ResultPage<OrganizationDto>>.Invalid("invalid_cursor", InvalidCursorMessage);
        }

        return OperationResult<ResultPage<OrganizationDto>>.Ok(new ResultPage<OrganizationDto>
        {
            Items = page.Items.Select(OrganizationDto.From).ToList(),
            NextCursor = page.NextCursor,
        });
    }

    /// <summary>
    /// Creates an organisation. <paramref name="slug"/> must satisfy <see cref="OrganizationSlug.IsValid"/>
    /// and must not already be held by another organisation, as a slug or as an id. The policy and metadata
    /// parameters are each optional: null leaves the field at <see cref="Organization"/>'s own default.
    /// </summary>
    public async Task<OperationResult<OrganizationDto>> CreateAsync(
        string? slug, string? name, string? brandingJson, bool? enabled, bool? requireMembershipForTokens,
        bool? allowAutoMembership, Dictionary<string, string>? metadata, string actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return OperationResult<OrganizationDto>.Invalid("slug_required");
        if (!OrganizationSlug.IsValid(slug))
            return OperationResult<OrganizationDto>.Invalid("slug_invalid");
        if (string.IsNullOrWhiteSpace(name))
            return OperationResult<OrganizationDto>.Invalid("name_required");
        if (brandingJson is not null && !IsJsonObject(brandingJson))
            return OperationResult<OrganizationDto>.Invalid("invalid_branding_json");

        // Ids and slugs share one lookup namespace (GetAsync by id, then by slug): a slug equal to an
        // existing organisation's id collides just as a slug already held does, and rows whose id is a bare
        // Guid "N" (itself slug-shaped) make that a real case.
        if (await orgStore.GetBySlugAsync(slug, ct) is not null)
            return OperationResult<OrganizationDto>.Conflict("slug_taken");
        if (await orgStore.GetAsync(slug, ct) is not null)
            return OperationResult<OrganizationDto>.Conflict("slug_taken");

        var org = new Organization
        {
            // '_' is not slug-legal, so an org_-prefixed id can never collide with a slug.
            Id = "org_" + Guid.NewGuid().ToString("N"),
            Slug = slug,
            DisplayName = name,
            BrandingJson = brandingJson,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        if (enabled.HasValue) org.Enabled = enabled.Value;
        if (requireMembershipForTokens.HasValue) org.RequireMembershipForTokens = requireMembershipForTokens.Value;
        if (allowAutoMembership.HasValue) org.AllowAutoMembership = allowAutoMembership.Value;
        if (metadata is not null) org.Metadata = metadata;

        try
        {
            await orgStore.UpsertAsync(org, ct);
        }
        catch (InvalidOperationException)
        {
            // The checks above are read-then-write and cannot close a race: a concurrent create of the same
            // slug surfaces here as the store's own conflict guard, which every durable organisation store
            // raises as InvalidOperationException for a slug or id collision.
            return OperationResult<OrganizationDto>.Conflict("slug_taken");
        }
        catch (StoreItemTooLargeException)
        {
            return TooLarge<OrganizationDto>();
        }

        await audit.LogAsync(new AuditEntry(actor, "organization.created", "organization", org.Id, org.Slug, OrganizationId: org.Id), ct);

        return OperationResult<OrganizationDto>.Ok(OrganizationDto.From(org));
    }

    /// <summary>Looks up an organisation by id first, then by slug.</summary>
    public async Task<OperationResult<OrganizationDto>> GetAsync(string idOrSlug, CancellationToken ct)
    {
        var org = await orgStore.GetAsync(idOrSlug, ct) ?? await orgStore.GetBySlugAsync(idOrSlug, ct);
        return org is null
            ? OperationResult<OrganizationDto>.NotFound("organization_not_found")
            : OperationResult<OrganizationDto>.Ok(OrganizationDto.From(org));
    }

    /// <summary>
    /// Updates the name, branding, policy flags and metadata. <paramref name="slug"/> is accepted only to
    /// refuse a rename: a slug is immutable once created, because a relying party hard-codes it. Every
    /// other parameter is optional and touches only its own field; a non-null
    /// <paramref name="metadata"/> replaces the bag whole, so an empty one clears every key except
    /// <c>legacyOrganizationId</c>, the backfill's stamp, which survives any replacement.
    /// </summary>
    public async Task<OperationResult<OrganizationDto>> UpdateAsync(
        string id, string? name, string? brandingJson, string? slug, bool? enabled,
        bool? requireMembershipForTokens, bool? allowAutoMembership, Dictionary<string, string>? metadata,
        string actor, CancellationToken ct)
    {
        var org = await orgStore.GetAsync(id, ct);
        if (org is null)
            return OperationResult<OrganizationDto>.NotFound("organization_not_found");

        if (!string.IsNullOrWhiteSpace(slug) && !string.Equals(slug, org.Slug, StringComparison.Ordinal))
            return OperationResult<OrganizationDto>.Invalid("slug_immutable");

        if (brandingJson is not null && !IsJsonObject(brandingJson))
            return OperationResult<OrganizationDto>.Invalid("invalid_branding_json");

        if (!string.IsNullOrWhiteSpace(name))
            org.DisplayName = name;
        if (brandingJson is not null)
            org.BrandingJson = brandingJson;
        if (enabled.HasValue)
            org.Enabled = enabled.Value;
        if (requireMembershipForTokens.HasValue)
            org.RequireMembershipForTokens = requireMembershipForTokens.Value;
        if (allowAutoMembership.HasValue)
            org.AllowAutoMembership = allowAutoMembership.Value;
        if (metadata is not null)
        {
            // The backfill's legacy stamp outlives any replacement of the bag, so a re-run still matches
            // the organisation after an admin edits its metadata (see LegacyOrganizationValue.MetadataKey).
            var replacement = new Dictionary<string, string>(metadata);
            if (org.Metadata.TryGetValue(LegacyOrganizationValue.MetadataKey, out var stamp))
                replacement[LegacyOrganizationValue.MetadataKey] = stamp;
            org.Metadata = replacement;
        }
        org.UpdatedAt = DateTimeOffset.UtcNow;

        try
        {
            if (!await orgStore.TryReplaceAsync(org, ct))
                return OperationResult<OrganizationDto>.NotFound("organization_not_found");
        }
        catch (StoreItemTooLargeException)
        {
            return TooLarge<OrganizationDto>();
        }
        DropSignInRuleSnapshot();
        await audit.LogAsync(new AuditEntry(actor, "organization.updated", "organization", org.Id, org.Slug, OrganizationId: org.Id), ct);

        return OperationResult<OrganizationDto>.Ok(OrganizationDto.From(org));
    }

    /// <summary>
    /// Deletes an organisation with every membership pointing at it and the SCIM groups it owns, and revokes the
    /// SCIM tokens confined to it. The stores do not cascade, so the organisation's own row goes last: a deletion
    /// that failed half way still finds it, and sent again finishes, where rows left behind an organisation that
    /// is gone are not recoverable.
    /// </summary>
    /// <remarks>
    /// The host's apps are not asked about the groups: they are told of the deletion by the organisation's own
    /// event. A token that only tags its users with the organisation is another credential's business and stays.
    /// </remarks>
    public async Task<OperationResult<bool>> DeleteAsync(string id, string actor, CancellationToken ct)
    {
        var org = await orgStore.GetAsync(id, ct);
        if (org is null)
            return OperationResult<bool>.NotFound("organization_not_found");

        // The credentials first, so that a directory stops writing into what is being emptied.
        await RevokeScopedTokensAsync(id, actor, ct);
        foreach (var membership in await membershipStore.ListByOrganizationAsync(id, ct))
            await DeleteWithOrganizationAsync(membership, ct);
        await DeleteGroupsAsync(id, ct);

        try
        {
            await orgStore.DeleteAsync(id, ct);
        }
        catch (Exception ex)
        {
            // A store can fail after the row has gone, freeing what hung off it. That is a deletion that happened
            // and cannot be sent again, so the rest of it still runs.
            if (await orgStore.GetAsync(id, CancellationToken.None) is not null)
                throw;
            logger.LogError(ex, "Organization {OrganizationId} was deleted, but its store failed afterwards", id);
        }
        DropSignInRuleSnapshot();
        // Again, for a member saved by a request that had read the organisation before its row went. Not on the
        // caller's token: the organisation is gone, so this deletion cannot be sent again.
        // Its failure does not fail the deletion, for the same reason.
        try
        {
            foreach (var membership in await membershipStore.ListByOrganizationAsync(id, CancellationToken.None))
                await DeleteWithOrganizationAsync(membership, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check the memberships of organization {OrganizationId} after its deletion", id);
        }
        await audit.LogAsync(new AuditEntry(actor, "organization.deleted", "organization", id, org.Slug, OrganizationId: id), CancellationToken.None);

        return OperationResult<bool>.Ok(true);
    }

    /// <summary>
    /// Asked by whatever adds a membership, once the row is written: where the organisation has been deleted since
    /// the look that let the add through, its sweeps may have run before the row was there to take, so it is taken
    /// here.
    /// </summary>
    /// <returns>Whether the organisation is gone, and the add taken back.</returns>
    internal static async Task<bool> TakeBackIfDeletedAsync(
        IOrganizationStore orgStore, IUserStore userStore, IOrganizationMembershipStore membershipStore,
        OrganizationMembership written, ILogger logger)
    {
        // Not on the caller's token, here or below: the row is written.
        if (await orgStore.GetAsync(written.OrganizationId, CancellationToken.None) is not null)
            return false;
        await DeleteWithOrganizationAsync(
            orgStore, userStore, membershipStore, written, logger, CancellationToken.None);
        return true;
    }

    private Task DeleteWithOrganizationAsync(OrganizationMembership membership, CancellationToken ct) =>
        DeleteWithOrganizationAsync(orgStore, userStore, membershipStore, membership, logger, ct);

    // Deleting the organisation is not its people's accepting: somebody only invited is noted before the row goes.
    private static async Task DeleteWithOrganizationAsync(
        IOrganizationStore orgStore, IUserStore userStore, IOrganizationMembershipStore membershipStore,
        OrganizationMembership membership, ILogger logger, CancellationToken ct)
    {
        if (OpenInvitations.IsOpen(membership))
            await OpenInvitations.RememberDeletedAsync(membershipStore, userStore, membership, logger, ct);
        await DeleteMembershipAsync(orgStore, userStore, membershipStore,
            membership.OrganizationId, membership.UserId, logger, ct);
    }

    // A token store finds by hash or by client alone, so the organisation's tokens are found through the clients.
    // A client since deleted takes its tokens out of reach, and they no longer authenticate: the client is gone.
    private async Task RevokeScopedTokensAsync(string organizationId, string actor, CancellationToken ct)
    {
        if (tokenStore is null || clientStore is null)
            return;

        foreach (var client in await clientStore.GetAllAsync(ct))
        {
            foreach (var token in await tokenStore.GetByClientAsync(client.ClientId, ct))
            {
                if (!token.OrganizationScoped || token.IsRevoked || token.OrganizationId != organizationId)
                    continue;

                await tokenStore.RevokeAsync(token.TokenId, token.ClientId, ct);
                await audit.LogAsync(new AuditEntry(actor, "scim_token.revoked", "scim_token", token.TokenId, token.ClientId,
                    OrganizationId: organizationId), ct);
            }
        }
    }

    private async Task DeleteGroupsAsync(string organizationId, CancellationToken ct)
    {
        if (groupStore is null)
            return;

        var ownerKey = ScimClaims.OwnerKeyOf(organizationId);
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            // The first page each time, because every deletion moves the rest up. A store that still lists what
            // it deleted ends the loop rather than holding it.
            var (page, _) = await groupStore.ListAsync(ownerKey, 1, GroupDeletionPageSize, ct);
            var found = page.Where(group => deleted.Add(group.Id)).ToList();
            if (found.Count == 0)
                return;
            foreach (var group in found)
                await groupStore.DeleteAsync(group.Id, ct);
        }
    }

    /// <summary>
    /// One page of an organisation's memberships, in user-id order, with each member's email and name read
    /// from the user store (null when the user record no longer exists). Same cursor contract as
    /// <see cref="ListPageAsync"/>.
    /// </summary>
    public async Task<OperationResult<ResultPage<MembershipDto>>> ListMembersPageAsync(
        string organizationId, string? cursor, int? limit, CancellationToken ct)
    {
        if (await orgStore.GetAsync(organizationId, ct) is null)
            return OperationResult<ResultPage<MembershipDto>>.NotFound("organization_not_found");

        // Removed rows are no members, so more of the store's pages are read until this one is full.
        var wanted = KeysetCursor.ClampLimit(limit ?? DefaultPageSize);
        var members = new List<OrganizationMembership>();
        var next = NullIfEmpty(cursor);
        try
        {
            do
            {
                var page = await membershipStore.ListByOrganizationPageAsync(
                    organizationId, next, wanted - members.Count, ct);
                members.AddRange(page.Items.Where(member => member.Status != MembershipStatus.Removed));
                next = page.NextCursor;
            }
            while (next is not null && members.Count < wanted);
        }
        catch (ArgumentException)
        {
            return OperationResult<ResultPage<MembershipDto>>.Invalid("invalid_cursor", InvalidCursorMessage);
        }

        var dtos = new List<MembershipDto>(members.Count);
        foreach (var membership in members)
            dtos.Add(MembershipDto.From(membership, await userStore.GetAsync(membership.UserId, ct)));

        return OperationResult<ResultPage<MembershipDto>>.Ok(
            new ResultPage<MembershipDto> { Items = dtos, NextCursor = next });
    }

    /// <summary>
    /// Grants a membership, resolving the user by id (checked first) or by email. A role carrying a reserved
    /// prefix (<see cref="ReservedRolePrefixes"/>) is refused outright rather than silently stripped: this
    /// is an admin write, and a caller asking for tenant-level authority is told no, not quietly narrowed.
    /// </summary>
    public async Task<OperationResult<MembershipDto>> AddMemberAsync(
        string organizationId, string? userId, string? email, string? status, List<string>? roles,
        string actor, CancellationToken ct)
    {
        if (await orgStore.GetAsync(organizationId, ct) is null)
            return OperationResult<MembershipDto>.NotFound("organization_not_found");

        AuthUser? user = null;
        if (!string.IsNullOrWhiteSpace(userId))
            user = await userStore.GetAsync(userId, ct);
        else if (!string.IsNullOrWhiteSpace(email))
            user = await userStore.FindByEmailAsync(email, ct);

        if (user is null)
            return OperationResult<MembershipDto>.NotFound("user_not_found");

        var held = await membershipStore.GetAsync(organizationId, user.Id, ct);
        if (held is { Status: not MembershipStatus.Removed })
            return OperationResult<MembershipDto>.Conflict("membership_exists");

        var roleList = roles ?? [];
        if (roleList.Any(ReservedRolePrefixes.IsReserved))
            return OperationResult<MembershipDto>.Invalid("invalid_role");

        var resolvedStatus = string.IsNullOrWhiteSpace(status) ? MembershipStatus.Active : status;
        if (!IsValidStatus(resolvedStatus))
            return OperationResult<MembershipDto>.Invalid("invalid_status");

        var now = DateTimeOffset.UtcNow;
        var membership = new OrganizationMembership
        {
            OrganizationId = organizationId,
            UserId = user.Id,
            Roles = roleList,
            Status = resolvedStatus,
            // Added back short of active, an invitation nobody accepted stays one. Added as active, the
            // administrator vouches for them.
            InvitedAt = resolvedStatus == MembershipStatus.Active ? null : OpenInvitations.Since(user, held, organizationId),
            JoinedAt = resolvedStatus == MembershipStatus.Active ? now : null,
            CreatedAt = now,
        };

        // Only where there is still none, or the removed row: a directory may have created one since the look above.
        if (!await membershipStore.ReplaceIfUnchangedAsync(held, membership, ct))
        {
            // Or a deletion has taken the row as it was written, and then there is no membership to speak of.
            if (await orgStore.GetAsync(organizationId, ct) is null)
                return OperationResult<MembershipDto>.NotFound("organization_not_found");
            return OperationResult<MembershipDto>.Conflict(
                await membershipStore.GetAsync(organizationId, user.Id, ct) is { Status: not MembershipStatus.Removed }
                    ? "membership_exists"
                    : "membership_changed");
        }
        if (await TakeBackIfDeletedAsync(orgStore, userStore, membershipStore, membership, logger))
            return OperationResult<MembershipDto>.NotFound("organization_not_found");

        await RestoreTagAsync(orgStore, userStore, membershipStore, organizationId, user.Id, logger, CancellationToken.None);
        if (resolvedStatus == MembershipStatus.Active)
            await CloseForAdministratorAsync(organizationId, user.Id);
        await audit.LogAsync(new AuditEntry(actor, "organization.member.added", "organization", organizationId, $"user={user.Id}", OrganizationId: organizationId), ct);

        return OperationResult<MembershipDto>.Ok(MembershipDto.From(membership, user));
    }

    /// <summary>Updates a member's status and/or roles, with the same reserved-prefix refusal as
    /// <see cref="AddMemberAsync"/>. A move to <c>active</c> stamps <c>JoinedAt</c> if it was never set.</summary>
    public async Task<OperationResult<MembershipDto>> UpdateMemberAsync(
        string organizationId, string userId, string? status, List<string>? roles, string actor,
        CancellationToken ct)
    {
        OrganizationMembership membership;
        // Written only where the row is still the one read: a directory may suspend or remove the member at any
        // moment, and saving the old copy would undo it. Where it has changed, the request's own fields are applied
        // to the row as it now is.
        for (var attempt = 1; ; attempt++)
        {
            var read = await membershipStore.GetAsync(organizationId, userId, ct);
            if (read is null || read.Status == MembershipStatus.Removed)
                return OperationResult<MembershipDto>.NotFound("membership_not_found");

            // A copy: a store may hand out the instance it holds, which is what the write compares against.
            membership = OrganizationEventDiff.Clone(read)!;

            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!IsValidStatus(status))
                    return OperationResult<MembershipDto>.Invalid("invalid_status");
                if (status == MembershipStatus.Invited)
                    OpenInvitations.Reopen(membership);
                // An invitation a directory switched on has no JoinedAt yet: this request lets the person in.
                if (status == MembershipStatus.Active
                    && (membership.Status != MembershipStatus.Active || membership.InvitedAt is not null))
                    membership.JoinedAt ??= DateTimeOffset.UtcNow;
                membership.Status = status;
                // Suspending an invitation is not the person's accepting it.
                if (status != MembershipStatus.Active)
                    OpenInvitations.KeepOpen(membership, read);
                membership.NeverAdmitted = false;
            }

            if (roles is not null)
            {
                if (roles.Any(ReservedRolePrefixes.IsReserved))
                    return OperationResult<MembershipDto>.Invalid("invalid_role");
                membership.Roles = roles;
            }

            membership.UpdatedAt = DateTimeOffset.UtcNow;
            if (await membershipStore.ReplaceIfUnchangedAsync(read, membership, ct))
                break;
            if (attempt == 5)
                return OperationResult<MembershipDto>.Conflict("membership_changed");
        }

        // Made active by this request, or asked for again: an invitation or a suspension has ended.
        if (status == MembershipStatus.Active)
        {
            await RestoreTagAsync(orgStore, userStore, membershipStore, organizationId, userId, logger, CancellationToken.None);
            await CloseForAdministratorAsync(organizationId, userId);
        }
        await audit.LogAsync(new AuditEntry(actor, "organization.member.updated", "organization", organizationId, $"user={userId}", OrganizationId: organizationId), ct);
        // The row was read before it was saved, so the group roles saved with it may be ones a group has since
        // taken away. It is saved whether or not the one who asked is still there, and so is this.
        if (groupRoles is not null
            && await groupRoles.RefreshMemberAsync(organizationId, userId, CancellationToken.None) is { } given)
            membership.GroupRoles = [.. given];

        return OperationResult<MembershipDto>.Ok(
            MembershipDto.From(membership, await userStore.GetAsync(userId, ct)));
    }

    // An administrator adding or setting the member active ends the organisation's invitation, and lets in one a
    // directory's unfinished add had not. The membership is written by now, so a store's failure here does not fail
    // the request.
    private async Task CloseForAdministratorAsync(string organizationId, string userId)
    {
        try
        {
            // The row as stored: the mark names it.
            if (await membershipStore.GetAsync(organizationId, userId, CancellationToken.None) is { } row)
                await ChangeAccountAsync(userStore, userId,
                    account => OrganizationScimWriter.MarkAdmittedByAdministrator(account, row), CancellationToken.None);
            await OpenInvitations.CloseAsync(
                membershipStore, userStore, userId, organizationId, logger, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Could not end the invitation or the unfinished add of {UserId} to organization {OrganizationId}, "
                + "who is a member now; setting them active again ends it", userId, organizationId);
        }
    }

    /// <summary>
    /// Removes a membership outright (not a status change), with the person's places in the organisation's groups
    /// (left there, they would give the same person the groups' roles again if ever added back), and clears the
    /// account's <see cref="AuthUser.OrganizationId"/> when it names this organisation, by its id or by the legacy
    /// value it was backfilled from.
    /// </summary>
    public async Task<OperationResult<bool>> RemoveMemberAsync(
        string organizationId, string userId, string actor, CancellationToken ct)
    {
        if (await membershipStore.GetAsync(organizationId, userId, ct) is not { } row)
            return OperationResult<bool>.NotFound("membership_not_found");

        // Removal is not acceptance: before the row goes, which is what says an invitation is open.
        await OpenInvitations.RememberAsync(userStore, row, logger, ct);
        // Before the row goes, which is the only record that the organisation's directory had them.
        if (row.Status == MembershipStatus.Removed ? row.Scim is not null : row.Scim is { Unlinked: false })
            await RememberDirectoryHadAsync(userStore, organizationId, userId, logger, ct);
        // And that the directory made the account, which its adding them again keeps.
        if (row.Scim is { CreatedAccount: true })
            await RememberDirectoryMadeAsync(userStore, organizationId, userId, logger, ct);

        // The membership last, because it is what a repeated removal is allowed by.
        if (groupStore is not null)
            await AccountArtefactPurge.RemoveFromGroupsAsync(userId, groupStore, ScimClaims.OwnerKeyOf(organizationId), ct);
        await DeleteMembershipAsync(organizationId, userId, ct);
        // Again, for a group they were put in between the two, by somebody who still saw a member. Not on the
        // caller's token, and its failure does not fail the removal: the membership is gone, so none can be repeated.
        if (groupStore is not null)
        {
            try
            {
                await AccountArtefactPurge.RemoveFromGroupsAsync(
                    userId, groupStore, ScimClaims.OwnerKeyOf(organizationId), CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not check the groups of {UserId} after their removal from organization {OrganizationId}",
                    userId, organizationId);
            }
        }

        await audit.LogAsync(new AuditEntry(actor, "organization.member.removed", "organization", organizationId, $"user={userId}", OrganizationId: organizationId), ct);

        return OperationResult<bool>.Ok(true);
    }

    /// <summary>
    /// Deletes a membership row together with the account tag naming the same organisation.
    /// </summary>
    /// <remarks>
    /// A deleted row leaves nothing behind in any store, so a tag left in place would read as an account
    /// that had never been a member, and would go on supplying <c>org_id</c>. The tag is cleared FIRST: a
    /// failure between the two writes leaves the membership, never the tag alone. The tag is then settled against
    /// the row as it is, for an add that wrote between them.
    /// </remarks>
    private Task DeleteMembershipAsync(string organizationId, string userId, CancellationToken ct) =>
        DeleteMembershipAsync(orgStore, userStore, membershipStore, organizationId, userId, logger, ct);

    /// <inheritdoc cref="DeleteMembershipAsync(string, string, CancellationToken)"/>
    internal static async Task DeleteMembershipAsync(
        IOrganizationStore orgStore, IUserStore userStore, IOrganizationMembershipStore membershipStore,
        string organizationId, string userId, ILogger logger, CancellationToken ct)
    {
        await ClearTagAsync(orgStore, userStore, membershipStore, organizationId, userId, logger, ct);
        await membershipStore.DeleteAsync(organizationId, userId, ct);
        // Not on the caller's token, and its failure does not fail the removal: the membership is gone, so none can
        // be repeated.
        try
        {
            await SettleTagAsync(
                orgStore, userStore, membershipStore, organizationId, userId, logger, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check the account of {UserId} after their removal from organization {OrganizationId}",
                userId, organizationId);
        }
    }

    // Followed by an organisation's id: what a removal from it took off the account's tag, so that adding the
    // person back puts it on again; that its directory had them linked when an administrator deleted the
    // membership, which lets the directory add them again; and that its directory made the account, of somebody
    // whom either of the two has since removed.
    internal const string ClearedTagAttribute = OwnMarks.Record + "cleared_organization:";
    internal const string DirectoryHadAttribute = OwnMarks.Record + "directory_had:";
    internal const string DirectoryMadeAttribute = OwnMarks.Record + "directory_made:";

    /// <summary>
    /// Clears the account tag where it names this organisation, unless it is a legacy value that also names one
    /// the person is an active member of, and notes on the account what it held.
    /// </summary>
    /// <returns>Whether this wrote the account.</returns>
    internal static async Task<bool> ClearTagAsync(
        IOrganizationStore orgStore, IUserStore userStore, IOrganizationMembershipStore membershipStore,
        string organizationId, string userId, ILogger logger, CancellationToken ct)
    {
        // Still there for every caller, DeleteAsync included: it deletes the memberships first. Null only
        // for a row orphaned earlier, where the id is all there is to compare with.
        var organization = await orgStore.GetAsync(organizationId, ct);

        for (var attempt = 0; ; attempt++)
        {
            var user = await userStore.GetAsync(userId, ct);
            if (user?.OrganizationId is not { } tag || !await TagNamesAsync(orgStore, tag, organizationId, organization, ct))
                return false;
            if (!string.Equals(tag, organizationId, StringComparison.Ordinal)
                && await NamesAnotherMembershipAsync(orgStore, membershipStore, tag, organizationId, userId, ct))
                return false;

            NoteRemoval(user, ClearedTagAttribute, organizationId, tag, logger);
            user.OrganizationId = null;
            user.UpdatedAt = DateTimeOffset.UtcNow;
            try
            {
                await userStore.UpdateAsync(user, ct);
                return true;
            }
            catch (UserNotFoundException)
            {
                return false; // Deleted since the read: there is no field left to clear.
            }
            catch (InvalidOperationException) when (attempt < 2)
            {
                // The store refused a stale write; the next pass re-reads.
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="legacyValue"/> also names another organisation that the user is an active member of.
    /// </summary>
    private static async Task<bool> NamesAnotherMembershipAsync(
        IOrganizationStore orgStore, IOrganizationMembershipStore membershipStore, string legacyValue,
        string organizationId, string userId, CancellationToken ct)
    {
        foreach (var listed in await membershipStore.ListByUserAsync(userId, ct))
        {
            if (string.Equals(listed.OrganizationId, organizationId, StringComparison.Ordinal)) continue;

            var other = await orgStore.GetAsync(listed.OrganizationId, ct);
            if (other is not null && LegacyOrganizationValue.Matches(other, legacyValue)
                && (await membershipStore.GetAsync(other.Id, userId, ct))?.Status == MembershipStatus.Active)
                return true;
        }

        return false;
    }

    private static Task RememberDirectoryHadAsync(
        IUserStore userStore, string organizationId, string userId, ILogger logger, CancellationToken ct) =>
        ChangeAccountAsync(userStore, userId,
            user => NoteRemoval(user, DirectoryHadAttribute, organizationId, "true", logger), ct);

    internal static Task RememberDirectoryMadeAsync(
        IUserStore userStore, string organizationId, string userId, ILogger logger, CancellationToken ct) =>
        ChangeAccountAsync(userStore, userId,
            user => NoteRemoval(user, DirectoryMadeAttribute, organizationId, "true", logger), ct);

    /// <summary>
    /// How many organisations an account is remembered as removed from: those with an open invitation first, then the
    /// latest.
    /// </summary>
    private const int RemovalsRemembered = 20;

    /// <summary>
    /// Notes a removal from <paramref name="organizationId"/> as "{when, in ticks}|{value}", first dropping what was
    /// noted of the organisations removed from longest ago where there would be too many, keeping those with an open
    /// invitation before any other.
    /// </summary>
    internal static bool NoteRemoval(AuthUser user, string note, string organizationId, string value, ILogger logger)
    {
        var dropped = user.CustomAttributes
            .Select(a => (a.Key, Organization: NotedOrganization(a.Key), At: a.Value.Split('|')[0]))
            .Where(a => a.Organization is not null && a.Organization != organizationId)
            .GroupBy(a => a.Organization)
            .OrderByDescending(g => g.Any(a => IsInvitation(a.Key)))
            .ThenByDescending(g => g.Max(a => long.TryParse(a.At, out var at) ? at : 0))
            .Skip(RemovalsRemembered - 1)
            .SelectMany(g => g.Select(a => a.Key))
            .ToList();
        foreach (var key in dropped)
        {
            user.CustomAttributes.Remove(key);
            if (IsInvitation(key))
                logger.LogWarning(
                    "User {UserId} has notes of too many organizations: the open invitation of organization "
                    + "{OrganizationId} is no longer remembered", user.Id, key[OpenInvitations.NoteAttribute.Length..]);
        }

        return OwnMarks.TryAdd(user, note + organizationId, $"{DateTime.UtcNow.Ticks}|{value}", logger);
    }

    private static bool IsInvitation(string attribute) =>
        attribute.StartsWith(OpenInvitations.NoteAttribute, StringComparison.Ordinal);

    private static string? NotedOrganization(string attribute) =>
        attribute.StartsWith(ClearedTagAttribute, StringComparison.Ordinal) ? attribute[ClearedTagAttribute.Length..]
        : attribute.StartsWith(DirectoryHadAttribute, StringComparison.Ordinal) ? attribute[DirectoryHadAttribute.Length..]
        : attribute.StartsWith(DirectoryMadeAttribute, StringComparison.Ordinal) ? attribute[DirectoryMadeAttribute.Length..]
        : attribute.StartsWith(OpenInvitations.NoteAttribute, StringComparison.Ordinal)
            ? attribute[OpenInvitations.NoteAttribute.Length..]
        : null;

    internal static string NotedValue(string note) => note[(note.IndexOf('|') + 1)..];

    /// <summary>
    /// For somebody whose membership is active again: puts back the account tag a removal from the organisation took off,
    /// where nothing has taken its place, and drops the notes the removal left. A legacy value that also names a
    /// second organisation is noted under whichever removal took it off, and is put back by joining either.
    /// </summary>
    /// <remarks>
    /// Never throws for a store's failure: the membership is written by then, and the caller's request has done
    /// what it asked. The tag can be set on the user.
    /// </remarks>
    internal static async Task RestoreTagAsync(
        IOrganizationStore orgStore, IUserStore userStore, IOrganizationMembershipStore membershipStore,
        string organizationId, string userId, ILogger logger, CancellationToken ct)
    {
        try
        {
            // Only an active membership gets it back: an invitation or a suspension keeps the note for the day there
            // is one. Nothing is taken off here either; an account may name an organisation it has no row in.
            var row = await membershipStore.GetAsync(organizationId, userId, ct);
            if (row?.Status != MembershipStatus.Active)
                return;

            await SettleTagAsync(orgStore, userStore, membershipStore, organizationId, userId, logger, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Could not put organization {OrganizationId} back on the account of {UserId}, who is a member again",
                organizationId, userId);
        }
    }

    /// <summary>
    /// After an organisation's directory has written a removed row over a member, on an address the organisation
    /// holds: the tag comes off, whatever ran between the removal clearing it and writing the row. Never throws for a
    /// store's failure, the removal being done.
    /// </summary>
    internal static async Task SettleRemovedRowAsync(
        IOrganizationStore orgStore, IUserStore userStore, IOrganizationMembershipStore membershipStore,
        string organizationId, string userId, ILogger logger)
    {
        try
        {
            await SettleTagAsync(orgStore, userStore, membershipStore, organizationId, userId, logger,
                CancellationToken.None, takeOffUnderRemoved: true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check the account of {UserId} after their removal from organization {OrganizationId}",
                userId, organizationId);
        }
    }

    /// <summary>
    /// Brings the account's tag into line with the membership as it now is, and reads the membership again after
    /// writing: an add and a removal of one person can run side by side, each writing the row and the account.
    /// </summary>
    private static async Task SettleTagAsync(
        IOrganizationStore orgStore, IUserStore userStore, IOrganizationMembershipStore membershipStore,
        string organizationId, string userId, ILogger logger, CancellationToken ct, bool takeOffUnderRemoved = false)
    {
        var putBack = false;
        for (var pass = 0; pass < 3; pass++)
        {
            var row = await membershipStore.GetAsync(organizationId, userId, ct);
            bool wrote;
            if (row?.Status == MembershipStatus.Active)
            {
                (wrote, var set) = await PutTagBackAsync(orgStore, userStore, organizationId, userId, ct);
                putBack |= set;
            }
            else
            {
                // An invitation or a suspension leaves the tag as it is: one put there by the host stays for
                // somebody invited, and a suspended row outranks it where it is read. So does a removed row, which
                // may stand beside a tag on purpose, on an address outside the organisation's domains, for its
                // directory to add by. Inside them it comes off: after the removal that wrote the row, or where
                // this call put it back and the row was written meanwhile.
                var takeOff = row is null || (row.Status == MembershipStatus.Removed
                    && (takeOffUnderRemoved
                        || putBack && await HoldsAddressAsync(orgStore, userStore, organizationId, userId, ct)));
                if (!takeOff)
                    return;
                wrote = await ClearTagAsync(orgStore, userStore, membershipStore, organizationId, userId, logger, ct);
            }

            if (!wrote)
                return;
        }
    }

    // Whether the account's address is in a domain the organisation has verified, or under one.
    private static async Task<bool> HoldsAddressAsync(
        IOrganizationStore orgStore, IUserStore userStore, string organizationId, string userId, CancellationToken ct)
    {
        var organization = await orgStore.GetAsync(organizationId, ct);
        var domain = Authagonal.Core.Services.EmailDomain.Of((await userStore.GetAsync(userId, ct))?.Email);
        return organization is not null && !string.IsNullOrEmpty(domain) && organization.Domains.Any(d =>
            d.VerifiedAt is not null
            && (string.Equals(domain, d.Domain, StringComparison.OrdinalIgnoreCase)
                || domain.EndsWith("." + d.Domain, StringComparison.OrdinalIgnoreCase)));
    }

    // Whether the account was written, and whether that write put a value on the tag.
    private static async Task<(bool Wrote, bool Set)> PutTagBackAsync(
        IOrganizationStore orgStore, IUserStore userStore, string organizationId, string userId, CancellationToken ct)
    {
        var shared = await NoteUnderAnotherNamingAsync(orgStore, userStore, organizationId, userId, ct);
        var renamed = await RenamedAwayFromAsync(orgStore, userStore, organizationId, userId, ct);
        var set = false;
        var wrote = await ChangeAccountAsync(userStore, userId, user =>
        {
            set = false;
            var cleared = user.CustomAttributes.Remove(ClearedTagAttribute + organizationId, out var noted);
            var had = user.CustomAttributes.Remove(DirectoryHadAttribute + organizationId);
            // Another organisation's note is used only where it fills an empty tag; otherwise it stays for that one.
            if (!cleared && shared is not null && string.IsNullOrEmpty(user.OrganizationId))
                cleared = user.CustomAttributes.Remove(shared, out noted);
            if (cleared && string.IsNullOrEmpty(user.OrganizationId))
            {
                var value = NotedValue(noted!);
                user.OrganizationId = value == renamed ? organizationId : value;
                set = true;
            }
            return cleared || had;
        }, ct);
        return (wrote, wrote && set);
    }

    // What the removal from this organisation noted, where that no longer names it: the organisation has been renamed
    // since, say.
    private static async Task<string?> RenamedAwayFromAsync(
        IOrganizationStore orgStore, IUserStore userStore, string organizationId, string userId, CancellationToken ct)
    {
        var user = await userStore.GetAsync(userId, ct);
        if (user is null || !user.CustomAttributes.TryGetValue(ClearedTagAttribute + organizationId, out var note)
            || await orgStore.GetAsync(organizationId, ct) is not { } organization)
            return null;

        return await TagNamesAsync(orgStore, NotedValue(note), organizationId, organization, ct) ? null : NotedValue(note);
    }

    // The latest note, of a removal from another organisation, that holds a value naming this one too.
    private static async Task<string?> NoteUnderAnotherNamingAsync(
        IOrganizationStore orgStore, IUserStore userStore, string organizationId, string userId, CancellationToken ct)
    {
        var user = await userStore.GetAsync(userId, ct);
        if (user is null || !string.IsNullOrEmpty(user.OrganizationId)
            || user.CustomAttributes.ContainsKey(ClearedTagAttribute + organizationId))
            return null;

        var notes = user.CustomAttributes
            .Where(a => a.Key.StartsWith(ClearedTagAttribute, StringComparison.Ordinal))
            .OrderByDescending(a => long.TryParse(a.Value.Split('|')[0], out var at) ? at : 0)
            .ToList();
        if (notes.Count == 0)
            return null;

        var organization = await orgStore.GetAsync(organizationId, ct);
        foreach (var note in notes)
        {
            if (await TagNamesAsync(orgStore, NotedValue(note.Value), organizationId, organization, ct))
                return note.Key;
        }

        return null;
    }

    /// <summary>Whether a removal from any organisation took something off the account's tag.</summary>
    internal static bool HasClearedTag(AuthUser user) =>
        user.CustomAttributes.Keys.Any(k => k.StartsWith(ClearedTagAttribute, StringComparison.Ordinal));

    // Written against the revision read, and read again when the store refuses it. `change` says whether there is
    // anything to write. Returns whether it was written.
    internal static async Task<bool> ChangeAccountAsync(
        IUserStore userStore, string userId, Func<AuthUser, bool> change, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var user = await userStore.GetAsync(userId, ct);
            if (user is null || !change(user))
                return false;

            user.UpdatedAt = DateTimeOffset.UtcNow;
            try
            {
                await userStore.UpdateAsync(user, ct);
                return true;
            }
            catch (UserNotFoundException)
            {
                return false; // Deleted since the read.
            }
            catch (InvalidOperationException) when (attempt < 2)
            {
                // The store refused a stale write.
            }
        }
    }

    /// <summary>
    /// True when the account tag <paramref name="tag"/> names this organisation: it is the id, or it is the
    /// legacy value the organisation was backfilled from and no organisation has it as an id. A tag that is
    /// some organisation's id names that one (as <see cref="OrganizationSelector"/> reads it), even where the
    /// backfill stamped a second organisation with it.
    /// </summary>
    internal static async Task<bool> TagNamesAsync(
        IOrganizationStore orgStore, string tag, string organizationId, Organization? organization, CancellationToken ct)
    {
        if (string.Equals(tag, organizationId, StringComparison.Ordinal)) return true;
        if (organization is null || !LegacyOrganizationValue.Matches(organization, tag)) return false;
        return await orgStore.GetAsync(tag, ct) is null;
    }

    /// <summary>
    /// Every organisation a user belongs to. A membership whose organisation no longer exists is skipped
    /// rather than surfaced with blank fields.
    /// </summary>
    public async Task<IReadOnlyList<UserOrganizationDto>> ListUserOrganizationsAsync(
        string userId, CancellationToken ct)
    {
        var results = new List<UserOrganizationDto>();
        foreach (var listed in await membershipStore.ListByUserAsync(userId, ct))
        {
            var org = await orgStore.GetAsync(listed.OrganizationId, ct);
            if (org is null) continue;
            // This list reads the copy kept by user, which a group change writes apart from the membership: a half-made
            // or a crossed write leaves it with other group roles, and the membership's are the ones tokens carry.
            var row = await membershipStore.GetAsync(listed.OrganizationId, userId, ct) ?? listed;
            if (row.Status == MembershipStatus.Removed) continue;
            // A copy left saying removed by a half-made add says nothing of the member there is.
            var membership = listed.Status == MembershipStatus.Removed ? row : listed;
            results.Add(new UserOrganizationDto
            {
                OrganizationId = org.Id,
                Slug = org.Slug,
                Name = org.DisplayName,
                Status = membership.Status,
                Roles = membership.Roles,
                GroupRoles = row.GroupRoles.Count > 0 ? row.GroupRoles : null,
            });
        }
        return results;
    }

    // ── Email domains ──────────────────────────────────────────────────────────────────────────────
    //
    // A verified domain lets the library auto-join a user whose confirmed email sits under it
    // (OrganizationSelector, gated on AllowAutoMembership). The library only stores the claim; proving it
    // is this class's job, via a TXT record carrying a per-domain random token.

    /// <summary>
    /// Claims <paramref name="domain"/> for an organisation, unverified, minting the token its proof
    /// record must carry. One domain belongs to at most one organisation, verified or not: otherwise a
    /// user's email could qualify them for two organisations at once. With <paramref name="verified"/> the
    /// claim is recorded as verified with no DNS proof, on a new claim and on an existing unverified one; a
    /// domain another organisation holds is still refused.
    /// </summary>
    public async Task<OperationResult<OrganizationDomainDto>> AddDomainAsync(
        string organizationId, string? domain, string actor, CancellationToken ct, bool verified = false)
    {
        var org = await orgStore.GetAsync(organizationId, ct);
        if (org is null)
            return OperationResult<OrganizationDomainDto>.NotFound("organization_not_found");

        if (!TryNormalizeDomain(domain, out var normalized))
            return OperationResult<OrganizationDomainDto>.Invalid("domain_invalid",
                "Enter a bare domain such as acme.com: no scheme, path, port, wildcard or @.");

        var existing = org.Domains.FirstOrDefault(d => d.Domain == normalized);
        if (existing is not null && !verified)
            return OperationResult<OrganizationDomainDto>.Conflict("domain_exists",
                $"{normalized} is already on this organization.");

        if (await FindOtherHolderAsync(org.Id, normalized, ct) is { } holder)
            return OperationResult<OrganizationDomainDto>.Conflict("domain_taken",
                $"{normalized} is already claimed by the organization '{holder.Slug}'. Remove it there first.");

        // verified: the caller says the domain is proven, so the claim is stamped now with no DNS check
        // (the admin route's `"verified": true`), and keeps no token, so the re-check looks for no record of it.
        // An existing claim already carrying a stamp is left as it is.
        if (existing is not null)
        {
            if (existing.VerifiedAt is null)
            {
                OrganizationDomain? stamped;
                try
                {
                    stamped = await TryEditClaimAsync(org.Id, normalized, (stored, held) =>
                    {
                        if (held.VerifiedAt is not null) return false;
                        held.VerifiedAt = DateTimeOffset.UtcNow;
                        held.VerificationToken = "";
                        stored.UpdatedAt = DateTimeOffset.UtcNow;
                        return true;
                    }, ct);
                }
                catch (StoreItemTooLargeException)
                {
                    return TooLarge<OrganizationDomainDto>();
                }

                if (stamped is null)
                {
                    // Removed, deleted or verified since it was read.
                    org = await orgStore.GetAsync(organizationId, ct);
                    existing = org?.Domains.FirstOrDefault(d => d.Domain == normalized);
                    if (org is null || existing is null)
                        return OperationResult<OrganizationDomainDto>.NotFound(
                            org is null ? "organization_not_found" : "domain_not_found");
                    return existing.VerifiedAt is not null
                        ? OperationResult<OrganizationDomainDto>.Ok(OrganizationDomainDto.From(existing, org.DomainsCheckedAt))
                        : OperationResult<OrganizationDomainDto>.Conflict("domain_exists",
                            $"{normalized} could not be marked verified because the organization kept changing. Try again.");
                }

                existing = stamped;
                DropSignInRuleSnapshot();
                if (await WithdrawIfTakenAsync(org.Id, normalized, remove: false) is { } rival)
                    return DomainTaken(normalized, rival);

                await audit.LogAsync(new AuditEntry(actor, "organization.domain_verified", "organization", org.Id,
                    $"domain={normalized} verified=true proof=none", OrganizationId: org.Id), CancellationToken.None);
            }

            return OperationResult<OrganizationDomainDto>.Ok(OrganizationDomainDto.From(existing, org.DomainsCheckedAt));
        }

        var claim = new OrganizationDomain
        {
            Domain = normalized,
            VerificationToken = verified ? "" : NewVerificationToken(),
            CreatedAt = DateTimeOffset.UtcNow,
            VerifiedAt = verified ? DateTimeOffset.UtcNow : null,
        };
        org.Domains.Add(claim);
        org.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            if (!await orgStore.TryReplaceAsync(org, ct))
                return OperationResult<OrganizationDomainDto>.NotFound("organization_not_found");
        }
        catch (StoreItemTooLargeException)
        {
            return TooLarge<OrganizationDomainDto>();
        }
        DropSignInRuleSnapshot();
        if (verified && await WithdrawIfTakenAsync(org.Id, normalized, remove: true) is { } winner)
            return DomainTaken(normalized, winner);

        await audit.LogAsync(new AuditEntry(actor, "organization.domain_added", "organization", org.Id,
            verified ? $"domain={normalized} verified=true proof=none" : $"domain={normalized}", OrganizationId: org.Id),
            verified ? CancellationToken.None : ct);

        return OperationResult<OrganizationDomainDto>.Ok(OrganizationDomainDto.From(claim));
    }

    /// <summary>
    /// Checks the domain's TXT record and, on a match, stamps <see cref="OrganizationDomain.VerifiedAt"/>.
    /// Idempotent once verified, unless the domain has lapsed: then the record is checked again, and a match
    /// lifts the lapse. A claim to be checked that holds no token is given one first. A failed check is a
    /// conflict <c>verification_failed</c>, never a success
    /// carrying <c>verified: false</c>: a caller polling for success must not be able to mistake a miss
    /// for one.
    /// </summary>
    public async Task<OperationResult<OrganizationDomainDto>> VerifyDomainAsync(
        string organizationId, string domain, string actor, CancellationToken ct)
    {
        var org = await orgStore.GetAsync(organizationId, ct);
        if (org is null)
            return OperationResult<OrganizationDomainDto>.NotFound("organization_not_found");

        var normalized = OrganizationDomain.Normalize(domain);
        var claim = org.Domains.FirstOrDefault(d => d.Domain == normalized);
        if (claim is null)
            return OperationResult<OrganizationDomainDto>.NotFound("domain_not_found");

        if (claim.VerifiedAt is not null && claim.LapsedAt is null)
            return OperationResult<OrganizationDomainDto>.Ok(OrganizationDomainDto.From(claim, org.DomainsCheckedAt));

        // AddDomainAsync refuses a domain another organisation holds, but that check is read-then-write;
        // re-asking here means a lost race can never end with two organisations VERIFIED on one domain.
        if (await FindOtherHolderAsync(org.Id, normalized, ct) is { } holder)
            return OperationResult<OrganizationDomainDto>.Conflict("domain_taken",
                $"{normalized} is also claimed by the organization '{holder.Slug}'. Remove one of the claims first.");

        // A claim with no token has no record to look for, and a value naming none proves nothing. It gets
        // one here, so the answer below spells out a record that can be published. The listing above takes a
        // while, so the token goes into the organisation as it is stored now.
        if (string.IsNullOrWhiteSpace(claim.VerificationToken))
        {
            OrganizationDomain? given;
            try
            {
                given = await TryEditClaimAsync(org.Id, normalized, (stored, held) =>
                {
                    if (!string.IsNullOrWhiteSpace(held.VerificationToken)
                        || held is { VerifiedAt: not null, LapsedAt: null }) return false;
                    held.VerificationToken = NewVerificationToken();
                    stored.UpdatedAt = _clock.GetUtcNow();
                    return true;
                }, ct);
            }
            catch (StoreItemTooLargeException)
            {
                return TooLarge<OrganizationDomainDto>();
            }

            if (given is not null) DropSignInRuleSnapshot();

            // The stored token is the one to look for, whichever request gave it.
            org = await orgStore.GetAsync(organizationId, ct);
            claim = org?.Domains.FirstOrDefault(d => d.Domain == normalized);
            if (org is null || claim is null)
                return OperationResult<OrganizationDomainDto>.NotFound(
                    org is null ? "organization_not_found" : "domain_not_found");
            if (claim.VerifiedAt is not null && claim.LapsedAt is null)
                return OperationResult<OrganizationDomainDto>.Ok(OrganizationDomainDto.From(claim, org.DomainsCheckedAt));
            if (string.IsNullOrWhiteSpace(claim.VerificationToken))
                return OperationResult<OrganizationDomainDto>.Conflict("verification_failed",
                    $"{normalized} could not be given a record to publish because the organization kept changing. Try again.");
        }

        var token = claim.VerificationToken;
        var check = await CheckTxtRecordAsync(normalized, token, ct);
        if (!check.Verified)
            return OperationResult<OrganizationDomainDto>.Conflict("verification_failed", check.Message);

        // The DNS lookup can take seconds, so the result goes into the organisation as it is stored now, and
        // only into the claim whose record was found: removed and added again, a claim has another token.
        var now = _clock.GetUtcNow();
        var action = "organization.domain_verified";
        var applied = false;
        OrganizationDomain? confirmed;
        DateTimeOffset? checkedAt = null;
        try
        {
            confirmed = await TryEditClaimAsync(org.Id, normalized, (stored, held) =>
            {
                if (!string.Equals(held.VerificationToken, token, StringComparison.Ordinal)) return false;
                checkedAt = stored.DomainsCheckedAt;
                // Found already, by another request or the re-check, or by an earlier attempt of this one whose
                // reply was lost. Nothing is added to it, which a full row would refuse; the row is written as it
                // is only to finish this request's own attempt.
                // Only an earlier attempt of this one left this check's own time on it.
                if (held is { VerifiedAt: not null, LapsedAt: null })
                    return applied && (held.VerifiedAt == now || held.LastConfirmedAt == now);
                applied = true;
                action = held.LapsedAt is null ? "organization.domain_verified" : "organization.domain_recovered";
                // A first verification is its own date. A recovery keeps the time of this check, which is later
                // than the organisation's stamp.
                MarkConfirmed(held, held.VerifiedAt is null ? null : now);
                held.VerifiedAt ??= now;
                stored.UpdatedAt = now;
                return true;
            }, ct);
        }
        catch (StoreItemTooLargeException)
        {
            return TooLarge<OrganizationDomainDto>();
        }

        if (confirmed is null)
        {
            org = await orgStore.GetAsync(organizationId, ct);
            claim = org?.Domains.FirstOrDefault(d => d.Domain == normalized);
            if (org is null || claim is null)
                return OperationResult<OrganizationDomainDto>.NotFound(
                    org is null ? "organization_not_found" : "domain_not_found");
            // Verified since it was read, as by the re-check or by being added again as verified: nothing is left to
            // prove. A claim added so holds no token, so there is no record to ask for.
            if (claim.VerifiedAt is not null && claim.LapsedAt is null)
                return OperationResult<OrganizationDomainDto>.Ok(OrganizationDomainDto.From(claim, org.DomainsCheckedAt));
            return OperationResult<OrganizationDomainDto>.Conflict("verification_failed",
                string.Equals(claim.VerificationToken, token, StringComparison.Ordinal)
                    ? $"The check of {normalized} could not be recorded because the organization kept changing. Try again."
                    : $"The claim on {normalized} changed while its record was being looked up. Add a TXT record at "
                        + $"{OrganizationDomainRecord.Name(normalized)} with the value "
                        + $"{OrganizationDomainRecord.Value(claim.VerificationToken)}.");
        }

        DropSignInRuleSnapshot();
        if (await WithdrawIfTakenAsync(org.Id, normalized, remove: false) is { } rival)
            return DomainTaken(normalized, rival);

        await audit.LogAsync(new AuditEntry(actor, action, "organization", org.Id, $"domain={normalized}", OrganizationId: org.Id), CancellationToken.None);

        return OperationResult<OrganizationDomainDto>.Ok(OrganizationDomainDto.From(confirmed, checkedAt));
    }

    // Edits a claim in the organisation as it is stored now, so that nothing changed since an earlier read is
    // written back, and nothing removed since then is written again. The store refuses a write when the row
    // changes underneath it, and the edit is then tried again. The edit answers false when the claim is not one
    // to change. The claim as written; null when it was not written.
    private async Task<OrganizationDomain?> TryEditClaimAsync(
        string organizationId, string domain, Func<Organization, OrganizationDomain, bool> edit, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            OrganizationDomain? edited = null;
            var written = await orgStore.TryUpdateAsync(organizationId, stored =>
            {
                edited = null;
                var held = stored.Domains.FirstOrDefault(d => d?.Domain == domain);
                if (held is null || !edit(stored, held)) return false;
                edited = held;
                return true;
            }, ct);

            if (written) return edited;
            if (edited is null) break;
        }

        return null;
    }

    /// <summary>Drops a domain claim, verified or not. Existing memberships are untouched: removing the
    /// domain stops future auto-joins, it does not evict anyone.</summary>
    public async Task<OperationResult<bool>> RemoveDomainAsync(
        string organizationId, string domain, string actor, CancellationToken ct)
    {
        var org = await orgStore.GetAsync(organizationId, ct);
        if (org is null)
            return OperationResult<bool>.NotFound("organization_not_found");

        var normalized = OrganizationDomain.Normalize(domain);
        if (org.Domains.RemoveAll(d => d.Domain == normalized) == 0)
            return OperationResult<bool>.NotFound("domain_not_found");

        org.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            if (!await orgStore.TryReplaceAsync(org, ct))
                return OperationResult<bool>.NotFound("organization_not_found");
        }
        catch (StoreItemTooLargeException)
        {
            return TooLarge<bool>();
        }
        DropSignInRuleSnapshot();

        await audit.LogAsync(new AuditEntry(actor, "organization.domain_removed", "organization", org.Id, $"domain={normalized}", OrganizationId: org.Id), ct);

        return OperationResult<bool>.Ok(true);
    }

    /// <summary>
    /// Looks again once a verified claim is saved, because the holder check before it is read-then-write. When
    /// another organisation holds the domain verified too, this claim gives way: removed, or unstamped. At most
    /// one of two racing claims survives, as whichever saves later sees the other; where each saves before
    /// either looks, both give way and either can be made again.
    /// </summary>
    /// <remarks>
    /// Not on the caller's token, and a failure is logged rather than thrown: the claim is saved, a repeat of
    /// the request neither looks again nor audits, and the caller's audit row has still to be written.
    /// </remarks>
    private async Task<Organization?> WithdrawIfTakenAsync(string organizationId, string domain, bool remove)
    {
        try
        {
            Organization? rival = null;
            foreach (var other in await orgStore.ListAsync(CancellationToken.None))
                if (other.Id != organizationId && other.Domains.Any(d => d.Domain == domain && d.VerifiedAt is not null))
                    rival = other;
            if (rival is null)
                return null;

            if (await orgStore.GetAsync(organizationId, CancellationToken.None) is { } org)
            {
                if (remove)
                    org.Domains.RemoveAll(d => d.Domain == domain);
                else if (org.Domains.FirstOrDefault(d => d.Domain == domain) is { } claim)
                {
                    claim.VerifiedAt = null;
                    // Back to a claim that can be proven by DNS, which needs a token to publish.
                    if (claim.VerificationToken.Length == 0) claim.VerificationToken = NewVerificationToken();
                }
                org.UpdatedAt = DateTimeOffset.UtcNow;
                // Deleted meanwhile, there is no claim left to withdraw.
                await orgStore.TryReplaceAsync(org, CancellationToken.None);
                DropSignInRuleSnapshot();
            }

            return rival;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check whether another organization holds {Domain}, claimed verified by {OrganizationId}",
                domain, organizationId);
            return null;
        }
    }

    // 256 bits, base64url: URL- and DNS-TXT-safe, and unguessable, so seeing one organisation's record tells
    // nobody another's.
    private static string NewVerificationToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private static OperationResult<OrganizationDomainDto> DomainTaken(string domain, Organization holder) =>
        OperationResult<OrganizationDomainDto>.Conflict("domain_taken",
            $"{domain} is already claimed by the organization '{holder.Slug}'. Remove it there first.");

    /// <summary>Another organisation holding <paramref name="domain"/>, verified or not. A full listing:
    /// domain claims are not indexed, and this runs only on an operator's add/verify.</summary>
    private async Task<Organization?> FindOtherHolderAsync(string organizationId, string domain, CancellationToken ct)
    {
        foreach (var other in await orgStore.ListAsync(ct))
            if (other.Id != organizationId && other.Domains.Any(d => d.Domain == domain))
                return other;
        return null;
    }

    /// <summary>
    /// A TXT record at <see cref="OrganizationDomainRecord.Name"/> whose value is exactly
    /// <see cref="OrganizationDomainRecord.Value"/>. The record carries a secret token: the binding is to
    /// one organisation among many, so a record naming only the tenant would let any organisation claim a
    /// domain another one proved. The failure message is actionable on its own, since it is the only
    /// place the exact record name and value are spelled out to the operator.
    /// </summary>
    private async Task<(bool Verified, string Message)> CheckTxtRecordAsync(
        string domain, string token, CancellationToken ct)
    {
        var name = OrganizationDomainRecord.Name(domain);
        var expected = OrganizationDomainRecord.Value(token);

        IReadOnlyList<string> found;
        try
        {
            found = await txtResolver.ResolveTxtAsync(name, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "TXT lookup failed for {Name}", name);
            return (false, $"DNS lookup failed for {name}. Add a TXT record at {name} with the value {expected}.");
        }

        if (CarriesToken(found, token))
        {
            logger.LogInformation("Organisation domain {Domain} verified via {Record}", domain, name);
            return (true, $"Verified: {name} has the expected TXT value.");
        }

        var seen = found.Count == 0
            ? $"No TXT record was found at {name}."
            : $"Found at {name}: {string.Join(", ", found.Select(v => $"\"{v}\""))}.";
        return (false,
            $"Add a TXT record at {name} with the value {expected}. {seen} "
            + "DNS changes can take a few minutes to become visible.");
    }

    /// <summary>
    /// Whether one of the TXT values is exactly <see cref="OrganizationDomainRecord.Value"/>. Exact, ordinal: the
    /// token is case-sensitive base64url, and a prefix or substring match would let a record carrying some
    /// other value plus this one's prefix pass.
    /// </summary>
    private static bool CarriesToken(IReadOnlyList<string> values, string token)
    {
        var expected = OrganizationDomainRecord.Value(token);
        return values.Any(v => string.Equals(v.Trim(), expected, StringComparison.Ordinal));
    }

    /// <summary>
    /// Normalises with <see cref="OrganizationDomain.Normalize"/>, then requires a plausible DNS name:
    /// at least two labels, each 1..63 of <c>[a-z0-9-]</c> not starting or ending with a hyphen, at most
    /// 253 characters overall, and a last label that is not all digits (so an IPv4 address is refused).
    /// Anything carrying a scheme, path, port, wildcard, <c>@</c> or whitespace fails the label rule.
    /// </summary>
    internal static bool TryNormalizeDomain(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        normalized = OrganizationDomain.Normalize(raw);
        return normalized.Length <= 253
               && DomainShape().IsMatch(normalized)
               && !normalized[(normalized.LastIndexOf('.') + 1)..].All(char.IsAsciiDigit);
    }

    [GeneratedRegex("^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$")]
    private static partial Regex DomainShape();

    // ── Backfill ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Hard cap on how many users one <see cref="BackfillAsync"/> call scans, so a single HTTP request
    /// against a very large tenant cannot page an unbounded number of times before responding. A tenant
    /// larger than this needs more than one backfill run: <see cref="BackfillResultDto.Truncated"/> says
    /// so, rather than the request silently running long or timing out with nothing to show for it.
    /// </summary>
    public const int MaxUsersScanned = 50_000;

    /// <summary>
    /// Migrates the legacy free-text <see cref="AuthUser.OrganizationId"/> into real
    /// <see cref="Organization"/>/<see cref="OrganizationMembership"/> rows.
    /// </summary>
    /// <remarks>
    /// <see cref="IUserStore"/> has no index of DISTINCT legacy values: the reverse index is keyed BY an
    /// already-known organisation id, which is exactly the thing this backfill has not discovered yet. So
    /// this pages through users via <see cref="IUserStore.ListPageAsync"/> with a null organisation filter
    /// (the full-tenant scan), grouping by the exact legacy string, up to <see cref="MaxUsersScanned"/>.
    /// Only id and legacy value are kept in memory, not the whole decrypted user record.
    /// </remarks>
    public async Task<BackfillResultDto> BackfillAsync(bool dryRun, string actor, CancellationToken ct)
    {
        var usersByLegacyValue = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var scanned = 0;
        var truncated = false;
        string? cursor = null;
        do
        {
            var page = await userStore.ListPageAsync(null, 200, cursor, ct);
            foreach (var user in page.Users)
            {
                scanned++;
                if (string.IsNullOrWhiteSpace(user.OrganizationId)) continue;
                if (!usersByLegacyValue.TryGetValue(user.OrganizationId, out var ids))
                    usersByLegacyValue[user.OrganizationId] = ids = [];
                ids.Add(user.Id);
            }
            cursor = page.ContinuationToken;

            // A single backfill request must not scan an unbounded tenant unbounded: stop requesting
            // further pages once the bound is reached rather than paging to the end no matter how large
            // the population is. Only "past it": a scan that finishes exactly at or under the bound on
            // its last page is NOT truncated, so a tenant with exactly MaxUsersScanned users still gets a
            // complete, non-truncated result.
            if (scanned >= MaxUsersScanned && cursor is not null)
            {
                truncated = true;
                break;
            }
        } while (cursor is not null);

        var result = new BackfillResultDto { DryRun = dryRun, Truncated = truncated };
        var slugsClaimedThisRun = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (legacyValue, userIds) in usersByLegacyValue)
        {
            var baseSlug = DeriveSlug(legacyValue);
            var (slug, org, isNew) = await ResolveOrCreateOrganizationAsync(
                baseSlug, legacyValue, slugsClaimedThisRun, dryRun, ct);
            if (isNew) result.OrganizationsCreated++;

            foreach (var userId in userIds)
            {
                if (await membershipStore.GetAsync(org.Id, userId, ct) is not null)
                {
                    result.UsersSkipped++;
                    continue;
                }

                if (!dryRun)
                {
                    var now = DateTimeOffset.UtcNow;
                    var membership = new OrganizationMembership
                    {
                        OrganizationId = org.Id,
                        UserId = userId,
                        Status = MembershipStatus.Active,
                        JoinedAt = now,
                        CreatedAt = now,
                    };
                    await membershipStore.UpsertAsync(membership, ct);
                    if (await TakeBackIfDeletedAsync(orgStore, userStore, membershipStore, membership, logger))
                        continue;
                }
                result.MembershipsCreated++;
            }

            if (result.Organizations.Count < 50)
                result.Organizations.Add(new BackfillOrganizationEntryDto
                {
                    LegacyValue = legacyValue,
                    Slug = slug,
                    Users = userIds.Count,
                });
        }

        if (!dryRun)
            await audit.LogAsync(actor, "organization.backfill", "organization", null,
                $"organizationsCreated={result.OrganizationsCreated} membershipsCreated={result.MembershipsCreated}", ct);

        return result;
    }

    /// <summary>
    /// Finds (or creates) the organisation for one distinct legacy value. A pre-existing organisation
    /// stamped (see <see cref="LegacyOrganizationValue"/>) with this raw legacy value, or, for a pre-stamp row,
    /// whose <see cref="Organization.DisplayName"/> still equals it, is treated as "already migrated" and
    /// reused: this is what makes a re-run idempotent even after the organisation has been renamed. Any
    /// OTHER collision (a different organisation already holding that slug, in the store or claimed
    /// earlier in this same run by a different legacy value) is resolved by appending <c>-2</c>,
    /// <c>-3</c>, ... to the base slug.
    /// </summary>
    private async Task<(string Slug, Organization Org, bool IsNew)> ResolveOrCreateOrganizationAsync(
        string baseSlug, string legacyValue, Dictionary<string, string> slugsClaimedThisRun, bool dryRun,
        CancellationToken ct)
    {
        var candidate = baseSlug;
        for (var suffix = 1; suffix < 1000; suffix++)
        {
            if (!slugsClaimedThisRun.ContainsKey(candidate))
            {
                var existing = await orgStore.GetBySlugAsync(candidate, ct);

                // Ids and slugs share one namespace: a candidate equal to some organisation's id is as
                // taken as one equal to a slug, and the store refuses to write it (as CreateAsync's check
                // does), so move to the next suffix rather than let the run die midway.
                var takenAsId = existing is null && await orgStore.GetAsync(candidate, ct) is not null;

                if (existing is null && !takenAsId)
                {
                    slugsClaimedThisRun[candidate] = legacyValue;
                    var org = new Organization
                    {
                        // Dry run never writes, so there is no real id to report: a placeholder makes
                        // that visible rather than implying a row exists. It is also, harmlessly, never a
                        // real membership's OrganizationId, so the per-user membership check below
                        // correctly answers "no" for every user under a not-yet-real organisation.
                        //
                        // org_-prefixed for the same reason CreateAsync's ids are: '_' is not slug-legal,
                        // so this id can never later collide with a slug the way a bare Guid "N" could.
                        Id = dryRun ? $"(dry-run:{candidate})" : "org_" + Guid.NewGuid().ToString("N"),
                        Slug = candidate,
                        DisplayName = legacyValue,
                        CreatedAt = DateTimeOffset.UtcNow,
                        Metadata = new Dictionary<string, string> { [LegacyOrganizationValue.MetadataKey] = legacyValue },
                    };
                    if (!dryRun) await orgStore.UpsertAsync(org, ct);
                    return (candidate, org, true);
                }

                if (existing is not null && LegacyOrganizationValue.Matches(existing, legacyValue))
                {
                    slugsClaimedThisRun[candidate] = legacyValue;
                    return (candidate, existing, false);
                }
            }

            var suffixText = $"-{suffix + 1}";
            var truncatedBase = baseSlug.Length + suffixText.Length > OrganizationSlug.MaxLength
                ? baseSlug[..(OrganizationSlug.MaxLength - suffixText.Length)].TrimEnd('-')
                : baseSlug;
            candidate = $"{truncatedBase}{suffixText}";
        }

        throw new InvalidOperationException(
            $"Could not find a free slug for legacy organization value '{legacyValue}' after 1000 attempts.");
    }

    /// <summary>Lowercases, collapses every run of non-<c>[a-z0-9]</c> characters to a single hyphen, trims
    /// leading/trailing hyphens, then truncates to <see cref="OrganizationSlug.MaxLength"/>: the shape
    /// <see cref="OrganizationSlug.IsValid"/> requires. Falls back to <c>"org"</c> for a legacy value with
    /// no alphanumeric character at all (empty after collapsing), which a slug has no shape for.</summary>
    private static string DeriveSlug(string legacyValue)
    {
        var collapsed = NonSlugCharacters().Replace(legacyValue.ToLowerInvariant(), "-").Trim('-');
        if (collapsed.Length > OrganizationSlug.MaxLength)
            collapsed = collapsed[..OrganizationSlug.MaxLength].TrimEnd('-');
        return collapsed.Length == 0 ? "org" : collapsed;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonSlugCharacters();

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static bool IsValidStatus(string status) =>
        status is MembershipStatus.Invited or MembershipStatus.Active or MembershipStatus.Suspended;

    private static OperationResult<T> TooLarge<T>() =>
        OperationResult<T>.Invalid("organization_too_large", "The organization is too large to store.");

    private static bool IsJsonObject(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
