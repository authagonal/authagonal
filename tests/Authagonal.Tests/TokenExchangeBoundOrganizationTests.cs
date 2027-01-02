using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Protocol;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Authagonal.Tests;

/// <summary>
/// An organization a host's <see cref="ITokenExchangeSubjectTransformer"/> binds an exchange to is the host's own
/// decision, not the person's standing: userinfo and introspection report it as the exchanged token says. The claim
/// that tells them so is this server's to write and nobody else's.
/// </summary>
public sealed class TokenExchangeBoundOrganizationTests : IAsyncLifetime
{
    private const string Acme = "org-a";
    private const string Beta = "org-b";
    private const string Untracked = "org-with-no-record";
    private const string Mark = "org_bound_by_host";
    private const string MarkScope = "marks";
    private const string Redirect = "https://app.test/callback";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _http = null!;
    private AuthUser _user = null!;

    public async Task InitializeAsync()
    {
        _http = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _user = await _factory.SeedTestUserAsync();
        await _factory.ScopeStore.CreateAsync(new Scope { Name = MarkScope, UserClaims = [Mark] });
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.AllowedGrantTypes = [.. client.AllowedGrantTypes, GrantTypes.TokenExchange];
        client.AllowedScopes = [.. client.AllowedScopes, MarkScope];
        await _factory.ClientStore.UpsertAsync(client);

        _factory.OrganizationStore.With(Acme, "acme", "Acme").With(Beta, "beta", "Beta");
        _factory.OrganizationMembershipStore.With(Acme, _user.Id);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Theory]
    [InlineData(Beta)] // requires a membership the person does not have
    [InlineData(Untracked)]
    public async Task AnOrganizationTheTransformerBinds_IsReportedAsTheTokenSays(string bound)
    {
        var primary = await SignInAsync();
        Bind(bound);

        var exchanged = await ExchangeAsync(primary);

        Assert.Equal(bound, Claim(exchanged, "org_id"));
        await AssertReportedAsync(exchanged, bound);
        Assert.Equal(JsonValueKind.True, Payload(exchanged).GetProperty(Mark).ValueKind);
    }

    [Fact]
    public async Task ABindingOfTheOrganizationTheStandingCheckTookAway_IsTheHostsToo()
    {
        var primary = await SignInAsync();
        _factory.OrganizationMembershipStore.With(Acme, _user.Id, MembershipStatus.Removed);
        Bind(Acme);

        var exchanged = await ExchangeAsync(primary);

        await AssertReportedAsync(exchanged, Acme);
        Assert.Equal(JsonValueKind.True, Payload(exchanged).GetProperty(Mark).ValueKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOrganizationTheTransformerLeavesAlone_IsStillDroppedOnceThePersonIsRemoved(bool restates)
    {
        var primary = await SignInAsync();
        if (restates)
            Bind(Acme);
        var exchanged = await ExchangeAsync(primary);
        Assert.False(Payload(exchanged).TryGetProperty(Mark, out _));
        await AssertReportedAsync(exchanged, Acme);

        _factory.OrganizationMembershipStore.With(Acme, _user.Id, MembershipStatus.Removed);

        await AssertReportedAsync(exchanged, null);
    }

    [Theory]
    [InlineData("the account's custom attribute")]
    [InlineData("the transformer's additional claims")]
    [InlineData("the transformer's custom attributes")]
    [InlineData("the transformer's federation claims")]
    [InlineData("a parameter of the exchange")]
    public async Task TheMarkCannotBeForged(string route)
    {
        var forged = new Dictionary<string, string> { [Mark] = "true" };
        if (route == "the account's custom attribute")
        {
            _user.CustomAttributes[Mark] = "true";
            await _factory.UserStore.UpdateAsync(_user);
        }

        var primary = await SignInAsync();
        Assert.False(Payload(primary).TryGetProperty(Mark, out _), "in the token signed in for");
        _factory.ExchangeTransformer.OnTransform = (subject, _, _, _) => OidcSubjectResult.Allow(route switch
        {
            "the transformer's additional claims" => subject with { AdditionalClaims = forged },
            "the transformer's custom attributes" => subject with { CustomAttributes = forged },
            "the transformer's federation claims" => subject with { FederationClaims = forged },
            _ => subject,
        });

        var exchanged = await ExchangeAsync(primary, route == "a parameter of the exchange" ? forged : null);

        Assert.False(Payload(exchanged).TryGetProperty(Mark, out _), "in the exchanged token");
        _factory.OrganizationMembershipStore.With(Acme, _user.Id, MembershipStatus.Removed);
        await AssertReportedAsync(exchanged, null);
    }

    [Fact]
    public async Task TheMarkCannotBeForged_ByAClientsOwnToken()
    {
        _factory.ClientCredentialsTransformer.Handler = (_, _, _) =>
            ClientCredentialsClaimsResult.Allow(new Dictionary<string, string> { [Mark] = "true", ["org_id"] = Beta });

        var token = await _factory.GetAdminTokenAsync(_http);

        Assert.Single(_factory.ClientCredentialsTransformer.Calls);
        Assert.False(Payload(token).TryGetProperty(Mark, out _));
    }

    [Fact]
    public async Task TheMarkCannotBeTakenOff()
    {
        var primary = await SignInAsync();
        var denial = new Dictionary<string, string> { [Mark] = "false" };
        _factory.ExchangeTransformer.OnTransform = (subject, _, _, _) => OidcSubjectResult.Allow(subject with
        {
            OrganizationId = Beta,
            AdditionalClaims = denial,
            CustomAttributes = denial,
        });

        var exchanged = await ExchangeAsync(primary);

        await AssertReportedAsync(exchanged, Beta);
        Assert.Equal(JsonValueKind.True, Payload(exchanged).GetProperty(Mark).ValueKind);
    }

    // The mark is not carried from one exchange to the next: the second asks what stands, as for any token.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondExchange_AsksWhetherTheBoundOrganizationStands(bool member)
    {
        var primary = await SignInAsync();
        Bind(Beta);
        var bound = await ExchangeAsync(primary);
        _factory.ExchangeTransformer.OnTransform = null;
        if (member)
            _factory.OrganizationMembershipStore.With(Beta, _user.Id);

        var again = await ExchangeAsync(bound);

        Assert.Equal(member ? Beta : null, Claim(again, "org_id"));
        Assert.False(Payload(again).TryGetProperty(Mark, out _));
    }

    // The slug and the name handed to the transformer are the old organization's: only ones it set itself are issued.
    [Theory]
    [InlineData(null, null)]
    [InlineData("beta", null)]
    [InlineData(null, "Beta")]
    [InlineData("beta", "Beta")]
    public async Task AReboundOrganization_IsNotGivenTheSlugAndNameOfTheOneItLeft(string? slug, string? name)
    {
        var primary = await SignInAsync("profile");
        Assert.Equal("acme", Claim(primary, "org_slug"));
        Assert.Equal("Acme", Claim(primary, "org_name"));
        _factory.ExchangeTransformer.OnTransform = (subject, _, _, _) => OidcSubjectResult.Allow(subject with
        {
            OrganizationId = Beta,
            OrganizationSlug = slug ?? subject.OrganizationSlug,
            OrganizationName = name ?? subject.OrganizationName,
        });

        var exchanged = await ExchangeAsync(primary);

        Assert.Equal(Beta, Claim(exchanged, "org_id"));
        Assert.Equal(slug, Claim(exchanged, "org_slug"));
        Assert.Equal(name, Claim(exchanged, "org_name"));
        await AssertReportedAsync(exchanged, Beta);
    }

    [Fact]
    public async Task ARestatedOrganization_KeepsItsSlugAndName()
    {
        var primary = await SignInAsync("profile");
        Bind(Acme);

        var exchanged = await ExchangeAsync(primary);

        Assert.Equal("acme", Claim(exchanged, "org_slug"));
        Assert.Equal("Acme", Claim(exchanged, "org_name"));
    }

    private void Bind(string organizationId) =>
        _factory.ExchangeTransformer.OnTransform = (subject, _, _, _) =>
            OidcSubjectResult.Allow(subject with { OrganizationId = organizationId });

    // What this server's own two answers about a token say of its organization; neither ever names the mark.
    private async Task AssertReportedAsync(string accessToken, string? organizationId)
    {
        var userinfo = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        userinfo.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        await _factory.ClientStore.UpsertAsync(new OAuthClient
        {
            ClientId = "resource-server",
            ClientName = "Resource server",
            RequireClientSecret = true,
            ClientSecretHashes = [_factory.Services.GetRequiredService<PasswordHasher>().HashPassword("resource-secret")],
            Audiences = [.. new JsonWebToken(accessToken).Audiences],
        });
        var introspection = new HttpRequestMessage(HttpMethod.Post, "/connect/introspect")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = accessToken, ["client_id"] = "resource-server", ["client_secret"] = "resource-secret",
            }),
        };

        foreach (var (name, request) in new[] { ("userinfo", userinfo), ("introspection", introspection) })
        {
            var response = await _http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{name} {(int)response.StatusCode} {body}");
            var answer = JsonDocument.Parse(body).RootElement;
            var named = answer.TryGetProperty("org_id", out var orgId) ? orgId.GetString() : null;
            Assert.True(named == organizationId, $"{name} names {named ?? "no organization"}: {body}");
            Assert.False(answer.TryGetProperty(Mark, out _), $"{name} answers the mark: {body}");
        }
    }

    private async Task<string> SignInAsync(string? scope = null)
    {
        var login = await _http.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var verifier = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var authorize = await _http.GetAsync($"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&redirect_uri={Uri.EscapeDataString(Redirect)}" +
            $"&response_type=code&scope={Uri.EscapeDataString($"openid {MarkScope} {scope}".TrimEnd())}&state=s1&code_challenge={challenge}&code_challenge_method=S256" +
            "&organization=acme");
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var code = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query)["code"];
        Assert.NotNull(code);

        return await AccessTokenAsync(await _http.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = Redirect,
            ["code_verifier"] = verifier, ["client_id"] = AuthagonalTestFactory.TestClientId,
        })));
    }

    private async Task<string> ExchangeAsync(string subjectToken, Dictionary<string, string>? extra = null)
    {
        var form = new Dictionary<string, string>(extra ?? [])
        {
            ["grant_type"] = GrantTypes.TokenExchange,
            ["subject_token"] = subjectToken,
            ["subject_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        };
        return await AccessTokenAsync(await _http.PostAsync("/connect/token", new FormUrlEncodedContent(form)));
    }

    private static async Task<string> AccessTokenAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("access_token").GetString()!;
    }

    private static JsonElement Payload(string token) =>
        JsonDocument.Parse(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(token.Split('.')[1])).RootElement;

    private static string? Claim(string token, string name) =>
        Payload(token).TryGetProperty(name, out var claim) ? claim.GetString() : null;
}
