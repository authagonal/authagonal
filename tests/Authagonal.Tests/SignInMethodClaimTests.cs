using System.Security.Claims;
using Authagonal.Core.Models;
using Authagonal.Server.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// The <c>sign_in_method</c> cookie claim: <see cref="CookieSignInHelper.SignInAsync"/> mints it exactly once,
/// an explicit method beats a parked one, and <see cref="CookieSignInHelper.PendingSignInMethod"/> reads the
/// method of a parked sign-in.
/// </summary>
public sealed class SignInMethodClaimTests
{
    private static readonly AuthUser User = new()
    {
        Id = "user-1",
        Email = "p@acme.test",
        NormalizedEmail = "P@ACME.TEST",
        SecurityStamp = "stamp",
    };

    private static async Task<ClaimsPrincipal> SignInAsync(string? signInMethod, IEnumerable<Claim>? extraClaims = null)
    {
        var captured = new CapturingAuthenticationService();
        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<IAuthenticationService>(captured)
                .AddSingleton<IServiceProviderIsService>(new NoServiceIsService())
                .BuildServiceProvider(),
        };

        await CookieSignInHelper.SignInAsync(httpContext, User, extraClaims: extraClaims, signInMethod: signInMethod);

        Assert.NotNull(captured.Principal);
        return captured.Principal!;
    }

    private static string[] MethodClaims(ClaimsPrincipal principal) =>
        [.. principal.FindAll(CookieSignInHelper.SignInMethodClaim).Select(c => c.Value)];

    [Fact]
    public void TheClaimTypeIsSignInMethod() =>
        Assert.Equal("sign_in_method", CookieSignInHelper.SignInMethodClaim);

    [Theory]
    [InlineData("password")]
    [InlineData("passkey")]
    public async Task AnExplicitMethod_IsMintedExactlyOnce(string method)
    {
        var principal = await SignInAsync(method);
        Assert.Equal([method], MethodClaims(principal));
    }

    [Fact]
    public async Task ANullMethod_TakesTheParkedOne_AndItIsNotDuplicatedByTheMerge()
    {
        var principal = await SignInAsync(null, [new Claim("sign_in_method", "conn-1")]);
        Assert.Equal(["conn-1"], MethodClaims(principal));
    }

    [Fact]
    public async Task AnExplicitMethod_BeatsTheParkedOne()
    {
        var principal = await SignInAsync("password", [new Claim("sign_in_method", "conn-1")]);
        Assert.Equal(["password"], MethodClaims(principal));
    }

    [Fact]
    public async Task ANullMethod_WithNothingParked_ReadsAsPassword()
    {
        var principal = await SignInAsync(null);
        Assert.Equal(["password"], MethodClaims(principal));
    }

    [Fact]
    public void PendingSignInMethod_OfNull_IsPassword() =>
        Assert.Equal("password", CookieSignInHelper.PendingSignInMethod(null));

    [Fact]
    public void PendingSignInMethod_OfNothingParked_IsPassword() =>
        Assert.Equal("password", CookieSignInHelper.PendingSignInMethod([]));

    [Fact]
    public void PendingSignInMethod_OfAnUpstreamConnectionAlone_IsThatConnection() =>
        Assert.Equal("o1", CookieSignInHelper.PendingSignInMethod([new Claim("upstream_connection_id", "o1")]));

    [Fact]
    public void PendingSignInMethod_OfASamlConnectionAlone_IsThatConnection() =>
        Assert.Equal("s1", CookieSignInHelper.PendingSignInMethod([new Claim("saml_connection", "s1")]));

    [Fact]
    public void PendingSignInMethod_PrefersTheSignInMethodClaim_OverTheConnectionClaims() =>
        Assert.Equal("x", CookieSignInHelper.PendingSignInMethod(
            [new Claim("upstream_connection_id", "o1"), new Claim("sign_in_method", "x")]));

    private sealed class CapturingAuthenticationService : IAuthenticationService
    {
        public ClaimsPrincipal? Principal { get; private set; }

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
            => Task.FromResult(AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
        {
            Principal = principal;
            return Task.CompletedTask;
        }
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            => Task.CompletedTask;
    }

    private sealed class NoServiceIsService : IServiceProviderIsService
    {
        public bool IsService(Type serviceType) => false;
    }
}
