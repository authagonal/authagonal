using System.Globalization;
using System.Security.Cryptography;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// What a directory's change of an account's address leaves behind. A directory cannot say whether it renamed one
/// person or handed the account to another, so until somebody proves the new address nothing the account had before
/// opens it: not its password, a passkey, a company login, a session or a token.
/// </summary>
/// <remarks>
/// The account carries a mark while the address waits to be proven, put there by the write that changes the address.
/// It goes when the directory moves the account back to the address it was last proven for, when a company login
/// already on the account signs in and proves the new address (<see cref="FederatedAccountAdoption.OpenMovedAsync"/>),
/// when an administrator confirms the address, or, with everything the account had before, when somebody new proves the
/// address: by a password link mailed to it, or a first sign-in through a connection that may adopt the account. No
/// link is mailed where a password cannot sign in (<see cref="PasswordCanSignInAsync"/>).
/// <para>
/// The write that takes the mark off records when, in <see cref="ProvenAttribute"/>: the mark is gone, and what was
/// issued or signed in before the proof stays refused by that record.
/// </para>
/// </remarks>
internal static class MovedAddress
{
    /// <summary>
    /// The custom attribute that says so. It holds <see cref="PasswordResetTokens.AddressHash"/> of the last address
    /// proven, so an account moved twice still names the first, and one moved back to it needs no proof. After a
    /// <c>|</c> comes when the account was moved from there, in Unix seconds.
    /// </summary>
    internal const string Attribute = OwnMarks.Record + "address_moved_not_proven";

    /// <summary>
    /// The custom attribute that holds when the mark was last taken off, in Unix milliseconds. It stays on the account.
    /// </summary>
    internal const string ProvenAttribute = OwnMarks.Record + "address_proven_at";

    /// <summary>The error a sign-in with a right credential is answered with while the mark stands.</summary>
    public const string ErrorCode = "address_changed";

    /// <summary>What goes with <see cref="ErrorCode"/> after a password or a passkey.</summary>
    public const string ResetMessage =
        "The email address of this account has changed. To sign in, reset your password: the link is sent to the new address.";

    /// <summary>What goes with <see cref="ErrorCode"/> after a company login that did not prove the address.</summary>
    public const string CompanyLoginMessage =
        "The email address of this account has changed, and this sign-in did not confirm the new one. "
        + "Contact your administrator, or reset your password with a link sent to the new address. "
        + "Resetting the password ends this company sign-in.";

    /// <summary>
    /// The error in place of <see cref="ErrorCode"/> where a reset is no way in, as no password can sign in at the
    /// address: see <see cref="PasswordCanSignInAsync"/>.
    /// </summary>
    public const string ContactAdminErrorCode = "address_changed_contact_admin";

    /// <summary>What goes with <see cref="ContactAdminErrorCode"/>.</summary>
    public const string ContactAdminMessage =
        "The email address of this account has changed, and this sign-in did not confirm the new one. "
        + "Contact your administrator.";

    /// <summary>What a directory is told where the account has no room for the mark.</summary>
    public const string NoRoomMessage =
        "The address of this account cannot be changed: its custom attributes leave no room to record the change. "
        + "Remove some of them and send the request again.";

    /// <summary>Whether the account's address was changed by a directory and has not been proven since.</summary>
    public static bool IsMarked(AuthUser account) => account.CustomAttributes.ContainsKey(Attribute);

    /// <summary>
    /// Whether a password can sign in at <paramref name="address"/>, by what password login asks before it looks at the
    /// password: the domain is routed to no connection, and the sign-in rule allows one. Where it cannot, a reset of a
    /// marked account would take away its company login and leave a password that opens nothing.
    /// </summary>
    public static async Task<bool> PasswordCanSignInAsync(
        string address, ISsoDomainStore routes, SignInRuleService rules, CancellationToken ct) =>
        await FederatedDomainTrust.RouteOfAsync(routes, EmailDomain.Of(address) ?? "", ct) is null
        && (await rules.EvaluateAsync(address, OrganizationSignInRules.Password, ct: ct)).IsAllowed;

    /// <summary>
    /// What a right sign-in is refused with while the mark stands: <paramref name="resetMessage"/>, which sends the
    /// person to a password reset, or the administrator where a reset is no way in.
    /// </summary>
    public static async Task<(string Code, string Message)> RefusalAsync(
        AuthUser account, string resetMessage, ISsoDomainStore routes, SignInRuleService rules, CancellationToken ct) =>
        await PasswordCanSignInAsync(account.Email, routes, rules, ct)
            ? (ErrorCode, resetMessage)
            : (ContactAdminErrorCode, ContactAdminMessage);

    /// <summary>When the address was last proven after a move, in Unix milliseconds; null where that never happened.</summary>
    public static long? ProvenAt(AuthUser account) =>
        account.CustomAttributes.TryGetValue(ProvenAttribute, out var held)
        && long.TryParse(held, CultureInfo.InvariantCulture, out var provenAt)
            ? provenAt
            : null;

    /// <summary>
    /// Whether the address has been proven since a sign-in that saw <paramref name="seen"/> as <see cref="ProvenAt"/>:
    /// whatever that sign-in is given is from before the proof, however late it is written.
    /// </summary>
    public static bool ProvenSince(AuthUser account, long? seen) => ProvenAt(account) is { } provenAt && provenAt > (seen ?? 0);

    /// <summary>
    /// Whether the account is closed to an access token with these claims: one issued before the address was last
    /// proven, and, while the mark stands, one issued before the move. One issued after the move is then an
    /// administrator's own, as nobody can sign in to the account to be given another.
    /// </summary>
    public static bool Ends(AuthUser account, IDictionary<string, object> claims)
    {
        var issuedAt = claims.TryGetValue("iat", out var iat) ? Convert.ToInt64(iat, CultureInfo.InvariantCulture) : 0;
        if (account.CustomAttributes.TryGetValue(Attribute, out var held)
            && !(long.TryParse(held[(held.IndexOf('|') + 1)..], CultureInfo.InvariantCulture, out var movedAt) && issuedAt > movedAt))
            return true;

        return ProvenAt(account) is { } provenAt
            && IssuedAtMilliseconds(claims.TryGetValue("jti", out var jti) ? jti as string : null, issuedAt) <= provenAt;
    }

    /// <summary>
    /// When an access token was issued, in Unix milliseconds. iat counts whole seconds, too coarse to tell a token
    /// issued just before a proof from one given to whoever proved it, so this reads the token's id: a version 7 UUID,
    /// which begins with the milliseconds. A token with another id is from before ids were made that way, and counts
    /// as issued at the start of its second.
    /// </summary>
    private static long IssuedAtMilliseconds(string? jti, long issuedAt) =>
        jti is { Length: 32 } && jti[12] == '7'
        && long.TryParse(jti.AsSpan(0, 12), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var milliseconds)
            ? milliseconds
            : issuedAt * 1000;

    /// <summary>
    /// Puts the mark <paramref name="stored"/> has on <paramref name="replacement"/>, which is about to be written over
    /// it, unless that gives the account back the address it was last proven for. The record of the last proof goes
    /// with it either way.
    /// </summary>
    public static void Carry(AuthUser stored, AuthUser replacement)
    {
        if (stored.CustomAttributes.TryGetValue(ProvenAttribute, out var provenAt))
            replacement.CustomAttributes[ProvenAttribute] = provenAt;
        if (!stored.CustomAttributes.TryGetValue(Attribute, out var held))
            return;

        replacement.CustomAttributes[Attribute] = held;
        if (IsProven(held, replacement.Email))
            Clear(replacement);
    }

    private static bool IsProven(string held, string address) =>
        held.StartsWith(PasswordResetTokens.AddressHash(address) + "|", StringComparison.Ordinal);

    /// <summary>
    /// Takes the mark off, for the write that proves the address, and records when. Returns whether it was there.
    /// </summary>
    public static bool Clear(AuthUser account)
    {
        if (!account.CustomAttributes.Remove(Attribute))
            return false;

        // The mark takes more room than this, so there is room for it.
        account.CustomAttributes[ProvenAttribute] =
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>
    /// Notes on an account that has just been given its new address, and is not yet stored, that it was moved from
    /// <paramref name="left"/>: replaces the security stamp, which ends its sessions, and marks it, or takes the mark
    /// off where this is the address it was last proven for. Another letter case is no move and changes nothing.
    /// </summary>
    /// <param name="left">The address the account had.</param>
    /// <param name="leftConfirmed">Whether it was confirmed. It is then recorded as accepted, as any confirmed
    /// address taken away is, unless nobody had proven it.</param>
    /// <returns>False where the account has no room for the mark. Nothing of the above is done then, and the new address
    /// is not to be stored.</returns>
    public static bool TryNote(AuthUser account, string left, bool leftConfirmed, ILogger logger)
    {
        if (string.Equals(PasswordResetTokens.AddressHash(left), PasswordResetTokens.AddressHash(account.Email), StringComparison.Ordinal))
            return true;

        // A claim that was confirmed was of the address left. Taken off before the room for the mark is judged.
        var claimNoted = account.CustomAttributes.Remove(PasswordlessClaim.ConfirmedAttribute, out var claim);
        if (account.CustomAttributes.TryGetValue(Attribute, out var held))
        {
            if (IsProven(held, account.Email))
                Clear(account);
            EndSessions(account);
            return true;
        }

        var digest = PasswordResetTokens.AddressHash(left);
        var mark = string.Create(CultureInfo.InvariantCulture, $"{digest}|{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
        if (!OwnMarks.HasRoomFor(account, Attribute, mark))
        {
            // The mark comes before the record of an address accepted earlier, which only spares its person an
            // invitation.
            var recorded = account.CustomAttributes.Remove(UserInviteOperations.ConfirmedByLinkAttribute, out var accepted);
            if (!OwnMarks.HasRoomFor(account, Attribute, mark))
            {
                if (recorded)
                    account.CustomAttributes[UserInviteOperations.ConfirmedByLinkAttribute] = accepted!;
                if (claimNoted)
                    account.CustomAttributes[PasswordlessClaim.ConfirmedAttribute] = claim!;
                logger.LogWarning(
                    "The custom attributes of {UserId} leave no room to note that its address was changed; the address stays",
                    account.Id);
                return false;
            }
        }

        account.CustomAttributes[Attribute] = mark;
        if (leftConfirmed)
            OwnMarks.TryAdd(account, UserInviteOperations.ConfirmedByLinkAttribute, digest, logger);
        EndSessions(account);
        return true;
    }

    private static void EndSessions(AuthUser account) =>
        account.SecurityStamp = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
}
