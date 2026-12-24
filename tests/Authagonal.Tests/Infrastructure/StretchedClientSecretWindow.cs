using Authagonal.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Authagonal.Tests.Infrastructure;

/// <summary>
/// The limiter the host registers still does the counting. Only the client-secret window is stretched, so that
/// password-hash verifications taking over a minute cannot hand a test a fresh budget. What was asked for is
/// kept for the test to assert.
/// </summary>
internal sealed class StretchedClientSecretWindow
{
    private readonly List<(int Max, TimeSpan Window)> _asked = [];

    public void Apply(IServiceCollection services)
    {
        var registered = services.Single(d => d.ServiceType == typeof(IRateLimiter));
        services.Replace(ServiceDescriptor.Singleton<IRateLimiter>(sp =>
            new Limiter((IRateLimiter)registered.ImplementationFactory!(sp), _asked)));
    }

    public void AssertAskedForThirtyAMinute()
    {
        Assert.NotEmpty(_asked);
        Assert.All(_asked, asked => Assert.Equal((30, TimeSpan.FromMinutes(1)), asked));
    }

    private sealed class Limiter(IRateLimiter inner, List<(int, TimeSpan)> asked) : IRateLimiter
    {
        public Task<bool> IsRateLimitedAsync(string key, int maxAttempts, TimeSpan window, CancellationToken ct = default)
        {
            if (!key.StartsWith("client-secret|", StringComparison.Ordinal))
                return inner.IsRateLimitedAsync(key, maxAttempts, window, ct);

            asked.Add((maxAttempts, window));
            return inner.IsRateLimitedAsync(key, maxAttempts, TimeSpan.FromDays(1), ct);
        }
    }
}
