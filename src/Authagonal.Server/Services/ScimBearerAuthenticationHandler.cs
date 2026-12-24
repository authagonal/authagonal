using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Authagonal.Core.Stores;
using Authagonal.Server.Endpoints.Scim;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Authagonal.Server.Services;

/// <summary>
/// Authenticates the SCIM endpoints' bearer: a library SCIM token, or, where the host configures
/// <c>Scim:ExternalIssuers</c>, an identity provider's own access token for a tenant an organisation holds.
/// </summary>
public sealed class ScimBearerAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    // Why the challenge is not a 401: 403 for a disabled organisation, 503 when nothing could be decided.
    private int? _refusal;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var authHeader = Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var rawToken = authHeader["Bearer ".Length..].Trim();
        if (string.IsNullOrEmpty(rawToken))
        {
            return AuthenticateResult.Fail("Empty bearer token");
        }

        try
        {
            return await AuthenticateTokenAsync(rawToken);
        }
        catch (Exception ex) when (!Context.RequestAborted.IsCancellationRequested)
        {
            // A store that cannot be read says nothing about the token. A 401 would tell the provisioning
            // client its credential is bad, and clients stop sending on that; a 503 is retried.
            Logger.LogError(ex, "SCIM authentication could not be decided");
            return Unavailable();
        }
    }

    private async Task<AuthenticateResult> AuthenticateTokenAsync(string rawToken)
    {
        // Resolve stores from request scope (supports multi-tenant)
        var scimTokenStore = Context.RequestServices.GetRequiredService<IScimTokenStore>();
        var clientStore = Context.RequestServices.GetRequiredService<IClientStore>();

        // Hash the token for lookup
        var tokenHash = ScimTokenValue.Hash(rawToken);

        // NOTHING derived from the presented token is logged. Every SCIM request used to write its exact
        // length and the first 12 hex of its SHA-256 at Information, successes included — a per-token
        // fingerprint that lets anyone with log read access correlate a stolen token to its traffic, plus a
        // length oracle over failed attempts. The token is a bearer credential for the whole directory;
        // application logs are a far wider audience than the credential store.
        var scimToken = await scimTokenStore.FindByHashAsync(tokenHash);
        if (scimToken is null)
        {
            var external = Context.RequestServices.GetRequiredService<ScimExternalTokenValidator>();
            if (external.Match(rawToken) is { } bearer)
                return await AuthenticateExternalAsync(external, bearer);

            Logger.LogWarning("SCIM authentication failed: unknown token");
            return AuthenticateResult.Fail("Invalid SCIM token");
        }

        // Constant-time comparison to prevent timing attacks on hash values
        var storedHashBytes = Encoding.UTF8.GetBytes(scimToken.TokenHash);
        var computedHashBytes = Encoding.UTF8.GetBytes(tokenHash);
        if (!CryptographicOperations.FixedTimeEquals(storedHashBytes, computedHashBytes))
        {
            Logger.LogWarning("SCIM authentication failed: token hash mismatch (constant-time)");
            return AuthenticateResult.Fail("Invalid SCIM token");
        }

        // The value and the record must agree on the scope: the value's prefix is what chose the hash above.
        if (scimToken.OrganizationScoped != ScimTokenValue.IsOrganizationScoped(rawToken))
        {
            Logger.LogWarning("SCIM authentication failed: token scope mismatch");
            return AuthenticateResult.Fail("Invalid SCIM token");
        }

        if (scimToken.IsRevoked)
        {
            return AuthenticateResult.Fail("SCIM token has been revoked");
        }

        if (scimToken.ExpiresAt.HasValue && scimToken.ExpiresAt.Value < DateTimeOffset.UtcNow)
        {
            return AuthenticateResult.Fail("SCIM token has expired");
        }

        // Resolve client to get organization scoping
        var client = await clientStore.GetAsync(scimToken.ClientId);
        if (client is null)
        {
            return AuthenticateResult.Fail("Client not found for SCIM token");
        }

        // Every other client-authentication path checks this. Without it, disabling a client stopped
        // its OAuth flows while leaving its SCIM tokens fully able to read and write the directory —
        // which is the wider capability of the two.
        if (!client.Enabled)
        {
            return AuthenticateResult.Fail("Client is disabled");
        }

        var claims = new List<Claim>
        {
            new("client_id", scimToken.ClientId),
            new("token_id", scimToken.TokenId),
        };

        // The credential's own domain bound travels with it, so the endpoints need no second store read to
        // know what this token may provision. One claim per domain rather than a delimited value, so no
        // endpoint has to agree with this file about a separator.
        foreach (var domain in scimToken.AllowedEmailDomains)
            claims.Add(new Claim(ScimClaims.AllowedEmailDomain, domain));

        // The organization this credential provisions into, when it was minted with one. Carried as a
        // claim for the same reason as the domain bound: the create path needs it without a second store
        // read. Absent means untagged, never "derive something from the client id" — a client id is an
        // authorization subject, and quietly reusing it as an organization would put an internal
        // identifier on customer tokens.
        if (!string.IsNullOrWhiteSpace(scimToken.OrganizationId))
            claims.Add(new Claim(ScimClaims.OrganizationId, scimToken.OrganizationId));

        if (scimToken.OrganizationScoped)
        {
            // Scoped with no organisation is not something the mint route writes, and must not fall back to
            // owning by client.
            if (string.IsNullOrWhiteSpace(scimToken.OrganizationId))
                return AuthenticateResult.Fail("SCIM token has no organization");

            var organizations = Context.RequestServices.GetRequiredService<IOrganizationStore>();
            var organization = await organizations.GetAsync(scimToken.OrganizationId, Context.RequestAborted);
            if (organization is null)
                return AuthenticateResult.Fail("SCIM token's organization no longer exists");
            if (!organization.Enabled)
                return Disabled();

            claims.Add(new Claim(ScimClaims.OrganizationScope, "true"));
        }

        return Succeed(claims);
    }

    private async Task<AuthenticateResult> AuthenticateExternalAsync(
        ScimExternalTokenValidator validator, ScimExternalBearer bearer)
    {
        var organizations = Context.RequestServices.GetRequiredService<IOrganizationStore>();
        var result = await validator.ValidateAsync(bearer, organizations, Context.RequestAborted);
        if (result.Unavailable)
            return Unavailable();
        if (result.Organization is null)
            return AuthenticateResult.Fail("Invalid SCIM token");
        if (!result.Organization.Enabled)
            return Disabled();

        return Succeed(
        [
            new Claim(ScimClaims.OrganizationId, result.Organization.Id),
            new Claim(ScimClaims.OrganizationScope, "true"),
        ]);
    }

    private AuthenticateResult Succeed(IEnumerable<Claim> claims)
    {
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);

        return AuthenticateResult.Success(ticket);
    }

    private AuthenticateResult Disabled()
    {
        _refusal = StatusCodes.Status403Forbidden;
        return AuthenticateResult.Fail("Organization is disabled");
    }

    private AuthenticateResult Unavailable()
    {
        _refusal = StatusCodes.Status503ServiceUnavailable;
        return AuthenticateResult.Fail("SCIM authentication is unavailable");
    }

    /// <summary>
    /// Emits the <c>WWW-Authenticate</c> challenge RFC 6750 §3 requires on a 401.
    /// </summary>
    /// <remarks>
    /// A bare 401 tells a provisioning client that something is wrong but not what — and this handler
    /// already distinguishes unknown, revoked and expired tokens internally. Those reasons are safe to
    /// surface: the caller presented the token, so it learns nothing about anyone else's.
    /// </remarks>
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (_refusal == StatusCodes.Status403Forbidden)
            return ScimResults.Error(_refusal.Value, null, "The organization is disabled.").ExecuteAsync(Context);

        if (_refusal == StatusCodes.Status503ServiceUnavailable)
        {
            Response.Headers.RetryAfter = "30";
            return ScimResults.Error(_refusal.Value, null, "The credential cannot be checked at the moment.")
                .ExecuteAsync(Context);
        }

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate =
            "Bearer realm=\"scim\", error=\"invalid_token\", " +
            "error_description=\"The SCIM bearer token is missing, unknown, revoked, or expired.\"";
        return Task.CompletedTask;
    }
}
