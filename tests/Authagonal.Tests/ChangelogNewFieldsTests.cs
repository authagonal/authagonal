using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Authagonal.Core.Models;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

public sealed class ChangelogNewFieldsTests : IAsyncLifetime
{
    // The keys each admin answer had in v0.32.0, with nothing configured.
    private const string Client = "clientId clientName description clientUri logoUri initiateLoginUri isDefaultApplication enabled "
        + "clientSecretHashes allowedGrantTypes redirectUris postLogoutRedirectUris backChannelLogoutUri "
        + "backChannelLogoutSessionRequired frontChannelLogoutUri frontChannelLogoutSessionRequired audiences audiencesDeclared "
        + "allowedScopes allowedCorsOrigins requirePkce allowOfflineAccess requireClientSecret alwaysIncludeUserClaimsInIdToken "
        + "includeGroupsInTokens accessTokenLifetimeSeconds identityTokenLifetimeSeconds authorizationCodeLifetimeSeconds "
        + "absoluteRefreshTokenLifetimeSeconds slidingRefreshTokenLifetimeSeconds deviceCodeLifetimeSeconds "
        + "requirePushedAuthorizationRequests refreshTokenUsage refreshTokenExpiration requireConsent provisioningApps mfaPolicy "
        + "restrictedToOrganizationIds jwksJson jwksUri";
    private const string Organisation = "id slug name brandingJson metadata enabled requireMembershipForTokens allowAutoMembership "
        + "createdAt updatedAt domains";
    private const string Saml = "connectionId connectionName iconUrl entityId metadataLocation metadataXml nameIdFormat spCertificate "
        + "signAuthnRequests allowUnsolicitedResponses organizationId allowedDomains jitProvisioningEnabled disableJitProvisioning "
        + "challengeMfaAfterLogin skipMfaAfterFederatedLogin provisioningAttributeParams allowUninvitedJit createdAt updatedAt";
    private const string Oidc = "connectionId connectionName iconUrl metadataLocation clientId clientSecret redirectUrl organizationId "
        + "allowedDomains jitProvisioningEnabled disableJitProvisioning useUpstreamSubjectAsUserId sessionExpClaim passthroughParams "
        + "showOnLogin hiddenFromLogin challengeMfaAfterLogin skipMfaAfterFederatedLogin autoLinkExistingByEmail "
        + "provisioningAttributeParams allowUninvitedJit interactionPath revalidateOnRefresh isExternalConnection createdAt updatedAt "
        + "effectiveUseUpstreamSubjectAsUserId effectiveAutoLinkExistingByEmail";
    private const string ScimToken = "tokenId clientId description createdAt expiresAt isRevoked";
    private const string ProvisioningApp = "appId name callbackUrl hasApiKey tryTimeoutSeconds";
    private const string User = "id email emailConfirmed firstName lastName companyName phone locale organizationId lockoutEnabled "
        + "lockoutEnd accessFailedCount hasPassword isActive roles createdAt updatedAt externalLogins";
    private const string ListedUser = "id email emailConfirmed firstName lastName organizationId isActive lockoutEnd mfaEnabled "
        + "roles createdAt lastLoginAt";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.SeedTestDataAsync();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(_client));
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task WithNothingConfigured_TheAnswersGainExactlyTheFieldsTheChangelogNames()
    {
        await _factory.ClientStore.UpsertAsync(new OAuthClient { ClientId = "plain", ClientName = "Plain" });
        await _factory.SamlProviderStore.UpsertAsync(new SamlProviderConfig { ConnectionId = "plain-saml", ConnectionName = "S" });
        await _factory.OidcProviderStore.UpsertAsync(new OidcProviderConfig { ConnectionId = "plain-oidc", ConnectionName = "O" });
        var organisation = await Post("/api/v1/organizations", new { slug = "northfield", name = "Northfield" });
        await Post("/api/v1/scim/tokens", new { clientId = "plain" });
        await Post("/api/v1/provisioning/apps", new { name = "App", callbackUrl = "https://app.example.org/hook" });

        await _factory.UserStore.CreateAsync(new AuthUser
            { Id = "plain-user", Email = "plain@example.org", NormalizedEmail = "PLAIN@EXAMPLE.ORG", CreatedAt = DateTimeOffset.UtcNow });
        var listedUser = (await Get("/api/v1/profile")).GetProperty("users")[0];

        var added = new[]
        {
            Added(await Get("/api/v1/clients/plain"), Client),
            Added(await Get($"/api/v1/organizations/{organisation.GetProperty("id").GetString()}"), Organisation),
            Added(await Get("/api/v1/saml/connections/plain-saml"), Saml),
            Added(await Get("/api/v1/oidc/connections/plain-oidc"), Oidc),
            Added((await Get("/api/v1/scim/tokens?clientId=plain")).GetProperty("tokens")[0], ScimToken),
            Added((await Get("/api/v1/provisioning/apps")).GetProperty("apps")[0], ProvisioningApp),
            Added(await Get($"/api/v1/profile/{listedUser.GetProperty("id").GetString()}"), User),
            Added(listedUser, ListedUser),
        }.SelectMany(keys => keys).Distinct().Order();

        var changelog = File.ReadAllText(Path.Combine(RepositoryRoot(), "CHANGELOG.md")).ReplaceLineEndings("\n");
        var entry = Regex.Match(changelog, @"- \*\*[^*]*show with nothing configured:\*\*(?:(?!\n- |\n###).)*", RegexOptions.Singleline);
        var named = Regex.Matches(entry.Value, @"`(\w+): [^`]*`").Select(m => m.Groups[1].Value).Order();

        Assert.Equal(named, added);
    }

    private static IEnumerable<string> Added(JsonElement answer, string before) =>
        answer.EnumerateObject().Select(p => p.Name).Except(before.Split(' '));

    private async Task<JsonElement> Get(string url) => await _client.GetFromJsonAsync<JsonElement>(url);

    private async Task<JsonElement> Post(string url, object body)
    {
        var response = await _client.PostAsJsonAsync(url, body);
        Assert.True(response.IsSuccessStatusCode, $"{url}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "global.json")))
            directory = directory.Parent ?? throw new InvalidOperationException("No global.json above the tests.");
        return directory.FullName;
    }
}
