using Authagonal.Core.Stores;

namespace Authagonal.Migration;

/// <summary>
/// The store abstraction the NDJSON import engine writes through. Bundled in its own record — mirroring
/// <see cref="DuendeMigrationStores"/> — so the CLI's target wiring and any future in-host caller can
/// supply the engine identically. This source imports users only, unlike the Duende engine which also migrates
/// clients, roles, scopes and federation config; <see cref="Grants"/> is here to end the links of an account it
/// switches off.
/// </summary>
public sealed record NdjsonUserImportStores
{
    public required IUserStore Users { get; init; }
    public required IGrantStore Grants { get; init; }
}
