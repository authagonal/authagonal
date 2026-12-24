using System.Text.Json.Serialization;

namespace Authagonal.Core.Models;

/// <summary>
/// Trim-safe JSON metadata for the organisation event types and the models they carry. Used by the event
/// decorators to copy and compare state, and available to event store providers that persist an event,
/// a pending entry or a state snapshot as JSON.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OrganizationEvent))]
[JsonSerializable(typeof(PendingOrganizationEvent))]
[JsonSerializable(typeof(Organization))]
[JsonSerializable(typeof(OrganizationMembership))]
[JsonSerializable(typeof(OrganizationDomain))]
public sealed partial class OrganizationEventJsonContext : JsonSerializerContext;
