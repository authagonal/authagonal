using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;

namespace Authagonal.Server;

/// <summary>
/// Sends no session cookie for a renewal that found its session gone or could not write it
/// (<see cref="TableTicketStore"/> marks the request). The browser may hold a newer cookie by then, from a sign-in
/// made while the request was running, and the old one would replace it. Nothing is deleted either: that would take
/// the newer cookie just the same. Nor is the cookie deleted for a sign-out of a session that a sign-in signed over,
/// where the newer cookie is the one a deletion would take.
/// </summary>
internal sealed class SessionCookieManager(ICookieManager inner) : ICookieManager
{
    public string? GetRequestCookie(HttpContext context, string key) =>
        inner.GetRequestCookie(context, key);

    public void AppendResponseCookie(HttpContext context, string key, string? value, CookieOptions options)
    {
        if (context.Items.ContainsKey(TableTicketStore.SessionGoneItem)) return;
        inner.AppendResponseCookie(context, key, value, options);
    }

    public void DeleteCookie(HttpContext context, string key, CookieOptions options)
    {
        if (context.Items.ContainsKey(TableTicketStore.SignedOverItem)) return;
        inner.DeleteCookie(context, key, options);
    }
}
