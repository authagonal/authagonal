using Authagonal.Core.Services;
using Authagonal.SqlProvider.Sql;

namespace Authagonal.SqlProvider.Stores;

/// <summary>
/// SQL <see cref="IOidcStateStore"/>. pk = state, sk = "state"; the state is consumed
/// (delete-and-return) on callback so it is strictly single-use, and the row carries a TTL so states
/// abandoned mid-flow are reaped rather than accumulating.
/// </summary>
public sealed class SqlOidcStateStore(SqlTable table, TimeSpan ttl) : IOidcStateStore
{
    private const string StateSk = "state";

    public Task StoreAsync(
        string state, string connectionId, string returnUrl, string codeVerifier, string nonce, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var row = new SqlRow(state, StateSk) { ExpiresAt = now.Add(ttl) };
        row.PutS("connectionId", connectionId);
        row.PutS("returnUrl", returnUrl);
        row.PutS("codeVerifier", codeVerifier);
        row.PutS("nonce", nonce);
        row.PutDate("createdAt", now);
        return table.PutAsync(row, ct);
    }

    public async Task<OidcStateData?> ConsumeAsync(string state, CancellationToken ct = default)
    {
        var old = await table.DeleteIfExistsReturningAsync(state, StateSk, ct).ConfigureAwait(false);
        return old is null ? null : Read(old); // null: not found / already consumed
    }

    public async Task<OidcStateData?> PeekAsync(string state, CancellationToken ct = default)
    {
        var row = await table.GetAsync(state, StateSk, ct: ct).ConfigureAwait(false);
        return row is null ? null : Read(row);
    }

    private OidcStateData? Read(SqlRow stored)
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
