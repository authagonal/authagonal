namespace Authagonal.Core.Services;

/// <summary>Resolves the TXT values published at a name; empty when there are none.</summary>
/// <remarks>
/// The seam the organisation email-domain proof reads DNS through, so that proof is testable without
/// DNS and a host with its own resolver (an internal one, a DNS-over-HTTPS client) can substitute it.
/// A lookup that fails throws; a name with no record answers an empty list. An empty list counts against a
/// verified domain when it is checked again, so it must mean that the name's servers were asked and have no
/// record: a timeout, a server failure or a refusal throws. A throw counts against the domain too when the
/// resolver still answers for the re-check's control name (<c>Organizations:DomainRecheck:ControlName</c>), so a
/// resolver that cannot reach DNS must throw for every name, and not answer some from a cache of its own. The
/// library registers a DnsClient-backed default with <c>TryAdd</c>, so a host's own registration wins.
/// </remarks>
public interface ITxtResolver
{
    /// <summary>The TXT values published at <paramref name="name"/>, one string per record.</summary>
    Task<IReadOnlyList<string>> ResolveTxtAsync(string name, CancellationToken ct = default);
}
