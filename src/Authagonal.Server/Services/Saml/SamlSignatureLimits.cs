using System.Security.Cryptography.Xml;
using System.Xml;

namespace Authagonal.Server.Services.Saml;

/// <summary>
/// What a signature from outside may ask to have verified, read from its elements before the XML signature library
/// loads it: loading already costs time that grows with the number of references, and verifying costs time that
/// grows with the number of transforms.
/// </summary>
internal static class SamlSignatureLimits
{
    /// <summary>The enveloped-signature transform and one canonicalization.</summary>
    public const int MaxTransforms = 2;

    /// <summary>
    /// The only transforms a signature reference may declare. Anything else changes what gets digested
    /// (or, for XSLT, executes during verification), which defeats the reference-URI check.
    /// </summary>
    private static readonly HashSet<string> AllowedTransforms = new(StringComparer.Ordinal)
    {
        SignedXml.XmlDsigEnvelopedSignatureTransformUrl,
        SignedXml.XmlDsigC14NTransformUrl,
        SignedXml.XmlDsigC14NWithCommentsTransformUrl,
        SignedXml.XmlDsigExcC14NTransformUrl,
        SignedXml.XmlDsigExcC14NWithCommentsTransformUrl,
    };

    /// <summary>
    /// Why <paramref name="signature"/> is not to be loaded, or null when it may be: it has exactly one reference,
    /// since each one digests its target again, and that reference declares no more than
    /// <see cref="MaxTransforms"/> transforms, each an allowed one.
    /// </summary>
    public static string? Refusal(XmlElement signature)
    {
        var references = Children(signature, "SignedInfo").SelectMany(info => Children(info, "Reference")).ToList();
        if (references.Count != 1)
            return $"must have exactly one reference; it has {references.Count}";

        var transforms = Children(references[0], "Transforms").SelectMany(list => Children(list, "Transform")).ToList();
        if (transforms.Count > MaxTransforms)
            return $"declares {transforms.Count} transforms; at most {MaxTransforms} are accepted";

        foreach (var algorithm in transforms.Select(transform => transform.GetAttribute("Algorithm")))
        {
            if (!AllowedTransforms.Contains(algorithm))
                return $"declares a transform that is not allowed: {algorithm}";
        }

        return null;
    }

    private static IEnumerable<XmlElement> Children(XmlElement parent, string name) =>
        parent.ChildNodes.OfType<XmlElement>()
            .Where(e => e.LocalName == name && e.NamespaceURI == SignedXml.XmlDsigNamespaceUrl);
}
