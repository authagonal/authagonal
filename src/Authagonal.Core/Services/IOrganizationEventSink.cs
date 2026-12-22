using Authagonal.Core.Models;

namespace Authagonal.Core.Services;

/// <summary>
/// The host's receiver of organisation, membership and domain events, registered by
/// <c>AddAuthagonalOrganizationEvents&lt;TSink&gt;()</c>.
/// </summary>
/// <remarks>
/// <para>
/// Events arrive one at a time, in commit order, from a single dispatcher (on the cluster's leader alone
/// when clustering is configured). An event is marked delivered only once <see cref="DeliverAsync"/>
/// returns. If it throws, the same event is offered again after a backoff, and every later event waits
/// behind it.
/// </para>
/// <para>
/// Delivery is at least once and may repeat an event after a crash or a failover. Apply events
/// idempotently by <see cref="OrganizationEvent.Id"/>, and per subject keep only the state from the
/// highest <see cref="OrganizationEvent.Version"/> seen.
/// </para>
/// <para>
/// The sink is resolved from a new dependency-injection scope for each dispatch pass.
/// </para>
/// </remarks>
public interface IOrganizationEventSink
{
    /// <summary>Take one event. Return to acknowledge it; throw to have it offered again later.</summary>
    Task DeliverAsync(OrganizationEvent evt, CancellationToken ct);
}
