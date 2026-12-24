using Authagonal.Core.Models;

namespace Authagonal.Core.Stores;

public interface ISigningKeyStore
{
    Task<SigningKeyInfo?> GetActiveKeyAsync(CancellationToken ct = default);
    Task<IReadOnlyList<SigningKeyInfo>> GetAllAsync(CancellationToken ct = default);
    Task StoreAsync(SigningKeyInfo key, CancellationToken ct = default);
    /// <summary>
    /// Takes a key out of signing for good: clears <see cref="SigningKeyInfo.IsActive"/> and sets
    /// <see cref="SigningKeyInfo.Deactivated"/> on the stored key, leaving its material as it is.
    /// </summary>
    Task DeactivateKeyAsync(string keyId, CancellationToken ct = default);
    Task DeleteAsync(string keyId, CancellationToken ct = default);
}
