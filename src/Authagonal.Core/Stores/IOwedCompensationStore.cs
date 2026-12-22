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
}
