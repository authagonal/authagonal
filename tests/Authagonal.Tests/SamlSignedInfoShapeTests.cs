using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Json;
using System.Xml;
using Authagonal.Server.Services.Saml;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Authagonal.Tests;

/// <summary>
/// A signature is read only when its SignedInfo holds the elements and attributes XML Signature gives it, each in
/// its place. Every document here is signed after it was changed, so its signature value is the right one for it.
/// </summary>
internal static class Resigned
{
    public const string AsSigned = "as signed";

    /// <summary>One of each thing a SignedInfo may not hold.</summary>
    public static TheoryData<string> Changes => new() { "foreign element", "nested chain", "stray attribute" };

    private const string Acs = "https://sp.test/saml/c1/acs";

    private sealed class IdSignedXml(XmlDocument document) : SignedXml(document)
    {
        public override XmlElement? GetIdElement(XmlDocument? document, string idValue) =>
            document?.SelectSingleNode($"//*[@ID='{idValue}']") as XmlElement;
    }

    public static XmlElement Child(XmlElement parent, string name) =>
        parent.ChildNodes.OfType<XmlElement>().First(e => e.LocalName == name);

    /// <summary>Signs <paramref name="element"/>, then changes the SignedInfo and signs that again.</summary>
    public static void Sign(XmlElement element, string change, Func<Transform>? canonicalization = null)
    {
        var document = element.OwnerDocument;
        var signed = new IdSignedXml(document) { SigningKey = SamlTestHelper.TestKey };
        signed.SignedInfo!.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;
        signed.SignedInfo.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
        var reference = new Reference("#" + element.GetAttribute("ID")) { DigestMethod = SignedXml.XmlDsigSHA256Url };
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(canonicalization?.Invoke() ?? new XmlDsigExcC14NTransform());
        signed.AddReference(reference);
        var certificate = new KeyInfo();
        certificate.AddClause(new KeyInfoX509Data(SamlTestHelper.TestCertificate));
        signed.KeyInfo = certificate;
        signed.ComputeSignature();

        var signature = (XmlElement)document.ImportNode(signed.GetXml(), deep: true);
        element.AppendChild(signature);
        var signedInfo = Child(signature, "SignedInfo");
        Apply(signedInfo, change);

        var alone = new XmlDocument { PreserveWhitespace = true };
        alone.LoadXml(signedInfo.OuterXml);
        var canonical = new XmlDsigExcC14NTransform();
        canonical.LoadInput(alone);
        using var bytes = (Stream)canonical.GetOutput(typeof(Stream));
        Child(signature, "SignatureValue").InnerText = Convert.ToBase64String(
            SamlTestHelper.TestKey.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    private static void Apply(XmlElement signedInfo, string change)
    {
        var document = signedInfo.OwnerDocument;
        var reference = Child(signedInfo, "Reference");
        XmlElement Element(string name) => name switch
        {
            "SignedInfo" => signedInfo,
            "Reference" => reference,
            "CanonicalizationMethod" or "SignatureMethod" => Child(signedInfo, name),
            "Transform" => Child(Child(reference, "Transforms"), "Transform"),
            _ => Child(reference, name),
        };
        XmlElement Foreign() => document.CreateElement("x", "foreign", "urn:example:foreign");
        void Lang(XmlElement element)
        {
            // Written with the xml prefix: the signature library itself lets xml:lang through.
            var lang = document.CreateAttribute("xml", "lang", "http://www.w3.org/XML/1998/namespace");
            lang.Value = "en";
            element.SetAttributeNode(lang);
        }

        switch (change.Split(" on ", 2))
        {
            case ["foreign element"]:
                Element("SignatureMethod").AppendChild(Foreign());
                break;
            case ["nested chain"]:
                var at = Element("DigestMethod");
                for (var i = 0; i < 8; i++)
                    at = (XmlElement)at.AppendChild(document.CreateElement("n"))!;
                break;
            case ["stray attribute"]:
                Lang(Element("SignatureMethod"));
                break;
            case ["foreign element", var name]:
                Element(name).AppendChild(Foreign());
                break;
            case ["stray attribute", var name]:
                Lang(Element(name));
                break;
            case ["digest value first"]:
                reference.PrependChild(Element("DigestValue"));
                break;
            case ["InclusiveNamespaces"]:
                var inclusive = document.CreateElement("ec", "InclusiveNamespaces", SignedXml.XmlDsigExcC14NTransformUrl);
                inclusive.SetAttribute("PrefixList", "unused");
                Element("CanonicalizationMethod").AppendChild(inclusive);
                break;
            default:
                Assert.Equal(AsSigned, change);
                break;
        }
    }

    /// <summary>A Response with nothing signed, for the caller to sign a part of.</summary>
    public static XmlDocument Response()
    {
        var response = SamlTestHelper.BuildSignedResponse(
            Acs, "https://sp.test", "user@example.com", email: "user@example.com", sign: false);
        var document = new XmlDocument { PreserveWhitespace = true };
        document.LoadXml(Encoding.UTF8.GetString(Convert.FromBase64String(response)));
        return document;
    }

    public static XmlElement Assertion(XmlDocument document) =>
        (XmlElement)document.GetElementsByTagName("Assertion", SamlConstants.Saml2Assertion)[0]!;

    public static SamlParseResult Parse(string response, RSA? decryptionKey = null) =>
        new SamlResponseParser(NullLogger<SamlResponseParser>.Instance).Parse(
            response,
            new SamlResponseValidationContext(
                Acs, "https://sp.test", null, [SamlTestHelper.TestCertificate], DecryptionKey: decryptionKey));

    public static string Encode(XmlDocument document) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(document.OuterXml));

    public static string Metadata(string change, Func<Transform>? canonicalization = null)
    {
        var document = new XmlDocument { PreserveWhitespace = true };
        document.LoadXml(SamlTestHelper.BuildIdpMetadata().Replace("<?xml version=\"1.0\"?>", "", StringComparison.Ordinal).Trim());
        document.DocumentElement!.SetAttribute("ID", "_metadata");
        Sign(document.DocumentElement, change, canonicalization);
        return document.OuterXml;
    }
}

public sealed class SamlSignedInfoShapeTests
{
    [Theory]
    [MemberData(nameof(Resigned.Changes), MemberType = typeof(Resigned))]
    public void AResponseSignature_WithMoreInSignedInfo_DoesNotVerify(string change) => Refused(change, response: true);

    [Theory]
    [MemberData(nameof(Resigned.Changes), MemberType = typeof(Resigned))]
    public void AnAssertionSignature_WithMoreInSignedInfo_DoesNotVerify(string change) => Refused(change, response: false);

    // Every element of a SignedInfo, and the order they stand in.
    [Theory]
    [InlineData("stray attribute on SignedInfo")]
    [InlineData("stray attribute on CanonicalizationMethod")]
    [InlineData("stray attribute on SignatureMethod")]
    [InlineData("stray attribute on Reference")]
    [InlineData("stray attribute on Transforms")]
    [InlineData("stray attribute on Transform")]
    [InlineData("stray attribute on DigestMethod")]
    [InlineData("stray attribute on DigestValue")]
    [InlineData("foreign element on DigestMethod")]
    [InlineData("foreign element on DigestValue")]
    [InlineData("digest value first")]
    public void ASignedInfoThatIsNotTheSchemas_DoesNotVerify(string change) => Refused(change, response: false);

    [Theory]
    [InlineData(Resigned.AsSigned)]
    [InlineData("InclusiveNamespaces")]
    public void ASignedInfoAsTheSchemaHasIt_Verifies(string change)
    {
        foreach (var response in new[] { true, false })
        {
            var document = Resigned.Response();
            Resigned.Sign(response ? document.DocumentElement! : Resigned.Assertion(document), change);

            var result = Resigned.Parse(Resigned.Encode(document));

            Assert.True(result.Success, result.Error);
        }
    }

    [Theory]
    [InlineData(Resigned.AsSigned, true)]
    [InlineData("foreign element", false)]
    [InlineData("nested chain", false)]
    [InlineData("stray attribute", false)]
    public void ADecryptedAssertionSignature_IsHeldToTheSameShape(string change, bool accepted)
    {
        using var certificate = SamlSpKey.Load(SamlSpKey.CreateCertificate("https://sp.test"));
        using var key = certificate.GetRSAPrivateKey()!;
        var document = Resigned.Response();
        Resigned.Sign(Resigned.Assertion(document), change);
        var encrypted = SamlTestHelper.EncryptAssertionInResponse(Resigned.Encode(document), certificate);

        var result = Resigned.Parse(encrypted, key);

        Assert.Equal(accepted, result.Success);
        if (!accepted) Assert.Equal(SamlResponseParser.SignatureFailure, result.Error);
    }

    [Theory]
    [MemberData(nameof(Resigned.Changes), MemberType = typeof(Resigned))]
    public void AMetadataSignature_WithMoreInSignedInfo_IsRefused(string change)
    {
        var metadata = Resigned.Metadata(change);

        var refused = Assert.Throws<InvalidOperationException>(() => SamlMetadataParser.Condense(metadata));

        Assert.Contains("SignedInfo", refused.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MetadataSignedAsTheSchemaHasIt_IsAccepted(bool prefixList)
    {
        var metadata = Resigned.Metadata(Resigned.AsSigned,
            () => new XmlDsigExcC14NTransform { InclusiveNamespacesPrefixList = prefixList ? "md" : null });

        Assert.Equal(prefixList, metadata.Contains("InclusiveNamespaces", StringComparison.Ordinal));
        Assert.Contains("https://idp.test/sso", SamlMetadataParser.Condense(metadata));
    }

    private static void Refused(string change, bool response)
    {
        var document = Resigned.Response();
        Resigned.Sign(response ? document.DocumentElement! : Resigned.Assertion(document), change);

        var result = Resigned.Parse(Resigned.Encode(document));

        Assert.False(result.Success);
        Assert.Equal(SamlResponseParser.SignatureFailure, result.Error);
    }
}

/// <summary>The same for the two logout messages, over the POST binding.</summary>
[Collection("Azurite")]
public sealed class SamlLogoutSignedInfoShapeTests(AzuriteFixture azurite) : IAsyncLifetime
{
    private readonly AuthagonalTestFactory _factory = new();
    private HttpClient _client = null!;
    private string _connectionId = null!;

    public async Task InitializeAsync()
    {
        _factory.AzuriteConnectionString = azurite.ConnectionString;
        _client = _factory.CreateClient(new() { AllowAutoRedirect = false });
        await _factory.SeedTestDataAsync();

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/saml/connections")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                connectionName = "Shape IdP",
                entityId = "https://sp.test/shape",
                metadataXml = SamlTestHelper.BuildIdpMetadata(sloUrl: "https://idp.test/slo"),
                allowedDomains = Array.Empty<string>(),
            }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _factory.GetAdminTokenAsync(_client));
        var created = await _client.SendAsync(request);
        created.EnsureSuccessStatusCode();
        _connectionId = JsonDocument.Parse(await created.Content.ReadAsStringAsync())
            .RootElement.GetProperty("connectionId").GetString()!;
    }

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Theory]
    [InlineData(Resigned.AsSigned, false)]
    [InlineData("foreign element", true)]
    [InlineData("nested chain", true)]
    [InlineData("stray attribute", true)]
    public async Task ALogoutRequestSignature_IsHeldToTheSameShape(string change, bool refused)
    {
        var (_, body) = await PostAsync("SAMLRequest", change,
            "<samlp:LogoutRequest xmlns:samlp=\"urn:oasis:names:tc:SAML:2.0:protocol\" ID=\"_out\" Version=\"2.0\">"
            + "<saml:Issuer xmlns:saml=\"urn:oasis:names:tc:SAML:2.0:assertion\">https://idp.test</saml:Issuer>"
            + "</samlp:LogoutRequest>");

        // One that verifies goes on to be refused for the Destination it does not state.
        Assert.Contains(refused ? "is not signed" : "Destination", body);
    }

    [Theory]
    [InlineData(Resigned.AsSigned, false)]
    [InlineData("foreign element", true)]
    [InlineData("nested chain", true)]
    [InlineData("stray attribute", true)]
    public async Task ALogoutResponseSignature_IsHeldToTheSameShape(string change, bool refused)
    {
        var (status, body) = await PostAsync("SAMLResponse", change,
            "<samlp:LogoutResponse xmlns:samlp=\"urn:oasis:names:tc:SAML:2.0:protocol\" ID=\"_back\" Version=\"2.0\">"
            + "<saml:Issuer xmlns:saml=\"urn:oasis:names:tc:SAML:2.0:assertion\">https://idp.test</saml:Issuer>"
            + "<samlp:Status><samlp:StatusCode Value=\"urn:oasis:names:tc:SAML:2.0:status:Responder\"/></samlp:Status>"
            + "</samlp:LogoutResponse>");

        // One that verifies has its status read; one that does not is sent on with nothing read from it.
        Assert.Equal(refused ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest, status);
        if (!refused) Assert.Contains("saml_logout_failed", body);
    }

    private async Task<(HttpStatusCode, string)> PostAsync(string field, string change, string xml)
    {
        var document = new XmlDocument { PreserveWhitespace = true };
        document.LoadXml(xml);
        Resigned.Sign(document.DocumentElement!, change);

        var response = await _client.PostAsync($"/saml/{_connectionId}/slo", new FormUrlEncodedContent(
            new Dictionary<string, string> { [field] = Resigned.Encode(document) }));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
