using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Tests;

/// <summary>The hold methods a store gets when it does not override them.</summary>
public class ProvisionHoldDefaultTests
{
    /// <summary>A host's own store, which a host may register per request.</summary>
    private sealed class HostStore : IUserProvisionStore
    {
        public Task<IReadOnlyList<UserProvision>> GetByUserAsync(string userId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<UserProvision>>([]);
        public Task StoreAsync(UserProvision provision, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveAsync(string userId, string appId, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveAllByUserAsync(string userId, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task AHoldWrittenThroughOneInstance_IsReadAndReleasedThroughAnother()
    {
        IUserProvisionStore first = new HostStore();
        IUserProvisionStore second = new HostStore();
        var userId = Guid.NewGuid().ToString("N");

        await first.HoldAsync(new ProvisionHold
        {
            UserId = userId, AppId = "app1", TransactionId = "t1", HeldAt = DateTimeOffset.UtcNow,
        });

        Assert.Equal("t1", Assert.Single(await second.GetHoldsAsync(userId)).TransactionId);
        await second.ReleaseHoldAsync(userId, "app1", "t1");
        Assert.Empty(await first.GetHoldsAsync(userId));
    }
}
