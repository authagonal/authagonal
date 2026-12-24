using Authagonal.Core.Services;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Protocol.Services;

/// <summary>
/// A refusal of a token request. The token endpoint answers this as an OAuth error; any other
/// <see cref="InvalidOperationException"/> is a failure of this server and is not caught there.
/// </summary>
internal sealed class TokenRefusedException(string message) : InvalidOperationException(message);

/// <summary>There is no usable signing key, so nothing can be issued for now.</summary>
internal sealed class SigningKeyUnavailableException(Exception inner)
    : InvalidOperationException("No usable signing key", inner)
{
    /// <summary>
    /// The credentials to sign with. A grant also calls this before it consumes anything single-use, so
    /// that a node which cannot sign leaves the grant to be redeemed later.
    /// </summary>
    public static SigningCredentials Require(IKeyManager keys)
    {
        try
        {
            return keys.GetSigningCredentials();
        }
        catch (InvalidOperationException ex)
        {
            throw new SigningKeyUnavailableException(ex);
        }
    }
}
