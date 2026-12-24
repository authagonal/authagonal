namespace Authagonal.Core.Services;

/// <summary>
/// The form a rate-limit key is held in, by the counter stores and by the in-process limiter.
/// </summary>
/// <remarks>
/// Bucket keys are built from unvalidated caller input at anonymous call sites:
/// <c>saml-acs|{connectionId}|{peer}</c> takes a route value, and <c>login|id|{email}</c> and
/// <c>register|to|{recipient}</c> both run before any format validation. Azure Table forbids
/// <c>/ \ # ?</c> and control characters in a PartitionKey and caps it at 1024; DynamoDB caps a partition key
/// at 2048 bytes. A key is therefore made acceptable to every backend before it is used: a store rejects an
/// unacceptable one on every attempt, which is not an outage and must not be counted or logged as one. The
/// in-process limiter caps how many keys it holds, so it needs each one to be of bounded size too.
/// <para>
/// A rewritten key keeps a short hash of the original appended whenever rewriting CHANGED anything, so two
/// different sources cannot be folded into one budget by the substitution or the cut — <c>a#b</c> and
/// <c>a_b</c> would otherwise collide and share a bucket, as would two long keys that differ past the cut.
/// </para>
/// </remarks>
internal static class RateLimitKey
{
    private const int MaxLength = 512;

    public static string Bounded(string key)
    {
        var needsRewrite = key.Length > MaxLength;

        var sanitised = new System.Text.StringBuilder(Math.Min(key.Length, MaxLength));
        foreach (var c in key)
        {
            var safe = c is not ('/' or '\\' or '#' or '?') && !char.IsControl(c);
            if (!safe) needsRewrite = true;
            if (sanitised.Length < MaxLength)
                sanitised.Append(safe ? c : '_');
        }

        if (!needsRewrite) return key;

        // Derived from the ORIGINAL, so the disambiguator survives truncation as well as substitution.
        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..16];
        return $"{sanitised}~{hash}";
    }
}
