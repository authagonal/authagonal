using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Authagonal.Bff;

/// <summary>Default <see cref="ITokenClient"/>. Uses <c>client_secret_post</c> client authentication and
/// parses responses with <c>JsonDocument</c> (trim-safe). All endpoints are discovered per the tenant's
/// authority, and the tenant's confidential client credentials authenticate the call.</summary>
internal sealed class AuthagonalTokenClient(
    IHttpClientFactory httpClientFactory,
    BffOidcConfig oidc,
    ILogger<AuthagonalTokenClient>? logger = null) : ITokenClient
{
    public async Task<TokenResult> ExchangeCodeAsync(BffTenantConfig tenant, string code, string redirectUri, string codeVerifier, CancellationToken ct = default)
    {
        var config = await oidc.GetAsync(tenant.Authority, ct);
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = codeVerifier,
            ["client_id"] = tenant.ClientId,
            ["client_secret"] = tenant.ClientSecret,
        };
        return await PostTokenAsync(config.TokenEndpoint, form, ct);
    }

    public async Task<TokenResult> RefreshAsync(BffTenantConfig tenant, string refreshToken, CancellationToken ct = default)
    {
        var config = await oidc.GetAsync(tenant.Authority, ct);
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = tenant.ClientId,
            ["client_secret"] = tenant.ClientSecret,
        };
        return await PostTokenAsync(config.TokenEndpoint, form, ct);
    }

    public async Task RevokeAsync(BffTenantConfig tenant, string refreshToken, CancellationToken ct = default)
    {
        var config = await oidc.GetAsync(tenant.Authority, ct);
        var revocationEndpoint = config.RevocationEndpoint;
        if (string.IsNullOrEmpty(revocationEndpoint))
            return; // provider advertises no revocation endpoint

        var form = new Dictionary<string, string>
        {
            ["token"] = refreshToken,
            ["token_type_hint"] = "refresh_token",
            ["client_id"] = tenant.ClientId,
            ["client_secret"] = tenant.ClientSecret,
        };
        var client = httpClientFactory.CreateClient("AuthagonalBff");
        using var response = await client.PostAsync(revocationEndpoint, new FormUrlEncodedContent(form), ct);
        var status = (int)response.StatusCode;
        // A 5xx or a 429 revoked nothing; the caller tries again. Any other answer is final.
        if (status is >= 500 or 429)
            throw new BffTokenException($"Revocation endpoint returned {status}.", status, null)
            {
                RetryAfter = RetryAfterOf(response),
            };
        if (!response.IsSuccessStatusCode)
            logger?.LogWarning(
                "BFF refresh-token revocation failed on logout: the revocation endpoint returned {StatusCode}. The token was not revoked.",
                status);
    }

    public async Task<TokenResult> ExchangeTokenAsync(
        BffTenantConfig tenant,
        string subjectToken,
        IReadOnlyDictionary<string, string>? extraParameters = null,
        string? scope = null,
        CancellationToken ct = default)
    {
        var config = await oidc.GetAsync(tenant.Authority, ct);
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:token-exchange",
            ["subject_token"] = subjectToken,
            ["subject_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
            ["client_id"] = tenant.ClientId,
            ["client_secret"] = tenant.ClientSecret,
        };
        if (!string.IsNullOrWhiteSpace(scope))
            form["scope"] = scope;
        foreach (var (key, value) in extraParameters ?? new Dictionary<string, string>())
            form.TryAdd(key, value); // protocol fields win; extension params can't shadow them

        return await PostTokenAsync(config.TokenEndpoint, form, ct);
    }

    private async Task<TokenResult> PostTokenAsync(string tokenEndpoint, Dictionary<string, string> form, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient("AuthagonalBff");
        using var resp = await client.PostAsync(tokenEndpoint, new FormUrlEncodedContent(form), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new BffTokenException($"Token endpoint returned {(int)resp.StatusCode}: {body}", (int)resp.StatusCode, OAuthError(body))
            {
                RetryAfter = RetryAfterOf(resp),
            };

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Token response was not a JSON object.");
        var accessToken = root.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        if (accessToken is null)
            throw new BffTokenException("Token response did not contain an access_token.", (int)resp.StatusCode, null);

        var refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        var idToken = root.TryGetProperty("id_token", out var it) ? it.GetString() : null;
        var expiresIn = root.TryGetProperty("expires_in", out var ei) && ei.TryGetInt32(out var e) ? e : 3600;

        return new TokenResult(accessToken, refreshToken, idToken, expiresIn);
    }

    /// <summary>The wait a 429 or 503 asks for, given as seconds or a date (RFC 9110 §10.2.3).</summary>
    private static TimeSpan? RetryAfterOf(HttpResponseMessage resp) =>
        (int)resp.StatusCode is 429 or 503 && resp.Headers.RetryAfter is { } after
            ? after.Delta ?? after.Date - DateTimeOffset.UtcNow
            : null;

    /// <summary>The <c>error</c> member of an OAuth error response; null for a body that is not one.</summary>
    private static string? OAuthError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("error", out var error)
                   && error.ValueKind == JsonValueKind.String
                ? error.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
