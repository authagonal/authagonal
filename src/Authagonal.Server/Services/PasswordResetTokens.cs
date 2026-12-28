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

    /// <summary>
    /// The trailing <c>Data</c> part of a token the sign-in gate minted (<c>userId||clientId||gate</c>, the client
    /// part empty when there is none). A token mailed by forgot-password never carries it: only a mailed token is
    /// proof of control of the mailbox, which is what lets reset-password confirm the address.
    /// </summary>
    public const string GateMarker = "gate";

    /// <summary>
    /// What a client part written escaped begins with. A link mailed before it was escaped holds the id raw, with
    /// no mark, and is read as it was written.
    /// </summary>
    private const char EscapedMark = '\u001f';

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
        IGrantStore grantStore, AuthUser user, string? flowClientId, AuthOptions options, CancellationToken ct,
        bool gateMinted = false)
    {
        var resetToken = Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

        // Store the token hash as a persisted grant (single-use, short expiry)
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resetToken))).ToLowerInvariant();
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(options.PasswordResetExpiryMinutes);

        // The client id comes off a return address nobody checked: escaped, it holds no '|' and so cannot add a part
        // or move the gate marker. A mailed token's that could do neither, and does not look escaped, is stored raw,
        // as a node still on v0.32.0 reads it during an upgrade or after a rollback.
        var clientPart = flowClientId is null && !gateMinted ? null
            : !gateMinted && !flowClientId!.Contains('|') && !flowClientId.StartsWith(EscapedMark) ? flowClientId
            : EscapedMark + Uri.EscapeDataString(flowClientId ?? "");

        // Data carries the user id plus, when the flow began in an authorize flow, the originating client
        // ("userId||clientId"); a gate-minted token adds "||gate" (see GateMarker). ClientId stays the "auth" marker.
        await grantStore.StoreAsync(new PersistedGrant
        {
            Key = tokenHash,
            Type = GrantType,
            SubjectId = user.Id,
            ClientId = "auth",
            Data = gateMinted ? $"{user.Id}||{clientPart}||{GateMarker}"
                : clientPart is null ? user.Id : $"{user.Id}||{clientPart}",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expiresAt,
            SentToHash = gateMinted ? null : AddressHash(user.Email),
        }, ct);

        return resetToken;
    }

    /// <summary>What <see cref="PersistedGrant.SentToHash"/> holds for a link mailed to <paramref name="email"/>.</summary>
    public static string AddressHash(string email) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email.ToUpperInvariant()))).ToLowerInvariant();

    /// <summary>
    /// Whether <paramref name="grant"/> counts for an account whose address is now <paramref name="email"/>. A link
    /// proves control of the mailbox it was sent to and of no other; a grant that names none was not mailed, or was
    /// stored before this was recorded.
    /// </summary>
    public static bool SentTo(PersistedGrant grant, string email) =>
        grant.SentToHash is null || string.Equals(grant.SentToHash, AddressHash(email), StringComparison.Ordinal);

    /// <summary>
    /// Reads a grant's <c>Data</c>: the user id, the flow's originating client or null, and whether the token was
    /// mailed (the sign-in gate's was not).
    /// </summary>
    public static (string UserId, string? FlowClientId, bool Mailed) Read(string data)
    {
        var parts = data.Split("||", 2);
        var client = parts.Length > 1 ? parts[1] : "";
        var mailed = true;
        if (client.StartsWith(EscapedMark))
        {
            var marked = client[1..].Split("||");
            client = Uri.UnescapeDataString(marked[0]);
            mailed = !(marked.Length > 1 && marked[1] == GateMarker);
        }
        return (parts[0], string.IsNullOrWhiteSpace(client) ? null : client, mailed);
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
        var token = await MintAsync(grantStore, user, flowClientId, options, ct, gateMinted: true);
        return TypedResults.Json(
            new PasswordChangeRequiredResponse { Error = PasswordChangeRequiredCode, ResetToken = token },
            AuthagonalJsonContext.Default.PasswordChangeRequiredResponse, statusCode: 403);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
