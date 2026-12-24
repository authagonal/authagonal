using System.Collections.Concurrent;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Protocol.Services;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// A node must be able to sign at every instant a usable key is in the store, including the instant the cached
/// key expires. ProtocolKeyManager reads DateTimeOffset.UtcNow directly, so "advancing time" is done by
/// back-dating the key to expire a few seconds after start and waiting past it in real time.
/// </summary>
public class ProtocolKeyManagerExpiryTests
{
    private sealed class FixedMonitor(AuthagonalProtocolOptions v) : IOptionsMonitor<AuthagonalProtocolOptions>
    {
        public AuthagonalProtocolOptions CurrentValue => v;
        public AuthagonalProtocolOptions Get(string? name) => v;
        public IDisposable? OnChange(Action<AuthagonalProtocolOptions, string?> listener) => null;
    }

    /// <summary>Counts refreshes (each reads the active key first) and fails them on demand.</summary>
    private sealed class FlakyStore : ISigningKeyStore
    {
        private readonly InMemorySigningKeyStore _inner = new();
        private int _reads;

        public volatile bool Fail;
        public volatile bool FailInactiveWrites;
        public int Reads => Volatile.Read(ref _reads);

        // Like the real stores, and unlike InMemorySigningKeyStore, an expired key stays "active" until retired.
        public async Task<SigningKeyInfo?> GetActiveKeyAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref _reads);
            return (await GetAllAsync(ct)).FirstOrDefault(k => k.IsActive);
        }

        public Task<IReadOnlyList<SigningKeyInfo>> GetAllAsync(CancellationToken ct = default)
            => Fail ? throw new IOException("key store unreachable") : _inner.GetAllAsync(ct);

        public Task StoreAsync(SigningKeyInfo key, CancellationToken ct = default) =>
            FailInactiveWrites && !key.IsActive ? throw new IOException("key store is read only") : _inner.StoreAsync(key, ct);
        public Task DeactivateKeyAsync(string keyId, CancellationToken ct = default) => _inner.DeactivateKeyAsync(keyId, ct);
        public Task DeleteAsync(string keyId, CancellationToken ct = default) => _inner.DeleteAsync(keyId, ct);
    }

    private sealed class ErrorCounter : ILogger<ProtocolKeyManager>
    {
        public ConcurrentQueue<string> Errors { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
                Errors.Enqueue(formatter(state, exception));
        }
    }

    private sealed record Node(ProtocolKeyManager Manager, FlakyStore Store, SigningKeyInfo Old, ErrorCounter Log)
        : IDisposable
    {
        public void Dispose() => Manager.Dispose();
        public string SigningKid => Manager.GetSigningCredentials().Key.KeyId!;
        public IEnumerable<string> Kids => Manager.GetSecurityKeys().Select(k => k.Kid);

        public Task PastExpiryAsync() => Task.Delay(Old.ExpiresAt - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(500));
    }

    /// <summary>Options are what the Server host builds from a default AuthOptions.</summary>
    private static AuthagonalProtocolOptions ServerDefaultProtocolOptions()
    {
        var auth = new AuthOptions();
        Assert.False(auth.KeyRotationEnabled);
        Assert.Equal(60, auth.SigningKeyCacheRefreshMinutes);
        Assert.Equal(90, auth.SigningKeyLifetimeDays);
        return new AuthagonalProtocolOptions
        {
            SigningKeyLifetimeDays = auth.SigningKeyLifetimeDays,
            SigningKeyCacheRefreshMinutes = auth.SigningKeyCacheRefreshMinutes,
            KeyRotationLeadTimeDays = auth.KeyRotationEnabled ? auth.KeyRotationLeadTimeDays : 0,
        };
    }

    private static async Task<Node> StartExpiringAsync(AuthagonalProtocolOptions? options = null)
    {
        options ??= ServerDefaultProtocolOptions();
        var store = new FlakyStore();
        var old = ProtocolSigningKeyOps.GenerateNewKey(DateTimeOffset.UtcNow, options.SigningKeyLifetimeDays);
        old.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(4);
        await store.StoreAsync(old);

        var services = new ServiceCollection().AddSingleton<ISigningKeyStore>(store).BuildServiceProvider();
        var log = new ErrorCounter();
        var manager = new ProtocolKeyManager(
            services.GetRequiredService<IServiceScopeFactory>(), log, new FixedMonitor(options));
        await manager.StartAsync(CancellationToken.None);
        return new Node(manager, store, old, log);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "timed out");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task DefaultConfig_AfterActiveKeyExpiry_BeforeNextRefresh_StillSigns()
    {
        using var node = await StartExpiringAsync();

        // Rotation is off, yet StartAsync's refresh already published a successor (inactive, full lifetime).
        var all = await node.Store.GetAllAsync();
        var successor = Assert.Single(all, k => k.KeyId != node.Old.KeyId);
        Assert.False(successor.IsActive);
        Assert.True(successor.ExpiresAt > DateTimeOffset.UtcNow.AddDays(80));

        Assert.Equal(node.Old.KeyId, node.SigningKid); // still fine before expiry

        await node.PastExpiryAsync(); // now past old.ExpiresAt; the 60 minute interval has not passed

        Assert.Equal(successor.KeyId, node.SigningKid);
        Assert.Contains(successor.KeyId, node.Kids);
    }

    [Fact]
    public async Task AtExpiry_TheNodeRefreshesByItselfAndPromotesTheSuccessor()
    {
        using var node = await StartExpiringAsync();
        var successor = (await node.Store.GetAllAsync()).Single(k => k.KeyId != node.Old.KeyId);

        await node.PastExpiryAsync();

        await UntilAsync(() => successor.IsActive);
        Assert.False(node.Old.IsActive);
        Assert.Equal(successor.KeyId, node.SigningKid);
    }

    [Fact]
    public async Task WithNoPublishedSuccessor_TheRefreshAtExpiryGeneratesAKey()
    {
        // A two day lifetime is too short to publish ahead, so nothing can be cached for the switch.
        using var node = await StartExpiringAsync(new AuthagonalProtocolOptions
        {
            SigningKeyLifetimeDays = 2,
            SigningKeyCacheRefreshMinutes = 60,
        });
        Assert.Single(await node.Store.GetAllAsync());

        await node.PastExpiryAsync();

        await UntilAsync(() => node.Manager.GetSecurityKeys().Count == 2);
        Assert.NotEqual(node.Old.KeyId, node.SigningKid);
        Assert.Contains(node.SigningKid, node.Kids);
    }

    [Fact]
    public async Task RefreshFailingAroundExpiry_KeepsSigning_AndRetriesOnABackoff()
    {
        using var node = await StartExpiringAsync();
        var successor = (await node.Store.GetAllAsync()).Single(k => k.KeyId != node.Old.KeyId);
        var kids = node.Kids.ToList();
        var readsAtStart = node.Store.Reads;
        node.Store.Fail = true;

        Assert.Equal(node.Old.KeyId, node.SigningKid);
        await node.PastExpiryAsync();
        Assert.Equal(successor.KeyId, node.SigningKid);

        // At expiry, then 1 s, 2 s and 4 s later: retried well inside the 60 minute interval, but not in a loop.
        await Task.Delay(TimeSpan.FromSeconds(8));
        var attempts = node.Store.Reads - readsAtStart;
        Assert.InRange(attempts, 3, 5);
        Assert.Equal(attempts, node.Log.Errors.Count);
        Assert.Equal(kids, node.Kids);
        Assert.Equal(successor.KeyId, node.SigningKid);

        node.Store.Fail = false;
        await UntilAsync(() => successor.IsActive);
    }

    [Fact]
    public async Task ZeroRefreshInterval_DoesNotSpin_AndStillRefreshesAtExpiry()
    {
        var options = ServerDefaultProtocolOptions();
        options.SigningKeyCacheRefreshMinutes = 0;
        using var node = await StartExpiringAsync(options);
        var readsAtStart = node.Store.Reads;

        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Equal(readsAtStart, node.Store.Reads);

        await node.PastExpiryAsync();
        await UntilAsync(() => !node.Old.IsActive);
    }

    [Fact]
    public async Task AfterStop_NoRefreshRunsAtExpiry()
    {
        using var node = await StartExpiringAsync();
        await node.Manager.StopAsync(CancellationToken.None);
        var reads = node.Store.Reads;

        await node.PastExpiryAsync();

        Assert.Equal(reads, node.Store.Reads);
    }

    /// <summary>Options that stop binding, as after a reload with one bad value.</summary>
    private sealed class BreakableMonitor(AuthagonalProtocolOptions v) : IOptionsMonitor<AuthagonalProtocolOptions>
    {
        public volatile bool Broken;
        public AuthagonalProtocolOptions CurrentValue =>
            Broken ? throw new InvalidOperationException("Failed to convert configuration value '6O'.") : v;
        public AuthagonalProtocolOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<AuthagonalProtocolOptions, string?> listener) => null;
    }

    /// <summary>Throws on the record written while the next refresh is being scheduled.</summary>
    private sealed class ThrowingLogger : ILogger<ProtocolKeyManager>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("options cannot be read", StringComparison.Ordinal))
                throw new IOException("log sink down");
        }
    }

    private static async Task<(ProtocolKeyManager Manager, FlakyStore Store, BreakableMonitor Options)> StartBreakableAsync(
        ILogger<ProtocolKeyManager> log)
    {
        var store = new FlakyStore();
        await store.StoreAsync(ProtocolSigningKeyOps.GenerateNewKey(DateTimeOffset.UtcNow, 90));
        var options = new BreakableMonitor(ServerDefaultProtocolOptions());
        var services = new ServiceCollection().AddSingleton<ISigningKeyStore>(store).BuildServiceProvider();
        var manager = new ProtocolKeyManager(services.GetRequiredService<IServiceScopeFactory>(), log, options);
        await manager.StartAsync(CancellationToken.None);
        return (manager, store, options);
    }

    [Fact]
    public async Task OptionsThatCannotBeReadForARefresh_DoNotStopLaterRefreshes()
    {
        var (manager, store, options) = await StartBreakableAsync(new ErrorCounter());
        using var _m = manager;
        options.Broken = true;
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => manager.ForceRefreshAsync());
        options.Broken = false;
        var reads = store.Reads;

        // Nothing asks: the timer is armed with the fixed delay.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
        while (store.Reads == reads)
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "no refresh followed the failed one");
            await Task.Delay(250);
        }

        await manager.ForceRefreshAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AThrowWhileSchedulingTheNextRefresh_DoesNotKeepTheLock()
    {
        var (manager, _, options) = await StartBreakableAsync(new ThrowingLogger());
        using var _m = manager;
        options.Broken = true;
        await Assert.ThrowsAnyAsync<IOException>(() => manager.ForceRefreshAsync());
        options.Broken = false;

        await manager.ForceRefreshAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ASuccessorThatCannotBeWritten_DoesNotStopTheNodeSigning()
    {
        var store = new FlakyStore { FailInactiveWrites = true };
        var options = ServerDefaultProtocolOptions();
        var key = ProtocolSigningKeyOps.GenerateNewKey(DateTimeOffset.UtcNow, options.SigningKeyLifetimeDays);
        key.ExpiresAt = DateTimeOffset.UtcNow.AddDays(1); // due for a successor
        await store.StoreAsync(key);
        var services = new ServiceCollection().AddSingleton<ISigningKeyStore>(store).BuildServiceProvider();
        var log = new ErrorCounter();
        using var manager = new ProtocolKeyManager(
            services.GetRequiredService<IServiceScopeFactory>(), log, new FixedMonitor(options));

        await manager.StartAsync(CancellationToken.None);

        Assert.Equal(key.KeyId, manager.GetSigningCredentials().Key.KeyId);
        Assert.Equal(key.KeyId, Assert.Single(manager.GetSecurityKeys()).Kid);
        Assert.Contains("successor signing key failed", Assert.Single(log.Errors));
    }
}
