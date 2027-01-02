using Microsoft.Extensions.Logging;

namespace Authagonal.Core.Services;

/// <summary>
/// Fetches a server-initiated outbound URL with <see cref="OutboundUrl"/> applied to EVERY hop.
/// </summary>
/// <remarks>
/// The validator was only ever consulted for the URL the caller supplied. The named
/// <see cref="HttpClient"/>s follow redirects automatically (the framework default,
/// <c>MaxAutomaticRedirections = 50</c>), so a 302 from an attacker-controlled host sent the request to a
/// target the guard never saw: point an IdP metadata URL at your own server, answer with
/// <c>Location: http://169.254.169.254/latest/meta-data/…</c>, and the response body comes back to the
/// parser. The review reproduced exactly that against a loopback listener.
///
/// <para>
/// Redirects are therefore resolved manually here. Two details matter. .NET refuses a secure→insecure
/// automatic redirect, so the practical entry point is an <c>http://</c> starting URL — which the validator
/// permits by design, since scheme policy is the caller's. And a response body is bounded, because these
/// endpoints are anonymous: an unbounded read is a memory amplifier regardless of where it points.
/// </para>
/// <para>
/// It is bounded in time as well. <see cref="HttpClient.Timeout"/> stops applying once the headers are in
/// when a response is read as it arrives, so both methods here apply it to the whole exchange themselves:
/// one deadline across every redirect hop, the headers and the body.
/// </para>
/// <para>
/// This lives in Core, not Server, because the client <c>jwks_uri</c> fetch that
/// <c>Authagonal.Protocol</c> performs during <c>private_key_jwt</c> authentication needs it too — that
/// call site is reachable from an anonymous <c>/connect/token</c> request and was doing a raw
/// <c>GetStringAsync</c> on a redirect-following client.
/// </para>
/// </remarks>
public static class SafeOutboundHttp
{
    /// <summary>Redirect hops allowed. Real metadata endpoints use none or one.</summary>
    private const int MaxHops = 5;

    /// <summary>Cap on a fetched document. Metadata and JWKS documents are kilobytes.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>Deadline used where the client's timeout is infinite.</summary>
    private static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(10);

    /// <summary>
    /// GETs <paramref name="url"/> as a string, validating the initial URL and every redirect target.
    /// </summary>
    /// <param name="allowlist">
    /// Operator-configured internal destinations, applied to the initial URL and to every redirect target
    /// alike. Null — the default — on every registrant-supplied URL. See <see cref="OutboundAllowlist"/>.
    /// It must be the same allowlist the fetching client's <see cref="SafeOutboundConnect"/> callback was
    /// given, or one layer refuses what the other permits and the deployment fails in the layer nobody
    /// configured.
    /// </param>
    /// <exception cref="InvalidOperationException">
    /// The URL, or a host it redirected to, failed the SSRF guard; or the response exceeded
    /// <see cref="MaxResponseBytes"/>.
    /// </exception>
    /// <exception cref="TaskCanceledException">
    /// The fetch outlived the client's timeout; the inner exception is a <see cref="TimeoutException"/>.
    /// </exception>
    public static async Task<string> GetStringAsync(
        HttpClient client, string url, ILogger? logger = null, CancellationToken ct = default,
        OutboundAllowlist? allowlist = null)
    {
        using var deadline = StartDeadline(client, ct);
        try
        {
            return await FetchStringAsync(client, url, logger, allowlist, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw TimedOut(ex);
        }
    }

    private static async Task<string> FetchStringAsync(
        HttpClient client, string url, ILogger? logger, OutboundAllowlist? allowlist, CancellationToken ct)
    {
        var current = url;

        for (var hop = 0; hop <= MaxHops; hop++)
        {
            if (!OutboundUrl.IsSafe(current, allowlist: allowlist))
            {
                logger?.LogWarning("Refusing outbound fetch of {Url}: blocked by the SSRF guard", current);
                throw new InvalidOperationException("The requested URL is not permitted.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            var response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                // Resolve relative Locations against the URL we actually requested, then re-validate on the
                // next iteration. This is the check the automatic follower skipped.
                var next = location.IsAbsoluteUri
                    ? location.ToString()
                    : new Uri(new Uri(current), location).ToString();

                // .NET refuses an https→http automatic redirect. Following hops by hand removed that
                // refusal along with the behaviour it was replacing — nothing here re-imposed it, so a
                // document fetched over https could hand back `Location: http://…` and the next hop was
                // made in cleartext, on a path whose whole reason for requiring https is that the response
                // is a trust anchor: SAML signing certificates, an OIDC issuer and jwks_uri. An on-path
                // party then substitutes the document and everything downstream validates against their
                // keys. Restored explicitly, and it is a refusal rather than an upgrade attempt because a
                // redirect to plaintext is not a thing a legitimate metadata endpoint does.
                if (IsSchemeDowngrade(current, next))
                {
                    logger?.LogWarning(
                        "Refusing outbound fetch of {Url}: it redirected from https to plaintext http",
                        current);
                    throw new InvalidOperationException("The requested URL is not permitted.");
                }

                current = next;
                response.Dispose();
                continue;
            }

            try
            {
                response.EnsureSuccessStatusCode();

                if (response.Content.Headers.ContentLength is { } declared && declared > MaxResponseBytes)
                    throw new InvalidOperationException("The remote document is too large.");

                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var limited = new MemoryStream();
                var buffer = new byte[8192];
                int read;
                while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    if (limited.Length + read > MaxResponseBytes)
                        throw new InvalidOperationException("The remote document is too large.");
                    limited.Write(buffer, 0, read);
                }

                // As HttpContent.ReadAsStringAsync does: a byte order mark names the encoding and is no part
                // of the text, and what has none is UTF-8. Microsoft Entra's metadata starts with one.
                limited.Position = 0;
                using var text = new StreamReader(
                    limited, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return text.ReadToEnd();
            }
            finally
            {
                response.Dispose();
            }
        }

        throw new InvalidOperationException("Too many redirects.");
    }

    /// <summary>
    /// Sends a prepared request with <see cref="OutboundUrl"/> applied to its target — so the check and the
    /// send are ONE call and cannot be separated.
    /// </summary>
    /// <remarks>
    /// The GET helper above exists because a document fetch has to re-validate every redirect hop. A POST does
    /// not follow redirects at all (the guarded handlers set <c>AllowAutoRedirect = false</c>, and silently
    /// re-aiming a POST at a new target would be wrong regardless), so this is the narrower job: refuse the
    /// URL, then send.
    /// <para>
    /// It exists so that the delivery paths — provisioning callbacks, back-channel logout — stop being
    /// <c>IsSafe(url)</c> followed some lines later by <c>client.PostAsync(url, …)</c>. That shape is what
    /// lets the two drift: a later edit moves the send, adds a second send, or changes which url the send
    /// uses, and nothing about the code says the check was meant to cover it. Every one of the four findings
    /// in this area was an instance of exactly that. One call cannot come apart.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The request's target failed the SSRF guard.</exception>
    /// <exception cref="HttpRequestException">The response body exceeded <see cref="MaxResponseBytes"/>.</exception>
    /// <exception cref="TaskCanceledException">
    /// The exchange outlived the client's timeout; the inner exception is a <see cref="TimeoutException"/>.
    /// </exception>
    public static Task<HttpResponseMessage> SendAsync(
        HttpClient client, HttpRequestMessage request, ILogger? logger = null,
        CancellationToken ct = default, OutboundAllowlist? allowlist = null) =>
        ExchangeAsync(client, request, statusOnly: false, logger, ct, allowlist);

    /// <summary>
    /// <see cref="SendAsync"/> for a caller that acts on the status alone, so that what a successful answer
    /// carries cannot turn it into a failure.
    /// </summary>
    /// <remarks>
    /// A success is returned once its headers are in: the body is not read and the returned content is empty.
    /// The body of any other answer is read, within the same cap and deadline, for the caller to report; one
    /// that cannot be read leaves the content empty and the status as it was.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The request's target failed the SSRF guard.</exception>
    /// <exception cref="TaskCanceledException">
    /// No answer arrived within the client's timeout; the inner exception is a <see cref="TimeoutException"/>.
    /// </exception>
    public static Task<HttpResponseMessage> SendForStatusAsync(
        HttpClient client, HttpRequestMessage request, ILogger? logger = null,
        CancellationToken ct = default, OutboundAllowlist? allowlist = null) =>
        ExchangeAsync(client, request, statusOnly: true, logger, ct, allowlist);

    private static async Task<HttpResponseMessage> ExchangeAsync(
        HttpClient client, HttpRequestMessage request, bool statusOnly, ILogger? logger,
        CancellationToken ct, OutboundAllowlist? allowlist)
    {
        var target = request.RequestUri?.ToString();
        if (!OutboundUrl.IsSafe(target, allowlist: allowlist))
        {
            logger?.LogWarning("Refusing outbound request to {Url}: blocked by the SSRF guard", target);
            throw new InvalidOperationException("The requested URL is not permitted.");
        }

        using var deadline = StartDeadline(client, ct);
        try
        {
            var response = await client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (statusOnly && response.IsSuccessStatusCode)
            {
                DropBody(response);
                return response;
            }

            try
            {
                // Buffered before returning, so the caller reads from memory, within the cap and the deadline.
                await response.Content.LoadIntoBufferAsync(MaxResponseBytes, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (statusOnly && !ct.IsCancellationRequested
                && ex is HttpRequestException or IOException or OperationCanceledException)
            {
                DropBody(response);
            }
            catch
            {
                response.Dispose();
                throw;
            }

            return response;
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw TimedOut(ex);
        }
    }

    private static void DropBody(HttpResponseMessage response)
    {
        response.Content.Dispose();
        response.Content = new ByteArrayContent([]);
    }

    private static CancellationTokenSource StartDeadline(HttpClient client, CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(client.Timeout == Timeout.InfiniteTimeSpan ? DefaultDeadline : client.Timeout);
        return source;
    }

    /// <summary>The shape <see cref="HttpClient"/> itself gives a timeout, so callers handle one thing.</summary>
    private static TaskCanceledException TimedOut(Exception inner) =>
        new("The outbound request timed out.", new TimeoutException("The outbound request timed out.", inner));

    /// <summary>
    /// True when <paramref name="to"/> is plaintext http and <paramref name="from"/> was https.
    /// </summary>
    /// <remarks>
    /// Unparseable inputs answer false: they are not downgrades, and the caller's own
    /// <see cref="OutboundUrl.IsSafe"/> check on the next iteration is what refuses them. Two guards each
    /// answering only their own question beats one that half-answers both.
    /// </remarks>
    private static bool IsSchemeDowngrade(string from, string to)
        => Uri.TryCreate(from, UriKind.Absolute, out var previous)
            && Uri.TryCreate(to, UriKind.Absolute, out var next)
            && previous.Scheme == Uri.UriSchemeHttps
            && next.Scheme == Uri.UriSchemeHttp;
}
