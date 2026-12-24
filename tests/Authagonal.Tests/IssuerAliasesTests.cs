using Authagonal.Core.Constants;
using Authagonal.Core.Models;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.Server.Services;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace Authagonal.Tests;

/// <summary>
/// <c>IssuerAliases</c>: one instance answers at extra host names, each as its own issuer. Unit tests of the
/// startup checks and the host rule, then the host booted with <c>UseDefaultTenantContext</c> and driven by
/// <c>Headers.Host</c>.
/// </summary>
public class IssuerAliasesTests
{
    private const string Alias = "https://sso.example.org";
    private const string AliasHost = "sso.example.org";
    private const string OwnHost = "test.authagonal.local";
    private const string OwnIssuer = AuthagonalTestFactory.TestIssuer;

    // ------------------------------------------------------------------ unit: IssuerAliasSet.Read

    private static IConfiguration Config(params (string Key, string? Value)[] pairs) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value)))
            .Build();

    [Theory]
    [InlineData("sso.example.org")]
    [InlineData("/relative/path")]
    [InlineData("ftp://sso.example.org")]
    [InlineData("https://sso.example.org?x=1")]
    [InlineData("https://sso.example.org/?x=1")]
    [InlineData("https://sso.example.org#frag")]
    [InlineData("https://sso.example.org/#frag")]
    [InlineData("https://test.authagonal.local")]
    [InlineData("https://TEST.authagonal.local/other")]
    public void Read_refuses_a_bad_entry_and_names_it(string entry)
    {
        var config = Config(("Issuer", OwnIssuer), ("IssuerAliases:0", entry));

        var ex = Assert.Throws<InvalidOperationException>(() => IssuerAliasSet.Read(config));

        Assert.Contains(entry, ex.Message);
    }

    [Fact]
    public void Read_refuses_a_repeated_host_and_names_the_host()
    {
        var config = Config(("Issuer", OwnIssuer),
            ("IssuerAliases:0", "https://sso.example.org"), ("IssuerAliases:1", "https://SSO.example.org/other"));

        var ex = Assert.Throws<InvalidOperationException>(() => IssuerAliasSet.Read(config));

        Assert.Contains("sso.example.org", ex.Message);
    }

    [Fact]
    public void Read_accepts_valid_entries_in_order_and_answers_by_host()
    {
        var config = Config(("Issuer", OwnIssuer),
            ("IssuerAliases:0", Alias), ("IssuerAliases:1", "http://sso2.example.test/pdf"));

        var set = IssuerAliasSet.Read(config);

        Assert.Equal(2, set.Count);
        Assert.Equal([Alias, "http://sso2.example.test/pdf"], set.Issuers.ToArray());
        Assert.Equal(Alias, set.IssuerFor("SSO.example.org."));
        Assert.Null(set.IssuerFor("other.example.test"));
    }

    [Fact]
    public void Read_trims_a_trailing_slash_from_the_issuer()
    {
        var set = IssuerAliasSet.Read(Config(("Issuer", OwnIssuer), ("IssuerAliases:0", Alias + "/")));

        Assert.Equal([Alias], set.Issuers.ToArray());
    }

    [Fact]
    public void Read_skips_blank_entries()
    {
        var set = IssuerAliasSet.Read(Config(("Issuer", OwnIssuer),
            ("IssuerAliases:0", ""), ("IssuerAliases:1", "   "), ("IssuerAliases:2", Alias)));

        Assert.Equal([Alias], set.Issuers.ToArray());
    }

    [Fact]
    public void Read_with_no_section_returns_None()
    {
        var set = IssuerAliasSet.Read(Config(("Issuer", OwnIssuer)));

        Assert.Same(IssuerAliasSet.None, set);
        Assert.Equal(0, set.Count);
    }

    // ------------------------------------------------------------------ unit: HostNameRule

    [Theory]
    [InlineData("test.authagonal.local", "test.authagonal.local", true)]
    [InlineData("Test.Authagonal.LOCAL", "test.authagonal.local", true)]
    [InlineData("test.authagonal.local.", "test.authagonal.local", true)]
    [InlineData("test.authagonal.local", "test.authagonal.local.", true)]
    [InlineData("test.authagonal.local", "other.authagonal.local", false)]
    [InlineData("", "", false)]
    [InlineData("test.authagonal.local", "", false)]
    [InlineData("", "test.authagonal.local", false)]
    [InlineData(null, null, false)]
    [InlineData(".", ".", false)]
    public void HostNameRule_Matches_ignores_case_and_trailing_dot_and_matches_nothing_empty(
        string? configured, string? request, bool expected) =>
        Assert.Equal(expected, HostNameRule.Matches(configured, request));

    [Theory]
    [InlineData("test.authagonal.local", "test.authagonal.local", true)]
    [InlineData("sso2.test.authagonal.local", "test.authagonal.local", true)]
    [InlineData("a.b.test.authagonal.local", "test.authagonal.local", true)]
    [InlineData("sso2.test.authagonal.local", ".test.authagonal.local", true)]
    [InlineData("test.authagonal.local", ".test.authagonal.local", true)]
    [InlineData("SSO2.Test.Authagonal.LOCAL.", "test.authagonal.local", true)]
    [InlineData("sso.example.org", "test.authagonal.local", false)]
    [InlineData("xtest.authagonal.local", "test.authagonal.local", false)]
    [InlineData("authagonal.local", "test.authagonal.local", false)]
    [InlineData("", "test.authagonal.local", false)]
    [InlineData("test.authagonal.local", "", false)]
    [InlineData("test.authagonal.local", null, false)]
    public void HostNameRule_IsInsideDomain_follows_domain_match(string requestHost, string? domain, bool expected) =>
        Assert.Equal(expected, HostNameRule.IsInsideDomain(requestHost, domain));

    // ------------------------------------------------------------------ host: startup

    [Fact]
    public async Task A_host_with_a_bad_alias_fails_to_start_naming_the_entry()
    {
        await using var f = new AuthagonalTestFactory { UseDefaultTenantContext = true };
        f.Configuration["IssuerAliases:0"] = "ftp://bad.example.test";

        var ex = Assert.ThrowsAny<Exception>(() => f.CreateClient());

        Assert.Contains("ftp://bad.example.test", ex.ToString());
        Assert.Contains("IssuerAliases:0", ex.ToString());
    }

    // ------------------------------------------------------------------ host: discovery

    [Fact]
    public async Task Discovery_at_the_alias_is_the_alias_issuer_with_every_endpoint_under_it()
    {
        await using var s = await Sess.Boot([Alias]);

        var disc = await s.Get(AliasHost, "/.well-known/openid-configuration");

        Assert.Equal(200, disc.Status);
        Assert.Equal(Alias, disc.Str("issuer"));
        var urls = disc.Json()!.Value.EnumerateObject()
            .Where(p => (p.Name.EndsWith("_endpoint") || p.Name == "jwks_uri") && p.Value.ValueKind == JsonValueKind.String)
            .Select(p => (p.Name, Url: p.Value.GetString()!)).ToList();
        Assert.Contains(urls, u => u.Name == "jwks_uri");
        Assert.Contains(urls, u => u.Name == "token_endpoint");
        foreach (var (name, url) in urls)
            Assert.True(url.StartsWith(Alias + "/"), $"{name} = {url} is not under {Alias}");
    }

    [Fact]
    public async Task Discovery_at_the_own_host_is_the_main_issuer_and_equals_an_instance_with_no_aliases()
    {
        await using var withAlias = await Sess.Boot([Alias], seed: false);
        await using var without = await Sess.Boot([], seed: false);

        var a = await withAlias.Get(OwnHost, "/.well-known/openid-configuration");
        var b = await without.Get(OwnHost, "/.well-known/openid-configuration");

        Assert.Equal(OwnIssuer, a.Str("issuer"));
        Assert.Equal(200, a.Status);
        Assert.Equal(b.Body, a.Body);
    }

    [Theory]
    [InlineData("SSO.Example.ORG")]
    [InlineData("sso.example.org:8443")]
    [InlineData("sso.example.org.")]
    public async Task Discovery_matches_the_alias_host_ignoring_case_port_and_trailing_dot(string host)
    {
        await using var s = await Sess.Boot([Alias], seed: false);

        Assert.Equal(Alias, (await s.Get(host, "/.well-known/openid-configuration")).Str("issuer"));
    }

    [Fact]
    public async Task Discovery_at_a_host_that_is_not_listed_gets_the_main_issuer()
    {
        await using var s = await Sess.Boot([Alias], seed: false);

        Assert.Equal(OwnIssuer, (await s.Get("other.example.test", "/.well-known/openid-configuration")).Str("issuer"));
        Assert.Equal(OwnIssuer, (await s.Get("xsso.example.org", "/.well-known/openid-configuration")).Str("issuer"));
    }

    [Fact]
    public async Task With_no_IssuerAliases_the_alias_host_gets_the_main_issuer_and_the_own_hosts_discovery()
    {
        await using var s = await Sess.Boot([], seed: false);

        var own = await s.Get(OwnHost, "/.well-known/openid-configuration");
        var other = await s.Get(AliasHost, "/.well-known/openid-configuration");

        Assert.Equal(OwnIssuer, other.Str("issuer"));
        Assert.Equal(own.Body, other.Body);
    }

    // ------------------------------------------------------------------ host: signing

    [Fact]
    public async Task A_client_credentials_token_at_the_alias_carries_the_alias_iss_and_ES256()
    {
        await using var s = await Sess.Boot([Alias]);

        var at = (await s.AdminToken(AliasHost)).Str("access_token");
        var own = (await s.AdminToken(OwnHost)).Str("access_token");

        Assert.Equal(Alias, Jwt.Claim(at, "iss"));
        Assert.Equal("ES256", Jwt.HeaderField(at, "alg"));
        Assert.Equal(OwnIssuer, Jwt.Claim(own, "iss"));
    }

    [Fact]
    public async Task The_alias_jwks_equals_the_own_hosts_and_every_key_is_EC()
    {
        await using var s = await Sess.Boot([Alias]);

        var atAlias = await s.Get(AliasHost, "/.well-known/openid-configuration/jwks");
        var atOwn = await s.Get(OwnHost, "/.well-known/openid-configuration/jwks");

        Assert.Equal(200, atAlias.Status);
        Assert.Equal(atOwn.Body, atAlias.Body);
        var keys = atAlias.Json()!.Value.GetProperty("keys").EnumerateArray().ToList();
        Assert.NotEmpty(keys);
        Assert.All(keys, k => Assert.Equal("EC", k.GetProperty("kty").GetString()));
    }

    [Fact]
    public async Task Discovery_advertises_ES256_as_the_only_id_token_signing_alg_at_the_alias()
    {
        await using var s = await Sess.Boot([Alias], seed: false);

        var disc = await s.Get(AliasHost, "/.well-known/openid-configuration");

        var algs = disc.Json()!.Value.GetProperty("id_token_signing_alg_values_supported")
            .EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(["ES256"], algs);
    }

    // ------------------------------------------------------------------ host: code flow and refresh

    [Fact]
    public async Task Code_flow_at_the_alias_gives_access_and_id_tokens_with_the_alias_iss()
    {
        await using var s = await Sess.Boot([Alias]);

        var (_, _, token, code) = await s.CodeFlow(AliasHost);

        Assert.NotNull(code);
        Assert.Equal(200, token!.Status);
        Assert.Equal(Alias, Jwt.Claim(token.Str("access_token"), "iss"));
        Assert.Equal(Alias, Jwt.Claim(token.Str("id_token"), "iss"));
    }

    [Fact]
    public async Task Code_flow_at_the_own_host_keeps_the_main_issuer()
    {
        await using var s = await Sess.Boot([Alias]);

        var (_, _, token, code) = await s.CodeFlow(OwnHost);

        Assert.NotNull(code);
        Assert.Equal(OwnIssuer, Jwt.Claim(token!.Str("access_token"), "iss"));
        Assert.Equal(OwnIssuer, Jwt.Claim(token.Str("id_token"), "iss"));
    }

    [Fact]
    public async Task The_refresh_token_grant_at_the_alias_returns_tokens_with_the_alias_iss()
    {
        await using var s = await Sess.Boot([Alias]);
        var (_, _, token, _) = await s.CodeFlow(AliasHost);
        var refresh = token!.Str("refresh_token");
        Assert.False(string.IsNullOrEmpty(refresh));

        var refreshed = await s.Refresh(AliasHost, refresh!);

        Assert.Equal(200, refreshed.Status);
        Assert.Equal(Alias, Jwt.Claim(refreshed.Str("access_token"), "iss"));
    }

    // ------------------------------------------------------------------ host: bearer validation

    [Fact]
    public async Task Userinfo_accepts_an_alias_token_at_the_alias_and_refuses_it_at_the_own_host_and_back()
    {
        await using var s = await Sess.Boot([Alias]);
        var aliasAt = (await s.CodeFlow(AliasHost)).token!.Str("access_token");
        var ownAt = (await s.CodeFlow(OwnHost)).token!.Str("access_token");

        Assert.Equal(200, (await s.Get(AliasHost, "/connect/userinfo", aliasAt)).Status);
        Assert.Equal(401, (await s.Get(OwnHost, "/connect/userinfo", aliasAt)).Status);
        Assert.Equal(200, (await s.Get(OwnHost, "/connect/userinfo", ownAt)).Status);
        Assert.Equal(401, (await s.Get(AliasHost, "/connect/userinfo", ownAt)).Status);
    }

    [Fact]
    public async Task The_admin_API_accepts_an_alias_token_at_the_alias_and_refuses_it_at_the_own_host_and_back()
    {
        await using var s = await Sess.Boot([Alias]);
        var aliasAt = (await s.AdminToken(AliasHost)).Str("access_token");
        var ownAt = (await s.AdminToken(OwnHost)).Str("access_token");

        Assert.Equal(200, (await s.Get(AliasHost, "/api/v1/clients/", aliasAt)).Status);
        Assert.Equal(401, (await s.Get(OwnHost, "/api/v1/clients/", aliasAt)).Status);
        Assert.Equal(200, (await s.Get(OwnHost, "/api/v1/clients/", ownAt)).Status);
        Assert.Equal(401, (await s.Get(AliasHost, "/api/v1/clients/", ownAt)).Status);
    }

    // ------------------------------------------------------------------ host: introspection, revocation

    private static async Task<string?> Active(Sess s, string host, string token)
    {
        var r = await s.Post(host, "/connect/introspect", new() { ["token"] = token }, basic: Sess.AdminBasic);
        return r.Json() is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("active", out var v) ? v.ToString() : null;
    }

    [Fact]
    public async Task Introspection_of_an_alias_token_is_active_at_the_alias_and_inactive_at_the_own_host()
    {
        await using var s = await Sess.Boot([Alias]);
        var at = (await s.AdminToken(AliasHost)).Str("access_token")!;

        Assert.Equal("True", await Active(s, AliasHost, at));
        Assert.Equal("False", await Active(s, OwnHost, at));
    }

    [Fact]
    public async Task Revocation_of_an_alias_token_at_the_own_host_leaves_it_and_at_the_alias_revokes_it()
    {
        await using var s = await Sess.Boot([Alias]);
        var at = (await s.AdminToken(AliasHost)).Str("access_token")!;
        var jti = Jwt.Claim(at, "jti")!;
        var form = new Dictionary<string, string> { ["token"] = at, ["token_type_hint"] = "access_token" };

        var atOwn = await s.Post(OwnHost, "/connect/revocation", form, basic: Sess.AdminBasic);
        Assert.Equal(200, atOwn.Status);
        Assert.False(await s.F.RevokedTokenStore.IsRevokedAsync(jti));

        var atAlias = await s.Post(AliasHost, "/connect/revocation", form, basic: Sess.AdminBasic);
        Assert.Equal(200, atAlias.Status);
        Assert.True(await s.F.RevokedTokenStore.IsRevokedAsync(jti));
    }

    // ------------------------------------------------------------------ host: end session

    [Fact]
    public async Task Endsession_with_an_alias_id_token_hint_redirects_at_the_alias_and_not_at_the_own_host()
    {
        await using var s = await Sess.Boot([Alias]);
        var idt = (await s.CodeFlow(AliasHost)).token!.Str("id_token")!;
        var path = $"/connect/endsession?id_token_hint={Uri.EscapeDataString(idt)}" +
                   $"&post_logout_redirect_uri={Uri.EscapeDataString("https://app.test")}&state=x";

        var atOwn = await s.Send(HttpMethod.Get, OwnHost, path, jar: false);
        var atAlias = await s.Send(HttpMethod.Get, AliasHost, path);

        Assert.False(atOwn.Location?.StartsWith("https://app.test") ?? false, $"{atOwn.Status} {atOwn.Location}");
        Assert.True(atAlias.Status is 302 or 303, $"{atAlias.Status}");
        Assert.StartsWith("https://app.test", atAlias.Location);
        Assert.Equal("x", HttpUtility.ParseQueryString(new Uri(atAlias.Location!).Query)["state"]);
    }

    // ------------------------------------------------------------------ host: sign-out

    [Theory]
    [InlineData(AliasHost, OwnHost, Alias)]
    [InlineData(OwnHost, AliasHost, OwnIssuer)]
    public async Task A_sign_out_tells_each_application_the_issuer_it_signed_in_with(
        string signInHost, string signOutHost, string expectedIssuer)
    {
        var sent = new BackChannelLogoutRecorder();
        await using var s = await Sess.Boot([Alias], backChannel: sent);
        var client = (await s.F.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.BackChannelLogoutUri = "https://rp.example/logout";
        await s.F.ClientStore.UpsertAsync(client);
        await s.CodeFlow(signInHost);
        await s.Login(signOutHost);

        var logout = await s.Send(HttpMethod.Post, signOutHost, "/api/auth/logout");

        Assert.Equal(200, logout.Status);
        for (var i = 0; i < 100 && sent.Requests.Count == 0; i++) await Task.Delay(50);
        var body = Assert.Single(sent.Requests).Body;
        Assert.Equal(expectedIssuer, Jwt.Claim(HttpUtility.ParseQueryString(body)["logout_token"], "iss"));
    }

    [Fact]
    public async Task Signing_out_one_session_tells_the_issuer_that_session_signed_in_with()
    {
        var sent = new BackChannelLogoutRecorder();
        await using var s = await Sess.Boot([Alias], backChannel: sent);
        var client = (await s.F.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.BackChannelLogoutUri = "https://rp.example/logout";
        await s.F.ClientStore.UpsertAsync(client);
        await s.CodeFlow(AliasHost);
        // A second browser, its grants newer than the first's.
        await s.CodeFlow(OwnHost);

        var logout = await s.Send(HttpMethod.Post, AliasHost, "/api/auth/logout");

        Assert.Equal(200, logout.Status);
        for (var i = 0; i < 100 && sent.Requests.Count == 0; i++) await Task.Delay(50);
        var body = Assert.Single(sent.Requests).Body;
        Assert.Equal(Alias, Jwt.Claim(HttpUtility.ParseQueryString(body)["logout_token"], "iss"));
    }

    [Fact]
    public async Task A_standing_consent_does_not_decide_the_issuer_of_a_sign_out_notice()
    {
        var sent = new BackChannelLogoutRecorder();
        await using var s = await Sess.Boot([Alias], backChannel: sent);
        var client = (await s.F.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.BackChannelLogoutUri = "https://rp.example/logout";
        await s.F.ClientStore.UpsertAsync(client);
        await s.CodeFlow(AliasHost);
        var user = (await s.F.UserStore.FindByEmailAsync("test@example.com"))!;
        // The sign-in's own grants have gone, and the consent given weeks ago at the other host remains.
        foreach (var grant in await s.F.GrantStore.GetBySubjectAsync(user.Id))
            await s.F.GrantStore.RemoveAsync(grant.Key);
        await s.F.GrantStore.StoreAsync(new PersistedGrant
        {
            Key = "consent:" + user.Id, Type = PersistedGrantTypes.Consent, SubjectId = user.Id,
            ClientId = AuthagonalTestFactory.TestClientId, Data = "{}", Issuer = OwnIssuer,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-21), ExpiresAt = DateTimeOffset.UtcNow.AddYears(5),
        });

        var logout = await s.Send(HttpMethod.Post, AliasHost, "/api/auth/logout");

        Assert.Equal(200, logout.Status);
        for (var i = 0; i < 100 && sent.Requests.Count == 0; i++) await Task.Delay(50);
        var body = Assert.Single(sent.Requests).Body;
        Assert.Equal(Alias, Jwt.Claim(HttpUtility.ParseQueryString(body)["logout_token"], "iss"));
    }

    [Fact]
    public async Task A_grant_that_records_no_issuer_is_the_main_issuers_in_a_sign_out_at_the_alias()
    {
        var sent = new BackChannelLogoutRecorder();
        await using var s = await Sess.Boot([Alias], backChannel: sent);
        var client = (await s.F.ClientStore.GetAsync(AuthagonalTestFactory.TestClientId))!;
        client.BackChannelLogoutUri = "https://rp.example/logout";
        await s.F.ClientStore.UpsertAsync(client);
        var user = (await s.F.UserStore.FindByEmailAsync("test@example.com"))!;
        // A refresh token minted at the main host before rows recorded an issuer.
        await s.F.GrantStore.StoreAsync(new PersistedGrant
        {
            Key = "rt:before-upgrade", Type = PersistedGrantTypes.RefreshToken, SubjectId = user.Id,
            ClientId = AuthagonalTestFactory.TestClientId, Data = "{}",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2), ExpiresAt = DateTimeOffset.UtcNow.AddDays(20),
        });
        await s.Login(AliasHost);

        var logout = await s.Send(HttpMethod.Post, AliasHost, "/api/auth/logout");

        Assert.Equal(200, logout.Status);
        for (var i = 0; i < 100 && sent.Requests.Count == 0; i++) await Task.Delay(50);
        var body = Assert.Single(sent.Requests).Body;
        Assert.Equal(OwnIssuer, Jwt.Claim(HttpUtility.ParseQueryString(body)["logout_token"], "iss"));
    }

    // ------------------------------------------------------------------ host: CookieDomain

    private static Dictionary<string, string?> CookieDomainConfig() => new() { ["Authentication:CookieDomain"] = OwnHost };

    private static string? DomainOf(string setCookie) =>
        setCookie.Split(';').Skip(1).Select(x => x.Trim())
            .FirstOrDefault(x => x.StartsWith("domain=", StringComparison.OrdinalIgnoreCase))?[7..].TrimStart('.');

    [Fact]
    public async Task With_CookieDomain_the_login_cookie_carries_the_domain_at_the_own_host_and_at_a_host_inside_it()
    {
        await using var s = await Sess.Boot([Alias, "https://sso2.test.authagonal.local"], CookieDomainConfig());

        var own = await s.Login(OwnHost);
        var inside = await s.Login("sso2.test.authagonal.local");

        Assert.Equal(200, own.Status);
        Assert.Contains(own.SetCookies, c => string.Equals(DomainOf(c), OwnHost, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(200, inside.Status);
        Assert.Contains(inside.SetCookies, c => string.Equals(DomainOf(c), OwnHost, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task With_CookieDomain_the_login_cookie_at_an_alias_host_outside_it_carries_no_Domain_and_sticks()
    {
        await using var s = await Sess.Boot([Alias, "https://sso2.test.authagonal.local"], CookieDomainConfig());

        var (login, authorize, _, code) = await s.CodeFlow(AliasHost);

        Assert.Equal(200, login.Status);
        Assert.NotEmpty(login.SetCookies);
        Assert.All(login.SetCookies, c => Assert.Null(DomainOf(c)));
        Assert.True(code != null, $"authorize at the alias did not give a code: {authorize.Status} {authorize.Location}");
    }

    // ================================================================== helpers (adapted from the mission's checks)

    private record Res(int Status, string Body, string? Location, List<string> SetCookies)
    {
        public JsonElement? Json()
        {
            try { return JsonDocument.Parse(Body).RootElement.Clone(); } catch { return null; }
        }

        public string? Str(string name) =>
            Json() is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;
    }

    /// <summary>A booted host plus a hand-kept cookie jar per request host (a cookie whose Domain does not cover the host is dropped, as a browser does).</summary>
    private sealed class Sess : IAsyncDisposable
    {
        public required AuthagonalTestFactory F;
        public required HttpClient C;
        public readonly Dictionary<string, Dictionary<string, string>> Jar = new();

        public static async Task<Sess> Boot(string[] aliases, Dictionary<string, string?>? cfg = null, bool seed = true,
            HttpMessageHandler? backChannel = null)
        {
            var f = new AuthagonalTestFactory { UseDefaultTenantContext = true, BackChannelLogoutHttpHandler = backChannel };
            for (var i = 0; i < aliases.Length; i++) f.Configuration[$"IssuerAliases:{i}"] = aliases[i];
            if (cfg != null) foreach (var kv in cfg) f.Configuration[kv.Key] = kv.Value;
            HttpClient c;
            try { c = f.CreateClient(); }
            catch { await f.DisposeAsync(); throw; }
            if (seed) { await f.SeedTestDataAsync(); await f.SeedTestUserAsync(); }
            return new Sess { F = f, C = c };
        }

        public async Task<Res> Send(HttpMethod m, string host, string path, HttpContent? content = null,
            string? bearer = null, string? basic = null, bool jar = true)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var req = new HttpRequestMessage(m, path) { Content = content };
            req.Headers.Host = host;
            if (bearer != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (basic != null) req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            var key = host.Split(':')[0].TrimEnd('.').ToLowerInvariant();
            if (jar && Jar.TryGetValue(key, out var cookies) && cookies.Count > 0)
                req.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies.Select(kv => $"{kv.Key}={kv.Value}")));
            using var resp = await C.SendAsync(req, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            var sc = resp.Headers.TryGetValues("Set-Cookie", out var v) ? v.ToList() : [];
            foreach (var s in sc)
            {
                var first = s.Split(';')[0];
                var eq = first.IndexOf('=');
                if (eq < 0) continue;
                var name = first[..eq];
                var val = first[(eq + 1)..];
                var dom = DomainOf(s)?.ToLowerInvariant();
                if (dom != null && key != dom && !key.EndsWith("." + dom)) continue;
                if (!Jar.TryGetValue(key, out var d)) Jar[key] = d = new();
                if (val.Length == 0 || s.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)) d.Remove(name); else d[name] = val;
            }
            return new Res((int)resp.StatusCode, body, resp.Headers.Location?.ToString(), sc);
        }

        public Task<Res> Get(string host, string path, string? bearer = null) =>
            Send(HttpMethod.Get, host, path, null, bearer);

        public Task<Res> Post(string host, string path, Dictionary<string, string> form, string? basic = null, string? bearer = null) =>
            Send(HttpMethod.Post, host, path, new FormUrlEncodedContent(form), bearer, basic);

        public static string AdminBasic => Convert.ToBase64String(Encoding.UTF8.GetBytes(
            $"{AuthagonalTestFactory.AdminClientId}:{AuthagonalTestFactory.AdminClientSecret}"));

        public Task<Res> AdminToken(string host) => Post(host, "/connect/token",
            new() { ["grant_type"] = "client_credentials", ["scope"] = AuthagonalTestFactory.AdminScope }, basic: AdminBasic);

        public Task<Res> Login(string host) => Send(HttpMethod.Post, host, "/api/auth/login",
            new StringContent(JsonSerializer.Serialize(new { email = "test@example.com", password = "Test1234!" }), Encoding.UTF8, "application/json"));

        public async Task<(Res login, Res authorize, Res? token, string? code)> CodeFlow(string host)
        {
            var login = await Login(host);
            var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var url = $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}" +
                      $"&redirect_uri={Uri.EscapeDataString("https://app.test/callback")}&response_type=code" +
                      $"&scope={Uri.EscapeDataString("openid profile email offline_access")}" +
                      $"&state=st1&code_challenge={challenge}&code_challenge_method=S256";
            var authz = await Get(host, url);
            string? code = null;
            if (authz.Location != null && authz.Location.StartsWith("https://app.test/callback"))
                code = HttpUtility.ParseQueryString(new Uri(authz.Location).Query)["code"];
            Res? token = null;
            if (code != null)
                token = await Post(host, "/connect/token", new()
                {
                    ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = "https://app.test/callback",
                    ["code_verifier"] = verifier, ["client_id"] = AuthagonalTestFactory.TestClientId,
                });
            return (login, authz, token, code);
        }

        public Task<Res> Refresh(string host, string refreshToken) => Post(host, "/connect/token", new()
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["client_id"] = AuthagonalTestFactory.TestClientId,
        });

        public ValueTask DisposeAsync() { C.Dispose(); return F.DisposeAsync(); }
    }

    private static class Jwt
    {
        private static JsonElement? Part(string? jwt, int i)
        {
            try
            {
                var p = jwt!.Split('.')[i].Replace('-', '+').Replace('_', '/');
                p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
                return JsonDocument.Parse(Convert.FromBase64String(p)).RootElement.Clone();
            }
            catch { return null; }
        }

        public static string? Claim(string? jwt, string name) =>
            Part(jwt, 1) is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) ? v.ToString() : null;

        public static string? HeaderField(string? jwt, string name) =>
            Part(jwt, 0) is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) ? v.ToString() : null;
    }
}
