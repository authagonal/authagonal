using Authagonal.Core.Services;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Protocol.Services;

/// <summary>
/// A refusal of a token request. The token endpoint answers this as an OAuth error; any other
/// <see cref="InvalidOperationException"/> is a failure of this server and is not caught there.
/// </summary>
internal sealed class TokenRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// A grant stayed too busy to write for the whole time allowed, so nothing was issued or revoked. The endpoints
/// answer 503. A <see cref="TimeoutException"/> and not a refusal: the grant is good.
/// </summary>
internal sealed class GrantBusyException(string message) : TimeoutException(message)
{
    /// <summary>How long the 503 asks the caller to wait before sending the request again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(2);
}

/// <summary>There is no usable signing key, so nothing can be issued or checked for now.</summary>
internal sealed class SigningKeyUnavailableException(Exception inner)
    : InvalidOperationException("No usable signing key", inner)
{
    /// <summary>True for <see cref="NoneRead"/>, which the endpoints open to anyone report.</summary>
    public bool NoKeyRead { get; private init; }

    /// <summary>
    /// What the 503 asks the caller to wait: by default as long as ProtocolKeyManager leaves between tries while its
    /// cached key cannot be used.
    /// </summary>
    public TimeSpan RetryAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The same failure, asking for a wait of <paramref name="wait"/>.</summary>
    public SigningKeyUnavailableException Asking(TimeSpan wait) => new(InnerException!) { NoKeyRead = NoKeyRead, RetryAfter = wait };

    /// <summary>
    /// For a node that has read no key at all. It cannot tell one of this server's own tokens from any other,
    /// so it must not judge one.
    /// </summary>
    public static SigningKeyUnavailableException NoneRead() =>
        new(new InvalidOperationException("No signing key has been read")) { NoKeyRead = true };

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
