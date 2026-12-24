using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services.OrganizationEvents;

/// <summary>
/// The registered <see cref="IOrganizationStore"/> with event capture around its writes (D-5, D-6).
/// Reads pass through and return copies; writes hand the inner store a copy.
/// </summary>
/// <remarks>
/// Copies matter because a store that keeps the instances it is handed (the in-memory ones do) would
/// otherwise share them with the caller: a caller that edits what it read and writes it back would have
/// changed the stored state before the write, and the state before this decorator reads would already be
/// the state after.
/// </remarks>
internal sealed class EventingOrganizationStore(IOrganizationStore inner, OrganizationEventRecorder recorder, bool ownsInner = false)
    : IOrganizationStore, IAsyncDisposable, IDisposable
{
    internal IOrganizationStore Inner => inner;

    public ValueTask DisposeAsync() => InnerDisposal.DisposeAsync(inner, ownsInner);

    public void Dispose() => InnerDisposal.Dispose(inner, ownsInner);

    public async Task<Organization?> GetAsync(string organizationId, CancellationToken ct = default) =>
        OrganizationEventDiff.Clone(await inner.GetAsync(organizationId, ct).ConfigureAwait(false));

    public async Task<Organization?> GetBySlugAsync(string slug, CancellationToken ct = default) =>
        OrganizationEventDiff.Clone(await inner.GetBySlugAsync(slug, ct).ConfigureAwait(false));

    public async Task<IReadOnlyList<Organization>> ListAsync(CancellationToken ct = default) =>
        OrganizationEventDiff.Clone(await inner.ListAsync(ct).ConfigureAwait(false));

    // Forwarded explicitly: the interface's default would scan, losing a provider's indexed read.
    public async Task<Organization?> FindByScimTenantAsync(string issuer, string tenantId, CancellationToken ct = default) =>
        OrganizationEventDiff.Clone(await inner.FindByScimTenantAsync(issuer, tenantId, ct).ConfigureAwait(false));

    // Forwarded explicitly: left to the interface's default, the page would be sliced from ListAsync
    // here, losing a provider's own server-side paging.
    public async Task<OrganizationPage> ListPageAsync(string? cursor, int limit, CancellationToken ct = default)
    {
        var page = await inner.ListPageAsync(cursor, limit, ct).ConfigureAwait(false);
        return page with { Items = OrganizationEventDiff.Clone(page.Items) };
    }

    public Task UpsertAsync(Organization organization, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organization);
        var copy = OrganizationEventDiff.Clone(organization)!;
        return recorder.WriteOrganizationAsync(
            copy.Id, copy,
            c => inner.GetAsync(copy.Id, c),
            c => inner.UpsertAsync(copy, c),
            ct);
    }

    // Forwarded explicitly, as TryUpdateAsync is: the interface's default would lose the inner store's condition.
    public async Task<bool> TryReplaceAsync(Organization organization, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(organization);
        var copy = OrganizationEventDiff.Clone(organization)!;
        var written = false;
        await recorder.WriteOrganizationAsync(
            copy.Id, copy,
            c => inner.GetAsync(copy.Id, c),
            async c => written = await inner.TryReplaceAsync(copy, c).ConfigureAwait(false),
            ct).ConfigureAwait(false);
        return written;
    }

    // Forwarded explicitly: the interface's default would read and upsert, losing the inner store's condition.
    public async Task<bool> TryUpdateAsync(
        string organizationId, Func<Organization, bool> change, CancellationToken ct = default)
    {
        var written = false;
        await recorder.WriteOrganizationAsync(
            organizationId, null,
            c => inner.GetAsync(organizationId, c),
            async c => written = await inner.TryUpdateAsync(organizationId, change, c).ConfigureAwait(false),
            ct).ConfigureAwait(false);
        return written;
    }

    public Task DeleteAsync(string organizationId, CancellationToken ct = default) =>
        recorder.WriteOrganizationAsync(
            organizationId, null,
            c => inner.GetAsync(organizationId, c),
            c => inner.DeleteAsync(organizationId, c),
            ct);
}

/// <summary>
/// The registered <see cref="IOrganizationMembershipStore"/> with event capture around its writes (D-5,
/// D-6). Reads pass through and return copies; writes hand the inner store a copy.
/// </summary>
internal sealed class EventingOrganizationMembershipStore(IOrganizationMembershipStore inner, OrganizationEventRecorder recorder, bool ownsInner = false)
    : IOrganizationMembershipStore, IAsyncDisposable, IDisposable
{
    internal IOrganizationMembershipStore Inner => inner;

    public ValueTask DisposeAsync() => InnerDisposal.DisposeAsync(inner, ownsInner);

    public void Dispose() => InnerDisposal.Dispose(inner, ownsInner);

    public async Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default) =>
        OrganizationEventDiff.Clone(await inner.GetAsync(organizationId, userId, ct).ConfigureAwait(false));

    public async Task<IReadOnlyList<OrganizationMembership>> ListByUserAsync(string userId, CancellationToken ct = default) =>
        OrganizationEventDiff.Clone(await inner.ListByUserAsync(userId, ct).ConfigureAwait(false));

    public async Task<IReadOnlyList<OrganizationMembership>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default) =>
        OrganizationEventDiff.Clone(await inner.ListByOrganizationAsync(organizationId, ct).ConfigureAwait(false));

    // Forwarded explicitly for the same reason as ListPageAsync above.
    public async Task<OrganizationMembershipPage> ListByOrganizationPageAsync(
        string organizationId, string? cursor, int limit, CancellationToken ct = default)
    {
        var page = await inner.ListByOrganizationPageAsync(organizationId, cursor, limit, ct).ConfigureAwait(false);
        return page with { Items = OrganizationEventDiff.Clone(page.Items) };
    }

    public Task UpsertAsync(OrganizationMembership membership, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(membership);
        var copy = OrganizationEventDiff.Clone(membership)!;
        return recorder.WriteMembershipAsync(
            copy.OrganizationId, copy.UserId,
            c => inner.GetAsync(copy.OrganizationId, copy.UserId, c),
            c => inner.UpsertAsync(copy, c),
            ct);
    }

    // Forwarded explicitly: the interface's default would compare and write apart, losing a provider's condition.
    public async Task<bool> ReplaceIfUnchangedAsync(
        OrganizationMembership? expected, OrganizationMembership membership, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(membership);
        var (was, copy) = (OrganizationEventDiff.Clone(expected), OrganizationEventDiff.Clone(membership)!);
        var written = false;
        await recorder.WriteMembershipAsync(
            copy.OrganizationId, copy.UserId,
            c => inner.GetAsync(copy.OrganizationId, copy.UserId, c),
            async c => written = await inner.ReplaceIfUnchangedAsync(was, copy, c).ConfigureAwait(false),
            ct).ConfigureAwait(false);
        return written;
    }

    // Forwarded explicitly: the interface's default would write the whole row, losing a provider's narrower write.
    public async Task<bool> SetGroupRolesAsync(
        string organizationId, string userId, IReadOnlyList<string> groupRoles, DateTimeOffset updatedAt,
        CancellationToken ct = default)
    {
        var there = false;
        await recorder.WriteMembershipAsync(
            organizationId, userId,
            c => inner.GetAsync(organizationId, userId, c),
            async c => there = await inner.SetGroupRolesAsync(organizationId, userId, groupRoles, updatedAt, c).ConfigureAwait(false),
            ct).ConfigureAwait(false);
        return there;
    }

    public Task DeleteAsync(string organizationId, string userId, CancellationToken ct = default) =>
        recorder.WriteMembershipAsync(
            organizationId, userId,
            c => inner.GetAsync(organizationId, userId, c),
            c => inner.DeleteAsync(organizationId, userId, c),
            ct);
}

/// <summary>
/// Disposal of a decorated store: passed on only when the container made the inner store, which is when
/// the container would have disposed it had it not been decorated.
/// </summary>
internal static class InnerDisposal
{
    public static ValueTask DisposeAsync(object inner, bool owns)
    {
        if (!owns) return ValueTask.CompletedTask;
        if (inner is IAsyncDisposable a) return a.DisposeAsync();
        (inner as IDisposable)?.Dispose();
        return ValueTask.CompletedTask;
    }

    public static void Dispose(object inner, bool owns)
    {
        if (owns) (inner as IDisposable)?.Dispose();
    }
}
