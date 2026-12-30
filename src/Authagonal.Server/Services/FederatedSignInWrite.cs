using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// A write a federated sign-in makes to the account it is signing in. Other things write the account too, so it is
/// made on the account as stored rather than on the copy the sign-in has been carrying.
/// </summary>
internal static class FederatedSignInWrite
{
    /// <summary>
    /// Returns the account as it now stands, whether or not there was anything to write, and null where the sign-in
    /// cannot go on: the account is gone, kept changing, or has moved to another address, which the provider was
    /// not asked about.
    /// </summary>
    public static async Task<(AccountWriteOutcome Outcome, AuthUser? Account)> ApplyAsync(
        IUserStore users, AuthUser read, Func<AuthUser, bool> change, CancellationToken ct)
    {
        AuthUser? stored = null;
        var moved = false;
        var (outcome, _) = await AccountWrite.ApplyAsync(users, read.Id, account =>
        {
            stored = account;
            moved = !string.Equals(account.NormalizedEmail, read.NormalizedEmail, StringComparison.Ordinal);
            return Task.FromResult(!moved && change(account));
        }, ct);

        var goesOn = outcome == AccountWriteOutcome.Written || (outcome == AccountWriteOutcome.Declined && !moved);
        return (outcome, goesOn ? stored : null);
    }

    /// <summary>
    /// <see cref="ApplyAsync"/> for a later sign-in's record of its address. The record is a side note to that
    /// sign-in: where the user store throws, the sign-in goes on with the account as it was read, without the record,
    /// and the next one tries again. A write refused as stale is retried and can stop the sign-in, as any other.
    /// </summary>
    public static async Task<(AccountWriteOutcome Outcome, AuthUser? Account)> NoteAcceptedAsync(
        IUserStore users, AuthUser read, string address, ILogger logger, CancellationToken ct)
    {
        try
        {
            return await ApplyAsync(
                users, read, account => UserInviteOperations.NoteAccepted(account, address, logger), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Could not record the address of user {UserId}; nothing is recorded and the sign-in goes on", read.Id);
            return (AccountWriteOutcome.Declined, read);
        }
    }

    /// <summary>What the browser is told where <see cref="ApplyAsync"/> returns no account.</summary>
    public static string Stopped(AccountWriteOutcome outcome) => outcome == AccountWriteOutcome.NotFound
        ? "This account no longer exists."
        : "This account was changed while signing in. Please sign in again.";
}
