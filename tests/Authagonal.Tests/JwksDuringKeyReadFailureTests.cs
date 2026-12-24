using System.Security.Cryptography;
using System.Text.Json;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// What the JWKS endpoint serves while the at-rest cipher cannot read a signing key this node has already
/// published: tokens signed with it must go on validating.
/// </summary>
[Collection("Azurite")]
public sealed class JwksDuringKeyReadFailureTests : IAsyncLifetime
{
    /// <summary>Refuses the stored values of the keys named in <see cref="Refuse"/>, until <see cref="Recover"/>.</summary>
    private sealed class SelectiveCipher : IFieldCipher
    {
        private volatile string[] _refused = [];

        public void Refuse(params SigningKeyInfo[] keys) => _refused = [.. keys.Select(k => k.KeyMaterialJson)];
        public void Recover() => _refused = [];

        public Task<string> ProtectAsync(string plaintext, CancellationToken ct = default) =>
            Task.FromResult("enc:" + plaintext);

        public Task<string> ResolveAsync(string stored, CancellationToken ct = default)
        {
            var plaintext = stored.StartsWith("enc:", StringComparison.Ordinal) ? stored[4..] : stored;
            return _refused.Contains(plaintext)
                ? throw new CryptographicException("The key vault is unavailable.")
                : Task.FromResult(plaintext);
        }
    }

    private readonly AzuriteFixture _azurite;
    private readonly SelectiveCipher _cipher = new();
    private TableSigningKeyStore _store = null!;
    private AuthagonalTestFactory _factory = null!;
    private HttpClient _client = null!;

    public JwksDuringKeyReadFailureTests(AzuriteFixture azurite) => _azurite = azurite;

    public async Task InitializeAsync()
    {
        var table = new TableServiceClient(_azurite.ConnectionString)
            .GetTableClient("jwksread" + Guid.NewGuid().ToString("N")[..12]);
        await table.CreateIfNotExistsAsync();
        _store = new TableSigningKeyStore(table, EnvPartitioner.Live, null, _cipher);
        _factory = new AuthagonalTestFactory
        {
            ConfigureServicesBeforeCore = services => services.AddSingleton<ISigningKeyStore>(_store),
        };
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    /// <summary>A key created <paramref name="ageDays"/> ago with the usual 90 day lifetime.</summary>
    private static SigningKeyInfo Key(int ageDays = 0, bool active = true)
    {
        var key = ProtocolSigningKeyOps.GenerateNewKey(DateTimeOffset.UtcNow.AddDays(-ageDays), 90);
        key.IsActive = active;
        return key;
    }

    private async Task StartAsync(params SigningKeyInfo[] keys)
    {
        foreach (var key in keys)
            await _store.StoreAsync(key);
        _client = _factory.CreateClient();
    }

    private ProtocolKeyManager Manager => _factory.Services.GetRequiredService<ProtocolKeyManager>();

    private Task RefreshAsync() => Manager.ForceRefreshAsync();

    /// <summary>kid to public point, as served.</summary>
    private async Task<Dictionary<string, string>> ServedAsync()
    {
        using var document = JsonDocument.Parse(
            await _client.GetStringAsync("/.well-known/openid-configuration/jwks"));
        return document.RootElement.GetProperty("keys").EnumerateArray().ToDictionary(
            k => k.GetProperty("kid").GetString()!,
            k => k.GetProperty("x").GetString() + "." + k.GetProperty("y").GetString());
    }

    [Fact]
    public async Task RetiredAndSuccessorKeysThatStopBeingReadable_StayPublished()
    {
        var active = Key();
        var retired = Key(ageDays: 30, active: false);
        var expiredInRetention = Key(ageDays: 90, active: false);
        expiredInRetention.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-30);
        var successor = Key(active: false);
        await StartAsync(active, retired, expiredInRetention, successor);
        var before = await ServedAsync();
        Assert.Equal(4, before.Count);

        _cipher.Refuse(retired, expiredInRetention, successor);
        await RefreshAsync();
        await RefreshAsync(); // and it lasts for as long as the failure does

        Assert.Equal(before, await ServedAsync());
    }

    [Fact]
    public async Task AnActiveKeyThatStopsBeingReadable_StaysPublished_AndDoesNotSign()
    {
        var older = Key(ageDays: 1);
        var newer = Key();
        await StartAsync(older, newer);
        var before = await ServedAsync();
        var signing = Manager.GetSigningCredentials().Key.KeyId;
        var lost = signing == older.KeyId ? older : newer;

        _cipher.Refuse(lost);
        await RefreshAsync();

        Assert.NotEqual(lost.KeyId, Manager.GetSigningCredentials().Key.KeyId);
        Assert.Equal(before, await ServedAsync());
    }

    [Fact]
    public async Task AnUnreadableKey_LeavesTheJwksWhenItsRowIsDeletedOrPassesItsRetention()
    {
        var active = Key();
        var deleted = Key(ageDays: 30, active: false);
        var aged = Key(ageDays: 30, active: false);
        await StartAsync(active, deleted, aged);
        _cipher.Refuse(deleted, aged);
        await RefreshAsync();
        Assert.Equal(3, (await ServedAsync()).Count);

        await _store.DeleteAsync(deleted.KeyId);
        await RefreshAsync();
        Assert.Equal(new[] { active.KeyId, aged.KeyId }.Order(), (await ServedAsync()).Keys.Order());

        _cipher.Recover();
        aged.ExpiresAt = DateTimeOffset.UtcNow - SigningKeyInfo.RetentionGrace - TimeSpan.FromMinutes(1);
        await _store.StoreAsync(aged);
        _cipher.Refuse(aged);
        await RefreshAsync();
        Assert.Equal([active.KeyId], (await ServedAsync()).Keys);
    }

    [Fact]
    public async Task AKeyThisNodeNeverRead_IsNotPublishedUntilItCanBe()
    {
        var active = Key();
        var unreadable = Key(ageDays: 30, active: false);
        _cipher.Refuse(unreadable);
        await StartAsync(active, unreadable);
        Assert.Equal([active.KeyId], (await ServedAsync()).Keys);

        _cipher.Recover();
        await RefreshAsync();
        Assert.Equal(2, (await ServedAsync()).Count);
    }
}
