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
        public Func<Task>? BeforeUpsert;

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

    [Fact]
    public async Task ARenewalWhoseListEntryCannotBeWritten_StillSendsItsCookie()
    {
        await LoginAsync();
        var row = await RowAsync();
        await foreach (var entry in _byUser.QueryAsync<SessionIndexEntity>())
            await _byUser.DeleteEntityAsync(entry.PartitionKey, entry.RowKey);
        _byUser.RefuseUpserts = true;

        var response = await _client.GetAsync("/api/auth/session");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies : [],
            c => c.StartsWith(".AspNetCore.Cookies", StringComparison.Ordinal));
        Assert.Equal(row.RowKey, (await RowAsync()).RowKey);
    }

    [Fact]
    public async Task ARenewalOfASessionRemovedMeanwhile_SendsNoCookieThoughItsListEntryFails()
    {
        await LoginAsync();
        var row = await RowAsync();
        await foreach (var entry in _byUser.QueryAsync<SessionIndexEntity>())
            await _byUser.DeleteEntityAsync(entry.PartitionKey, entry.RowKey);
        // Another request signs the browser out, or in again, between the two writes.
        _byUser.BeforeUpsert = () => _sessions.DeleteEntityAsync(row.PartitionKey, row.RowKey);
        _byUser.RefuseUpserts = true;

        var response = await _client.GetAsync("/api/auth/session");

        Assert.DoesNotContain(response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies : [],
            c => c.StartsWith(".AspNetCore.Cookies", StringComparison.Ordinal));
    }
}
