namespace Authagonal.Core.Services;

/// <summary>
/// Records audit trail entries for configuration changes and security-relevant events.
/// </summary>
public interface IAuditLogger
{
    Task LogAsync(string actor, string action, string entityType, string? entityId = null, string? detail = null, CancellationToken ct = default);

    /// <summary>
    /// Records one audit row given as an <see cref="AuditEntry"/>, which carries the organisation the row is about
    /// as a field of its own. The default forwards to the six-parameter method unchanged, so a logger that
    /// implements only that method sees every row exactly as before; a logger that overrides this member can store
    /// and read rows by organisation.
    /// </summary>
    Task LogAsync(AuditEntry entry, CancellationToken ct = default)
        => LogAsync(entry.Actor, entry.Action, entry.EntityType, entry.EntityId, entry.Detail, ct);
}

/// <summary>
/// One audit row. <see cref="OrganizationId"/> is set on every row the library writes about one organisation
/// and is null on any other row.
/// </summary>
public sealed record AuditEntry(
    string Actor,
    string Action,
    string EntityType,
    string? EntityId = null,
    string? Detail = null,
    string? OrganizationId = null);

/// <summary>
/// No-op audit logger for environments where auditing is not configured.
/// </summary>
public sealed class NullAuditLogger : IAuditLogger
{
    public Task LogAsync(string actor, string action, string entityType, string? entityId = null, string? detail = null, CancellationToken ct = default)
        => Task.CompletedTask;
}
