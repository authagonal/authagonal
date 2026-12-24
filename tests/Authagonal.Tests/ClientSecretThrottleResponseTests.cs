using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Authagonal.Tests;

/// <summary>
/// Over the client-secret rate limit, every endpoint that authenticates a client says "later", not
/// "wrong credentials": 429 <c>temporarily_unavailable</c> with <c>Retry-After</c>.
/// </summary>
public sealed class ClientSecretThrottleResponseTests
{
    /// <summary>Has the client-secret budget spent, and no other.</summary>
    private sealed class SpentClientSecretBudget : IRateLimiter
    {
        public Task<bool> IsRateLimitedAsync(string key, int maxAttempts, TimeSpan window, CancellationToken ct = default) =>
            Task.FromResult(key.StartsWith("client-secret|", StringComparison.Ordinal));
    }

    private static async Task AssertToldToRetryAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.TooManyRequests, $"{(int)response.StatusCode} {body}");

        var json = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.Equal("temporarily_unavailable", json.GetProperty("error").GetString());
        Assert.Equal("Too many authentication attempts", json.GetProperty("error_description").GetString());
        Assert.Equal(TimeSpan.FromSeconds(60), response.Headers.RetryAfter?.Delta);
        Assert.Empty(response.Headers.WwwAuthenticate);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private static FormUrlEncodedContent Form(string clientId, string secret) => new(new Dictionary<string, string>
    {
        ["client_id"] = clientId,
        ["client_secret"] = secret,
        ["grant_type"] = "client_credentials",
        ["token"] = "some-token",
        ["response_type"] = "code",
        ["redirect_uri"] = "https://rp.test/callback",
        ["scope"] = "openid",
    });

    [Theory]
    [InlineData("/connect/token")]
    [InlineData("/connect/par")]
    [InlineData("/connect/introspect")]
    [InlineData("/connect/revocation")]
    [InlineData("/connect/deviceauthorization")]
    public async Task ServerHost_OverTheLimit_Answers429WithRetryAfter(string path)
    {
        await using var factory = new AuthagonalTestFactory
        {
            ConfigureServicesBeforeCore = services => services.AddSingleton<IRateLimiter, SpentClientSecretBudget>(),
        };
        var client = factory.CreateClient();
        await factory.SeedTestDataAsync();

        await AssertToldToRetryAsync(await client.PostAsync(path,
            Form(AuthagonalTestFactory.AdminClientId, AuthagonalTestFactory.AdminClientSecret)));
    }

    [Theory]
    [InlineData("/connect/token")]
    [InlineData("/connect/par")]
    public async Task ProtocolOnlyHost_OverTheLimit_Answers429WithRetryAfter(string path)
    {
        await using var host = new ProtocolTestHost
        {
            ConfigureServices = services =>
                services.Replace(ServiceDescriptor.Singleton<IRateLimiter, SpentClientSecretBudget>()),
        };

        await AssertToldToRetryAsync(await host.CreateClient().PostAsync(path,
            Form(ProtocolTestHost.MachineClientId, ProtocolTestHost.MachineClientSecret)));
    }
}
