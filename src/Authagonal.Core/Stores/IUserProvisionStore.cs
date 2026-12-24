using System.Collections.Concurrent;
using Authagonal.Core.Models;

namespace Authagonal.Core.Stores;

public interface IUserProvisionStore
{
    Task<IReadOnlyList<UserProvision>> GetByUserAsync(string userId, CancellationToken ct = default);
    Task StoreAsync(UserProvision provision, CancellationToken ct = default);
    Task RemoveAsync(string userId, string appId, CancellationToken ct = default);
    Task RemoveAllByUserAsync(string userId, CancellationToken ct = default);

    /// <summary>Records, or replaces, a transaction's hold, by its user, app and transaction.</summary>
    /// <remarks>
    /// The defaults for holds keep them in this process, for every store instance in it, which covers one server.
    /// A store shared by several servers overrides all three; holds are not provision records and
    /// <see cref="GetByUserAsync"/> never returns them.
    /// </remarks>
    Task HoldAsync(ProvisionHold hold, CancellationToken ct = default) => InProcessProvisionHolds.HoldAsync(hold);

    /// <summary>Every transaction's hold on the user's accounts.</summary>
    Task<IReadOnlyList<ProvisionHold>> GetHoldsAsync(string userId, CancellationToken ct = default) =>
        InProcessProvisionHolds.GetAsync(userId);

    /// <summary>Removes one transaction's hold; a no-op when there is none.</summary>
    Task ReleaseHoldAsync(string userId, string appId, string transactionId, CancellationToken ct = default) =>
        InProcessProvisionHolds.ReleaseAsync(userId, appId, transactionId);
}

// Held for the process, not by store instance: a host may register its store per request, and each request's
// transaction must see the holds the others wrote.
file static class InProcessProvisionHolds
{
    private static readonly ConcurrentDictionary<(string User, string App, string Transaction), ProvisionHold> Holds = new();

    public static Task HoldAsync(ProvisionHold hold)
    {
        Holds[(hold.UserId, hold.AppId, hold.TransactionId)] = hold;
        return Task.CompletedTask;
    }

    public static Task<IReadOnlyList<ProvisionHold>> GetAsync(string userId) =>
        Task.FromResult<IReadOnlyList<ProvisionHold>>(Holds.Values.Where(hold => hold.UserId == userId).ToList());

    public static Task ReleaseAsync(string userId, string appId, string transactionId)
    {
        Holds.TryRemove((userId, appId, transactionId), out _);
        return Task.CompletedTask;
    }
}
