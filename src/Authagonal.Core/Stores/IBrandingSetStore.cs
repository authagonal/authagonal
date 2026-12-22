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
    Task CreateAsync(BrandingSet set, CancellationToken ct = default);
    Task UpdateAsync(BrandingSet set, CancellationToken ct = default);
    Task DeleteAsync(string name, CancellationToken ct = default);
}
