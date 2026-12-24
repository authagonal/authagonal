using System.Net;
using System.Text.Json;
using Authagonal.Bff;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>A token exchange that could not be done is answered as retryable; only a refusal is a 403.</summary>
public sealed class BffExchangeFailureTests
{
    private static readonly string[] Paths = ["/bff/ws-ticket?project_id=1", "/bff/api/orders/1", "/bff/token?resource=https://api.example"];

    public static TheoryData<string, Exception> Unavailable()
    {
        var data = new TheoryData<string, Exception>();
        foreach (var path in Paths)
        {
            foreach (var status in new[] { 500, 503, 408, 429 })
                data.Add(path, new BffTokenException("no", status, "temporarily_unavailable"));
            data.Add(path, new BffTokenException("no access_token", 200, null));
            data.Add(path, new JsonException("not JSON"));
            data.Add(path, new HttpRequestException("connection refused"));
            data.Add(path, new TaskCanceledException("the HttpClient gave up"));
            data.Add(path, new TimeoutException());
        }
        return data;
    }

    public static TheoryData<string, Exception> Refused()
    {
        var data = new TheoryData<string, Exception>();
        foreach (var path in Paths)
        {
            data.Add(path, new BffTokenException("no", 400, "invalid_target"));
            data.Add(path, new BffTokenException("no", 401, "invalid_client"));
            data.Add(path, new BffTokenException("no", 400, "invalid_scope"));
            data.Add(path, new BffTokenException("denied"));
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Unavailable))]
    public async Task AFailureThatMayPass_Is503WithRetryAfter_AndIsNotRemembered(string path, Exception failure)
    {
        var tokens = new Exchanger { Failure = failure };
        await using var host = await Host.StartAsync(tokens);

        var response = await host.GetAsync(path);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(5), response.Headers.RetryAfter?.Delta);
        Assert.False(response.Headers.Contains("Set-Cookie"));

        tokens.Failure = null;
        await Record.ExceptionAsync(() => host.GetAsync(path)); // the proxy route has no upstream to reach here
        Assert.Equal(2, tokens.Exchanges); // asked again: nothing was cached for the failure
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task ARefusal_Is403_WithNothingToRetry(string path, Exception failure)
    {
        await using var host = await Host.StartAsync(new Exchanger { Failure = failure });

        var response = await host.GetAsync(path);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(response.Headers.RetryAfter);
    }

    [Fact]
    public async Task TheCallersOwnCancellation_Propagates()
    {
        using var request = new CancellationTokenSource();
        var exchange = Exchange(new Exchanger { OnExchange = request.Cancel });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => exchange.GetOrExchangeAsync(Session(), "access-1", new Dictionary<string, string>(), request.Token));
    }

    [Fact]
    public async Task DiscoveryThatCannotBeReached_IsNotARefusal()
    {
        var tokens = new AuthagonalTokenClient(new PlainFactory(), new BffOidcConfig());
        await using var host = await Host.StartAsync(tokens, authority: "http://127.0.0.1:1");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await host.GetAsync(Paths[0])).StatusCode);
    }

    private static BffExchangedTokens Exchange(ITokenClient tokens) => new(
        tokens, new Resolver("https://auth.test"),
        new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
        NullLogger<BffExchangedTokens>.Instance);

    private static BffSession Session() => new()
    {
        SessionId = "s1", Subject = "u", IdToken = "i", AccessToken = "access-1", RefreshToken = "refresh-1",
        AccessTokenExpiresAt = DateTimeOffset.UtcNow.AddHours(1), ExpiresAt = DateTimeOffset.UtcNow.AddHours(2),
    };

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;

        private Host(WebApplication app)
        {
            _app = app;
            _client = app.GetTestClient();
        }

        public static async Task<Host> StartAsync(ITokenClient tokens, string authority = "https://auth.test")
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(tokens);
            builder.Services.AddSingleton<IBffTenantResolver>(new Resolver(authority));
            builder.Services.AddAuthagonalBff(o =>
            {
                o.Authority = authority;
                o.ClientId = "bff";
                o.ClientSecret = "secret";
                o.WsTicketsEnabled = true;
                o.TicketExchangeParams.Add("project_id");
                o.TokenEndpointEnabled = true;
                o.TokenEndpointResources.Add("https://api.example");
                o.Upstreams.Add(new BffUpstream { Prefix = "/orders", TargetBaseUrl = "http://127.0.0.1:1" });
                o.ExchangeRoutes.Add(new BffExchangeRoute { PathPattern = "orders/{project_id}" });
            });
            var app = builder.Build();
            app.MapAuthagonalBff();
            await app.StartAsync();
            await app.Services.GetRequiredService<IBffSessionStore>().SetAsync(Session());
            return new Host(app);
        }

        public Task<HttpResponseMessage> GetAsync(string path)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("X-Authagonal-Bff", "1");
            request.Headers.Add("Cookie", "__Host-agbff=s1");
            return _client.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.DisposeAsync();
        }
    }

    private sealed class Exchanger : ITokenClient
    {
        private int _exchanges;
        public Exception? Failure;
        public Action? OnExchange { get; init; }
        public int Exchanges => Volatile.Read(ref _exchanges);

        public Task<TokenResult> ExchangeTokenAsync(BffTenantConfig tenant, string subjectToken, IReadOnlyDictionary<string, string>? extraParameters = null, string? scope = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _exchanges);
            OnExchange?.Invoke();
            ct.ThrowIfCancellationRequested();
            return Failure is null
                ? Task.FromResult(new TokenResult("exchanged", null, null, 3600))
                : Task.FromException<TokenResult>(Failure);
        }

        public Task<TokenResult> ExchangeCodeAsync(BffTenantConfig tenant, string code, string redirectUri, string codeVerifier, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TokenResult> RefreshAsync(BffTenantConfig tenant, string refreshToken, CancellationToken ct = default) => throw new NotSupportedException();
        public Task RevokeAsync(BffTenantConfig tenant, string refreshToken, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Resolver(string authority) : IBffTenantResolver
    {
        private readonly BffTenantConfig _tenant = new() { Authority = authority, ClientId = "bff", ClientSecret = "secret", Scope = ["openid"] };
        public Task<BffTenantConfig?> ResolveAsync(string? tenantKey, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(_tenant);
        public Task<BffTenantConfig?> ResolveByIssuerAsync(string issuer, CancellationToken ct = default) => Task.FromResult<BffTenantConfig?>(_tenant);
    }

    private sealed class PlainFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
