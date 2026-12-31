using System.Security.Claims;
using Authagonal.Core.Models;
using Authagonal.Protocol;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// Unit tests for the federation-claim flow-through in <see cref="UserStoreOidcSubjectResolver"/>.
/// `federated:*` cookie claims captured at the OIDC callback must surface on the
/// <see cref="OidcSubject.FederationClaims"/> dictionary so scope-gated emission re-releases them.
/// </summary>
public sealed class UserStoreOidcSubjectResolverTests
{
    private static UserStoreOidcSubjectResolver BuildResolver(AuthUser user)
    {
        var users = new InMemoryUserStore();
        users.CreateAsync(user).GetAwaiter().GetResult();
        return ResolverTestSupport.NewResolver(users, new InMemoryScimGroupStore(), new WritableScimGroupRoleMappingStore(), new InMemoryClientStore());
    }

    private static ClaimsPrincipal Principal(string subjectId, params (string type, string value)[] extra)
    {
        var identity = new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, subjectId));
        identity.AddClaim(new Claim("sub", subjectId));
        foreach (var (type, value) in extra)
            identity.AddClaim(new Claim(type, value));
        return new ClaimsPrincipal(identity);
    }

    private static AuthUser ActiveUser(string id = "user-1") => new()
    {
        Id = id,
        Email = "u@example.com",
        NormalizedEmail = "U@EXAMPLE.COM",
        EmailConfirmed = true,
        IsActive = true,
    };

    [Fact]
    public async Task Resolve_PromotesFederatedClaimsToFederationClaims()
    {
        var user = ActiveUser();
        var resolver = BuildResolver(user);

        var principal = Principal(user.Id,
            ("federated:LinkShareToken", "tok-abc"),
            ("federated:OrganizationId", "org-42"),
            ("federated:OrgRole", "Reader"));

        var result = await resolver.ResolveAsync(
            principal,
            new OidcSubjectResolutionContext("client-1", ["openid"], []));

        var subject = Assert.IsType<OidcSubjectResult.Allowed>(result).Subject;
        Assert.NotNull(subject.FederationClaims);
        Assert.Equal("tok-abc", subject.FederationClaims!["LinkShareToken"]);
        Assert.Equal("org-42", subject.FederationClaims["OrganizationId"]);
        Assert.Equal("Reader", subject.FederationClaims["OrgRole"]);
    }

    [Fact]
    public async Task Resolve_NoFederatedClaims_LeavesFederationClaimsNull()
    {
        var user = ActiveUser();
        var resolver = BuildResolver(user);

        var result = await resolver.ResolveAsync(
            Principal(user.Id),
            new OidcSubjectResolutionContext("client-1", ["openid"], []));

        var subject = Assert.IsType<OidcSubjectResult.Allowed>(result).Subject;
        Assert.Null(subject.FederationClaims);
    }

    /// <summary>
    /// The account's sessions ended when a directory moved it. A host that serves authorize with this resolver alone has
    /// nothing else to say so.
    /// </summary>
    [Fact]
    public async Task Resolve_AfterADirectoryChangedTheAddress_AsksForAnotherSignIn()
    {
        var user = ActiveUser();
        var context = new OidcSubjectResolutionContext("client-1", ["openid"], []);
        Assert.IsType<OidcSubjectResult.Allowed>(await BuildResolver(user).ResolveAsync(Principal(user.Id), context));

        user.Email = "moved@example.com";
        user.NormalizedEmail = "MOVED@EXAMPLE.COM";
        Assert.True(MovedAddress.TryNote(user, "u@example.com", leftConfirmed: true, NullLogger.Instance));

        var refused = Assert.IsType<OidcSubjectResult.Rejected>(await BuildResolver(user).ResolveAsync(Principal(user.Id), context));
        Assert.Equal(OidcRejection.LoginRequired, refused.Reason);
    }

    [Fact]
    public async Task Resolve_FederatedClaims_DoNotPolluteCustomAttributes()
    {
        // CustomAttributes is the per-user record. Federation values are per-session
        // — they live on FederationClaims and never bleed into the user's stored attrs.
        var user = ActiveUser();
        user.CustomAttributes["DeptCode"] = "Eng";
        var resolver = BuildResolver(user);

        var principal = Principal(user.Id,
            ("federated:LinkShareToken", "tok"));

        var result = await resolver.ResolveAsync(
            principal,
            new OidcSubjectResolutionContext("client-1", ["openid"], []));

        var subject = Assert.IsType<OidcSubjectResult.Allowed>(result).Subject;
        Assert.NotNull(subject.CustomAttributes);
        Assert.Equal("Eng", subject.CustomAttributes!["DeptCode"]);
        Assert.False(subject.CustomAttributes.ContainsKey("LinkShareToken"));
    }

    [Fact]
    public async Task ResolveRefresh_PreservesFederationClaimsFromPriorSubject()
    {
        // On refresh the cookie isn't there — federation claims must ride through
        // priorSubject.FederationClaims.
        var user = ActiveUser();
        var resolver = BuildResolver(user);

        var prior = new OidcSubject
        {
            SubjectId = user.Id,
            FederationClaims = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["LinkShareToken"] = "tok-original"
            }
        };

        var result = await resolver.ResolveRefreshAsync(
            prior,
            new OidcSubjectResolutionContext("client-1", ["openid"], []));

        var subject = Assert.IsType<OidcSubjectResult.Allowed>(result).Subject;
        Assert.NotNull(subject.FederationClaims);
        Assert.Equal("tok-original", subject.FederationClaims!["LinkShareToken"]);
    }

    private static InMemoryUserStore UserStoreWith(AuthUser user)
    {
        var users = new InMemoryUserStore();
        users.CreateAsync(user).GetAwaiter().GetResult();
        return users;
    }

    [Fact]
    public async Task Resolve_PrefersStoredUpstreamToken_OverPinnedCookieCopy()
    {
        // M3: a new authorize must read the current upstream token from the shared store, NOT the copy
        // pinned on the login cookie (which the upstream may already have rotated to death).
        var user = ActiveUser();
        var store = new InMemoryUpstreamRefreshTokenStore();
        await store.SetAsync(user.Id, "conn-1", "sid-1", "token-STORE", DateTimeOffset.UtcNow.AddHours(1));

        var resolver = ResolverTestSupport.NewResolver(
            UserStoreWith(user), new InMemoryScimGroupStore(), new WritableScimGroupRoleMappingStore(),
            new InMemoryClientStore(), upstreamTokenStore: store);

        var principal = Principal(user.Id,
            ("sid", "sid-1"),
            ("upstream_refresh_token", "token-COOKIE"),
            ("upstream_connection_id", "conn-1"));

        var result = await resolver.ResolveAsync(principal, new OidcSubjectResolutionContext("client-1", ["openid"], []));
        var subject = Assert.IsType<OidcSubjectResult.Allowed>(result).Subject;
        Assert.Equal("token-STORE", subject.UpstreamRefreshToken);
        Assert.Equal("conn-1", subject.UpstreamConnectionId);
    }

    [Fact]
    public async Task Resolve_FallsBackToCookieToken_WhenStoreHasNothing()
    {
        // First authorize, before any refresh has populated the store — the login-cookie copy seeds it.
        var user = ActiveUser();
        var resolver = ResolverTestSupport.NewResolver(
            UserStoreWith(user), new InMemoryScimGroupStore(), new WritableScimGroupRoleMappingStore(),
            new InMemoryClientStore(), upstreamTokenStore: new InMemoryUpstreamRefreshTokenStore());

        var principal = Principal(user.Id,
            ("sid", "sid-1"),
            ("upstream_refresh_token", "token-COOKIE"),
            ("upstream_connection_id", "conn-1"));

        var result = await resolver.ResolveAsync(principal, new OidcSubjectResolutionContext("client-1", ["openid"], []));
        var subject = Assert.IsType<OidcSubjectResult.Allowed>(result).Subject;
        Assert.Equal("token-COOKIE", subject.UpstreamRefreshToken);
    }

    [Fact]
    public async Task Resolve_IgnoresEmptyFederatedClaimName()
    {
        var user = ActiveUser();
        var resolver = BuildResolver(user);

        // `federated:` (no name after the prefix) should not yield a claim.
        var principal = Principal(user.Id, ("federated:", "noise"));
        var result = await resolver.ResolveAsync(
            principal,
            new OidcSubjectResolutionContext("client-1", ["openid"], []));

        var subject = Assert.IsType<OidcSubjectResult.Allowed>(result).Subject;
        Assert.Null(subject.FederationClaims);
    }
}
