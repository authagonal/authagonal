using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Authagonal.AzureProvider;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.Server;
using Authagonal.Tests.Infrastructure;
using Azure.Data.Tables;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Authagonal.Tests;

/// <summary>
/// An upstream subject taken as the user id can hold characters Azure Table refuses in a key. The account has to
/// work like any other: over HTTP, against the Azure stores.
/// </summary>
public sealed class UpstreamSubjectUserIdTests(AzuriteFixture azurite) : IClassFixture<AzuriteFixture>
{
    private const string RedirectUri = "https://app.test/callback";

    [Theory]
    [InlineData("a/b?c#d")]
    [InlineData("a?b#c\\d")]
    public async Task AnAccountNamedByASubjectATableKeyRefuses_Works(string subject)
    {
        // The cases share the tables, so each is a person of its own.
        var email = $"{Guid.NewGuid():N}@example.com";
        var oidc = new OidcMockHandler { Subject = subject, Email = email, EmailVerified = true };
        var storage = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:ConnectionString"] = azurite.ConnectionString })
            .Build();
        await using var factory = new AuthagonalTestFactory
        {
            ConfigureServices = services => services.AddAuthagonalServerSideSessions(storage),
            AzuriteConnectionString = azurite.ConnectionString,
            OidcHttpHandler = oidc,
            OverrideStores = services =>
            {
                services.RemoveAll<IUserStore>();
                services.RemoveAll<IGrantStore>();
                services.RemoveAll<IMfaStore>();
                services.RemoveAll<IUserProvisionStore>();
                services.RemoveAll<IOwedCompensationStore>();
                services.RemoveAll<IOrganizationStore>();
                services.RemoveAll<IOrganizationMembershipStore>();
                services.AddTableStorage(azurite.ConnectionString);
            },
        };
        var admin = factory.CreateClient(new() { AllowAutoRedirect = false });
        await factory.SeedTestDataAsync();
        admin.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await factory.GetAdminTokenAsync(admin));
        var users = factory.Services.GetRequiredService<IUserStore>();
        var connectionId = await ConnectAsync(factory, admin, oidc);

        // First sign-in creates the account under the subject; the second finds it.
        var browser = await SignInAsync(factory, oidc, connectionId);
        var created = await users.GetAsync(subject);
        Assert.NotNull(created);
        Assert.Equal(subject, created.Id);
        await SignInAsync(factory, oidc, connectionId);
        Assert.Equal(subject, (await users.FindLoginAsync($"oidc:{connectionId}", subject))!.UserId);
        Assert.Single(await IdsAsync(users), id => id == subject);
        Assert.Equal(subject, Assert.Single(await users.GetLoginsAsync(subject)).UserId);

        var tokens = await AuthorizeAsync(browser);
        Assert.Equal(subject, SubjectOf(tokens.GetProperty("id_token").GetString()!));

        var userinfo = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        userinfo.Headers.Authorization = new("Bearer", tokens.GetProperty("access_token").GetString());
        var info = await browser.SendAsync(userinfo);
        Assert.Equal(HttpStatusCode.OK, info.StatusCode);
        Assert.Equal(subject, (await info.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sub").GetString());

        var refreshed = await RefreshAsync(browser, tokens.GetProperty("refresh_token").GetString()!);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var second = await refreshed.Content.ReadFromJsonAsync<JsonElement>();
        var refreshToken = second.GetProperty("refresh_token").GetString()!;

        // MFA enrolment.
        var mfa = factory.Services.GetRequiredService<IMfaStore>();
        var setup = await browser.PostAsync("/api/auth/mfa/totp/setup", null);
        Assert.True(setup.IsSuccessStatusCode, $"setup -> {(int)setup.StatusCode} {await setup.Content.ReadAsStringAsync()}");
        var setupToken = (await setup.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("setupToken").GetString()!;
        var secret = Convert.FromBase64String((await mfa.GetCredentialAsync(subject, setupToken))!.SecretProtected!);
        var confirm = await browser.PostAsJsonAsync("/api/auth/mfa/totp/confirm",
            new { setupToken, code = factory.Services.GetRequiredService<TotpService>().GenerateCode(secret) });
        Assert.True(confirm.IsSuccessStatusCode,
            $"confirm -> {(int)confirm.StatusCode} {await confirm.Content.ReadAsStringAsync()}");
        Assert.True((await users.GetAsync(subject))!.MfaEnabled);
        Assert.All(await mfa.GetCredentialsAsync(subject), c => Assert.Equal(subject, c.UserId));
        Assert.NotEmpty(await mfa.GetCredentialsAsync(subject));

        // An organization membership.
        var organization = await admin.PostAsJsonAsync("/api/v1/organizations/", new { slug = $"acme-{Guid.NewGuid():N}"[..20], name = "Acme" });
        Assert.True(organization.IsSuccessStatusCode, await organization.Content.ReadAsStringAsync());
        var organizationId = (await organization.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var added = await admin.PostAsJsonAsync($"/api/v1/organizations/{organizationId}/members",
            new { userId = subject, status = "active" });
        Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync());
        var members = factory.Services.GetRequiredService<IOrganizationMembershipStore>();
        Assert.Equal(subject, (await members.GetAsync(organizationId, subject))!.UserId);
        Assert.Equal(organizationId, Assert.Single(await members.ListByUserAsync(subject)).OrganizationId);

        // The membership's other writes, and a page that starts after the account.
        Assert.True(await members.SetGroupRolesAsync(organizationId, subject, ["editor"], DateTimeOffset.UtcNow));
        Assert.Equal("editor", Assert.Single((await members.GetAsync(organizationId, subject))!.GroupRoles));
        await members.UpsertAsync(new() { OrganizationId = organizationId, UserId = "zz" });
        var firstPage = await members.ListByOrganizationPageAsync(organizationId, null, 1);
        Assert.Equal(subject, Assert.Single(firstPage.Items).UserId);
        var nextPage = await members.ListByOrganizationPageAsync(organizationId, firstPage.NextCursor, 1);
        Assert.Equal("zz", Assert.Single(nextPage.Items).UserId);
        await members.DeleteAsync(organizationId, "zz");

        // The account's sessions: one a sign-in, and the others can be ended from this one.
        async Task<int> SessionsAsync() =>
            (await browser.GetFromJsonAsync<JsonElement>("/api/auth/sessions")).GetProperty("sessions").GetArrayLength();
        Assert.Equal(2, await SessionsAsync());
        var others = await browser.PostAsync("/api/auth/sessions/revoke-others", null);
        Assert.True(others.IsSuccessStatusCode, $"{(int)others.StatusCode} {await others.Content.ReadAsStringAsync()}");
        Assert.Equal(1, await SessionsAsync());

        // Revoke-all, by switching the account off.
        var grants = factory.Services.GetRequiredService<IGrantStore>();
        var held = await grants.GetBySubjectAsync(subject);
        Assert.Contains(held, g => g.Type == "refresh_token");
        Assert.All(held, g => Assert.Equal(subject, g.SubjectId));
        var off = await admin.PutAsJsonAsync("/api/v1/profile/", new { userId = subject, isActive = false });
        Assert.True(off.IsSuccessStatusCode, await off.Content.ReadAsStringAsync());
        Assert.DoesNotContain(await grants.GetBySubjectAsync(subject), g => g.Type == "refresh_token");
        Assert.Equal(HttpStatusCode.BadRequest, (await RefreshAsync(browser, refreshToken)).StatusCode);

        // Delete. A route segment cannot carry a slash, so the admin endpoint is no way to such an account: what it
        // does to the stores is done here in its place.
        if (subject.Contains('/'))
        {
            await grants.RemoveAllBySubjectAsync(subject);
            await AccountArtefactPurge.PurgeAsync(
                subject, mfa, factory.Services.GetRequiredService<IScimGroupStore>(), members, default);
            await users.DeleteAsync(subject);
        }
        else
        {
            var deleted = await admin.DeleteAsync($"/api/v1/profile/{Uri.EscapeDataString(subject)}");
            Assert.True(deleted.IsSuccessStatusCode, await deleted.Content.ReadAsStringAsync());
        }
        Assert.Null(await users.GetAsync(subject));

        // Neither switching an account off nor deleting it removes the row of the session still open, whatever its
        // id: ended by name, as "sign out other devices" does.
        Assert.Equal(1, await factory.Services.GetRequiredService<IUserSessionRegistry>().RevokeOthersAsync(subject, null));

        var left = await RowsNamingAsync(subject, TableKey.Encode(subject), email);
        Assert.True(left.Count == 0, string.Join("\n", left));
    }

    private async Task<string> ConnectAsync(AuthagonalTestFactory factory, HttpClient admin, OidcMockHandler oidc)
    {
        var response = await admin.PostAsJsonAsync("/api/v1/oidc/connections", new
        {
            connectionName = "Share links",
            metadataLocation = $"{oidc.Issuer}/.well-known/openid-configuration",
            clientId = "test-oidc-client",
            clientSecret = "test-oidc-secret",
            redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
            allowedDomains = new[] { "example.com" },
            jitProvisioningEnabled = true,
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("connectionId").GetString()!;

        // The connection endpoint does not take the option; it is seeded from configuration.
        var connection = (await factory.OidcProviderStore.GetAsync(id))!;
        connection.UseUpstreamSubjectAsUserId = true;
        await factory.OidcProviderStore.UpsertAsync(connection);
        return id;
    }

    private static async Task<HttpClient> SignInAsync(
        AuthagonalTestFactory factory, OidcMockHandler oidc, string connectionId)
    {
        var browser = factory.CreateClient(new() { AllowAutoRedirect = false });
        var login = await browser.GetAsync($"/oidc/{connectionId}/login?returnUrl=/");
        var query = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
        oidc.Nonce = query["nonce"]!;
        var callback = await browser.GetAsync($"/oidc/callback?code=c&state={Uri.EscapeDataString(query["state"]!)}");
        Assert.True(callback.StatusCode == HttpStatusCode.Redirect,
            $"callback -> {(int)callback.StatusCode} {await callback.Content.ReadAsStringAsync()}");
        Assert.Equal("/", callback.Headers.Location!.ToString());
        return browser;
    }

    private static async Task<JsonElement> AuthorizeAsync(HttpClient browser)
    {
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var authorize = await browser.GetAsync(
            $"/connect/authorize?client_id={AuthagonalTestFactory.TestClientId}" +
            $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}&response_type=code" +
            $"&scope=openid+profile+email+offline_access&state=s&code_challenge={challenge}&code_challenge_method=S256");
        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        var code = HttpUtility.ParseQueryString(authorize.Headers.Location!.Query)["code"]!;

        var response = await browser.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri,
            ["code_verifier"] = verifier,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Task<HttpResponseMessage> RefreshAsync(HttpClient client, string refreshToken) =>
        client.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = AuthagonalTestFactory.TestClientId,
        }));

    private static string SubjectOf(string token) => new JwtSecurityTokenHandler().ReadJwtToken(token).Subject;

    private static async Task<List<string>> IdsAsync(IUserStore users)
    {
        var ids = new List<string>();
        await foreach (var id in users.EnumerateUserIdsAsync()) ids.Add(id);
        return ids;
    }

    /// <summary>
    /// Every row, in any table, that still names one of the values. The change log is left out: it holds the
    /// record of each delete.
    /// </summary>
    private async Task<List<string>> RowsNamingAsync(params string[] values)
    {
        var found = new List<string>();
        var service = new TableServiceClient(azurite.ConnectionString);
        await foreach (var table in service.QueryAsync())
        {
            if (table.Name == "Tombstones") continue;
            await foreach (var row in service.GetTableClient(table.Name).QueryAsync<TableEntity>())
            {
                var text = string.Join(" ", row.Where(p => p.Value is string).Select(p => $"{p.Key}={p.Value}"));
                if (values.Any(v => text.Contains(v, StringComparison.OrdinalIgnoreCase)))
                    found.Add($"{table.Name}: {text}");
            }
        }
        return found;
    }
}
