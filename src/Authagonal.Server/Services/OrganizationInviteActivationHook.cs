using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services.OrganizationEvents;

namespace Authagonal.Server.Services;

/// <summary>
/// Turns an organisation invite into a membership when the invitee accepts it: every
/// <see cref="MembershipStatus.Invited"/> membership the user holds becomes
/// <see cref="MembershipStatus.Active"/> the moment their address is confirmed.
/// </summary>
/// <remarks>
/// <para>
/// Accepting an invite IS confirming the address: the invite link redeems the same single-use grant a
/// password reset does, and that redemption marks the email confirmed and fires
/// <see cref="IAuthHook.OnEmailConfirmedAsync"/> (only when it was not already confirmed), so the hook
/// needs no state of its own about which invite was accepted. It also runs for an address confirmed any
/// other way, which is the same fact.
/// </para>
/// <para>
/// Only <see cref="MembershipStatus.Invited"/> rows move; a suspended membership is an operator's decision
/// and stays suspended. An invitation a directory had already switched on or off keeps its status and gains
/// <see cref="OrganizationMembership.JoinedAt"/>. Roles, inviter and invitation time are kept. Best-effort: the confirmation is
/// already persisted when this runs, and a failure here must not turn a successful password setup into an
/// error page, so it is logged and the membership can still be activated by hand. Idempotent: a second run
/// finds nothing invited.
/// </para>
/// <para>
/// A singleton, because hooks are resolved by singleton consumers; the stores it writes through can be
/// scoped, so they come from the request's own scope (or a fresh one when there is no request).
/// </para>
/// </remarks>
public sealed class OrganizationInviteActivationHook(
    IHttpContextAccessor httpContextAccessor,
    IServiceScopeFactory scopeFactory,
    ILogger<OrganizationInviteActivationHook> logger) : IAuthHook
{
    /// <inheritdoc />
    public async Task OnEmailConfirmedAsync(string userId, string email, CancellationToken ct = default)
    {
        try
        {
            if (httpContextAccessor.HttpContext?.RequestServices is { } requestServices)
            {
                await ActivateAsync(requestServices, userId, ct);
                return;
            }

            using var scope = scopeFactory.CreateScope();
            await ActivateAsync(scope.ServiceProvider, userId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not activate invited organisation memberships for {UserId}", userId);
        }
    }

    private async Task ActivateAsync(IServiceProvider services, string userId, CancellationToken ct)
    {
        var memberships = services.GetService<IOrganizationMembershipStore>();
        if (memberships is null) return;
        var audit = services.GetService<IAuditLogger>();
        if (services.GetService<IUserStore>() is { } accounts)
            await OrganizationOperations.ForgetInvitationsAsync(accounts, userId, ct);

        foreach (var membership in await memberships.ListByUserAsync(userId, ct))
        {
            if (!await TryActivateAsync(memberships, membership, ct))
            {
                await TryRecordAcceptanceAsync(memberships, membership, ct);
                continue;
            }

            await RefreshGroupRolesAsync(services, membership.OrganizationId, userId);
            // Somebody removed and since invited back gets what the removal took off, now that they are a member.
            if (services.GetService<IOrganizationStore>() is { } organizations
                && services.GetService<IUserStore>() is { } users)
                await OrganizationOperations.RestoreTagAsync(
                    organizations, users, memberships, membership.OrganizationId, userId, logger, CancellationToken.None);
            if (audit is not null)
                await audit.LogAsync(new AuditEntry(userId, "organization.member.joined", "organization", membership.OrganizationId,
                    $"user={userId}", OrganizationId: membership.OrganizationId), ct);
        }
    }

    // Written only where the row is still the one read: a suspension or a removal made since stands.
    private static async Task<bool> TryActivateAsync(
        IOrganizationMembershipStore memberships, OrganizationMembership? read, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5 && read is { Status: MembershipStatus.Invited }; attempt++)
        {
            // A copy: a store may hand out the instance it holds, which is what the write compares against.
            var next = OrganizationEventDiff.Clone(read)!;
            var now = DateTimeOffset.UtcNow;
            next.Status = MembershipStatus.Active;
            next.JoinedAt ??= now;
            next.UpdatedAt = now;
            if (await memberships.ReplaceIfUnchangedAsync(read, next, ct))
                return true;

            read = await memberships.GetAsync(read.OrganizationId, read.UserId, ct);
        }
        return false;
    }

    // An invitation a directory has already switched on or off: the status stands, and the row now says the person
    // accepted.
    private static async Task TryRecordAcceptanceAsync(
        IOrganizationMembershipStore memberships, OrganizationMembership read, CancellationToken ct)
    {
        var current = (OrganizationMembership?)read;
        for (var attempt = 0; attempt < 5 && current is { InvitedAt: not null, JoinedAt: null }
             && current.Status is MembershipStatus.Active or MembershipStatus.Suspended or MembershipStatus.Removed; attempt++)
        {
            var next = OrganizationEventDiff.Clone(current)!;
            next.JoinedAt = next.UpdatedAt = DateTimeOffset.UtcNow;
            if (await memberships.ReplaceIfUnchangedAsync(current, next, ct))
                return;

            current = await memberships.GetAsync(current.OrganizationId, current.UserId, ct);
        }
    }

    // The row just saved was read before it, with whatever group roles it held then. A failure is this
    // membership's alone: the others still move.
    private async Task RefreshGroupRolesAsync(IServiceProvider services, string organizationId, string userId)
    {
        try
        {
            if (services.GetService<OrganizationGroupRoles>() is { } groupRoles)
                await groupRoles.RefreshMemberAsync(organizationId, userId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not check the group roles of {UserId} in organization {OrganizationId}",
                userId, organizationId);
        }
    }

    // No-ops: this hook only cares about the address being confirmed.
    /// <inheritdoc />
    public Task OnUserAuthenticatedAsync(string userId, string email, string method, string? clientId, CancellationToken ct) => Task.CompletedTask;
    /// <inheritdoc />
    public Task OnUserCreatedAsync(string userId, string email, string createdVia, CancellationToken ct) => Task.CompletedTask;
    /// <inheritdoc />
    public Task OnLoginFailedAsync(string email, string reason, CancellationToken ct) => Task.CompletedTask;
    /// <inheritdoc />
    public Task OnTokenIssuedAsync(string? subjectId, string clientId, string grantType, CancellationToken ct) => Task.CompletedTask;
    /// <inheritdoc />
    public Task<MfaPolicy> ResolveMfaPolicyAsync(string userId, string email, MfaPolicy clientPolicy, string clientId, CancellationToken ct) => Task.FromResult(clientPolicy);
    /// <inheritdoc />
    public Task OnMfaVerifiedAsync(string userId, string email, string mfaMethod, CancellationToken ct) => Task.CompletedTask;
    /// <inheritdoc />
    public Task OnUserUpdatedAsync(string userId, string email, string updatedVia, CancellationToken ct) => Task.CompletedTask;
    /// <inheritdoc />
    public Task OnUserDeletedAsync(string userId, string email, string deletedVia, CancellationToken ct) => Task.CompletedTask;
}
