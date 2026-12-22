using System.Text.Json;
using Authagonal.Core.Models;

namespace Authagonal.Server.Services;

/// <summary>
/// What a branding set's name and document have to be, asked by the admin API and by configuration alike,
/// so that neither can store what the other refuses.
/// </summary>
internal static class BrandingSetRules
{
    /// <summary>
    /// The longest a document may be as stored, in UTF-16 characters. The Azure provider keeps it in one
    /// string property, which holds 32K of them, so this fits every provider.
    /// </summary>
    public const int MaxBrandingLength = 32_000;

    /// <summary>
    /// The most objects and arrays a document may hold one inside another, itself included. An answer is
    /// written to a depth of 64, and the list puts three levels around each document.
    /// </summary>
    public const int MaxBrandingDepth = 61;

    /// <summary>Why the name is refused, or null when it is acceptable.</summary>
    public static string? RejectName(string? name) =>
        BrandingSet.IsValidName(name)
            ? null
            : $"name must be 1 to {BrandingSet.MaxNameLength} ASCII letters, digits, '-', '_' or '.', starting with a letter or digit";

    /// <summary>Why the document is refused, or null when it is acceptable.</summary>
    /// <remarks>
    /// Keys are matched and values read exactly as the merge does it (<see cref="OrganizationBranding"/>):
    /// without regard to case, null inheriting, and a key outside the list kept and ignored.
    /// </remarks>
    public static string? RejectBranding(JsonElement branding)
    {
        if (branding.ValueKind != JsonValueKind.Object)
            return "branding must be a JSON object";

        try
        {
            // The raw text is what is stored.
            if (branding.GetRawText().Length > MaxBrandingLength)
                return $"branding must be at most {MaxBrandingLength} characters of JSON";

            // All of it is written back in an answer, the keys and values nothing here reads included.
            if (!DecodeAll(branding, MaxBrandingDepth))
                return $"branding must be nested at most {MaxBrandingDepth} levels deep";

            foreach (var field in branding.EnumerateObject())
            {
                if (field.Value.ValueKind == JsonValueKind.Null) continue;
                if (!OrganizationBranding.BrandingSetKeys.TryGetValue(field.Name, out var key)) continue;
                if (OrganizationBranding.ToNode(field.Value, key.Kind) is null)
                    return $"branding.{key.Name} must be {Describe(key.Kind)}";
            }
        }
        catch (InvalidOperationException)
        {
            // A lone surrogate escape, or bytes that are not UTF-8, parse and cannot be decoded.
            return "branding holds a key or value that is not valid text";
        }

        return null;
    }

    /// <summary>
    /// Reads every key and string: one that is not valid text throws. False when an object or array lies
    /// more than <paramref name="levels"/> deep.
    /// </summary>
    private static bool DecodeAll(JsonElement element, int levels)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (levels == 0) return false;
                foreach (var property in element.EnumerateObject())
                {
                    _ = property.Name;
                    if (!DecodeAll(property.Value, levels - 1)) return false;
                }
                break;
            case JsonValueKind.Array:
                if (levels == 0) return false;
                foreach (var item in element.EnumerateArray())
                    if (!DecodeAll(item, levels - 1)) return false;
                break;
            case JsonValueKind.String:
                _ = element.GetString();
                break;
        }

        return true;
    }

    private static string Describe(OrganizationBranding.Kind kind) => kind switch
    {
        OrganizationBranding.Kind.Boolean => "true or false",
        OrganizationBranding.Kind.Localized => "a string, or an object of language code to string",
        OrganizationBranding.Kind.Languages => "an array of objects with a string 'code' and a string 'label'",
        _ => "a string",
    };
}
