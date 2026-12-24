using Authagonal.Core.Models;
using Authagonal.Core.Stores;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// What <see cref="IGrantStore.TryUpdateDataIfUnconsumedAsync"/> promises of a grant the store itself returned,
/// held to every backend.
/// </summary>
public static class GrantVersionContract
{
    public static async Task AssertAsync(IGrantStore store)
    {
        var key = $"rt-{Guid.NewGuid():N}";
        var subject = $"user-{Guid.NewGuid():N}";
        await store.StoreAsync(Grant(key, subject, "stored"));
        var first = await ReadAsync(store, key);
        var second = await ReadAsync(store, key);

        first.Data = "first";
        Assert.True(await store.TryUpdateDataIfUnconsumedAsync(first));

        // Read before that write landed: refused, and neither the row nor its index is touched.
        second.Data = "stale";
        Assert.False(await store.TryUpdateDataIfUnconsumedAsync(second));
        Assert.Equal("first", (await ReadAsync(store, key)).Data);
        Assert.Equal("first", Assert.Single(await store.GetBySubjectAsync(subject)).Data);

        var current = await ReadAsync(store, key);
        current.Data = "current";
        Assert.True(await store.TryUpdateDataIfUnconsumedAsync(current));
        Assert.Equal("current", (await ReadAsync(store, key)).Data);

        // A grant the caller built carries no version, and is written whatever the row holds.
        var beforeUnversioned = await ReadAsync(store, key);
        Assert.True(await store.TryUpdateDataIfUnconsumedAsync(Grant(key, subject, "unversioned")));
        Assert.Equal("unversioned", (await ReadAsync(store, key)).Data);
        beforeUnversioned.Data = "stale";
        Assert.False(await store.TryUpdateDataIfUnconsumedAsync(beforeUnversioned));

        // The consume mark does not look at the version.
        second.Data = "consumed";
        Assert.True(await store.TryMarkConsumedAsync(second));

        var consumed = await ReadAsync(store, key);
        consumed.Data = "late";
        Assert.False(await store.TryUpdateDataIfUnconsumedAsync(consumed));
        Assert.False(await store.TryUpdateDataIfUnconsumedAsync(Grant(key, subject, "late")));
        Assert.Equal("consumed", (await ReadAsync(store, key)).Data);
    }

    private static async Task<PersistedGrant> ReadAsync(IGrantStore store, string key)
    {
        var grant = (await store.GetAsync(key))!;
        grant.Key = key; // grants read back from storage carry no key
        return grant;
    }

    private static PersistedGrant Grant(string key, string subject, string data) => new()
    {
        Key = key,
        Type = "refresh_token",
        SubjectId = subject,
        ClientId = "client-1",
        Data = data,
        CreatedAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
    };
}
