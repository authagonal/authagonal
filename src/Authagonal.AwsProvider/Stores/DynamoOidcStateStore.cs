using Amazon.DynamoDBv2.Model;
using Authagonal.AwsProvider.Dynamo;
using Authagonal.Core.Services;

namespace Authagonal.AwsProvider.Stores;

/// <summary>DynamoDB <see cref="IOidcStateStore"/>. pk = state, sk = "state"; the state is consumed
/// (conditional delete) on callback so it's strictly single-use.</summary>
public sealed class DynamoOidcStateStore(DynamoTable table, TimeSpan ttl) : IOidcStateStore
{
    private const string StateSk = "state";

    public Task StoreAsync(string state, string connectionId, string returnUrl, string codeVerifier, string nonce, CancellationToken ct = default)
    {
        var item = Dyn.Item(state, StateSk);
        item.PutS("connectionId", connectionId);
        item.PutS("returnUrl", returnUrl);
        item.PutS("codeVerifier", codeVerifier);
        item.PutS("nonce", nonce);
        var now = DateTimeOffset.UtcNow;
        item.PutDate("createdAt", now);
        // /oidc/{connectionId}/login is anonymous and writes one of these on every hit, before any
        // authentication or rate limit, and the row is removed only when the flow completes. Without a
        // TTL an abandoned — or deliberately abandoned — federation attempt left a permanent row
        // holding the code verifier and nonce.
        item.PutTtl(now + ttl);
        return table.PutAsync(item, ct);
    }

    public async Task<OidcStateData?> ConsumeAsync(string state, CancellationToken ct = default)
    {
        var old = await table.DeleteIfExistsReturningAsync(state, StateSk, ct).ConfigureAwait(false);
        return old is null ? null : Read(old); // null: not found / already consumed
    }

    public async Task<OidcStateData?> PeekAsync(string state, CancellationToken ct = default)
    {
        var item = await table.GetAsync(state, StateSk, ct).ConfigureAwait(false);
        return item is null ? null : Read(item);
    }

    private OidcStateData? Read(Dictionary<string, AttributeValue> stored)
    {
        if (DateTimeOffset.UtcNow - stored.GetDate("createdAt") > ttl) return null; // expired

        var connectionId = stored.GetS("connectionId");
        var returnUrl = stored.GetS("returnUrl");
        var codeVerifier = stored.GetS("codeVerifier");
        var nonce = stored.GetS("nonce");
        if (connectionId is null || returnUrl is null || codeVerifier is null || nonce is null) return null;

        return new OidcStateData(connectionId, returnUrl, codeVerifier, nonce);
    }
}
