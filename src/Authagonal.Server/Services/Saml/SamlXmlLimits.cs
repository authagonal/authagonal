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
    /// deep, an encrypted or signed one included.
    /// </summary>
    public const int MaxDepth = 32;

    /// <summary>
    /// Largest document accepted, in characters. This is the cap already put on fetched metadata, the
    /// largest thing SAML sends. Individual endpoints apply tighter caps of their own.
    /// </summary>
    public const int MaxLength = 1024 * 1024;

    /// <summary>
    /// Most comments, CDATA sections and processing instructions accepted, counted together. The text around each
    /// stays a separate node in a DOM, and verifying a signature over many adjacent nodes takes time that grows
    /// much faster than their number. A SAML message has none.
    /// </summary>
    public const int MaxCommentsAndSections = 256;

    /// <summary>
    /// Most distinct namespace declarations accepted, a declaration repeated with the same prefix and name
    /// counting once: canonicalization takes time that grows with the namespaces in scope on each element.
    /// </summary>
    public const int MaxNamespaces = 64;

    /// <summary>
    /// Most attributes accepted on one element, namespace declarations included. SAML messages and metadata carry
    /// a few dozen at the very most.
    /// </summary>
    public const int MaxAttributes = 256;

    /// <summary>
    /// Longest attribute value accepted, in characters. Canonicalization escapes a value in time that grows with
    /// the square of the number of characters it escapes.
    /// </summary>
    public const int MaxAttributeLength = 8 * 1024;

    /// <summary>Throws unless <paramref name="xml"/> is a well-formed, DTD-free document within the limits.</summary>
    /// <exception cref="SamlXmlLimitException">The document is outside one of the limits.</exception>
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
        RequireShape(reader, depthAbove: 0);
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
        RequireShape(reader, depthAbove);
    }

    private static void RequireLength(string xml)
    {
        if (xml.Length > MaxLength)
            throw new SamlXmlLimitException($"XML document exceeds {MaxLength} characters.");
    }

    private static void RequireShape(XmlReader reader, int depthAbove)
    {
        var commentsAndSections = 0;
        var namespaces = new HashSet<(string Prefix, string Name)>();
        while (reader.Read())
        {
            if (reader.NodeType is XmlNodeType.Comment or XmlNodeType.CDATA or XmlNodeType.ProcessingInstruction
                && ++commentsAndSections > MaxCommentsAndSections)
            {
                throw new SamlXmlLimitException(
                    $"XML has more than {MaxCommentsAndSections} comments, CDATA sections and processing instructions.");
            }

            if (reader.NodeType != XmlNodeType.Element) continue;

            // Depth is zero-based: an element with nothing above it is at reader.Depth 0, level 1.
            if (depthAbove + reader.Depth >= MaxDepth)
                throw new SamlXmlLimitException($"XML elements are nested more than {MaxDepth} deep.");

            if (reader.AttributeCount > MaxAttributes)
                throw new SamlXmlLimitException($"An XML element has more than {MaxAttributes} attributes.");

            while (reader.MoveToNextAttribute())
            {
                if (reader.Value.Length > MaxAttributeLength)
                    throw new SamlXmlLimitException($"An XML attribute is longer than {MaxAttributeLength} characters.");

                if ((reader.Prefix == "xmlns" || reader.Name == "xmlns")
                    && namespaces.Add((reader.LocalName, reader.Value)) && namespaces.Count > MaxNamespaces)
                {
                    throw new SamlXmlLimitException($"XML declares more than {MaxNamespaces} namespaces.");
                }
            }
        }
    }
}

/// <summary>
/// A document outside <see cref="SamlXmlLimits"/>. An <see cref="XmlException"/>, so it is answered as
/// any other unreadable XML is.
/// </summary>
internal sealed class SamlXmlLimitException(string message) : XmlException(message);
