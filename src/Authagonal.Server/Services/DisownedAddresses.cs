using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;

namespace Authagonal.Server.Services;

/// <summary>
/// The sign-ins whose address userinfo has said is unverified in the last hour, kept in this process's memory. A later
/// sign-in that has nothing to do but record the address asks here before it lists the organizations and calls
/// userinfo again. It only ever holds a record back: no answer that an address is verified is kept.
/// </summary>
/// <param name="time">The clock the hour is measured by; the system clock when null.</param>
internal sealed class DisownedAddresses(TimeProvider? time = null) : IDisposable
{
    /// <summary>One process may serve many tenants, whose connections are their own.</summary>
    /// <param name="Email">Lower-cased, as the callback has it.</param>
    internal readonly record struct SignIn(string TenantId, string Env, string ConnectionId, string Subject, string Email);

    // Its own cache: the shared one has no size limit, and setting one there would ask a size of every entry in it.
    // What does not fit is not kept, and its next sign-in asks again.
    private readonly MemoryCache _cache = new(new MemoryCacheOptions
    {
        SizeLimit = 10_000,
        Clock = new CacheClock(time ?? TimeProvider.System),
    });

    public void Remember(SignIn signIn) =>
        _cache.Set(signIn, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1) });

    public bool Holds(SignIn signIn) => _cache.TryGetValue(signIn, out _);

    public void Dispose() => _cache.Dispose();

    private sealed class CacheClock(TimeProvider time) : ISystemClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
}
