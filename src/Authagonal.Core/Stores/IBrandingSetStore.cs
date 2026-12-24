using Authagonal.Core.Models;

namespace Authagonal.Core.Stores;

/// <summary>
/// Storage for <see cref="BrandingSet"/>. Optional: a host that registers none serves its login pages
/// without sets, so nothing may require it.
/// </summary>
public interface IBrandingSetStore
{
    /// <summary>The set of exactly this name (ordinal, case-sensitive), or null.</summary>
    Task<BrandingSet?> GetAsync(string name, CancellationToken ct = default);

    Task<IReadOnlyList<BrandingSet>> ListAsync(CancellationToken ct = default);

    /// <summary>
    /// Stores the set only if no set has its name, as one atomic write. False when one already does, which
    /// is then left as it is.
    /// </summary>
    Task<bool> CreateAsync(BrandingSet set, CancellationToken ct = default);
    Task UpdateAsync(BrandingSet set, CancellationToken ct = default);
    Task DeleteAsync(string name, CancellationToken ct = default);
}
