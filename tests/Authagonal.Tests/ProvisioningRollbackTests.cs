using System.Reflection;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// The one rollback the five user-creating callers share, on its own: what it removes, from which stores, and
/// that no removal is tied to the request that has already failed.
/// </summary>
public class ProvisioningRollbackTests
{
    private const string ClientId = "scim-client";
    private const string ExternalId = "ext-1";

    private readonly InMemoryUserStore _users = new();
    private readonly InMemoryUserProvisionStore _provisions = new();

    private static AuthUser NewUser(string id = "user-1") => new()
    {
        Id = id,
        Email = $"{id}@acme.test",
        NormalizedEmail = $"{id}@acme.test".ToUpperInvariant(),
        ExternalId = ExternalId,
        ScimProvisionedByClientId = ClientId,
    };

    /// <summary>A user as a SCIM create leaves it before provisioning: created, externally indexed, part-provisioned.</summary>
    private async Task<AuthUser> SeedAsync(string id = "user-1")
    {
        var user = NewUser(id);
        await _users.CreateAsync(user);
        await _users.SetExternalIdAsync(user.Id, ClientId, ExternalId);
        await _provisions.StoreAsync(new UserProvision { UserId = user.Id, AppId = "app1", ProvisionedAt = DateTimeOffset.UtcNow });
        await _provisions.StoreAsync(new UserProvision { UserId = user.Id, AppId = "app2", ProvisionedAt = DateTimeOffset.UtcNow });
        return user;
    }

    [Fact]
    public async Task Rollback_RemovesTheUserTheScimExternalIdIndexAndTheProvisionRecords()
    {
        var user = await SeedAsync();
        var other = NewUser("user-2");
        other.ExternalId = null;
        other.ScimProvisionedByClientId = null;
        await _users.CreateAsync(other);
        await _provisions.StoreAsync(new UserProvision { UserId = other.Id, AppId = "app1", ProvisionedAt = DateTimeOffset.UtcNow });
        Assert.Equal(user.Id, (await _users.FindByExternalIdAsync(ClientId, ExternalId))!.Id); // the index entry exists

        await ProvisioningRollback.RollBackAsync(user, _users, _provisions);

        Assert.Null(await _users.GetAsync(user.Id));
        Assert.Null(await _users.FindByEmailAsync(user.Email));
        Assert.Null(await _users.FindByExternalIdAsync(ClientId, ExternalId));
        Assert.Empty(await _provisions.GetByUserAsync(user.Id));

        // Only the one user's: another user's account and records are left alone.
        Assert.NotNull(await _users.GetAsync(other.Id));
        Assert.Single(await _provisions.GetByUserAsync(other.Id));

        // Removing what is not there is not an error.
        await ProvisioningRollback.RollBackAsync(user, _users, _provisions);
    }

    [Fact]
    public async Task Rollback_OfAUserWithNoExternalId_RemovesTheUserAndRecordsAndLeavesTheIndexAlone()
    {
        var user = NewUser("plain");
        user.ExternalId = null;
        user.ScimProvisionedByClientId = null;
        await _users.CreateAsync(user);
        var holder = await SeedAsync("holder"); // holds the external id index entry
        await _provisions.StoreAsync(new UserProvision { UserId = user.Id, AppId = "app1", ProvisionedAt = DateTimeOffset.UtcNow });

        await ProvisioningRollback.RollBackAsync(user, _users, _provisions);

        Assert.Null(await _users.GetAsync(user.Id));
        Assert.Empty(await _provisions.GetByUserAsync(user.Id));
        Assert.Equal(holder.Id, (await _users.FindByExternalIdAsync(ClientId, ExternalId))!.Id);
    }

    /// <summary>Forwards to <see cref="Inner"/>, noting the token each removal was given and running a hook on the first.</summary>
    public class RemovalRecorder : DispatchProxy
    {
        private static readonly string[] Removals =
            [nameof(IUserStore.DeleteAsync), nameof(IUserStore.RemoveExternalIdAsync), nameof(IUserProvisionStore.RemoveAllByUserAsync)];

        public object Inner { get; set; } = null!;
        public List<(string Method, CancellationToken Token)> Seen { get; set; } = null!;
        public Action? OnFirstRemoval { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (Removals.Contains(targetMethod!.Name))
            {
                var token = (CancellationToken)args![^1]!;
                lock (Seen)
                {
                    if (Seen.Count == 0) OnFirstRemoval?.Invoke();
                    Seen.Add((targetMethod.Name, token));
                }
                // What a real store does with a cancelled token: refuse to start.
                if (token.IsCancellationRequested) return Task.FromCanceled(token);
            }
            return targetMethod.Invoke(Inner, args);
        }

        public static T Wrap<T>(T inner, List<(string, CancellationToken)> seen, Action? onFirst = null) where T : class
        {
            var proxy = Create<T, RemovalRecorder>();
            var recorder = (RemovalRecorder)(object)proxy;
            recorder.Inner = inner;
            recorder.Seen = seen;
            recorder.OnFirstRemoval = onFirst;
            return proxy;
        }
    }

    [Fact]
    public async Task Rollback_RunsOnCancellationTokenNone_SoAHungUpClientCannotLeaveTheUserHalfDeleted()
    {
        var user = await SeedAsync();
        using var request = new CancellationTokenSource();
        var seen = new List<(string, CancellationToken)>();

        // The client hangs up as the first removal starts: the request's token is cancelled from then on.
        var users = RemovalRecorder.Wrap<IUserStore>(_users, seen);
        var provisions = RemovalRecorder.Wrap<IUserProvisionStore>(_provisions, seen, onFirst: request.Cancel);

        await ProvisioningRollback.RollBackAsync(user, users, provisions);

        Assert.True(request.IsCancellationRequested, "the request's token was cancelled during the rollback");
        Assert.Equal(
            [nameof(IUserProvisionStore.RemoveAllByUserAsync), nameof(IUserStore.RemoveExternalIdAsync), nameof(IUserStore.DeleteAsync)],
            seen.Select(s => s.Item1));
        Assert.All(seen, s => Assert.Equal(CancellationToken.None, s.Item2));
        Assert.All(seen, s => Assert.False(s.Item2.CanBeCanceled, $"{s.Item1} was given a token that can be cancelled"));

        Assert.Null(await _users.GetAsync(user.Id));
        Assert.Null(await _users.FindByExternalIdAsync(ClientId, ExternalId));
        Assert.Empty(await _provisions.GetByUserAsync(user.Id));
    }
}
