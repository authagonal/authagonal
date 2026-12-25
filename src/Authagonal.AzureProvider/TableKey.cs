using System.Globalization;
using System.Text;

namespace Authagonal.AzureProvider;

/// <summary>
/// Turns a value taken from a user record into one Table Storage accepts as (part of) a PartitionKey or
/// RowKey. Writing, reading, searching and deleting an index row all go through here.
/// </summary>
/// <remarks>
/// The service refuses <c>/ \ # ?</c> and the control characters U+0000-U+001F and U+007F-U+009F in a key.
/// A value holding none of them is returned unchanged, so it keys exactly as it always has. Each refused
/// character is otherwise written as U+241B followed by its four hex digits. U+241B itself is written the
/// same way, so two different values never share a key.
/// </remarks>
internal static class TableKey
{
    private const char Escape = '␛';

    private static bool IsRefused(char c)
        => c is '/' or '\\' or '#' or '?' || char.IsControl(c);

    private static bool NeedsEscape(char c) => c == Escape || IsRefused(c);

    /// <summary>
    /// False for a value no row can be keyed by as it stands, so a point read for it (an id typed into a
    /// search box) has nothing to find.
    /// </summary>
    public static bool CanBeKey(string value)
    {
        foreach (var c in value)
            if (IsRefused(c)) return false;
        return true;
    }

    /// <summary>
    /// The key an earlier version wrote for a value holding U+241B, which it used as it stood. Null when there
    /// is no such row to look for: the value holds no U+241B, so it keyed as it does now, or holds a refused
    /// character, so it was never written.
    /// </summary>
    /// <remarks>
    /// Such a key can also be the escaped key of a different value, so a row read under it counts only when what
    /// it names carries the value looked up.
    /// </remarks>
    public static string? EarlierKey(string value)
        => value.Contains(Escape) && CanBeKey(value) ? value : null;

    public static string Encode(string value)
    {
        var first = 0;
        while (first < value.Length && !NeedsEscape(value[first])) first++;
        if (first == value.Length) return value;

        var key = new StringBuilder(value, 0, first, value.Length + 8);
        for (var i = first; i < value.Length; i++)
        {
            var c = value[i];
            if (NeedsEscape(c)) key.Append(Escape).Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            else key.Append(c);
        }
        return key.ToString();
    }

    /// <summary>The value a key was made from, for the sweeps that re-key rows from their old key.</summary>
    public static string Decode(string key)
    {
        if (!key.Contains(Escape)) return key;

        var value = new StringBuilder(key.Length);
        for (var i = 0; i < key.Length; i++)
        {
            if (key[i] == Escape && i + 4 < key.Length
                && int.TryParse(key.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
            {
                value.Append((char)code);
                i += 4;
            }
            else
            {
                value.Append(key[i]);
            }
        }
        return value.ToString();
    }
}
