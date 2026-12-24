using Authagonal.Core.Services;

namespace Authagonal.Core.Models;

public sealed class SigningKeyInfo
{
    /// <summary>How long a key stays published, and therefore readable, after its own expiry.</summary>
    public static readonly TimeSpan RetentionGrace = TimeSpan.FromHours(2);

    public required string KeyId { get; set; }
    public required string Algorithm { get; set; }

    /// <summary>JSON-encoded private key material. Shape depends on <see cref="Algorithm"/>:
    /// EC keys hold <c>D</c>, <c>QX</c>, <c>QY</c>, <c>Curve</c>; legacy RSA holds the
    /// usual modulus/exponent set. Empty when the key is past <see cref="RetentionGrace"/> or
    /// <see cref="ReadError"/> is set.</summary>
    public required string KeyMaterialJson { get; set; }

    public bool IsActive { get; set; }

    /// <summary>
    /// The key was taken out of signing and does not return to it. It stays published until it expires.
    /// <see cref="Stores.ISigningKeyStore.DeactivateKeyAsync"/> sets it; a store has to persist it and read it back.
    /// </summary>
    public bool Deactivated { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>
    /// Set by a store on a key it holds but could not read, for example because the at-rest cipher refused it.
    /// Such a key must not sign, be published, or be written back.
    /// </summary>
    public Exception? ReadError { get; set; }

    /// <summary>
    /// For a store: fills <see cref="KeyMaterialJson"/> from the value held at rest. A key past
    /// <see cref="RetentionGrace"/> is never resolved, and a value the cipher refuses sets
    /// <see cref="ReadError"/> instead of throwing, so one bad row cannot fail the read of the others.
    /// </summary>
    public async Task LoadKeyMaterialAsync(IFieldCipher cipher, string stored, CancellationToken ct = default)
    {
        KeyMaterialJson = "";
        ReadError = null;
        if (ExpiresAt.Add(RetentionGrace) <= DateTimeOffset.UtcNow)
            return;

        try
        {
            KeyMaterialJson = await cipher.ResolveAsync(stored, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            ReadError = ex;
        }
    }
}
