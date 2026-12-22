using Authagonal.Core.Models;

namespace Authagonal.Core.Stores;

/// <summary>
/// The compensating deletes a failed provisioning transaction still owes a downstream app
/// (<see cref="OwedCompensation"/>), kept apart from <see cref="IUserProvisionStore"/>.
/// </summary>
/// <remarks>
/// One record per user and app. Its rows live in a table of their own, so listing what is owed never reads
/// a provision record and a provision read never returns an owed delete.
/// </remarks>
public interface IOwedCompensationStore
{
    /// <summary>Records (or replaces) the owed delete for <see cref="OwedCompensation.UserId"/> and
    /// <see cref="OwedCompensation.AppId"/>.</summary>
    Task RecordAsync(OwedCompensation owed, CancellationToken ct = default);

    /// <summary>Every owed delete, read from the owed store alone.</summary>
    Task<IReadOnlyList<OwedCompensation>> ListAsync(CancellationToken ct = default);

    /// <summary>Removes the owed delete for the user and app; a no-op when there is none.</summary>
    Task RemoveAsync(string userId, string appId, CancellationToken ct = default);

    /// <summary>The owed delete for the user and app as it stands now, or null when there is none.</summary>
    /// <remarks>The default reads the list; a backend with a point read overrides it.</remarks>
    async Task<OwedCompensation?> GetAsync(string userId, string appId, CancellationToken ct = default)
        => (await ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(o =>
            string.Equals(o.UserId, userId, StringComparison.Ordinal) &&
            string.Equals(o.AppId, appId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Removes the owed delete for the user and app only if it is still the debt the caller worked: the same
    /// <see cref="OwedCompensation.TransactionId"/> and <see cref="OwedCompensation.OwedSince"/>. A newer debt
    /// recorded under the same key since is left alone. Returns whether a debt was removed.
    /// </summary>
    /// <remarks>
    /// The default compares and then removes, which leaves a window between the two; every provider overrides
    /// it with a conditional delete.
    /// </remarks>
    async Task<bool> RemoveIfUnchangedAsync(OwedCompensation expected, CancellationToken ct = default)
    {
        var current = await GetAsync(expected.UserId, expected.AppId, ct).ConfigureAwait(false);
        if (current is null || current.TransactionId != expected.TransactionId || current.OwedSince != expected.OwedSince)
            return false;
        await RemoveAsync(expected.UserId, expected.AppId, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Replaces the owed delete with <paramref name="replacement"/> (same user and app) only if it is still the
    /// debt the caller worked: the same <see cref="OwedCompensation.TransactionId"/> and
    /// <see cref="OwedCompensation.OwedSince"/>. A newer debt recorded under the same key since is left alone,
    /// and a debt that is gone is not recorded again. Returns whether the debt was replaced.
    /// </summary>
    /// <remarks>
    /// The default compares and then records, which leaves a window between the two; every provider overrides
    /// it with a conditional write.
    /// </remarks>
    async Task<bool> ReplaceIfUnchangedAsync(OwedCompensation expected, OwedCompensation replacement, CancellationToken ct = default)
    {
        var current = await GetAsync(expected.UserId, expected.AppId, ct).ConfigureAwait(false);
        if (current is null || current.TransactionId != expected.TransactionId || current.OwedSince != expected.OwedSince)
            return false;
        await RecordAsync(replacement, ct).ConfigureAwait(false);
        return true;
    }
}
