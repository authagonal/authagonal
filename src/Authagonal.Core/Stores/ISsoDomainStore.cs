using Authagonal.Core.Models;

namespace Authagonal.Core.Stores;

/// <summary>
/// Which connection an email domain signs in through.
/// </summary>
/// <remarks>
/// The <c>domain</c> a method is given may be in any spelling, and a store keys each row by
/// <see cref="Authagonal.Core.Services.EmailDomain.Normalize"/> of it (upper-cased, then lower-cased), not by the
/// lower-cased spelling: the two differ for a few letters, and the SSO gates look a domain up by the normalised
/// form. Saving or deleting a domain also removes any row under
/// <see cref="Authagonal.Core.Services.EmailDomain.EarlierKey"/>, where an earlier version kept it.
/// </remarks>
public interface ISsoDomainStore
{
    Task<SsoDomain?> GetAsync(string domain, CancellationToken ct = default);
    Task<IReadOnlyList<SsoDomain>> GetAllAsync(CancellationToken ct = default);
    Task UpsertAsync(SsoDomain domain, CancellationToken ct = default);
    Task DeleteAsync(string domain, CancellationToken ct = default);
    Task DeleteByConnectionAsync(string connectionId, CancellationToken ct = default);
}
