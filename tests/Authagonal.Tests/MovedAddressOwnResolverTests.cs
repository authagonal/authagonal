using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using Authagonal.Protocol;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// A host with an <see cref="IOidcSubjectResolver"/> of its own, which builds its subjects itself and does not know
/// <see cref="OidcSubject.AddressProvenAt"/>, on an account that a directory moved and that was then proven.
/// </summary>
public sealed class MovedAddressOwnResolverTests : IAsyncLifetime
{
    private const string Moved = "ada.lovelace@acme.test";
    private const string Secret = "a-secret-for-the-client-that-introspects";

    private readonly OwnResolver _resolver = new();
    private MovedAddressHost _host = null!;
    private string _userId = null!;

    public async Task InitializeAsync()
    {
        _host = await MovedAddressHost.StartAsync(
            services: services => services.AddSingleton<IOidcSubjectResolver>(_resolver));
        _userId = await _host.CreateAsync("tenant");
        await _host.SetPasswordAsync(_userId);
        await _host.MoveAsync("patch", _userId, Moved);
        Assert.StartsWith("200", await _host.ResetAsync(await _host.ResetLinkAsync(Moved)));
        Assert.NotNull(MovedAddress.ProvenAt(await _host.AccountAsync(_userId)));
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Theory]
    [InlineData("authorization code")]
    [InlineData("device flow")]
    public async Task ASignInAfterTheProof_StaysActiveThroughRefreshes(string grant)
    {
        var browser = _host.Browser();
        await MovedAddressHost.OkAsync(_host.RequestLoginAsync(browser, Moved, MovedAddressHost.GracesPassword));
        var refresh = grant == "device flow" ? await DeviceAsync(browser) : (await _host.TokensAsync(browser)).Refresh;
        await MakeTheClientConfidentialAsync();
        Assert.True(await ActiveAsync(refresh), "as issued");

        var rotated = await RefreshAsync(refresh);
        Assert.True(await ActiveAsync(rotated), "after a refresh");

        var again = await RefreshAsync(rotated);
        Assert.True(await ActiveAsync(again), "after a second refresh");

        // The server's authorize endpoint and device approval build the subject themselves.
        Assert.Equal(0, _resolver.SignIns);
        Assert.Equal(2, _resolver.Refreshes);
    }

    // The note a refresh keeps is the grant's own, so it still dates the chain from before a later proof. The server's
    // own resolver refuses such a chain, and with a resolver of the host's the token endpoint does.
    [Theory]
    [InlineData(RefreshTokenUsage.OneTime)]
    [InlineData(RefreshTokenUsage.ReUse)]
    public async Task AChainFromBeforeALaterProof_IsRefused_AndNothingIsRevoked(RefreshTokenUsage usage)
    {
        await ChangeClientAsync(client => client.RefreshTokenUsage = usage);
        var refresh = await SignInAsync();
        await MakeTheClientConfidentialAsync();
        // The chain works, as often as it is asked, until there is a later proof.
        var held = await RefreshAsync(await RefreshAsync(refresh));

        await ProveAgainAsync();
        var since = await SignInAsync();

        Assert.False(await ActiveAsync(held), "at introspection");
        Assert.Equal("400 invalid_grant", await AnswerAsync(held));
        // Refused before it was consumed, and not taken for a replay when it is presented again.
        Assert.Null((await _host.Grants.GetAsync(held))!.ConsumedAt);
        Assert.Equal("400 invalid_grant", await AnswerAsync(held));
        Assert.Equal("200", await AnswerAsync(since));
    }

    [Fact]
    public async Task AGraceRetry_IsAnswered_UntilTheChainIsFromBeforeALaterProof_AndThenRevokesNothing()
    {
        _host.Factory.Services.GetRequiredService<IOptions<AuthagonalProtocolOptions>>()
            .Value.RefreshTokenReuseGraceSeconds = 60;
        var refresh = await SignInAsync();
        await MakeTheClientConfidentialAsync();
        var rotated = await RefreshAsync(refresh);
        Assert.Equal(rotated, await RefreshAsync(refresh));

        await ProveAgainAsync();
        var since = await SignInAsync();

        Assert.Equal("400 invalid_grant", await AnswerAsync(refresh));
        Assert.Null((await _host.Grants.GetAsync(rotated))!.ConsumedAt);
        Assert.Equal("200", await AnswerAsync(since));
    }

    // The move's own revocation lost: the mark stands, and the token endpoint refuses as the server's resolver does.
    [Fact]
    public async Task AChainOfAnAccountMovedAgain_IsRefused()
    {
        var refresh = await SignInAsync();
        await MakeTheClientConfidentialAsync();

        await _host.ChangeAsync(_userId, account => account.CustomAttributes[MovedAddress.Attribute] = "moved-again|1");

        Assert.Equal("400 invalid_grant", await AnswerAsync(refresh));
        Assert.Null((await _host.Grants.GetAsync(refresh))!.ConsumedAt);
    }

    // A consumed token of such a chain is not taken for a replay, which would end the sign-ins made after the proof.
    [Fact]
    public async Task AConsumedTokenFromBeforeALaterProof_PastItsGraceWindow_IsRefused_AndALaterSignInKeepsWorking()
    {
        _host.Factory.Services.GetRequiredService<IOptions<AuthagonalProtocolOptions>>()
            .Value.RefreshTokenReuseGraceSeconds = 0;
        var refresh = await SignInAsync();
        await MakeTheClientConfidentialAsync();
        var rotated = await RefreshAsync(refresh);

        await ProveAgainAsync();
        var since = await SignInAsync();

        Assert.Equal("400 invalid_grant", await AnswerAsync(refresh));
        Assert.Equal("200", await AnswerAsync(since));
        Assert.NotNull(await _host.Grants.GetAsync(rotated));
    }

    // Whose the token is comes first: another client learns nothing of the account from it.
    [Fact]
    public async Task AnotherClientsRefreshToken_IsAnsweredAsThatClientMismatch()
    {
        await _host.Factory.ClientStore.UpsertAsync(new OAuthClient
        {
            ClientId = "another-client",
            ClientName = "Another",
            RequireClientSecret = false,
            AllowedGrantTypes = ["refresh_token"],
            AllowedScopes = ["openid", "offline_access"],
        });
        var refresh = await SignInAsync();
        await ProveAgainAsync();

        var response = await _host.Browser().PostAsync("/connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = "another-client",
            }));

        var answer = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invalid_grant", answer.GetProperty("error").GetString());
        Assert.Equal("Client ID mismatch for refresh token", answer.GetProperty("error_description").GetString());
    }

    // The mark of a token an administrator minted is what lets it refresh while the new address waits to be proven,
    // and the successor grant must not lose it to a resolver that says nothing of how the session signed in.
    [Fact]
    public async Task AnAdministratorsTokenForAnUnprovenAddress_KeepsRefreshing_WhereTheResolverGivesNoSignInMethod()
    {
        _resolver.LeavesOutTheSignInMethod = true;
        await _host.MoveAsync("patch", _userId, "ada.king@acme.test");
        Assert.True(await _host.WaitsForProofAsync(_userId));
        var minted = await MovedAddressHost.OkAsync(_host.Admin.PostAsync(
            $"/api/v1/token?clientId={AuthagonalTestFactory.TestClientId}&userId={_userId}&scopes={Uri.EscapeDataString("openid offline_access")}", null));
        await MakeTheClientConfidentialAsync();

        var rotated = await RefreshAsync(minted.GetProperty("refresh_token").GetString()!);

        await RefreshAsync(rotated);
        Assert.Equal(2, _resolver.Refreshes);
    }

    // The reuse grace window is judged on when the retry arrived, not on when the checks ahead of its redemption
    // were done.
    [Fact]
    public async Task ARetryInsideTheReuseWindow_IsAnswered_HoweverLongTheReadsAheadOfItsRedemptionTake()
    {
        _host.Factory.Services.GetRequiredService<IOptions<AuthagonalProtocolOptions>>()
            .Value.RefreshTokenReuseGraceSeconds = 3;
        var other = await SignInAsync();
        var presented = await SignInAsync();
        await MakeTheClientConfidentialAsync();
        var rotated = await RefreshAsync(presented);
        var slow = true;
        _host.OnUserCall = async (method, _) =>
        {
            if (method != "GetAsync" || !slow)
                return;
            slow = false;
            await Task.Delay(TimeSpan.FromSeconds(4));
        };

        Assert.Equal(rotated, await RefreshAsync(presented));

        Assert.False(slow);
        Assert.Equal("200", await AnswerAsync(rotated));
        Assert.Equal("200", await AnswerAsync(other));
    }

    // Data this server did not write is left to the redemption, which refuses an expired token whatever it holds.
    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    public async Task AnExpiredRefreshGrantHoldingOtherData_IsAnsweredByTheRedemption(string data)
    {
        await MakeTheClientConfidentialAsync();
        var token = Guid.NewGuid().ToString("N");
        await _host.Grants.StoreAsync(new PersistedGrant
        {
            Key = token,
            Type = PersistedGrantTypes.RefreshToken,
            SubjectId = _userId,
            ClientId = AuthagonalTestFactory.TestClientId,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-2),
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
            Data = data,
        });

        Assert.Equal("400 invalid_grant", await AnswerAsync(token));
    }

    private async Task<string> SignInAsync()
    {
        var browser = _host.Browser();
        // The client may already have its secret, which the redemption of the code then sends.
        await MovedAddressHost.OkAsync(_host.RequestLoginAsync(browser, Moved, MovedAddressHost.GracesPassword));
        var verifier = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var tokens = await MovedAddressHost.OkAsync(_host.TokenAsync(new()
        {
            ["grant_type"] = GrantTypes.AuthorizationCode,
            ["code"] = await _host.CodeAsync(browser, verifier),
            ["redirect_uri"] = "https://app.test/callback",
            ["code_verifier"] = verifier,
            ["client_secret"] = Secret,
        }));
        return tokens.GetProperty("refresh_token").GetString()!;
    }

    // Moved and proven again, with the move's revocation of the chain lost.
    private Task ProveAgainAsync() => _host.ChangeAsync(_userId, account =>
        account.CustomAttributes[MovedAddress.ProvenAttribute] =
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture));

    private Task<string> AnswerAsync(string refreshToken) => MovedAddressHost.AnswerAsync(_host.TokenAsync(new()
    {
        ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["client_secret"] = Secret,
    }));

    private async Task<string> DeviceAsync(HttpClient browser)
    {
        await ChangeClientAsync(client =>
            client.AllowedGrantTypes = [.. client.AllowedGrantTypes, GrantTypes.DeviceCode]);
        var codes = await MovedAddressHost.OkAsync(_host.Browser().PostAsync("/connect/deviceauthorization",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = AuthagonalTestFactory.TestClientId, ["scope"] = "openid offline_access",
            })));
        await MovedAddressHost.OkAsync(browser.PostAsync("/api/auth/device/approve", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["user_code"] = codes.GetProperty("user_code").GetString()! })));
        var tokens = await MovedAddressHost.OkAsync(_host.TokenAsync(new()
        {
            ["grant_type"] = GrantTypes.DeviceCode, ["device_code"] = codes.GetProperty("device_code").GetString()!,
        }));
        return tokens.GetProperty("refresh_token").GetString()!;
    }

    // Introspection takes an authenticated client, and the one the token was issued to.
    private Task MakeTheClientConfidentialAsync() => ChangeClientAsync(client =>
    {
        client.RequireClientSecret = true;
        client.ClientSecretHashes = [_host.Factory.Services.GetRequiredService<PasswordHasher>().HashPassword(Secret)];
    });

    private async Task ChangeClientAsync(Action<OAuthClient> change)
    {
        var client = (await _host.Factory.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        change(client);
        await _host.Factory.ClientStore.UpsertAsync(client);
    }

    private async Task<bool> ActiveAsync(string refreshToken)
    {
        var answer = await MovedAddressHost.OkAsync(_host.Browser().PostAsync("/connect/introspect",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["token"] = refreshToken,
                ["client_id"] = AuthagonalTestFactory.TestClientId,
                ["client_secret"] = Secret,
            })));
        return answer.GetProperty("active").GetBoolean();
    }

    private async Task<string> RefreshAsync(string refreshToken)
    {
        var tokens = await MovedAddressHost.OkAsync(_host.TokenAsync(new()
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["client_secret"] = Secret,
        }));
        return tokens.GetProperty("refresh_token").GetString()!;
    }

    private sealed class OwnResolver : IOidcSubjectResolver
    {
        public int SignIns { get; private set; }
        public int Refreshes { get; private set; }
        public bool LeavesOutTheSignInMethod { get; set; }

        public Task<OidcSubjectResult> ResolveAsync(
            ClaimsPrincipal authenticatedPrincipal, OidcSubjectResolutionContext context, CancellationToken ct = default)
        {
            SignIns++;
            return Task.FromResult(OidcSubjectResult.Allow(new OidcSubject
            {
                SubjectId = authenticatedPrincipal.FindFirstValue("sub")
                    ?? authenticatedPrincipal.FindFirstValue(ClaimTypes.NameIdentifier)!,
            }));
        }

        public Task<OidcSubjectResult> ResolveRefreshAsync(
            OidcSubject priorSubject, OidcSubjectResolutionContext context, CancellationToken ct = default)
        {
            Refreshes++;
            return Task.FromResult(OidcSubjectResult.Allow(new OidcSubject
            {
                SubjectId = priorSubject.SubjectId,
                SignInMethod = LeavesOutTheSignInMethod ? null : priorSubject.SignInMethod,
                SessionId = priorSubject.SessionId,
            }));
        }
    }
}
