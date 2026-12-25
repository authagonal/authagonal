using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

internal enum AccountWriteOutcome
{
    Written,
    NotFound,

    /// <summary>The account had changed again at every attempt.</summary>
    KeptChanging,

    /// <summary>The change did not apply to the account as read, and nothing was written.</summary>
    Declined,
}

/// <summary>
/// Changes an account that other things write too (a first enrolment being confirmed, a sign-in). The store refuses
/// a write made on a copy that has since changed, so the account is read again and the change made on that.
/// </summary>
internal static class AccountWrite
{
    private const int Attempts = 5;

    /// <param name="change">Puts the change on the account as just read; false leaves it unwritten.</param>
    /// <returns>The account is the one written, and null for every other outcome.</returns>
    public static async Task<(AccountWriteOutcome Outcome, AuthUser? Account)> ApplyAsync(
        IUserStore users, string userId, Func<AuthUser, Task<bool>> change, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var account = await users.GetAsync(userId, ct);
            if (account is null) return (AccountWriteOutcome.NotFound, null);
            if (!await change(account)) return (AccountWriteOutcome.Declined, null);

            try
            {
                await users.UpdateAsync(account, ct);
                return (AccountWriteOutcome.Written, account);
            }
            catch (UserNotFoundException)
            {
                return (AccountWriteOutcome.NotFound, null);
            }
            catch (InvalidOperationException)
            {
                if (attempt >= Attempts) return (AccountWriteOutcome.KeptChanging, null);
            }
        }
    }
}
