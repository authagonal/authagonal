using System.Text.Json.Serialization;

namespace Authagonal.Server;

/// <summary>
/// Trim-safe replacements for Results.Json with anonymous types.
/// Uses source-generated JSON serialization via AuthagonalJsonContext.
/// </summary>
internal static class JsonResults
{
    public static IResult Error(string error, int statusCode = 400)
        => TypedResults.Json(new ApiError { Error = error },
            AuthagonalJsonContext.Default.ApiError, statusCode: statusCode);

    public static IResult Error(string error, string message, int statusCode = 400)
        => TypedResults.Json(new ApiErrorDetail { Error = error, Message = message },
            AuthagonalJsonContext.Default.ApiErrorDetail, statusCode: statusCode);

    public static IResult OAuthError(string error, string description, int statusCode = 400)
        => Protocol.Endpoints.JsonResults.OAuthError(error, description, statusCode);

    /// <summary>A 401 client-authentication failure with the RFC 6749 §5.2 WWW-Authenticate challenge.</summary>
    public static IResult UnauthorizedClient(string error, string description, string realm)
        => Protocol.Endpoints.JsonResults.UnauthorizedClient(error, description, realm);

    /// <summary>A rate-limited client authentication as 429, any other failure as the 401 challenge.</summary>
    public static IResult ClientRefusal(string error, string description, string realm)
        => Protocol.Endpoints.JsonResults.ClientRefusal(error, description, realm);

    /// <summary>Adds the RFC 6749 §5.1 caching headers to a response that carries tokens or claims.</summary>
    public static IResult NoStore(IResult inner)
        => Protocol.Endpoints.JsonResults.NoStore(inner);
}

// ── Common response DTOs ────────────────────────────────────────────

internal sealed class ApiError
{
    [JsonPropertyName("error")]
    public required string Error { get; set; }
}

internal sealed class ApiErrorDetail
{
    [JsonPropertyName("error")]
    public required string Error { get; set; }
    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

internal sealed class SsoRedirectError
{
    [JsonPropertyName("error")]
    public required string Error { get; set; }
    [JsonPropertyName("redirectUrl")]
    public required string RedirectUrl { get; set; }
}

internal sealed class LockedOutError
{
    [JsonPropertyName("error")]
    public required string Error { get; set; }
    [JsonPropertyName("retryAfter")]
    public int RetryAfter { get; set; }
}

/// <summary>A sign-in that proved the password but is refused a session until the password is changed: the
/// error code and the single-use reset token that redeems at <c>/api/auth/reset-password</c>.</summary>
internal sealed class PasswordChangeRequiredResponse
{
    [JsonPropertyName("error")]
    public required string Error { get; set; }
    [JsonPropertyName("resetToken")]
    public required string ResetToken { get; set; }
}

internal sealed class RegistrationSuccess
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }
    [JsonPropertyName("userId")]
    public required string UserId { get; set; }
    /// <summary>True when the account is already confirmed (invite redemption vouched by the
    /// provisioning app, or an auto-confirm domain) — no verification email was sent.</summary>
    [JsonPropertyName("emailVerified")]
    public bool EmailVerified { get; set; }
}

internal sealed class ResendEmailRequest
{
    [JsonPropertyName("from")]
    public required string From { get; set; }
    [JsonPropertyName("to")]
    public required string[] To { get; set; }
    [JsonPropertyName("subject")]
    public required string Subject { get; set; }
    [JsonPropertyName("html")]
    public required string Html { get; set; }
}
