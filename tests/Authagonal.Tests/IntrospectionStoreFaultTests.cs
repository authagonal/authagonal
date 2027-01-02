using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Protocol;
using Authagonal.Protocol.Models;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Authagonal.Tests;

/// <summary>
/// A store that cannot be read is a failed request to <c>/connect/introspect</c>, never <c>active: false</c>: a resource
/// server takes that to mean the token is dead. Only a token that does not read and validate as a JWT is inactive.
/// </summary>
public sealed class IntrospectionStoreFaultTests : IAsyncLifetime
{
    private const string Acme = "org-a";
    private const string Untracked = "org-with-no-record";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;

    private string? _failing;
    private int _failOnCall;
    private int _seen;
    private int _thrown;

    public async Task InitializeAsync()
    {
        _factory.ConfigureServices = services =>
        {
            services.AddSingleton(Faulty<IRevokedTokenStore>(_factory.RevokedTokenStore));
            services.AddSingleton(Faulty<IUserStore>(_factory.UserStore));
            services.AddSingleton(Faulty<IClientStore>(_factory.ClientStore));
            services.AddSingleton(Faulty<IGrantStore>(_factory.GrantStore));
            services.AddSingleton(Faulty<IOrganizationStore>(_factory.OrganizationStore));
            services.AddSingleton(Faulty<IOrganizationMembershipStore>(_factory.OrganizationMembershipStore));
            services.AddSingleton(Faulty<IScimGroupStore>(_factory.ScimGroupStore));
            services.AddSingleton(Faulty<IScimGroupRoleMappingStore>(_factory.ScimGroupRoleMappingStore));
        };
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _factory.OrganizationStore.With(Acme, "acme", "Acme");
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Theory]
    [InlineData("IRevokedTokenStore.IsRevokedAsync", 1, Acme)]
    [InlineData("IUserStore.GetAsync", 1, Acme)]
    // The organization check's own reads.
    [InlineData("IUserStore.GetAsync", 2, Acme)]
    [InlineData("IClientStore.GetAsync", 2, Acme)]
    [InlineData("IOrganizationStore.GetAsync", 1, Acme)]
    [InlineData("IOrganizationMembershipStore.GetAsync", 1, Acme)]
    [InlineData("IScimGroupRoleMappingStore.GetAllAsync", 1, Acme)]
    [InlineData("IScimGroupStore.GetGroupsByUserIdAsync", 1, Acme)]
    [InlineData("IOrganizationMembershipStore.ListByUserAsync", 1, Untracked)]
    public async Task A_store_that_cannot_be_read_for_an_access_token_fails_the_request(
        string read, int call, string organizationId)
    {
        var user = await UserAsync(organizationId);
        var token = Sign(Claims(user.Id, organizationId));

        await AssertFailsOnceThenActiveAsync(read, call, token);
    }

    [Theory]
    [InlineData("IGrantStore.GetAsync")]
    [InlineData("IUserStore.GetAsync")]
    public async Task A_store_that_cannot_be_read_for_a_refresh_token_fails_the_request(string read)
    {
        var user = await UserAsync(Acme);
        var token = await RefreshTokenAsync(user);

        await AssertFailsOnceThenActiveAsync(read, 1, token);
    }

    [Theory]
    [InlineData("not-a-token")]
    [InlineData("invalid.jwt.token")]
    [InlineData("a.b.c.d.e")]
    [InlineData("eyJhbGciOiJFUzI1NiJ9.bm90LWpzb24.c2ln")]
    public async Task A_token_that_is_not_a_JWT_is_inactive(string token) =>
        Assert.False(await ActiveAsync(token));

    [Fact]
    public async Task A_JWT_that_does_not_validate_is_inactive()
    {
        var user = await UserAsync(Acme);
        var good = Claims(user.Id, Acme);

        var expired = Claims(user.Id, Acme);
        expired["exp"] = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds();
        var wrongIssuer = Claims(user.Id, Acme);
        wrongIssuer["iss"] = "https://somebody-else.example";
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var unknownKey = Sign(good, new SigningCredentials(
            new ECDsaSecurityKey(other) { KeyId = "unknown" }, SecurityAlgorithms.EcdsaSha256));
        var signed = Sign(good);
        var tampered = signed[..^4] + (signed[^4..] == "AAAA" ? "BBBB" : "AAAA");

        Assert.True(await ActiveAsync(signed));
        Assert.False(await ActiveAsync(Sign(expired)), "expired");
        Assert.False(await ActiveAsync(Sign(wrongIssuer)), "issuer");
        Assert.False(await ActiveAsync(unknownKey), "unknown key");
        Assert.False(await ActiveAsync(tampered), "signature");
    }

    // Signed by this server's key, which it never does with these: each is answered, and none fails the request.
    [Theory]
    [InlineData("aud", "7", false)]
    [InlineData("aud", "{\"a\":1}", false)]
    [InlineData("aud", "[1,2]", false)]
    [InlineData("sub", "7", true)]
    [InlineData("jti", "7", false)]
    [InlineData("client_id", "7", true)]
    [InlineData("org_id", "[\"org-a\"]", true)]
    [InlineData("scope", "7", true)]
    [InlineData("iat", "\"soon\"", false)]
    [InlineData("exp", "\"soon\"", false)]
    [InlineData("nbf", "\"soon\"", false)]
    public async Task A_claim_of_an_odd_type_is_answered(string claim, string json, bool active)
    {
        var user = await UserAsync(Acme);
        var claims = Claims(user.Id, Acme);
        claims[claim] = JsonSerializer.Deserialize<JsonElement>(json);

        Assert.Equal(active, await ActiveAsync(Sign(claims)));
    }

    private async Task AssertFailsOnceThenActiveAsync(string read, int call, string token)
    {
        (_failing, _failOnCall, _seen, _thrown) = (read, call, 0, 0);

        var (status, body) = await IntrospectAsync(token);

        Assert.True(_thrown == 1, $"{read} call {call} was not reached: {(int)status} {body}");
        Assert.True(status == HttpStatusCode.InternalServerError, $"{(int)status}: {body}");
        Assert.Equal("server_error", JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
        Assert.True(await ActiveAsync(token));
    }

    private T Faulty<T>(T inner) where T : class =>
        Intercept<T>.Around(inner, (method, _, call) =>
        {
            if (_failing == $"{typeof(T).Name}.{method.Name}" && ++_seen == _failOnCall)
            {
                _thrown++;
                throw new IOException("the store could not be read");
            }

            return call();
        });

    private async Task<AuthUser> UserAsync(string organizationId)
    {
        var user = await _factory.SeedTestUserAsync();
        if (organizationId == Acme)
        {
            _factory.OrganizationMembershipStore.With(Acme, user.Id);
        }
        else
        {
            user.OrganizationId = organizationId;
            await _factory.UserStore.UpdateAsync(user);
        }

        return user;
    }

    private async Task<string> RefreshTokenAsync(AuthUser user)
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
            Data = JsonSerializer.Serialize(
                new RefreshTokenData
                {
                    Scopes = ["openid"],
                    SubjectId = user.Id,
                    ClientId = AuthagonalTestFactory.AdminClientId,
                    CreatedAt = now,
                    Subject = new OidcSubject { SubjectId = user.Id },
                },
                ProtocolJsonContext.Default.RefreshTokenData),
        });
        return token;
    }

    private static Dictionary<string, object> Claims(string userId, string organizationId) => new()
    {
        ["iss"] = AuthagonalTestFactory.TestIssuer,
        ["sub"] = userId,
        ["client_id"] = AuthagonalTestFactory.TestClientId,
        ["aud"] = AuthagonalTestFactory.AdminClientId,
        ["org_id"] = organizationId,
        ["jti"] = Guid.CreateVersion7().ToString("N"),
        ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
    };

    private string Sign(Dictionary<string, object> claims, SigningCredentials? credentials = null) =>
        new JsonWebTokenHandler().CreateToken(
            JsonSerializer.Serialize(claims),
            credentials ?? _factory.Services.GetRequiredService<IKeyManager>().GetSigningCredentials(),
            new Dictionary<string, object> { ["typ"] = "at+jwt" });

    private async Task<bool> ActiveAsync(string token)
    {
        var (status, body) = await IntrospectAsync(token);
        Assert.True(status == HttpStatusCode.OK, $"{(int)status}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("active").GetBoolean();
    }

    private async Task<(HttpStatusCode, string)> IntrospectAsync(string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/introspect")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(
            Encoding.UTF8.GetBytes($"{AuthagonalTestFactory.AdminClientId}:{AuthagonalTestFactory.AdminClientSecret}")));
        var response = await _client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
