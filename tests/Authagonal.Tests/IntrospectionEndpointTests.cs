using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

public sealed class IntrospectionEndpointTests : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task Introspect_ValidAccessToken_ReturnsActive()
    {
        var token = await _factory.GetAdminTokenAsync(_client);

        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token,
        });
        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/introspect") { Content = form };
        request.Headers.Authorization = BasicAuth(AuthagonalTestFactory.AdminClientId, AuthagonalTestFactory.AdminClientSecret);

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("active").GetBoolean());
        Assert.Equal("Bearer", json.GetProperty("token_type").GetString());
    }

    [Fact]
    public async Task Introspect_ExpiredOrInvalidToken_ReturnsInactive()
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = "invalid.jwt.token",
        });
        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/introspect") { Content = form };
        request.Headers.Authorization = BasicAuth(AuthagonalTestFactory.AdminClientId, AuthagonalTestFactory.AdminClientSecret);

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(json.GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task Introspect_NoToken_ReturnsInactive()
    {
        var form = new FormUrlEncodedContent(new Dictionary<string, string>());
        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/introspect") { Content = form };
        request.Headers.Authorization = BasicAuth(AuthagonalTestFactory.AdminClientId, AuthagonalTestFactory.AdminClientSecret);

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(json.GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task Introspect_NoClientAuth_Returns401()
    {
        // Previously asserted 200 {"active": false}, which is the same answer a live token gets when
        // the caller simply forgot its credentials — indistinguishable from "that token is dead".
        // RFC 7662 §2.3 makes an unauthenticated call an authentication failure, and it now answers
        // like its wrong-secret sibling. Nothing about the token is disclosed either way, so this is
        // a diagnosability fix on top of the scanning defence, not a loosening of it.
        var token = await _factory.GetAdminTokenAsync(_client);

        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token,
        });

        // No client authentication
        var response = await _client.PostAsync("/connect/introspect", form);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Introspect_WrongClientSecret_Returns401()
    {
        // Previously asserted 200 {"active": false}. RFC 7662 §2.3 makes invalid client credentials
        // an authentication failure, and conflating the two is actively misleading: a resource server
        // whose secret had gone stale was told every live token was inactive, rather than that it
        // could not authenticate — so the symptom pointed at the tokens instead of at its own config.
        var token = await _factory.GetAdminTokenAsync(_client);

        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token,
        });
        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/introspect") { Content = form };
        request.Headers.Authorization = BasicAuth(AuthagonalTestFactory.AdminClientId, "wrong-secret");

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Introspect_UserAccessToken_ReturnsSub()
    {
        var user = await _factory.SeedTestUserAsync();

        // The admin client stands in for the resource server here, so the token must actually be
        // addressed to it. RFC 7662 §4 has the AS answer `active: false` for a token the caller
        // cannot use, and this fixture previously relied on that check being absent — introspecting a
        // token minted for test-client while authenticating as an unrelated client.
        var tokenClient = await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId);
        tokenClient!.Audiences.Add(AuthagonalTestFactory.AdminClientId);
        await _factory.ClientStore.UpsertAsync(tokenClient);

        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var (verifier, challenge) = GeneratePkce();
        var authorizeUrl = $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}" +
            $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}" +
            $"&response_type=code&scope=openid+profile+email" +
            $"&state=test&code_challenge={challenge}&code_challenge_method=S256";

        var authResponse = await _client.GetAsync(authorizeUrl);
        var code = HttpUtility.ParseQueryString(authResponse.Headers.Location!.Query)["code"]!;

        var tokenForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = "https://app.test/callback",
            ["code_verifier"] = verifier,
            ["client_id"] = AuthagonalTestFactory.TestClientId
        });
        var tokenResponse = await _client.PostAsync("/connect/token", tokenForm);
        var tokens = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>();
        var accessToken = tokens.GetProperty("access_token").GetString()!;

        // Introspect — use admin client as the resource server
        var introspectForm = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = accessToken,
        });
        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/introspect") { Content = introspectForm };
        request.Headers.Authorization = BasicAuth(AuthagonalTestFactory.AdminClientId, AuthagonalTestFactory.AdminClientSecret);

        var response = await _client.SendAsync(request);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(json.GetProperty("active").GetBoolean());
        Assert.Equal(user.Id, json.GetProperty("sub").GetString());
    }

    [Fact]
    public async Task Introspect_TokenForADifferentAudience_ReportsInactive()
    {
        // RFC 7662 §4. Disclosure was never the issue — a JWT is self-describing to whoever holds it
        // — but the ANSWER was wrong: a resource server introspecting a token minted for a different
        // audience was told `active: true`, which is the AS confirming a token it should have
        // rejected. A resource server that (correctly) trusts introspection over its own audience
        // check then accepted it.
        var user = await _factory.SeedTestUserAsync();
        await _client.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });

        var (verifier, challenge) = GeneratePkce();
        var authorizeUrl = $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}" +
            $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}" +
            $"&response_type=code&scope=openid" +
            $"&state=test&code_challenge={challenge}&code_challenge_method=S256";

        var authResponse = await _client.GetAsync(authorizeUrl);
        var code = HttpUtility.ParseQueryString(authResponse.Headers.Location!.Query)["code"]!;

        var tokenResponse = await _client.PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = "https://app.test/callback",
                ["code_verifier"] = verifier,
                ["client_id"] = AuthagonalTestFactory.TestClientId,
            }));
        var accessToken = (await tokenResponse.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("access_token").GetString()!;

        // The admin client is not in this token's audience.
        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/introspect")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = accessToken }),
        };
        request.Headers.Authorization = BasicAuth(AuthagonalTestFactory.AdminClientId, AuthagonalTestFactory.AdminClientSecret);

        var response = await _client.SendAsync(request);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.False(json.GetProperty("active").GetBoolean());
    }

    // What the grant holds is read only to date it against a proof of the account's address, so a row that is not in
    // this server's shape is answered from its columns, as before, where there is no such proof.
    [Theory]
    [InlineData("""{"CreationTime":"2026-01-01T00:00:00Z","Lifetime":3600,"Version":4}""")]
    [InlineData("not JSON")]
    public async Task Introspect_ARefreshGrantHoldingOtherData_ReturnsActive(string data)
    {
        var user = await _factory.SeedTestUserAsync();

        Assert.True(await IntrospectARefreshGrantHoldingAsync(user, data));
    }

    // With a proof on record the chain has to be dated from the data. One that cannot be is not known to be from
    // after the proof, and the token endpoint issues nothing for it.
    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"Scopes":["openid"],"SubjectId":"x","ClientId":"y"}""")]
    [InlineData("""{"scopes":["openid"],"subjectId":"x","clientId":"y","subject":null}""")]
    public async Task Introspect_ARefreshGrantHoldingNoSubject_OfAnAccountWithAProof_ReturnsInactive(string data)
    {
        var user = await _factory.SeedTestUserAsync();
        user.CustomAttributes[MovedAddress.ProvenAttribute] = "5";
        await _factory.UserStore.UpdateAsync(user);

        Assert.False(await IntrospectARefreshGrantHoldingAsync(user, data));
    }

    private async Task<bool> IntrospectARefreshGrantHoldingAsync(AuthUser user, string data)
    {
        var token = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        await _factory.GrantStore.StoreAsync(new PersistedGrant
        {
            Key = token,
            Type = "refresh_token",
            SubjectId = user.Id,
            ClientId = AuthagonalTestFactory.AdminClientId,
            CreatedAt = now,
            ExpiresAt = now.AddHours(1),
            Data = data,
        });

        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/introspect")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token }),
        };
        request.Headers.Authorization = BasicAuth(AuthagonalTestFactory.AdminClientId, AuthagonalTestFactory.AdminClientSecret);
        var response = await _client.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("active").GetBoolean();
    }

    private static AuthenticationHeaderValue BasicAuth(string clientId, string secret) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{secret}")));

    private static (string Verifier, string Challenge) GeneratePkce()
    {
        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var challengeBytes = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        var challenge = Convert.ToBase64String(challengeBytes)
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (verifier, challenge);
    }
}