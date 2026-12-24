using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>A loopback HTTP server that can hold back parts of its answer.</summary>
internal sealed class DripServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<string, Stream, CancellationToken, Task> _respond;

    public DripServer(Func<string, Stream, CancellationToken, Task> respond)
    {
        _respond = respond;
        _listener.Start();
        _ = AcceptAsync();
    }

    public string Url(string path) => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{path}";

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = ServeAsync(client);
            }
            catch (Exception) { return; }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var path = (await reader.ReadLineAsync(_stop.Token))?.Split(' ')[1] ?? "/";
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(_stop.Token))) { }
                await _respond(path, stream, _stop.Token);
            }
            catch (Exception) { /* the caller hung up */ }
        }
    }

    public static Task WriteAsync(Stream stream, string text, CancellationToken ct) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(text), ct).AsTask();

    /// <summary>Headers at once, then the body a byte at a time.</summary>
    public static async Task DripAsync(Stream stream, TimeSpan total, CancellationToken ct)
    {
        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/xml\r\nConnection: close\r\n\r\n", ct);
        var until = Stopwatch.StartNew();
        while (until.Elapsed < total)
        {
            await WriteAsync(stream, " ", ct);
            await Task.Delay(100, ct);
        }
    }

    public static Task OkAsync(Stream stream, string body, CancellationToken ct) => WriteAsync(stream,
        $"HTTP/1.1 200 OK\r\nContent-Type: text/xml\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n"
        + $"Connection: close\r\n\r\n{body}", ct);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
    }
}

/// <summary>A metadata document that trickles in does not hold the sign-in request open.</summary>
[Collection("Azurite")]
public sealed class SlowMetadataSignInTests(AzuriteFixture azurite)
{
    /// <summary>Metadata must be https; this sends the request to the plaintext test server instead.</summary>
    private sealed class ToLoopbackServer() : DelegatingHandler(
        new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri = new UriBuilder(request.RequestUri!) { Scheme = Uri.UriSchemeHttp }.Uri;
            return base.SendAsync(request, ct);
        }
    }

    private async Task<(HttpStatusCode Status, TimeSpan Took)> SignInAsync(DripServer server, TimeSpan metadataTimeout)
    {
        await using var factory = new AuthagonalTestFactory
        {
            AzuriteConnectionString = azurite.ConnectionString,
            ConfigureServices = services => services.AddHttpClient("SamlMetadata")
                .ConfigureHttpClient(c => c.Timeout = metadataTimeout)
                .ConfigurePrimaryHttpMessageHandler(() => new ToLoopbackServer()),
        };
        factory.Configuration["Auth:AllowedInternalTargets:0"] = "127.0.0.1";
        await factory.SeedTestDataAsync();
        await factory.SamlProviderStore.UpsertAsync(new SamlProviderConfig
        {
            ConnectionId = "slow-idp",
            ConnectionName = "Slow IdP",
            EntityId = "https://idp.test",
            MetadataLocation = server.Url("/metadata").Replace("http://", "https://"),
        });
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        var clock = Stopwatch.StartNew();
        var response = await client.GetAsync("/saml/slow-idp/login");
        return (response.StatusCode, clock.Elapsed);
    }

    [Fact]
    public async Task PromptMetadata_RedirectsToTheIdentityProvider()
    {
        await using var server = new DripServer((_, stream, ct) =>
            DripServer.OkAsync(stream, SamlTestHelper.BuildIdpMetadata(), ct));

        // Far above what the fetch takes, so that a busy machine does not decide the result.
        var (status, _) = await SignInAsync(server, TimeSpan.FromSeconds(60));

        Assert.Equal(HttpStatusCode.Redirect, status);
    }

    [Fact]
    public async Task TricklingMetadata_IsGivenUpOnWithinTheClientTimeout()
    {
        await using var server = new DripServer((_, stream, ct) =>
            DripServer.DripAsync(stream, TimeSpan.FromSeconds(40), ct));

        var (status, took) = await SignInAsync(server, TimeSpan.FromSeconds(2));

        Assert.True(took < TimeSpan.FromSeconds(20), $"the sign-in request was held for {took.TotalSeconds:0.0}s");
        Assert.NotEqual(HttpStatusCode.Redirect, status);
    }
}

/// <summary>
/// The client's timeout bounds a guarded fetch as a whole: every redirect hop, the headers and the body.
/// </summary>
public sealed class OutboundFetchDeadlineTests
{
    private static readonly OutboundAllowlist Loopback = new(["127.0.0.1"]);

    private static HttpClient Client(TimeSpan timeout) =>
        new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = timeout };

    /// <summary>Awaits the call, failing rather than hanging when it outlives <paramref name="limit"/>.</summary>
    private static async Task<Exception?> FailureWithinAsync(TimeSpan limit, Task call)
    {
        var finished = await Task.WhenAny(call, Task.Delay(limit));
        Assert.True(finished == call, $"still waiting after {limit.TotalSeconds:0}s");
        return await Record.ExceptionAsync(() => call);
    }

    [Fact]
    public async Task ATricklingBody_EndsAtTheTimeout()
    {
        await using var server = new DripServer((_, stream, ct) =>
            DripServer.DripAsync(stream, TimeSpan.FromSeconds(30), ct));
        using var client = Client(TimeSpan.FromSeconds(1));

        var error = await FailureWithinAsync(TimeSpan.FromSeconds(10),
            SafeOutboundHttp.GetStringAsync(client, server.Url("/doc"), allowlist: Loopback));

        Assert.IsType<TaskCanceledException>(error);
        Assert.IsType<TimeoutException>(error!.InnerException);
    }

    [Fact]
    public async Task RedirectHopsShareOneTimeout()
    {
        await using var server = new DripServer(async (path, stream, ct) =>
        {
            await Task.Delay(700, ct);
            var hop = int.Parse(path.Trim('/'));
            if (hop < 3)
                await DripServer.WriteAsync(stream,
                    $"HTTP/1.1 302 Found\r\nLocation: /{hop + 1}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct);
            else
                await DripServer.OkAsync(stream, "done", ct);
        });
        using var client = Client(TimeSpan.FromSeconds(1.5));

        var error = await FailureWithinAsync(TimeSpan.FromSeconds(15),
            SafeOutboundHttp.GetStringAsync(client, server.Url("/0"), allowlist: Loopback));

        Assert.IsType<TaskCanceledException>(error);
    }

    [Fact]
    public async Task ACallerWhoCancels_IsNotReportedAsATimeout()
    {
        await using var server = new DripServer((_, stream, ct) =>
            DripServer.DripAsync(stream, TimeSpan.FromSeconds(30), ct));
        using var client = Client(TimeSpan.FromSeconds(20));
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var error = await FailureWithinAsync(TimeSpan.FromSeconds(10),
            SafeOutboundHttp.GetStringAsync(client, server.Url("/doc"), ct: caller.Token, allowlist: Loopback));

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.IsNotType<TimeoutException>(error!.InnerException);
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string url) =>
        SafeOutboundHttp.SendAsync(client, new HttpRequestMessage(HttpMethod.Post, url), allowlist: Loopback);

    [Fact]
    public async Task APostResponseWithinTheCap_IsReturnedWhole()
    {
        await using var server = new DripServer((_, stream, ct) => DripServer.OkAsync(stream, "accepted", ct));
        using var client = Client(TimeSpan.FromSeconds(10));

        using var response = await PostAsync(client, server.Url("/callback"));

        Assert.Equal("accepted", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task APostResponseOverTheCap_IsRefused()
    {
        await using var server = new DripServer((_, stream, ct) =>
            DripServer.OkAsync(stream, new string('x', SafeOutboundHttp.MaxResponseBytes + 1), ct));
        using var client = Client(TimeSpan.FromSeconds(10));

        var error = await Record.ExceptionAsync(() => PostAsync(client, server.Url("/callback")));

        Assert.IsType<HttpRequestException>(error);
    }

    [Fact]
    public async Task ATricklingPostResponse_EndsAtTheTimeout()
    {
        await using var server = new DripServer((_, stream, ct) =>
            DripServer.DripAsync(stream, TimeSpan.FromSeconds(30), ct));
        using var client = Client(TimeSpan.FromSeconds(1));

        var error = await FailureWithinAsync(TimeSpan.FromSeconds(10), PostAsync(client, server.Url("/callback")));

        Assert.IsType<TaskCanceledException>(error);
    }

    private static Task<HttpResponseMessage> PostForStatusAsync(HttpClient client, string url) =>
        SafeOutboundHttp.SendForStatusAsync(client, new HttpRequestMessage(HttpMethod.Post, url), allowlist: Loopback);

    [Fact]
    public async Task ASuccessReadForItsStatus_DoesNotWaitForTheBody()
    {
        await using var server = new DripServer((_, stream, ct) =>
            DripServer.DripAsync(stream, TimeSpan.FromSeconds(30), ct));
        using var client = Client(TimeSpan.FromSeconds(20));
        var call = PostForStatusAsync(client, server.Url("/callback"));

        Assert.Null(await FailureWithinAsync(TimeSpan.FromSeconds(10), call));

        using var response = await call;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData(8, 8)]
    [InlineData(SafeOutboundHttp.MaxResponseBytes + 1, 0)]
    public async Task AFailureReadForItsStatus_KeepsItsStatusAndABodyWithinTheCap(int sent, int kept)
    {
        await using var server = new DripServer((_, stream, ct) => DripServer.WriteAsync(stream,
            $"HTTP/1.1 500 Internal Server Error\r\nContent-Length: {sent}\r\nConnection: close\r\n\r\n"
            + new string('x', sent), ct));
        using var client = Client(TimeSpan.FromSeconds(10));

        using var response = await PostForStatusAsync(client, server.Url("/callback"));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(kept, (await response.Content.ReadAsByteArrayAsync()).Length);
    }
}
