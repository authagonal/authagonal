using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Xml;
using Authagonal.Server.Services.Saml;
using Authagonal.Tests.Infrastructure;

namespace Authagonal.Tests;

/// <summary>
/// The work a metadata signature can ask for is bounded before it is verified: one reference, and only the
/// transforms a signature on a response may declare.
/// </summary>
public sealed class SamlMetadataSignatureLimitTests
{
    [Fact]
    public void MetadataSignedAsIdentityProvidersSignIt_IsAccepted()
    {
        var condensed = SamlMetadataParser.Condense(Signed(references: 1, extraTransforms: 0));

        Assert.Contains("https://idp.test/sso", condensed);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(99)]
    public void ASignatureWithMoreThanOneReference_IsRefused(int references)
    {
        var metadata = Signed(references, extraTransforms: 0);

        var refused = Assert.Throws<InvalidOperationException>(() => SamlMetadataParser.Condense(metadata));

        Assert.Contains("reference", refused.Message);
    }

    // Base64 is one the signature library applies and verifies: it digests the text and none of the markup.
    [Fact]
    public void ASignatureWithATransformAResponseMayNotDeclare_IsRefused()
    {
        var metadata = Signed(references: 1, extraTransforms: 0, last: () => new XmlDsigBase64Transform());

        var refused = Assert.Throws<InvalidOperationException>(() => SamlMetadataParser.Condense(metadata));

        Assert.Contains("transform", refused.Message);
    }

    // Two transforms are what a signature declares: enveloped-signature and one canonicalization.
    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    public void ASignatureWithALongerTransformChain_IsRefused(int extraTransforms)
    {
        var metadata = Signed(references: 1, extraTransforms);

        var refused = Assert.Throws<InvalidOperationException>(() => SamlMetadataParser.Condense(metadata));

        Assert.Contains("transforms", refused.Message);
    }

    private sealed class IdSignedXml(XmlDocument document) : SignedXml(document)
    {
        public override XmlElement? GetIdElement(XmlDocument? document, string idValue) =>
            document?.DocumentElement is { } root && root.GetAttribute("ID") == idValue ? root : null;
    }

    /// <param name="references">How many times the whole document is referenced.</param>
    /// <param name="extraTransforms">Canonicalizations added to each chain.</param>
    /// <param name="last">What each chain ends with in place of the canonicalization.</param>
    private static string Signed(int references, int extraTransforms, Func<Transform>? last = null)
    {
        var certificate = Convert.ToBase64String(SamlTestHelper.TestCertificate.Export(X509ContentType.Cert));
        var document = new XmlDocument { PreserveWhitespace = true };
        document.LoadXml(
            $"""
             <EntityDescriptor xmlns="urn:oasis:names:tc:SAML:2.0:metadata" ID="_metadata" entityID="https://idp.test">
               <IDPSSODescriptor protocolSupportEnumeration="urn:oasis:names:tc:SAML:2.0:protocol">
                 <KeyDescriptor use="signing">
                   <KeyInfo xmlns="http://www.w3.org/2000/09/xmldsig#">
                     <X509Data><X509Certificate>{certificate}</X509Certificate></X509Data>
                   </KeyInfo>
                 </KeyDescriptor>
                 <SingleSignOnService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-Redirect" Location="https://idp.test/sso"/>
               </IDPSSODescriptor>
             </EntityDescriptor>
             """);

        var signed = new IdSignedXml(document) { SigningKey = SamlTestHelper.TestKey };
        signed.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
        for (var i = 0; i < references; i++)
        {
            var reference = new Reference("#_metadata");
            reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
            reference.AddTransform(last?.Invoke() ?? new XmlDsigExcC14NTransform());
            for (var j = 0; j < extraTransforms; j++)
                reference.AddTransform(new XmlDsigExcC14NTransform());
            signed.AddReference(reference);
        }

        var keyInfo = new KeyInfo();
        keyInfo.AddClause(new KeyInfoX509Data(SamlTestHelper.TestCertificate));
        signed.KeyInfo = keyInfo;
        signed.ComputeSignature();
        document.DocumentElement!.AppendChild(document.ImportNode(signed.GetXml(), deep: true));
        return document.OuterXml;
    }
}
