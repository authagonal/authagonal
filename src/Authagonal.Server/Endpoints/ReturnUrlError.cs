namespace Authagonal.Server.Endpoints;

/// <summary>Reports a failed federated login on the URL the browser is sent back to.</summary>
internal static class ReturnUrlError
{
    // F48c: appends the OAuth error with the correct separator. returnUrl (SAML: relayState) is the original
    // /authorize URL, which already carries a query string — a naive "?error=" produced a malformed
    // double-"?" that swallowed the error params.
    public static string Append(string returnUrl, string error, string description)
    {
        var hash = returnUrl.IndexOf('#');
        var (url, fragment) = hash < 0 ? (returnUrl, "") : (returnUrl[..hash], returnUrl[hash..]);

        // An error an earlier, failed federation appended is replaced, not added to: authorize reads two as one
        // comma-joined value that matches no code.
        url = AuthorizeEndpoint.WithoutErrorParameters(url);
        var sep = url.Contains('?') ? '&' : '?';
        return $"{url}{sep}error={Uri.EscapeDataString(error)}&error_description={Uri.EscapeDataString(description)}{fragment}";
    }
}
