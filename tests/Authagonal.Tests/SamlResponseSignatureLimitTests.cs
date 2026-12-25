using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using Authagonal.Server.Services.Saml;
using Authagonal.Tests.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Authagonal.Tests;

/// <summary>
/// What a signature on a message may ask to have verified is bounded before it is loaded: one signature on an
/// element, one reference, and no more than the two transforms a provider declares.
/// </summary>
public sealed class SamlResponseSignatureLimitTests
{
    private const string Acs = "https://sp.test/saml/c1/acs";
    private const string Sp = "https://sp.test";

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AResponseSignedAsProvidersSignIt_IsAccepted(bool assertion, bool response)
    {
        var document = Unsigned();
        if (assertion) Sign(document, Assertion(document));
        if (response) Sign(document, document.DocumentElement!);

        var result = Parse(document, out _);

        Assert.True(result.Success, result.Error);
    }

    [Fact]
    public void ASignatureWithMoreThanTheTwoTransforms_IsRefused()
    {
        var document = Unsigned();
        Sign(document, Assertion(document), extraTransforms: 1);

        var result = Parse(document, out var log);

        Assert.False(result.Success);
        Assert.Contains(log, line => line.StartsWith("Signature not loaded: it declares 3 transforms", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(99)]
    public void ASignatureWithMoreThanOneReference_IsNotLoaded(int references)
    {
        var document = Unsigned();
        Sign(document, Assertion(document), references);

        var result = Parse(document, out var log);

        Assert.False(result.Success);
        Assert.Contains(log, line =>
            line.StartsWith($"Signature not loaded: it must have exactly one reference; it has {references}", StringComparison.Ordinal));
    }

    [Fact]
    public void AnElementWithASecondSignature_IsRefused()
    {
        var document = Unsigned();
        var assertion = Assertion(document);
        var second = document.CreateElement("ds", "Signature", SignedXml.XmlDsigNamespaceUrl);
        assertion.AppendChild(second);
        Sign(document, assertion);
        // The one that verifies goes first, which is the one that is read.
        assertion.InsertBefore(assertion.LastChild!, second);

        var result = Parse(document, out var log);

        Assert.False(result.Success);
        Assert.Contains(log, line => line.StartsWith("Element carries more than one signature", StringComparison.Ordinal));
    }

    private static XmlDocument Unsigned()
    {
        var response = SamlTestHelper.BuildSignedResponse(
            Acs, Sp, "user@example.com", email: "user@example.com", sign: false);
        var document = new XmlDocument { PreserveWhitespace = true };
        document.LoadXml(Encoding.UTF8.GetString(Convert.FromBase64String(response)));
        return document;
    }

    private static XmlElement Assertion(XmlDocument document) =>
        (XmlElement)document.GetElementsByTagName("Assertion", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!;

    private sealed class IdSignedXml(XmlDocument document) : SignedXml(document)
    {
        public override XmlElement? GetIdElement(XmlDocument? document, string idValue) =>
            document?.SelectSingleNode($"//*[@ID='{idValue}']") as XmlElement;
    }

    private static void Sign(XmlDocument document, XmlElement element, int references = 1, int extraTransforms = 0)
    {
        var signed = new IdSignedXml(document) { SigningKey = SamlTestHelper.TestKey };
        signed.SignedInfo!.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;
        for (var i = 0; i < references; i++)
        {
            var reference = new Reference("#" + element.GetAttribute("ID")) { DigestMethod = SignedXml.XmlDsigSHA256Url };
            reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
            for (var j = 0; j <= extraTransforms; j++)
                reference.AddTransform(new XmlDsigExcC14NTransform());
            signed.AddReference(reference);
        }
        signed.ComputeSignature();
        element.AppendChild(document.ImportNode(signed.GetXml(), deep: true));
    }

    private static SamlParseResult Parse(XmlDocument document, out List<string> log)
    {
        var logger = new Lines();
        log = logger.Written;
        return new SamlResponseParser(logger).Parse(
            Convert.ToBase64String(Encoding.UTF8.GetBytes(document.OuterXml)),
            new SamlResponseValidationContext(Acs, Sp, null, [SamlTestHelper.TestCertificate]));
    }

    private sealed class Lines : ILogger<SamlResponseParser>
    {
        public List<string> Written { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Written.Add(formatter(state, exception));
    }
}
