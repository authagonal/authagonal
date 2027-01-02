using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Xml;
using Authagonal.Server.Services.Saml;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>
/// XML from outside is held to a maximum element depth and size, and to a maximum number of comments and the like,
/// of namespaces, of attributes on an element and of characters in an attribute, before it is loaded.
/// </summary>
/// <remarks>
/// Each surface is exercised with a document at the limit, which is accepted, and one a little past it,
/// which is not. The root element is at depth 1.
/// </remarks>
public sealed class SamlDocumentLimitTests(AzuriteFixture azurite) : IAsyncLifetime, IClassFixture<AzuriteFixture>
{
    private const int MaxDepth = 32;
    private const int MaxCommentsAndSections = 256;
    private const int MaxNamespaces = 64;
    private const int MaxAttributeLength = 8192;
    private const int MaxAttributes = 256;
    private const string SpEntityId = "https://sp.test/limits";

    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private string _adminToken = null!;

    public async Task InitializeAsync()
    {
        _factory.AzuriteConnectionString = azurite.ConnectionString;
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();
        _adminToken = await _factory.GetAdminTokenAsync(_client);
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Fact]
    public async Task AResponseNestedPastTheDepthLimitIsRefusedAtTheAcs()
    {
        var connectionId = await CreateConnectionAsync();

        // Response (1) > Extensions (2) > the nested elements.
        var atLimit = await SignInAsync(connectionId, MaxDepth - 2);
        Assert.DoesNotContain("error=", atLimit, StringComparison.Ordinal);

        var past = await SignInAsync(connectionId, MaxDepth - 1);
        Assert.Contains("error=saml_error", past, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APostedLogoutRequestNestedPastTheDepthLimitIsNotRead()
    {
        var connectionId = await CreateConnectionAsync();

        // Read and then refused for being unsigned.
        Assert.Contains("not signed", await PostLogoutAsync(connectionId, LogoutRequest(Nested(MaxDepth - 2))));
        Assert.Contains("Expected a LogoutRequest", await PostLogoutAsync(connectionId, LogoutRequest(Nested(MaxDepth - 1))));
    }

    [Fact]
    public async Task ARedirectLogoutRequestNestedPastTheDepthLimitIsNotRead()
    {
        var connectionId = await CreateConnectionAsync();

        Assert.Contains("not signed", await GetLogoutAsync(connectionId, LogoutRequest(Nested(MaxDepth - 2))));
        Assert.Contains("Expected a LogoutRequest", await GetLogoutAsync(connectionId, LogoutRequest(Nested(MaxDepth - 1))));
    }

    [Fact]
    public async Task APostedLogoutRequestLargerThanTheLimitIsNotRead()
    {
        var connectionId = await CreateConnectionAsync();

        Assert.Contains("not signed", await PostLogoutAsync(connectionId, LogoutRequest(Padding(200 * 1024))));
        Assert.Contains("Expected a LogoutRequest", await PostLogoutAsync(connectionId, LogoutRequest(Padding(256 * 1024))));
    }

    [Fact]
    public async Task PastedMetadataNestedPastTheDepthLimitIsRefused()
    {
        // EntityDescriptor (1) > Extensions (2) > the nested elements.
        var (atStatus, atBody) = await CreateWithMetadataAsync(Metadata(Nested(MaxDepth - 2)));
        Assert.True(atStatus is HttpStatusCode.OK or HttpStatusCode.Created, atBody);

        var (status, body) = await CreateWithMetadataAsync(Metadata(Nested(MaxDepth - 1)));
        Assert.True(status == HttpStatusCode.BadRequest, $"{status} {body}");
        Assert.Contains("invalid_metadata", body);
    }

    [Fact]
    public async Task PastedMetadataLargerThanTheLimitIsRefused()
    {
        var (atStatus, atBody) = await CreateWithMetadataAsync(Metadata(Padding(900 * 1024)));
        Assert.True(atStatus is HttpStatusCode.OK or HttpStatusCode.Created, atBody);

        var (status, body) = await CreateWithMetadataAsync(Metadata(Padding(1024 * 1024)));
        Assert.True(status == HttpStatusCode.BadRequest, $"{status} {body}");
        Assert.Contains("invalid_metadata", body);
    }

    [Theory]
    [InlineData("<!--c-->")]
    [InlineData("<![CDATA[c]]>")]
    [InlineData("<?c?>")]
    public async Task AResponseWithTooManyCommentsOrSectionsIsRefusedAtTheAcs(string one)
    {
        var connectionId = await CreateConnectionAsync();

        var atLimit = await SignInWithAsync(connectionId, Repeat(one, MaxCommentsAndSections));
        Assert.DoesNotContain("error=", atLimit, StringComparison.Ordinal);

        var past = await SignInWithAsync(connectionId, Repeat(one, MaxCommentsAndSections + 1));
        Assert.Contains("error=saml_error", past, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AResponseWithTooManyNamespacesIsRefusedAtTheAcs()
    {
        var connectionId = await CreateConnectionAsync();

        // The response declares three of its own: the protocol, the assertion and the signature namespace.
        var atLimit = await SignInWithAsync(connectionId, Namespaces(MaxNamespaces - 3));
        Assert.DoesNotContain("error=", atLimit, StringComparison.Ordinal);

        var past = await SignInWithAsync(connectionId, Namespaces(MaxNamespaces - 2));
        Assert.Contains("error=saml_error", past, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AResponseWithAnAttributeLongerThanTheLimitIsRefusedAtTheAcs()
    {
        var connectionId = await CreateConnectionAsync();

        var atLimit = await SignInWithAsync(connectionId, $"<n a=\"{new string('a', MaxAttributeLength)}\"/>");
        Assert.DoesNotContain("error=", atLimit, StringComparison.Ordinal);

        var past = await SignInWithAsync(connectionId, $"<n a=\"{new string('a', MaxAttributeLength + 1)}\"/>");
        Assert.Contains("error=saml_error", past, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AResponseWithMoreAttributesOnOneElementThanTheLimitIsRefusedAtTheAcs()
    {
        var connectionId = await CreateConnectionAsync();

        var atLimit = await SignInWithAsync(connectionId, Attributes(MaxAttributes));
        Assert.DoesNotContain("error=", atLimit, StringComparison.Ordinal);

        var past = await SignInWithAsync(connectionId, Attributes(MaxAttributes + 1));
        Assert.Contains("error=saml_error", past, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PastedMetadataWithMoreAttributesOnOneElementThanTheLimitIsRefused()
    {
        var (atStatus, atBody) = await CreateWithMetadataAsync(Metadata(Attributes(MaxAttributes)));
        Assert.True(atStatus is HttpStatusCode.OK or HttpStatusCode.Created, atBody);

        var (status, body) = await CreateWithMetadataAsync(Metadata(Attributes(MaxAttributes + 1)));
        Assert.True(status == HttpStatusCode.BadRequest, $"{status} {body}");
        Assert.Contains("invalid_metadata", body);
    }

    [Fact]
    public async Task ALogoutRequestOutsideTheLimitsIsNotRead()
    {
        var connectionId = await CreateConnectionAsync();

        foreach (var (within, past) in new[]
        {
            (Repeat("<!--c-->", MaxCommentsAndSections), Repeat("<!--c-->", MaxCommentsAndSections + 1)),
            // Two of its own: the protocol and the assertion namespace.
            (Namespaces(MaxNamespaces - 2), Namespaces(MaxNamespaces - 1)),
            (Attributes(MaxAttributes), Attributes(MaxAttributes + 1)),
        })
        {
            Assert.Contains("not signed", await PostLogoutAsync(connectionId, LogoutRequest(within)));
            Assert.Contains("Expected a LogoutRequest", await PostLogoutAsync(connectionId, LogoutRequest(past)));
            Assert.Contains("Expected a LogoutRequest", await GetLogoutAsync(connectionId, LogoutRequest(past)));
        }
    }

    // Some providers declare the schema namespaces again on every attribute value.
    [Fact]
    public async Task ANamespaceDeclaredAgainAndAgainCountsOnce()
    {
        var connectionId = await CreateConnectionAsync();

        var result = await SignInWithAsync(connectionId, Repeat(
            "<a xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"/>", 500));

        Assert.DoesNotContain("error=", result, StringComparison.Ordinal);
    }

    [Fact]
    public void ADecryptedAssertionIsHeldToTheDepthLimitWhereItIsInserted()
    {
        const string acs = "https://sp.test/saml/c1/acs";

        using var spCert = SamlSpKey.Load(SamlSpKey.CreateCertificate(SpEntityId));
        using var spKey = spCert.GetRSAPrivateKey()!;
        var log = new CapturingLogger();
        var parser = new SamlResponseParser(log);

        // Response (1) > EncryptedAssertion (2) > Assertion (3) > AttributeStatement (4) > Attribute (5)
        // > AttributeValue (6) > the nested elements.
        SamlParseResult Parse(int nesting)
        {
            var signed = SamlTestHelper.BuildSignedResponse(acs, SpEntityId, "user@example.com",
                email: "user@example.com", signAssertion: true,
                extraAttributesXml:
                    $"<saml:Attribute Name=\"deep\"><saml:AttributeValue>{Nested(nesting)}</saml:AttributeValue></saml:Attribute>");
            var encrypted = SamlTestHelper.EncryptAssertionInResponse(signed, spCert);
            return parser.Parse(encrypted, new SamlResponseValidationContext(
                acs, SpEntityId, null, [SamlTestHelper.TestCertificate], DecryptionKey: spKey));
        }

        var atLimit = Parse(MaxDepth - 6);
        Assert.True(atLimit.Success, atLimit.Error);

        var past = Parse(MaxDepth - 5);
        Assert.False(past.Success);
        Assert.Equal(SamlResponseParser.DecryptionFailure, past.Error);
        // The refusal is this library's own, so it does not depend on the runtime's servicing level.
        Assert.IsAssignableFrom<XmlException>(log.LastException);
    }

    [Fact]
    public void ADecryptedAssertionIsHeldToTheAttributeLimit()
    {
        const string acs = "https://sp.test/saml/c1/acs";

        using var spCert = SamlSpKey.Load(SamlSpKey.CreateCertificate(SpEntityId));
        using var spKey = spCert.GetRSAPrivateKey()!;
        var parser = new SamlResponseParser(new CapturingLogger());

        SamlParseResult Parse(int attributes)
        {
            var signed = SamlTestHelper.BuildSignedResponse(acs, SpEntityId, "user@example.com",
                email: "user@example.com", signAssertion: true,
                extraAttributesXml:
                    $"<saml:Attribute Name=\"wide\"><saml:AttributeValue>{Attributes(attributes)}</saml:AttributeValue></saml:Attribute>");
            return parser.Parse(SamlTestHelper.EncryptAssertionInResponse(signed, spCert), new SamlResponseValidationContext(
                acs, SpEntityId, null, [SamlTestHelper.TestCertificate], DecryptionKey: spKey));
        }

        var atLimit = Parse(MaxAttributes);
        Assert.True(atLimit.Success, atLimit.Error);

        var past = Parse(MaxAttributes + 1);
        Assert.False(past.Success);
        Assert.Equal(SamlResponseParser.DecryptionFailure, past.Error);
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────────────

    private static string Nested(int levels)
        => string.Concat(Enumerable.Repeat("<n>", levels)) + string.Concat(Enumerable.Repeat("</n>", levels));

    private static string Padding(int length) => "<!--" + new string('a', length) + "-->";

    private static string Repeat(string one, int count) => string.Concat(Enumerable.Repeat(one, count));

    private static string Namespaces(int count) =>
        string.Concat(Enumerable.Range(0, count).Select(i => $"<p{i}:n xmlns:p{i}=\"urn:example:{i}\"/>"));

    private static string Attributes(int count) =>
        "<n " + string.Join(' ', Enumerable.Range(0, count).Select(i => $"a{i}=\"\"")) + "/>";

    private async Task<string> CreateConnectionAsync()
    {
        var (status, body) = await CreateWithMetadataAsync(
            SamlTestHelper.BuildIdpMetadata(sloUrl: "https://idp.test/slo"), domain: "example.com");
        Assert.True(status is HttpStatusCode.OK or HttpStatusCode.Created, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("connectionId").GetString()!;
    }

    private async Task<(HttpStatusCode, string)> CreateWithMetadataAsync(string metadataXml, string? domain = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/saml/connections")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                connectionName = "Limits IdP",
                entityId = SpEntityId,
                metadataXml,
                allowedDomains = domain is null ? Array.Empty<string>() : new[] { domain },
                jitProvisioningEnabled = true,
            }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminToken);

        var response = await _client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static string Metadata(string extensionContent)
    {
        var metadata = SamlTestHelper.BuildIdpMetadata();
        var at = metadata.IndexOf("<IDPSSODescriptor", StringComparison.Ordinal);
        return metadata.Insert(at, $"<Extensions>{extensionContent}</Extensions>");
    }

    private Task<string> SignInAsync(string connectionId, int nesting) => SignInWithAsync(connectionId, Nested(nesting));

    /// <summary>Runs the SP-initiated flow and returns where the ACS sent the browser.</summary>
    private async Task<string> SignInWithAsync(string connectionId, string extensions)
    {
        var browser = _factory.CreateClient(new() { AllowAutoRedirect = false });
        var login = await browser.GetAsync($"/saml/{connectionId}/login");
        var query = System.Web.HttpUtility.ParseQueryString(login.Headers.Location!.Query);
        var authnRequest = new XmlDocument();
        authnRequest.LoadXml(SamlRedirectBinding.Inflate(query["SAMLRequest"]!));

        var response = SamlTestHelper.BuildSignedResponse(
            $"{AuthagonalTestFactory.TestIssuer}/saml/{connectionId}/acs", SpEntityId, "limits@example.com",
            inResponseTo: authnRequest.DocumentElement!.GetAttribute("ID"),
            email: "limits@example.com", signAssertion: true);

        // Outside the signed assertion, in the place the schema gives a Response for extensions.
        var xml = Encoding.UTF8.GetString(Convert.FromBase64String(response));
        xml = xml.Insert(xml.IndexOf("<samlp:Status", StringComparison.Ordinal),
            $"<samlp:Extensions>{extensions}</samlp:Extensions>");

        var acs = await browser.PostAsync($"/saml/{connectionId}/acs", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["SAMLResponse"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(xml)) }));
        Assert.Equal(HttpStatusCode.Redirect, acs.StatusCode);
        return acs.Headers.Location!.ToString();
    }

    private static string LogoutRequest(string extensionContent) =>
        "<samlp:LogoutRequest xmlns:samlp=\"urn:oasis:names:tc:SAML:2.0:protocol\" "
        + "xmlns:saml=\"urn:oasis:names:tc:SAML:2.0:assertion\" "
        + $"ID=\"_lq{Guid.NewGuid():N}\" Version=\"2.0\" IssueInstant=\"{DateTime.UtcNow:O}\">"
        + "<saml:Issuer>https://idp.test</saml:Issuer>"
        + $"<samlp:Extensions>{extensionContent}</samlp:Extensions>"
        + "<saml:NameID>user@example.com</saml:NameID></samlp:LogoutRequest>";

    private async Task<string> PostLogoutAsync(string connectionId, string xml)
    {
        var response = await _client.PostAsync($"/saml/{connectionId}/slo", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["SAMLRequest"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(xml)) }));
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<string> GetLogoutAsync(string connectionId, string xml)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionMode.Compress, leaveOpen: true))
            deflate.Write(Encoding.UTF8.GetBytes(xml));
        var encoded = Uri.EscapeDataString(Convert.ToBase64String(output.ToArray()));

        var response = await _client.GetAsync($"/saml/{connectionId}/slo?SAMLRequest={encoded}");
        return await response.Content.ReadAsStringAsync();
    }

    private sealed class CapturingLogger : ILogger<SamlResponseParser>
    {
        public Exception? LastException { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null) LastException = exception;
        }
    }
}
