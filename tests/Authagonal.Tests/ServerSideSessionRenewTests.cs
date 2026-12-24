using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// Renewing a server-side session updates a session that still exists. A revoked session is not written back,
/// so it reads as signed out from then on.
/// </summary>
[Collection("Azurite")]
public sealed class ServerSideSessionRenewTests(AzuriteFixture azurite) : IAsyncLifetime
{
    private AuthagonalTestFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var storage = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:ConnectionString"] = azurite.ConnectionString })
            .Build();
        _factory = new AuthagonalTestFactory
        {
            ConfigureServices = services => services.AddAuthagonalServerSideSessions(storage),
            // Every authenticated request renews the session, so a revoking request has a renewal pending.
            ConfigureAuthOptions = o => o.SecurityStampRevalidationMinutes = 0,
        };
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task RevokingTheCurrentSession_IsNotUndoneByThatRequestsRenewal()
    {
        await _factory.SeedTestUserAsync(email: "revoke-own@example.com");
        await LoginAsync("revoke-own@example.com");
        var current = Assert.Single(await SessionsAsync()).GetProperty("sessionId").GetString();

        var revoke = await _client.DeleteAsync($"/api/auth/sessions/{current}");
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);

        // The cookie challenge: this request is no longer authenticated.
        Assert.Equal(HttpStatusCode.Found, (await _client.GetAsync("/api/auth/session")).StatusCode);
    }

    /// <summary>The control: a renewed session stays signed in and listed.</summary>
    [Fact]
    public async Task ALiveSession_SurvivesItsRenewals()
    {
        await _factory.SeedTestUserAsync(email: "renewed@example.com");
        await LoginAsync("renewed@example.com");

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);

        Assert.True(Assert.Single(await SessionsAsync()).GetProperty("current").GetBoolean());
    }

    /// <summary>
    /// A sign-in that arrives with a cookie the same request rejects still ends up signed in.
    /// </summary>
    [Fact]
    public async Task SigningInOverARejectedCookie_Works()
    {
        var user = await _factory.SeedTestUserAsync(email: "stale@example.com");
        await LoginAsync("stale@example.com");

        var stored = (await _factory.UserStore.FindByEmailAsync("stale@example.com"))!;
        stored.SecurityStamp = Guid.NewGuid().ToString("N");
        await _factory.UserStore.UpdateAsync(stored);
        await LoginAsync("stale@example.com");

        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
        Assert.Single(await SessionsAsync(), s => s.GetProperty("current").GetBoolean());
    }

    [Fact]
    public async Task SigningInAsSomeoneElse_ListsTheSessionForThem()
    {
        await _factory.SeedTestUserAsync(email: "first@example.com");
        await _factory.SeedTestUserAsync(email: "second@example.com");
        await LoginAsync("first@example.com");

        await LoginAsync("second@example.com");

        Assert.True(Assert.Single(await SessionsAsync()).GetProperty("current").GetBoolean());
    }

    /// <summary>A password reset changes the security stamp. A cookie copied before it stays dead after the user
    /// signs in again.</summary>
    [Fact]
    public async Task ACopiedCookie_StaysDead_AfterTheStampChangesAndTheUserSignsInAgain()
    {
        await _factory.SeedTestUserAsync(email: "copied@example.com");
        var copy = await LoginAsync("copied@example.com");

        var stored = (await _factory.UserStore.FindByEmailAsync("copied@example.com"))!;
        stored.SecurityStamp = Guid.NewGuid().ToString("N");
        await _factory.UserStore.UpdateAsync(stored);
        await LoginAsync("copied@example.com");

        Assert.Equal(HttpStatusCode.Found, (await GetSessionWithAsync(copy)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
    }

    /// <summary>Only a login takes a new key: a renewal keeps the one the cookie already names.</summary>
    [Fact]
    public async Task APlainRenewal_KeepsTheSessionKey()
    {
        await _factory.SeedTestUserAsync(email: "same-key@example.com");
        var cookie = await LoginAsync("same-key@example.com");
        var key = Assert.Single(await SessionsAsync()).GetProperty("sessionId").GetString();

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);

        Assert.Equal(key, Assert.Single(await SessionsAsync()).GetProperty("sessionId").GetString());
        Assert.Equal(HttpStatusCode.OK, (await GetSessionWithAsync(cookie)).StatusCode);
    }

    /// <summary>A renewal that was already in flight when the session was revoked writes nothing.</summary>
    [Fact]
    public async Task ARenewalAfterRevocation_RecreatesNeitherTheSessionNorItsListing()
    {
        var store = NewStore();
        var ticket = Ticket("user-r1");
        var key = await store.StoreAsync(ticket);
        Assert.True(await store.RevokeAsync("user-r1", key));

        await store.RenewAsync(key, ticket);

        Assert.Null(await store.RetrieveAsync(key));
        Assert.Empty(await store.ListAsync("user-r1", null));
    }

    /// <summary>The mark of a completed login applies to that one write and is not stored with the ticket.</summary>
    [Fact]
    public async Task ARenewalMarkedAsACompletedLogin_IsWritten_AndItsLaterRenewalsAreNot()
    {
        var store = NewStore();
        var key = await store.StoreAsync(Ticket("user-r2"));
        Assert.True(await store.RevokeAsync("user-r2", key));
        var login = Ticket("user-r2");
        CookieSignInHelper.MarkCompletedLogin(login.Properties);

        await store.RenewAsync(key, login);

        var stored = await store.RetrieveAsync(key);
        Assert.NotNull(stored);
        Assert.Single(await store.ListAsync("user-r2", null));

        Assert.True(await store.RevokeAsync("user-r2", key));
        await store.RenewAsync(key, stored);
        Assert.Null(await store.RetrieveAsync(key));
        Assert.Empty(await store.ListAsync("user-r2", null));
    }

    /// <summary>A host's own ticket format still writes the cookie, with the new key in it, whichever side of the
    /// core registration the sessions are added.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHostsOwnTicketFormat_IsGivenTheNewKey(bool sessionsFirst)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:ConnectionString"] = azurite.ConnectionString })
            .Build();
        var own = new RecordingFormat();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddDataProtection();
        services.Configure<CookieAuthenticationOptions>(
            CookieAuthenticationDefaults.AuthenticationScheme, o => o.TicketDataFormat = own);
        if (sessionsFirst) services.AddAuthagonalServerSideSessions(configuration);
        services.AddAuthagonalCore(configuration);
        if (!sessionsFirst) services.AddAuthagonalServerSideSessions(configuration);
        using var provider = services.BuildServiceProvider();
        var format = provider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme).TicketDataFormat;
        var accessor = provider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext();
        accessor.HttpContext.Items[TableTicketStore.ReplacedKeysItem] = new Dictionary<string, string> { ["old"] = "new" };

        format.Protect(Ticket("old"));

        Assert.Equal("new", Assert.Single(own.Written!.Principal.Claims).Value);
    }

    private sealed class RecordingFormat : ISecureDataFormat<AuthenticationTicket>
    {
        public AuthenticationTicket? Written { get; private set; }
        public string Protect(AuthenticationTicket data) => Protect(data, null);
        public string Protect(AuthenticationTicket data, string? purpose) { Written = data; return ""; }
        public AuthenticationTicket? Unprotect(string? protectedText) => null;
        public AuthenticationTicket? Unprotect(string? protectedText, string? purpose) => null;
    }

    private TableTicketStore NewStore()
    {
        var service = new TableServiceClient(azurite.ConnectionString);
        var sessions = service.GetTableClient($"sess{Guid.NewGuid():N}");
        var byUser = service.GetTableClient($"sessu{Guid.NewGuid():N}");
        sessions.CreateIfNotExists();
        byUser.CreateIfNotExists();
        return new TableTicketStore(sessions, byUser, EnvPartitioner.Live, new HttpContextAccessor());
    }

    private static AuthenticationTicket Ticket(string userId) =>
        new(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId)], "cookie")),
            new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8) }, "cookie");

    /// <summary>Signs in and returns the session cookie the response set, as a browser would send it back.</summary>
    private async Task<string> LoginAsync(string email)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { email, password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return SessionCookie.From(response);
    }

    // A client with no cookie jar, so that the request carries exactly the cookie given.
    private Task<HttpResponseMessage> GetSessionWithAsync(string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/session");
        request.Headers.Add("Cookie", cookie);
        return _factory.CreateClient().SendAsync(request);
    }

    private async Task<List<JsonElement>> SessionsAsync()
    {
        var response = await _client.GetAsync("/api/auth/sessions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("sessions").EnumerateArray().ToList();
    }
}
