using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Protocol;
using Authagonal.Protocol.Models;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// U-4's re-check of a session against the organisation sign-in rule, at the subject resolver (D-5, D-6): what a
/// cookie or a prior subject counts as, the refusals it earns (login_required at authorize, access_denied at
/// refresh), the admin exemption, the tid pin read from the federation claims, and the old rows that carry no
/// method. No host: a real <see cref="SignInRuleService"/> over in-memory stores.
/// </summary>
public sealed class SignInRuleSessionResolverTests
{
    private const string Domain = "acme.test";
    private const string Email = "alice@acme.test";
    private const string Conn = "acme-entra";
    private static CancellationToken Ct => CancellationToken.None;

    private static readonly OidcSubjectResolutionContext Context = new("client-1", ["openid"], []);

    private static OrganizationSignInRules Rule(
        string[] methods, Dictionary<string, List<string>>? tenantPins = null) =>
        new() { Methods = [.. methods], TenantPins = tenantPins ?? [], HostedDomainPins = [] };

    private static AuthUser ActiveUser() => new()
    {
        Id = "user-1",
        Email = Email,
        NormalizedEmail = Email.ToUpperInvariant(),
        EmailConfirmed = true,
        IsActive = true,
    };

    /// <summary>
    /// A resolver over one active user at <see cref="Email"/> and a rule service whose only organisation holds
    /// <see cref="Domain"/> (verified) with <paramref name="rule"/>, or no rule at all when null. A rule that
    /// is null still seeds the organisation, so what is under test is "no rule", not "no organisation".
    /// </summary>
    private static async Task<(UserStoreOidcSubjectResolver Resolver, SignInRuleService Rules)> BuildAsync(
        OrganizationSignInRules? rule, AuthUser? user = null)
    {
        user ??= ActiveUser();
        var users = new InMemoryUserStore();
        await users.CreateAsync(user, Ct);

        var orgs = new WritableOrganizationStore();
        await orgs.UpsertAsync(new Organization
        {
            Id = "org-acme",
            Slug = "org-acme",
            DisplayName = "Acme",
            SignInRules = rule,
            Domains = [new OrganizationDomain { Domain = Domain, VerifiedAt = DateTimeOffset.UtcNow }],
        }, Ct);

        var rules = new SignInRuleService(
            orgs,
            new InMemoryOidcProviderStore(),
            new InMemorySamlProviderStore(),
            new TestTenantContext("https://test.authagonal.local"),
            new SignInRuleSnapshots(Options.Create(new CacheOptions())));

        var resolver = ResolverTestSupport.NewResolver(
            users, new InMemoryScimGroupStore(), new WritableScimGroupRoleMappingStore(), new InMemoryClientStore(),
            signInRules: rules);
        return (resolver, rules);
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

    private static OidcSubject Subject(string? signInMethod, Dictionary<string, string>? federation = null) => new()
    {
        SubjectId = "user-1",
        SignInMethod = signInMethod,
        FederationClaims = federation,
    };

    private static void AssertRejected(OidcSubjectResult result, OidcRejection reason)
    {
        var rejected = Assert.IsType<OidcSubjectResult.Rejected>(result);
        Assert.Equal(reason, rejected.Reason);
        Assert.False(string.IsNullOrWhiteSpace(rejected.Description));
    }

    private static OidcSubject AssertAllowed(OidcSubjectResult result) =>
        Assert.IsType<OidcSubjectResult.Allowed>(result).Subject;

    // ===== R1: authorize, a recorded method ===================================================================

    [Fact]
    public async Task R1_Resolve_PasswordCookie_UnderARuleAllowingOnlyAnOidcConnection_IsLoginRequired_WithTheD4Sentence()
    {
        var (resolver, rules) = await BuildAsync(Rule([Conn]));

        var result = await resolver.ResolveAsync(
            Principal("user-1", (CookieSignInHelper.SignInMethodClaim, "password")), Context, Ct);

        AssertRejected(result, OidcRejection.LoginRequired);
        var expected = await rules.EvaluateAsync(Email, "password", ct: Ct);
        Assert.False(expected.IsAllowed);
        Assert.False(string.IsNullOrWhiteSpace(expected.ErrorDescription));
        Assert.Equal(expected.ErrorDescription, ((OidcSubjectResult.Rejected)result).Description);
    }

    [Fact]
    public async Task R1_Resolve_PasswordCookie_UnderARuleAllowingPassword_IsAllowed_AndCarriesTheMethod()
    {
        var (resolver, _) = await BuildAsync(Rule(["password", Conn]));

        var result = await resolver.ResolveAsync(
            Principal("user-1", (CookieSignInHelper.SignInMethodClaim, "password")), Context, Ct);

        Assert.Equal("password", AssertAllowed(result).SignInMethod);
    }

    // ===== R2: a cookie from before the change =================================================================

    [Fact]
    public async Task R2_Resolve_OldCookieWithAnUpstreamConnection_CountsAsThatConnection()
    {
        var oldCookie = Principal("user-1", ("upstream_connection_id", Conn));

        var (allowsConn, _) = await BuildAsync(Rule([Conn]));
        var allowed = AssertAllowed(await allowsConn.ResolveAsync(oldCookie, Context, Ct));
        Assert.Null(allowed.SignInMethod);

        var (allowsPassword, _) = await BuildAsync(Rule(["password"]));
        AssertRejected(await allowsPassword.ResolveAsync(oldCookie, Context, Ct), OidcRejection.LoginRequired);
    }

    [Fact]
    public async Task R2_Resolve_OldCookieWithNeitherClaim_CountsAsPassword()
    {
        var oldCookie = Principal("user-1");

        var (allowsPassword, _) = await BuildAsync(Rule(["password"]));
        var allowed = AssertAllowed(await allowsPassword.ResolveAsync(oldCookie, Context, Ct));
        Assert.Null(allowed.SignInMethod);

        var (connOnly, _) = await BuildAsync(Rule([Conn]));
        AssertRejected(await connOnly.ResolveAsync(oldCookie, Context, Ct), OidcRejection.LoginRequired);
    }

    [Fact]
    public async Task R2_Resolve_RecordedMethodWinsOverAnUpstreamConnectionClaim()
    {
        // A cookie that records a method is counted as that method, whatever else it carries.
        var (resolver, _) = await BuildAsync(Rule(["password"]));

        var result = await resolver.ResolveAsync(
            Principal("user-1",
                (CookieSignInHelper.SignInMethodClaim, "password"),
                ("upstream_connection_id", Conn)),
            Context, Ct);

        Assert.Equal("password", AssertAllowed(result).SignInMethod);
    }

    // ===== R3: refresh, a carried method =======================================================================

    [Fact]
    public async Task R3_ResolveRefresh_PasswordSubject_UnderARuleWithoutPassword_IsAccessDenied()
    {
        var (resolver, _) = await BuildAsync(Rule([Conn]));

        var result = await resolver.ResolveRefreshAsync(Subject("password"), Context, Ct);

        AssertRejected(result, OidcRejection.AccessDenied);
    }

    [Fact]
    public async Task R3_ResolveRefresh_PasswordSubject_UnderARuleWithPassword_IsAllowed_AndCarriesTheMethod()
    {
        var (resolver, _) = await BuildAsync(Rule(["password", Conn]));

        var result = await resolver.ResolveRefreshAsync(Subject("password"), Context, Ct);

        Assert.Equal("password", AssertAllowed(result).SignInMethod);
    }

    [Fact]
    public async Task R3_ResolveRefresh_ARefusedRefresh_IsAnswerAfterAnswer_AndTheSameSubjectPassesOnceTheRuleAllowsIt()
    {
        // Nothing is revoked by a refusal: it is the rule that decides, each time, on the same prior subject.
        var subject = Subject("password");

        var (without, _) = await BuildAsync(Rule([Conn]));
        AssertRejected(await without.ResolveRefreshAsync(subject, Context, Ct), OidcRejection.AccessDenied);
        AssertRejected(await without.ResolveRefreshAsync(subject, Context, Ct), OidcRejection.AccessDenied);

        var (with, _) = await BuildAsync(Rule(["password"]));
        Assert.Equal("password", AssertAllowed(await with.ResolveRefreshAsync(subject, Context, Ct)).SignInMethod);
    }

    // ===== R4: an admin-minted subject is exempt ===============================================================

    [Fact]
    public async Task R4_ResolveRefresh_AdminSubject_UnderARuleAllowingOnlyAConnection_IsAllowed_AndStaysAdmin()
    {
        var (resolver, _) = await BuildAsync(Rule([Conn]));

        var result = await resolver.ResolveRefreshAsync(Subject(SignInRuleService.AdminSignInMethod), Context, Ct);

        Assert.Equal(SignInRuleService.AdminSignInMethod, AssertAllowed(result).SignInMethod);
    }

    [Fact]
    public async Task R4_ResolveRefresh_AConnectionNamedAdmin_IsJudgedAsAConnection_NotExemptedAsAnAdminToken()
    {
        // The admin marker is not a string a connection id can be: a session that signed in through a connection
        // whose id is "admin" is checked like any other, and refused once the rule no longer lists it.
        Assert.NotEqual("admin", SignInRuleService.AdminSignInMethod);
        Assert.False(SignInRuleService.IsReservedMethodId("admin")); // nothing compares with the bare word
        Assert.True(SignInRuleService.IsReservedMethodId(SignInRuleService.AdminSignInMethod));

        var (resolver, _) = await BuildAsync(Rule([Conn]));

        AssertRejected(await resolver.ResolveRefreshAsync(Subject("admin"), Context, Ct), OidcRejection.AccessDenied);
    }

    // ===== R5: the tid pin at refresh ==========================================================================

    [Fact]
    public async Task R5_ResolveRefresh_TenantPin_IsJudgedFromTheSubjectsFederationTid_IgnoringCase()
    {
        var (resolver, _) = await BuildAsync(Rule([Conn], new() { [Conn] = ["TENANT-1"] }));

        var result = await resolver.ResolveRefreshAsync(
            Subject(Conn, new() { ["tid"] = "tenant-1" }), Context, Ct);

        Assert.Equal(Conn, AssertAllowed(result).SignInMethod);
    }

    [Fact]
    public async Task R5_ResolveRefresh_TenantPin_RefusesAnotherTenant()
    {
        var (resolver, _) = await BuildAsync(Rule([Conn], new() { [Conn] = ["tenant-9"] }));

        var result = await resolver.ResolveRefreshAsync(
            Subject(Conn, new() { ["tid"] = "tenant-1" }), Context, Ct);

        AssertRejected(result, OidcRejection.AccessDenied);
    }

    [Fact]
    public async Task R5_ResolveRefresh_TenantPin_RefusesASubjectWithNoTid()
    {
        var (resolver, _) = await BuildAsync(Rule([Conn], new() { [Conn] = ["tenant-1"] }));

        AssertRejected(await resolver.ResolveRefreshAsync(Subject(Conn), Context, Ct), OidcRejection.AccessDenied);
        AssertRejected(
            await resolver.ResolveRefreshAsync(Subject(Conn, new() { ["other"] = "x" }), Context, Ct),
            OidcRejection.AccessDenied);
    }

    [Fact]
    public async Task R5_Resolve_TenantPin_IsJudgedFromTheCookiesFederatedTid()
    {
        var (resolver, _) = await BuildAsync(Rule([Conn], new() { [Conn] = ["tenant-1"] }));

        var good = await resolver.ResolveAsync(
            Principal("user-1",
                (CookieSignInHelper.SignInMethodClaim, Conn),
                ("federated:tid", "Tenant-1")),
            Context, Ct);
        var subject = AssertAllowed(good);
        Assert.Equal(Conn, subject.SignInMethod);
        Assert.Equal("Tenant-1", subject.FederationClaims!["tid"]);

        AssertRejected(
            await resolver.ResolveAsync(
                Principal("user-1", (CookieSignInHelper.SignInMethodClaim, Conn), ("federated:tid", "tenant-2")),
                Context, Ct),
            OidcRejection.LoginRequired);

        AssertRejected(
            await resolver.ResolveAsync(
                Principal("user-1", (CookieSignInHelper.SignInMethodClaim, Conn)),
                Context, Ct),
            OidcRejection.LoginRequired);
    }

    // ===== R5b: the pin values a device grant carries =========================================================

    private static OidcSubject DeviceSubject(string? signInMethod, string? tenantId = null, string? hostedDomain = null) => new()
    {
        SubjectId = "user-1",
        SignInMethod = signInMethod,
        SignInTenantId = tenantId,
        SignInHostedDomain = hostedDomain,
    };

    [Fact]
    public async Task R5b_ResolveRefresh_ADeviceSubjectWithNoFederationClaims_IsJudgedFromItsSignInTenantId()
    {
        var (resolver, _) = await BuildAsync(Rule([Conn], new() { [Conn] = ["TENANT-1"] }));

        var allowed = AssertAllowed(await resolver.ResolveRefreshAsync(DeviceSubject(Conn, tenantId: "tenant-1"), Context, Ct));

        // Carried across the rotation, as the method is.
        Assert.Equal("tenant-1", allowed.SignInTenantId);
        Assert.Equal(Conn, allowed.SignInMethod);
    }

    [Fact]
    public async Task R5b_ResolveRefresh_ADeviceSubject_WithATenantThePinDoesNotNameOrNone_IsAccessDenied()
    {
        var (resolver, _) = await BuildAsync(Rule([Conn], new() { [Conn] = ["tenant-9"] }));

        AssertRejected(await resolver.ResolveRefreshAsync(DeviceSubject(Conn, tenantId: "tenant-1"), Context, Ct), OidcRejection.AccessDenied);
        // A device record from before the property, or approved by a session that carried no tid: as today.
        AssertRejected(await resolver.ResolveRefreshAsync(DeviceSubject(Conn), Context, Ct), OidcRejection.AccessDenied);
    }

    [Fact]
    public async Task R5b_ResolveRefresh_TheFederationClaimsTid_WinsOverTheSignInTenantId()
    {
        var (resolver, _) = await BuildAsync(Rule([Conn], new() { [Conn] = ["tenant-1"] }));

        var subject = new OidcSubject
        {
            SubjectId = "user-1",
            SignInMethod = Conn,
            FederationClaims = new Dictionary<string, string> { ["tid"] = "tenant-1" },
            SignInTenantId = "tenant-9",
        };

        AssertAllowed(await resolver.ResolveRefreshAsync(subject, Context, Ct));
    }

    [Fact]
    public async Task R5b_ResolveRefresh_ADeviceSubject_IsJudgedFromItsSignInHostedDomain()
    {
        var rule = new OrganizationSignInRules { Methods = [Conn], TenantPins = [], HostedDomainPins = [Conn] };
        var (resolver, _) = await BuildAsync(rule);

        var allowed = AssertAllowed(await resolver.ResolveRefreshAsync(DeviceSubject(Conn, hostedDomain: "ACME.test"), Context, Ct));
        Assert.Equal("ACME.test", allowed.SignInHostedDomain);

        AssertRejected(await resolver.ResolveRefreshAsync(DeviceSubject(Conn, hostedDomain: "other.test"), Context, Ct), OidcRejection.AccessDenied);
        AssertRejected(await resolver.ResolveRefreshAsync(DeviceSubject(Conn), Context, Ct), OidcRejection.AccessDenied);
    }

    [Fact]
    public async Task R5b_Resolve_TheCookiesFederatedTidAndHd_RideTheSubject_AsSignInTenantIdAndSignInHostedDomain()
    {
        var (resolver, _) = await BuildAsync(Rule([Conn], new() { [Conn] = ["tenant-1"] }));

        var subject = AssertAllowed(await resolver.ResolveAsync(
            Principal("user-1",
                (CookieSignInHelper.SignInMethodClaim, Conn),
                ("federated:tid", "tenant-1"),
                ("federated:hd", "acme.test")),
            Context, Ct));

        Assert.Equal("tenant-1", subject.SignInTenantId);
        Assert.Equal("acme.test", subject.SignInHostedDomain);

        var bare = AssertAllowed(await (await BuildAsync(rule: null)).Resolver.ResolveAsync(
            Principal("user-1", (CookieSignInHelper.SignInMethodClaim, "password")), Context, Ct));
        Assert.Null(bare.SignInTenantId);
        Assert.Null(bare.SignInHostedDomain);
    }

    [Fact]
    public void R5b_TheNewPropertiesRoundTripInAGrant_AndAnOldRowReadsThemBackNull()
    {
        var data = RefreshData(Conn);
        data.Subject = data.Subject with { SignInTenantId = "tenant-1", SignInHostedDomain = "acme.test" };
        var json = JsonSerializer.Serialize(data, ProtocolJsonContext.Default.RefreshTokenData);
        Assert.Contains("\"SignInTenantId\":\"tenant-1\"", json);
        Assert.Contains("\"SignInHostedDomain\":\"acme.test\"", json);

        var read = JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.RefreshTokenData)!;
        Assert.Equal("tenant-1", read.Subject.SignInTenantId);
        Assert.Equal("acme.test", read.Subject.SignInHostedDomain);

        var node = JsonNode.Parse(json)!.AsObject();
        var subject = node["Subject"]!.AsObject();
        Assert.True(subject.Remove("SignInTenantId"));
        Assert.True(subject.Remove("SignInHostedDomain"));
        var old = JsonSerializer.Deserialize(node.ToJsonString(), ProtocolJsonContext.Default.RefreshTokenData)!;
        Assert.Null(old.Subject.SignInTenantId);
        Assert.Null(old.Subject.SignInHostedDomain);
        Assert.Equal(Conn, old.Subject.SignInMethod);
    }

    // ===== R6: no rule anywhere ================================================================================

    [Theory]
    [InlineData("password")]
    [InlineData("passkey")]
    [InlineData(Conn)]
    [InlineData("admin")]
    [InlineData(null)]
    public async Task R6_NoRuleAnywhere_IsAllowedAtBothEntryPoints_WhateverTheMethod(string? method)
    {
        var (resolver, rules) = await BuildAsync(rule: null);
        Assert.False(await rules.AnyRuleAsync(Ct));

        var cookie = method is null
            ? Principal("user-1")
            : Principal("user-1", (CookieSignInHelper.SignInMethodClaim, method));
        var resolved = AssertAllowed(await resolver.ResolveAsync(cookie, Context, Ct));
        Assert.Equal(method, resolved.SignInMethod);

        var refreshed = AssertAllowed(await resolver.ResolveRefreshAsync(Subject(method), Context, Ct));
        Assert.Equal(method, refreshed.SignInMethod);
    }

    [Fact]
    public async Task R6_ARuleOnAnotherDomain_DoesNotReachThisUser()
    {
        // A rule exists, so the check runs, but it is held by a domain this user is not under.
        var user = ActiveUser();
        user.Email = "bob@other.test";
        user.NormalizedEmail = "BOB@OTHER.TEST";
        var (resolver, rules) = await BuildAsync(Rule([Conn]), user);
        Assert.True(await rules.AnyRuleAsync(Ct));

        Assert.Equal("password", AssertAllowed(await resolver.ResolveAsync(
            Principal("user-1", (CookieSignInHelper.SignInMethodClaim, "password")), Context, Ct)).SignInMethod);
        Assert.Equal("password", AssertAllowed(await resolver.ResolveRefreshAsync(Subject("password"), Context, Ct)).SignInMethod);
    }

    // ===== R7: old rows =======================================================================================

    private static RefreshTokenData RefreshData(string? signInMethod) => new()
    {
        Scopes = ["openid", "offline_access"],
        SubjectId = "user-1",
        ClientId = "client-1",
        CreatedAt = DateTimeOffset.UtcNow,
        Subject = new OidcSubject { SubjectId = "user-1", SignInMethod = signInMethod },
    };

    [Fact]
    public void R7_ARefreshGrantWrittenBeforeTheProperty_ReadsBackWithANullSignInMethod()
    {
        var current = JsonSerializer.Serialize(RefreshData("passkey"), ProtocolJsonContext.Default.RefreshTokenData);
        var node = JsonNode.Parse(current)!.AsObject();
        var subject = node["Subject"]!.AsObject();
        Assert.True(subject.ContainsKey("SignInMethod"), $"the current form carries the key: {current}");

        Assert.True(subject.Remove("SignInMethod"));
        var oldJson = node.ToJsonString();
        Assert.False(JsonNode.Parse(oldJson)!["Subject"]!.AsObject().ContainsKey("SignInMethod"),
            $"the old form has no SignInMethod key: {oldJson}");
        Assert.DoesNotContain("SignInMethod", oldJson);

        var read = JsonSerializer.Deserialize(oldJson, ProtocolJsonContext.Default.RefreshTokenData);

        Assert.NotNull(read);
        Assert.Null(read.Subject.SignInMethod);
        Assert.Equal("user-1", read.Subject.SubjectId);
    }

    [Fact]
    public void R7_ARefreshGrantWithASignInMethod_RoundTrips()
    {
        var json = JsonSerializer.Serialize(RefreshData("passkey"), ProtocolJsonContext.Default.RefreshTokenData);
        Assert.Contains("\"SignInMethod\":\"passkey\"", json);

        var read = JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.RefreshTokenData);

        Assert.Equal("passkey", read!.Subject.SignInMethod);
    }

    [Fact]
    public void R7_AnAuthorizationCodeCarriesTheSignInMethodToo()
    {
        var code = new ProtocolAuthorizationCode
        {
            Code = "code-1",
            ClientId = "client-1",
            SubjectId = "user-1",
            RedirectUri = "https://app.test/callback",
            Scopes = ["openid"],
            Subject = new OidcSubject { SubjectId = "user-1", SignInMethod = Conn },
        };

        var json = JsonSerializer.Serialize(code, ProtocolJsonContext.Default.ProtocolAuthorizationCode);
        var read = JsonSerializer.Deserialize(json, ProtocolJsonContext.Default.ProtocolAuthorizationCode);

        Assert.Equal(Conn, read!.Subject.SignInMethod);
    }
}
