using System.Net;
using System.Net.Http.Json;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Services;
using Authagonal.Server;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>A session table that hangs or refuses one write does not hold up a login or cost a browser its cookie.</summary>
[Collection("Azurite")]
public sealed class SessionStoreSlowWriteTests(AzuriteFixture azurite) : IAsyncLifetime
{
    private sealed class FaultTable(string connectionString, string name) : TableClient(connectionString, name)
    {
        public Func<string, Task>? OnDelete;
        public bool RefuseUpserts;
        public bool RefuseUpdates;
        public bool RefuseIfExistsReads;
        public Func<Task>? BeforeUpsert;
        public Func<Task>? BeforeUpdate;

        public override async Task<Response> DeleteEntityAsync(
            string partitionKey, string rowKey, ETag ifMatch = default, CancellationToken cancellationToken = default)
        {
            if (OnDelete is { } fault) await fault(rowKey);
            return await base.DeleteEntityAsync(partitionKey, rowKey, ifMatch, cancellationToken);
        }

        public override async Task<Response> UpsertEntityAsync<T>(
            T entity, TableUpdateMode mode = TableUpdateMode.Merge, CancellationToken cancellationToken = default)
        {
            if (BeforeUpsert is { } first) await first();
            return RefuseUpserts
                ? throw new RequestFailedException(500, "write refused")
                : await base.UpsertEntityAsync(entity, mode, cancellationToken);
        }

        public override async Task<Response> UpdateEntityAsync<T>(
            T entity, ETag ifMatch, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default)
        {
            if (BeforeUpdate is { } first) await first();
            return RefuseUpdates
                ? throw new RequestFailedException(500, "write refused")
                : await base.UpdateEntityAsync(entity, ifMatch, mode, cancellationToken);
        }

        public override Task<NullableResponse<T>> GetEntityIfExistsAsync<T>(
            string partitionKey, string rowKey, IEnumerable<string>? select = null,
            CancellationToken cancellationToken = default) =>
            RefuseIfExistsReads
                ? throw new RequestFailedException(500, "read refused")
                : base.GetEntityIfExistsAsync<T>(partitionKey, rowKey, select, cancellationToken);
    }

    private sealed class SwitchableCipher : IFieldCipher
    {
        public volatile string? Unreadable;

        public Task<string> ProtectAsync(string plaintext, CancellationToken ct = default) =>
            Task.FromResult("enc:" + plaintext);

        public Task<string> ResolveAsync(string stored, CancellationToken ct = default) =>
            stored == Unreadable
                ? throw new InvalidOperationException("the cipher refused the value")
                : Task.FromResult(stored.StartsWith("enc:", StringComparison.Ordinal) ? stored[4..] : stored);
    }

    private readonly AuthagonalTestFactory _factory = new();
    private readonly SwitchableCipher _cipher = new();
    private FaultTable _sessions = null!;
    private FaultTable _byUser = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _sessions = new FaultTable(azurite.ConnectionString, $"sess{Guid.NewGuid():N}");
        _byUser = new FaultTable(azurite.ConnectionString, $"sessu{Guid.NewGuid():N}");
        await _sessions.CreateIfNotExistsAsync();
        await _byUser.CreateIfNotExistsAsync();

        _factory.ConfigureServicesBeforeCore = services =>
        {
            services.AddHttpContextAccessor();
            services.AddSingleton<IFieldCipher>(_cipher);
            services.AddSingleton(sp => new TableTicketStore(_sessions, _byUser, EnvPartitioner.Live,
                sp.GetRequiredService<IHttpContextAccessor>(), sp));
            services.AddSingleton<ITicketStore>(sp => sp.GetRequiredService<TableTicketStore>());
        };
        // Every authenticated request renews the session.
        _factory.ConfigureAuthOptions = o => o.SecurityStampRevalidationMinutes = 0;
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        await _factory.SeedTestUserAsync();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private async Task<HttpResponseMessage> LoginAsync()
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response;
    }

    private async Task<SessionEntity> RowAsync() => Assert.Single(await _sessions.QueryAsync<SessionEntity>().ToListAsync());

    [Fact]
    public async Task ALoginOverAnUnreadableSession_AnswersWhileItsRemovalHangs()
    {
        await LoginAsync();
        var old = await RowAsync();
        _cipher.Unreadable = old.Data;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Ignores the cancellation token, as a call that never completes does.
        _sessions.OnDelete = key => key == old.RowKey ? release.Task : Task.CompletedTask;

        try
        {
            await LoginAsync().WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    // The two ways a renewal writes its list entry: over the row that is there, or new where there is none.
    private async Task FailTheListEntryAsync(bool listed, Func<Task>? first = null)
    {
        if (listed)
        {
            _byUser.BeforeUpdate = first;
            _byUser.RefuseUpdates = true;
            return;
        }

        await foreach (var entry in _byUser.QueryAsync<SessionIndexEntity>())
            await _byUser.DeleteEntityAsync(entry.PartitionKey, entry.RowKey);
        _byUser.BeforeUpsert = first;
        _byUser.RefuseUpserts = true;
    }

    private static bool SendsSessionCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
        && cookies.Any(c => c.StartsWith(".AspNetCore.Cookies", StringComparison.Ordinal));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARenewalWhoseListEntryCannotBeWritten_StillSendsItsCookie(bool listed)
    {
        await LoginAsync();
        var row = await RowAsync();
        await FailTheListEntryAsync(listed);

        var response = await _client.GetAsync("/api/auth/session");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(SendsSessionCookie(response));
        Assert.Equal(row.RowKey, (await RowAsync()).RowKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARenewalOfASessionRemovedMeanwhile_SendsNoCookieThoughItsListEntryFails(bool listed)
    {
        await LoginAsync();
        var row = await RowAsync();
        // Another request signs the browser out, or in again, between the two writes.
        await FailTheListEntryAsync(listed, () => _sessions.DeleteEntityAsync(row.PartitionKey, row.RowKey));

        var response = await _client.GetAsync("/api/auth/session");

        Assert.False(SendsSessionCookie(response));
    }

    // Whether it was removed is not known, so no cookie goes: the browser keeps the one it has, which still opens
    // the session where it does stand.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARenewalWhoseSessionCannotBeReadBack_SendsNoCookie_AndTheOldOneStillWorks(bool listed)
    {
        await LoginAsync();
        var row = await RowAsync();
        await FailTheListEntryAsync(listed);
        _sessions.RefuseIfExistsReads = true;

        var response = await _client.GetAsync("/api/auth/session");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(SendsSessionCookie(response));

        _sessions.RefuseIfExistsReads = _byUser.RefuseUpdates = _byUser.RefuseUpserts = false;
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
        var renewed = await RowAsync();
        Assert.Equal(row.RowKey, renewed.RowKey);
        Assert.True(renewed.ExpiresUtc >= row.ExpiresUtc);
    }
}
