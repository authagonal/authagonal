using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.DynamoDBv2;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// The externalId binding a SCIM client made goes with the account it names, so that neither a later account
/// of the same id nor a later create with the same externalId finds it.
/// </summary>
public abstract class ExternalIdLifecycleScenarios : IAsyncLifetime
{
    protected const string ScimClient = "scim-client";

    protected abstract Task<IUserStore> StoreAsync();

    public virtual Task InitializeAsync() => Task.CompletedTask;
    public virtual Task DisposeAsync() => Task.CompletedTask;

    protected static AuthUser NewUser(string id, string? externalId = null)
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        return new AuthUser
        {
            Id = id, Email = email, NormalizedEmail = email.ToUpperInvariant(), FirstName = "Ada", LastName = "User",
            ExternalId = externalId, ScimProvisionedByClientId = externalId is null ? null : ScimClient,
            SecurityStamp = "stamp", CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    [Fact]
    public async Task DeletingAUser_RemovesItsExternalIdRow()
    {
        var store = await StoreAsync();
        var id = Guid.NewGuid().ToString("N");
        var externalId = $"ext-{id}";
        await store.CreateAsync(NewUser(id, externalId));
        await store.SetExternalIdAsync(id, ScimClient, externalId);

        await store.DeleteAsync(id);
        // A row left behind would name whoever is next created under the id.
        await store.CreateAsync(NewUser(id));

        Assert.Null(await store.FindByExternalIdAsync(ScimClient, externalId));
    }

    [Fact]
    public async Task AfterAnAdminDelete_AnAccountOfTheSameId_DoesNotHoldTheExternalId()
    {
        await using var factory = new AuthagonalTestFactory { UserStoreOverride = await StoreAsync() };
        using var client = factory.CreateClient();
        await factory.SeedTestDataAsync();
        var admin = await factory.GetAdminTokenAsync(client);
        var (_, scim) = await factory.SeedScimClientAsync(ScimClient);
        var externalId = $"ext-{Guid.NewGuid():N}";

        var id = await CreateByScimAsync(client, scim, $"{Guid.NewGuid():N}@example.com", externalId);
        Assert.Equal(HttpStatusCode.NoContent,
            (await SendAsync(client, admin, HttpMethod.Delete, $"/api/v1/profile/{id}")).StatusCode);
        var recreated = await SendAsync(client, admin, HttpMethod.Post, "/api/v1/profile/", new
        {
            userId = id, email = $"{Guid.NewGuid():N}@example.com", password = "Test1234!",
        });
        Assert.True(recreated.IsSuccessStatusCode, await recreated.Content.ReadAsStringAsync());

        var filtered = await SendAsync(client, scim, HttpMethod.Get, $"/scim/v2/Users?filter=externalId%20eq%20%22{externalId}%22");
        Assert.Equal(0, (await filtered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("totalResults").GetInt32());
        await CreateByScimAsync(client, scim, $"{Guid.NewGuid():N}@example.com", externalId);
    }

    protected static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, string token, HttpMethod method, string url, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    protected static async Task<string> CreateByScimAsync(
        HttpClient client, string token, string userName, string externalId)
    {
        var response = await SendAsync(client, token, HttpMethod.Post, "/scim/v2/Users", new { userName, externalId });
        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }
}

public abstract class SqlExternalIdLifecycleScenarios : ExternalIdLifecycleScenarios
{
    private SqlDataSource _source = null!;

    protected abstract SqlDataSource Source();

    public override Task InitializeAsync()
    {
        _source = Source();
        return Task.CompletedTask;
    }

    public override async Task DisposeAsync() => await _source.DisposeAsync();

    protected override async Task<IUserStore> StoreAsync()
    {
        var t = await _source.EnsureTablesAsync([
            "Users", "UserEmails", "UserLogins", "UserExternalIds", "UserFirstNames", "UserLastNames"]);
        return new SqlUserStore(t["Users"], t["UserEmails"], t["UserLogins"], t["UserExternalIds"],
            t["UserFirstNames"], t["UserLastNames"], EnvPartitioner.Live);
    }
}

public sealed class SqliteExternalIdLifecycleTests : SqlExternalIdLifecycleScenarios
{
    protected override SqlDataSource Source() => SqlTestSource.Sqlite();
}

[Collection("Postgres")]
public sealed class PostgresExternalIdLifecycleTests(PostgresFixture postgres) : SqlExternalIdLifecycleScenarios
{
    protected override SqlDataSource Source() => SqlTestSource.Postgres(postgres.ConnectionString);
}

[Collection("Dynamo")]
public sealed class DynamoExternalIdLifecycleTests(DynamoFixture dynamo) : ExternalIdLifecycleScenarios
{
    private readonly IAmazonDynamoDB _db = dynamo.CreateClient();
    private readonly string _prefix = $"xl{Guid.NewGuid():N}"[..16];

    protected override async Task<IUserStore> StoreAsync()
    {
        async Task<DynamoTable> T(string name)
        {
            await DynamoTableProvisioner.EnsureTableAsync(_db, $"{_prefix}{name}");
            return new DynamoTable(_db, $"{_prefix}{name}");
        }

        return new DynamoUserStore(await T("Users"), await T("Emails"), await T("Logins"), await T("ExtIds"),
            null, null, EnvPartitioner.Live);
    }
}

[Collection("Azurite")]
public sealed class AzureExternalIdLifecycleTests(AzuriteFixture azurite) : ExternalIdLifecycleScenarios
{
    private readonly string _prefix = $"xl{Guid.NewGuid():N}"[..16];

    protected override Task<IUserStore> StoreAsync()
        => Task.FromResult<IUserStore>(AzureStores.UserStore(azurite.ConnectionString, _prefix));
}

