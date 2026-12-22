using System.Net;
using System.Net.Http.Headers;
using Authagonal.Core.Services;

namespace Authagonal.Server.Services;

/// <summary>
/// The one compensating call both <see cref="TccProvisioningOrchestrator"/> and
/// <see cref="OwedCompensationRetrier"/> make: <c>DELETE {callback}/users/{id}</c> on the guarded
/// "Provisioning" client, through <see cref="SafeOutboundHttp"/> with the operator's allowlist.
/// </summary>
/// <remarks>
/// One definition, so "done" means the same thing in the request that owes a delete and in the retrier that
/// pays it: the app answered 2xx, or 404 (it holds no account for that user, which is what the delete was
/// for). Every other answer, and every failure to get one, is "not done" and never throws, because both
/// callers are already handling a failure and must decide what to owe rather than unwind.
/// </remarks>
internal static class ProvisioningCallbacks
{
    /// <summary>The named client every provisioning callback is sent on (operator-configured, redirect-hardened).</summary>
    internal const string ClientName = "Provisioning";

    /// <summary>A delete is cheap; hold it to the same short budget as /confirm and /cancel.</summary>
    internal static readonly TimeSpan DeleteTimeout = TimeSpan.FromSeconds(10);

    internal readonly record struct DeleteOutcome(bool Done, int? StatusCode, string? Error)
    {
        /// <summary>What the app answered, for the log and <c>OwedCompensation.LastError</c>.</summary>
        public string Describe() => StatusCode is { } s ? $"HTTP {s}" : Error ?? "no answer";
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
            // Through SafeOutboundHttp, so the guard and the send are one call.
            using var response = await SafeOutboundHttp.SendAsync(client, request, logger, cts.Token, allowlist)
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
