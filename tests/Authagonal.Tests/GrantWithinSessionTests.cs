using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>Stands for a field cipher: the data is matched as read back, not as stored.</summary>
internal sealed class WrappingCipher : IFieldCipher
{
    public Task<string> ProtectAsync(string plaintext, CancellationToken ct = default) => Task.FromResult("enc:" + plaintext);
    public Task<string> ResolveAsync(string stored, CancellationToken ct = default) =>
        Task.FromResult(stored.StartsWith("enc:", StringComparison.Ordinal) ? stored[4..] : stored);
}

/// <summary>Removing some of one session's grants, picked by what their data says, on every grant store.</summary>
internal static class GrantWithinSessionContract
{
    private const string Devices = """{"kind":"device"}""";

    private static async Task<(string Subject, string Run)> SeedAsync(IGrantStore store)
    {
        var run = Guid.NewGuid().ToString("N");
        var subject = "user-" + run;
        foreach (var (handle, type, session, data) in new[]
        {
            ("browser", PersistedGrantTypes.RefreshToken, "sid-a", "{}"),
            ("device", PersistedGrantTypes.RefreshToken, "sid-a", Devices),
            ("code", "authorization_code", "sid-a", Devices),
            ("elsewhere", PersistedGrantTypes.RefreshToken, "sid-b", Devices),
        })
        {
            await store.StoreAsync(new PersistedGrant
            {
                Key = handle + run,
                Type = type,
                SubjectId = subject,
                ClientId = "web",
                SessionId = session,
                Data = data,
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
            });
        }

        return (subject, run);
    }

    private static Task<int> RemoveDevicesAsync(IGrantStore store, string subject) =>
        store.RemoveWithinSessionAsync(subject, [PersistedGrantTypes.RefreshToken], "sid-a", g => g.Data == Devices);

    public static async Task AssertAsync(IGrantStore store)
    {
        var (subject, run) = await SeedAsync(store);

        Assert.Equal(1, await RemoveDevicesAsync(store, subject));

        Assert.Null(await store.GetAsync("device" + run));
        Assert.NotNull(await store.GetAsync("browser" + run));
        Assert.NotNull(await store.GetAsync("code" + run));
        Assert.NotNull(await store.GetAsync("elsewhere" + run));
        Assert.Equal(3, (await store.GetBySubjectAsync(subject)).Count);
        Assert.Equal(0, await RemoveDevicesAsync(store, subject));
    }

    /// <summary>A store that only has what the interface provides ends all of the session's grants of the type.</summary>
    public static async Task AssertDefaultAsync(IGrantStore store)
    {
        var (subject, run) = await SeedAsync(store);

        Assert.Equal(2, await RemoveDevicesAsync(store, subject));

        Assert.Null(await store.GetAsync("device" + run));
        Assert.Null(await store.GetAsync("browser" + run));
        Assert.NotNull(await store.GetAsync("code" + run));
        Assert.NotNull(await store.GetAsync("elsewhere" + run));
        Assert.Equal(0, await RemoveDevicesAsync(store, subject));
    }
}

public sealed class GrantWithinSessionTests
{
    /// <summary>Implements only the members the interface requires.</summary>
    private sealed class RequiredMembersOnly(IGrantStore inner) : IGrantStore
    {
        public Task StoreAsync(PersistedGrant grant, CancellationToken ct = default) => inner.StoreAsync(grant, ct);
        public Task<PersistedGrant?> GetAsync(string key, CancellationToken ct = default) => inner.GetAsync(key, ct);
        public Task ConsumeAsync(string key, CancellationToken ct = default) => inner.ConsumeAsync(key, ct);
        public Task<bool> TryConsumeAsync(string key, CancellationToken ct = default) => inner.TryConsumeAsync(key, ct);
        public Task<bool> TryMarkConsumedAsync(PersistedGrant grant, CancellationToken ct = default) => inner.TryMarkConsumedAsync(grant, ct);
        public Task<bool> TryUpdateDataIfUnconsumedAsync(PersistedGrant grant, CancellationToken ct = default) =>
            inner.TryUpdateDataIfUnconsumedAsync(grant, ct);
        public Task RemoveAsync(string key, CancellationToken ct = default) => inner.RemoveAsync(key, ct);
        public Task RemoveAllBySubjectAsync(string subjectId, CancellationToken ct = default) => inner.RemoveAllBySubjectAsync(subjectId, ct);
        public Task RemoveAllBySubjectAndClientAsync(string subjectId, string clientId, CancellationToken ct = default) =>
            inner.RemoveAllBySubjectAndClientAsync(subjectId, clientId, ct);
        public Task RemoveBySubjectAsync(string subjectId, IReadOnlyCollection<string> types, string? clientId = null, CancellationToken ct = default) =>
            inner.RemoveBySubjectAsync(subjectId, types, clientId, ct);
        public Task<int> RemoveBySessionAsync(string subjectId, IReadOnlyCollection<string> types, string sessionId, bool invert = false, CancellationToken ct = default) =>
            inner.RemoveBySessionAsync(subjectId, types, sessionId, invert, ct);
        public Task<IReadOnlyList<PersistedGrant>> GetBySubjectAsync(string subjectId, CancellationToken ct = default) => inner.GetBySubjectAsync(subjectId, ct);
        public Task RemoveExpiredAsync(DateTimeOffset cutoff, CancellationToken ct = default) => inner.RemoveExpiredAsync(cutoff, ct);
    }

    [Fact]
    public Task InMemory() => GrantWithinSessionContract.AssertAsync(new InMemoryGrantStore());

    [Fact]
    public Task AStoreWithOnlyTheRequiredMembers() =>
        GrantWithinSessionContract.AssertDefaultAsync(new RequiredMembersOnly(new InMemoryGrantStore()));

    [Fact]
    public async Task Sqlite()
    {
        await using var source = SqlTestSource.Sqlite();
        var t = await source.EnsureTablesAsync(["Grants", "GrantsBySubject", "GrantsByExpiry"]);
        await GrantWithinSessionContract.AssertAsync(new SqlGrantStore(
            t["Grants"], t["GrantsBySubject"], t["GrantsByExpiry"], EnvPartitioner.Live,
            NullLogger<SqlGrantStore>.Instance, fieldCipher: new WrappingCipher()));
    }
}

[Collection("Azurite")]
public sealed class AzureGrantWithinSessionTests(AzuriteFixture azurite)
{
    [Fact]
    public async Task AzureTables()
    {
        var service = new TableServiceClient(azurite.ConnectionString);
        var prefix = "gws" + Guid.NewGuid().ToString("N")[..12];
        async Task<TableClient> T(string name)
        {
            var table = service.GetTableClient(prefix + name);
            await table.CreateIfNotExistsAsync();
            return table;
        }

        await GrantWithinSessionContract.AssertAsync(new TableGrantStore(
            await T("Grants"), await T("BySubject"), await T("ByExpiry"), EnvPartitioner.Live,
            NullLogger<TableGrantStore>.Instance, fieldCipher: new WrappingCipher()));
    }
}

[Collection("Dynamo")]
public sealed class DynamoGrantWithinSessionTests(DynamoFixture dynamo)
{
    [Fact]
    public async Task DynamoDb()
    {
        var db = dynamo.CreateClient();
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(db, name);
            return new DynamoTable(db, name);
        }

        await GrantWithinSessionContract.AssertAsync(new DynamoGrantStore(
            await T("sgGrants"), await T("sgBySubject"), await T("sgByExpiry"), EnvPartitioner.Live,
            NullLogger<DynamoGrantStore>.Instance, fieldCipher: new WrappingCipher()));
    }
}
