using System.Collections.Concurrent;
using System.Security.Cryptography;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Protocol.Services;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// A signing-key row the at-rest cipher cannot resolve. It must not stop the node while another key can sign,
/// and it must never be answered by generating a replacement.
/// </summary>
[Collection("Azurite")]
public sealed class SigningKeyUnreadableRowTests(AzuriteFixture azurite)
{
    private const string Poison = "POISON";

    /// <summary>Resolve throws for a value starting with <see cref="Poison"/>, as a real cipher does on a wrong
    /// key or bad MAC, and for everything while <see cref="Down"/>.</summary>
    private sealed class PoisonCipher : IFieldCipher
    {
        public bool Down { get; set; }
        public ConcurrentQueue<string> Resolved { get; } = new();

        public Task<string> ProtectAsync(string plaintext, CancellationToken ct = default)
            => Down
                ? throw new CryptographicException("The cipher is unavailable.")
                : Task.FromResult("enc:" + plaintext);

        public Task<string> ResolveAsync(string stored, CancellationToken ct = default)
        {
            Resolved.Enqueue(stored);
            if (Down || stored.StartsWith("enc:" + Poison, StringComparison.Ordinal))
                throw new CryptographicException("The computed authentication tag did not match the input authentication tag.");
            return Task.FromResult(stored.StartsWith("enc:", StringComparison.Ordinal) ? stored[4..] : stored);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((logLevel, formatter(state, exception), exception));

        public bool HasErrorNaming(string kid) =>
            Entries.Any(e => e.Level == LogLevel.Error && e.Exception is not null && e.Message.Contains(kid));
    }

    private sealed class Monitor(AuthagonalProtocolOptions v) : IOptionsMonitor<AuthagonalProtocolOptions>
    {
        public AuthagonalProtocolOptions CurrentValue => v;
        public AuthagonalProtocolOptions Get(string? name) => v;
        public IDisposable? OnChange(Action<AuthagonalProtocolOptions, string?> listener) => null;
    }

    private sealed record Node(
        TableSigningKeyStore Store, ProtocolKeyManager Manager, PoisonCipher Cipher,
        RecordingLogger<ProtocolKeyManager> Log, TableClient Table) : IDisposable
    {
        public void Dispose() => Manager.Dispose();

        public async Task<int> RowCountAsync()
        {
            var count = 0;
            await foreach (var _ in Table.QueryAsync<TableEntity>()) count++;
            return count;
        }

        public List<string> Kids() => Manager.GetSecurityKeys().Select(k => k.Kid).ToList();
    }

    private async Task<Node> NewAsync()
    {
        var table = new TableServiceClient(azurite.ConnectionString)
            .GetTableClient("unreadable" + Guid.NewGuid().ToString("N")[..12]);
        await table.CreateIfNotExistsAsync();
        var cipher = new PoisonCipher();
        var store = new TableSigningKeyStore(table, EnvPartitioner.Live, null, cipher);
        var services = new ServiceCollection().AddSingleton<ISigningKeyStore>(store).BuildServiceProvider();
        var log = new RecordingLogger<ProtocolKeyManager>();
        var manager = new ProtocolKeyManager(
            services.GetRequiredService<IServiceScopeFactory>(), log, new Monitor(new AuthagonalProtocolOptions()));
        return new Node(store, manager, cipher, log, table);
    }

    /// <summary>A key created <paramref name="ageDays"/> ago with the usual 90 day lifetime.</summary>
    private static SigningKeyInfo Key(int ageDays = 0, bool active = true, string? material = null)
    {
        var key = ProtocolSigningKeyOps.GenerateNewKey(DateTimeOffset.UtcNow.AddDays(-ageDays), 90);
        key.IsActive = active;
        key.KeyMaterialJson = material ?? key.KeyMaterialJson;
        return key;
    }

    /// <summary>A key past its expiry that is still marked active, and still within the time it is read for.</summary>
    private static SigningKeyInfo ExpiredActiveKey()
    {
        var key = Key(ageDays: 90);
        key.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        return key;
    }

    private static SigningKeyInfo ExpiredPoisonRow() => Key(ageDays: 400, active: false, material: Poison);

    private static async Task<Node> StoredAsync(Node node, params SigningKeyInfo[] keys)
    {
        foreach (var key in keys)
            await node.Store.StoreAsync(key);
        return node;
    }

    [Fact]
    public async Task StartAsync_ExpiredKeyTheCipherRefuses_IsNeverResolvedAndTheHostStarts()
    {
        var good = Key();
        var bad = ExpiredPoisonRow();
        using var node = await StoredAsync(await NewAsync(), good, bad);

        await node.Manager.StartAsync(CancellationToken.None);

        Assert.Equal(good.KeyId, node.Manager.GetSigningCredentials().Key.KeyId);
        Assert.DoesNotContain(bad.KeyId, node.Kids());
        Assert.Contains(good.KeyId, node.Kids());
        Assert.DoesNotContain("enc:" + Poison, node.Cipher.Resolved);
    }

    [Fact]
    public async Task StartAsync_ExpiredRowWithUnparseableMaterial_IsSkipped()
    {
        using var node = await StoredAsync(await NewAsync(), Key(), Key(ageDays: 400, active: false, material: "this is not json"));

        await node.Manager.StartAsync(CancellationToken.None);

        Assert.Single(node.Manager.GetSecurityKeys());
    }

    [Fact]
    public async Task Refresh_AfterAPoisonRowAppears_LeavesSigningKeyAndJwksConsistent()
    {
        var a = Key();
        using var node = await StoredAsync(await NewAsync(), a);
        await node.Manager.StartAsync(CancellationToken.None);
        Assert.Equal(a.KeyId, node.Manager.GetSigningCredentials().Key.KeyId);

        // Externally rotated: A retired, B active, and an unreadable expired row appears.
        await node.Store.DeactivateKeyAsync(a.KeyId);
        var b = Key();
        await StoredAsync(node, b, ExpiredPoisonRow());

        await node.Manager.ForceRefreshAsync();

        Assert.Equal(b.KeyId, node.Manager.GetSigningCredentials().Key.KeyId);
        Assert.Contains(b.KeyId, node.Kids()); // never sign with a kid the JWKS does not serve
    }

    [Theory]
    [InlineData(Poison)]
    [InlineData("this is not json")]
    public async Task UnreadableUnexpiredRetiredKey_BesideAReadableActiveKey_IsLoggedAndLeftOut(string material)
    {
        var good = Key();
        var bad = Key(ageDays: 10, active: false, material: material);
        using var node = await StoredAsync(await NewAsync(), good, bad);

        await node.Manager.StartAsync(CancellationToken.None);

        Assert.Equal(good.KeyId, node.Manager.GetSigningCredentials().Key.KeyId);
        Assert.Equal([good.KeyId], node.Kids());
        Assert.True(node.Log.HasErrorNaming(bad.KeyId));
    }

    [Theory]
    [InlineData(Poison)]
    [InlineData("this is not json")]
    public async Task UnreadableActiveKey_WithNoOtherActiveKey_FailsTheStartAndGeneratesNothing(string material)
    {
        var bad = Key(material: material);
        // A readable published successor does not stand in while the active key is unexpired.
        using var node = await StoredAsync(await NewAsync(), bad, Key(active: false));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => node.Manager.StartAsync(CancellationToken.None));

        Assert.Contains(bad.KeyId, failure.Message);
        Assert.NotNull(failure.InnerException);
        Assert.Equal(2, await node.RowCountAsync());
    }

    [Fact]
    public async Task UnreadableActiveKey_BesideAnotherReadableActiveKey_SignsWithThatOne()
    {
        var bad = Key(material: Poison);
        var good = Key();
        using var node = await StoredAsync(await NewAsync(), bad, good);

        await node.Manager.StartAsync(CancellationToken.None);

        Assert.Equal(good.KeyId, node.Manager.GetSigningCredentials().Key.KeyId);
        Assert.Equal([good.KeyId], node.Kids());
        Assert.True(node.Log.HasErrorNaming(bad.KeyId));
        Assert.Equal(2, await node.RowCountAsync());
    }

    [Fact]
    public async Task ExpiredActiveKey_WithOnlyAnUnreadableSuccessor_FailsAndGeneratesNothing()
    {
        var successor = Key(ageDays: 1, active: false, material: Poison);
        using var node = await StoredAsync(await NewAsync(), Key(ageDays: 91), successor);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => node.Manager.StartAsync(CancellationToken.None));

        Assert.Contains(successor.KeyId, failure.Message);
        Assert.Equal(2, await node.RowCountAsync());
    }

    [Fact]
    public async Task ExpiredActiveKey_IsReplacedByAReadableSuccessor_DespiteAnotherUnreadableKey()
    {
        var successor = Key(ageDays: 1, active: false);
        using var node = await StoredAsync(
            await NewAsync(), Key(ageDays: 91), successor, Key(ageDays: 10, active: false, material: Poison));

        await node.Manager.StartAsync(CancellationToken.None);

        Assert.Equal(successor.KeyId, node.Manager.GetSigningCredentials().Key.KeyId);
        Assert.Equal(successor.KeyId, (await node.Store.GetActiveKeyAsync())!.KeyId);
    }

    [Fact]
    public async Task ExpiredUnreadableActiveKey_WithNothingElseUnexpired_IsReplaced()
    {
        var old = Key(ageDays: 90, material: Poison);
        old.ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1); // expired, but still inside the retention that reads it
        using var node = await StoredAsync(await NewAsync(), old);

        await node.Manager.StartAsync(CancellationToken.None);

        Assert.NotEqual(old.KeyId, node.Manager.GetSigningCredentials().Key.KeyId);
        Assert.Equal(2, await node.RowCountAsync());
    }

    [Fact]
    public async Task RunningNode_WhoseRefreshFails_KeepsItsWholeSnapshot()
    {
        var key = Key();
        using var node = await StoredAsync(await NewAsync(), key);
        await node.Manager.StartAsync(CancellationToken.None);

        node.Cipher.Down = true;
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => node.Manager.ForceRefreshAsync());

        Assert.Contains(key.KeyId, failure.Message);
        Assert.Equal(key.KeyId, node.Manager.GetSigningCredentials().Key.KeyId);
        Assert.Equal([key.KeyId], node.Kids());
        Assert.Equal(1, await node.RowCountAsync());
    }

    [Fact]
    public async Task HealthCheck_IsUnhealthyWhenTheActiveKeyCannotBeRead_WithoutCarryingTheReason()
    {
        using var node = await StoredAsync(await NewAsync(), Key(material: Poison));
        var check = new TableStorageHealthCheck(node.Store, Options.Create(new CacheOptions()));

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Null(result.Exception);
    }

    [Fact]
    public async Task ARecentlyPublishedSuccessorThatCannotBeRead_IsNotReplacedAtOnce()
    {
        var store = new InMemorySigningKeyStore();
        var active = Key(ageDays: 90);
        active.ExpiresAt = DateTimeOffset.UtcNow.AddHours(12);
        var recent = Key(active: false, material: "unreadable");
        await store.StoreAsync(active);
        await store.StoreAsync(recent);

        Assert.False(await ProtocolSigningKeyOps.PublishSuccessorIfDueAsync(
            store, 90, new RecordingLogger<ProtocolKeyManager>()));
        Assert.Equal(2, (await store.GetAllAsync()).Count);

        recent.CreatedAt = DateTimeOffset.UtcNow.AddHours(-2);
        Assert.True(await ProtocolSigningKeyOps.PublishSuccessorIfDueAsync(
            store, 90, new RecordingLogger<ProtocolKeyManager>()));
    }

    [Fact]
    public async Task SqlStore_DeactivatesAnUnreadableKey_WithoutTouchingItsCiphertext()
    {
        await using var source = SqlTestSource.Sqlite();
        await source.EnsureTableAsync("SigningKeys");
        var table = new SqlTable(source, "SigningKeys");
        var cipher = new PoisonCipher();
        var store = new SqlSigningKeyStore(table, EnvPartitioner.Live, null, cipher);
        var key = Key(material: Poison);
        await store.StoreAsync(key);

        await store.DeactivateKeyAsync(key.KeyId);

        var row = await table.GetAsync(EnvPartitioner.Live.PK("signing"), key.KeyId);
        Assert.Equal("enc:" + Poison, row!.GetStr("keyMaterialJson"));
        var read = Assert.Single(await store.GetAllAsync());
        Assert.False(read.IsActive);
        Assert.IsType<CryptographicException>(read.ReadError);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.StoreAsync(read));
    }

    /// <summary>The stores hand out the first active row by key id, so the id fixes which one that is.</summary>
    private static SigningKeyInfo Named(string kid, SigningKeyInfo key)
    {
        key.KeyId = kid;
        return key;
    }

    private static Task<HealthCheckResult> ProbeAsync(Node node) =>
        new TableStorageHealthCheck(node.Store, Options.Create(new CacheOptions()))
            .CheckHealthAsync(new HealthCheckContext());

    // The store reads rows in key id order, so each of these is run with the unreadable key read first and read last.
    [Theory]
    [InlineData("a-unreadable", "b-signing")]
    [InlineData("b-unreadable", "a-signing")]
    public async Task HealthCheck_WithAnotherActiveKeyThatSigns_IsDegradedAndNamesTheUnreadableKey(
        string unreadableId, string signingId)
    {
        using var node = await StoredAsync(
            await NewAsync(), Named(unreadableId, Key(material: Poison)), Named(signingId, Key()));

        var result = await ProbeAsync(node);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains(unreadableId, result.Description);
        Assert.Null(result.Exception);
    }

    [Theory]
    [InlineData("a-unreadable", "b-expired")]
    [InlineData("b-unreadable", "a-expired")]
    public async Task HealthCheck_WithTheOtherActiveKeyExpired_IsUnhealthy(string unreadableId, string expiredId)
    {
        using var node = await StoredAsync(
            await NewAsync(), Named(unreadableId, Key(material: Poison)), Named(expiredId, ExpiredActiveKey()));

        Assert.Equal(HealthStatus.Unhealthy, (await ProbeAsync(node)).Status);
    }

    [Fact]
    public async Task HealthCheck_WithOnlyAnExpiredActiveKeyThatCannotBeRead_IsUnhealthy()
    {
        var expired = ExpiredActiveKey();
        expired.KeyMaterialJson = Poison;
        using var node = await StoredAsync(await NewAsync(), Named("a-expired", expired));

        Assert.Equal(HealthStatus.Unhealthy, (await ProbeAsync(node)).Status);
    }

    [Theory]
    [InlineData("a-expired", "b-signing")]
    [InlineData("b-expired", "a-signing")]
    public async Task HealthCheck_WithAnExpiredUnreadableKeyBesideOneThatSigns_IsHealthy(
        string expiredId, string signingId)
    {
        var expired = ExpiredActiveKey();
        expired.KeyMaterialJson = Poison;
        using var node = await StoredAsync(await NewAsync(), Named(expiredId, expired), Named(signingId, Key()));

        Assert.Equal(HealthStatus.Healthy, (await ProbeAsync(node)).Status);
    }

    [Fact]
    public async Task TheSuccessorFallsDueOnTheKeyThatSigns_NotOnTheUnreadableOne()
    {
        var signing = Key(ageDays: 90);
        signing.ExpiresAt = DateTimeOffset.UtcNow.AddHours(12);
        using var node = await StoredAsync(
            await NewAsync(), Named("a-unreadable", Key(ageDays: 30, material: Poison)), Named("b-signing", signing));

        await node.Manager.StartAsync(CancellationToken.None);

        Assert.Equal("b-signing", node.Manager.GetSigningCredentials().Key.KeyId);
        var published = Assert.Single(await node.Store.GetAllAsync(), k => !k.IsActive);
        Assert.Contains(published.KeyId, node.Kids());
    }

    /// <summary>The ids of the unreadable row and the expired one, in both orders: the store hands out the first.</summary>
    public static TheoryData<string, string> TakeOverIds => new()
    {
        { "a-unreadable", "b-expired" },
        { "b-unreadable", "a-expired" },
    };

    [Theory]
    [MemberData(nameof(TakeOverIds))]
    public async Task WhenTheKeyThatSignedExpires_ItsSuccessorTakesOver_BesideAnUnreadableActiveKey(
        string unreadableId, string expiredId)
    {
        using var node = await AwaitingTakeOverAsync(unreadableId, expiredId);

        await node.Manager.StartAsync(CancellationToken.None); // a restarted node, with nothing cached

        Assert.Equal("c-successor", node.Manager.GetSigningCredentials().Key.KeyId);
        var keys = await node.Store.GetAllAsync();
        Assert.True(keys.Single(k => k.KeyId == "c-successor").IsActive);
        Assert.False(keys.Single(k => k.KeyId == expiredId).IsActive);
        Assert.Equal(3, keys.Count);
    }

    /// <summary>Fails one write, once, or refuses every deactivation. The table store behind it hands out copies, so a
    /// write that failed leaves no trace on a key read back.</summary>
    private sealed class FailingOnce(ISigningKeyStore inner) : ISigningKeyStore
    {
        public bool FailStore { get; set; }
        public bool FailDeactivate { get; set; }
        public bool RefuseDeactivations { get; set; }

        public Task<SigningKeyInfo?> GetActiveKeyAsync(CancellationToken ct = default) => inner.GetActiveKeyAsync(ct);
        public Task<IReadOnlyList<SigningKeyInfo>> GetAllAsync(CancellationToken ct = default) => inner.GetAllAsync(ct);
        public Task DeleteAsync(string keyId, CancellationToken ct = default) => inner.DeleteAsync(keyId, ct);

        public Task StoreAsync(SigningKeyInfo key, CancellationToken ct = default)
        {
            if (!FailStore) return inner.StoreAsync(key, ct);
            FailStore = false;
            throw new IOException("the store refused the write");
        }

        public Task DeactivateKeyAsync(string keyId, CancellationToken ct = default)
        {
            if (!FailDeactivate && !RefuseDeactivations) return inner.DeactivateKeyAsync(keyId, ct);
            FailDeactivate = false;
            throw new IOException("the store refused the write");
        }
    }

    private static SigningKeyInfo Expired(string kid)
    {
        var key = Named(kid, Key(ageDays: 90));
        key.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        return key;
    }

    /// <summary>A key left from before ES256: unexpired, and never to be signed with.</summary>
    private static SigningKeyInfo Unsupported(string kid)
    {
        var key = Named(kid, Key(ageDays: 30));
        key.Algorithm = "RS256";
        return key;
    }

    /// <summary>A key that has just expired, with its successor published, beside an unreadable active key when one is
    /// named.</summary>
    private async Task<Node> AwaitingTakeOverAsync(string? unreadableId, string expiredId)
    {
        var node = await StoredAsync(
            await NewAsync(), Expired(expiredId), Named("c-successor", Key(ageDays: 1, active: false)));
        if (unreadableId is not null)
            await StoredAsync(node, Named(unreadableId, Key(ageDays: 30, material: Poison)));
        return node;
    }

    private static Task<SigningKeyInfo> EnsureAsync(ISigningKeyStore store) =>
        ProtocolSigningKeyOps.EnsureActiveKeyAsync(store, 90, new RecordingLogger<ProtocolKeyManager>());

    private static async Task<List<string>> ActiveKidsAsync(Node node) =>
        (await node.Store.GetAllAsync()).Where(k => k.IsActive).Select(k => k.KeyId).Order().ToList();

    private static List<string> Sorted(params string[] kids) => kids.Order().ToList();

    [Theory]
    [InlineData(null, "a-expired")]
    [InlineData("a-unreadable", "b-expired")]
    [InlineData("b-unreadable", "a-expired")] // the store hands out the expired row first
    public async Task APromotionWhoseStoreFails_IsTriedAgain(string? unreadableId, string expiredId)
    {
        using var node = await AwaitingTakeOverAsync(unreadableId, expiredId);
        var store = new FailingOnce(node.Store) { FailStore = true };

        await Assert.ThrowsAsync<IOException>(() => EnsureAsync(store));

        Assert.Equal("c-successor", (await EnsureAsync(store)).KeyId);
        Assert.Equal(
            unreadableId is null ? Sorted("c-successor") : Sorted(unreadableId, "c-successor"),
            await ActiveKidsAsync(node));
    }

    [Fact]
    public async Task APromotionWhoseDeactivationFails_LeavesTheSuccessorSigning()
    {
        using var node = await StoredAsync(await NewAsync(),
            Expired("a-expired"), Named("c-successor", Key(ageDays: 1, active: false)));
        var store = new FailingOnce(node.Store) { FailDeactivate = true };

        Assert.Equal("c-successor", (await EnsureAsync(store)).KeyId);
        Assert.Equal("c-successor", (await EnsureAsync(store)).KeyId);
        Assert.Equal(2, await node.RowCountAsync());
        Assert.False((await node.Store.GetAllAsync()).Single(k => k.KeyId == "a-expired").IsActive);
    }

    [Theory]
    [InlineData(null, "a-expired")]
    [InlineData("a-unreadable", "b-expired")]
    [InlineData("b-unreadable", "a-expired")]
    public async Task ATakeOverWhoseDeactivationIsAlwaysRefused_KeepsSigning(string? unreadableId, string expiredId)
    {
        using var node = await AwaitingTakeOverAsync(unreadableId, expiredId);
        var store = new FailingOnce(node.Store) { RefuseDeactivations = true };

        for (var pass = 0; pass < 3; pass++)
            Assert.Equal("c-successor", (await EnsureAsync(store)).KeyId);
    }

    [Theory]
    [MemberData(nameof(TakeOverIds))]
    public async Task ATakeOverWhoseDeactivationFailsOnce_StillSigns_AndDeactivatesAtTheNextCall(
        string unreadableId, string expiredId)
    {
        using var node = await AwaitingTakeOverAsync(unreadableId, expiredId);
        var store = new FailingOnce(node.Store) { FailDeactivate = true };

        Assert.Equal("c-successor", (await EnsureAsync(store)).KeyId);

        // What is read between the two writes.
        Assert.Equal(Sorted(unreadableId, expiredId, "c-successor"), await ActiveKidsAsync(node));
        Assert.Equal(HealthStatus.Degraded, (await ProbeAsync(node)).Status);

        Assert.Equal("c-successor", (await EnsureAsync(store)).KeyId);
        Assert.Equal(Sorted(unreadableId, "c-successor"), await ActiveKidsAsync(node));

        await node.Manager.StartAsync(CancellationToken.None); // another node

        Assert.Equal("c-successor", node.Manager.GetSigningCredentials().Key.KeyId);
        Assert.Equal(Sorted(expiredId, "c-successor"), node.Kids().Order());
    }

    /// <summary>Two active rows: an expired one and the key that signs, read in either order.</summary>
    [Theory]
    [InlineData("a-expired", "b-signing")]
    [InlineData("b-expired", "a-signing")]
    public async Task AnExpiredRowBesideTheKeyThatSigns_DoesNotStopItSigning(string expiredId, string signingId)
    {
        using var node = await StoredAsync(await NewAsync(),
            Expired(expiredId), Named(signingId, Key()), Named("c-successor", Key(ageDays: 1, active: false)));
        var store = new FailingOnce(node.Store) { FailStore = true, RefuseDeactivations = true };

        for (var pass = 0; pass < 3; pass++)
            Assert.Equal(signingId, (await EnsureAsync(store)).KeyId);

        Assert.Equal(Sorted(expiredId, signingId), await ActiveKidsAsync(node));
    }

    [Theory]
    [InlineData("a-expired", "b-successor")]
    [InlineData("b-expired", "a-successor")]
    public async Task AnExpiredKey_WithNothingUnreadable_IsReplacedByItsSuccessor_AndStaysInTheJwks(
        string expiredId, string successorId)
    {
        using var node = await StoredAsync(
            await NewAsync(), Expired(expiredId), Named(successorId, Key(ageDays: 1, active: false)));

        await node.Manager.StartAsync(CancellationToken.None);

        Assert.Equal(successorId, node.Manager.GetSigningCredentials().Key.KeyId);
        Assert.Equal(Sorted(expiredId, successorId), node.Kids().Order());
        Assert.Equal([successorId], await ActiveKidsAsync(node));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task AnActiveKeyOfAnUnsupportedAlgorithm_IsReplacedByTheSuccessor_ThroughAFailedWrite(
        bool besideAnUnreadableKey, bool failStore, bool failDeactivate)
    {
        using var node = await StoredAsync(
            await NewAsync(), Unsupported("a-legacy"), Named("c-successor", Key(ageDays: 1, active: false)));
        if (besideAnUnreadableKey)
            await StoredAsync(node, Named("b-unreadable", Key(ageDays: 30, material: Poison)));
        var store = new FailingOnce(node.Store) { FailStore = failStore, FailDeactivate = failDeactivate };

        if (failStore)
            await Assert.ThrowsAsync<IOException>(() => EnsureAsync(store));
        Assert.Equal("c-successor", (await EnsureAsync(store)).KeyId);
        Assert.Equal("c-successor", (await EnsureAsync(store)).KeyId);

        var expected = besideAnUnreadableKey ? Sorted("b-unreadable", "c-successor") : Sorted("c-successor");
        Assert.Equal(expected, await ActiveKidsAsync(node));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AKeyThatMustBeReplaced_BesideAnotherThatSigns_GivesWayToThatOne(
        bool unsupported, bool failDeactivate)
    {
        var first = unsupported ? Unsupported("a-passed-over") : Expired("a-passed-over");
        using var node = await StoredAsync(await NewAsync(),
            first,
            Named("b-unreadable", Key(ageDays: 30, material: Poison)),
            Named("c-signing", Key()),
            Named("d-successor", Key(ageDays: 1, active: false)),
            Expired("e-expired"));
        var store = new FailingOnce(node.Store) { FailDeactivate = failDeactivate };

        Assert.Equal("c-signing", (await EnsureAsync(store)).KeyId);
        Assert.Equal("c-signing", (await EnsureAsync(store)).KeyId);

        Assert.Equal(Sorted("b-unreadable", "c-signing"), await ActiveKidsAsync(node));
    }

    /// <summary>With no successor the old key is deactivated first, and the next call still mints.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AMintWhoseWriteFailsOnce_SucceedsAtTheNextCall(bool failStore, bool failDeactivate)
    {
        using var node = await StoredAsync(await NewAsync(), Expired("a-expired"));
        var store = new FailingOnce(node.Store) { FailStore = failStore, FailDeactivate = failDeactivate };

        await Assert.ThrowsAsync<IOException>(() => EnsureAsync(store));
        var minted = await EnsureAsync(store);

        Assert.NotEqual("a-expired", minted.KeyId);
        Assert.Equal([minted.KeyId], await ActiveKidsAsync(node));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithNoActiveRow_AFailedWriteIsTriedAgain(bool successorPublished)
    {
        using var node = await NewAsync();
        if (successorPublished)
            await StoredAsync(node, Named("a-successor", Key(ageDays: 1, active: false)));
        var store = new FailingOnce(node.Store) { FailStore = true };

        await Assert.ThrowsAsync<IOException>(() => EnsureAsync(store));
        var key = await EnsureAsync(store);

        Assert.Equal(successorPublished, key.KeyId == "a-successor");
        Assert.Equal([key.KeyId], await ActiveKidsAsync(node));
    }

    /// <summary>Between a take-over's two writes the expired row can be the one read first.</summary>
    [Fact]
    public async Task NoSuccessorIsPublished_ForAnExpiredRowStillMarkedActive()
    {
        using var node = await StoredAsync(await NewAsync(), Expired("a-expired"), Named("b-signing", Key()));

        Assert.False(await ProtocolSigningKeyOps.PublishSuccessorIfDueAsync(
            node.Store, 90, new RecordingLogger<ProtocolKeyManager>()));

        Assert.Equal(2, await node.RowCountAsync());
    }

    [Fact]
    public async Task TwoUnreadableSuccessors_AreNotJoinedByAThird_AndAreNamed()
    {
        var store = new InMemorySigningKeyStore();
        var active = Key(ageDays: 90);
        active.ExpiresAt = DateTimeOffset.UtcNow.AddHours(12);
        SigningKeyInfo[] unreadable =
            [Key(ageDays: 1, active: false, material: "unreadable"), Key(ageDays: 2, active: false, material: "unreadable")];
        foreach (var key in unreadable.Prepend(active))
            await store.StoreAsync(key);
        var log = new RecordingLogger<ProtocolKeyManager>();

        Assert.False(await ProtocolSigningKeyOps.PublishSuccessorIfDueAsync(store, 90, log));

        Assert.Equal(3, (await store.GetAllAsync()).Count);
        Assert.All(unreadable, key => Assert.True(log.HasErrorNaming(key.KeyId)));
    }

    /// <summary>A cipher that protects and cannot resolve, refreshed through many hours.</summary>
    [Fact]
    public async Task WithACipherThatCannotResolve_AtMostOneReplacementIsPublished()
    {
        var store = new InMemorySigningKeyStore();
        var active = Key(ageDays: 90);
        active.ExpiresAt = DateTimeOffset.UtcNow.AddHours(12);
        await store.StoreAsync(active);

        for (var hour = 0; hour < 24; hour++)
        {
            await ProtocolSigningKeyOps.PublishSuccessorIfDueAsync(store, 90, new RecordingLogger<ProtocolKeyManager>());
            foreach (var key in (await store.GetAllAsync()).Where(k => !k.IsActive))
            {
                key.ReadError = new CryptographicException("The cipher cannot resolve.");
                key.CreatedAt = key.CreatedAt.AddHours(-1.5);
            }
        }

        Assert.Equal(2, (await store.GetAllAsync()).Count(k => !k.IsActive));
    }

    [Fact]
    public async Task ThePublicBuildJwks_ThrowsForAnUnexpiredKeyThatCannotBeRead()
    {
        var store = new InMemorySigningKeyStore();
        await store.StoreAsync(Key());
        var refused = Key(active: false, material: "");
        refused.ReadError = new CryptographicException("refused");
        await store.StoreAsync(refused);

        var thrown = await Assert.ThrowsAsync<CryptographicException>(
            () => ProtocolSigningKeyOps.BuildJwksAsync(store));

        Assert.Same(refused.ReadError, thrown);
    }

    /// <summary>A store holding a readable key and one that expired <paramref name="hoursAgo"/> and cannot be read.
    /// </summary>
    private static async Task<(InMemorySigningKeyStore Store, SigningKeyInfo Good, SigningKeyInfo Refused)>
        WithAnUnreadableExpiredKeyAsync(int hoursAgo)
    {
        var store = new InMemorySigningKeyStore();
        var good = Key();
        var refused = Key(ageDays: 90, active: false, material: "");
        refused.ExpiresAt = DateTimeOffset.UtcNow.AddHours(-hoursAgo);
        refused.ReadError = new CryptographicException("refused");
        await store.StoreAsync(good);
        await store.StoreAsync(refused);
        return (store, good, refused);
    }

    [Fact]
    public async Task ThePublicBuildJwks_ThrowsForAnUnreadableKeyStillInsideItsRetention()
    {
        var (store, _, refused) = await WithAnUnreadableExpiredKeyAsync(hoursAgo: 1);

        var thrown = await Assert.ThrowsAsync<CryptographicException>(
            () => ProtocolSigningKeyOps.BuildJwksAsync(store));

        Assert.Same(refused.ReadError, thrown);
    }

    [Fact]
    public async Task ThePublicBuildJwks_LeavesOutAnUnreadableKeyPastItsRetention()
    {
        var (store, good, _) = await WithAnUnreadableExpiredKeyAsync(hoursAgo: 3);

        var jwks = await ProtocolSigningKeyOps.BuildJwksAsync(store);

        Assert.Equal(good.KeyId, Assert.Single(jwks).Kid);
    }

    [Fact]
    public async Task AKeyThatWasNotLoaded_IsNotWrittenBack()
    {
        using var node = await StoredAsync(await NewAsync(), Key(material: Poison));
        var unloaded = Assert.Single(await node.Store.GetAllAsync());
        var atRest = await MaterialAtRestAsync(node);

        await Assert.ThrowsAsync<InvalidOperationException>(() => node.Store.StoreAsync(unloaded));

        Assert.Equal(atRest, await MaterialAtRestAsync(node));
    }

    private static async Task<string?> MaterialAtRestAsync(Node node)
    {
        await foreach (var row in node.Table.QueryAsync<TableEntity>())
            return row.GetString("KeyMaterialJson");
        return null;
    }
}
