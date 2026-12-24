using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// Removing a subject's grants by type removes rows of the named types on every store, and so replay
/// detection and sign-out end the refresh tokens they are meant to end. Run over each
/// <see cref="IGrantStore"/> implementation.
/// </summary>
public abstract class GrantRemovalByTypeTestsBase : IAsyncLifetime
{
    private AuthagonalTestFactory? _factory;
    private HttpClient _client = null!;

    protected IGrantStore Store { get; private set; } = null!;

    protected abstract Task<IGrantStore> CreateStoreAsync();

    public async Task InitializeAsync() => Store = await CreateStoreAsync();

    public virtual async Task DisposeAsync()
    {
        if (_factory is not null) await _factory.DisposeAsync();
    }

    [Fact]
    public async Task RemovingByType_RemovesThatTypeAndOnlyIt()
    {
        await Store.StoreAsync(Grant("refresh-a", PersistedGrantTypes.RefreshToken));
        await Store.StoreAsync(Grant("refresh-b", PersistedGrantTypes.RefreshToken, clientId: "mobile"));
        await Store.StoreAsync(Grant("device", PersistedGrantTypes.DeviceCode));
        await Store.StoreAsync(Grant("consent", PersistedGrantTypes.Consent));
        await Store.StoreAsync(Grant("elsewhere", PersistedGrantTypes.RefreshToken, subject: "user-2"));

        await Store.RemoveBySubjectAsync("user-1", [PersistedGrantTypes.RefreshToken]);

        Assert.Null(await Store.GetAsync("refresh-a"));
        Assert.Null(await Store.GetAsync("refresh-b"));
        Assert.NotNull(await Store.GetAsync("device"));
        Assert.NotNull(await Store.GetAsync("consent"));
        Assert.NotNull(await Store.GetAsync("elsewhere"));
        Assert.Equal(
            [PersistedGrantTypes.Consent, PersistedGrantTypes.DeviceCode],
            (await Store.GetBySubjectAsync("user-1")).Select(g => g.Type).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RemovingByTypeAndClient_LeavesTheOtherClientsRows()
    {
        await Store.StoreAsync(Grant("web", PersistedGrantTypes.RefreshToken));
        await Store.StoreAsync(Grant("mobile", PersistedGrantTypes.RefreshToken, clientId: "mobile"));
        await Store.StoreAsync(Grant("consent", PersistedGrantTypes.Consent));

        await Store.RemoveBySubjectAsync("user-1", [PersistedGrantTypes.RefreshToken], "web");

        Assert.Null(await Store.GetAsync("web"));
        Assert.NotNull(await Store.GetAsync("mobile"));
        Assert.NotNull(await Store.GetAsync("consent"));
    }

    /// <summary>The row is rewritten when a token rotates; it is still removed by type afterwards.</summary>
    [Fact]
    public async Task ARotatedRow_IsStillRemovedByType()
    {
        var grant = Grant("rotated", PersistedGrantTypes.RefreshToken);
        await Store.StoreAsync(grant);
        Assert.True(await Store.TryMarkConsumedAsync(grant));

        await Store.RemoveBySubjectAsync("user-1", [PersistedGrantTypes.RefreshToken]);

        Assert.Null(await Store.GetAsync("rotated"));
        Assert.Empty(await Store.GetBySubjectAsync("user-1"));
    }

    [Fact]
    public async Task RemovingASession_RemovesThatSessionsRowsOfTheNamedTypes()
    {
        await Store.StoreAsync(Grant("laptop", PersistedGrantTypes.RefreshToken, sessionId: "sid-laptop"));
        await Store.StoreAsync(Grant("phone", PersistedGrantTypes.RefreshToken, sessionId: "sid-phone"));
        await Store.StoreAsync(Grant("consent", PersistedGrantTypes.Consent, sessionId: "sid-laptop"));

        var removed = await Store.RemoveBySessionAsync("user-1", PersistedGrantTypes.SessionBound, "sid-laptop");

        Assert.Equal(1, removed);
        Assert.Null(await Store.GetAsync("laptop"));
        Assert.NotNull(await Store.GetAsync("phone"));
        Assert.NotNull(await Store.GetAsync("consent"));
    }

    [Fact]
    public async Task ReusingARotatedToken_EndsTheSessionsRefresh()
    {
        var user = await StartHostAsync();
        var first = await SignInAsync();
        var second = await ReadRefreshTokenAsync(await PostRefreshAsync(first));

        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(first)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(second)).StatusCode);
        Assert.DoesNotContain(await Store.GetBySubjectAsync(user), g => g.Type == PersistedGrantTypes.RefreshToken);
    }

    [Fact]
    public async Task SigningOut_LeavesNoRefreshGrantRow()
    {
        var user = await StartHostAsync();
        var refreshToken = await SignInAsync();
        Assert.Contains(await Store.GetBySubjectAsync(user), g => g.Type == PersistedGrantTypes.RefreshToken);

        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync("/api/auth/logout", null)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await PostRefreshAsync(refreshToken)).StatusCode);
        Assert.Null(await Store.GetAsync(refreshToken));
        Assert.DoesNotContain(await Store.GetBySubjectAsync(user), g => g.Type == PersistedGrantTypes.RefreshToken);
    }

    private static PersistedGrant Grant(
        string handle, string type, string subject = "user-1", string clientId = "web", string? sessionId = null) => new()
    {
        Key = handle,
        Type = type,
        SubjectId = subject,
        ClientId = clientId,
        SessionId = sessionId,
        Data = "{}",
        CreatedAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
    };

    private async Task<string> StartHostAsync()
    {
        _factory = new AuthagonalTestFactory { GrantStoreDecorator = _ => Store };
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        return (await _factory.SeedTestUserAsync()).Id;
    }

    /// <summary>Signs the seeded user in and returns the refresh token the client is issued.</summary>
    private async Task<string> SignInAsync()
    {
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

        var authorize = await _client.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}" +
            $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}" +
            "&response_type=code&scope=openid+offline_access&state=t" +
            $"&code_challenge={challenge}&code_challenge_method=S256");
        var code = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query)["code"]!;

        return await ReadRefreshTokenAsync(await PostTokenAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = "https://app.test/callback",
            ["code_verifier"] = verifier,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private Task<HttpResponseMessage> PostTokenAsync(Dictionary<string, string> form) =>
        _client.PostAsync("/connect/token", new FormUrlEncodedContent(form));

    private Task<HttpResponseMessage> PostRefreshAsync(string refreshToken) =>
        PostTokenAsync(new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        });

    private static async Task<string> ReadRefreshTokenAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("refresh_token").GetString()!;
    }
}

public sealed class InMemoryGrantRemovalByTypeTests : GrantRemovalByTypeTestsBase
{
    protected override Task<IGrantStore> CreateStoreAsync() => Task.FromResult<IGrantStore>(new InMemoryGrantStore());
}

public sealed class SqliteGrantRemovalByTypeTests : GrantRemovalByTypeTestsBase
{
    private readonly SqlDataSource _source = SqlTestSource.Sqlite();

    protected override Task<IGrantStore> CreateStoreAsync() => GrantStoreBackends.SqlAsync(_source);

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _source.DisposeAsync();
    }
}

[Collection("Dynamo")]
public sealed class DynamoGrantRemovalByTypeTests(DynamoFixture dynamo) : GrantRemovalByTypeTestsBase
{
    protected override Task<IGrantStore> CreateStoreAsync() => GrantStoreBackends.DynamoAsync(dynamo);
}

[Collection("Azurite")]
public sealed class TableGrantRemovalByTypeTests(AzuriteFixture azurite) : GrantRemovalByTypeTestsBase
{
    protected override Task<IGrantStore> CreateStoreAsync() => GrantStoreBackends.TableAsync(azurite);
}
