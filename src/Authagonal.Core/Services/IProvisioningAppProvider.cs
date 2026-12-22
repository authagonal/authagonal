namespace Authagonal.Core.Services;

/// <summary>
/// Provides the list of downstream apps that users should be provisioned into.
/// The library provides a config-based default; multi-tenant hosts override with per-tenant state.
/// </summary>
public interface IProvisioningAppProvider
{
    Task<IReadOnlyList<ProvisioningApp>> GetAppsAsync(CancellationToken ct = default);
}

/// <summary>
/// A downstream app that participates in user provisioning via TCC (try/confirm/cancel).
/// </summary>
/// <param name="TryTimeoutSeconds">
/// Maximum time to wait for the /try callback. Null falls back to the
/// orchestrator default (60s). Raise this when the downstream app does real
/// work during Try (e.g. a routing slip that spins up an organization).
/// It applies in full to a new organization member's Try over SCIM and to
/// /groups/try; every other Try is given up after 10 seconds at most.
/// Confirm/Cancel/Deprovision always use a short fixed timeout and are not
/// tunable — they should always be cheap.
/// </param>
public sealed record ProvisioningApp(
    string AppId,
    string CallbackUrl,
    string? ApiKey,
    int? TryTimeoutSeconds = null)
{
    /// <summary>Whether the app is also asked about changes to organisations' groups. Off by default.</summary>
    public bool ReceiveGroups { get; init; }
}
