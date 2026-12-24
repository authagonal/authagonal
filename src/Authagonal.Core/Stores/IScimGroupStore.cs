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
    /// <remarks>A store that has no conditional write overwrites, as <see cref="UpdateAsync"/> does.</remarks>
    async Task<bool> TryUpdateAsync(ScimGroup group, CancellationToken ct = default)
    {
        await UpdateAsync(group, ct).ConfigureAwait(false);
        return true;
    }

    Task DeleteAsync(string groupId, CancellationToken ct = default);
}
