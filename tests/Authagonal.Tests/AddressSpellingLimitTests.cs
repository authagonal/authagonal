using System.Net;
using System.Net.Http.Json;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// Every spelling of an address that the user lookup treats as one address shares one per-address budget.
/// Each request comes from its own source, so only the per-address limits are in play.
/// </summary>
public sealed class AddressSpellingLimitTests : IAsyncLifetime
{
    private const string Address = "sam.kelly@example.com";
    private const string Password = "Test1234!";
    private const string Capitals = "SAM.Kelly@EXAMPLE.com";
    private const string LongS = "ſam.kelly@example.com";
    private const string KelvinSign = "sam.Kelly@example.com";

    private readonly AuthagonalTestFactory _factory = new()
    {
        ConfigureAuthOptions = o =>
        {
            o.MaxLoginAttemptsPerIp = 3;
            o.MaxPasswordResetsPerEmail = 2;
        },
    };

    private HttpClient _client = null!;
    private int _sources;

    public async Task InitializeAsync()
    {
        _factory.Configuration["ForwardedHeaders:KnownProxies:0"] = "127.0.0.1";
        _factory.Configuration["ForwardedHeaders:KnownNetworks:0"] = "0.0.0.0/0";
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        await _factory.SeedTestUserAsync(Address, Password);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private async Task<HttpStatusCode> PostAsync(string path, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Forwarded-For", $"198.51.100.{++_sources}");
        return (await _client.SendAsync(request)).StatusCode;
    }

    private Task<HttpStatusCode> LoginAsync(string email, string password = "not-the-password")
        => PostAsync("/api/auth/login", new { email, password });

    private Task<HttpStatusCode> RegisterAsync(string email)
        => PostAsync("/api/auth/register", new { email, password = Password, firstName = "Sam", lastName = "Kelly" });

    [Theory]
    [InlineData(Capitals)]
    [InlineData(LongS)]
    public async Task TheseSpellings_SignInToTheSameAccount(string spelling)
        => Assert.Equal(HttpStatusCode.OK, await LoginAsync(spelling, Password));

    [Theory]
    [InlineData(Capitals)]
    [InlineData(LongS)]
    public async Task SignInAttempts_AreCountedTogetherAcrossSpellings(string spelling)
    {
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(Address));

        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginAsync(spelling));
        // Another address still has its own budget.
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync("someone.else@example.com"));
    }

    [Fact]
    public async Task SignInAttempts_SpreadOverSpellings_ShareOneBudget()
    {
        foreach (var spelling in new[] { Address, LongS, Capitals })
            Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(spelling));

        foreach (var spelling in new[] { Address, LongS, Capitals })
            Assert.Equal(HttpStatusCode.TooManyRequests, await LoginAsync(spelling));
    }

    [Fact]
    public async Task TheKelvinSignSpelling_IsAnotherAddressAtSignIn()
        => Assert.Null(await _factory.UserStore.FindByEmailAsync(KelvinSign));

    [Theory]
    [InlineData(Capitals)]
    [InlineData(LongS)]
    [InlineData(KelvinSign)]
    public async Task RegistrationMailForOneAddress_IsCountedTogetherAcrossSpellings(string spelling)
    {
        for (var i = 0; i < 2; i++)
            Assert.NotEqual(HttpStatusCode.TooManyRequests, await RegisterAsync(Address));

        Assert.Equal(HttpStatusCode.TooManyRequests, await RegisterAsync(spelling));
        Assert.NotEqual(HttpStatusCode.TooManyRequests, await RegisterAsync("someone.else@example.com"));
    }
}
