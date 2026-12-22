using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// The one contract every <see cref="IOwedCompensationStore"/> keeps, run by each provider's test class
/// against its real backend: record (and record again to replace), list without being told a user, remove
/// (and remove again as a no-op), and an owed DELETE is never read as a provision record — the provisioning
/// store wired beside it, as the provider registers it, sees none of them.
/// </summary>
public static class OwedCompensationStoreContract
{
    public static async Task RecordListRemove_AndIsNotAProvisionRecord(
        IOwedCompensationStore owed, IUserProvisionStore provisions)
    {
        // Whole seconds, UTC: every backend round-trips these exactly.
        var since = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

        // Characters a table key refuses ('/', '#', '?') and the key's own separator ('|').
        var first = new OwedCompensation
        {
            UserId = "user-1",
            AppId = "app/1#?",
            TransactionId = "txn-1",
            OwedSince = since,
            Attempts = 0,
            NextAttemptAt = since.AddMinutes(1),
            LastError = "HTTP 503",
        };
        var second = new OwedCompensation
        {
            UserId = "user|2",
            AppId = "app-2",
            OwedSince = since.AddSeconds(5),
            Attempts = 3,
            NextAttemptAt = since.AddMinutes(10),
        };

        Assert.Empty(await owed.ListAsync());
        await owed.RecordAsync(first);
        await owed.RecordAsync(second);

        var listed = await owed.ListAsync();
        Assert.Equal(2, listed.Count);
        AssertSame(first, listed.Single(o => o.AppId == "app/1#?"));
        AssertSame(second, listed.Single(o => o.AppId == "app-2"));

        // Recording the same (user, app) again replaces it: one row per owed DELETE, carrying its retry state.
        var retried = new OwedCompensation
        {
            UserId = first.UserId,
            AppId = first.AppId,
            TransactionId = first.TransactionId,
            OwedSince = first.OwedSince,
            Attempts = 1,
            NextAttemptAt = since.AddMinutes(3),
            LastError = "HttpRequestException: connection refused",
        };
        await owed.RecordAsync(retried);
        listed = await owed.ListAsync();
        Assert.Equal(2, listed.Count);
        AssertSame(retried, listed.Single(o => o.AppId == "app/1#?"));

        // Never read as a provision record: not under the users' own ids, nor under the owed partition's name.
        Assert.Empty(await provisions.GetByUserAsync("user-1"));
        Assert.Empty(await provisions.GetByUserAsync("user|2"));
        Assert.Empty(await provisions.GetByUserAsync(OwedCompensation.Partition));

        // And a provision record is never listed as owed.
        await provisions.StoreAsync(new UserProvision { UserId = "user-1", AppId = "app-3", ProvisionedAt = since });
        Assert.Equal(2, (await owed.ListAsync()).Count);
        Assert.Equal("app-3", Assert.Single(await provisions.GetByUserAsync("user-1")).AppId);

        await owed.RemoveAsync("user-1", "app/1#?");
        Assert.Equal("app-2", Assert.Single(await owed.ListAsync()).AppId);
        await owed.RemoveAsync("user-1", "app/1#?"); // already gone: a no-op, not an error
        await owed.RemoveAsync("user|2", "app-2");
        Assert.Empty(await owed.ListAsync());

        // Removing owed rows leaves the provision record alone.
        Assert.Equal("app-3", Assert.Single(await provisions.GetByUserAsync("user-1")).AppId);
    }

    /// <summary>
    /// A debt replaced between the read and the write survives: a conditional remove or replace worked from the
    /// older debt changes nothing, and does so atomically, not by a read followed by an unconditional write.
    /// </summary>
    public static async Task ConditionalRemoveAndReplace_LeaveANewerDebt(IOwedCompensationStore owed)
    {
        var since = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        OwedCompensation Debt(string txn, DateTimeOffset at, int attempts = 0) => new()
        {
            UserId = "user-c", AppId = "app/c#?", TransactionId = txn, OwedSince = at, Attempts = attempts,
            NextAttemptAt = at.AddMinutes(1),
        };

        var d1 = Debt("txn-1", since);
        var d2 = Debt("txn-2", since.AddSeconds(30));
        await owed.RecordAsync(d1);

        // The unchanged debt is replaced, then removed.
        Assert.True(await owed.ReplaceIfUnchangedAsync(d1, Debt("txn-1", since, attempts: 1)));
        Assert.Equal(1, Assert.Single(await owed.ListAsync()).Attempts);
        Assert.True(await owed.RemoveIfUnchangedAsync(d1));
        Assert.Empty(await owed.ListAsync());

        // Gone: neither recreates nor removes anything.
        Assert.False(await owed.RemoveIfUnchangedAsync(d1));
        Assert.False(await owed.ReplaceIfUnchangedAsync(d1, Debt("txn-1", since, attempts: 2)));
        Assert.Empty(await owed.ListAsync());

        // D2 recorded after the caller read D1: both leave D2 alone.
        await owed.RecordAsync(d2);
        Assert.False(await owed.ReplaceIfUnchangedAsync(d1, Debt("txn-1", since, attempts: 3)));
        Assert.False(await owed.RemoveIfUnchangedAsync(d1));
        AssertSame(d2, Assert.Single(await owed.ListAsync()));

        // Same transaction id, different OwedSince, is a different debt too.
        Assert.False(await owed.RemoveIfUnchangedAsync(Debt("txn-2", since)));
        Assert.Single(await owed.ListAsync());
        await owed.RemoveAsync(d2.UserId, d2.AppId);

        // Raced: a conditional remove against a newer record never loses the newer one. Whichever lands
        // first, D2 is on the books at the end.
        for (var i = 0; i < 25; i++)
        {
            await owed.RecordAsync(d1);
            await Task.WhenAll(owed.RemoveIfUnchangedAsync(d1), owed.RecordAsync(d2));
            AssertSame(d2, Assert.Single(await owed.ListAsync()));
            await owed.RemoveAsync(d2.UserId, d2.AppId);

            await owed.RecordAsync(d1);
            await Task.WhenAll(owed.ReplaceIfUnchangedAsync(d1, Debt("txn-1", since, attempts: 9)), owed.RecordAsync(d2));
            AssertSame(d2, Assert.Single(await owed.ListAsync()));
            await owed.RemoveAsync(d2.UserId, d2.AppId);
        }
    }

    private static void AssertSame(OwedCompensation expected, OwedCompensation actual)
    {
        Assert.Equal(expected.UserId, actual.UserId);
        Assert.Equal(expected.AppId, actual.AppId);
        Assert.Equal(expected.TransactionId, actual.TransactionId);
        Assert.Equal(expected.OwedSince, actual.OwedSince);
        Assert.Equal(expected.Attempts, actual.Attempts);
        Assert.Equal(expected.NextAttemptAt, actual.NextAttemptAt);
        Assert.Equal(expected.LastError, actual.LastError);
    }
}
