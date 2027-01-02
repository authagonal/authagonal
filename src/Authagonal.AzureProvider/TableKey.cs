using System.Globalization;
using System.Security.Cryptography;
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
/// same way, so two different values never share a key. A user id is keyed by <see cref="ForUserId"/> instead,
/// because earlier versions used every id they could store as it stood.
/// </remarks>
internal static class TableKey
{
    private const char Escape = '␛';

    /// <summary>The longest PartitionKey or RowKey Azure Table takes, in UTF-16 code units.</summary>
    public const int MaxLength = 1024;

    // How much of the digest ends the key of an encoded user id.
    private const int UserIdDigestLength = 16;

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

    /// <summary>
    /// The key of a user id's rows. An id a table accepts keys as it stands, as earlier versions keyed every id
    /// they could store. An id holding a refused character, which an upstream or an import can choose, is keyed as
    /// its <see cref="Encode"/>d value followed by U+241B and the first 16 hex digits of the SHA-256 of the id.
    /// </summary>
    /// <remarks>
    /// An id that is itself such a key is keyed the same way, so two different ids never share a key. An id that
    /// only reads as an <see cref="Encode"/>d value, such as <c>a</c> U+241B <c>002Fb</c>, keys as it stands.
    /// </remarks>
    public static string ForUserId(string userId)
        => CanBeKey(userId) && !IsEncodedUserId(userId) ? userId : EncodeUserId(userId);

    /// <summary>The user id a key from <see cref="ForUserId"/> was made from.</summary>
    public static string UserIdOf(string key)
        => IsEncodedUserId(key) ? Decode(key[..^(UserIdDigestLength + 1)]) : key;

    private static string EncodeUserId(string userId)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId)));
        return $"{Encode(userId)}{Escape}{digest[..UserIdDigestLength]}";
    }

    // True only for a key ForUserId makes by encoding: it ends as one does, and encoding the id it names gives
    // exactly this key, which is not how that id would be keyed if it keyed as it stands.
    private static bool IsEncodedUserId(string key)
    {
        var end = key.Length - UserIdDigestLength - 1;
        if (end < 0 || key[end] != Escape) return false;
        var userId = Decode(key[..end]);
        return string.Equals(EncodeUserId(userId), key, StringComparison.Ordinal)
            && (!CanBeKey(userId) || IsEncodedUserId(userId));
    }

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

    /// <summary>
    /// <see cref="Encode"/> of as much of the start of <paramref name="value"/> as fits in
    /// <paramref name="room"/> code units, ending on a whole character: never inside an escape or a surrogate
    /// pair. The result is the start of the key of the whole value.
    /// </summary>
    public static string EncodeWithin(string value, int room)
    {
        var whole = Encode(value);
        if (whole.Length <= room) return whole;

        var end = 0;
        var used = 0;
        while (end < value.Length)
        {
            var units = char.IsSurrogatePair(value, end) ? 2 : 1;
            var width = NeedsEscape(value[end]) ? 5 : units;
            if (used + width > room) break;
            used += width;
            end += units;
        }
        return Encode(value[..end]);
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
