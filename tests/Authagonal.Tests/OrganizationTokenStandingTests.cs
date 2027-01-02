using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Tests.Infrastructure;
using Authagonal.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>
/// An access token names the organisation it was issued for until it expires. This server's own answers about the
/// token name it only while the person still stands in that organisation.
/// </summary>
public sealed class OrganizationTokenStandingTests : BackfilledOrganizationTestBase
{
    public enum Standing { Member, Suspended, Removed }

    [Theory]
    [InlineData(Standing.Member)]
    [InlineData(Standing.Suspended)]
    [InlineData(Standing.Removed)]
    public async Task Userinfo_NamesTheOrganization_OnlyWhileThePersonStands(Standing standing)
    {
        var (accessToken, userId) = await TokenThenAsync(standing);

        var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var response = await _factory.CreateClient().SendAsync(request);

        // The token is still good for the person.
        var claims = await AnswerAsync(response);
        Assert.Equal(userId, claims.GetProperty("sub").GetString());
        AssertNamed(claims, standing, "org_id", "org_slug", "org_name");
    }

    [Theory]
    [InlineData(Standing.Member)]
    [InlineData(Standing.Suspended)]
    [InlineData(Standing.Removed)]
    public async Task Introspection_NamesTheOrganization_OnlyWhileThePersonStands(Standing standing)
    {
        var (accessToken, userId) = await TokenThenAsync(standing);

        var answer = await IntrospectAsync(accessToken);

        Assert.True(answer.GetProperty("active").GetBoolean(), answer.ToString());
        Assert.Equal(userId, answer.GetProperty("sub").GetString());
        AssertNamed(answer, standing, "org_id", "org_slug");
    }

    // The membership is asked about for an account that is no longer there too. Userinfo refuses such a token.
    [Fact]
    public async Task Introspection_NamesNoOrganization_ForADeletedAccount()
    {
        var (accessToken, userId) = await TokenThenAsync(Standing.Member);
        await _factory.UserStore.DeleteAsync(userId);

        var answer = await IntrospectAsync(accessToken);

        Assert.True(answer.GetProperty("active").GetBoolean(), answer.ToString());
        Assert.Equal(userId, answer.GetProperty("sub").GetString());
        Assert.False(answer.TryGetProperty("org_id", out _), answer.ToString());
        Assert.False(answer.TryGetProperty("org_slug", out _), answer.ToString());

        var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().SendAsync(request)).StatusCode);
    }

    // A client's own token has no sub: nobody's membership is asked about. This server issues org_id on none, so the
    // token is signed here.
    [Fact]
    public async Task Introspection_NamesTheOrganization_OfAClientsOwnToken()
    {
        var accessToken = new JsonWebTokenHandler().CreateToken(
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["iss"] = AuthagonalTestFactory.TestIssuer,
                ["aud"] = AuthagonalTestFactory.TestClientId,
                ["client_id"] = AuthagonalTestFactory.TestClientId,
                ["org_id"] = "org-acme",
                ["org_slug"] = "acme",
                ["jti"] = Guid.CreateVersion7().ToString("N"),
                ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["exp"] = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
            }),
            _factory.Services.GetRequiredService<IKeyManager>().GetSigningCredentials(),
            new Dictionary<string, object> { ["typ"] = "at+jwt" });

        var answer = await IntrospectAsync(accessToken);

        Assert.True(answer.GetProperty("active").GetBoolean(), answer.ToString());
        Assert.Equal("org-acme", answer.GetProperty("org_id").GetString());
        Assert.Equal("acme", answer.GetProperty("org_slug").GetString());
    }

    // By a resource server the token is addressed to.
    private async Task<JsonElement> IntrospectAsync(string accessToken)
    {
        await _factory.ClientStore.UpsertAsync(new OAuthClient
        {
            ClientId = "resource-server",
            ClientName = "Resource server",
            RequireClientSecret = true,
            ClientSecretHashes = [_factory.Services.GetRequiredService<PasswordHasher>().HashPassword("resource-secret")],
            Audiences = [.. new JsonWebToken(accessToken).Audiences],
        });

        return await AnswerAsync(await _factory.CreateClient().PostAsync("/connect/introspect", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["token"] = accessToken,
                ["client_id"] = "resource-server",
                ["client_secret"] = "resource-secret",
            })));
    }

    // A member's access token, and then what became of the membership.
    private async Task<(string AccessToken, string UserId)> TokenThenAsync(Standing standing)
    {
        var organization = new Organization { Id = "org-acme", Slug = "acme", DisplayName = "Acme" };
        await _factory.OrganizationStore.UpsertAsync(organization);
        var user = await TaggedUserAsync(organization.Id);
        await AdminAsync(HttpMethod.Post, $"/api/v1/organizations/{organization.Id}/members", new { userId = user.Id });
        var accessToken = (await SignInAndRedeemAsync()).GetProperty("access_token").GetString()!;
        Assert.NotNull(new JsonWebToken(accessToken).Claims.FirstOrDefault(c => c.Type == "org_id"));

        var member = $"/api/v1/organizations/{organization.Id}/members/{user.Id}";
        if (standing == Standing.Suspended)
            await AdminAsync(HttpMethod.Put, member, new { status = MembershipStatus.Suspended });
        if (standing == Standing.Removed)
            await AdminAsync(HttpMethod.Delete, member);
        return (accessToken, user.Id);
    }

    private static async Task<JsonElement> AnswerAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static void AssertNamed(JsonElement answer, Standing standing, params string[] claims)
    {
        foreach (var claim in claims)
            Assert.True(answer.TryGetProperty(claim, out _) == (standing == Standing.Member),
                $"{claim} for {standing}: {answer}");
    }
}
