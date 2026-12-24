using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Tests;

/// <summary>What every provider's <see cref="IUserProvisionStore"/> does with holds.</summary>
internal static class ProvisionHoldContract
{
    /// <param name="rowsUnderTheUser">
    /// Every row, unfiltered, in the partition that holds a user's records: what a server that knows no holds reads.
    /// </param>
    public static async Task HoldSettleRelease_AndAreNotProvisionRecords(
        IUserProvisionStore store, Func<string, Task<int>> rowsUnderTheUser)
    {
        var at = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        ProvisionHold Hold(string tx, bool settled) =>
            new() { UserId = "held", AppId = "app-a", TransactionId = tx, HeldAt = at, Settled = settled };

        await store.HoldAsync(Hold("t1", false));
        await store.HoldAsync(Hold("t2", false));
        await store.HoldAsync(Hold("t1", true));

        Assert.Equal(0, await rowsUnderTheUser("held"));
        Assert.Empty(await store.GetByUserAsync("held"));
        var holds = (await store.GetHoldsAsync("held")).OrderBy(h => h.TransactionId).ToList();
        Assert.Equal(["t1", "t2"], holds.Select(h => h.TransactionId));
        Assert.All(holds, h => Assert.Equal(("held", "app-a", at), (h.UserId, h.AppId, h.HeldAt)));
        Assert.Equal([true, false], holds.Select(h => h.Settled));

        await store.ReleaseHoldAsync("held", "app-a", "t1");
        await store.ReleaseHoldAsync("held", "app-a", "t1");
        Assert.Equal("t2", Assert.Single(await store.GetHoldsAsync("held")).TransactionId);

        await store.RemoveAllByUserAsync("held");
        Assert.Empty(await store.GetHoldsAsync("held"));
    }
}
