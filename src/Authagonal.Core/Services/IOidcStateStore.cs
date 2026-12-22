namespace Authagonal.Core.Services;

/// <summary>State carried across an upstream-OIDC federation round-trip, keyed by the state parameter.</summary>
public sealed record OidcStateData(
    string ConnectionId,
    string ReturnUrl,
    string CodeVerifier,
    string Nonce);

/// <summary>
/// Single-use store for OIDC federation state (the upstream authorize→callback round-trip).
/// Backend-pluggable — Azure provider over Table Storage, AWS provider over DynamoDB.
/// </summary>
public interface IOidcStateStore
{
    /// <summary>Persist state for an outbound authorize request.</summary>
    Task StoreAsync(string state, string connectionId, string returnUrl, string codeVerifier, string nonce, CancellationToken ct = default);

    /// <summary>Read and consume (delete) the state. Returns null if missing or expired.</summary>
    Task<OidcStateData?> ConsumeAsync(string state, CancellationToken ct = default);

    /// <summary>
    /// Read the state and leave it to be consumed later. Returns null if missing or expired. A store that does
    /// not implement this returns null, and a sign-in its provider refused then lands without its returnUrl.
    /// </summary>
    Task<OidcStateData?> PeekAsync(string state, CancellationToken ct = default) => Task.FromResult<OidcStateData?>(null);
}
