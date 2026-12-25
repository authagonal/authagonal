using Authagonal.Core.Models;
using Authagonal.Core.Services;
using Authagonal.Core.Stores;

namespace Authagonal.Server.Services;

/// <summary>
/// Moves the SSO domain rows an earlier version keyed lower-cased to the key <see cref="EmailDomain.Normalize"/>
/// gives, which differs for a few letters. The SSO gates look a domain up by its normalised form, from which the
/// earlier key cannot be worked out, so a row left there is one they do not see.
/// </summary>
/// <remarks>
/// <see cref="ProviderSeedService"/> runs this at startup over the registered store. A host with a store per
/// tenant runs each of its own stores through it before serving that tenant.
/// </remarks>
public static class SsoDomainRekey
{
    /// <summary>
    /// Saves every row still under its earlier key again, which moves it. A domain that already has a row under
    /// the new key keeps that one, and the row under the earlier key is removed, so that it cannot come into force
    /// once the other is deleted. Writes nothing when no row needs moving.
    /// </summary>
    public static async Task RunAsync(ISsoDomainStore store, ILogger logger, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);

        var rows = await store.GetAllAsync(ct);
        foreach (var domain in rows.GroupBy(r => EmailDomain.Normalize(r.Domain), StringComparer.Ordinal))
        {
            // The rows whose spelling keyed differently before. A moved row keeps its spelling, so it is one.
            var spelled = domain.Where(r => EmailDomain.EarlierKey(r.Domain) is not null).ToList();
            if (spelled.Count == 0)
                continue;

            var current = await store.GetAsync(domain.Key, ct);
            if (current is null)
            {
                current = spelled[0];
                await store.UpsertAsync(current, ct);
                logger.LogInformation("Moved the SSO domain row for {Domain} to the key {Key}",
                    LogSafe.Text(current.Domain), LogSafe.Text(domain.Key));
            }

            // One row, which is the one in force.
            if (domain.Count() == 1)
                continue;

            // Saving a spelling removes the row under its earlier key, so the row in force is saved under each and
            // then as itself.
            foreach (var row in spelled)
            {
                await store.UpsertAsync(
                    new SsoDomain
                    {
                        Domain = row.Domain,
                        ProviderType = current.ProviderType,
                        ConnectionId = current.ConnectionId,
                        Scheme = current.Scheme,
                    }, ct);
                if (!string.Equals(current.ConnectionId, row.ConnectionId, StringComparison.Ordinal))
                    logger.LogWarning(
                        "Removed the SSO domain row for {Domain} (connection {ConnectionId}) under its earlier key: "
                        + "{CurrentDomain} already routes to connection {CurrentConnectionId}, and that row is the one in force",
                        LogSafe.Text(row.Domain), LogSafe.Text(row.ConnectionId),
                        LogSafe.Text(current.Domain), LogSafe.Text(current.ConnectionId));
            }

            await store.UpsertAsync(current, ct);
        }
    }
}
