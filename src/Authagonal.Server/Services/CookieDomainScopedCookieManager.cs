using Microsoft.AspNetCore.Authentication.Cookies;

namespace Authagonal.Server.Services;

/// <summary>
/// The session cookie's <c>Domain</c> for an instance that answers at hosts outside
/// <c>Authentication:CookieDomain</c> (an <c>IssuerAliases</c> host): a cookie set at a host inside the domain
/// carries it, as it always has; a cookie set at a host outside it carries none, so it is that host's own.
/// </summary>
/// <remarks>
/// A browser refuses a cookie whose <c>Domain</c> does not cover the host that set it (RFC 6265 §5.3 step 6),
/// so without this a sign-in at an alias host outside the domain never sticks and every authorize call there
/// loops back to the login page. Inside is RFC 6265 §5.1.3's domain-match, by <see cref="HostNameRule"/>.
/// Reading is untouched: the browser sends whichever cookie belongs to the host.
/// </remarks>
internal sealed class CookieDomainScopedCookieManager(ICookieManager inner) : ICookieManager
{
    public string? GetRequestCookie(HttpContext context, string key) =>
        inner.GetRequestCookie(context, key);

    public void AppendResponseCookie(HttpContext context, string key, string? value, CookieOptions options) =>
        inner.AppendResponseCookie(context, key, value, ForRequestHost(context, options));

    public void DeleteCookie(HttpContext context, string key, CookieOptions options) =>
        inner.DeleteCookie(context, key, ForRequestHost(context, options));

    /// <summary>The options as given when the request's host is inside their Domain; else a copy with none.</summary>
    internal static CookieOptions ForRequestHost(HttpContext context, CookieOptions options)
    {
        if (string.IsNullOrEmpty(options.Domain)
            || HostNameRule.IsInsideDomain(context.Request.Host.Host, options.Domain))
            return options;

        return new CookieOptions(options) { Domain = null };
    }
}
