using System.Text.Json.Serialization;
using Authagonal.Server.Services;

namespace Authagonal.Server.Endpoints;

/// <summary>
/// <c>GET /api/auth/sign-in-methods?email=</c>: which sign-in methods an email address may use, so the login
/// app can show only those. Anonymous, beside <c>/api/auth/sso-check</c> and under the same policies.
/// </summary>
/// <remarks>
/// Answers <c>{restricted, methods: [{id, type, name}]}</c> (<see cref="SignInMethodsResponse"/>), from the
/// address's domain alone: like sso-check it never says whether an account exists, and it says nothing of a
/// rule beyond each allowed method's id, type and display name (no tenant ids, no hosted-domain pins, no
/// organisation). An address under no rule, a malformed one and a missing one answer <c>restricted: false</c>
/// with no methods, and the login app then shows what it shows without rules. Enforcement does not depend on
/// it: every way in asks <see cref="SignInRuleService"/> itself.
/// </remarks>
internal static class SignInMethodsEndpoint
{
    internal static async Task<IResult> GetAsync(string? email, SignInRuleService signInRules, CancellationToken ct)
    {
        var answer = await signInRules.GetSignInMethodsAsync(email, ct);
        return TypedResults.Json(answer, SignInRulesJsonContext.Default.SignInMethodsResponse);
    }
}

/// <summary>The sign-in rules' HTTP shapes, source-generated as the rest of the server's are.</summary>
[JsonSerializable(typeof(SignInMethodsResponse))]
[JsonSerializable(typeof(SignInRuleRefusal))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class SignInRulesJsonContext : JsonSerializerContext
{
}
