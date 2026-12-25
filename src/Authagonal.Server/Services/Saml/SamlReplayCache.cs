using Azure.Data.Tables;
using Microsoft.Extensions.Options;

namespace Authagonal.Server.Services.Saml;

public sealed class SamlReplayCache(TableClient tableClient, IOptions<CacheOptions> cacheOptions) : Authagonal.Core.Services.ISamlReplayCache
{
    internal const string RequestRowKey = "request";
    private const string AssertionRowKey = "assertion";

    /// <summary>
    /// Stores a SAML AuthnRequest ID associated with a connection ID for later validation.
    /// </summary>
    public Task StoreRequestIdAsync(string requestId, string connectionId, CancellationToken ct = default)
        => StoreRequestAsync(requestId, connectionId, returnUrl: null, ct);

    /// <summary>
    /// Stores a SAML AuthnRequest ID with its connection ID and post-login return URL (F56: the
    /// return URL rides this row instead of RelayState, which the spec caps at 80 bytes).
    /// </summary>
    public async Task StoreRequestAsync(string requestId, string connectionId, string? returnUrl, CancellationToken ct = default)
    {
        var entity = new TableEntity(requestId, RequestRowKey)
        {
            ["ConnectionId"] = connectionId,
            ["CreatedAt"] = DateTimeOffset.UtcNow
        };
        if (!string.IsNullOrEmpty(returnUrl))
            entity["ReturnUrl"] = returnUrl;

        await tableClient.UpsertEntityAsync(entity, TableUpdateMode.Replace, ct);
    }

    /// <summary>
    /// Validates that a request ID was previously stored and has not expired.
    /// Consumes the entry (deletes it) to prevent replay attacks.
    /// Returns the connection ID if valid, null otherwise.
    /// </summary>
    public async Task<string?> ValidateAndConsumeAsync(string requestId, CancellationToken ct = default)
        => (await ValidateAndConsumeRequestAsync(requestId, ct))?.ConnectionId;

    public async Task<Authagonal.Core.Services.SamlRequestState?> ValidateAndConsumeRequestAsync(string requestId, CancellationToken ct = default)
    {
        try
        {
            var response = await tableClient.GetEntityAsync<TableEntity>(
                requestId, RequestRowKey, cancellationToken: ct);

            var entity = response.Value;

            // Delete immediately to prevent replay. Only the caller whose delete removes the row goes on: one
            // that finds it already gone is handed a 404 rather than thrown one, and one that finds it written
            // again is refused with a 412.
            var deleted = await tableClient.DeleteEntityAsync(requestId, RequestRowKey, entity.ETag, ct);
            if (deleted.Status == 404) return null;

            // Check age
            if (entity.TryGetValue("CreatedAt", out var createdAtObj) &&
                createdAtObj is DateTimeOffset createdAt)
            {
                if (DateTimeOffset.UtcNow - createdAt > TimeSpan.FromMinutes(cacheOptions.Value.SamlReplayLifetimeMinutes))
                    return null; // Expired
            }
            else
            {
                return null; // Missing timestamp — treat as invalid
            }

            var connectionId = entity.GetString("ConnectionId");
            return connectionId is null
                ? null
                : new Authagonal.Core.Services.SamlRequestState(connectionId, entity.GetString("ReturnUrl"));
        }
        catch (Azure.RequestFailedException ex) when (ex.Status is 404 or 412)
        {
            return null; // Not found — possibly replayed or never stored
        }
    }

    /// <summary>
    /// Checks whether a SAML assertion ID has been seen before (replay detection).
    /// Stores the assertion ID with its expiry to prevent replay. Returns true if the
    /// assertion is new (not replayed); false if it was already seen.
    /// </summary>
    /// <remarks>
    /// The row is retained until the later of the configured lifetime and <paramref name="retainUntil"/>, so
    /// the id is remembered for as long as the assertion could be accepted (SAML 2.0 Profiles §4.1.4.5). The
    /// expiry sweep removes it after that.
    /// </remarks>
    public async Task<bool> CheckAndStoreAssertionIdAsync(
        string assertionId, DateTimeOffset? retainUntil = null, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddMinutes(cacheOptions.Value.SamlReplayLifetimeMinutes);
        if (retainUntil is { } deadline && deadline > expires)
            expires = deadline;

        var entity = new TableEntity(assertionId, AssertionRowKey)
        {
            ["CreatedAt"] = now,
            ["ExpiresAt"] = expires
        };

        try
        {
            // Add — fails with 409 Conflict if the entity already exists
            await tableClient.AddEntityAsync(entity, ct);
            return true; // New assertion — not a replay
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 409)
        {
            return false; // Already seen — replay detected
        }
    }
}
