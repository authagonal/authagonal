using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.WebUtilities;

namespace Authagonal.Server.Services;

/// <summary>
/// What an authorization request asked about the freshness of the sign-in (<c>prompt=login</c>,
/// <c>max_age</c>), as it applies to a sign-in delegated to an upstream identity provider: carried to the
/// federation endpoints, passed to the provider, and checked against its answer.
/// </summary>
/// <remarks>
/// It travels on the return URL under names of its own, because the authorize endpoint removes
/// <c>prompt</c> and <c>max_age</c> from that URL so they are not acted on twice, and a pushed request never
/// had them there. The URL is in the browser's hands, as the request itself is; a client that depends on
/// the answer reads <c>auth_time</c>. A pushed request is not, and the authorize endpoint checks its demand
/// again against the session.
/// </remarks>
internal sealed record UpstreamAuthenticationDemand(bool PromptLogin, int? MaxAge)
{
    private const string PromptParameter = "upstream_reauth";
    private const string MaxAgeParameter = "upstream_age_limit";

    /// <summary>The tolerance the assertion and id_token checks allow for a provider's clock.</summary>
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Session claim holding when a delegated sign-in completed here. <c>auth_time</c> is the provider's
    /// and can be much earlier.
    /// </summary>
    public const string SignedInAtClaim = "upstream_sign_in_at";

    /// <summary>
    /// Session claim marking a sign-in whose <c>auth_time</c> the provider did not show. It does not meet a
    /// demand, and is otherwise read as when the sign-in completed here.
    /// </summary>
    private const string UnprovenAuthTimeClaim = "upstream_auth_time_unproven";

    /// <summary>The <c>error_description</c> that goes with <c>login_required</c>.</summary>
    public const string NotMetDescription =
        "The identity provider did not show that it authenticated the end-user recently enough for this request";

    public bool Any => PromptLogin || MaxAge is not null;

    /// <summary>
    /// Writes what a request asks onto the URL the browser returns to after signing in, in place of whatever
    /// is already there under these names: the client can put anything on the URL it sends.
    /// </summary>
    public static string Carry(string returnUrl, bool promptLogin, int? maxAge)
    {
        returnUrl = WithoutCarried(returnUrl);

        // max_age=0 is equivalent to prompt=login (OIDC Core §3.1.2.1).
        if (promptLogin || maxAge == 0)
            returnUrl = QueryHelpers.AddQueryString(returnUrl, PromptParameter, "login");
        if (maxAge is { } seconds)
            returnUrl = QueryHelpers.AddQueryString(returnUrl, MaxAgeParameter, seconds.ToString(CultureInfo.InvariantCulture));

        return returnUrl;
    }

    /// <summary>The URL without any occurrence of the two names, as <see cref="From"/> would read them.</summary>
    private static string WithoutCarried(string url)
    {
        var queryStart = url.IndexOf('?');
        if (queryStart < 0)
            return url;

        var kept = string.Join('&', url[(queryStart + 1)..].Split('&').Where(pair => !IsCarried(pair)));
        return kept.Length == 0 ? url[..queryStart] : $"{url[..queryStart]}?{kept}";

        static bool IsCarried(string pair)
        {
            var name = Uri.UnescapeDataString(pair.Split('=', 2)[0].Replace('+', ' '));
            return string.Equals(name, PromptParameter, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, MaxAgeParameter, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Reads what <see cref="Carry"/> put on a URL, or on a query string.</summary>
    public static UpstreamAuthenticationDemand From(string? url)
    {
        var queryStart = url?.IndexOf('?') ?? -1;
        if (queryStart < 0)
            return new(false, null);

        var query = QueryHelpers.ParseQuery(url![queryStart..]);
        var promptLogin = query.TryGetValue(PromptParameter, out var prompt) && prompt.Contains("login");
        int? maxAge = query.TryGetValue(MaxAgeParameter, out var raw)
            && int.TryParse(raw.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                ? seconds
                : null;
        return new(promptLogin, maxAge);
    }

    /// <summary>
    /// The <c>max_age</c> an OIDC provider is sent. <c>prompt=login</c> with no <c>max_age</c> of its own goes
    /// with <c>max_age=0</c>, which is equivalent (OIDC Core §3.1.2.1) and makes <c>auth_time</c> a required
    /// claim of the id_token.
    /// </summary>
    private int? UpstreamMaxAge => MaxAge ?? (PromptLogin ? 0 : null);

    /// <summary>Adds the demand to an upstream OIDC authorization URL that already has a query.</summary>
    public string AppendTo(string authorizationUrl)
    {
        if (PromptLogin)
            authorizationUrl += "&prompt=login";
        if (UpstreamMaxAge is { } seconds)
            authorizationUrl += $"&max_age={seconds.ToString(CultureInfo.InvariantCulture)}";
        return authorizationUrl;
    }

    /// <summary>Whether <see cref="AppendTo"/> writes this parameter, so it is not sent a second time.</summary>
    public bool Supplies(string parameter) =>
        (PromptLogin && parameter == "prompt") || (UpstreamMaxAge is not null && parameter == "max_age");

    /// <summary>
    /// The claims recording a delegated sign-in, or null when the return URL says a fresh sign-in was asked
    /// for and the provider either authenticated the user too long ago or did not say when.
    /// </summary>
    /// <param name="returnUrl">Where the sign-in is headed.</param>
    /// <param name="statedAuthTime">
    /// When the provider says it authenticated the user, in Unix seconds, or null when it does not say.
    /// Several providers leave <c>auth_time</c> out of an id_token unless configured to add it.
    /// </param>
    /// <param name="now">When the provider's answer is being accepted.</param>
    /// <param name="allowUnstated">
    /// The connection's <c>AllowUnstatedAuthTime</c>: whether no statement is accepted where a fresh sign-in
    /// was asked for. Where none was asked for it is accepted either way, and <c>auth_time</c> is now.
    /// </param>
    /// <param name="statedUnreadable">
    /// The provider sent something that is not a time. It does not show that a demand was met, whatever
    /// <paramref name="allowUnstated"/> says.
    /// </param>
    public static IReadOnlyList<Claim>? SessionClaims(
        string returnUrl, long? statedAuthTime, DateTimeOffset now, bool allowUnstated, bool statedUnreadable = false)
    {
        var demand = From(returnUrl);
        var signedInAt = now.ToUnixTimeSeconds();
        // A time later than now is a provider clock running ahead, and is read as now.
        var stated = statedAuthTime is > 0;
        var authTime = stated && statedAuthTime < signedInAt ? statedAuthTime!.Value : signedInAt;
        // A number that is no time (zero or less) is not an absent statement, which is all the setting accepts.
        var unproven = statedUnreadable || statedAuthTime is <= 0 || (!stated && !allowUnstated);

        if (!demand.IsMetBy(signedInAt - authTime) || (unproven && demand.Any))
            return null;

        List<Claim> claims =
        [
            new Claim(CookieSignInHelper.AuthTimeClaim, authTime.ToString(CultureInfo.InvariantCulture)),
            new Claim(SignedInAtClaim, signedInAt.ToString(CultureInfo.InvariantCulture)),
        ];
        if (unproven)
            claims.Add(new Claim(UnprovenAuthTimeClaim, "true"));
        return claims;
    }

    /// <summary>
    /// Whether <paramref name="session"/> was signed in by a provider that did not show when it authenticated
    /// the user: it stated no time, on a connection that requires one, or sent something that is not a time.
    /// </summary>
    public static bool AuthTimeIsUnknown(ClaimsPrincipal session) =>
        session.HasClaim(c => c.Type == UnprovenAuthTimeClaim);

    /// <summary>
    /// Whether the delegated sign-in a session records meets this: the callback's rule, read back from what
    /// it recorded.
    /// </summary>
    public bool IsMetBy(ClaimsPrincipal session)
    {
        if (!Any || !long.TryParse(session.FindFirstValue(SignedInAtClaim), out var signedInAt))
            return true;
        if (AuthTimeIsUnknown(session))
            return false;

        var authTime = long.TryParse(session.FindFirstValue(CookieSignInHelper.AuthTimeClaim), out var stated)
            ? stated
            : signedInAt;
        return IsMetBy(signedInAt - authTime);
    }

    private bool IsMetBy(long ageSeconds)
    {
        var tolerance = (long)ClockSkew.TotalSeconds;
        if (PromptLogin && ageSeconds > tolerance)
            return false;
        return MaxAge is not { } maxAge || ageSeconds <= maxAge + tolerance;
    }
}
