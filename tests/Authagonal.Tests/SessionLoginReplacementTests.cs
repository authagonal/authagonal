using System.Net;
using System.Net.Http.Json;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Services;
using Authagonal.Server;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// A login over a session replaces it. The old row does not stay behind where it cannot be read, and a removal that
/// does not return does not hold the login.
/// </summary>
[Collection("Azurite")]
public sealed class SessionLoginReplacementTests(AzuriteFixture azurite) : IAsyncLifetime
{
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

    /// <summary>Holds every delete until <see cref="Release"/> once armed, whatever the caller's token says.</summary>
    private sealed class HeldDeletes : HttpPipelinePolicy
    {
        private volatile TaskCompletionSource? _held;

        public void Arm() => _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _held?.TrySetResult();

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            if (_held is { } held && message.Request.Method == RequestMethod.Delete)
                await held.Task;
            await ProcessNextAsync(message, pipeline);
        }

        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) =>
            ProcessNext(message, pipeline);
    }

    private readonly AuthagonalTestFactory _factory = new();
    private readonly HeldDeletes _deletes = new();
    private readonly SwitchableCipher _cipher = new();
    private TableClient _sessions = null!;
    private TableClient _byUser = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var options = new TableClientOptions();
        options.AddPolicy(_deletes, HttpPipelinePosition.PerCall);
        var service = new TableServiceClient(azurite.ConnectionString, options);
        _sessions = service.GetTableClient($"sess{Guid.NewGuid():N}");
        _byUser = service.GetTableClient($"sessu{Guid.NewGuid():N}");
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
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        await _factory.SeedTestUserAsync();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private async Task LoginAsync()
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // The sessions only: a sign-in over one also leaves a mark in this table, in a partition of its own.
    private async Task<List<SessionEntity>> RowsAsync() =>
        await _sessions.QueryAsync<SessionEntity>(row => row.PartitionKey == TableTicketStore.Partition).ToListAsync();

    [Fact]
    public async Task ALoginOverASessionWhoseRemovalDoesNotReturn_IsNotHeld_AndTheRemovalCarriesOn()
    {
        await LoginAsync();
        var old = Assert.Single(await RowsAsync());
        _deletes.Arm();
        try
        {
            var login = LoginAsync();
            Assert.Same(login, await Task.WhenAny(login, Task.Delay(TimeSpan.FromSeconds(10))));
            await login;
            // Still there: the delete has not been made.
            Assert.Contains(await RowsAsync(), row => row.RowKey == old.RowKey);
        }
        finally
        {
            _deletes.Release();
        }

        for (var i = 0; i < 100 && (await _byUser.QueryAsync<SessionIndexEntity>().ToListAsync()).Count > 1; i++)
            await Task.Delay(50);
        Assert.NotEqual(old.RowKey, Assert.Single(await RowsAsync()).RowKey);
        Assert.Single(await _byUser.QueryAsync<SessionIndexEntity>().ToListAsync());
    }

    [Theory]
    [InlineData("undecodable")]
    [InlineData("unreadable")]
    public async Task ALoginOverASessionThatCannotBeRead_RemovesTheOldRow(string kind)
    {
        await LoginAsync();
        var old = Assert.Single(await RowsAsync());
        if (kind == "unreadable")
        {
            _cipher.Unreadable = old.Data;
        }
        else
        {
            old.Data = "AQIDBAU=";
            await _sessions.UpdateEntityAsync(old, ETag.All, TableUpdateMode.Replace);
        }

        await LoginAsync();

        Assert.NotEqual(old.RowKey, Assert.Single(await RowsAsync()).RowKey);
        Assert.Single(await _byUser.QueryAsync<SessionIndexEntity>().ToListAsync());
    }
}
