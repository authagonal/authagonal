using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Json;
using System.Xml;
using Authagonal.Core.Services;
using Authagonal.Server.Services;
using Authagonal.Server.Services.Oidc;
using Authagonal.Server.Services.Saml;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

/// <summary>
/// A document may start with a byte order mark: Microsoft Entra's federation metadata does. The mark says
/// how the bytes are encoded and is no part of the XML or JSON that follows.
/// </summary>
internal static class Marked
{
    public static byte[] Utf8(string text) => Bytes(text, Encoding.UTF8);

    public static byte[] Bytes(string text, Encoding encoding) =>
        [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];

    /// <summary>Answers every request with the body the path selects.</summary>
    public sealed class Server(Func<string, byte[]> body) : HttpMessageHandler, IHttpClientFactory
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body(request.RequestUri!.AbsolutePath)),
            });

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
    }

    /// <summary>
    /// Metadata laid out as Entra publishes it: a signature first, the WS-Federation role, then the SAML
    /// IdP descriptor with a Redirect and a POST endpoint.
    /// </summary>
    public static string EntraShapedMetadata()
    {
        var certificate = Convert.ToBase64String(SamlTestHelper.TestCertificate.Export(X509ContentType.Cert));
        var keyDescriptor = $"""<KeyDescriptor use="signing"><KeyInfo xmlns="http://www.w3.org/2000/09/xmldsig#"><X509Data><X509Certificate>{certificate}</X509Certificate></X509Data></KeyInfo></KeyDescriptor>""";

        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(
            """<?xml version="1.0" encoding="utf-8"?><EntityDescriptor ID="_entra" entityID="https://idp.test" xmlns="urn:oasis:names:tc:SAML:2.0:metadata">"""
            + """<RoleDescriptor xsi:type="fed:SecurityTokenServiceType" protocolSupportEnumeration="http://docs.oasis-open.org/wsfed/federation/200706" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:fed="http://docs.oasis-open.org/wsfed/federation/200706">"""
            + keyDescriptor + "</RoleDescriptor>"
            + """<IDPSSODescriptor protocolSupportEnumeration="urn:oasis:names:tc:SAML:2.0:protocol">"""
            + keyDescriptor
            + """<SingleLogoutService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-Redirect" Location="https://idp.test/slo" />"""
            + """<SingleSignOnService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-Redirect" Location="https://idp.test/sso" />"""
            + """<SingleSignOnService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST" Location="https://idp.test/sso" />"""
            + "</IDPSSODescriptor></EntityDescriptor>");

        Sign(doc, "_entra", first: true);
        return doc.OuterXml;
    }

    public static void Sign(XmlDocument doc, string id, bool first = false)
    {
        var signedXml = new SignedXml(doc) { SigningKey = SamlTestHelper.TestKey };
        var reference = new Reference("#" + id) { DigestMethod = SignedXml.XmlDsigSHA256Url };
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigExcC14NTransform());
        signedXml.AddReference(reference);
        signedXml.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
        signedXml.SignedInfo.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;
        signedXml.KeyInfo = new KeyInfo();
        signedXml.KeyInfo.AddClause(new KeyInfoX509Data(SamlTestHelper.TestCertificate));
        signedXml.ComputeSignature();

        var signature = doc.ImportNode(signedXml.GetXml(), true);
        if (first)
            doc.DocumentElement!.PrependChild(signature);
        else
            doc.DocumentElement!.AppendChild(signature);
    }
}

public sealed class ByteOrderMarkFetchTests
{
    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    public async Task Fetched_text_does_not_start_with_the_byte_order_mark(string charset)
    {
        var server = new Marked.Server(_ => Marked.Bytes("<a>é</a>", Encoding.GetEncoding(charset)));

        var text = await Authagonal.Core.Services.SafeOutboundHttp.GetStringAsync(
            server.CreateClient(""), "https://idp.test/metadata");

        Assert.Equal("<a>é</a>", text);
    }

    [Fact]
    public async Task Fetched_text_without_a_mark_is_read_as_utf8()
    {
        var server = new Marked.Server(_ => Encoding.UTF8.GetBytes("<a>é</a>"));

        var text = await Authagonal.Core.Services.SafeOutboundHttp.GetStringAsync(
            server.CreateClient(""), "https://idp.test/metadata");

        Assert.Equal("<a>é</a>", text);
    }

    [Fact]
    public async Task Entra_shaped_metadata_with_the_mark_is_parsed_from_its_url()
    {
        var bytes = Marked.Utf8(Marked.EntraShapedMetadata());
        var parser = new SamlMetadataParser(new Marked.Server(_ => bytes));

        var metadata = await parser.ParseFromUrlAsync("https://idp.test/metadata");

        Assert.Equal("https://idp.test", metadata.EntityId);
        Assert.Equal("https://idp.test/sso", metadata.SingleSignOnServiceUrl);
        Assert.Single(metadata.SigningCertificates);
    }

    [Fact]
    public async Task Discovery_and_key_set_with_the_mark_are_read()
    {
        using var rsa = RSA.Create(2048);
        var key = rsa.ExportParameters(false);
        var jwks = JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new
                {
                    kty = "RSA",
                    kid = "k1",
                    use = "sig",
                    n = Convert.ToBase64String(key.Modulus!).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
                    e = Convert.ToBase64String(key.Exponent!).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
                },
            },
        });
        var discovery = JsonSerializer.Serialize(new
        {
            issuer = "https://idp.test",
            authorization_endpoint = "https://idp.test/authorize",
            token_endpoint = "https://idp.test/token",
            jwks_uri = "https://idp.test/jwks",
        });
        var server = new Marked.Server(path => Marked.Utf8(path == "/jwks" ? jwks : discovery));
        var client = new OidcDiscoveryClient(
            server, new MemoryCache(new MemoryCacheOptions()), Options.Create(new CacheOptions()));

        var document = await client.GetDiscoveryAsync("https://idp.test/.well-known/openid-configuration");

        Assert.Equal("https://idp.test/authorize", document.AuthorizationEndpoint);
        Assert.Single(document.SigningKeys);
    }
}

/// <summary>The same through the endpoints of a real host.</summary>
[Collection("Azurite")]
public sealed class ByteOrderMarkEndpointTests(AzuriteFixture azurite) : IAsyncLifetime
{
    private const string Email = "marked@example.com";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public async Task InitializeAsync()
    {
        _factory.AzuriteConnectionString = azurite.ConnectionString;
        _factory.SamlHttpHandler = new Marked.Server(_ => Marked.Utf8(Marked.EntraShapedMetadata()));
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    private async Task<string> CreateConnectionAsync(string? metadataLocation = null, string? metadataXml = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/saml/connections")
        {
            Content = JsonContent.Create(new
            {
                connectionName = "Marked IdP",
                entityId = "https://sp.test/marked",
                metadataLocation,
                metadataXml,
                allowedDomains = new[] { "example.com" },
                jitProvisioningEnabled = true,
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);
        var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"create failed: {response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("connectionId").GetString()!;
    }

    /// <summary>Starts a login and returns the id of the AuthnRequest the browser is sent away with.</summary>
    private async Task<string> BeginLoginAsync(string connectionId)
    {
        var login = await _client.GetAsync($"/saml/{connectionId}/login");
        var body = await login.Content.ReadAsStringAsync();
        Assert.True(login.StatusCode == HttpStatusCode.Redirect, $"login answered {(int)login.StatusCode}: {body}");
        var location = login.Headers.Location!.ToString();
        Assert.StartsWith("https://idp.test/sso?SAMLRequest=", location, StringComparison.Ordinal);

        var request = new XmlDocument();
        request.LoadXml(SamlRedirectBinding.Inflate(
            System.Web.HttpUtility.ParseQueryString(new Uri(location).Query)["SAMLRequest"]!));
        return request.DocumentElement!.GetAttribute("ID");
    }

    private async Task SignInAsync(string connectionId, bool markTheResponse)
    {
        var requestId = await BeginLoginAsync(connectionId);
        var response = SamlTestHelper.BuildSignedResponse(
            $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs", "https://sp.test/marked", Email,
            inResponseTo: requestId, email: Email);
        if (markTheResponse)
            response = Convert.ToBase64String([.. Encoding.UTF8.GetPreamble(), .. Convert.FromBase64String(response)]);

        var acs = await _client.PostAsync($"/saml/{connectionId}/acs",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = response }));

        Assert.Equal(HttpStatusCode.Redirect, acs.StatusCode);
        Assert.Equal("/", acs.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/auth/session")).StatusCode);
    }

    [Fact]
    public async Task Login_goes_to_the_provider_when_its_metadata_url_sends_the_mark()
    {
        var connectionId = await CreateConnectionAsync(metadataLocation: "https://idp.test/metadata");

        await BeginLoginAsync(connectionId);
    }

    [Fact]
    public async Task Pasted_metadata_that_still_starts_with_the_mark_is_accepted()
    {
        var connectionId = await CreateConnectionAsync(metadataXml: '\uFEFF' + Marked.EntraShapedMetadata());

        await BeginLoginAsync(connectionId);
    }

    [Fact]
    public async Task A_response_that_starts_with_the_mark_signs_the_user_in()
    {
        var connectionId = await CreateConnectionAsync(metadataXml: SamlTestHelper.BuildIdpMetadata());

        await SignInAsync(connectionId, markTheResponse: true);
    }

    [Fact]
    public async Task A_redirect_binding_logout_request_that_starts_with_the_mark_is_honoured()
    {
        var connectionId = await CreateConnectionAsync(metadataXml: Marked.EntraShapedMetadata());
        await SignInAsync(connectionId, markTheResponse: false);

        var slo = await _client.GetAsync(SamlSpKeySloEndpointTests.SignedSloPath(
            connectionId, '\uFEFF' + SamlSpKeySloEndpointTests.LogoutRequestXml(connectionId, Email)));

        Assert.True(slo.StatusCode == HttpStatusCode.Redirect,
            $"{(int)slo.StatusCode}: {await slo.Content.ReadAsStringAsync()}");
        Assert.Contains("SAMLResponse=", slo.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_posted_logout_request_that_starts_with_the_mark_is_honoured()
    {
        var connectionId = await CreateConnectionAsync(metadataXml: Marked.EntraShapedMetadata());
        await SignInAsync(connectionId, markTheResponse: false);

        var request = new XmlDocument { PreserveWhitespace = true };
        request.LoadXml(SamlSpKeySloEndpointTests.LogoutRequestXml(connectionId, Email));
        Marked.Sign(request, request.DocumentElement!.GetAttribute("ID"));

        var slo = await _client.PostAsync($"/saml/{connectionId}/slo", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["SAMLRequest"] = Convert.ToBase64String(Marked.Utf8(request.OuterXml)),
            }));

        Assert.True(slo.StatusCode == HttpStatusCode.Redirect,
            $"{(int)slo.StatusCode}: {await slo.Content.ReadAsStringAsync()}");
        Assert.Contains("SAMLResponse=", slo.Headers.Location!.ToString(), StringComparison.Ordinal);
    }
}
