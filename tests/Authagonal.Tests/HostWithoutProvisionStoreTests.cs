using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Web;
using System.Xml;
using Authagonal.Core.Stores;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Authagonal.Tests;

/// <summary>
/// A host that composes with <c>AddAuthagonalCore</c> and its own stores registers no
/// <see cref="IUserProvisionStore"/> (only the Azure, AWS and SQL providers do). Taking it as a handler
/// parameter made the request delegate infer a body parameter and answer 400 before the handler ran, so such a
/// host lost user creation on every one of the five paths that create a user.
/// </summary>
public sealed class HostWithoutProvisionStoreTests
{
    private static AuthagonalTestFactory NewFactory(string? azurite = null)
    {
        var factory = new AuthagonalTestFactory { OmitUserProvisionStore = true, AzuriteConnectionString = azurite };
        return factory;
    }

    [Fact]
    public async Task TheHostHasNoProvisionStore()
    {
        await using var factory = NewFactory();
        factory.CreateClient();
        Assert.Null(factory.Services.GetService<IUserProvisionStore>());
    }

    [Fact]
    public async Task Register_CreatesTheUser()
    {
        await using var factory = NewFactory();
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await factory.SeedTestDataAsync();

        var response = await client.PostAsJsonAsync("/api/auth/register", new { email = "noprov-register@example.com", password = "Str0ng!Pass1" });

        Assert.True(response.IsSuccessStatusCode, $"register answered {response.StatusCode}");
        Assert.NotNull(await factory.UserStore.FindByEmailAsync("noprov-register@example.com"));
    }

    [Fact]
    public async Task AdminCreate_CreatesTheUser()
    {
        await using var factory = NewFactory();
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        await factory.SeedTestDataAsync();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await factory.GetAdminTokenAsync(client));

        var response = await client.PostAsJsonAsync("/api/v1/profile/", new { email = "noprov-admin@example.com", password = "Str0ng!Pass1" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(await factory.UserStore.FindByEmailAsync("noprov-admin@example.com"));
    }

    [Fact]
    public async Task ScimPost_CreatesTheUser()
    {
        await using var factory = NewFactory();
        await factory.SeedTestDataAsync();
        var (_, token) = await factory.SeedScimClientAsync("scim-noprov");
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.PostAsJsonAsync("/scim/v2/Users", new
        {
            schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:User" },
            userName = "noprov-scim@example.com",
            active = true,
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(await factory.UserStore.FindByEmailAsync("noprov-scim@example.com"));
    }

    [Collection("Azurite")]
    public sealed class Federated(AzuriteFixture azurite)
    {
        [Fact]
        public async Task SamlAcs_CreatesTheUser()
        {
            const string email = "noprov-saml@jit.test";
            await using var factory = NewFactory(azurite.ConnectionString);
            var client = factory.CreateClient(new() { AllowAutoRedirect = false });
            await factory.SeedTestDataAsync();
            var admin = await factory.GetAdminTokenAsync(client);

            var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/saml/connections");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin);
            request.Content = new StringContent(JsonSerializer.Serialize(new
            {
                connectionName = "No store IdP",
                entityId = "https://sp.test/noprov",
                metadataXml = SamlTestHelper.BuildIdpMetadata(),
                allowedDomains = new[] { "jit.test" },
                jitProvisioningEnabled = true,
            }), Encoding.UTF8, "application/json");
            var created = await client.SendAsync(request);
            Assert.True(created.IsSuccessStatusCode, $"create failed: {created.StatusCode}");
            var connectionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionId").GetString()!;

            var login = await client.GetAsync($"/saml/{connectionId}/login");
            var query = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
            using var input = new MemoryStream(Convert.FromBase64String(query["SAMLRequest"]!));
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(deflate, Encoding.UTF8);
            var doc = new XmlDocument();
            doc.LoadXml(reader.ReadToEnd());
            var requestId = doc.DocumentElement!.Attributes["ID"]!.Value;
            var samlResponse = SamlTestHelper.BuildSignedResponse(
                $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs",
                "https://sp.test/noprov", email, inResponseTo: requestId, email: email);

            var acs = await client.PostAsync($"/saml/{connectionId}/acs", new FormUrlEncodedContent(
                new Dictionary<string, string> { ["SAMLResponse"] = samlResponse }));

            Assert.Equal(HttpStatusCode.Redirect, acs.StatusCode);
            Assert.DoesNotContain("error=", acs.Headers.Location!.ToString(), StringComparison.Ordinal);
            Assert.NotNull(await factory.UserStore.FindByEmailAsync(email));
        }

        [Fact]
        public async Task OidcCallback_CreatesTheUser()
        {
            var mock = new OidcMockHandler { Email = "noprov-oidc@oidctest.com" };
            await using var factory = new AuthagonalTestFactory
            {
                OmitUserProvisionStore = true,
                OidcHttpHandler = mock,
                AzuriteConnectionString = azurite.ConnectionString,
            };
            var client = factory.CreateClient(new() { AllowAutoRedirect = false });
            await factory.SeedTestDataAsync();
            var admin = await factory.GetAdminTokenAsync(client);

            var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/oidc/connections");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin);
            request.Content = new StringContent(JsonSerializer.Serialize(new
            {
                connectionName = "No store OIDC IdP",
                metadataLocation = $"{mock.Issuer}/.well-known/openid-configuration",
                clientId = "test-oidc-client",
                clientSecret = "test-oidc-secret",
                redirectUrl = $"{AuthagonalTestFactory.TestIssuer}/oidc/callback",
                allowedDomains = new[] { "oidctest.com" },
                jitProvisioningEnabled = true,
            }), Encoding.UTF8, "application/json");
            var created = await client.SendAsync(request);
            created.EnsureSuccessStatusCode();
            var connectionId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionId").GetString()!;

            var login = await client.GetAsync($"/oidc/{connectionId}/login?returnUrl=/");
            var qs = HttpUtility.ParseQueryString(new Uri(login.Headers.Location!.ToString()).Query);
            mock.Nonce = qs["nonce"]!;
            var cb = await client.GetAsync($"/oidc/callback?code=test-auth-code&state={Uri.EscapeDataString(qs["state"]!)}");

            Assert.Equal(HttpStatusCode.Redirect, cb.StatusCode);
            Assert.DoesNotContain("error=", cb.Headers.Location!.ToString(), StringComparison.Ordinal);
            Assert.NotNull(await factory.UserStore.FindByEmailAsync(mock.Email));
        }
    }
}
