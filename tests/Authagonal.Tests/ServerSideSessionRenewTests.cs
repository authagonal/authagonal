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
    /// <summary>A request carrying this header waits, once authenticated, until <see cref="_release"/> is set.</summary>
    private const string HoldHeader = "X-Hold";

    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private AuthagonalTestFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var storage = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:ConnectionString"] = azurite.ConnectionString })
            .Build();
        _factory = new AuthagonalTestFactory
        {
            ConfigureServices = services =>
            {
                services.AddAuthagonalServerSideSessions(storage);
                services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, o =>
                {
                    var validate = o.Events.OnValidatePrincipal;
                    o.Events.OnValidatePrincipal = async context =>
                    {
                        await validate(context);
                        if (!context.Request.Headers.ContainsKey(HoldHeader)) return;
                        _held.TrySetResult();
                        await _release.Task.WaitAsync(TimeSpan.FromSeconds(60));
                    };
                });
            },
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

    /// <summary>
    /// A request authenticated before the user signed in again, and answered after, sends no session cookie: the
    /// one it could send names a session that is gone, and the browser has the new one.
    /// </summary>
    [Fact]
    public async Task ARequestThatOutlivesASignIn_SendsNoSessionCookie()
    {
        await _factory.SeedTestUserAsync(email: "overlap@example.com");
        var first = await LoginAsync("overlap@example.com");
        var pending = GetSessionWithAsync(first, hold: true);
        await _held.Task.WaitAsync(TimeSpan.FromSeconds(60));
        var second = await LoginAsync("overlap@example.com");

        _release.SetResult();
        var late = await pending;

        Assert.Equal(HttpStatusCode.OK, late.StatusCode);
        // Neither the old cookie nor a removal of the cookie: either would replace the new one in the browser.
        Assert.Empty(SessionCookieHeaders(late));
        Assert.Equal(HttpStatusCode.OK, (await GetSessionWithAsync(second)).StatusCode);
        Assert.Equal(HttpStatusCode.Found, (await GetSessionWithAsync(first)).StatusCode);
    }

    /// <summary>The same for a session revoked while its request was being served, which stays revoked.</summary>
    [Fact]
    public async Task ARequestThatOutlivesItsSessionsRevocation_SendsNoSessionCookie()
    {
        await _factory.SeedTestUserAsync(email: "outlived@example.com");
        var cookie = await LoginAsync("outlived@example.com");
        var key = Assert.Single(await SessionsAsync()).GetProperty("sessionId").GetString();
        var pending = GetSessionWithAsync(cookie, hold: true);
        await _held.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(HttpStatusCode.OK, (await _client.DeleteAsync($"/api/auth/sessions/{key}")).StatusCode);

        _release.SetResult();
        var late = await pending;

        Assert.Empty(SessionCookieHeaders(late));
        Assert.Equal(HttpStatusCode.Found, (await GetSessionWithAsync(cookie)).StatusCode);
    }

    /// <summary>The control: a renewal of a session that is still there is sent its cookie.</summary>
    [Fact]
    public async Task ARenewalOfALiveSession_SendsItsCookie()
    {
        await _factory.SeedTestUserAsync(email: "kept@example.com");
        var cookie = await LoginAsync("kept@example.com");
        _release.SetResult();

        var response = await GetSessionWithAsync(cookie, hold: true);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEmpty(SessionCookieHeaders(response));
    }

    /// <summary>
    /// A ticket format of a host's own, set after every other configuration in place of whatever was there, is
    /// wrapped like one set before it, so signing in over a session still leaves the user signed in.
    /// </summary>
    [Fact]
    public async Task AHostsPostConfiguredTicketFormat_SurvivesSigningInAgain()
    {
        var storage = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:ConnectionString"] = azurite.ConnectionString })
            .Build();
        RecordingWrapper? own = null;
        await using var factory = new AuthagonalTestFactory
        {
            ConfigureServices = services =>
            {
                services.AddAuthagonalServerSideSessions(storage);
                services.PostConfigure<CookieAuthenticationOptions>(
                    CookieAuthenticationDefaults.AuthenticationScheme,
                    o => o.TicketDataFormat = own = new RecordingWrapper(
                        new TicketDataFormat(new EphemeralDataProtectionProvider().CreateProtector("host"))));
            },
        };
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await factory.SeedTestDataAsync();
        await factory.SeedTestUserAsync(email: "format@example.com");
        var login = new { email = "format@example.com", password = "Test1234!" };

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/auth/login", login)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/session")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/auth/login", login)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/session")).StatusCode);
        Assert.True(own!.Written > 0);
    }

    private sealed class RecordingWrapper(ISecureDataFormat<AuthenticationTicket> inner)
        : ISecureDataFormat<AuthenticationTicket>
    {
        public int Written { get; private set; }
        public string Protect(AuthenticationTicket data) => Protect(data, null);
        public string Protect(AuthenticationTicket data, string? purpose) { Written++; return inner.Protect(data, purpose); }
        public AuthenticationTicket? Unprotect(string? protectedText) => inner.Unprotect(protectedText);
        public AuthenticationTicket? Unprotect(string? protectedText, string? purpose) => inner.Unprotect(protectedText, purpose);
    }

    /// <summary>
    /// A request authenticated before the user signed in again, which then signs itself out, does not take the new
    /// cookie out of the browser.
    /// </summary>
    [Fact]
    public async Task ASignOutThatOutlivesASignIn_LeavesTheNewCookie()
    {
        await _factory.SeedTestUserAsync(email: "overtaken@example.com");
        var first = await LoginAsync("overtaken@example.com");
        var pending = SendWithAsync(HttpMethod.Post, "/api/auth/logout", first, hold: true);
        await _held.Task.WaitAsync(TimeSpan.FromSeconds(60));
        var second = await LoginAsync("overtaken@example.com");

        _release.SetResult();
        var late = await pending;

        Assert.Equal(HttpStatusCode.OK, late.StatusCode);
        Assert.Empty(SessionCookieHeaders(late));
        Assert.Equal(HttpStatusCode.OK, (await GetSessionWithAsync(second)).StatusCode);
        Assert.Equal(HttpStatusCode.Found, (await GetSessionWithAsync(first)).StatusCode);
    }

    /// <summary>The same where the sign-in had already happened when the request with the old cookie arrived.</summary>
    [Fact]
    public async Task ASignOutWithACookieThatWasSignedOver_LeavesTheNewCookie()
    {
        await _factory.SeedTestUserAsync(email: "late@example.com");
        var first = await LoginAsync("late@example.com");
        var second = await LoginAsync("late@example.com");

        var late = await SendWithAsync(HttpMethod.Get, "/connect/endsession", first);

        Assert.Equal(HttpStatusCode.OK, late.StatusCode);
        Assert.Empty(SessionCookieHeaders(late));
        Assert.Equal(HttpStatusCode.OK, (await GetSessionWithAsync(second)).StatusCode);
    }

    [Fact]
    public async Task AnOrdinarySignOut_ClearsTheCookie()
    {
        await _factory.SeedTestUserAsync(email: "leaving@example.com");
        var cookie = await LoginAsync("leaving@example.com");

        var response = await SendWithAsync(HttpMethod.Post, "/api/auth/logout", cookie);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertClearsTheCookie(response);
    }

    /// <summary>A session that only ended, with no sign-in over it: signing out of it clears the cookie.</summary>
    [Theory]
    [InlineData("expired")]
    [InlineData("swept")]
    public async Task SigningOutOfASessionThatEnded_ClearsTheCookie(string ended)
    {
        await _factory.SeedTestUserAsync(email: $"{ended}@example.com");
        var cookie = await LoginAsync($"{ended}@example.com");
        var key = Assert.Single(await SessionsAsync()).GetProperty("sessionId").GetString()!;
        var table = new TableServiceClient(azurite.ConnectionString).GetTableClient("Sessions");
        if (ended == "swept")
        {
            await table.DeleteEntityAsync("session", key);
        }
        else
        {
            var row = (await table.GetEntityAsync<TableEntity>("session", key)).Value;
            var ticket = TicketSerializer.Default.Deserialize(Convert.FromBase64String(row.GetString("Data")))!;
            ticket.Properties.ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
            row["Data"] = Convert.ToBase64String(TicketSerializer.Default.Serialize(ticket));
            await table.UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace);
        }

        var response = await SendWithAsync(HttpMethod.Get, "/connect/endsession", cookie);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertClearsTheCookie(response);
    }

    /// <summary>A revocation while the request runs is not a sign-in, so its sign-out clears the cookie.</summary>
    [Fact]
    public async Task ASignOutThatOutlivesItsSessionsRevocation_ClearsTheCookie()
    {
        await _factory.SeedTestUserAsync(email: "revoked-out@example.com");
        var cookie = await LoginAsync("revoked-out@example.com");
        var key = Assert.Single(await SessionsAsync()).GetProperty("sessionId").GetString();
        var pending = SendWithAsync(HttpMethod.Post, "/api/auth/logout", cookie, hold: true);
        await _held.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(HttpStatusCode.OK, (await _client.DeleteAsync($"/api/auth/sessions/{key}")).StatusCode);

        _release.SetResult();

        AssertClearsTheCookie(await pending);
    }

    private static void AssertClearsTheCookie(HttpResponseMessage response) =>
        Assert.Contains("expires=Thu, 01 Jan 1970", Assert.Single(SessionCookieHeaders(response)));

    private static IEnumerable<string> SessionCookieHeaders(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Where(v => v.StartsWith(".AspNetCore.Cookies", StringComparison.Ordinal))
            : [];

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
    /// core registration the sessions are added, and whether it is set with <c>Configure</c> or
    /// <c>PostConfigure</c>.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void AHostsOwnTicketFormat_IsGivenTheNewKey(bool sessionsFirst, bool postConfigured)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:ConnectionString"] = azurite.ConnectionString })
            .Build();
        var own = new RecordingFormat();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddDataProtection();
        if (!postConfigured)
            services.Configure<CookieAuthenticationOptions>(
                CookieAuthenticationDefaults.AuthenticationScheme, o => o.TicketDataFormat = own);
        if (sessionsFirst) services.AddAuthagonalServerSideSessions(configuration);
        services.AddAuthagonalCore(configuration);
        if (!sessionsFirst) services.AddAuthagonalServerSideSessions(configuration);
        if (postConfigured)
            services.PostConfigure<CookieAuthenticationOptions>(
                CookieAuthenticationDefaults.AuthenticationScheme, o => o.TicketDataFormat = own);
        using var provider = services.BuildServiceProvider();
        var format = provider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme).TicketDataFormat;
        var accessor = provider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext();
        accessor.HttpContext.Items[TableTicketStore.ReplacedKeysItem] = new Dictionary<string, string> { ["old"] = "new" };

        format.Protect(Ticket("old"));

        Assert.Equal("new", Assert.Single(own.Written!.Principal.Claims).Value);
    }

    /// <summary>The wrapping is done as a validation, so a host's own validation sees the host's types only when it
    /// is registered before the core registration.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHostsOwnValidation_SeesItsOwnCookieManager_OnlyIfRegisteredFirst(bool first)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:ConnectionString"] = azurite.ConnectionString })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddDataProtection();
        void Validate() => services
            .AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
            .Validate(o => o.CookieManager is ChunkingCookieManager);
        if (first) Validate();
        services.AddAuthagonalCore(configuration);
        services.AddAuthagonalServerSideSessions(configuration);
        if (!first) Validate();
        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();

        var failure = Record.Exception(() => monitor.Get(CookieAuthenticationDefaults.AuthenticationScheme));

        if (first)
            Assert.Null(failure);
        else
            Assert.IsType<OptionsValidationException>(failure);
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
    private Task<HttpResponseMessage> GetSessionWithAsync(string cookie, bool hold = false) =>
        SendWithAsync(HttpMethod.Get, "/api/auth/session", cookie, hold);

    private Task<HttpResponseMessage> SendWithAsync(HttpMethod method, string path, string cookie, bool hold = false)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Cookie", cookie);
        if (hold) request.Headers.Add(HoldHeader, "1");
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
