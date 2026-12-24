using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Protocol.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// A key withdrawn from the store while a refresh cannot complete, because another row cannot be read or a write
/// fails. The node stops using it at that refresh.
/// </summary>
public sealed class SigningKeyRemovedRowTests
{
    private sealed class Store : ISigningKeyStore
    {
        private readonly InMemorySigningKeyStore _inner = new();
        public bool Down { get; set; }
        public bool FailWrites { get; set; }

        public Task<SigningKeyInfo?> GetActiveKeyAsync(CancellationToken ct = default) => Reach(_inner.GetActiveKeyAsync(ct));
        public Task<IReadOnlyList<SigningKeyInfo>> GetAllAsync(CancellationToken ct = default) => Reach(_inner.GetAllAsync(ct));
        public Task StoreAsync(SigningKeyInfo key, CancellationToken ct = default) =>
            FailWrites ? throw new IOException("the store refused the write") : Reach(_inner.StoreAsync(key, ct));
        public Task DeactivateKeyAsync(string keyId, CancellationToken ct = default) =>
            FailWrites ? throw new IOException("the store refused the write") : Reach(_inner.DeactivateKeyAsync(keyId, ct));
        public Task DeleteAsync(string keyId, CancellationToken ct = default) => Reach(_inner.DeleteAsync(keyId, ct));

        private T Reach<T>(T call) where T : Task => Down ? throw new IOException("the store is unreachable") : call;
    }

    private sealed class Monitor(AuthagonalProtocolOptions v) : IOptionsMonitor<AuthagonalProtocolOptions>
    {
        public AuthagonalProtocolOptions CurrentValue => v;
        public AuthagonalProtocolOptions Get(string? name) => v;
        public IDisposable? OnChange(Action<AuthagonalProtocolOptions, string?> listener) => null;
    }

    private static SigningKeyInfo Key(bool active = true)
    {
        var key = ProtocolSigningKeyOps.GenerateNewKey(DateTimeOffset.UtcNow, 90);
        key.IsActive = active;
        return key;
    }

    /// <summary>A key rotation retired: published, and too short-lived to count as a successor.</summary>
    private static SigningKeyInfo Retired()
    {
        var key = Key(active: false);
        key.ExpiresAt = DateTimeOffset.UtcNow.AddHours(12);
        return key;
    }

    /// <summary>A published successor: it outlives the signing key by enough to take over from it.</summary>
    private static SigningKeyInfo Next()
    {
        var key = Key(active: false);
        key.ExpiresAt = DateTimeOffset.UtcNow.AddDays(180);
        return key;
    }

    private static void MakeUnreadable(SigningKeyInfo key)
    {
        key.KeyMaterialJson = "";
        key.ReadError = new InvalidOperationException("the cipher refused the value");
    }

    private static async Task<(Store Store, ProtocolKeyManager Manager)> StartedAsync(params SigningKeyInfo[] keys)
    {
        var store = new Store();
        foreach (var key in keys)
            await store.StoreAsync(key);
        var services = new ServiceCollection().AddSingleton<ISigningKeyStore>(store).BuildServiceProvider();
        var manager = new ProtocolKeyManager(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ProtocolKeyManager>.Instance,
            new Monitor(new AuthagonalProtocolOptions()));
        await manager.StartAsync(CancellationToken.None);
        return (store, manager);
    }

    private static List<string> Kids(ProtocolKeyManager manager) => manager.GetSecurityKeys().Select(k => k.Kid).Order().ToList();

    private static List<string> Ids(params SigningKeyInfo[] keys) => keys.Select(k => k.KeyId).Order().ToList();

    [Fact]
    public async Task ARemovedSigningKey_BesideAnUnreadableKey_NoLongerSignsAndIsNotPublished()
    {
        var signer = Key();
        var retired = Retired();
        var unreadable = Retired();
        MakeUnreadable(unreadable);
        var (store, manager) = await StartedAsync(signer, retired, unreadable);
        using var _ = manager;

        await store.DeleteAsync(signer.KeyId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForceRefreshAsync());

        // What the token endpoint turns into its 503.
        Assert.Throws<SigningKeyUnavailableException>(() => SigningKeyUnavailableException.Require(manager));
        Assert.Equal(Ids(retired), Kids(manager));
    }

    [Fact]
    public async Task ARemovedSigningKey_GivesWayToThePublishedSuccessor_WhenItsPromotionCannotBeWritten()
    {
        var signer = Key();
        var successor = Next();
        var (store, manager) = await StartedAsync(signer, successor);
        using var _ = manager;
        Assert.Equal(signer.KeyId, manager.GetSigningCredentials().Key.KeyId);

        await store.DeleteAsync(signer.KeyId);
        store.FailWrites = true;

        // Twice: the node must still be signing with it after a second refresh that cannot complete.
        for (var refresh = 0; refresh < 2; refresh++)
        {
            await Assert.ThrowsAsync<IOException>(() => manager.ForceRefreshAsync());

            Assert.Equal(successor.KeyId, manager.GetSigningCredentials().Key.KeyId);
            Assert.Equal(Ids(successor), Kids(manager));
            // This store hands out the row itself; a real one would not keep what the failed promotion set.
            successor.IsActive = false;
        }
    }

    [Fact]
    public async Task ARemovedSuccessor_IsNoLongerPublished_WhileTheSigningKeyCannotBeRead()
    {
        var signer = Key();
        var successor = Next();
        var (store, manager) = await StartedAsync(signer, successor);
        using var _ = manager;

        MakeUnreadable(signer);
        await store.DeleteAsync(successor.KeyId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForceRefreshAsync());

        Assert.Equal(signer.KeyId, manager.GetSigningCredentials().Key.KeyId);
        Assert.Equal(Ids(signer), Kids(manager));
    }

    [Fact]
    public async Task ADeactivatedSigningKey_NoLongerSigns_AndStaysPublished()
    {
        var signer = Key();
        var unreadable = Retired();
        MakeUnreadable(unreadable);
        var (store, manager) = await StartedAsync(signer, unreadable);
        using var _ = manager;

        await store.DeactivateKeyAsync(signer.KeyId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForceRefreshAsync());

        Assert.Throws<SigningKeyUnavailableException>(() => SigningKeyUnavailableException.Require(manager));
        Assert.Equal(Ids(signer), Kids(manager));
    }

    /// <summary>A rotation made elsewhere, seen by a node whose cipher has since stopped answering.</summary>
    [Fact]
    public async Task ADeactivatedSigningKey_GivesWayToTheSuccessorPromotedElsewhere()
    {
        var signer = Key();
        var successor = Next();
        var (store, manager) = await StartedAsync(signer, successor);
        using var _ = manager;

        successor.IsActive = true;
        await store.DeactivateKeyAsync(signer.KeyId);
        MakeUnreadable(successor);
        MakeUnreadable(signer);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForceRefreshAsync());

        Assert.Equal(successor.KeyId, manager.GetSigningCredentials().Key.KeyId);
        Assert.Equal(Ids(signer, successor), Kids(manager));
    }

    [Fact]
    public async Task AStoreThatCannotBeListed_LeavesTheKeysAsTheyWere()
    {
        var signer = Key();
        var retired = Retired();
        var (store, manager) = await StartedAsync(signer, retired);
        using var _ = manager;

        store.Down = true;
        await Assert.ThrowsAsync<IOException>(() => manager.ForceRefreshAsync());

        Assert.Equal(signer.KeyId, manager.GetSigningCredentials().Key.KeyId);
        Assert.Equal(Ids(signer, retired), Kids(manager));
    }
}
