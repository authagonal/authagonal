using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Server;
using Authagonal.Tests.Infrastructure;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>Ending a session from the account page removes that session's grants and no other.</summary>
[Collection("Azurite")]
public sealed class SessionRevocationGrantTests(AzuriteFixture azurite) : IAsyncLifetime
{
    private const string Email = "devices@example.com";

    private AuthagonalTestFactory _factory = null!;
    private string _userId = "";
    private string _lastSid = "";

    /// <summary>One signed-in browser, with a grant issued under its sign-in.</summary>
    private sealed record Device(HttpClient Client, string Grant);

    public async Task InitializeAsync()
    {
        var storage = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:ConnectionString"] = azurite.ConnectionString })
            .Build();
        _factory = new AuthagonalTestFactory
        {
            AzuriteConnectionString = azurite.ConnectionString,
            ConfigureServices = services =>
            {
                services.AddAuthagonalServerSideSessions(storage);
                services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, options =>
                {
                    var signingIn = options.Events.OnSigningIn;
                    options.Events.OnSigningIn = async context =>
                    {
                        await signingIn(context);
                        _lastSid = context.Principal!.FindFirst("sid")!.Value;
                    };
                });
            },
        };
        _factory.CreateClient().Dispose();
        await _factory.SeedTestDataAsync();
        // The sessions tables are shared by the class's collection, so each test has a user of its own.
        var user = await _factory.SeedTestUserAsync(email: Email.Replace("@", $"+{Guid.NewGuid():N}@"));
        _userId = user.Id;
        _email = user.Email;
    }

    private string _email = "";

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private IGrantStore Grants => _factory.Services.GetRequiredService<IGrantStore>();

    private async Task<Device> SignInAsync()
    {
        var client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        var response = await client.PostAsJsonAsync("/api/auth/login", new { email = _email, password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var key = "refresh-" + Guid.NewGuid().ToString("N");
        await Grants.StoreAsync(new PersistedGrant
        {
            Key = key,
            Type = PersistedGrantTypes.RefreshToken,
            SubjectId = _userId,
            SessionId = _lastSid,
            ClientId = "test-client",
            // As issued to a relying party the browser signed in to, so that "sign out other devices" keeps it.
            Data = $$$"""{"Scopes":["openid"],"SubjectId":"{{{_userId}}}","ClientId":"test-client","Subject":{"SubjectId":"{{{_userId}}}"},"FromDeviceFlow":false}""",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
        });
        return new Device(client, key);
    }

    private async Task<bool> HoldsGrantAsync(Device device) => await Grants.GetAsync(device.Grant) is not null;

    private static async Task<List<(string Id, bool Current)>> SessionsAsync(Device device) =>
        (await device.Client.GetFromJsonAsync<JsonElement>("/api/auth/sessions")).GetProperty("sessions")
            .EnumerateArray()
            .Select(s => (s.GetProperty("sessionId").GetString()!, s.GetProperty("current").GetBoolean()))
            .ToList();

    [Fact]
    public async Task EndingAnotherSession_RemovesItsGrantsOnly()
    {
        var mine = await SignInAsync();
        var other = await SignInAsync();
        var target = Assert.Single(await SessionsAsync(mine), s => !s.Current).Id;

        Assert.Equal(HttpStatusCode.OK, (await mine.Client.DeleteAsync($"/api/auth/sessions/{target}")).StatusCode);

        Assert.False(await HoldsGrantAsync(other));
        Assert.True(await HoldsGrantAsync(mine));
    }

    [Fact]
    public async Task EndingTheCurrentSession_RemovesItsGrantsOnly()
    {
        var mine = await SignInAsync();
        var other = await SignInAsync();
        var target = Assert.Single(await SessionsAsync(mine), s => s.Current).Id;

        Assert.Equal(HttpStatusCode.OK, (await mine.Client.DeleteAsync($"/api/auth/sessions/{target}")).StatusCode);

        Assert.False(await HoldsGrantAsync(mine));
        Assert.True(await HoldsGrantAsync(other));
    }

    [Fact]
    public async Task SigningOutOtherDevices_KeepsTheCurrentSessionsGrants()
    {
        var mine = await SignInAsync();
        var second = await SignInAsync();
        var third = await SignInAsync();

        var response = await mine.Client.PostAsync("/api/auth/sessions/revoke-others", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(await HoldsGrantAsync(mine));
        Assert.False(await HoldsGrantAsync(second));
        Assert.False(await HoldsGrantAsync(third));
    }

    [Fact]
    public async Task ASessionIndexedWithoutItsSid_StillLosesItsGrants()
    {
        var mine = await SignInAsync();
        var other = await SignInAsync();
        // A row as an earlier release indexed it.
        var index = new TableServiceClient(azurite.ConnectionString).GetTableClient("SessionsByUser");
        await foreach (var row in index.QueryAsync<TableEntity>(x => x.PartitionKey == _userId))
        {
            row.Remove("Sid");
            await index.UpdateEntityAsync(row, ETag.All, TableUpdateMode.Replace);
        }

        var target = Assert.Single(await SessionsAsync(mine), s => !s.Current).Id;
        Assert.Equal(HttpStatusCode.OK, (await mine.Client.DeleteAsync($"/api/auth/sessions/{target}")).StatusCode);

        Assert.False(await HoldsGrantAsync(other));
        Assert.True(await HoldsGrantAsync(mine));
    }
}
