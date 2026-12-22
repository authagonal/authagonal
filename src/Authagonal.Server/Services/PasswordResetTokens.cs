using System.Security.Cryptography;
using System.Text;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

/// <summary>
/// The single-use password-reset token: how forgot-password mints one, and the answer a password sign-in
/// gives a user who is flagged to change their password.
/// </summary>
internal static class PasswordResetTokens
{
    /// <summary>The persisted-grant type a reset token is stored under, and the one reset-password redeems.</summary>
    public const string GrantType = "password_reset";

    /// <summary>The error a password sign-in answers with, in place of a session, for a flagged user.</summary>
    public const string PasswordChangeRequiredCode = "password_change_required";

    /// <summary>
    /// Mints a reset token for <paramref name="user"/>: 32 random bytes, base64url, of which only the SHA-256
    /// hash is stored — as a <see cref="GrantType"/> grant with the <c>"auth"</c> client marker (grant queries
    /// key on it) that expires after <see cref="AuthOptions.PasswordResetExpiryMinutes"/>. Returns the raw
    /// token, which is the one place it exists.
    /// </summary>
    /// <param name="flowClientId">The client of the authorize flow this began in, if any; stamped into the
    /// grant as <c>userId||clientId</c> so the reset-complete page can offer "continue to {app}".</param>
    public static async Task<string> MintAsync(
        IGrantStore grantStore, AuthUser user, string? flowClientId, AuthOptions options, CancellationToken ct)
    {
        var resetToken = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

        // Store the token hash as a persisted grant (single-use, short expiry)
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resetToken))).ToLowerInvariant();
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(options.PasswordResetExpiryMinutes);

        // Data carries the user id plus, when the flow began in an authorize flow, the originating client
        // ("userId||clientId"). ClientId stays the "auth" marker.
        await grantStore.StoreAsync(new PersistedGrant
        {
            Key = tokenHash,
            Type = GrantType,
            SubjectId = user.Id,
            ClientId = "auth",
            Data = flowClientId is null ? user.Id : $"{user.Id}||{flowClientId}",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expiresAt,
        }, ct);

        return resetToken;
    }

    /// <summary>
    /// The answer a password sign-in gives a user flagged <see cref="AuthUser.PasswordChangeRequired"/> once the
    /// password and any MFA step are passed, in place of a session: 403 <c>password_change_required</c> carrying
    /// a freshly minted reset token in <c>resetToken</c>. 403, like <c>account_disabled</c> and
    /// <c>email_not_confirmed</c>: the password was right, the account's state refuses the session.
    /// </summary>
    public static async Task<IResult> PasswordChangeRequiredAsync(
        IGrantStore grantStore, AuthUser user, string? flowClientId, AuthOptions options, CancellationToken ct)
    {
        var token = await MintAsync(grantStore, user, flowClientId, options, ct);
        return TypedResults.Json(
            new PasswordChangeRequiredResponse { Error = PasswordChangeRequiredCode, ResetToken = token },
            AuthagonalJsonContext.Default.PasswordChangeRequiredResponse, statusCode: 403);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
