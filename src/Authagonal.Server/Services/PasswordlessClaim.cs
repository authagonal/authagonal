using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// Claiming a password for an account that has none (<see cref="AuthOptions.AllowPasswordlessAccountClaim"/>): who
/// may, and the note that a claim was confirmed.
/// </summary>
internal static class PasswordlessClaim
{
    /// <summary>
    /// The address whose claim was confirmed by its link, as <see cref="PasswordResetTokens.AddressHash"/> writes it,
    /// while no password has been chosen since.
    /// </summary>
    public const string ConfirmedAttribute = OwnMarks.Record + "claim_confirmed";

    /// <summary>Whether registering at the account's address claims a password for it.</summary>
    public static async Task<bool> IsOpenAsync(
        AuthUser account, AuthOptions options, ISsoDomainStore routes, SignInRuleService rules, CancellationToken ct) =>
        options.AllowPasswordlessAccountClaim && account.PasswordHash is null or ""
        // Not an account a directory moved to this address, where no password can sign in at it: completing the claim
        // would take the account's company login off it and leave a password that opens nothing.
        && !(MovedAddress.IsMarked(account)
            && !await MovedAddress.PasswordCanSignInAsync(account.Email, routes, rules, ct));

    /// <summary>
    /// Whether a password reset link is to be mailed to finish a claim that was confirmed and left without a password.
    /// Only where registering at the address would claim it again now, and a password could then sign in there.
    /// </summary>
    public static async Task<bool> AwaitsPasswordAsync(
        AuthUser account, AuthOptions options, ISsoDomainStore routes, SignInRuleService rules, CancellationToken ct)
    {
        if (!account.IsActive
            || !account.CustomAttributes.TryGetValue(ConfirmedAttribute, out var address)
            || !string.Equals(address, PasswordResetTokens.AddressHash(account.Email), StringComparison.Ordinal)
            || !await IsOpenAsync(account, options, routes, rules, ct))
        {
            return false;
        }

        var registration = await rules.EvaluateRegistrationAsync(account.Email, ct);
        return registration is { Connection: null, Refusal: null }
            && await MovedAddress.PasswordCanSignInAsync(account.Email, routes, rules, ct);
    }

    /// <summary>Notes on the account, for the write that confirms it, that a claim of its address was confirmed.</summary>
    public static void NoteConfirmed(AuthUser account, ILogger logger) =>
        OwnMarks.TryAdd(account, ConfirmedAttribute, PasswordResetTokens.AddressHash(account.Email), logger);

    /// <summary>Takes the note off, for a write that sets a password or changes the address.</summary>
    public static void Forget(AuthUser account) => account.CustomAttributes.Remove(ConfirmedAttribute);
}
