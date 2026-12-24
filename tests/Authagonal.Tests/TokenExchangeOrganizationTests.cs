using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// Exchanging a token that was issued before a membership changed: what the new token says about the
/// organisation is what a refresh would say at that moment.
/// </summary>
public sealed class TokenExchangeOrganizationTests : IAsyncLifetime
{
    private const string Acme = "org-a";
    private const string Gated = "billing.read";
    private const string Redirect = "https://app.test/callback";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _http = null!;
    private AuthUser _user = null!;

    public async Task InitializeAsync()
    {
        _http = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _user = await _factory.SeedTestUserAsync();
        await _factory.ScopeStore.CreateAsync(new Scope { Name = Gated, AllowedRoles = ["billing"] });
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.AllowedGrantTypes = [.. client.AllowedGrantTypes, GrantTypes.TokenExchange];
        client.AllowedScopes = [.. client.AllowedScopes, Gated, StandardScopes.Roles, StandardScopes.Groups];
        client.IncludeGroupsInTokens = true;
        await _factory.ClientStore.UpsertAsync(client);

        _factory.OrganizationStore.With(Acme, "acme", "Acme");
        SetMembership(MembershipStatus.Active, "billing");
        await _factory.ScimGroupStore.CreateAsync(new ScimGroup
        {
            Id = "reviewers", DisplayName = "Acme reviewers", OrganizationId = $"organization:{Acme}",
            MemberUserIds = [_user.Id], CreatedAt = DateTimeOffset.UtcNow,
        });
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task AnActiveMembersExchange_KeepsTheOrganizationAndWhatItGives()
    {
        var primary = await SignInAsync();

        var exchanged = await ExchangeAsync(primary);

        Assert.Equal(Acme, exchanged.Claims.GetProperty("org_id").GetString());
        Assert.Equal(["billing"], Values(exchanged.Claims, "roles"));
        Assert.Equal(["Acme reviewers"], Values(exchanged.Claims, "groups"));
        Assert.Contains(Gated, exchanged.Scopes);
    }

    [Theory]
    [InlineData(MembershipStatus.Suspended)]
    [InlineData(MembershipStatus.Removed)]
    [InlineData(MembershipStatus.Invited)]
    public async Task OnceTheMembershipDoesNotStand_TheExchangedTokenNamesNoOrganization(string status)
    {
        var primary = await SignInAsync();
        Assert.Equal(Acme, primary.Claims.GetProperty("org_id").GetString());
        // In an organisation that requires membership for tokens, an invitation is not a membership.
        _factory.OrganizationStore.With(Acme, "acme", "Acme", requireMembership: true);
        SetMembership(status, "billing");

        var exchanged = await ExchangeAsync(primary);

        AssertNoOrganization(exchanged);
    }

    [Fact]
    public async Task OnceTheOrganizationIsDisabled_TheExchangedTokenNamesNoOrganization()
    {
        var primary = await SignInAsync();
        _factory.OrganizationStore.With(Acme, "acme", "Acme", enabled: false);

        AssertNoOrganization(await ExchangeAsync(primary));
    }

    [Fact]
    public async Task ARoleTakenFromTheMembership_LeavesTheTokenAndTheScopeItOpened()
    {
        var primary = await SignInAsync();
        SetMembership(MembershipStatus.Active);

        var exchanged = await ExchangeAsync(primary);

        Assert.Equal(Acme, exchanged.Claims.GetProperty("org_id").GetString());
        Assert.Empty(Values(exchanged.Claims, "roles"));
        Assert.DoesNotContain(Gated, exchanged.Scopes);
    }

    [Fact]
    public async Task AskingForAScopeTheMembershipNoLongerOpens_IsRefused()
    {
        var primary = await SignInAsync();
        SetMembership(MembershipStatus.Suspended, "billing");

        var response = await ExchangeResponseAsync(primary, $"openid {Gated}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_scope", body.GetProperty("error").GetString());
    }

    // The gate is asked of the account's roles now, not of the roles the subject token happened to carry.
    [Fact]
    public async Task ASubjectTokenWithoutARolesClaim_KeepsTheScopeTheRoleStillOpens()
    {
        var primary = await SignInAsync(scope: $"openid {Gated}");
        Assert.False(primary.Claims.TryGetProperty("roles", out _));

        var exchanged = await ExchangeAsync(primary);

        Assert.Contains(Gated, exchanged.Scopes);
    }

    [Fact]
    public async Task AClientRestrictedToTheOrganization_IsRefusedOnceTheMembershipDoesNotStand()
    {
        var primary = await SignInAsync();
        var client = (await _factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.RestrictedToOrganizationIds = [Acme];
        await _factory.ClientStore.UpsertAsync(client);
        SetMembership(MembershipStatus.Suspended, "billing");

        var response = await ExchangeResponseAsync(primary, scope: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_target", body.GetProperty("error").GetString());
    }

    // ----- helpers -----

    private void SetMembership(string status, params string[] roles) =>
        _factory.OrganizationMembershipStore.With(Acme, _user.Id, status, roles);

    private static void AssertNoOrganization(Issued exchanged)
    {
        Assert.False(exchanged.Claims.TryGetProperty("org_id", out _), "org_id");
        Assert.False(exchanged.Claims.TryGetProperty("org_slug", out _), "org_slug");
        Assert.False(exchanged.Claims.TryGetProperty("org_name", out _), "org_name");
        Assert.Empty(Values(exchanged.Claims, "roles"));
        Assert.Empty(Values(exchanged.Claims, "groups"));
        Assert.DoesNotContain(Gated, exchanged.Scopes);
    }

    private sealed record Issued(string AccessToken, string[] Scopes, JsonElement Claims);

    private async Task<Issued> SignInAsync(string? scope = null)
    {
        var login = await _http.PostAsJsonAsync("/api/auth/login", new { email = "test@example.com", password = "Test1234!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var verifier = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var authorize = await _http.GetAsync($"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}&redirect_uri={Uri.EscapeDataString(Redirect)}" +
            $"&response_type=code&scope={Uri.EscapeDataString(scope ?? $"openid roles groups {Gated}")}&state=s1&code_challenge={challenge}&code_challenge_method=S256" +
            "&organization=acme");
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var code = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query)["code"];
        Assert.NotNull(code);

        return await IssuedAsync(await _http.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = Redirect,
            ["code_verifier"] = verifier, ["client_id"] = AuthagonalTestFactory.TestClientId,
        })));
    }

    private Task<HttpResponseMessage> ExchangeResponseAsync(Issued subject, string? scope)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = GrantTypes.TokenExchange,
            ["subject_token"] = subject.AccessToken,
            ["subject_token_type"] = "urn:ietf:params:oauth:token-type:access_token",
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        };
        if (scope is not null)
            form["scope"] = scope;
        return _http.PostAsync("/connect/token", new FormUrlEncodedContent(form));
    }

    private async Task<Issued> ExchangeAsync(Issued subject) => await IssuedAsync(await ExchangeResponseAsync(subject, scope: null));

    private static async Task<Issued> IssuedAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {text}");
        var body = JsonDocument.Parse(text).RootElement;
        var access = body.GetProperty("access_token").GetString()!;
        var payload = access.Split('.')[1].Replace('-', '+').Replace('_', '/');
        var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '='))).RootElement;
        return new Issued(access, body.GetProperty("scope").GetString()!.Split(' '), claims);
    }

    private static string[] Values(JsonElement claims, string name) =>
        !claims.TryGetProperty(name, out var claim) ? []
        : claim.ValueKind == JsonValueKind.Array ? [.. claim.EnumerateArray().Select(value => value.GetString()!).Order(StringComparer.Ordinal)]
        : [claim.GetString()!];
}
