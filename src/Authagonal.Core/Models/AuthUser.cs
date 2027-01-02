using System.Text.Json.Serialization;

namespace Authagonal.Core.Models;

public sealed class AuthUser
{
    public required string Id { get; set; }
    public required string Email { get; set; }
    public required string NormalizedEmail { get; set; }
    public string? PasswordHash { get; set; }

    /// <summary>
    /// Marks a passwordless-account claim (AllowPasswordlessAccountClaim) as waiting for its fresh email
    /// confirmation, and binds the confirmation link to it. The hash of the password typed at registration,
    /// which never becomes PasswordHash: the confirmation discards it, as whoever typed it need not be whoever
    /// gets the mail. Holding it apart keeps the account genuinely passwordless in the meantime: still
    /// claimable (latest claim wins; the inbox owner arbitrates by clicking), federation login untouched,
    /// and an attacker's unconfirmed claim can never block the real owner's later upgrade.
    /// </summary>
    public string? PendingPasswordHash { get; set; }

    /// <summary>
    /// Custom-attribute changes STAGED by a passwordless-account claim, held as JSON until the claim's
    /// fresh email confirmation applies them. Staging keeps a claim from mutating the victim account's
    /// custom-attributes — which ride the real owner's tokens — before inbox ownership is proven.
    /// </summary>
    public string? PendingClaimJson { get; set; }
    public bool EmailConfirmed { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? CompanyName { get; set; }
    public string? Phone { get; set; }

    /// <summary>
    /// Whether the user has confirmed <see cref="Phone"/>. Carried across from a migrated source; the
    /// admin API reads it back beside the phone. A record written before this field existed reads false.
    /// </summary>
    public bool PhoneNumberConfirmed { get; set; }

    /// <summary>
    /// The user must choose a new password before a password sign-in gives them a session. Set by a
    /// migration from a source that flags the account (Duende's <c>ChangePassword</c>); false on every
    /// other user, and on a record written before this field existed.
    /// </summary>
    public bool PasswordChangeRequired { get; set; }
    /// <summary>Preferred UI/communication language as a BCP-47 tag (e.g. "de", "zh-Hans"). Captured
    /// from the request-time UI language at registration; null means no preference (fall back to English).</summary>
    public string? Locale { get; set; }
    public string? OrganizationId { get; set; }
    public int AccessFailedCount { get; set; }
    public bool LockoutEnabled { get; set; }
    public DateTimeOffset? LockoutEnd { get; set; }
    public string? SecurityStamp { get; set; }
    public bool MfaEnabled { get; set; }
    public string? ExternalId { get; set; }
    public bool IsActive { get; set; } = true;
    public string? ScimProvisionedByClientId { get; set; }

    /// <summary>
    /// When the provisioning client deleted this resource over SCIM. Non-null means the record is a
    /// tombstone: RFC 7644 §3.6 lets a provider keep the row, but then it MUST answer 404 for every
    /// operation on it and MUST omit it from query results.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="IsActive"/>, which is the directory's `active` flag and describes a
    /// user who still exists. Deactivation is reversible by the provisioning client; a tombstone is
    /// only reclaimed by creating the resource afresh.
    /// </remarks>
    public DateTimeOffset? ScimDeletedAt { get; set; }
    public List<string> Roles { get; set; } = [];
    public Dictionary<string, string> CustomAttributes { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }

    /// <summary>
    /// Digest of the decision-carrying state this instance was read at (see
    /// <c>Authagonal.Core.Services.UserRevision</c>). Set by the store on every read, refreshed by a
    /// successful <c>UpdateAsync</c>, and null on an instance the caller built itself.
    /// </summary>
    /// <remarks>
    /// Every backend persists the user as one document, so an <c>UpdateAsync</c> built from a stale read
    /// writes back EVERY column as it was at read time. That silently reverts whatever landed in
    /// between: an admin password reset and its security-stamp rotation (so the compromised password
    /// keeps working and the killed sessions come back), a SCIM deactivation, an active lockout. The
    /// window is the CALLER's, not the store's — read in the endpoint, written several round-trips
    /// later — so conditioning the write on a revision the store re-reads for itself just before
    /// writing closes nothing.
    /// </remarks>
    [JsonIgnore]
    public string? ConcurrencyToken { get; set; }

    /// <summary>
    /// The most characters this account's <see cref="CustomAttributes"/> may take as JSON in the store it was read
    /// from, where that is less than the server otherwise allows itself when it adds a record of its own to them.
    /// Set by the store on what it reads, never stored. Null: no smaller limit.
    /// </summary>
    [JsonIgnore]
    public int? CustomAttributesRoom { get; set; }
}
