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
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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

    // The sessions only: a sign-in over one also leaves a mark in this table, in a partition of its own.
    private static async Task<List<SessionEntity>> RowsAsync(TableClient sessions) =>
        await sessions.QueryAsync<SessionEntity>(row => row.PartitionKey == TableTicketStore.Partition).ToListAsync();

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

    /// <summary>The row stays until the same cookie jar signs in again, and the sign-in removes it.</summary>
    [Fact]
    public async Task Host_UndecodableRow_SignsTheUserOut_AndSigningInAgainWorks()
    {
        var (sessions, byUser) = NewTables();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser);
        await using var _f = factory;
        await SetDataAsync(sessions, "AQIDBAU=");
        var row = Assert.Single(await RowsAsync(sessions));

        Assert.Equal(HttpStatusCode.Found, (await client.GetAsync("/api/auth/session")).StatusCode);
        Assert.Equal(row.ETag, Assert.Single(await RowsAsync(sessions)).ETag);
        await SignInAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/session")).StatusCode);

        Assert.NotEqual(row.RowKey, Assert.Single(await RowsAsync(sessions)).RowKey);
        Assert.Single(await byUser.QueryAsync<SessionIndexEntity>().ToListAsync());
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
        TableClient sessions, TableClient byUser, IFieldCipher? cipher = null, string? stateConnection = null,
        HttpMessageHandler? backChannel = null, Action<IServiceCollection>? services = null)
    {
        var factory = new AuthagonalTestFactory
        {
            BackChannelLogoutHttpHandler = backChannel,
            // Where the SAML replay record is written, for a test that gets as far as writing one.
            AzuriteConnectionString = stateConnection,
            ConfigureServicesBeforeCore = s =>
            {
                s.AddHttpContextAccessor();
                if (cipher is not null) s.AddSingleton(cipher);
                s.AddSingleton(sp => new TableTicketStore(sessions, byUser, EnvPartitioner.Live,
                    sp.GetRequiredService<IHttpContextAccessor>(), sp));
                s.AddSingleton<ITicketStore>(sp => sp.GetRequiredService<TableTicketStore>());
                services?.Invoke(s);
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
    /// presented during the outage works again once the cipher does. A sign-in over the session does remove it.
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
        Assert.Equal(row.ETag, Assert.Single(await RowsAsync(sessions)).ETag);

        cipher.DecryptDown = false;
        Assert.Equal(HttpStatusCode.OK, await SessionWithAsync(factory, cookie));

        cipher.DecryptDown = true;
        await SignInAsync(client); // still carrying the unreadable session's cookie
        Assert.NotEqual(row.RowKey, Assert.Single(await RowsAsync(sessions)).RowKey);

        cipher.DecryptDown = false;
        Assert.Equal(HttpStatusCode.Found, await SessionWithAsync(factory, cookie));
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
    public async Task Renew_ThatIsNotTheCookieHandlersOwn_ThrowsAndLeavesTheRow()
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
    public async Task Host_SessionReadsFailing_SigningInAgainReplacesTheOldSession()
    {
        var (sessions, byUser) = NewTables();
        var (factory, client, cookie) = await SignedInHostAsync(sessions, byUser);
        await using var _f = factory;
        var row = Assert.Single(await RowsAsync(sessions));
        sessions.ReadFault = Unreachable;

        await SignInAsync(client);

        var replacement = Assert.Single(await RowsAsync(sessions)).RowKey;
        Assert.NotEqual(row.RowKey, replacement);
        Assert.Equal(replacement, Assert.Single(await byUser.QueryAsync<SessionIndexEntity>().ToListAsync()).RowKey);
        sessions.ReadFault = null;
        Assert.Equal(HttpStatusCode.Found, await SessionWithAsync(factory, cookie));
    }

    [Fact]
    public async Task Host_SessionReadsAndDeletesFailing_SigningInAgainStillSucceeds()
    {
        var (sessions, byUser) = NewTables();
        var (factory, client, cookie) = await SignedInHostAsync(sessions, byUser);
        await using var _f = factory;
        var row = Assert.Single(await RowsAsync(sessions));
        sessions.ReadFault = Unreachable;
        sessions.DeleteFault = Unreachable;

        await SignInAsync(client);

        var rows = await RowsAsync(sessions);
        Assert.Equal(2, rows.Count);
        Assert.Equal(row.ETag, rows.Single(r => r.RowKey == row.RowKey).ETag);
        // Still listed, so the user can revoke it; until then its cookie opens it once it can be read.
        Assert.Equal(2, (await byUser.QueryAsync<SessionIndexEntity>().ToListAsync()).Count);
        sessions.ReadFault = null;
        sessions.DeleteFault = null;
        Assert.Equal(HttpStatusCode.OK, await SessionWithAsync(factory, cookie));
    }

    [Fact]
    public async Task SigningInOverAnUnreadableSession_WhenItCannotBeRemoved_SucceedsAndWarns()
    {
        var f = NewStore();
        var key = await f.Store.StoreAsync(Ticket("u-stays"));
        var context = new DefaultHttpContext();
        f.Sessions.ReadFault = Unreachable;
        f.Sessions.DeleteFault = Unreachable;
        Assert.Null(await f.Store.RetrieveAsync(key, context, default));

        var next = await ((ITicketStore)f.Store).StoreAsync(Login("u-stays"), context, default);

        Assert.NotEqual(key, next);
        Assert.Contains(f.Warnings.Lines, l => l.Contains("could not be removed"));
        Assert.DoesNotContain(f.Warnings.Lines, l => l.Contains(key));
        Assert.Equal(2, (await RowsAsync(f.Sessions)).Count);
    }

    /// <summary>
    /// The old session is not read, so its index row under another user is not found by the sign-in. That user
    /// can still clear it from their list.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SigningInAsAnotherUserOverAnUnreadableSession_RemovesIt_AndItsListEntryCanBeRevoked(bool others)
    {
        var f = NewStore();
        var key = await f.Store.StoreAsync(Ticket("u-first"));
        var context = new DefaultHttpContext();
        f.Sessions.ReadFault = Unreachable;
        Assert.Null(await f.Store.RetrieveAsync(key, context, default));

        var next = await ((ITicketStore)f.Store).StoreAsync(Login("u-second"), context, default);

        f.Sessions.ReadFault = null;
        Assert.Equal(next, Assert.Single(await RowsAsync(f.Sessions)).RowKey);
        Assert.Equal(key, Assert.Single(await f.Store.ListAsync("u-first", null)).SessionId);

        if (others) Assert.Equal(1, await f.Store.RevokeOthersAsync("u-first", null));
        else Assert.True(await f.Store.RevokeAsync("u-first", key));

        Assert.Empty(await f.Store.ListAsync("u-first", null));
    }

    // ---------------- writes failing ----------------

    /// <summary>Rewrites the properties of the stored ticket.</summary>
    private static async Task EditPropertiesAsync(TableClient sessions, Action<AuthenticationProperties> edit)
    {
        foreach (var row in await RowsAsync(sessions))
        {
            var ticket = TicketSerializer.Default.Deserialize(Convert.FromBase64String(row.Data))!;
            edit(ticket.Properties);
            row.Data = Convert.ToBase64String(TicketSerializer.Default.Serialize(ticket));
            await sessions.UpdateEntityAsync(row, ETag.All, TableUpdateMode.Replace);
        }
    }

    [Theory]
    [InlineData(true)] // past half its lifetime
    [InlineData(false)] // due for security stamp revalidation
    public async Task Host_SessionWritesFailing_ARenewalDoesNotFailTheRequest(bool pastHalfLife)
    {
        var (sessions, byUser) = NewTables();
        var warnings = new Warnings();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser,
            services: s => s.AddLogging(b => b.AddProvider(warnings)));
        await using var _f = factory;
        var now = DateTimeOffset.UtcNow;
        await EditPropertiesAsync(sessions, p =>
        {
            p.IssuedUtc = pastHalfLife ? now.AddHours(-30) : now;
            p.ExpiresUtc = p.IssuedUtc.Value.AddHours(48);
            p.SetString("stamp_validated", (pastHalfLife ? now : now.AddDays(-1)).ToString("O"));
        });
        var row = Assert.Single(await RowsAsync(sessions));
        sessions.WriteFault = Unreachable;

        var failed = await client.GetAsync("/api/auth/session");

        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        // The browser keeps the cookie it has.
        Assert.Empty(SessionCookies(failed));
        Assert.Equal(row.ETag, Assert.Single(await RowsAsync(sessions)).ETag);
        var line = Assert.Single(warnings.Lines, l => l.Contains("could not be renewed", StringComparison.Ordinal));
        Assert.DoesNotContain(row.RowKey, line);

        sessions.WriteFault = null;
        var next = await client.GetAsync("/api/auth/session");

        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.NotEmpty(SessionCookies(next));
        Assert.NotEqual(row.ETag, Assert.Single(await RowsAsync(sessions)).ETag);
    }

    /// <summary>
    /// The session itself is written and only its entry in the user's session list is not: the renewal happened, and
    /// no later request would send its cookie, so this one does.
    /// </summary>
    [Fact]
    public async Task Host_SessionListWritesFailing_ARenewalStillSendsItsCookie()
    {
        var (sessions, byUser) = NewTables();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser);
        await using var _f = factory;
        await EditPropertiesAsync(sessions, p =>
        {
            p.IssuedUtc = DateTimeOffset.UtcNow.AddHours(-30);
            p.ExpiresUtc = p.IssuedUtc.Value.AddHours(48);
        });
        var row = Assert.Single(await RowsAsync(sessions));
        byUser.WriteFault = Unreachable;

        var response = await client.GetAsync("/api/auth/session");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(row.ETag, Assert.Single(await RowsAsync(sessions)).ETag);
        Assert.NotEmpty(SessionCookies(response));
    }

    /// <summary>
    /// A request authenticated before the user signed in again, whose renewal then cannot be written, leaves the
    /// browser with the newer sign-in's cookie.
    /// </summary>
    [Fact]
    public async Task Host_ARequestThatOutlivesASignIn_AndCannotBeRenewed_SendsNoSessionCookie()
    {
        const string hold = "X-Hold";
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (sessions, byUser) = NewTables();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser, services: s =>
            s.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, o =>
            {
                var validate = o.Events.OnValidatePrincipal;
                o.Events.OnValidatePrincipal = async context =>
                {
                    await validate(context);
                    if (!context.Request.Headers.ContainsKey(hold)) return;
                    held.TrySetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(60));
                };
            }));
        await using var _f = factory;
        await EditPropertiesAsync(sessions, p =>
        {
            p.IssuedUtc = DateTimeOffset.UtcNow.AddHours(-30);
            p.ExpiresUtc = p.IssuedUtc.Value.AddHours(48);
        });
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/session");
        request.Headers.Add(hold, "1");
        var pending = client.SendAsync(request);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(60));
        await SignInAsync(client);
        sessions.WriteFault = Unreachable;

        release.SetResult();
        var late = await pending;

        Assert.Equal(HttpStatusCode.OK, late.StatusCode);
        Assert.Empty(SessionCookies(late));
        sessions.WriteFault = null;
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/session")).StatusCode);
    }

    private static IEnumerable<string> SessionCookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Where(v => v.StartsWith(".AspNetCore.Cookies", StringComparison.Ordinal))
            : [];

    /// <summary>A host's own sign-in over the session, not marked as a completed login.</summary>
    private sealed class SignInAgain : IStartupFilter
    {
        public const string Path = "/test/sign-in-again";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, following) =>
            {
                if (context.Request.Path != Path)
                {
                    await following(context);
                    return;
                }

                var session = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                await context.SignInAsync(
                    CookieAuthenticationDefaults.AuthenticationScheme, session.Principal!, session.Properties);
            });
            next(app);
        };
    }

    private sealed class OwnSigningIn : CookieAuthenticationEvents
    {
        public override Task SigningIn(CookieSigningInContext context) => Task.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a host's events class that overrides SigningIn
    public async Task Host_SessionWritesFailing_AHostsOwnSignInStillFails(bool ownEvents)
    {
        var (sessions, byUser) = NewTables();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser, services: s =>
        {
            s.AddSingleton<IStartupFilter, SignInAgain>();
            if (ownEvents)
                s.Configure<CookieAuthenticationOptions>(
                    CookieAuthenticationDefaults.AuthenticationScheme, o => o.Events = new OwnSigningIn());
        });
        await using var _f = factory;
        var row = Assert.Single(await RowsAsync(sessions));
        sessions.WriteFault = Unreachable;

        await Assert.ThrowsAsync<RequestFailedException>(() => client.GetAsync(SignInAgain.Path));

        Assert.Equal(row.ETag, Assert.Single(await RowsAsync(sessions)).ETag);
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
    [InlineData("POST", "/api/auth/logout", HttpStatusCode.Found)]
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

    private static Task<HttpResponseMessage> ConfirmAsync(HttpClient client, string token) =>
        client.PostAsync("/connect/endsession", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["logout_confirm"] = token }));

    private static async Task<string> ConfirmationTokenAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        var html = await response.Content.ReadAsStringAsync();
        var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"logout_confirm\" value=\"([^\"]+)\"");
        Assert.True(token.Success, "no confirmation page: " + html);
        return WebUtility.HtmlDecode(token.Groups[1].Value);
    }

    private static void AssertCookieCleared(HttpResponseMessage response) =>
        Assert.Contains(response.Headers.GetValues("Set-Cookie"),
            v => v.StartsWith(".AspNetCore.Cookies=;", StringComparison.Ordinal));

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Host_UndecodableRow_EndSessionAsksFirst_AndConfirmingSignsOut(string method)
    {
        var (sessions, byUser) = NewTables();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser);
        await using var _f = factory;
        await SetDataAsync(sessions, "AQIDBAU=");
        var row = Assert.Single(await RowsAsync(sessions));

        var token = await ConfirmationTokenAsync(await SendAsync(client, method, "/connect/endsession"));
        await ConfirmationTokenAsync(await ConfirmAsync(client, "not-a-token")); // asked again, nothing ended
        Assert.Equal(row.ETag, Assert.Single(await RowsAsync(sessions)).ETag);

        var done = await ConfirmAsync(client, token);

        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        AssertCookieCleared(done);
        Assert.Empty(await RowsAsync(sessions));
        Assert.Empty(await byUser.QueryAsync<SessionIndexEntity>().ToListAsync());
    }

    [Fact]
    public async Task Host_UndecodableRow_AConfirmationForAnotherSessionDoesNotEndThisOne()
    {
        var (sessions, byUser) = NewTables();
        var (factory, client, _) = await SignedInHostAsync(sessions, byUser);
        await using var _f = factory;
        var other = factory.CreateClient(new() { AllowAutoRedirect = false });
        await SignInAsync(other);
        await SetDataAsync(sessions, "AQIDBAU=");
        var token = await ConfirmationTokenAsync(await client.GetAsync("/connect/endsession"));

        await ConfirmationTokenAsync(await ConfirmAsync(other, token));

        Assert.Equal(2, (await RowsAsync(sessions)).Count);
    }

    /// <summary>A host with a back-channel client the signed-in user holds a refresh token of, the row corrupted.</summary>
    private async Task<(AuthagonalTestFactory Factory, HttpClient Client, BackChannelLogoutRecorder Sent, string UserId)>
        UndecodableSessionWithRelyingPartyAsync(
            string? stateConnection = null, (FaultyTableClient Sessions, FaultyTableClient ByUser)? tables = null)
    {
        var (sessions, byUser) = tables ?? NewTables();
        var sent = new BackChannelLogoutRecorder();
        var (factory, client, _) = await SignedInHostAsync(
            sessions, byUser, stateConnection: stateConnection, backChannel: sent);
        await UpsertSamlConnectionAsync(factory);
        await factory.ClientStore.UpsertAsync(new Core.Models.OAuthClient
        {
            ClientId = "rp",
            ClientName = "Relying party",
            BackChannelLogoutUri = "https://rp.example/logout",
        });
        var userId = Assert.Single(await RowsAsync(sessions)).UserId;
        await factory.GrantStore.StoreAsync(new Core.Models.PersistedGrant
        {
            Key = Guid.NewGuid().ToString("N"),
            Type = "refresh_token",
            SubjectId = userId,
            ClientId = "rp",
            Data = "{}",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
        });
        await SetDataAsync(sessions, "AQIDBAU=");
        return (factory, client, sent, userId);
    }

    [Theory]
    [InlineData("/connect/endsession")]
    [InlineData("/api/auth/logout")]
    [InlineData("/saml/acme/logout")]
    public async Task Host_UndecodableRow_SigningOutNotifiesAndRevokesForTheRowsUser(string path)
    {
        var (factory, client, sent, userId) = await UndecodableSessionWithRelyingPartyAsync();
        await using var _f = factory;

        if (path == "/connect/endsession")
            await ConfirmAsync(client, await ConfirmationTokenAsync(await client.GetAsync(path)));
        else if (path == "/saml/acme/logout")
            await SamlLogoutConfirmationTests.ConfirmedLogoutAsync(client, "acme");
        else
            await SendAsync(client, "POST", path);

        Assert.Empty(await factory.GrantStore.GetBySubjectAsync(userId));
        // The logout token is POSTed after the response.
        for (var i = 0; i < 100 && sent.Requests.Count == 0; i++) await Task.Delay(50);
        Assert.Equal("https://rp.example/logout", Assert.Single(sent.Requests).Uri);
    }

    /// <summary>A row past its expiry is an ended session, whether or not it can be decoded.</summary>
    [Theory]
    [InlineData("/connect/endsession", "AQIDBAU=")]
    [InlineData("/api/auth/logout", "AQIDBAU=")]
    [InlineData("/saml/acme/logout", "AQIDBAU=")]
    [InlineData("/connect/endsession", "vault:v1:c29tZSBjaXBoZXJ0ZXh0")]
    public async Task Host_ExpiredUndecodableRow_SigningOutLeavesTheUsersLiveSessionItsGrants(string path, string data)
    {
        var tables = NewTables();
        var sessions = tables.Sessions;
        var (factory, client, sent, userId) = await UndecodableSessionWithRelyingPartyAsync(tables: tables);
        await using var _f = factory;
        var ended = Assert.Single(await RowsAsync(sessions));
        var live = factory.CreateClient(new() { AllowAutoRedirect = false });
        await SignInAsync(live);
        ended.Data = data;
        ended.ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        await sessions.UpdateEntityAsync(ended, ETag.All, TableUpdateMode.Replace);

        var response = await SendAsync(client, path == "/api/auth/logout" ? "POST" : "GET", path);
        // Were a confirmation asked for, the sign-out would only be done once confirmed.
        var confirm = System.Text.RegularExpressions.Regex.Match(
            await response.Content.ReadAsStringAsync(), "name=\"logout_confirm\" value=\"([^\"]+)\"");
        if (confirm.Success)
            await ConfirmAsync(client, WebUtility.HtmlDecode(confirm.Groups[1].Value));

        Assert.Single(await factory.GrantStore.GetBySubjectAsync(userId));
        // The logout token would be POSTed after the response.
        await Task.Delay(500);
        Assert.Empty(sent.Requests);
        Assert.Equal(HttpStatusCode.OK, (await live.GetAsync("/api/auth/session")).StatusCode);
    }

    /// <summary>Nothing ties an IdP's LogoutRequest to a session that cannot be decoded, so it revokes nothing.</summary>
    [Fact]
    public async Task Host_UndecodableRow_IdpLogoutRequestRevokesNothing()
    {
        var (factory, client, sent, userId) = await UndecodableSessionWithRelyingPartyAsync(azurite.ConnectionString);
        await using var _f = factory;

        var response = await client.GetAsync(SamlSpKeySloEndpointTests.SignedSloPath(
            "acme", SamlSpKeySloEndpointTests.LogoutRequestXml("acme", "someone-else@example.com")));

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Single(await factory.GrantStore.GetBySubjectAsync(userId));
        Assert.Empty(sent.Requests);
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
