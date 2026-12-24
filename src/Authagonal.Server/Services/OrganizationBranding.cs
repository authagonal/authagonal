using System.Text.Json;
using System.Text.Json.Nodes;
using Authagonal.Core.Models;
using Microsoft.Extensions.Logging;

namespace Authagonal.Server.Services;

/// <summary>
/// Merges an <see cref="Organization.BrandingJson"/>, or a client's <see cref="BrandingSet"/>, over the
/// branding beneath it, field by field.
/// </summary>
/// <remarks>
/// The contract is <see cref="Organization.BrandingJson"/>'s own: null means inherit everything, and a
/// host that renders it merges field by field, so an organisation that sets only a logo keeps the
/// tenant's colours. A login page's branding is the tenant's, then the set of the client that sent the
/// person there, then the organisation's.
/// <para>
/// It works on JSON rather than a typed model because the branding a host hands the login page is not
/// a shape this library owns. The standalone server's is an operator's <c>branding.json</c>, whose keys
/// the SPA reads and the library does not model; a typed model would drop them on the way through.
/// </para>
/// </remarks>
public static class OrganizationBranding
{
    internal enum Kind
    {
        String,
        Boolean,
        /// <summary>A string, or an object whose values are all strings (language code to text).</summary>
        Localized,
        /// <summary>An array of <c>{ code: string, label: string }</c>.</summary>
        Languages,
    }

    /// <summary>
    /// What a branding set may set, by the name the login app reads it under, with the kind each takes: every
    /// field of <c>BrandingConfig</c> in <c>login-app/src/branding.ts</c>, <c>showRegistration</c> among them,
    /// and no email colour, because emails keep the tenant's branding. The admin API and configuration check a
    /// set against this list, and a merge of a set reads it, so a set that is accepted is one a page shows.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, (string Name, Kind Kind)> BrandingSetKeys = Build(
        ("appName", Kind.String),
        ("logoUrl", Kind.String),
        ("primaryColor", Kind.String),
        ("supportEmail", Kind.String),
        ("showForgotPassword", Kind.Boolean),
        ("showRegistration", Kind.Boolean),
        ("customCssUrl", Kind.String),
        ("welcomeTitle", Kind.Localized),
        ("welcomeSubtitle", Kind.Localized),
        ("languages", Kind.Languages),
        ("poweredBy", Kind.Boolean),
        ("darkMode", Kind.String),
        ("lightBg", Kind.String),
        ("lightCardBg", Kind.String),
        ("darkBg", Kind.String),
        ("darkCardBg", Kind.String),
        ("darkPrimaryColor", Kind.String),
        ("lightLogoBg", Kind.String),
        ("darkLogoBg", Kind.String));

    /// <summary>
    /// What an organisation may set: the fields of <see cref="BrandingSetKeys"/>, plus the five email-surface
    /// colours a multi-tenant host also keeps, and less <c>showRegistration</c>. The tenant's own policy decides
    /// whether the login page advertises registration, and an organisation is not the authority for that
    /// decision. <c>showForgotPassword</c> is not policy and an organisation may set it.
    /// </summary>
    private static readonly Dictionary<string, (string Name, Kind Kind)> AllowedKeys = Build(
    [
        .. BrandingSetKeys.Values.Where(k => k.Name != "showRegistration"),
        ("emailBg", Kind.String),
        ("emailHeaderColor", Kind.String),
        ("emailCardBg", Kind.String),
        ("emailFooterColor", Kind.String),
        ("emailLogoBg", Kind.String),
    ]);

    private static Dictionary<string, (string Name, Kind Kind)> Build(params (string Name, Kind Kind)[] keys) =>
        keys.ToDictionary(k => k.Name, k => k, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns a new object holding <paramref name="tenantBranding"/>, or the tenant's with a client's set
    /// already merged over it, with the organisation's branding merged over that. The input is never changed.
    /// </summary>
    /// <remarks>
    /// A key that is present and not null overrides; one that is absent or null inherits and does not
    /// clear. A key that is not an allowed one is ignored, because the organisation record is shared
    /// with hosts whose branding model is not this one. Names are matched without regard to case and
    /// written under their canonical name. A value of the wrong kind keeps the value beneath it for that
    /// key and nothing else. <c>languages</c> replaces the list beneath it.
    /// <para>
    /// Every failure degrades to the branding beneath rather than to an exception: malformed JSON, a
    /// document that is not an object, and an unusable value are operator mistakes on a record nobody
    /// validated at write time, and a login page that renders unstyled is recoverable where one that
    /// fails is not.
    /// </para>
    /// </remarks>
    public static JsonObject Merge(JsonObject tenantBranding, Organization organization, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(tenantBranding);
        ArgumentNullException.ThrowIfNull(organization);

        return Merge(tenantBranding, organization.BrandingJson, AllowedKeys, "Organization", organization.Id, logger);
    }

    /// <summary>
    /// The same merge for a client's branding set, whose fields are <see cref="BrandingSetKeys"/>. What a set
    /// holds is checked when it is written, but a set written around the API is read as forgivingly as an
    /// organisation's branding.
    /// </summary>
    internal static JsonObject Merge(JsonObject tenantBranding, BrandingSet set, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(tenantBranding);
        ArgumentNullException.ThrowIfNull(set);

        return Merge(tenantBranding, set.BrandingJson, BrandingSetKeys, "Branding set", set.Name, logger);
    }

    /// <param name="beneath">The branding merged over.</param>
    /// <param name="brandingJson">The layer's own document.</param>
    /// <param name="keys">What the layer may set.</param>
    /// <param name="layer">What kind of record the document belongs to, for the log.</param>
    /// <param name="id">Which record, for the log.</param>
    /// <param name="logger">Told of every value that could not be used.</param>
    private static JsonObject Merge(
        JsonObject beneath, string? brandingJson, IReadOnlyDictionary<string, (string Name, Kind Kind)> keys,
        string layer, string id, ILogger logger)
    {
        var merged = (JsonObject)beneath.DeepClone();
        if (string.IsNullOrWhiteSpace(brandingJson))
            return merged;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(brandingJson);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex,
                "{Layer} {Id} has malformed branding JSON; rendering the branding beneath it", layer, id);
            return merged;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                logger.LogWarning(
                    "{Layer} {Id} has branding that is not a JSON object ({Kind}); rendering the branding beneath it",
                    layer, id, document.RootElement.ValueKind);
                return merged;
            }

            foreach (var field in document.RootElement.EnumerateObject())
            {
                try
                {
                    if (MergeField(merged, field, keys)) continue;

                    logger.LogWarning(
                        "{Layer} {Id} has an unusable branding value for {Field}; keeping the one beneath it",
                        layer, id, field.Name);
                }
                catch (InvalidOperationException)
                {
                    // A key or string value holding a lone surrogate escape parses but cannot be decoded;
                    // that field fails alone and the value beneath it stays. The name is not logged, being
                    // the thing that may be undecodable.
                    logger.LogWarning(
                        "{Layer} {Id} has an undecodable branding key or value; keeping the one beneath it", layer, id);
                }
            }

            return merged;
        }
    }

    /// <summary>False when the field is one the layer may set and its value is of another kind.</summary>
    private static bool MergeField(
        JsonObject merged, JsonProperty field, IReadOnlyDictionary<string, (string Name, Kind Kind)> keys)
    {
        if (field.Value.ValueKind == JsonValueKind.Null) return true;
        if (!keys.TryGetValue(field.Name, out var key)) return true;
        if (ToNode(field.Value, key.Kind) is not { } value) return false;

        // The document beneath may carry the key under another casing; leaving it would
        // leave two keys the SPA would read as one.
        foreach (var existing in merged.Select(p => p.Key)
                     .Where(k => !string.Equals(k, key.Name, StringComparison.Ordinal)
                                 && string.Equals(k, key.Name, StringComparison.OrdinalIgnoreCase))
                     .ToList())
            merged.Remove(existing);

        merged[key.Name] = value;
        return true;
    }

    /// <summary>The element as a node of the kind the key takes, or null when it is another kind.</summary>
    internal static JsonNode? ToNode(JsonElement element, Kind kind)
    {
        switch (kind)
        {
            case Kind.String:
                return element.ValueKind == JsonValueKind.String ? JsonValue.Create(element.GetString()) : null;

            case Kind.Boolean:
                return element.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? JsonValue.Create(element.GetBoolean())
                    : null;

            case Kind.Localized:
                if (element.ValueKind == JsonValueKind.String)
                    return JsonValue.Create(element.GetString());
                if (element.ValueKind != JsonValueKind.Object) return null;

                var localized = new JsonObject();
                foreach (var entry in element.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.String) return null;
                    localized[entry.Name] = JsonValue.Create(entry.Value.GetString());
                }

                return localized;

            case Kind.Languages:
                if (element.ValueKind != JsonValueKind.Array) return null;

                var languages = new JsonArray();
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object
                        || !TryGetString(item, "code", out var code)
                        || !TryGetString(item, "label", out var label))
                        return null;

                    languages.Add((JsonNode)new JsonObject { ["code"] = code, ["label"] = label });
                }

                return languages;

            default:
                return null;
        }
    }

    /// <summary>A string property read without regard to case; false when absent or not a string.</summary>
    private static bool TryGetString(JsonElement obj, string name, out string value)
    {
        value = "";
        foreach (var property in obj.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind != JsonValueKind.String) return false;

            value = property.Value.GetString()!;
            return true;
        }

        return false;
    }
}
