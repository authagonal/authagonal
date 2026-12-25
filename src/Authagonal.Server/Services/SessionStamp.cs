using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

/// <summary>
/// Whether a cookie session is still the account's: its <c>security_stamp</c> is the one on the user row.
/// </summary>
/// <remarks>
/// The cookie handler compares the two only every <see cref="AuthOptions.SecurityStampRevalidationMinutes"/>,
/// so a route that hands out something lasting on the strength of the session compares them itself.
/// </remarks>
internal static class SessionStamp
{
    /// <summary>For a caller that has read the session's user row; null when there is none.</summary>
    public static bool IsSessionCurrent(ClaimsPrincipal principal, AuthUser? user)
    {
        // A session without the claim is one the revalidation in AuthagonalExtensions leaves alone too.
        if (principal.FindFirstValue("security_stamp") is not { } stamp)
            return true;

        return user is { IsActive: true } && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(user.SecurityStamp ?? ""), Encoding.UTF8.GetBytes(stamp));
    }

    /// <summary>The same, reading the row for a caller that does not have it.</summary>
    public static async Task<bool> IsSessionCurrentAsync(
        HttpContext httpContext, IUserStore userStore, string userId, CancellationToken ct) =>
        httpContext.User.FindFirst("security_stamp") is null
            || IsSessionCurrent(httpContext.User, await userStore.GetAsync(userId, ct));
}
