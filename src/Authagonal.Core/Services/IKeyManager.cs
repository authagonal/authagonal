using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Core.Services;

/// <summary>
/// Provides signing credentials and JSON Web Keys for token creation and validation.
/// Single-tenant deployments use the default <c>KeyManager</c> singleton.
/// Multi-tenant deployments provide per-tenant implementations.
/// </summary>
public interface IKeyManager
{
    SigningCredentials GetSigningCredentials();

    /// <summary>
    /// The public keys of the tokens this server issues: what the JWKS publishes and what a presented token is
    /// verified against, so an implementation that signs must list the key it signs with.
    /// </summary>
    /// <remarks>
    /// An empty list means that no key has been read. The JWKS and userinfo, and introspection or revocation of a
    /// JWT, then answer 503 rather than judge a token.
    /// </remarks>
    IReadOnlyList<JsonWebKey> GetSecurityKeys();
}
