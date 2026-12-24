namespace Authagonal.Core.Models;

/// <summary>
/// A named set of login-page branding that any number of clients may name through
/// <see cref="OAuthClient.BrandingSet"/>.
/// </summary>
public sealed class BrandingSet
{
    /// <summary>The longest a name may be.</summary>
    public const int MaxNameLength = 64;

    /// <summary>The set's key, compared exactly: <c>Reader</c> and <c>reader</c> are two sets.</summary>
    public required string Name { get; set; }

    /// <summary>The branding, as a JSON object in the shape of the login app's <c>branding.json</c>.</summary>
    public string BrandingJson { get; set; } = "{}";

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// Whether this can name a set: 1 to <see cref="MaxNameLength"/> ASCII letters, digits, <c>-</c>,
    /// <c>_</c> and <c>.</c>, starting with a letter or digit.
    /// </summary>
    /// <remarks>
    /// The stores ask it before reading by key, because a name outside the rule can hold characters a
    /// backend rejects as a key, and that would be an error where the answer is simply "no such set".
    /// </remarks>
    public static bool IsValidName(string? name)
    {
        if (name is null || name.Length is 0 or > MaxNameLength || !char.IsAsciiLetterOrDigit(name[0]))
            return false;

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
                return false;
        }

        return true;
    }
}
