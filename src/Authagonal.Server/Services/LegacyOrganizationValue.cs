using Authagonal.Core.Models;

namespace Authagonal.Server.Services;

/// <summary>
/// The free-text <see cref="AuthUser.OrganizationId"/> an organisation was backfilled from. The backfill
/// leaves that value on its accounts, so for them it is a second name for the organisation's id.
/// </summary>
internal static class LegacyOrganizationValue
{
    /// <summary>
    /// The <see cref="Organization.Metadata"/> key the backfill stamps on every organisation it creates,
    /// carrying the raw legacy <see cref="AuthUser.OrganizationId"/> value it was created for.
    /// </summary>
    /// <remarks>
    /// Matching on this (see <see cref="Matches"/>) rather than on <see cref="Organization.DisplayName"/>
    /// is what survives an admin renaming the organisation: <c>DisplayName</c> is deliberately editable, so
    /// matching on it would make a rename look, to the next backfill run, like the legacy value migrating
    /// nowhere yet, creating a duplicate <c>-2</c> organisation and duplicate memberships for every user.
    /// The stamp is set once at creation; <see cref="OrganizationOperations.UpdateAsync"/> keeps it when it
    /// replaces the metadata.
    /// </remarks>
    public const string MetadataKey = "legacyOrganizationId";

    /// <summary>
    /// True if <paramref name="org"/> is the organisation the backfill already created for
    /// <paramref name="legacyValue"/>. Prefers the <see cref="MetadataKey"/> stamp (immune to a later
    /// rename); falls back to comparing <see cref="Organization.DisplayName"/> directly only for rows
    /// created before this stamp existed, which never got one.
    /// </summary>
    public static bool Matches(Organization org, string legacyValue) =>
        org.Metadata.TryGetValue(MetadataKey, out var stamped)
            ? stamped == legacyValue
            : org.DisplayName == legacyValue;
}
