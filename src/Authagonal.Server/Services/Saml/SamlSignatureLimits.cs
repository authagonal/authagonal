using System.Security.Cryptography.Xml;
using System.Xml;

namespace Authagonal.Server.Services.Saml;

/// <summary>
/// What a signature from outside may ask to have verified, read from its elements before the XML signature library
/// loads it: loading already costs time that grows with the number of references, and verifying costs time that
/// grows with the number of transforms and with what the SignedInfo holds.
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

    // A SignedInfo as the XML Signature schema (https://www.w3.org/TR/xmldsig-core1/) and exclusive
    // canonicalization's InclusiveNamespaces have it: for each element, the attributes it may carry and the elements
    // it may hold, in their order, with how many of each. The schema also lets a method or transform element hold
    // elements of other vocabularies, which no SAML signature uses and which are not accepted here.
    private static readonly Part InclusiveNamespaces =
        new("InclusiveNamespaces", SignedXml.XmlDsigExcC14NTransformUrl, ["PrefixList"]);

    private static readonly Part Transform = Dsig("Transform", ["Algorithm"], (InclusiveNamespaces, 1));

    private static readonly Part Reference = Dsig("Reference", ["Id", "URI", "Type"],
        (Dsig("Transforms", [], (Transform, MaxTransforms)), 1),
        (Dsig("DigestMethod", ["Algorithm"]), 1),
        (Dsig("DigestValue", []), 1));

    private static readonly Part SignedInfo = Dsig("SignedInfo", ["Id"],
        (Dsig("CanonicalizationMethod", ["Algorithm"], (InclusiveNamespaces, 1)), 1),
        (Dsig("SignatureMethod", ["Algorithm"]), 1),
        (Reference, 1));

    /// <summary>
    /// Why <paramref name="signature"/> is not to be loaded, or null when it may be: it has exactly one reference,
    /// since each one digests its target again, that reference declares no more than
    /// <see cref="MaxTransforms"/> transforms, each an allowed one, and its SignedInfo holds nothing the schema does
    /// not put there.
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

        // An element that is missing is left to the library, which loads no signature without it.
        var infos = Children(signature, "SignedInfo").ToList();
        return infos.Count == 1
            ? Misplaced(infos[0], SignedInfo)
            : $"must have exactly one SignedInfo; it has {infos.Count}";
    }

    // The names of what is refused come from the sender, so the reason names only the element they were found on.
    private static string? Misplaced(XmlElement element, Part part)
    {
        foreach (XmlAttribute attribute in element.Attributes)
        {
            if (attribute.NamespaceURI == XmlnsNamespace) continue;
            if (attribute.NamespaceURI.Length != 0 || !part.Attributes.Contains(attribute.LocalName))
                return $"carries an attribute on {part.Name} in its SignedInfo that does not belong there";
        }

        var (next, taken) = (0, 0);
        foreach (var child in element.ChildNodes.OfType<XmlElement>())
        {
            while (next < part.Content.Length
                   && (taken == part.Content[next].Max || !part.Content[next].Part.Is(child)))
            {
                (next, taken) = (next + 1, 0);
            }

            if (next == part.Content.Length)
                return $"holds an element in {part.Name} in its SignedInfo that does not belong there";

            taken++;
            if (Misplaced(child, part.Content[next].Part) is { } refusal) return refusal;
        }

        return null;
    }

    private const string XmlnsNamespace = "http://www.w3.org/2000/xmlns/";

    private static Part Dsig(string name, string[] attributes, params (Part Part, int Max)[] content) =>
        new(name, SignedXml.XmlDsigNamespaceUrl, attributes, content);

    private sealed record Part(
        string Name, string Namespace, string[] Attributes, params (Part Part, int Max)[] Content)
    {
        public bool Is(XmlElement element) => element.LocalName == Name && element.NamespaceURI == Namespace;
    }

    private static IEnumerable<XmlElement> Children(XmlElement parent, string name) =>
        parent.ChildNodes.OfType<XmlElement>()
            .Where(e => e.LocalName == name && e.NamespaceURI == SignedXml.XmlDsigNamespaceUrl);
}
