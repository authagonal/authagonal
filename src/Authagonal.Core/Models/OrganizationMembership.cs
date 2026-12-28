using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Authagonal.Core.Models;

/// <summary>
/// One user's membership of one <see cref="Organization"/>. A user may hold many; this row, not
/// <see cref="AuthUser.OrganizationId"/>, is what authorises authenticating AS an organisation.
/// </summary>
/// <remarks>
/// Read on the token-issuance path, so it decides authorization and not merely presentation: an
/// organisation with <see cref="Organization.RequireMembershipForTokens"/> refuses to mint a token
/// for a user who holds no <see cref="MembershipStatus.Active"/> row here, at authorize and at every
/// refresh.
/// </remarks>
public sealed class OrganizationMembership
{
    /// <summary>The organisation joined — <see cref="Organization.Id"/>.</summary>
    public required string OrganizationId { get; set; }

    /// <summary>The member — <see cref="AuthUser.Id"/>.</summary>
    public required string UserId { get; set; }

    /// <summary>
    /// Roles held WITHIN this organisation, by name. Names come from the tenant's existing role
    /// catalogue (<see cref="Role"/>): a role is defined once per tenant and granted per
    /// organisation, so an ISV declares "Auditor" once and every customer grants it to their own
    /// people.
    /// </summary>
    /// <remarks>
    /// Unioned into the <c>roles</c> claim alongside <see cref="AuthUser.Roles"/> and the
    /// SCIM-group-granted set, under the same <c>roles</c> scope gate — but only when this
    /// organisation was EXPLICITLY selected by the request and only from an
    /// <see cref="MembershipStatus.Active"/> row. An organisation merely inherited from the account
    /// contributes none, the same asymmetry the membership gate has. Roles carrying a reserved prefix
    /// (see <c>ReservedRolePrefixes</c>) are dropped at the union: a membership is customer-scoped
    /// data and must not be able to mint tenant- or platform-level authority.
    /// <para>
    /// Re-read on every refresh rotation, so changing a member's roles reaches a live session at its
    /// next refresh. They are read from the row keyed by the SELECTED organisation, so a role held in
    /// one organisation can never reach a token issued for another.
    /// </para>
    /// </remarks>
    public List<string> Roles { get; set; } = [];

    /// <summary>
    /// The roles the member's groups in this organisation give, held apart from <see cref="Roles"/> so that
    /// writing back the roles an administrator sets never makes a group's role permanent. Never null.
    /// </summary>
    [JsonIgnore]
    public List<string> GroupRoles { get; set; } = [];

    /// <summary>
    /// How <see cref="GroupRoles"/> is serialised: absent when there are none, so a row or payload with
    /// none is the one written before the member existed. Use <see cref="GroupRoles"/>.
    /// </summary>
    [JsonPropertyName("groupRoles")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public List<string>? SerializedGroupRoles
    {
        get => GroupRoles is { Count: > 0 } ? GroupRoles : null;
        set => GroupRoles = value ?? [];
    }

    /// <summary>
    /// The roles that count: <see cref="Roles"/> and <see cref="GroupRoles"/> together, each once. Everything
    /// that acts on a member's roles asks this; only what shows or sets the two halves apart reads them.
    /// </summary>
    public IReadOnlyList<string> EffectiveRoles() =>
        GroupRoles.Count == 0 ? Roles : [.. Roles.Union(GroupRoles, StringComparer.Ordinal)];

    /// <summary>
    /// Whether this is the row <paramref name="other"/> is, every stored member alike. What a conditional write
    /// compares, a membership carrying no version of its own.
    /// </summary>
    public bool IsSameRowAs(OrganizationMembership other) =>
        OrganizationId == other.OrganizationId
        && UserId == other.UserId
        && Roles.SequenceEqual(other.Roles, StringComparer.Ordinal)
        && GroupRoles.SequenceEqual(other.GroupRoles, StringComparer.Ordinal)
        && (Scim is null) == (other.Scim is null)
        && Scim?.Unlinked == other.Scim?.Unlinked
        && Scim?.UserName == other.Scim?.UserName
        && Scim?.RefusedUserName == other.Scim?.RefusedUserName
        && Scim?.ExternalId == other.Scim?.ExternalId
        && Scim?.CreatedAccount == other.Scim?.CreatedAccount
        && Scim?.TurnedOff == other.Scim?.TurnedOff
        && (Scim?.RoleNames ?? []).SequenceEqual(other.Scim?.RoleNames ?? [], StringComparer.Ordinal)
        && (Scim?.RoleNames is null) == (other.Scim?.RoleNames is null)
        && Status == other.Status
        && NeverAdmitted == other.NeverAdmitted
        && InvitedByUserId == other.InvitedByUserId
        && InvitedAt == other.InvitedAt
        && JoinedAt == other.JoinedAt
        && CreatedAt == other.CreatedAt
        && UpdatedAt == other.UpdatedAt;

    /// <summary>What this organisation's identity provider calls the member, or null when SCIM has never
    /// touched the membership. See <see cref="OrganizationMembershipScim.Unlinked"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrganizationMembershipScim? Scim { get; set; }

    /// <summary>
    /// One of <see cref="MembershipStatus"/>. Only <see cref="MembershipStatus.Active"/> authorises
    /// token issuance — an invited-but-unaccepted member and a suspended one are both refused, and
    /// the distinction exists so suspending someone does not destroy the record that they were
    /// invited and by whom.
    /// </summary>
    public string Status { get; set; } = MembershipStatus.Active;

    /// <summary>
    /// Set on a suspended row left by a join that failed and could not be removed: nobody was let in, and nobody
    /// decided to suspend them, so a directory's POST takes the person up as new. Any status set since clears it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NeverAdmitted { get; set; }

    /// <summary>Who invited this member (<see cref="AuthUser.Id"/>), when the row came from an
    /// invitation rather than a direct grant or a provisioning sync. Null otherwise.</summary>
    public string? InvitedByUserId { get; set; }

    /// <summary>When the invitation was issued. Null for a membership that was never an
    /// invitation.</summary>
    public DateTimeOffset? InvitedAt { get; set; }

    /// <summary>When the membership became active. Null while an invitation is still
    /// outstanding.</summary>
    public DateTimeOffset? JoinedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }
}

/// <summary>
/// The link between one <see cref="OrganizationMembership"/> and the entry in the organisation's directory
/// that SCIM manages it through. Per membership, because two organisations know one person by different names.
/// </summary>
public sealed class OrganizationMembershipScim
{
    /// <summary>The <c>userName</c> the identity provider sends.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UserName { get; set; }

    /// <summary>
    /// A <c>userName</c> the identity provider has sent whose address the account was not moved to, so that
    /// <see cref="UserName"/> kept the earlier one. A <c>userName eq</c> filter and a create under it still find the
    /// member. Dropped when the name is applied or the provider sends another.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RefusedUserName { get; set; }

    /// <summary>The identity provider's own id for the person.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExternalId { get; set; }

    /// <summary>Whether SCIM made the account, rather than linking one that already existed.</summary>
    public bool CreatedAccount { get; set; }

    /// <summary>
    /// The role names the directory has assigned the person, spelled as the organisation's role map spells them.
    /// Null until a request changes their <c>roles</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? RoleNames { get; set; }

    /// <summary>
    /// Set where the directory has changed the person's <c>roles</c> and never said what it calls them: the record
    /// holds <see cref="RoleNames"/> alone, and the membership is not linked. Set also on the record a
    /// <see cref="MembershipStatus.Removed"/> row keeps of an earlier link.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unlinked { get; set; }

    /// <summary>
    /// Set where the directory sent <c>active: false</c> for somebody who was never a member and whom it could not
    /// have taken in. While <see cref="OrganizationMembership.NeverAdmitted"/> stands, a POST that does not mention
    /// <c>active</c> leaves them off.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TurnedOff { get; set; }
}

/// <summary>
/// The states an <see cref="OrganizationMembership"/> can be in. Strings rather than an enum so a
/// stored row from a newer writer round-trips through an older reader unchanged, which is how every
/// other status field in this library behaves.
/// </summary>
public static class MembershipStatus
{
    /// <summary>Invited but not yet accepted. Does not authorise token issuance.</summary>
    public const string Invited = "invited";

    /// <summary>A member in good standing. The only value that authorises token issuance.</summary>
    public const string Active = "active";

    /// <summary>Membership withdrawn without deleting the record. Does not authorise token
    /// issuance.</summary>
    public const string Suspended = "suspended";

    /// <summary>
    /// The organisation's directory deleted the person, and without a record something would still put them in:
    /// the account's <see cref="AuthUser.OrganizationId"/> tag, kept on an address outside the organisation's
    /// verified domains, or <see cref="Organization.AllowAutoMembership"/>. It is no membership: tokens do not
    /// name the organisation, whatever the tag says, and nothing lists the person as a member. The row carries no
    /// roles and no directory names. It has a <see cref="OrganizationMembership.Scim"/> record only where the
    /// directory had linked the person, holding <see cref="OrganizationMembershipScim.CreatedAccount"/>. A
    /// directory's POST or an administrator's add replaces the row with a new membership; an administrator's removal
    /// deletes it and clears the tag.
    /// </summary>
    public const string Removed = "removed";
}
