namespace Authagonal.Bff;

/// <summary>The result of a token or refresh exchange.</summary>
public sealed record TokenResult(string AccessToken, string? RefreshToken, string? IdToken, int ExpiresIn);

/// <summary>Talks to the Authagonal tenant's token and revocation endpoints. A hosted-seam extension
/// point (shared, but replaceable).</summary>
public interface ITokenClient
{
    /// <summary>Exchange an authorization code (with PKCE verifier) for tokens, against the given tenant's
    /// token endpoint and confidential client.</summary>
    Task<TokenResult> ExchangeCodeAsync(BffTenantConfig tenant, string code, string redirectUri, string codeVerifier, CancellationToken ct = default);

    /// <summary>Exchange a refresh token for a fresh set (rotation-aware: the result may carry a new
    /// refresh token), against the given tenant.</summary>
    Task<TokenResult> RefreshAsync(BffTenantConfig tenant, string refreshToken, CancellationToken ct = default);

    /// <summary>Revoke a refresh token at the given tenant's revocation endpoint. Throw when the provider answers
    /// 5xx or 429, or not at all: the BFF then tries once more, and logs a warning if that fails too. Signing out does not
    /// depend on it.</summary>
    Task RevokeAsync(BffTenantConfig tenant, string refreshToken, CancellationToken ct = default);

    /// <summary>RFC 8693 token exchange: present the session's access token as <c>subject_token</c>
    /// and receive a downscoped access token. <paramref name="extraParameters"/> are host extension
    /// params (e.g. <c>project_id</c>) validated server-side by the tenant's exchange transformer.
    /// The result never carries a refresh token and never outlives the subject token.</summary>
    Task<TokenResult> ExchangeTokenAsync(
        BffTenantConfig tenant,
        string subjectToken,
        IReadOnlyDictionary<string, string>? extraParameters = null,
        string? scope = null,
        CancellationToken ct = default);
}

/// <summary>Thrown when a token/refresh exchange fails.</summary>
/// <remarks>
/// On refresh, the exception decides whether the session ends. It ends for a 4xx <see cref="StatusCode"/> whose
/// <see cref="Error"/> is <c>invalid_grant</c> (RFC 6749 §5.2), and for an exception that carries neither value.
/// Anything else keeps the session and is tried again later, as is any other exception type thrown by
/// <see cref="ITokenClient.RefreshAsync"/>. <c>invalid_client</c> is among what keeps it: it refuses the BFF's own
/// credentials and says nothing of the user's grant.
/// </remarks>
public sealed class BffTokenException : Exception
{
    /// <summary>A failure with nothing to classify it by. On refresh this is read as the identity provider
    /// rejecting the grant, and <b>ends the session</b>. An <see cref="ITokenClient"/> that can fail for any
    /// other reason must use <see cref="BffTokenException(string, int?, string?)"/>.</summary>
    public BffTokenException(string message) : base(message) { }

    /// <summary>A failure the token endpoint answered. <paramref name="statusCode"/> is the HTTP status and
    /// <paramref name="error"/> the OAuth <c>error</c> code, or null where the response carried none. Passing
    /// null for both is the same as <see cref="BffTokenException(string)"/>.</summary>
    public BffTokenException(string message, int? statusCode, string? error) : base(message)
    {
        StatusCode = statusCode;
        Error = error;
    }

    /// <summary>The token endpoint's HTTP status, when it answered.</summary>
    public int? StatusCode { get; }

    /// <summary>The OAuth <c>error</c> code from the response body, when it had one.</summary>
    public string? Error { get; }

    /// <summary>The wait a 429 or 503 asked for in <c>Retry-After</c>, when it did.</summary>
    internal TimeSpan? RetryAfter { get; init; }

    internal bool RejectsGrant =>
        (StatusCode is null && Error is null)
        || (StatusCode is >= 400 and < 500 && Error is "invalid_grant");
}
