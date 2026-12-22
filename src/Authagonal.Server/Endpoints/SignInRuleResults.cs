using System.Text.Json.Serialization;
using Authagonal.Server.Services;

namespace Authagonal.Server.Endpoints;

/// <summary>
/// The answers the JSON ways in give when an organisation's sign-in rule decides (D-4, D-7, D-16): a refusal as
/// a 403 <c>{error, error_description, allowedMethods}</c>, and registration's hand-off to a connection as the
/// login's own 409 <c>{error: "sso_required", redirectUrl}</c>. The OIDC and SAML callbacks answer a refusal by
/// redirect instead, with their own error helpers.
/// </summary>
internal static class SignInRuleResults
{
    /// <summary>The 403 a refused sign-in answers with: the code, the sentence, and the methods the rule allows.</summary>
    public static IResult Refused(SignInRuleDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var body = new SignInRuleRefusal
        {
            Error = decision.Error ?? SignInRuleService.NotAllowedError,
            ErrorDescription = decision.ErrorDescription ?? SignInRuleMessages.NotAllowed(decision.AllowedMethods),
            AllowedMethods = decision.AllowedMethods,
        };
        return TypedResults.Json(body, SignInRulesJsonContext.Default.SignInRuleRefusal, statusCode: StatusCodes.Status403Forbidden);
    }

    /// <summary>
    /// The 409 <c>sso_required</c> password login answers for an SSO domain (same type, same status), sending
    /// the caller to <paramref name="connection"/>'s login route with <paramref name="email"/> as its
    /// <c>loginHint</c>.
    /// </summary>
    public static IResult SsoRequired(SignInMethodOption connection, string email)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return TypedResults.Json(
            new SsoRedirectError { Error = "sso_required", RedirectUrl = LoginRoute(connection, email) },
            AuthagonalJsonContext.Default.SsoRedirectError,
            statusCode: StatusCodes.Status409Conflict);
    }

    /// <summary>
    /// <c>/oidc/{id}/login</c> or <c>/saml/{id}/login</c>, the routes the login's <c>sso_required</c> names,
    /// with <c>loginHint</c>, the parameter both routes read and pass upstream.
    /// </summary>
    public static string LoginRoute(SignInMethodOption connection, string? email)
    {
        var protocol = connection.Type == SignInMethodOption.Saml ? "saml" : "oidc";
        var route = $"/{protocol}/{Uri.EscapeDataString(connection.Id)}/login";
        return string.IsNullOrWhiteSpace(email) ? route : $"{route}?loginHint={Uri.EscapeDataString(email)}";
    }
}

/// <summary>A refused sign-in, as the JSON ways in answer it (D-16).</summary>
public sealed class SignInRuleRefusal
{
    /// <summary><see cref="SignInRuleService.NotAllowedError"/> or <see cref="SignInRuleService.NotManagedError"/>.</summary>
    [JsonPropertyName("error")]
    public required string Error { get; init; }

    /// <summary>The English sentence of <see cref="SignInRuleMessages"/>.</summary>
    [JsonPropertyName("error_description")]
    public required string ErrorDescription { get; init; }

    /// <summary>The methods the rule allows, as the lookup lists them.</summary>
    [JsonPropertyName("allowedMethods")]
    public IReadOnlyList<SignInMethodOption> AllowedMethods { get; init; } = [];
}
