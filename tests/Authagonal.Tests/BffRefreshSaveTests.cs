using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Authagonal.Bff;
using Authagonal.Core.Clustering;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>Between redeeming a refresh token and storing what it returned: the request may go away, the store may
/// fail, the user may sign out, and none of those may lose the new token or bring the session back.</summary>
public sealed class BffRefreshSaveTests
{
    [Fact]
    public async Task ACallerThatGivesUp_StopsWaiting_AndTheRefreshStillLands()
    {
        var store = new Store();
        var tokens = new Tokens { Hold = true };
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);

        using var request = new CancellationTokenSource();
        var abandoned = coordinator.EnsureFreshAsync(session, request.Token);
        await tokens.Entered.Task;
        request.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);

        var joined = coordinator.EnsureFreshAsync(session); // a second request shares the same redemption
        Assert.False(tokens.GivenToken.IsCancellationRequested);
        tokens.Release();

        Assert.Equal("access-2", (await joined)?.AccessToken);
        Assert.Equal("refresh-2", (await store.GetAsync(session.SessionId))?.RefreshToken);
        Assert.Equal(1, tokens.Presentations);
    }

    [Fact]
    public async Task ARequestCancelledBeforeAnythingStarted_RedeemsNothing()
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.EnsureFreshAsync(session, new CancellationToken(canceled: true)));

        Assert.Equal(0, tokens.Presentations);
    }

    /// <summary>A lock the host implements cannot be extended, so it is asked for all of it at once.</summary>
    [Fact]
    public async Task AHostsOwnLock_IsAskedForLongEnoughToCoverTheRedemptionAndItsSave()
    {
        var store = new LockingStore();
        var coordinator = new BffRefreshCoordinator(
            new Tokens(), store, new Resolver(Tenant), Settings(), NullLogger<BffRefreshCoordinator>.Instance);
        var session = await SeedAsync(store.Inner);

        await coordinator.EnsureFreshAsync(session);

        // 5 s of preparation, 60 s of redemption, 2 s of claims, three 3 s writes and their waits, 2 s of revocation.
        var ttl = Assert.Single(store.Asked);
        Assert.True(ttl > TimeSpan.FromSeconds(78.5), $"asked for {ttl}");
        Assert.True(ttl > coordinator.WorstCaseUnderLock, $"{coordinator.WorstCaseUnderLock} does not fit in {ttl}");
    }

    [Fact]
    public async Task ALateAnswer_IsStored_AndTheTokenIsNotPresentedAgain()
    {
        var store = new Store();
        var tokens = new Tokens { Hold = true };
        var coordinator = Impatient(store, tokens);
        var session = await SeedAsync(store);

        Assert.Equal("access-1", (await coordinator.EnsureFreshAsync(session).WaitAsync(Patience))?.AccessToken);
        Assert.Equal("access-1", (await coordinator.EnsureFreshAsync(session).WaitAsync(Patience))?.AccessToken);
        Assert.False(tokens.GivenToken.IsCancellationRequested);
        tokens.Release();
        await Until(() => Task.FromResult(coordinator.InFlightCount == 0));
        Assert.Equal("refresh-2", (await store.GetAsync(session.SessionId))?.RefreshToken);

        Assert.Equal("access-2", (await coordinator.EnsureFreshAsync(session))?.AccessToken);
        Assert.Equal(["refresh-1"], tokens.Presented);
    }

    [Fact]
    public async Task WhileALateAnswerIsAwaited_AnExpiredSessionIsToldItCannotBeRefreshedYet()
    {
        var store = new Store();
        var tokens = new Tokens { Hold = true };
        var coordinator = Impatient(store, tokens);
        var session = await SeedAsync(store);
        session.AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await store.SetAsync(session);

        for (var i = 0; i < 2; i++)
            await Assert.ThrowsAsync<BffRefreshUnavailableException>(() => coordinator.EnsureFreshAsync(session).WaitAsync(Patience));
        tokens.Release();
        await Until(() => Task.FromResult(coordinator.InFlightCount == 0));
        Assert.Equal("refresh-2", (await store.GetAsync(session.SessionId))?.RefreshToken);

        Assert.Equal("access-2", (await coordinator.EnsureFreshAsync(session))?.AccessToken);
        Assert.Equal(["refresh-1"], tokens.Presented);
    }

    [Fact]
    public async Task ALateAnswerTheStoreWillNotTake_IsHeld()
    {
        var store = new Store();
        var tokens = new Tokens { Hold = true };
        var coordinator = Impatient(store, tokens);
        var session = await SeedAsync(store);

        await coordinator.EnsureFreshAsync(session).WaitAsync(Patience);
        store.Broken = true;
        tokens.Release();
        await Until(() => Task.FromResult(coordinator.InFlightCount == 0));
        Assert.Equal(1, coordinator.HeldCount);
        store.Broken = false;

        Assert.Equal("access-2", (await coordinator.EnsureFreshAsync(session))?.AccessToken);
        Assert.Equal("refresh-2", (await store.GetAsync(session.SessionId))?.RefreshToken);
        Assert.Equal(["refresh-1"], tokens.Presented);
    }

    [Fact]
    public async Task SigningOutWhileALateAnswerIsAwaited_RevokesIt()
    {
        var store = new Store();
        var tokens = new Tokens { Hold = true };
        var coordinator = Impatient(store, tokens);
        var session = await SeedAsync(store);

        await coordinator.EnsureFreshAsync(session).WaitAsync(Patience);
        await coordinator.EndSessionAsync(session, Tenant);
        Assert.Null(await coordinator.EnsureFreshAsync(session).WaitAsync(Patience)); // not the session as it was
        tokens.Release();
        await Until(() => Task.FromResult(tokens.Revoked.Count == 2));

        Assert.Equal(["refresh-1", "refresh-2"], tokens.Revoked);
        Assert.Null(await store.GetAsync(session.SessionId));
    }

    [Fact]
    public async Task ARedemptionIsAbandonedAtItsOwnLimit()
    {
        var store = new Store();
        var tokens = new Tokens { Hold = true };
        var coordinator = new BffRefreshCoordinator(
            tokens, store, new Resolver(Tenant), Settings(), NullLogger<BffRefreshCoordinator>.Instance)
        {
            CallerWait = TimeSpan.FromMilliseconds(200),
            RedemptionTimeout = TimeSpan.FromSeconds(2),
        };
        var session = await SeedAsync(store);

        await coordinator.EnsureFreshAsync(session).WaitAsync(Patience);
        Assert.False(tokens.GivenToken.IsCancellationRequested);
        await Until(() => Task.FromResult(tokens.GivenToken.IsCancellationRequested));
    }

    [Fact]
    public async Task TheLeaseIsRenewedWhileTheRedemptionIsOut_AndNotAfter()
    {
        var store = new Store();
        var leases = new ExpiringLeases();
        leases.StopClock(); // a lease runs out only as this test moves the clock, however late a renewal is
        var tokens = new Tokens { Hold = true };
        var ttl = TimeSpan.FromMilliseconds(300);
        var replicaA = Impatient(store, tokens, leases, ttl);
        var replicaB = Impatient(store, tokens, leases, ttl);
        var session = await SeedAsync(store);

        await replicaA.EnsureFreshAsync(session).WaitAsync(Patience);
        for (var step = 0; step < 4; step++) // well past the lease as first taken
        {
            var granted = leases.Grants;
            await Until(() => Task.FromResult(leases.Grants > granted));
            leases.Advance(ttl * 2 / 3);
        }
        Assert.Equal("access-1", (await replicaB.EnsureFreshAsync(session).WaitAsync(Patience))?.AccessToken);
        Assert.Equal(["refresh-1"], tokens.Presented);

        tokens.Release();
        await Until(() => Task.FromResult(!leases.IsHeld));
        var asked = leases.Calls;
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Equal(asked, leases.Calls);
        Assert.Equal("refresh-2", (await store.GetAsync(session.SessionId))?.RefreshToken);
    }

    // On the real clock, to notice a renewal that is due too late. The lease is long, so that only a renewal later
    // than the lease itself fails this, and not one a busy machine runs a few seconds behind.
    [Fact]
    public async Task TheLeaseIsRenewedBeforeItRunsOut()
    {
        var store = new Store();
        var leases = new ExpiringLeases();
        var tokens = new Tokens { Hold = true };
        var replica = Impatient(store, tokens, leases, TimeSpan.FromSeconds(9)); // renewed every 3
        var session = await SeedAsync(store);

        await replica.EnsureFreshAsync(session).WaitAsync(Patience);
        for (var renewal = 0; renewal < 2; renewal++)
        {
            var granted = leases.Grants;
            await Until(() => Task.FromResult(leases.Grants > granted || !leases.IsHeld));
            Assert.True(leases.IsHeld && leases.Lapses == 0, "the lease ran out before it was renewed");
        }

        tokens.Release();
        await Until(() => Task.FromResult(!leases.IsHeld));
    }

    [Fact]
    public async Task ALeaseThatCannotBeRenewed_DoesNotCostTheRedemption()
    {
        var store = new Store();
        var leases = new ExpiringLeases { RenewalFails = true };
        var tokens = new Tokens { Hold = true };
        var coordinator = Impatient(store, tokens, leases, TimeSpan.FromMilliseconds(300));
        var session = await SeedAsync(store);

        await coordinator.EnsureFreshAsync(session).WaitAsync(Patience);
        await Until(() => Task.FromResult(leases.Calls >= 3));
        tokens.Release();

        await Until(async () => (await store.GetAsync(session.SessionId))?.RefreshToken == "refresh-2");
        Assert.False(tokens.GivenToken.IsCancellationRequested);
    }

    [Fact]
    public async Task TheHttpClientsShorterTimeout_StaysInForce()
    {
        await using var idp = SilentIdp.Start();
        var store = new Store();
        var tenant = new BffTenantConfig { Authority = idp.Authority, ClientId = "bff", ClientSecret = "secret", Scope = ["openid"] };
        var coordinator = Coordinator(store, new AuthagonalTokenClient(new ShortFactory(), new BffOidcConfig()), tenant: tenant);
        var session = await SeedAsync(store);

        var watch = Stopwatch.StartNew();
        var result = await coordinator.EnsureFreshAsync(session).WaitAsync(Patience);

        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(8));
        Assert.Equal("access-1", result?.AccessToken);
    }

    [Fact]
    public async Task ACallerStopsWaitingAt10Seconds_WhateverTheHttpClientsOwnTimeoutAllows()
    {
        await using var idp = SilentIdp.Start();
        var store = new Store();
        var tenant = new BffTenantConfig { Authority = idp.Authority, ClientId = "bff", ClientSecret = "secret", Scope = ["openid"] };
        var coordinator = Coordinator(store, new AuthagonalTokenClient(new UnboundedFactory(), new BffOidcConfig()), tenant: tenant);
        var session = await SeedAsync(store);

        var watch = Stopwatch.StartNew();
        var result = await coordinator.EnsureFreshAsync(session).WaitAsync(TimeSpan.FromSeconds(25));

        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(20));
        Assert.Equal("access-1", result?.AccessToken); // still live, so carried on with
        Assert.NotNull(await store.GetAsync(session.SessionId));
    }

    [Fact]
    public async Task AFailedWrite_IsHeld_UsedByTheNextRequest_AndWrittenWhenTheStoreIsBack()
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        store.Broken = true;

        Assert.Equal("access-2", (await coordinator.EnsureFreshAsync(session))?.AccessToken);
        Assert.Equal(3, store.FailedWrites); // retried
        Assert.Equal(1, coordinator.HeldCount);

        // The store still holds the spent token; the request that loaded it must not present it.
        var stale = (await store.GetAsync(session.SessionId))!;
        Assert.Equal("refresh-1", stale.RefreshToken);
        Assert.Equal("access-2", (await coordinator.EnsureFreshAsync(stale))?.AccessToken);

        store.Broken = false;
        Assert.Equal("access-2", (await coordinator.EnsureFreshAsync(stale))?.AccessToken);

        Assert.Equal("refresh-2", (await store.GetAsync(session.SessionId))?.RefreshToken);
        Assert.Equal(0, coordinator.HeldCount);
        Assert.Equal(1, tokens.Presentations);
    }

    [Fact]
    public async Task AHeldResultThatHasFallenDue_IsRedeemedWithItsOwnToken()
    {
        var store = new Store();
        var tokens = new Tokens { ExpiresIn = 30 }; // inside the threshold again at once
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        store.Broken = true;
        await coordinator.EnsureFreshAsync(session);

        var second = await coordinator.EnsureFreshAsync(session);
        store.Broken = false;
        var third = await coordinator.EnsureFreshAsync(session);

        Assert.Equal("access-3", second?.AccessToken);
        Assert.Equal("access-4", third?.AccessToken);
        Assert.Equal(["refresh-1", "refresh-2", "refresh-3"], tokens.Presented);
        Assert.Equal("refresh-4", (await store.GetAsync(session.SessionId))?.RefreshToken);
    }

    [Fact]
    public async Task WhatIsHeld_IsBoundedInNumberAndInTime()
    {
        static BffRefreshCoordinator Holding(Store store, TimeSpan lifetime) => new(
            new Tokens { Spending = false }, store, new Resolver(Tenant), Settings(), NullLogger<BffRefreshCoordinator>.Instance)
        {
            MaxHeld = 2,
            HeldLifetime = lifetime,
        };

        // In number, with a lifetime that nothing outlives however slowly the machine runs these.
        var store = new Store();
        var coordinator = Holding(store, TimeSpan.FromMinutes(10));
        var sessions = new[] { await SeedAsync(store, "a"), await SeedAsync(store, "b"), await SeedAsync(store, "c") };
        store.Broken = true;
        foreach (var session in sessions)
            await coordinator.EnsureFreshAsync(session);
        Assert.Equal(2, coordinator.HeldCount);

        // In time. A machine that stalls for the whole lifetime between holding and counting shows nothing either
        // way, so that is tried again with a longer one.
        for (var lifetime = TimeSpan.FromSeconds(1); ; lifetime *= 2)
        {
            var timed = new Store();
            var holding = Holding(timed, lifetime);
            var session = await SeedAsync(timed);
            timed.Broken = true;
            await holding.EnsureFreshAsync(session);
            if (holding.HeldCount == 1)
            {
                await Until(() => Task.FromResult(holding.HeldCount == 0));
                return;
            }

            Assert.True(lifetime < TimeSpan.FromSeconds(8), "nothing was held");
        }
    }

    [Fact]
    public async Task ASessionSignedOutDuringItsLastFailingWrite_TakesNoOtherSessionsPlace()
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = new BffRefreshCoordinator(
            tokens, store, new Resolver(Tenant), Settings(), NullLogger<BffRefreshCoordinator>.Instance)
        {
            MaxHeld = 1,
        };
        var a = await SeedAsync(store, "a");
        var b = await SeedAsync(store, "b");
        b.RefreshToken = "refresh-b";
        await store.SetAsync(b);
        store.Broken = true;
        await coordinator.EnsureFreshAsync(a);
        store.Broken = false;
        store.Writing = async (attempt, _) =>
        {
            if (attempt == 3)
                await coordinator.EndSessionAsync(b, Tenant);
            throw new InvalidOperationException("store down");
        };

        Assert.Null(await coordinator.EnsureFreshAsync(b));
        store.Writing = null;

        Assert.Equal("access-2", (await coordinator.EnsureFreshAsync(a))?.AccessToken);
        Assert.Equal(["refresh-1", "refresh-b"], tokens.Presented);
    }

    [Fact]
    public async Task ASignOutWhoseHeldResultLosesItsPlaceMeanwhile_StillRevokesIt()
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = new BffRefreshCoordinator(
            tokens, store, new Resolver(Tenant), Settings(), NullLogger<BffRefreshCoordinator>.Instance)
        {
            MaxHeld = 1,
        };
        var a = await SeedAsync(store, "a");
        var b = await SeedAsync(store, "b");
        b.RefreshToken = "refresh-b";
        await store.SetAsync(b);
        store.Broken = true;
        await coordinator.EnsureFreshAsync(a); // refresh-2 is held

        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Reading = async () =>
        {
            reading.SetResult();
            await resume.Task;
        };
        var signOut = coordinator.EndSessionAsync(a, Tenant);
        await reading.Task;
        await coordinator.EnsureFreshAsync(b); // held in place of a's
        resume.SetResult();
        await signOut;

        Assert.Equal(["refresh-2"], tokens.Revoked);
        Assert.Equal(1, coordinator.HeldCount);
    }

    [Fact]
    public async Task SigningOutDuringARefresh_RevokesBothTokens_AndTheSessionStaysGone()
    {
        var store = new Store();
        var tokens = new Tokens { Hold = true };
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);

        var refresh = coordinator.EnsureFreshAsync(session);
        await tokens.Entered.Task;
        await coordinator.EndSessionAsync(session, Tenant);
        tokens.Release();

        Assert.Null(await refresh);
        Assert.Null(await store.GetAsync(session.SessionId));
        Assert.Equal(["refresh-1", "refresh-2"], tokens.Revoked);
    }

    [Fact]
    public async Task SigningOutWithAResultHeld_RevokesTheHeldToken_AndItIsNeverWritten()
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        store.Broken = true;
        await coordinator.EnsureFreshAsync(session);
        store.Broken = false;

        await coordinator.EndSessionAsync(session, Tenant);

        Assert.Equal(["refresh-2"], tokens.Revoked);
        Assert.Equal(0, coordinator.HeldCount);
        Assert.Null(await coordinator.EnsureFreshAsync(session));
        Assert.Null(await store.GetAsync(session.SessionId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SigningOutDuringTheLastFailingWrite_RevokesTheNewToken_AndReturnsNothing(bool whileHeld)
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        if (whileHeld)
        {
            store.Broken = true;
            await coordinator.EnsureFreshAsync(session);
            Assert.Equal(1, coordinator.HeldCount);
            store.Broken = false;
        }

        store.Writing = async (attempt, _) =>
        {
            if (attempt == 3)
                await coordinator.EndSessionAsync(session, Tenant);
            throw new InvalidOperationException("store down");
        };

        Assert.Null(await coordinator.EnsureFreshAsync(session));
        Assert.Contains("refresh-2", tokens.Revoked);
        Assert.Equal(0, coordinator.HeldCount);
        Assert.Null(await store.GetAsync(session.SessionId));
        Assert.Equal(["refresh-1"], tokens.Presented);
    }

    [Fact]
    public async Task AWriteReportedAsFailedButApplied_DoesNotBringASignedOutSessionBack()
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        store.Writing = async (_, write) =>
        {
            await coordinator.EndSessionAsync(session, Tenant);
            write();
            throw new InvalidOperationException("the answer was lost");
        };

        Assert.Null(await coordinator.EnsureFreshAsync(session));
        Assert.Null(await store.GetAsync(session.SessionId));
        Assert.Contains("refresh-2", tokens.Revoked);
    }

    [Fact]
    public async Task AWriteAppliedAfterASignOut_IsRemovedOnTheRetry_WhenTheStoreWouldNotTakeTheRemoval()
    {
        var store = new Store();
        var coordinator = Coordinator(store, new Tokens());
        var session = await SeedAsync(store);
        store.Writing = async (_, write) =>
        {
            await coordinator.EndSessionAsync(session, Tenant);
            write();
            store.FailingRemovals = 1;
            throw new InvalidOperationException("the answer was lost");
        };

        Assert.Null(await coordinator.EnsureFreshAsync(session));
        Assert.Null(await store.GetAsync(session.SessionId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASessionRemovedElsewhere_IsNotBroughtBack(bool whileHeld)
    {
        // As a back-channel logout does it: straight to the store, the coordinator not told.
        var store = new Store();
        var tokens = new Tokens { Hold = !whileHeld };
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);

        Task<BffSession?> refresh;
        if (whileHeld)
        {
            store.Broken = true;
            await coordinator.EnsureFreshAsync(session);
            await store.RemoveAsync(session.SessionId);
            store.Broken = false;
            refresh = coordinator.EnsureFreshAsync(session);
        }
        else
        {
            refresh = coordinator.EnsureFreshAsync(session);
            await tokens.Entered.Task;
            await store.RemoveAsync(session.SessionId);
            tokens.Release();
        }

        Assert.Null(await refresh);
        Assert.Null(await store.GetAsync(session.SessionId));
        Assert.Equal(0, coordinator.HeldCount);
    }

    [Fact]
    public async Task SigningOutOnAnotherReplica_WaitsForTheRefreshHoldingTheLease()
    {
        var store = new Store();
        var leases = new Leases();
        var tokens = new Tokens { Hold = true };
        var replicaA = Coordinator(store, tokens, leases);
        var replicaB = Coordinator(store, tokens, leases);
        var session = await SeedAsync(store);

        var refresh = replicaA.EnsureFreshAsync(session);
        await tokens.Entered.Task;
        var signOut = replicaB.EndSessionAsync(session, Tenant);
        await Task.Delay(300);
        Assert.False(signOut.IsCompleted);
        tokens.Release();
        await Task.WhenAll(refresh, signOut);

        Assert.Null(await store.GetAsync(session.SessionId));
        Assert.Equal(["refresh-2"], tokens.Revoked);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SigningOutWhileARefreshWithAResultHeldHasTheLock_RevokesTheHeldToken(bool lockStore, bool duringTheWrite)
    {
        var locking = new LockingStore();
        var store = locking.Inner;
        var tokens = new Tokens();
        var coordinator = lockStore
            ? new BffRefreshCoordinator(
                tokens, locking, new Resolver(Tenant), Settings(), NullLogger<BffRefreshCoordinator>.Instance)
            : Coordinator(store, tokens, new Leases());
        var session = await SeedAsync(store);
        store.Broken = true;
        await coordinator.EnsureFreshAsync(session); // refresh-2 is held
        store.Broken = false;

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Pause()
        {
            reached.SetResult();
            await resume.Task;
        }

        if (duringTheWrite)
            store.Writing = async (_, write) =>
            {
                await Pause();
                write();
            };
        else
            store.Reading = Pause;

        var refresh = coordinator.EnsureFreshAsync(session);
        await reached.Task;
        var signOut = coordinator.EndSessionAsync(session, Tenant);
        Assert.False(signOut.IsCompleted); // waiting for the lock
        resume.SetResult();

        Assert.Null(await refresh);
        await signOut;
        Assert.Equal(["refresh-2"], tokens.Revoked);
        Assert.Null(await store.GetAsync(session.SessionId));
    }

    [Fact]
    public async Task ASignOutThatCannotReadTheStore_LeavesTheHeldTokenForTheNextToRevoke()
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        store.Broken = true;
        await coordinator.EnsureFreshAsync(session);
        store.Broken = false;
        store.Reading = () => throw new InvalidOperationException("store down");

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.EndSessionAsync(session, Tenant));
        await coordinator.EndSessionAsync(session, Tenant);

        Assert.Equal(["refresh-2"], tokens.Revoked);
        Assert.Null(await store.GetAsync(session.SessionId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARequestAfterAFailedSignOut_LeavesTheHeldTokenForTheNextToRevoke(bool duringTheWrite)
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        store.Broken = true;
        await coordinator.EnsureFreshAsync(session); // refresh-2 is held
        store.Broken = false;

        async Task FailingSignOut()
        {
            store.Reading = () => throw new InvalidOperationException("store down");
            await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.EndSessionAsync(session, Tenant));
        }

        if (duringTheWrite)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            store.Writing = async (_, write) =>
            {
                reached.SetResult();
                await resume.Task;
                write();
            };
            var refresh = coordinator.EnsureFreshAsync(session);
            await reached.Task;
            await FailingSignOut();
            resume.SetResult();
            Assert.Null(await refresh);
        }
        else
        {
            await FailingSignOut();
            Assert.Null(await coordinator.EnsureFreshAsync(session));
        }

        await coordinator.EndSessionAsync(session, Tenant);

        Assert.Equal(["refresh-2"], tokens.Revoked);
    }

    [Fact]
    public async Task AReadThatAnswersPastTheTimeLimit_WritesNothing_HoweverTheStoreTreatsTheToken()
    {
        var store = new Store();
        var tokens = new Tokens { ExpiresIn = 30 }; // due again as soon as it is stored
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        var writes = 0;
        store.Writing = (_, write) =>
        {
            writes++;
            write();
            return Task.CompletedTask;
        };
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The first write's read of the row: taken now, answered later, whatever its token says by then.
        tokens.Redeeming = () =>
        {
            tokens.Redeeming = null;
            store.Answering = () => late.Task;
            return Task.CompletedTask;
        };

        var first = await coordinator.EnsureFreshAsync(session);
        Assert.Equal("refresh-2", first!.RefreshToken); // tried again, and written
        Assert.Equal("refresh-3", (await coordinator.EnsureFreshAsync(first))!.RefreshToken);

        late.SetResult();
        await Task.Delay(500);

        Assert.Equal("refresh-3", (await store.GetAsync(session.SessionId))!.RefreshToken);
        Assert.Equal(2, writes);
    }

    [Fact]
    public async Task ASessionWrittenBySomeoneElseDuringTheRedemption_IsNotOverwritten()
    {
        var store = new Store();
        var tokens = new Tokens { Hold = true };
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);

        var refresh = coordinator.EnsureFreshAsync(session);
        await tokens.Entered.Task;
        var theirs = (await store.GetAsync(session.SessionId))!;
        theirs.RefreshToken = "refresh-9";
        await store.SetAsync(theirs);
        tokens.Release();

        Assert.Equal("refresh-9", (await refresh)?.RefreshToken);
        Assert.Equal("refresh-9", (await store.GetAsync(session.SessionId))!.RefreshToken);
    }

    [Fact]
    public async Task NothingIsRedeemedWhenTooLittleOfTheLeaseIsLeft()
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = new BffRefreshCoordinator(
            tokens, store, new SlowResolver(TimeSpan.FromSeconds(3)), Settings(),
            NullLogger<BffRefreshCoordinator>.Instance, new Leases());
        var session = await SeedAsync(store);
        store.ReadDelay = TimeSpan.FromSeconds(3); // each within its own limit, together past what the lease allows

        Assert.Equal("access-1", (await coordinator.EnsureFreshAsync(session))?.AccessToken);
        Assert.Empty(tokens.Presented);
    }

    [Fact]
    public async Task AResultIsNotHeldPastTheSessionsOwnExpiry()
    {
        var store = new Store();
        var coordinator = Coordinator(store, new Tokens());
        var session = await SeedAsync(store);
        session.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(2);
        await store.SetAsync(session);
        store.Broken = true;

        await coordinator.EnsureFreshAsync(session);
        Assert.Equal(1, coordinator.HeldCount);
        await Until(() => Task.FromResult(DateTimeOffset.UtcNow > session.ExpiresAt));
        Assert.Equal(0, coordinator.HeldCount);
    }

    [Fact]
    public async Task NothingIsWrittenForASessionWhileItsSignOutIsUnderWay()
    {
        var store = new Store();
        var revoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new Tokens { Hold = true, Revoking = revoked.Task };
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        var writes = 0;
        store.Writing = (_, write) =>
        {
            writes++;
            write();
            return Task.CompletedTask;
        };

        var refresh = coordinator.EnsureFreshAsync(session);
        await tokens.Entered.Task;
        var signOut = coordinator.EndSessionAsync(session, Tenant);
        await Until(() => Task.FromResult(tokens.Revoked.Count == 1));
        tokens.Release();
        // The refresh asks for its own token to be revoked once it is done with the store.
        await Until(() => Task.FromResult(tokens.Revoked.Count == 2));
        Assert.Equal(0, writes);

        revoked.SetResult();
        await signOut;
        Assert.Null(await refresh);
    }

    [Fact]
    public async Task AWriteThatLandsAfterASignOutHasFinished_IsRemoved()
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        store.Writing = async (_, write) =>
        {
            await coordinator.EndSessionAsync(session, Tenant);
            write();
        };

        Assert.Null(await coordinator.EnsureFreshAsync(session));
        Assert.Null(await store.GetAsync(session.SessionId));
        Assert.Equal(["refresh-1", "refresh-2"], tokens.Revoked);
    }

    [Fact]
    public async Task NothingIsRedeemedForASessionWhoseSignOutIsUnderWay()
    {
        var store = new Store();
        var revoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new Tokens { Revoking = revoked.Task };
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);

        var signOut = coordinator.EndSessionAsync(session, Tenant);
        await Until(() => Task.FromResult(tokens.Revoked.Count == 1));
        Assert.Null(await coordinator.EnsureFreshAsync(session));
        Assert.Empty(tokens.Presented);

        revoked.SetResult();
        await signOut;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AResultHeldForASessionTheStoreHasSinceMovedOn_IsNeitherUsedNorRevoked(bool signingOut)
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        store.Broken = true;
        await coordinator.EnsureFreshAsync(session);
        store.Broken = false;
        // Another instance has refreshed since.
        var theirs = (await store.GetAsync(session.SessionId))!;
        theirs.AccessToken = "access-9";
        theirs.RefreshToken = "refresh-9";
        theirs.AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1);
        await store.SetAsync(theirs);

        if (signingOut)
        {
            await coordinator.EndSessionAsync(session, Tenant);
            Assert.Equal(["refresh-9"], tokens.Revoked);
        }
        else
        {
            Assert.Equal("access-9", (await coordinator.EnsureFreshAsync(session))?.AccessToken);
        }
        Assert.Equal(0, coordinator.HeldCount);
    }

    [Fact]
    public async Task AHeldResultWhoseTokenTheProviderRejects_IsDroppedWithTheSession()
    {
        var store = new Store();
        var coordinator = Coordinator(store, new Tokens { ExpiresIn = 30, GoodFor = 1 });
        var session = await SeedAsync(store);
        store.Broken = true;
        await coordinator.EnsureFreshAsync(session);
        Assert.Equal(1, coordinator.HeldCount);

        Assert.Null(await coordinator.EnsureFreshAsync(session));
        Assert.Equal(0, coordinator.HeldCount);
    }

    [Fact]
    public async Task ASessionAlreadyRefreshed_IsReadAgainAndNotRedeemed()
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = Coordinator(store, tokens, new Leases());
        var loadedEarlier = await SeedAsync(store);
        var refreshedSince = (await store.GetAsync(loadedEarlier.SessionId))!;
        refreshedSince.AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1);
        refreshedSince.RefreshToken = "refresh-9";
        await store.SetAsync(refreshedSince);

        Assert.Equal("refresh-9", (await coordinator.EnsureFreshAsync(loadedEarlier))?.RefreshToken);
        Assert.Equal(0, tokens.Presentations);
    }

    [Fact]
    public async Task AnIdTokenThatCannotBeRead_DoesNotCostTheRotatedToken()
    {
        var store = new Store();
        var coordinator = new BffRefreshCoordinator(
            new Tokens(), store, new Resolver(Tenant), Settings(), NullLogger<BffRefreshCoordinator>.Instance,
            idTokens: new ThrowingReader());
        var session = await SeedAsync(store);

        Assert.Equal("access-2", (await coordinator.EnsureFreshAsync(session))?.AccessToken);
        Assert.Equal("refresh-2", (await store.GetAsync(session.SessionId))?.RefreshToken);
    }

    [Fact]
    public async Task TheStoredSession_KeepsEverythingTheRefreshDoesNotChange()
    {
        var store = new Store();
        var coordinator = Coordinator(store, new Tokens { IdToken = null });
        var session = await SeedAsync(store);
        session.TenantKey = "tenant";
        session.Sid = "sid";
        session.Claims = new Dictionary<string, string> { ["role"] = "admin" };
        await store.SetAsync(session);

        var result = (await coordinator.EnsureFreshAsync(session))!;

        string[] rotated = [nameof(BffSession.AccessToken), nameof(BffSession.RefreshToken), nameof(BffSession.AccessTokenExpiresAt)];
        foreach (var property in typeof(BffSession).GetProperties().Where(p => !rotated.Contains(p.Name)))
            Assert.Equal(property.GetValue(session), property.GetValue(result));
    }

    [Fact]
    public void TheCoordinator_DependsOnNothingScopedToARequest()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions());
        builder.Services.AddAuthagonalBff(o =>
        {
            o.Authority = "https://auth.test";
            o.ClientId = "bff";
            o.ClientSecret = "secret";
        });
        using var services = builder.Services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        Assert.NotNull(services.GetRequiredService<BffRefreshCoordinator>()); // resolved from the root
    }

    [Fact]
    public async Task ASignOutThatCannotRemoveTheSession_LeavesTheHeldTokenForTheNextToRevoke()
    {
        var store = new Store();
        var tokens = new Tokens();
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        store.Broken = true;
        await coordinator.EnsureFreshAsync(session);
        store.Broken = false;
        store.FailingRemovals = 1;
        tokens.Revoking = Task.FromException(new HttpRequestException("provider down"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.EndSessionAsync(session, Tenant));

        tokens.Revoking = Task.CompletedTask;
        tokens.Revoked.Clear();
        await coordinator.EndSessionAsync(session, Tenant);

        Assert.Equal(["refresh-2"], tokens.Revoked);
        Assert.Equal(0, coordinator.HeldCount);
    }

    [Theory]
    [InlineData("fails")]
    [InlineData("never settles")]
    public async Task ADeadSessionWhoseRemovalDoesNotGoThrough_IsStillAnsweredAsDead(string removal)
    {
        foreach (var left in new[] { 30, -1 })
        {
            var store = new Store();
            var coordinator = Coordinator(store, new Tokens { GoodFor = 0 });
            var session = await SeedAsync(store);
            session.AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(left);
            await store.SetAsync(session);
            if (removal == "fails")
                store.FailingRemovals = 1;
            else
                store.RemovalsHang = true;

            Assert.Null(await coordinator.EnsureFreshAsync(session).WaitAsync(Patience));
        }
    }

    [Fact]
    public async Task ARedemptionAfterAHeldWriteThatLandedButWasReportedAsFailed_IsStored()
    {
        var (store, tokens, coordinator, session) = await HeldWriteReportedFailedAsync();

        Assert.Equal("access-3", (await coordinator.EnsureFreshAsync(session))?.AccessToken);
        Assert.Equal("refresh-3", (await store.GetAsync(session.SessionId))?.RefreshToken);
        Assert.Equal(["refresh-1", "refresh-2"], tokens.Presented);
        Assert.Equal(0, coordinator.HeldCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AResultHeldOverAHeldWriteThatLandedButWasReportedAsFailed_IsNotLost(bool signingOut)
    {
        var (store, tokens, coordinator, session) =
            await HeldWriteReportedFailedAsync(_ => throw new InvalidOperationException("store down"));

        Assert.Equal("access-3", (await coordinator.EnsureFreshAsync(session))?.AccessToken);
        Assert.Equal("refresh-2", (await store.GetAsync(session.SessionId))?.RefreshToken);
        store.Writing = null;

        if (signingOut)
        {
            await coordinator.EndSessionAsync(session, Tenant);
            Assert.Equal(["refresh-3"], tokens.Revoked);
        }
        else
        {
            Assert.Equal("access-4", (await coordinator.EnsureFreshAsync(session))?.AccessToken);
            Assert.Equal("refresh-4", (await store.GetAsync(session.SessionId))?.RefreshToken);
            Assert.Equal(["refresh-1", "refresh-2", "refresh-3"], tokens.Presented);
        }
        Assert.Equal(0, coordinator.HeldCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterAHeldWriteReportedAsFailed_ASessionChangedDuringTheRedemption_IsLeftSo(bool removed)
    {
        var (store, tokens, coordinator, session) = await HeldWriteReportedFailedAsync();
        tokens.Redeeming = async () =>
        {
            store.Writing = null;
            if (removed)
            {
                await store.RemoveAsync(session.SessionId);
                return;
            }
            // Another instance has refreshed since.
            var theirs = (await store.GetAsync(session.SessionId))!;
            theirs.RefreshToken = "refresh-9";
            await store.SetAsync(theirs);
        };

        var result = await coordinator.EnsureFreshAsync(session);

        Assert.Equal(removed ? null : "refresh-9", result?.RefreshToken);
        Assert.Equal(removed ? null : "refresh-9", (await store.GetAsync(session.SessionId))?.RefreshToken);
        Assert.Equal(0, coordinator.HeldCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALockReleaseThatNeverCompletes_KeepsNeitherARefreshNorASignOutWaiting(bool lease)
    {
        var never = new TaskCompletionSource().Task;
        var tokens = new Tokens();
        var locking = new LockingStore { Releasing = never };
        var store = lease ? new Store() : locking.Inner;
        var coordinator = new BffRefreshCoordinator(
            tokens, lease ? store : locking, new Resolver(Tenant), Settings(), NullLogger<BffRefreshCoordinator>.Instance,
            lease ? new Leases { Releasing = never } : null);
        var session = await SeedAsync(store);

        Assert.Equal("access-2", (await coordinator.EnsureFreshAsync(session).WaitAsync(Patience))?.AccessToken);
        await coordinator.EndSessionAsync(session, Tenant).WaitAsync(Patience);
        Assert.Null(await store.GetAsync(session.SessionId));
    }

    /// <summary>A world in which refresh-2 is held, due again, and the last attempt to write it is applied but
    /// reported as failed. <paramref name="after"/> is given the writes that follow.</summary>
    private static async Task<(Store, Tokens, BffRefreshCoordinator, BffSession)> HeldWriteReportedFailedAsync(
        Action<Action>? after = null)
    {
        var store = new Store();
        var tokens = new Tokens { ExpiresIn = 30 }; // inside the threshold again at once
        var coordinator = Coordinator(store, tokens);
        var session = await SeedAsync(store);
        store.Broken = true;
        await coordinator.EnsureFreshAsync(session);
        store.Broken = false;
        var writes = 0;
        store.Writing = (_, write) =>
        {
            if (++writes > 3)
            {
                if (after is null) write();
                else after(write);
                return Task.CompletedTask;
            }
            if (writes == 3)
                write();
            throw new InvalidOperationException("store down");
        };
        return (store, tokens, coordinator, session);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHeldRefresh_IsServedWhileTheLockItCouldNotReleaseStandsInItsWay(bool lease)
    {
        var (locking, leases, tokens, coordinator, stale) = await HeldBehindALockAsync(lease);
        var store = locking.Inner;

        var watch = Stopwatch.StartNew();
        Assert.Equal("access-2", (await coordinator.EnsureFreshAsync(stale))!.AccessToken);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"waited {watch.Elapsed} for its own lock");
        Assert.Equal(["refresh-1"], tokens.Presented);
        Assert.Equal("refresh-1", (await store.GetAsync(stale.SessionId))!.RefreshToken); // nothing written without the lock

        if (leases is null) locking.Expire(); else leases.Expire();
        Assert.Equal("access-2", (await coordinator.EnsureFreshAsync(stale))!.AccessToken);
        Assert.Equal("refresh-2", (await store.GetAsync(stale.SessionId))!.RefreshToken);
        Assert.Equal(["refresh-1"], tokens.Presented);
    }

    [Fact]
    public async Task AHeldRefresh_IsNotServedOverOneAnotherInstanceHasStoredSince()
    {
        var (locking, _, tokens, coordinator, stale) = await HeldBehindALockAsync(lease: true);
        var store = locking.Inner;
        var theirs = (await store.GetAsync(stale.SessionId))!;
        theirs.RefreshToken = "refresh-9";
        await store.SetAsync(theirs);

        await Assert.ThrowsAsync<BffRefreshUnavailableException>(() => coordinator.EnsureFreshAsync(stale));

        Assert.Equal(0, coordinator.HeldCount);
        Assert.Equal(["refresh-1"], tokens.Presented);
        Assert.Equal("refresh-9", (await store.GetAsync(stale.SessionId))!.RefreshToken);
    }

    /// <summary>A refresh whose write failed and whose lock was not released, over a session whose access token has
    /// expired. The store works again.</summary>
    private static async Task<(LockingStore Locking, Leases? Leases, Tokens Tokens, BffRefreshCoordinator Coordinator, BffSession Stale)>
        HeldBehindALockAsync(bool lease)
    {
        var locking = new LockingStore { ReleaseFails = true };
        var leases = lease ? new Leases { ReleaseFails = true } : null;
        var store = locking.Inner;
        var tokens = new Tokens();
        var coordinator = new BffRefreshCoordinator(
            tokens, lease ? store : locking, new Resolver(Tenant), Settings(), NullLogger<BffRefreshCoordinator>.Instance, leases);
        var session = await SeedAsync(store);
        session.AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await store.SetAsync(session);
        store.Broken = true;
        Assert.Equal("access-2", (await coordinator.EnsureFreshAsync(session))!.AccessToken);
        store.Broken = false;
        return (locking, leases, tokens, coordinator, session);
    }

    [Theory]
    [InlineData(true, "a refresh")]
    [InlineData(false, "a refresh")]
    [InlineData(true, "a sign-out")]
    [InlineData(false, "a sign-out")]
    public async Task ALockTakenByARequestThatHadBeenGivenUpOn_IsReleased(bool lease, string asking)
    {
        var late = new Late();
        var locking = new LockingStore { Acquiring = lease ? null : late.WaitAsync };
        var leases = lease ? new Leases { Acquiring = late.WaitAsync } : null;
        var coordinator = new BffRefreshCoordinator(
            new Tokens(), lease ? locking.Inner : locking, new Resolver(Tenant), Settings(),
            NullLogger<BffRefreshCoordinator>.Instance, leases);
        var session = await SeedAsync(locking.Inner);

        if (asking == "a refresh")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.EnsureFreshAsync(session));
        else
            await coordinator.EndSessionAsync(session, Tenant);
        late.Answer();

        await Until(() => Task.FromResult(
            leases is null ? locking.Releases == 1 && locking.Free : leases.Releases == 1 && leases.Free));
    }

    [Fact]
    public async Task ALockStoresLateAnswerFromLongerAgoThanTheLockLasts_ReleasesNothing()
    {
        var late = new Late();
        var locking = new LockingStore { Acquiring = late.WaitAsync };
        var coordinator = new BffRefreshCoordinator(
            new Tokens(), locking, new Resolver(Tenant), Settings(), NullLogger<BffRefreshCoordinator>.Instance)
        {
            LockStoreTtl = TimeSpan.FromSeconds(1),
        };
        var session = await SeedAsync(locking.Inner);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.EnsureFreshAsync(session));
        late.Answer();
        await Until(() => Task.FromResult(!locking.Free));
        await Task.Delay(200);

        Assert.Equal(0, locking.Releases); // whoever holds it by now is not this refresh
    }

    [Fact]
    public async Task ARenewalAnsweredAfterTheRefreshHasEnded_DoesNotLeaveTheLeaseTaken()
    {
        var store = new Store();
        var tokens = new Tokens { Hold = true };
        var leases = new Leases();
        var coordinator = Impatient(store, tokens, leases, TimeSpan.FromMilliseconds(900));
        var refresh = coordinator.EnsureFreshAsync(await SeedAsync(store));
        await tokens.Entered.Task;
        var late = new Late();
        leases.Acquiring = late.WaitAsync; // the next renewal
        await late.Asked.WaitAsync(Patience);
        await Task.Delay(TimeSpan.FromSeconds(5.5)); // past the 5 seconds a renewal is given

        tokens.Release();
        await refresh;
        await Until(() => Task.FromResult(coordinator.InFlightCount == 0 && leases.Free));
        var releases = leases.Releases;
        late.Answer();

        await Until(() => Task.FromResult(leases.Releases == releases + 1 && leases.Free));
    }

    private static BffTenantConfig Tenant { get; } =
        new() { Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret", Scope = ["openid", "offline_access"] };

    private static IOptions<AuthagonalBffOptions> Settings() => Options.Create(new AuthagonalBffOptions
    {
        Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret", RefreshThresholdSeconds = 60,
    });

    private static BffRefreshCoordinator Coordinator(Store store, ITokenClient tokens, ILeaseProvider? leases = null, BffTenantConfig? tenant = null) =>
        new(tokens, store, new Resolver(tenant ?? Tenant), Settings(), NullLogger<BffRefreshCoordinator>.Instance, leases);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    /// <summary>One whose callers stop waiting almost at once.</summary>
    private static BffRefreshCoordinator Impatient(Store store, ITokenClient tokens, ILeaseProvider? leases = null, TimeSpan? leaseTtl = null) =>
        new(tokens, store, new Resolver(Tenant), Settings(), NullLogger<BffRefreshCoordinator>.Instance, leases)
        {
            CallerWait = TimeSpan.FromMilliseconds(200),
            LeaseTtl = leaseTtl ?? TimeSpan.FromSeconds(30),
        };

    private static async Task Until(Func<Task<bool>> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(watch.Elapsed < Patience, "condition not met in time");
            await Task.Delay(20);
        }
    }

    private static async Task<BffSession> SeedAsync(Store store, string id = "session-1")
    {
        var s = new BffSession
        {
            SessionId = id, Subject = "user-1", IdToken = "id-1", AccessToken = "access-1", RefreshToken = "refresh-1",
            AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(8), CreatedAt = DateTimeOffset.UtcNow,
        };
        await store.SetAsync(s);
        return s;
    }

    /// <summary>Hands out copies, as a store over a cache does. <see cref="Broken"/> fails every write.</summary>
    private sealed class Store : IBffSessionStore
    {
        private readonly ConcurrentDictionary<string, string> _s = new();
        private int _failed;
        public volatile bool Broken;
        public int FailedWrites => Volatile.Read(ref _failed);

        /// <summary>Stands in for the write: it is given the attempt's number and the real one.</summary>
        public Func<int, Action, Task>? Writing;
        private int _writes;
        public TimeSpan ReadDelay;

        /// <summary>Run by the next read, once, before it answers.</summary>
        public Func<Task>? Reading;

        /// <summary>Run by the next read, once, between taking the row and answering with it.</summary>
        public Func<Task>? Answering;

        public async Task<BffSession?> GetAsync(string id, CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref Reading, null) is { } reading)
                await reading();
            await Task.Delay(ReadDelay, ct);
            var row = _s.TryGetValue(id, out var json) ? System.Text.Json.JsonSerializer.Deserialize<BffSession>(json) : null;
            if (Interlocked.Exchange(ref Answering, null) is { } answering)
                await answering();
            return row;
        }

        public Task SetAsync(BffSession session, CancellationToken ct = default)
        {
            if (Broken)
            {
                Interlocked.Increment(ref _failed);
                throw new InvalidOperationException("store down");
            }
            var json = System.Text.Json.JsonSerializer.Serialize(session);
            void Write() => _s[session.SessionId] = json;
            if (Writing is { } writing)
                return writing(++_writes, Write);
            Write();
            return Task.CompletedTask;
        }

        public int FailingRemovals;
        public bool RemovalsHang;

        public Task RemoveAsync(string id, CancellationToken ct = default)
        {
            if (RemovalsHang)
                return new TaskCompletionSource().Task;
            if (FailingRemovals > 0)
            {
                FailingRemovals--;
                throw new InvalidOperationException("store down");
            }
            _s.TryRemove(id, out _);
            return Task.CompletedTask;
        }

        public Task<int> RemoveBySidAsync(string sid, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> RemoveBySubjectAsync(string subject, string? tenantKey = null, CancellationToken ct = default) => Task.FromResult(0);
    }

    /// <summary>Strict rotation: refresh-N is good once.</summary>
    private sealed class Tokens : ITokenClient
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _issued = 1;

        public bool Hold { get; init; }
        public bool Spending { get; init; } = true;
        public int ExpiresIn { get; init; } = 3600;
        public string? IdToken { get; init; } = "id-2";
        public int GoodFor { get; init; } = int.MaxValue;
        public Task Revoking { get; set; } = Task.CompletedTask;
        public Func<Task>? Redeeming { get; set; }
        public ConcurrentQueue<string> Presented { get; } = new();
        public ConcurrentQueue<string> Revoked { get; } = new();
        public int Presentations => Presented.Count;
        public CancellationToken GivenToken { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => _gate.TrySetResult();

        public async Task<TokenResult> RefreshAsync(BffTenantConfig tenant, string refreshToken, CancellationToken ct = default)
        {
            var spent = Spending && Presented.Contains(refreshToken);
            Presented.Enqueue(refreshToken);
            GivenToken = ct;
            Entered.TrySetResult();
            if (Hold) await _gate.Task;
            if (Redeeming is { } redeeming) await redeeming();
            if (spent || Presented.Count > GoodFor) throw new BffTokenException("replayed", 400, "invalid_grant");

            var n = Interlocked.Increment(ref _issued);
            return new TokenResult($"access-{n}", $"refresh-{n}", IdToken, ExpiresIn);
        }

        public Task RevokeAsync(BffTenantConfig t, string refreshToken, CancellationToken ct = default)
        {
            Revoked.Enqueue(refreshToken);
            return Revoking;
        }

        public Task<TokenResult> ExchangeCodeAsync(BffTenantConfig t, string c, string r, string v, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TokenResult> ExchangeTokenAsync(BffTenantConfig t, string s, IReadOnlyDictionary<string, string>? e = null, string? scope = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>A request that is answered only when <see cref="Answer"/> is called.</summary>
    private sealed class Late
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Asked => _asked.Task;
        public void Answer() => _answer.TrySetResult();

        public Task WaitAsync()
        {
            _asked.TrySetResult();
            return _answer.Task;
        }
    }

    private sealed class Leases : ILeaseProvider
    {
        private readonly ConcurrentDictionary<string, string> _held = new();
        private int _releases;
        public Task? Releasing { get; init; }
        public bool ReleaseFails { get; init; }
        public int Releases => Volatile.Read(ref _releases);
        public bool Free => _held.IsEmpty;
        public void Expire() => _held.Clear();

        /// <summary>Run by the next request for a lease, once, before it is applied.</summary>
        public Func<Task>? Acquiring;

        public async Task<bool> TryAcquireOrRenewAsync(string resource, string nodeId, TimeSpan ttl, CancellationToken ct = default)
        {
            if (Interlocked.Exchange(ref Acquiring, null) is { } acquiring)
                await acquiring();
            return _held.GetOrAdd(resource, nodeId) == nodeId;
        }

        public Task ReleaseAsync(string resource, string nodeId, CancellationToken ct = default)
        {
            if (ReleaseFails) // as a provider that swallows its errors does
                return Task.CompletedTask;
            _held.TryRemove(new KeyValuePair<string, string>(resource, nodeId));
            Interlocked.Increment(ref _releases);
            return Releasing ?? Task.CompletedTask;
        }
    }

    private sealed class ExpiringLeases : ILeaseProvider
    {
        private readonly object _l = new();
        private (string Node, DateTimeOffset Until)? _held;
        private DateTimeOffset? _stopped;
        private int _calls;
        private int _grants;
        private int _lapses;
        public bool RenewalFails { get; init; }
        public int Calls => Volatile.Read(ref _calls);
        public int Grants => Volatile.Read(ref _grants);
        /// <summary>Requests from the holder that came after its lease had run out.</summary>
        public int Lapses => Volatile.Read(ref _lapses);
        public bool IsHeld { get { lock (_l) return _held is { } h && h.Until > Now; } }
        private DateTimeOffset Now => _stopped ?? DateTimeOffset.UtcNow;
        public void StopClock() { lock (_l) _stopped = DateTimeOffset.UtcNow; }
        public void Advance(TimeSpan by) { lock (_l) _stopped += by; }

        public Task<bool> TryAcquireOrRenewAsync(string resource, string nodeId, TimeSpan ttl, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            lock (_l)
            {
                if (_held is { } h && h.Until > Now)
                {
                    if (h.Node != nodeId)
                        return Task.FromResult(false);
                    if (RenewalFails)
                        throw new InvalidOperationException("lease backend down");
                }
                else if (_held?.Node == nodeId)
                {
                    _lapses++;
                }
                _held = (nodeId, Now + ttl);
                _grants++;
                return Task.FromResult(true);
            }
        }

        public Task ReleaseAsync(string resource, string nodeId, CancellationToken ct = default)
        {
            lock (_l)
                if (_held?.Node == nodeId)
                    _held = null;
            return Task.CompletedTask;
        }
    }

    private sealed class LockingStore : IBffSessionStore, IBffRefreshLockStore
    {
        public Store Inner { get; } = new();
        public ConcurrentQueue<TimeSpan> Asked { get; } = new();
        private readonly ConcurrentDictionary<string, bool> _locked = new();

        private int _releases;
        public bool ReleaseFails { get; init; }
        public int Releases => Volatile.Read(ref _releases);
        public bool Free => _locked.IsEmpty;
        public void Expire() => _locked.Clear();

        /// <summary>Run by the next request for the lock, once, before it is applied.</summary>
        public Func<Task>? Acquiring;

        public async Task<bool> TryAcquireRefreshLockAsync(string sessionId, TimeSpan ttl, CancellationToken ct = default)
        {
            Asked.Enqueue(ttl);
            if (Interlocked.Exchange(ref Acquiring, null) is { } acquiring)
                await acquiring();
            return _locked.TryAdd(sessionId, true);
        }

        public Task? Releasing { get; init; }

        public Task ReleaseRefreshLockAsync(string sessionId, CancellationToken ct = default)
        {
            if (ReleaseFails)
                throw new InvalidOperationException("lock store down");
            _locked.TryRemove(sessionId, out _);
            Interlocked.Increment(ref _releases);
            return Releasing ?? Task.CompletedTask;
        }
        public Task<BffSession?> GetAsync(string id, CancellationToken ct = default) => Inner.GetAsync(id, ct);
        public Task SetAsync(BffSession session, CancellationToken ct = default) => Inner.SetAsync(session, ct);
        public Task RemoveAsync(string id, CancellationToken ct = default) => Inner.RemoveAsync(id, ct);
        public Task<int> RemoveBySidAsync(string sid, string? tenantKey = null, CancellationToken ct = default) => Inner.RemoveBySidAsync(sid, tenantKey, ct);
        public Task<int> RemoveBySubjectAsync(string subject, string? tenantKey = null, CancellationToken ct = default) => Inner.RemoveBySubjectAsync(subject, tenantKey, ct);
    }

    private sealed class ShortFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromSeconds(1) };
    }

    private sealed class Resolver(BffTenantConfig tenant) : IBffTenantResolver
    {
        public Task<BffTenantConfig?> ResolveAsync(string? tenantKey, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(tenant);
        public Task<BffTenantConfig?> ResolveByIssuerAsync(string issuer, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(tenant);
    }

    private sealed class SlowResolver(TimeSpan delay) : IBffTenantResolver
    {
        public async Task<BffTenantConfig?> ResolveAsync(string? tenantKey, CancellationToken ct = default)
        {
            await Task.Delay(delay, ct);
            return Tenant;
        }

        public Task<BffTenantConfig?> ResolveByIssuerAsync(string issuer, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(Tenant);
    }

    private sealed class ThrowingReader : IBffIdTokenReader
    {
        public Task<Microsoft.IdentityModel.JsonWebTokens.JsonWebToken?> TryReadAsync(BffTenantConfig tenant, string idToken, CancellationToken ct = default) =>
            throw new HttpRequestException("keys unavailable");
    }

    private sealed class UnboundedFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Loopback IdP that serves discovery and never answers the token endpoint.</summary>
    private sealed class SilentIdp : IAsyncDisposable
    {
        private readonly HttpListener _l = new();
        private readonly Task _loop;
        public string Authority { get; }

        private SilentIdp()
        {
            var port = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            port.Start();
            var p = ((IPEndPoint)port.LocalEndpoint).Port;
            port.Stop();
            Authority = $"http://127.0.0.1:{p}";
            _l.Prefixes.Add(Authority + "/");
            _l.Start();
            _loop = Task.Run(async () =>
            {
                while (_l.IsListening)
                {
                    HttpListenerContext c;
                    try { c = await _l.GetContextAsync(); } catch { return; }
                    if (!c.Request.Url!.AbsolutePath.EndsWith("/.well-known/openid-configuration"))
                        continue; // left unanswered
                    var bytes = Encoding.UTF8.GetBytes(
                        $"{{\"issuer\":\"{Authority}\",\"token_endpoint\":\"{Authority}/connect/token\"}}");
                    c.Response.ContentType = "application/json";
                    await c.Response.OutputStream.WriteAsync(bytes);
                    c.Response.Close();
                }
            });
        }

        public static SilentIdp Start() => new();

        public async ValueTask DisposeAsync()
        {
            _l.Abort();
            await _loop;
        }
    }
}
