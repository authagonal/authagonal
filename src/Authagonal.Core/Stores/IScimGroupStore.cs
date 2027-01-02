using Authagonal.Core.Models;

namespace Authagonal.Core.Stores;

/// <remarks>
/// A store whose backend limits the size of an item may throw <see cref="StoreItemTooLargeException"/> from
/// <see cref="CreateAsync"/>, <see cref="UpdateAsync"/> and <see cref="TryUpdateAsync"/>, leaving the group as it was. The SCIM endpoints
/// answer it as <c>400 invalidValue</c> and include its message, so that names the limit and no stored value.
/// Throwing it is optional.
/// </remarks>
public interface IScimGroupStore
{
    Task<ScimGroup?> GetAsync(string groupId, CancellationToken ct = default);
    Task<ScimGroup?> FindByExternalIdAsync(string organizationId, string externalId, CancellationToken ct = default);
    Task<(IReadOnlyList<ScimGroup> Groups, int TotalCount)> ListAsync(string? organizationId, int startIndex, int count, CancellationToken ct = default);
    Task<IReadOnlyList<ScimGroup>> GetGroupsByUserIdAsync(string userId, CancellationToken ct = default);
    Task CreateAsync(ScimGroup group, CancellationToken ct = default);
    Task UpdateAsync(ScimGroup group, CancellationToken ct = default);

    /// <summary>
    /// Writes <paramref name="group"/> only when the stored row is still the one it was read from
    /// (<see cref="ScimGroup.ConcurrencyToken"/>), and answers whether it did. False when somebody changed or
    /// deleted the group in between: nothing is written, and a deleted group is not brought back.
    /// </summary>
    /// <remarks>
    /// The default is <see cref="TryReplaceAsync"/>: a deleted group stays deleted where the store implements
    /// <see cref="TryReplaceAsync"/>, but a group another request has changed is overwritten, so without a conditional
    /// write two PATCHes at once can still lose one's change.
    /// </remarks>
    Task<bool> TryUpdateAsync(ScimGroup group, CancellationToken ct = default) => TryReplaceAsync(group, ct);

    /// <summary>
    /// Writes <paramref name="group"/> over the stored one, whatever it now says, and answers true. False, with
    /// nothing written, when the group is not there: a group deleted since the caller read it stays deleted,
    /// where <see cref="UpdateAsync"/> would create it. The SCIM PUT writes with this.
    /// </summary>
    /// <remarks>
    /// The default reads and then calls <see cref="UpdateAsync"/>, so in a store that does not implement this a
    /// delete landing between the two can still bring the group back.
    /// </remarks>
    async Task<bool> TryReplaceAsync(ScimGroup group, CancellationToken ct = default)
    {
        if (await GetAsync(group.Id, ct).ConfigureAwait(false) is null)
            return false;

        await UpdateAsync(group, ct).ConfigureAwait(false);
        return true;
    }

    Task DeleteAsync(string groupId, CancellationToken ct = default);
}
