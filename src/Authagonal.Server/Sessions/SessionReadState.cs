using Microsoft.AspNetCore.Http;

namespace Authagonal.Server;

/// <summary>What this request's session read found, for the paths that sign the cookie session out.</summary>
internal static class SessionReadState
{
    private const string Unreadable = "Authagonal.SessionUnreadable";
    private const string Undecodable = "Authagonal.SessionUndecodable";
    private const string UndecodableUser = "Authagonal.SessionUndecodableUser";

    /// <summary>Marks a route that signs out but lets only an authenticated request reach its handler.</summary>
    internal sealed class SignOutRoute;

    /// <summary>Storage or the cipher failed, so the session may well be alive.</summary>
    public static void MarkUnreadable(HttpContext context) => context.Items[Unreadable] = true;

    /// <summary>
    /// The row is there and cannot be decoded. The key is kept so that signing out can remove it, and the row's user
    /// so that signing out can end that user's session-bound grants and tell the relying parties.
    /// </summary>
    public static void MarkUndecodable(HttpContext context, string key, string userId)
    {
        context.Items[Undecodable] = key;
        context.Items[UndecodableUser] = userId;
    }

    public static string? UndecodableKey(HttpContext context) => context.Items[Undecodable] as string;

    public static string? UndecodableUserId(HttpContext context) => context.Items[UndecodableUser] as string;

    /// <summary>
    /// Null when signing out may proceed. Otherwise the answer: dropping the cookie now would report a sign-out
    /// while the session stays and works again once it can be read.
    /// </summary>
    public static IResult? RefuseSignOut(HttpContext context)
    {
        if (!context.Items.ContainsKey(Unreadable)) return null;

        context.Response.Headers.RetryAfter = "30";
        return JsonResults.OAuthError("temporarily_unavailable",
            "The session cannot be read, so it has not been signed out. Try again shortly.", 503);
    }
}
