using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Xml;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.AwsProvider.Stores;
using Authagonal.AzureProvider.Stores;
using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;
using Authagonal.Server.Services;
using Authagonal.SqlProvider.Sql;
using Authagonal.SqlProvider.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// A federated sign-in with an address that has no domain part ("ada@", "@"), on each user store and SSO domain
/// store: no route is looked up for it, and the sign-in succeeds. An address with no "@" is beside them.
/// </summary>
[Collection("Dynamo")]
public sealed class DomainlessAddressSignInTests(DynamoFixture dynamo, AzuriteFixture azurite)
    : IClassFixture<AzuriteFixture>, IAsyncLifetime
{
    private readonly OidcMockHandler _oidc = new();
    private SqlDataSource? _state;
    private SqlDataSource? _sqlite;
    private AuthagonalTestFactory? _built;
    private HttpClient _admin = null!;

    private AuthagonalTestFactory _factory { get => _built!; set => _built = value; }

    private IUserStore Users => _factory.Services.GetRequiredService<IUserStore>();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_built is not null)
            await _built.DisposeAsync();
        if (_state is not null)
            await _state.DisposeAsync();
        if (_sqlite is not null)
            await _sqlite.DisposeAsync();
    }

    [Theory]
    [InlineData("memory", "oidc", "ada@")]
    [InlineData("memory", "oidc", "@")]
    [InlineData("memory", "oidc", "ada")]
    [InlineData("memory", "saml", "ada@")]
    [InlineData("memory", "saml", "@")]
    [InlineData("memory", "saml", "ada")]
    [InlineData("sqlite", "oidc", "ada@")]
    [InlineData("sqlite", "oidc", "@")]
    [InlineData("sqlite", "oidc", "ada")]
    [InlineData("sqlite", "saml", "ada@")]
    [InlineData("sqlite", "saml", "@")]
    [InlineData("sqlite", "saml", "ada")]
    [InlineData("azure", "oidc", "ada@")]
    [InlineData("azure", "oidc", "@")]
    [InlineData("azure", "oidc", "ada")]
    [InlineData("azure", "saml", "ada@")]
    [InlineData("azure", "saml", "@")]
    [InlineData("azure", "saml", "ada")]
    [InlineData("dynamo", "oidc", "ada@")]
    [InlineData("dynamo", "oidc", "@")]
    [InlineData("dynamo", "oidc", "ada")]
    [InlineData("dynamo", "saml", "ada@")]
    [InlineData("dynamo", "saml", "@")]
    [InlineData("dynamo", "saml", "ada")]
    public async Task FirstSignIn_CreatesTheAccount_AndTheNextOneOpensIt(string store, string protocol, string address)
    {
        await HostAsync(store);
        var connection = await ConnectionAsync(protocol);
        var providerKey = protocol == "oidc" ? _oidc.Subject : address;

        AssertSignedIn(await SignInAsync(protocol, connection, address));
        var login = await Users.FindLoginAsync($"{protocol}:{connection}", providerKey);
        Assert.NotNull(login);
        var user = await Users.FindByEmailAsync(address);
        Assert.NotNull(user);
        Assert.Equal(login.UserId, user.Id);
        Assert.Equal(address, user.Email);
        Assert.True(user.EmailConfirmed);

        AssertSignedIn(await SignInAsync(protocol, connection, address));
        Assert.Equal(user.Id, (await Users.FindLoginAsync($"{protocol}:{connection}", providerKey))?.UserId);
    }

    // An account under such an address can only come from data that predates the checks: it is written directly.
    [Theory]
    [InlineData("memory")]
    [InlineData("dynamo")]
    public async Task Oidc_AutoLink_LinksTheExistingAccount(string store)
    {
        await HostAsync(store);
        var connection = await ConnectionAsync("oidc");
        var providers = _factory.Services.GetRequiredService<IOidcProviderStore>();
        var config = (await providers.GetAsync(connection))!;
        config.AutoLinkExistingByEmail = true;
        await providers.UpsertAsync(config);
        await Users.CreateAsync(new AuthUser
        {
            Id = "legacy",
            Email = "ada@",
            NormalizedEmail = "ADA@",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            CreatedAt = DateTimeOffset.UtcNow,
        });

        AssertSignedIn(await SignInAsync("oidc", connection, "ada@"));

        Assert.Equal("legacy", (await Users.FindLoginAsync($"oidc:{connection}", _oidc.Subject))?.UserId);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("azure")]
    [InlineData("dynamo")]
    public async Task RouteStore_HasNoRouteForAnEmptyDomain(string store)
    {
        var routes = await RouteStoreAsync(store);
        await routes.UpsertAsync(new SsoDomain
        {
            Domain = "acme.test",
            ConnectionId = "c",
            ProviderType = "oidc",
            Scheme = "oidc:c",
        });

        Assert.Null(await routes.GetAsync(""));
        Assert.Equal("c", (await routes.GetAsync("acme.test"))?.ConnectionId);
    }

    // ── helpers ──

    private static void AssertSignedIn(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.OriginalString);
    }

    private async Task<ISsoDomainStore> RouteStoreAsync(string store)
    {
        var table = $"dr{Guid.NewGuid():N}"[..16] + "SsoDomains";
        switch (store)
        {
            case "memory":
                return new InMemorySsoDomainStore();
            case "sqlite":
                _state ??= SqlTestSource.Sqlite();
                return new SqlSsoDomainStore((await _state.EnsureTablesAsync([table]))[table], EnvPartitioner.Live);
            case "azure":
                return new TableSsoDomainStore(AzureStores.Table(azurite.ConnectionString, table), EnvPartitioner.Live);
            default:
                var db = dynamo.CreateClient();
                await DynamoTableProvisioner.EnsureTableAsync(db, table);
                return new DynamoSsoDomainStore(new DynamoTable(db, table), EnvPartitioner.Live);
        }
    }

    private static async Task<JsonElement> Expect(Task<HttpResponseMessage> request)
    {
        var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode,
            $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.PathAndQuery} -> {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private HttpClient Bearer(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task HostAsync(string store)
    {
        _state ??= SqlTestSource.Sqlite();
        var state = await _state.EnsureTablesAsync(["OidcState", "SamlReplay"]);
        var prefix = $"ed{Guid.NewGuid():N}"[..16];
        IUserStore? users = null;
        ISsoDomainStore? domains = null;

        if (store == "sqlite")
        {
            _sqlite = SqlTestSource.Sqlite();
            var tables = await _sqlite.EnsureTablesAsync([.. new[]
            {
                "Users", "Emails", "Logins", "ExtIds", "FirstNames", "LastNames", "EmailDomains",
            }.Select(name => prefix + name)]);
            SqlTable T(string name) => tables[prefix + name];
            users = new SqlUserStore(T("Users"), T("Emails"), T("Logins"), T("ExtIds"), T("FirstNames"), T("LastNames"),
                EnvPartitioner.Live, userEmailDomains: T("EmailDomains"));
        }
        else if (store == "dynamo")
        {
            var db = dynamo.CreateClient();
            async Task<DynamoTable> T(string name)
            {
                await DynamoTableProvisioner.EnsureTableAsync(db, prefix + name);
                return new DynamoTable(db, prefix + name);
            }

            users = new DynamoUserStore(await T("Users"), await T("Emails"), await T("Logins"), await T("ExtIds"),
                await T("FirstNames"), await T("LastNames"), EnvPartitioner.Live, userEmailDomains: await T("EmailDomains"));
        }
        else if (store == "azure")
        {
            users = AzureStores.UserStore(azurite.ConnectionString, prefix);
        }

        if (store != "memory")
            domains = await RouteStoreAsync(store);

        _factory = new AuthagonalTestFactory
        {
            OidcHttpHandler = _oidc,
            UserStoreOverride = users,
            OverrideStores = services =>
            {
                if (domains is not null)
                    services.AddSingleton(domains);
            },
            ConfigureServices = services =>
            {
                services.AddSingleton<IOidcStateStore>(new SqlOidcStateStore(state["OidcState"], TimeSpan.FromMinutes(10)));
                services.AddSingleton<ISamlReplayCache>(new SqlSamlReplayCache(state["SamlReplay"], TimeSpan.FromMinutes(10)));
            },
        };
        _factory.CreateClient().Dispose();
        await _factory.SeedTestDataAsync();
        _admin = Bearer(await _factory.GetAdminTokenAsync(_factory.CreateClient()));
    }

    private async Task<string> ConnectionAsync(string protocol)
    {
        var body = new Dictionary<string, object?>
        {
            ["connectionName"] = "c",
            ["allowedDomains"] = Array.Empty<string>(),
            ["jitProvisioningEnabled"] = true,
        };
        if (protocol == "saml")
        {
            body["entityId"] = "https://sp.test/domainless";
            body["metadataXml"] = SamlTestHelper.BuildIdpMetadata();
        }
        else
        {
            body["metadataLocation"] = $"{_oidc.Issuer}/.well-known/openid-configuration";
            body["clientId"] = "test-oidc-client";
            body["clientSecret"] = "test-oidc-secret";
            body["redirectUrl"] = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback";
        }
        var made = await Expect(_admin.PostAsJsonAsync($"/api/v1/{protocol}/connections", body));
        return made.GetProperty("connectionId").GetString()!;
    }

    private async Task<HttpResponseMessage> SignInAsync(string protocol, string connectionId, string email)
    {
        _oidc.Email = email;
        var browser = _factory.CreateClient(new Infrastructure.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        browser.BaseAddress = new Uri("https://test.authagonal.local/");

        if (protocol == "oidc")
        {
            var login = await browser.GetAsync($"/oidc/{connectionId}/login?returnUrl=/");
            var qs = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
            _oidc.Nonce = qs["nonce"]!;
            return await browser.GetAsync($"/oidc/callback?code=c&state={Uri.EscapeDataString(qs["state"]!)}");
        }

        var start = await browser.GetAsync($"/saml/{connectionId}/login");
        var query = HttpUtility.ParseQueryString(new Uri(start.Headers.Location!.ToString()).Query);
        using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(deflate, Encoding.UTF8);
        var doc = new XmlDocument();
        doc.LoadXml(await reader.ReadToEndAsync());
        var saml = SamlTestHelper.BuildSignedResponse(
            $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs", "https://sp.test/domainless", email,
            inResponseTo: doc.DocumentElement!.GetAttribute("ID"), email: email);
        return await browser.PostAsync($"/saml/{connectionId}/acs",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = saml }));
    }
}
