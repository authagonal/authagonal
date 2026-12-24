using Authagonal.Core.Clustering;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.Logging;

namespace Authagonal.AzureProvider.Clustering;

/// <summary>
/// Leader-election lease backed by an Azure Blob lease. One blob per resource under
/// <c>leases/{resource}</c>; the holder renews before expiry. Azure guarantees at most one active
/// lease, giving single-leader semantics across ACA replicas / AKS pods without multicast or
/// per-replica addressing. Works on any platform with access to the storage account.
/// </summary>
public sealed class BlobLeaseProvider : ILeaseProvider
{
    private readonly BlobContainerClient _container;
    private readonly ILogger<BlobLeaseProvider> _logger;
    private readonly Dictionary<string, Held> _held = new();
    private readonly object _lock = new();
    private volatile bool _containerReady;
    private volatile bool _createRefusalLogged;

    // A create that keeps failing, and the lease it leaves missing, would otherwise log at every renewal. Leases
    // for different resources run at once, so each of these is taken under itself.
    private readonly ClusterPollFailures _ensureFailures = new();
    private readonly ClusterPollFailures _missing = new();

    /// <summary>What the failure log lines are timed against.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public BlobLeaseProvider(BlobServiceClient blobServiceClient, string containerName, ILogger<BlobLeaseProvider> logger)
    {
        _container = blobServiceClient.GetBlobContainerClient(containerName);
        _logger = logger;
    }

    public async Task<bool> TryAcquireOrRenewAsync(string resource, string nodeId, TimeSpan ttl, CancellationToken ct = default)
    {
        // Azure blob leases must be 15-60s (or infinite); clamp to that range.
        var duration = TimeSpan.FromSeconds(Math.Clamp(ttl.TotalSeconds, 15, 60));
        var before = HeldFor(resource);
        try
        {
            var held = await AcquireOrRenewAsync(resource, nodeId, duration, ct).ConfigureAwait(false);
            if (Recovered(_missing)) _logger.LogInformation("The lease container and blob are reachable again");
            return held;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // The container or the lease blob is not there, so the lease is not held. Clearing the latch makes the
            // next attempt create the container again.
            _containerReady = false;
            Forget(resource, before);
            if (ShouldLog(_missing, out var count))
            {
                if (count == 0)
                    _logger.LogWarning(ex, "Lease not acquired: its container or blob is missing");
                else
                    _logger.LogWarning(ex,
                        "Lease still not acquired, its container or blob missing: {Count} failed attempt(s) since the last line",
                        count);
            }
            return false;
        }
    }

    private async Task<bool> AcquireOrRenewAsync(string resource, string nodeId, TimeSpan duration, CancellationToken ct)
    {
        var blob = await EnsureLeaseBlobAsync(resource, ct).ConfigureAwait(false);

        var current = HeldFor(resource);

        // Renew if we believe this node holds it. For any other node the acquire below decides: the lease may have
        // expired or been lost since it was remembered.
        if (current is not null && current.NodeId == nodeId)
        {
            try
            {
                await blob.GetBlobLeaseClient(current.LeaseId).RenewAsync(cancellationToken: ct).ConfigureAwait(false);
                return true;
            }
            catch (RequestFailedException ex) when (ex.Status is 409 or 412 or 404)
            {
                // Lost it (expired/taken/recreated) — drop and try to re-acquire below.
                Forget(resource, current);
            }
        }

        // Acquire.
        try
        {
            var resp = await blob.GetBlobLeaseClient().AcquireAsync(duration, cancellationToken: ct).ConfigureAwait(false);
            lock (_lock) _held[resource] = new Held(nodeId, resp.Value.LeaseId);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status is 409)
        {
            // Held by another node.
            return false;
        }
    }

    public async Task ReleaseAsync(string resource, string nodeId, CancellationToken ct = default)
    {
        Held? held;
        lock (_lock)
        {
            if (!_held.TryGetValue(resource, out held) || held.NodeId != nodeId) return;
            _held.Remove(resource);
        }

        try
        {
            var blob = _container.GetBlobClient(BlobName(resource));
            await blob.GetBlobLeaseClient(held.LeaseId).ReleaseAsync(cancellationToken: ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Best-effort: a lease that is not released expires on its own. A timeout, a cancellation or exhausted
            // retries do not arrive as RequestFailedException.
            _logger.LogDebug(ex, "A lease release failed; the lease expires on its own");
        }
    }

    private async Task<BlobClient> EnsureLeaseBlobAsync(string resource, CancellationToken ct)
    {
        RequestFailedException? refused = null;
        if (!_containerReady)
        {
            try
            {
                await _container.CreateIfNotExistsAsync(cancellationToken: ct).ConfigureAwait(false);
                ContainerReady();
            }
            catch (RequestFailedException ex) when (ex.Status is 401 or 403)
            {
                // The identity may be allowed to use a container it may not create. The blob below tells.
                refused = ex;
            }
            catch (RequestFailedException ex)
            {
                LogEnsureFailure(ex);
            }
        }

        var blob = _container.GetBlobClient(BlobName(resource));
        try
        {
            if (!await blob.ExistsAsync(ct).ConfigureAwait(false))
            {
                using var empty = new MemoryStream();
                await blob.UploadAsync(empty, overwrite: false, cancellationToken: ct).ConfigureAwait(false);
            }
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412)
        {
            // Created concurrently or currently leased — both fine.
        }
        catch (RequestFailedException) when (refused is not null)
        {
            LogEnsureFailure(refused);
            throw;
        }

        if (refused is not null)
        {
            ContainerReady();
            if (!_createRefusalLogged)
            {
                _createRefusalLogged = true;
                _logger.LogWarning(refused, "Lease container create was refused; the existing container is used");
            }
        }

        return blob;
    }

    private void ContainerReady()
    {
        _containerReady = true;
        if (Recovered(_ensureFailures)) _logger.LogInformation("Lease container ensure recovered");
    }

    private void LogEnsureFailure(RequestFailedException ex)
    {
        if (!ShouldLog(_ensureFailures, out var count)) return;

        if (count == 0)
            _logger.LogWarning(ex, "Lease container ensure failed; it is retried at the next attempt");
        else
            _logger.LogWarning(ex, "Lease container ensure still failing: {Count} failed attempt(s) since the last line",
                count);
    }

    private Held? HeldFor(string resource)
    {
        lock (_lock) return _held.GetValueOrDefault(resource);
    }

    // Only the entry the caller read: another node may have acquired the lease since.
    private void Forget(string resource, Held? read)
    {
        lock (_lock)
            if (_held.TryGetValue(resource, out var now) && ReferenceEquals(now, read))
                _held.Remove(resource);
    }

    private bool ShouldLog(ClusterPollFailures failures, out int sinceLastLine)
    {
        lock (failures) return failures.Failed(Clock, out sinceLastLine);
    }

    private static bool Recovered(ClusterPollFailures failures)
    {
        lock (failures) return failures.Succeeded();
    }

    private static string BlobName(string resource) => $"leases/{resource}";

    private sealed class Held(string nodeId, string leaseId)
    {
        public string NodeId => nodeId;
        public string LeaseId => leaseId;
    }
}
