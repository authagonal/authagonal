using Authagonal.Core.Models;

namespace Authagonal.Core.Stores;

/// <summary>
/// Per-tenant store of <see cref="OrganizationMembership"/> rows — who belongs to which
/// organisation. Read on the token-issuance path by the membership gate.
/// </summary>
/// <remarks>
/// Both directions are hot and neither can be derived cheaply from the other, so both are first-class
/// operations rather than a filter over one listing. <see cref="ListByUserAsync"/> answers "which
/// organisations may this person authenticate as", asked on every interactive authorization;
/// <see cref="ListByOrganizationAsync"/> answers "who is in this organisation", asked by the admin
/// surface. Durable implementations back them with two index rows per membership; the single-row
/// <see cref="GetAsync"/> is what the gate itself uses, because it already knows both halves of the
/// key and a point read beats either listing.
/// </remarks>
public interface IOrganizationMembershipStore
{
    /// <summary>This user's membership of this organisation, or null if they hold none.</summary>
    Task<OrganizationMembership?> GetAsync(string organizationId, string userId, CancellationToken ct = default);

    /// <summary>Every membership this user holds, in any status.</summary>
    Task<IReadOnlyList<OrganizationMembership>> ListByUserAsync(string userId, CancellationToken ct = default);

    /// <summary>Every membership of this organisation, in any status.</summary>
    Task<IReadOnlyList<OrganizationMembership>> ListByOrganizationAsync(string organizationId, CancellationToken ct = default);

    /// <summary>
    /// One page of this organisation's memberships, in any status, in ascending ordinal
    /// <see cref="OrganizationMembership.UserId"/> order, starting strictly after the key
    /// <paramref name="cursor"/> names (from the start when it is null).
    /// </summary>
    /// <param name="organizationId">The organisation whose members to list.</param>
    /// <param name="cursor">A <see cref="OrganizationMembershipPage.NextCursor"/> from a previous page of
    /// the SAME organisation, or null.</param>
    /// <param name="limit">Page size; clamped to 1..200 (<see cref="KeysetCursor"/>). The default is the caller's choice.</param>
    /// <exception cref="ArgumentException">The cursor is malformed. Callers map this to a 400.</exception>
    /// <remarks>
    /// The default implementation sorts and slices <see cref="ListByOrganizationAsync"/>, so it is
    /// correct for every store but still reads every member. Providers with an ordered key range
    /// override it with a server-side query that reads one page.
    /// </remarks>
    async Task<OrganizationMembershipPage> ListByOrganizationPageAsync(
        string organizationId, string? cursor, int limit, CancellationToken ct = default)
    {
        KeysetCursor.Decode(cursor);
        var all = await ListByOrganizationAsync(organizationId, ct).ConfigureAwait(false);
        var (items, next) = KeysetCursor.Slice(all, m => m.UserId, cursor, limit);
        return new OrganizationMembershipPage(items, next);
    }

    /// <summary>
    /// Create or replace a membership, maintaining both indexes. A <see cref="DeleteAsync"/> running beside it must not
    /// leave the row under the person without the membership: such a row can stand as an invitation nobody can close.
    /// </summary>
    Task UpsertAsync(OrganizationMembership membership, CancellationToken ct = default);

    /// <summary>
    /// <see cref="UpsertAsync"/>, only where the stored membership is still <paramref name="expected"/>: the row as
    /// this caller read it, or null where it found none. False, with nothing written, where it has changed, and,
    /// leaving neither row, where a provider that writes the two in turn finds it removed once both are written.
    /// </summary>
    /// <remarks>
    /// For a write made from a row read earlier, which would otherwise undo a suspension or a removal made since.
    /// A provider makes the write of the row <c>GetAsync</c> reads conditional. The default compares and then
    /// writes, which leaves the moment between the two open.
    /// </remarks>
    async Task<bool> ReplaceIfUnchangedAsync(
        OrganizationMembership? expected, OrganizationMembership membership, CancellationToken ct = default)
    {
        var stored = await GetAsync(membership.OrganizationId, membership.UserId, ct).ConfigureAwait(false);
        if (expected is null ? stored is not null : stored is null || !stored.IsSameRowAs(expected))
            return false;
        await UpsertAsync(membership, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Sets <see cref="OrganizationMembership.GroupRoles"/> on the membership as it is stored, and answers
    /// whether there was one.
    /// </summary>
    /// <remarks>
    /// Apart from <see cref="UpsertAsync"/> because this is done to many members at once, at any moment, and for
    /// a reason that has nothing to do with the rest of the row. A provider writes only what it has just read,
    /// so somebody being suspended meanwhile stays suspended and somebody removed is not brought back. The
    /// default reads and writes the whole row, which is right except for those.
    /// </remarks>
    async Task<bool> SetGroupRolesAsync(
        string organizationId, string userId, IReadOnlyList<string> groupRoles, DateTimeOffset updatedAt,
        CancellationToken ct = default)
    {
        if (await GetAsync(organizationId, userId, ct).ConfigureAwait(false) is not { } membership)
            return false;
        membership.GroupRoles = [.. groupRoles];
        membership.UpdatedAt = updatedAt;
        await UpsertAsync(membership, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Remove a membership outright. Revoking access without losing the record is
    /// <see cref="MembershipStatus.Suspended"/> through <see cref="UpsertAsync"/>; this is for
    /// genuine deletion.
    /// </summary>
    Task DeleteAsync(string organizationId, string userId, CancellationToken ct = default);
}
