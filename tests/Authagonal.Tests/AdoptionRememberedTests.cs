using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// An account that never confirmed its address loses its earlier sign-in methods when a federated connection
/// adopts it, and remembers that, so that the methods it gets afterwards are not taken by the next connection.
/// Run against each shipped user store, since the memory is part of the user record.
/// </summary>
public abstract class AdoptionRememberedScenarios : IAsyncLifetime
{
    private const string Domain = "acme.test";
    private const string Email = "person@acme.test";

    private readonly OidcMockHandler _oidc = new() { Email = Email, Subject = "upstream-person" };
    private AuthagonalTestFactory _factory = null!;
    private IUserStore _users = null!;
    private HttpClient _admin = null!;
    private string _adminToken = null!;
    private SqlDataSource? _state;
    protected readonly UserStoreSources _stores = new();

    protected abstract Task<IUserStore> CreateUserStoreAsync();

    public async Task InitializeAsync()
    {
        _users = await CreateUserStoreAsync();
        // The sign-in state and replay stores are not what is under test, so every variant keeps them in SQLite.
        _state = SqlTestSource.Sqlite();
        var state = await _state.EnsureTablesAsync(["OidcState", "SamlReplay"]);
        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _oidc,
            UserStoreOverride = _users,
            ConfigureServices = services =>
            {
                services.AddSingleton<IOidcStateStore>(new SqlOidcStateStore(state["OidcState"], TimeSpan.FromMinutes(10)));
                services.AddSingleton<ISamlReplayCache>(new SqlSamlReplayCache(state["SamlReplay"], TimeSpan.FromMinutes(10)));
            },
        };
        _admin = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_admin);
        await OrganizationAsync("org-acme", "acme", verified: false);
        await OrganizationAsync("org-beta", "beta", verified: false, domain: false);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        if (_state is not null) await _state.DisposeAsync();
        await _stores.DisposeAsync();
    }

    [Theory]
    [InlineData("oidc", "oidc")]
    [InlineData("saml", "saml")]
    [InlineData("oidc", "saml")]
    public async Task ASecondTrustedConnection_KeepsWhatTheAccountHasByThen(string first, string second)
    {
        var id = await SelfRegisteredAsync();
        var before = await ConnectionAsync(first, organizationId: null, [Domain]);
        Assert.Equal("/", await FederateAsync(first, before));
        await AssertResetAsync(id);
        var stamp = await OwnerAddsAFactorAsync(id);

        await RemoveAsync(first, before); // the domain moves to another connection
        var after = await ConnectionAsync(second, organizationId: null, [Domain]);
        var location = await FederateAsync(second, after);

        await AssertKeptAsync(id, stamp, location);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAccountAConnectionMadeWithoutVouchingForIt_IsResetByTheOneThatDoes(string kind)
    {
        var id = await CreatedWithoutVouchingAsync(kind);

        var acme = await ConnectionAsync(kind, "org-acme", [Domain]);
        Assert.Equal("/", await FederateAsync(kind, acme));

        await AssertResetAsync(id);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAccountAConnectionMadeWithoutVouchingForIt_IsResetByTheDirectoryThatDoes(string kind)
    {
        var id = await CreatedWithoutVouchingAsync(kind);
        var directory = (await _factory.SeedScimClientAsync("directory-acme", "org-acme", organizationScoped: true)).RawToken;

        var request = new HttpRequestMessage(HttpMethod.Post, "/scim/v2/Users")
        {
            Content = JsonContent.Create(new { userName = Email, emails = new[] { new { value = Email, type = "work" } }, active = true }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", directory);
        var response = await _admin.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());

        await AssertResetAsync(id);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAccountAConnectionThatVouchesForItCreated_IsAskedForItsFactor(string kind)
    {
        var tenant = await ConnectionAsync(kind, organizationId: null, [Domain]);
        Assert.Equal("/", await FederateAsync(kind, tenant));
        var made = (await _users.FindByEmailAsync(Email))!;
        var stamp = await OwnerAddsAFactorAsync(made.Id);
        // An administrator marks the address unconfirmed afterwards.
        var user = (await _users.GetAsync(made.Id))!;
        user.EmailConfirmed = false;
        await _users.UpdateAsync(user);

        await RemoveAsync(kind, tenant);
        var after = await ConnectionAsync(kind, organizationId: null, [Domain]);
        var location = await FederateAsync(kind, after);

        await AssertKeptAsync(made.Id, stamp, location);
    }

    // Acme holds the domain and the tenant connection does not list it, so the account it makes is unconfirmed.
    private async Task<string> CreatedWithoutVouchingAsync(string kind)
    {
        await OrganizationAsync("org-acme", "acme", verified: true);
        var tenant = await ConnectionAsync(kind, organizationId: null, []);
        Assert.Equal("/", await FederateAsync(kind, tenant));
        var made = (await _users.FindByEmailAsync(Email))!;
        Assert.False(made.EmailConfirmed);
        await OwnerAddsAFactorAsync(made.Id);
        return made.Id;
    }

    [Fact]
    public async Task ASecondConnectionOfTheSameOrganization_DoesNotResetAgain()
    {
        var id = await SelfRegisteredAsync();
        var first = await ConnectionAsync("oidc", "org-beta", [Domain]);
        Assert.Equal("/", await FederateAsync("oidc", first));
        await AssertResetAsync(id);
        var stamp = await OwnerAddsAFactorAsync(id);

        await RemoveAsync("oidc", first);
        var second = await ConnectionAsync("saml", "org-beta", [Domain]);
        var location = await FederateAsync("saml", second);

        await AssertKeptAsync(id, stamp, location);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnotherOrganizationsAdoption_DoesNotSpareTheAccount(string kind)
    {
        var id = await SelfRegisteredAsync();
        var beta = await ConnectionAsync(kind, "org-beta", [Domain]);
        Assert.Equal("/", await FederateAsync(kind, beta));
        await OwnerAddsAFactorAsync(id);

        await RemoveAsync(kind, beta);
        await OrganizationAsync("org-acme", "acme", verified: true);
        var acme = await ConnectionAsync(kind, "org-acme", [Domain]);
        Assert.Equal("/", await FederateAsync(kind, acme));

        await AssertResetAsync(id);
    }

    [Fact]
    public async Task AChangedAddress_IsSettledAgain()
    {
        var id = await SelfRegisteredAsync();
        var first = await ConnectionAsync("oidc", organizationId: null, [Domain]);
        Assert.Equal("/", await FederateAsync("oidc", first));
        await OwnerAddsAFactorAsync(id);

        var user = (await _users.GetAsync(id))!;
        user.Email = "renamed@acme.test";
        user.NormalizedEmail = user.Email.ToUpperInvariant();
        await _users.UpdateAsync(user);
        _oidc.Email = user.Email;
        _oidc.Subject = "upstream-renamed";
        await RemoveAsync("oidc", first);
        var second = await ConnectionAsync("oidc", organizationId: null, [Domain]);
        Assert.Equal("/", await FederateAsync("oidc", second));

        await AssertResetAsync(id);
    }

    [Theory]
    [InlineData("oidc")]
    [InlineData("saml")]
    public async Task AnAccountInvitedToAnOrganization_IsNotAdoptedByAnothersConnection(string kind)
    {
        var id = await SelfRegisteredAsync();
        _factory.OrganizationMembershipStore.With("org-acme", id, MembershipStatus.Invited);
        var beta = await ConnectionAsync(kind, "org-beta", [Domain]);

        var location = await FederateAsync(kind, beta);

        Assert.Contains("error=access_denied", location);
        Assert.Empty(await _users.GetLoginsAsync(id));
        Assert.NotNull((await _users.GetAsync(id))!.PasswordHash);
    }

    // -----------------------------------------------------------------------

    private async Task<string> SelfRegisteredAsync()
    {
        var user = new AuthUser
        {
            Id = Guid.NewGuid().ToString("N"),
            Email = Email,
            NormalizedEmail = Email.ToUpperInvariant(),
            PasswordHash = "set-by-whoever-registered",
            EmailConfirmed = false,
            LockoutEnabled = true,
            SecurityStamp = NewStamp(),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await _users.CreateAsync(user);
        await FactorAsync(user.Id, "earlier");
        return user.Id;
    }

    private async Task<string> OwnerAddsAFactorAsync(string userId)
    {
        await FactorAsync(userId, "owners");
        var user = (await _users.GetAsync(userId))!;
        user.MfaEnabled = true;
        await _users.UpdateAsync(user);
        return user.SecurityStamp!;
    }

    private Task FactorAsync(string userId, string id) => _factory.MfaStore.CreateCredentialAsync(new MfaCredential
    {
        Id = id,
        UserId = userId,
        Type = MfaCredentialType.Totp,
        SecretProtected = "secret",
        CreatedAt = DateTimeOffset.UtcNow,
    });

    private async Task AssertResetAsync(string userId)
    {
        var user = (await _users.GetAsync(userId))!;
        Assert.Null(user.PasswordHash);
        Assert.False(user.MfaEnabled);
        Assert.Empty(await _factory.MfaStore.GetCredentialsAsync(userId));
    }

    private async Task AssertKeptAsync(string userId, string stamp, string location)
    {
        var user = (await _users.GetAsync(userId))!;
        var factors = (await _factory.MfaStore.GetCredentialsAsync(userId)).Select(c => c.Id).ToList();
        Assert.True(factors.Contains("owners") && user.MfaEnabled && user.SecurityStamp == stamp,
            $"callback -> {location.Split('?')[0]}; factors [{string.Join(",", factors)}], " +
            $"MFA {(user.MfaEnabled ? "on" : "off")}, stamp {(user.SecurityStamp == stamp ? "unchanged" : "rotated")}");
        Assert.StartsWith("/login/mfa-challenge", location, StringComparison.Ordinal);
    }

    private static string NewStamp() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private Task OrganizationAsync(string id, string slug, bool verified, bool domain = true) =>
        _factory.OrganizationStore.UpsertAsync(new Organization
        {
            Id = id,
            Slug = slug,
            DisplayName = slug,
            Enabled = true,
            Domains = domain
                ? [new OrganizationDomain { Domain = Domain, VerificationToken = "t", VerifiedAt = verified ? DateTimeOffset.UtcNow : null }]
                : [],
            CreatedAt = DateTimeOffset.UtcNow,
        });

    private async Task<string> ConnectionAsync(string kind, string? organizationId, string[] allowedDomains)
    {
        object body = kind == "saml"
            ? new
            {
                connectionName = "s",
                entityId = "https://sp.test/adopt",
                metadataXml = SamlTestHelper.BuildIdpMetadata(),
                organizationId,
                allowedDomains,
                challengeMfaAfterLogin = true,
                jitProvisioningEnabled = true,
            }
            : new
            {
                connectionName = "c",
                metadataLocation = $"{_oidc.Issuer}/.well-known/openid-configuration",
                clientId = "test-oidc-client",
                clientSecret = "test-oidc-secret",
                redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                organizationId,
                allowedDomains,
                challengeMfaAfterLogin = true,
                jitProvisioningEnabled = true,
            };
        var response = await AdminAsync(HttpMethod.Post, $"/api/v1/{kind}/connections", body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"create failed: {response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("connectionId").GetString()!;
    }

    private async Task RemoveAsync(string kind, string connectionId)
    {
        var response = await AdminAsync(HttpMethod.Delete, $"/api/v1/{kind}/connections/{connectionId}", null);
        Assert.True(response.IsSuccessStatusCode, $"delete failed: {response.StatusCode}");
    }

    private Task<HttpResponseMessage> AdminAsync(HttpMethod method, string url, object? body)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        return _admin.SendAsync(request);
    }

    private Task<string> FederateAsync(string kind, string connectionId) =>
        FederatedSignIn.RunAsync(_factory, _oidc, kind, connectionId, "https://sp.test/adopt");
}

[Collection("Azurite")]
public sealed class AzureAdoptionRememberedTests(AzuriteFixture azurite) : AdoptionRememberedScenarios
{
    protected override Task<IUserStore> CreateUserStoreAsync() => _stores.AzureAsync(azurite);
}

public sealed class SqliteAdoptionRememberedTests : AdoptionRememberedScenarios
{
    protected override Task<IUserStore> CreateUserStoreAsync() => _stores.SqlAsync(SqlTestSource.Sqlite());
}

[Collection("Postgres")]
public sealed class PostgresAdoptionRememberedTests(PostgresFixture postgres) : AdoptionRememberedScenarios
{
    protected override Task<IUserStore> CreateUserStoreAsync() =>
        _stores.SqlAsync(SqlTestSource.Postgres(postgres.ConnectionString));
}

[Collection("Dynamo")]
public sealed class DynamoAdoptionRememberedTests(DynamoFixture dynamo) : AdoptionRememberedScenarios
{
    protected override Task<IUserStore> CreateUserStoreAsync() => _stores.DynamoAsync(dynamo);
}
