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

    /// <summary>
    /// Whether a value a request sends is one to write over the account as now read. A form sends back every field
    /// it shows: one sent as the account had it when the request first read it was not a change the request asked
    /// for, so where somebody else has changed it since, theirs stays. Null and empty are the same value here, as a
    /// form has no way to send the first.
    /// </summary>
    public static bool Writes(string? sent, string? atFirstRead, string? now) =>
        !Same(sent, atFirstRead) || Same(atFirstRead, now);

    /// <inheritdoc cref="Writes(string?, string?, string?)"/>
    public static bool Writes(bool sent, bool atFirstRead, bool now) => sent != atFirstRead || atFirstRead == now;

    private static bool Same(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.Ordinal);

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
