using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Authagonal.Bff;
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>Logout revokes the refresh token at the endpoint the discovery document advertises.</summary>
public sealed class BffLogoutRevocationTests
{
    [Fact]
    public async Task RevokeAsync_PostsTheRefreshTokenToTheAdvertisedEndpoint()
    {
        await using var idp = Idp.Start();
        var tenant = new BffTenantConfig { Authority = idp.Authority, ClientId = "bff", ClientSecret = "secret", Scope = ["openid"] };
        var tokens = new AuthagonalTokenClient(new PlainFactory(), new BffOidcConfig());

        await tokens.RevokeAsync(tenant, "refresh-1");

        Assert.Contains("token=refresh-1", Assert.Single(idp.Revocations));
    }

    [Fact]
    public async Task APlaintextRevocationEndpoint_IsDroppedAndTheRestOfTheDocumentIsUsed()
    {
        var log = new Lines();
        var oidc = new BffOidcConfig(log, new HttpClient(new Https()));

        var config = await oidc.GetAsync("https://idp.example");
        await oidc.GetAsync("https://idp.example");

        Assert.Equal("https://idp.example/token", config.TokenEndpoint);
        Assert.Null(config.RevocationEndpoint);
        var warning = Assert.Single(log.Warnings);
        Assert.Contains("revocation_endpoint", warning);
        Assert.Contains("http://idp.example/revoke", warning);
    }

    [Fact]
    public async Task NoTokenIsSentToAPlaintextRevocationEndpoint_AndRefreshStillWorks()
    {
        var sent = new Https();
        var tenant = new BffTenantConfig { Authority = "https://idp.example", ClientId = "bff", ClientSecret = "secret", Scope = ["openid"] };
        var tokens = new AuthagonalTokenClient(new HandlerFactory(sent), new BffOidcConfig(null, new HttpClient(new Https())));

        var result = await tokens.RefreshAsync(tenant, "refresh-1");
        await tokens.RevokeAsync(tenant, "refresh-2");

        Assert.Equal("access-2", result.AccessToken);
        Assert.Equal("https://idp.example/token", Assert.Single(sent.Posts));
    }

    /// <summary>An https identity provider whose document names one plaintext endpoint.</summary>
    private sealed class Https : HttpMessageHandler
    {
        public ConcurrentQueue<string> Posts { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Post)
                Posts.Enqueue(url);
            var body = url.EndsWith("/.well-known/openid-configuration")
                ? """{"issuer":"https://idp.example","token_endpoint":"https://idp.example/token","revocation_endpoint":"http://idp.example/revoke"}"""
                : """{"access_token":"access-2","refresh_token":"refresh-2","expires_in":3600}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Lines : ILogger<BffOidcConfig>
    {
        public ConcurrentQueue<string> Warnings { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Enqueue(formatter(state, exception));
        }
    }

    private sealed class PlainFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class Idp : IAsyncDisposable
    {
        private readonly HttpListener _l = new();
        private readonly Task _loop;
        public string Authority { get; }
        public ConcurrentQueue<string> Revocations { get; } = new();

        private Idp()
        {
            var port = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            port.Start();
            var p = ((IPEndPoint)port.LocalEndpoint).Port;
            port.Stop();
            Authority = $"http://127.0.0.1:{p}";
            _l.Prefixes.Add(Authority + "/");
            _l.Start();
            _loop = Task.Run(async () =>
            {
                while (_l.IsListening)
                {
                    HttpListenerContext c;
                    try { c = await _l.GetContextAsync(); } catch { return; }
                    var body = "{}";
                    if (c.Request.Url!.AbsolutePath.EndsWith("/.well-known/openid-configuration"))
                        body = $"{{\"issuer\":\"{Authority}\",\"revocation_endpoint\":\"{Authority}/revoke\"}}";
                    else if (c.Request.Url.AbsolutePath == "/revoke")
                        Revocations.Enqueue(await new StreamReader(c.Request.InputStream).ReadToEndAsync());
                    var bytes = Encoding.UTF8.GetBytes(body);
                    c.Response.ContentType = "application/json";
                    await c.Response.OutputStream.WriteAsync(bytes);
                    c.Response.Close();
                }
            });
        }

        public static Idp Start() => new();

        public async ValueTask DisposeAsync()
        {
            _l.Stop(); _l.Close();
            await _loop;
        }
    }
}
