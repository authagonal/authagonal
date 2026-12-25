using System.Xml;
using System.Xml.XPath;

namespace Authagonal.Server.Services.Saml;

/// <summary>
/// The shape every XML document from outside has to fit before it is loaded into a DOM, checked by a
/// forward-only read that holds no tree.
/// </summary>
internal static class SamlXmlLimits
{
    /// <summary>
    /// Deepest element accepted, counting the root as 1. SAML messages and metadata stay around ten levels
    /// deep, an encrypted or signed one included; 64 is also the default System.Security.Cryptography.Xml
    /// applies to its own input in current servicing releases.
    /// </summary>
    public const int MaxDepth = 64;

    /// <summary>
    /// Largest document accepted, in characters. This is the cap already put on fetched metadata, the
    /// largest thing SAML sends. Individual endpoints apply tighter caps of their own.
    /// </summary>
    public const int MaxLength = 1024 * 1024;

    /// <summary>Throws unless <paramref name="xml"/> is a well-formed, DTD-free document within the limits.</summary>
    /// <exception cref="SamlXmlLimitException">The document is too large or too deeply nested.</exception>
    /// <exception cref="XmlException">The document is not well-formed or declares a DTD.</exception>
    public static void Require(string xml)
    {
        RequireLength(xml);
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
        });
        RequireDepth(reader, depthAbove: 0);
    }

    /// <summary>
    /// The same check for markup about to be parsed in place as the content of <paramref name="parent"/>,
    /// as a decrypted element is: it may use namespaces declared above it, and its depth adds to the
    /// parent's.
    /// </summary>
    public static void RequireFragment(string xml, XmlElement parent)
    {
        RequireLength(xml);

        var names = new NameTable();
        var namespaces = new XmlNamespaceManager(names);
        foreach (var (prefix, uri) in parent.CreateNavigator()!.GetNamespacesInScope(XmlNamespaceScope.ExcludeXml))
            namespaces.AddNamespace(prefix, uri);

        var depthAbove = 0;
        for (XmlNode? node = parent; node is XmlElement; node = node.ParentNode)
            depthAbove++;

        // XmlTextReader with an element context is how InnerXml itself reads a fragment.
        using var reader = new XmlTextReader(xml, XmlNodeType.Element,
            new XmlParserContext(names, namespaces, null, XmlSpace.None))
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        };
        RequireDepth(reader, depthAbove);
    }

    private static void RequireLength(string xml)
    {
        if (xml.Length > MaxLength)
            throw new SamlXmlLimitException($"XML document exceeds {MaxLength} characters.");
    }

    private static void RequireDepth(XmlReader reader, int depthAbove)
    {
        while (reader.Read())
        {
            // Depth is zero-based: an element with nothing above it is at reader.Depth 0, level 1.
            if (reader.NodeType == XmlNodeType.Element && depthAbove + reader.Depth >= MaxDepth)
                throw new SamlXmlLimitException($"XML elements are nested more than {MaxDepth} deep.");
        }
    }
}

/// <summary>
/// A document outside <see cref="SamlXmlLimits"/>. An <see cref="XmlException"/>, so it is answered as
/// any other unreadable XML is.
/// </summary>
internal sealed class SamlXmlLimitException(string message) : XmlException(message);
