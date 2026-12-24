using System.Security.Cryptography;
using System.Text;

namespace Authagonal.Bff;

/// <summary>
/// How a log names a session. The session id is the session cookie's value, so it is never written; a short hash
/// of it ties the lines about one session together.
/// </summary>
internal static class BffSessionRef
{
    public static string Of(string sessionId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId)))[..12].ToLowerInvariant();

    /// <summary>
    /// An error from something that was given the session id (a store, cache or lock), as it may be logged:
    /// itself, unless its text names the id, in which case that text with the reference in the id's place.
    /// </summary>
    public static Exception Scrub(Exception error, string sessionId)
    {
        var text = error.ToString();
        return text.Contains(sessionId, StringComparison.Ordinal)
            ? new ScrubbedException(text.Replace(sessionId, Of(sessionId), StringComparison.Ordinal))
            : error;
    }

    private sealed class ScrubbedException(string text) : Exception(text)
    {
        public override string ToString() => Message;
    }
}
