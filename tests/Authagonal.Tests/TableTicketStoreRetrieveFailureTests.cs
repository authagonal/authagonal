using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Azure;
using Authagonal.Core.Services;
using Authagonal.Server;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>
/// A session that cannot be read is answered as signed out. The cookie handler does not catch what the ticket
/// store throws, so an exception here was a 500 on every page requested with that cookie.
/// </summary>
[Collection("Azurite")]
public class TableTicketStoreRetrieveFailureTests(AzuriteFixture azurite)
{
    /// <summary>Encrypts as "enc:...", and can be taken down the way an unreachable Key Vault is.</summary>
    private sealed class SwitchableCipher : IFieldCipher
    {
        public volatile bool DecryptDown;
        public Exception Fault = new InvalidOperationException("cipher failure (key rotated / Key Vault unreachable)");

        public Task<string> ProtectAsync(string plaintext, CancellationToken ct = default) =>
            Task.FromResult("enc:" + plaintext);

        public Task<string> ResolveAsync(string stored, CancellationToken ct = default) =>
            DecryptDown
                ? throw Fault
                : Task.FromResult(stored.StartsWith("enc:", StringComparison.Ordinal) ? stored[4..] : stored);
    }

    /// <summary>A table whose reads, writes and deletes can be made to fail, quoting the row they were asked for.</summary>
    private sealed class FaultyTableClient(string connectionString, string table) : TableClient(connectionString, table)
    {
        public volatile Func<string, Exception>? ReadFault;
        public volatile Func<string, Exception>? DeleteFault;
        public volatile Func<string, Exception>? WriteFault;

        public override Task<Response> UpsertEntityAsync<T>(T entity, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default) =>
            WriteFault is { } fault
                ? Task.FromException<Response>(fault(entity.RowKey))
                : base.UpsertEntityAsync(entity, mode, cancellationToken);

        public override Task<Response> UpdateEntityAsync<T>(T entity, ETag ifMatch,
            TableUpdateMode mode = TableUpdateMode.Merge, CancellationToken cancellationToken = default) =>
            WriteFault is { } fault
                ? Task.FromException<Response>(fault(entity.RowKey))
                : base.UpdateEntityAsync(entity, ifMatch, mode, cancellationToken);

        public override Task<Response<T>> GetEntityAsync<T>(string partitionKey, string rowKey,
            IEnumerable<string>? select = null, CancellationToken cancellationToken = default) =>
            ReadFault is { } fault
                ? Task.FromException<Response<T>>(fault(rowKey))
                : base.GetEntityAsync<T>(partitionKey, rowKey, select, cancellationToken);

        public override Task<Response> DeleteEntityAsync(string partitionKey, string rowKey, ETag ifMatch = default,
            CancellationToken cancellationToken = default) =>
            DeleteFault is { } fault
                ? Task.FromException<Response>(fault(rowKey))
                : base.DeleteEntityAsync(partitionKey, rowKey, ifMatch, cancellationToken);
    }

    private static Exception Unreachable(string rowKey) =>
        new RequestFailedException(500, $"storage unreachable reading Sessions(PartitionKey='session',RowKey='{rowKey}')");

    private sealed class Warnings : ILoggerProvider, ILogger
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Lines.Enqueue(formatter(state, exception) + exception);
        }
    }

    private sealed record Fixture(
        TableTicketStore Store, FaultyTableClient Sessions, FaultyTableClient ByUser, Warnings Warnings);

    private (FaultyTableClient Sessions, FaultyTableClient ByUser) NewTables()
    {
        var sessions = new FaultyTableClient(azurite.ConnectionString, $"sess{Guid.NewGuid():N}");
        var byUser = new FaultyTableClient(azurite.ConnectionString, $"sessu{Guid.NewGuid():N}");
        sessions.CreateIfNotExists();
        byUser.CreateIfNotExists();
        return (sessions, byUser);
    }

    private Fixture NewStore(IFieldCipher? cipher = null)
    {
        var (sessions, byUser) = NewTables();
        var warnings = new Warnings();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(warnings));
        if (cipher is not null) services.AddSingleton(cipher);
        var store = new TableTicketStore(sessions, byUser, EnvPartitioner.Live, new HttpContextAccessor(),
            services.BuildServiceProvider());
        return new Fixture(store, sessions, byUser, warnings);
    }

    private static async Task<List<SessionEntity>> RowsAsync(TableClient sessions) =>
        await sessions.QueryAsync<SessionEntity>().ToListAsync();

    private static async Task SetDataAsync(TableClient sessions, string data)
    {
        foreach (var row in await RowsAsync(sessions))
        {
            row.Data = data;
            await sessions.UpdateEntityAsync(row, ETag.All, TableUpdateMode.Replace);
        }
    }

    private static AuthenticationTicket Ticket(string userId, DateTimeOffset? expires = null) =>
        new(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim("sub", userId)], "cookie")),
            new AuthenticationProperties { ExpiresUtc = expires ?? DateTimeOffset.UtcNow.AddHours(8) }, "cookie");

    // ---------------- unit level ----------------

    [Fact]
    public async Task Retrieve_CipherThrows_ReturnsNullAndTheSessionReadsAgainAfterwards()
    {
        var cipher = new SwitchableCipher();
        var f = NewStore(cipher);
        var key = await f.Store.StoreAsync(Ticket("u-cipher"));

        cipher.DecryptDown = true;
        Assert.Null(await f.Store.RetrieveAsync(key));
        Assert.Single(await RowsAsync(f.Sessions));
        var line = Assert.Single(f.Warnings.Lines);
        Assert.Contains("cipher failure", line);
        Assert.DoesNotContain(key, line);

        cipher.DecryptDown = false;
        Assert.Equal("u-cipher", (await f.Store.RetrieveAsync(key))?.Principal.FindFirst("sub")?.Value);
    }

    [Fact]
    public async Task Retrieve_StorageFails_ReturnsNullKeepsTheRowAndNeverLogsTheKey()
    {
        var f = NewStore();
        var key = await f.Store.StoreAsync(Ticket("u-storage"));

        f.Sessions.ReadFault = Unreachable;
        Assert.Null(await f.Store.RetrieveAsync(key));
        var line = Assert.Single(f.Warnings.Lines);
        Assert.Contains("storage unreachable", line);
        Assert.DoesNotContain(key, line);

        f.Sessions.ReadFault = null;
        Assert.NotNull(await f.Store.RetrieveAsync(key));
    }

    [Fact]
    public async Task Retrieve_RequestCancelled_Throws()
    {
        var f = NewStore();
        var key = await f.Store.StoreAsync(Ticket("u-cancel"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => f.Store.RetrieveAsync(key, new CancellationToken(canceled: true)));
        Assert.Empty(f.Warnings.Lines);
    }

    [Theory]
    [InlineData("%%% not base64 %%%")]
    [InlineData("AQIDBAU=")] // base64 of bytes the ticket deserializer returns null for
    [InlineData("BQAAAA==")] // the version number and nothing after it: the deserializer throws
    public async Task Retrieve_UndecodableRow_ReturnsNullAndKeepsIt(string data)
    {
        var f = NewStore();
        var key = await f.Store.StoreAsync(Ticket("u-corrupt"));
        await SetDataAsync(f.Sessions, data);

        Assert.Null(await f.Store.RetrieveAsync(key));
        Assert.Equal(data, Assert.Single(await RowsAsync(f.Sessions)).Data);
        var line = Assert.Single(f.Warnings.Lines);
        Assert.Contains("cannot be decoded", line);
        Assert.DoesNotContain(key, line);
    }

    /// <summary>The next sign-in sweeps it once it has expired, readable or not.</summary>
    [Fact]
    public async Task AnUndecodableRow_PastItsExpiry_IsRemovedByTheSweep()
    {
        var f = NewStore();
        var key = await f.Store.StoreAsync(Ticket("u-old"));
        await SetDataAsync(f.Sessions, "AQIDBAU=");
        Assert.Null(await f.Store.RetrieveAsync(key));
        await foreach (var index in f.ByUser.QueryAsync<SessionIndexEntity>())
        {
            index.ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
            await f.ByUser.UpdateEntityAsync(index, ETag.All, TableUpdateMode.Replace);
        }

        var next = await f.Store.StoreAsync(Ticket("u-old"));

        Assert.Equal(next, Assert.Single(await RowsAsync(f.Sessions)).RowKey);
    }

    /// <summary>The same cookie jar signs in again, and the row it named is left where it is.</summary>
    [Fact]
    public async Task Host_UndecodableRow_SignsTheUserOut_AndSigningInAgainWorks()
    {
        var (sessions, byUser) = NewTables();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser);
        await using var _f = factory;
        await SetDataAsync(sessions, "AQIDBAU=");
        var row = Assert.Single(await RowsAsync(sessions));

        Assert.Equal(HttpStatusCode.Found, (await client.GetAsync("/api/auth/session")).StatusCode);
        await SignInAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/session")).StatusCode);

        var rows = await RowsAsync(sessions);
        Assert.Equal(2, rows.Count);
        Assert.Equal(row.ETag, rows.Single(r => r.RowKey == row.RowKey).ETag);
    }

    [Fact]
    public async Task Retrieve_EncryptedRowAndNoCipherRegistered_ReturnsNullAndKeepsIt()
    {
        var f = NewStore();
        var key = await f.Store.StoreAsync(Ticket("u-vault"));
        await SetDataAsync(f.Sessions, "vault:v1:c29tZSBjaXBoZXJ0ZXh0");

        Assert.Null(await f.Store.RetrieveAsync(key));
        Assert.Single(await RowsAsync(f.Sessions));
    }

    [Fact]
    public async Task Retrieve_ExpiredSessionThatCannotBeRemoved_ReturnsNull()
    {
        var f = NewStore();
        var key = await f.Store.StoreAsync(Ticket("u-expired"));
        var expired = Convert.ToBase64String(TicketSerializer.Default.Serialize(
            Ticket("u-expired", DateTimeOffset.UtcNow.AddMinutes(-1))));
        await SetDataAsync(f.Sessions, expired);
        f.Sessions.DeleteFault = Unreachable;

        Assert.Null(await f.Store.RetrieveAsync(key));
        Assert.DoesNotContain(f.Warnings.Lines, l => l.Contains(key));
        Assert.Single(await RowsAsync(f.Sessions));
    }

    /// <summary>A sign-in sweeps the user's expired sessions, and a timeout there is not a sign-in failure.</summary>
    [Fact]
    public async Task Store_SweepOfAnExpiredSessionTimesOut_StillStoresTheSession()
    {
        var f = NewStore();
        f.Sessions.ReadFault = _ => new TaskCanceledException("The operation timed out.");

        // Already expired, so the sweep that follows the write picks it up and tries to read it.
        var key = await f.Store.StoreAsync(Ticket("u-sweep", DateTimeOffset.UtcNow.AddMinutes(-1)));

        Assert.Contains(await RowsAsync(f.Sessions), r => r.RowKey == key);
    }

    // ---------------- host level ----------------

    private static async Task<(AuthagonalTestFactory Factory, HttpClient Client, string Cookie)> SignedInHostAsync(
        TableClient sessions, TableClient byUser, IFieldCipher? cipher = null, string? stateConnection = null)
    {
        var factory = new AuthagonalTestFactory
        {
            // Where the SAML replay record is written, for a test that gets as far as writing one.
            AzuriteConnectionString = stateConnection,
            ConfigureServicesBeforeCore = s =>
            {
                s.AddHttpContextAccessor();
                if (cipher is not null) s.AddSingleton(cipher);
                s.AddSingleton(sp => new TableTicketStore(sessions, byUser, EnvPartitioner.Live,
                    sp.GetRequiredService<IHttpContextAccessor>(), sp));
                s.AddSingleton<ITicketStore>(sp => sp.GetRequiredService<TableTicketStore>());
            },
        };
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await factory.SeedTestDataAsync();
        await factory.SeedTestUserAsync();
        return (factory, client, await SignInAsync(client));
    }

    /// <summary>Signs in and returns the cookie pair the response set.</summary>
    private static async Task<string> SignInAsync(HttpClient client)
    {
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return login.Headers.GetValues("Set-Cookie").Single(v => v.Contains(".AspNetCore.Cookies=", StringComparison.Ordinal))
            .Split(';')[0];
    }

    [Theory]
    [InlineData("/login")]
    [InlineData("/.well-known/openid-configuration")]
    [InlineData("/index.html")]
    public async Task Host_SessionStorageFailing_RequestWithSessionCookie_IsNot500(string path)
    {
        var (sessions, byUser) = NewTables();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser);
        await using var _f = factory;
        Assert.NotEqual(HttpStatusCode.InternalServerError, (await client.GetAsync(path)).StatusCode); // control: healthy

        sessions.ReadFault = _ => new HttpRequestException("storage unreachable");

        Assert.NotEqual(HttpStatusCode.InternalServerError, (await client.GetAsync(path)).StatusCode);
    }

    /// <summary>
    /// A read that returns null must not lead the cookie handler to remove or overwrite the row: the cookie
    /// presented during the outage works again once the cipher does.
    /// </summary>
    [Fact]
    public async Task Host_CipherOutage_SignsTheUserOutOnlyUntilItEnds()
    {
        var (sessions, byUser) = NewTables();
        var cipher = new SwitchableCipher();
        var (factory, client, cookie) = await SignedInHostAsync(sessions, byUser, cipher);
        await using var _f = factory;
        var row = Assert.Single(await RowsAsync(sessions));

        cipher.DecryptDown = true;
        // Signed out: the cookie scheme challenges.
        Assert.Equal(HttpStatusCode.Found, (await client.GetAsync("/api/auth/session")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.PostAsync("/api/auth/logout", null)).StatusCode);
        await SignInAsync(client); // still carrying the unreadable session's cookie: a second session, not an overwrite

        var rows = await RowsAsync(sessions);
        Assert.Equal(2, rows.Count);
        Assert.Equal(row.ETag, rows.Single(r => r.RowKey == row.RowKey).ETag);

        cipher.DecryptDown = false;
        var again = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/session");
        request.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.OK, (await again.SendAsync(request)).StatusCode);
    }

    [Theory]
    [InlineData("/login")]
    [InlineData("/.well-known/openid-configuration")]
    public async Task Host_RealTableTicketStore_CorruptDataRow_RequestWithSessionCookie_IsNot500(string path)
    {
        var (sessions, byUser) = NewTables();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser);
        await using var _f = factory;
        Assert.NotEqual(HttpStatusCode.InternalServerError, (await client.GetAsync(path)).StatusCode); // control: row intact

        await SetDataAsync(sessions, "%%% corrupt %%%");

        var resp = await client.GetAsync(path);
        Assert.NotEqual(HttpStatusCode.InternalServerError, resp.StatusCode);
    }

    // ---------------- a login over a session ----------------

    private static AuthenticationTicket Login(string userId)
    {
        var ticket = Ticket(userId);
        CookieSignInHelper.MarkCompletedLogin(ticket.Properties);
        return ticket;
    }

    private static DefaultHttpContext RequestOn(string key)
    {
        var context = new DefaultHttpContext();
        context.Items[IUserSessionRegistry.CurrentSessionItem] = key;
        return context;
    }

    /// <summary>A replaced key reads as a session that is gone, not as one that cannot be read.</summary>
    [Fact]
    public async Task Retrieve_ReplacedKeyOnTheSameRequest_IsAMissingSession()
    {
        var f = NewStore();
        var key = await f.Store.StoreAsync(Ticket("u-replaced"));
        var context = RequestOn(key);
        await f.Store.RenewAsync(key, Login("u-replaced"), context, default);
        var replacement = Assert.Single(await RowsAsync(f.Sessions)).RowKey;
        Assert.NotEqual(key, replacement);

        Assert.Null(await f.Store.RetrieveAsync(key, context, default));

        Assert.Null(SessionReadState.RefuseSignOut(context));
        Assert.Null(SessionReadState.UndecodableKey(context));
        Assert.Empty(f.Warnings.Lines);
        Assert.Equal(replacement, context.Items[IUserSessionRegistry.CurrentSessionItem]);
        Assert.Equal(replacement, Assert.Single(await RowsAsync(f.Sessions)).RowKey);
    }

    [Fact]
    public async Task SigningInOverASession_WhenTheNewOneCannotBeWritten_LeavesTheOldOne()
    {
        var f = NewStore();
        var key = await f.Store.StoreAsync(Ticket("u-write"));
        var row = Assert.Single(await RowsAsync(f.Sessions));
        var context = RequestOn(key);
        f.Sessions.WriteFault = Unreachable;

        await Assert.ThrowsAsync<RequestFailedException>(
            () => f.Store.RenewAsync(key, Login("u-write"), context, default));

        f.Sessions.WriteFault = null;
        Assert.Equal(row.ETag, Assert.Single(await RowsAsync(f.Sessions)).ETag);
        Assert.Equal(key, context.Items[IUserSessionRegistry.CurrentSessionItem]);
        Assert.NotNull(await f.Store.RetrieveAsync(key));
    }

    [Fact]
    public async Task SigningInOverASession_WhenTheOldOneCannotBeRemoved_Fails_AndSigningInAgainRemovesIt()
    {
        var f = NewStore();
        var key = await f.Store.StoreAsync(Ticket("u-delete"));
        var context = RequestOn(key);
        f.Sessions.DeleteFault = Unreachable;

        await Assert.ThrowsAsync<RequestFailedException>(
            () => f.Store.RenewAsync(key, Login("u-delete"), context, default));

        Assert.Equal(key, context.Items[IUserSessionRegistry.CurrentSessionItem]);
        Assert.NotNull(await f.Store.RetrieveAsync(key));

        f.Sessions.DeleteFault = null;
        await f.Store.RenewAsync(key, Login("u-delete"), RequestOn(key), default);
        Assert.Null(await f.Store.RetrieveAsync(key));
    }

    [Fact]
    public async Task Renew_WhenTheStoreCannotBeWritten_ThrowsAndLeavesTheRow()
    {
        var f = NewStore();
        var key = await f.Store.StoreAsync(Ticket("u-renew"));
        var row = Assert.Single(await RowsAsync(f.Sessions));
        f.Sessions.WriteFault = Unreachable;

        await Assert.ThrowsAsync<RequestFailedException>(
            () => f.Store.RenewAsync(key, Ticket("u-renew"), RequestOn(key), default));

        f.Sessions.WriteFault = null;
        Assert.Equal(row.ETag, Assert.Single(await RowsAsync(f.Sessions)).ETag);
    }

    [Fact]
    public async Task Host_SessionReadsFailing_SigningInAgainStartsANewSessionAndKeepsTheOld()
    {
        var (sessions, byUser) = NewTables();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser);
        await using var _f = factory;
        var row = Assert.Single(await RowsAsync(sessions));
        sessions.ReadFault = Unreachable;

        await SignInAsync(client);

        var rows = await RowsAsync(sessions);
        Assert.Equal(2, rows.Count);
        Assert.Equal(row.ETag, rows.Single(r => r.RowKey == row.RowKey).ETag);
    }

    // ---------------- sign-out ----------------

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path) =>
        client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

    private static Task UpsertSamlConnectionAsync(AuthagonalTestFactory factory) =>
        factory.SamlProviderStore.UpsertAsync(new Core.Models.SamlProviderConfig
        {
            ConnectionId = "acme",
            ConnectionName = "Acme",
            EntityId = "urn:acme",
            MetadataXml = SamlTestHelper.BuildIdpMetadata(sloUrl: "https://idp.test/slo"),
        });

    private static async Task AssertRefusedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Contains("temporarily_unavailable", await response.Content.ReadAsStringAsync());
    }

    /// <summary>Signs out through end-session's confirmation page, as a browser with no ID token does.</summary>
    private static async Task ConfirmedEndSessionAsync(HttpClient client)
    {
        var html = await client.GetStringAsync("/connect/endsession");
        var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"logout_confirm\" value=\"([^\"]+)\"");
        Assert.True(token.Success, "no confirmation page: " + html);
        var done = await client.PostAsync("/connect/endsession", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["logout_confirm"] = WebUtility.HtmlDecode(token.Groups[1].Value) }));
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
    }

    private static async Task<HttpStatusCode> SessionWithAsync(AuthagonalTestFactory factory, string cookie)
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/session");
        request.Headers.Add("Cookie", cookie);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Theory]
    [InlineData("GET", "/connect/endsession")]
    [InlineData("POST", "/connect/endsession")]
    [InlineData("POST", "/api/auth/logout")]
    [InlineData("GET", "/saml/acme/logout")]
    public async Task Host_UnreadableSession_SignOutAnswers503AndKeepsTheCookie(string method, string path)
    {
        var (sessions, byUser) = NewTables();
        var cipher = new SwitchableCipher();
        var (factory, client, cookie) = await SignedInHostAsync(sessions, byUser, cipher);
        await using var _f = factory;
        await UpsertSamlConnectionAsync(factory);

        cipher.DecryptDown = true;
        await AssertRefusedAsync(await SendAsync(client, method, path));
        Assert.Single(await RowsAsync(sessions));

        cipher.DecryptDown = false;
        await ConfirmedEndSessionAsync(client);
        Assert.Empty(await RowsAsync(sessions));
        Assert.Equal(HttpStatusCode.Found, await SessionWithAsync(factory, cookie));
    }

    /// <summary>A 404 from the cipher's key lookup is not a missing session row.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Host_StorageFailureOrMissingCipherKey_IsNotAMissingSession(bool storage)
    {
        var (sessions, byUser) = NewTables();
        var cipher = new SwitchableCipher { Fault = new RequestFailedException(404, "key not found") };
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser, cipher);
        await using var _f = factory;

        if (storage) sessions.ReadFault = Unreachable;
        else cipher.DecryptDown = true;

        await AssertRefusedAsync(await client.GetAsync("/connect/endsession"));
        await AssertRefusedAsync(await client.PostAsync("/api/auth/logout", null));
    }

    [Fact]
    public async Task Host_NoSessionCookie_SignsOutAsUsualWhileSessionsCannotBeRead()
    {
        var (sessions, byUser) = NewTables();
        var (factory, _, _) = await SignedInHostAsync(sessions, byUser);
        await using var _f = factory;
        sessions.ReadFault = Unreachable;
        var anonymous = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/connect/endsession")).StatusCode);
        Assert.Equal(HttpStatusCode.Found, (await anonymous.PostAsync("/api/auth/logout", null)).StatusCode);
    }

    [Theory]
    [InlineData("GET", "/connect/endsession", HttpStatusCode.OK)]
    [InlineData("POST", "/connect/endsession", HttpStatusCode.OK)]
    [InlineData("POST", "/api/auth/logout", HttpStatusCode.Found)]
    [InlineData("GET", "/saml/acme/logout", HttpStatusCode.Found)]
    public async Task Host_UndecodableRow_SigningOutRemovesItAndClearsTheCookie(
        string method, string path, HttpStatusCode expected)
    {
        var (sessions, byUser) = NewTables();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser);
        await using var _f = factory;
        await UpsertSamlConnectionAsync(factory);
        await SetDataAsync(sessions, "AQIDBAU=");

        var response = await SendAsync(client, method, path);

        Assert.Equal(expected, response.StatusCode);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"),
            v => v.StartsWith(".AspNetCore.Cookies=;", StringComparison.Ordinal));
        Assert.Empty(await RowsAsync(sessions));
        Assert.Empty(await byUser.QueryAsync<SessionIndexEntity>().ToListAsync());
    }

    [Fact]
    public async Task Host_UnreadableSession_IdpLogoutRequestAnswers503_AndItsRetryIsNotAReplay()
    {
        var (sessions, byUser) = NewTables();
        var cipher = new SwitchableCipher();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser, cipher, azurite.ConnectionString);
        await using var _f = factory;
        await UpsertSamlConnectionAsync(factory);
        var path = SamlSpKeySloEndpointTests.SignedSloPath(
            "acme", SamlSpKeySloEndpointTests.LogoutRequestXml("acme", "test@example.com"));

        cipher.DecryptDown = true;
        await AssertRefusedAsync(await client.GetAsync(path));
        Assert.Single(await RowsAsync(sessions));

        var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Found, (await anonymous.GetAsync(path)).StatusCode);
    }
}
