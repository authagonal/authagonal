using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Authagonal.Core.Services;

namespace Authagonal.Server.Services;

/// <summary>
/// How a provisioning app is called: on the guarded "Provisioning" client, through
/// <see cref="SafeOutboundHttp"/> with the operator's allowlist, carrying the app's own key. The phases of a
/// transaction, about a user or about an organisation's group, are a <see cref="PostAsync"/>; the one
/// compensating call both <see cref="TccProvisioningOrchestrator"/> and <see cref="OwedCompensationRetrier"/>
/// make is <see cref="DeleteUserAsync"/>.
/// </summary>
/// <remarks>
/// One definition of the delete, so "done" means the same thing in the request that owes a delete and in the retrier that
/// pays it: the app answered 2xx, or 404 (it holds no account for that user, which is what the delete was
/// for). Every other answer, and every failure to get one, is "not done" and never throws, because both
/// callers are already handling a failure and must decide what to owe rather than unwind.
/// </remarks>
internal static class ProvisioningCallbacks
{
    /// <summary>The named client every provisioning callback is sent on (operator-configured, redirect-hardened).</summary>
    internal const string ClientName = "Provisioning";

    // Try can do real work (routing slips, org provisioning) so tolerate
    // seconds of latency. Confirm and Cancel must be cheap — hold them to a
    // fixed short budget so a slow downstream can't block the signup path.
    internal const int DefaultTryTimeoutSeconds = 60;
    internal const int ShortPhaseTimeoutSeconds = 10;

    /// <summary>The longest a Try about a user who is joining no organisation is waited for.</summary>
    internal const int UserTryCapSeconds = 10;

    /// <summary>A delete is cheap; hold it to the same short budget as /confirm and /cancel.</summary>
    internal static readonly TimeSpan DeleteTimeout = TimeSpan.FromSeconds(ShortPhaseTimeoutSeconds);

    internal readonly record struct DeleteOutcome(bool Done, int? StatusCode, string? Error)
    {
        /// <summary>What the app answered, for the log and <c>OwedCompensation.LastError</c>.</summary>
        public string Describe() => StatusCode is { } s ? $"HTTP {s}" : Error ?? "no answer";
    }

    /// <summary>Sends <paramref name="json"/> to <paramref name="url"/> and hands back whatever the app answered.</summary>
    /// <param name="client">A client of its own for this call: its timeout is set here.</param>
    /// <param name="statusOnly">
    /// For a call judged by its status alone, confirm and cancel: a successful answer's body is not read, and
    /// a failed one's is kept only where it is within the cap and arrives in time.
    /// </param>
    internal static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, string url, string? apiKey, string json, TimeSpan timeout, bool statusOnly,
        ILogger logger, OutboundAllowlist? allowlist, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        // The guard's own deadline is the client's timeout, or ten seconds for a client with none, as this one is
        // registered. A Try may be allowed longer than that.
        client.Timeout = timeout;
        // As on the deprovision path: the guard travels with the send.
        if (!statusOnly)
            return await SafeOutboundHttp.SendAsync(client, request, logger, cts.Token, allowlist).ConfigureAwait(false);

        var response = await SafeOutboundHttp.SendForStatusAsync(client, request, logger, cts.Token, allowlist)
            .ConfigureAwait(false);
        // No body is read after a success, so nothing further would notice a caller that has gone meanwhile.
        if (ct.IsCancellationRequested)
        {
            response.Dispose();
            ct.ThrowIfCancellationRequested();
        }

        return response;
    }

    /// <summary>
    /// Sends <c>DELETE {callbackUrl}/users/{userId}</c>. Throws only when <paramref name="ct"/> itself is
    /// cancelled; every other failure comes back as an outcome that is not done.
    /// </summary>
    internal static async Task<DeleteOutcome> DeleteUserAsync(
        HttpClient client, string callbackUrl, string? apiKey, string userId,
        ILogger logger, OutboundAllowlist? allowlist, CancellationToken ct)
    {
        var url = callbackUrl.TrimEnd('/') + $"/users/{Uri.EscapeDataString(userId)}";
        using var request = new HttpRequestMessage(HttpMethod.Delete, url);
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(DeleteTimeout);
        try
        {
            // Through SafeOutboundHttp, so the guard and the send are one call. Judged by status, whatever the body.
            using var response = await SafeOutboundHttp.SendForStatusAsync(client, request, logger, cts.Token, allowlist)
                .ConfigureAwait(false);
            var done = response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound;
            return new DeleteOutcome(done, (int)response.StatusCode, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new DeleteOutcome(false, null, $"{ex.GetType().Name}: {ex.Message}");
        }
    }
}
