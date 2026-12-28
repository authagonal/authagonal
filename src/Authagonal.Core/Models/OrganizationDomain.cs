using System.Text.Json.Serialization;

namespace Authagonal.Core.Models;

/// <summary>
/// An email domain an <see cref="Organization"/> has claimed, and whether that claim has been proven.
/// A verified domain is what lets <see cref="Organization.AllowAutoMembership"/> admit a user who was
/// never invited: their confirmed email address sits under a domain the organisation demonstrably
/// controls.
/// </summary>
/// <remarks>
/// The server proves a claim with a DNS TXT record carrying <see cref="VerificationToken"/>, stamps
/// <see cref="VerifiedAt"/>, and then looks for that record again on a schedule: a record that stays
/// missing sets <see cref="LapsedAt"/>. A host with a proof of its own may stamp
/// <see cref="VerifiedAt"/> itself; leaving <see cref="VerificationToken"/> empty keeps that claim out of
/// the schedule, since there is no record to look for.
/// <para/>
/// The properties the schedule fills are left out of the stored form while they hold nothing: an organisation
/// is one stored item, and one already as large as its store takes has to stay writable.
/// </remarks>
public sealed class OrganizationDomain
{
    private string _domain = "";

    /// <summary>
    /// The domain, stored normalised by <see cref="Normalize"/>: trimmed, lowercase, no trailing dot.
    /// Normalised in the setter so every provider persists and compares the same form, whoever wrote it.
    /// </summary>
    /// <remarks>
    /// Matched EXACTLY against the part of an email address after its last <c>@</c>. A verified
    /// <c>acme.com</c> does not admit <c>user@eu.acme.com</c>: a subdomain can be delegated to a party
    /// the organisation does not control, so each one must be claimed and verified on its own.
    /// </remarks>
    public required string Domain
    {
        get => _domain;
        set => _domain = Normalize(value);
    }

    /// <summary>
    /// The value the host asks the domain's owner to publish (for example in a DNS TXT record) to prove
    /// control. Opaque to the library.
    /// </summary>
    public string VerificationToken { get; set; } = "";

    /// <summary>When the claim was made.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// When the host proved control of the domain. Null while unverified, and an unverified domain
    /// grants nothing: only a domain with a value here can admit a user through
    /// <see cref="Organization.AllowAutoMembership"/>.
    /// </summary>
    public DateTimeOffset? VerifiedAt { get; set; }

    /// <summary>
    /// When the record was last found carrying the token, kept on a claim only where
    /// <see cref="Organization.DomainsCheckedAt"/> cannot say it: a missing or lapsed claim holds the time it was
    /// last found healthy, a claim whose record <c>verify</c> or a run found again holds the time of that check, and
    /// a healthy claim whose check did not complete holds what it showed before, each until a run that finds the
    /// record stamps the organisation. A value here is the claim's own date and speaks for it. Null on a healthy
    /// claim otherwise, which was last confirmed at the later of <see cref="VerifiedAt"/> and the organisation's
    /// stamp, and on a miss or a lapse recorded on a row with no room for the date.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTimeOffset? LastConfirmedAt { get; set; }

    /// <summary>The first of the current run of checks that did not find the record; null while it is there, and on a
    /// lapse recorded on a row with no room for it (see <see cref="LapsedAt"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTimeOffset? FirstMissedAt { get; set; }

    /// <summary>The latest of those checks.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTimeOffset? LastMissedAt { get; set; }

    /// <summary>How many checks in a row have not found the record; 0 on a lapse recorded on a row with no room for
    /// the count.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MissedChecks { get; set; }

    /// <summary>
    /// When the domain stopped admitting new members because its record stayed missing; null while it
    /// admits them. <see cref="VerifiedAt"/> stays set and the organisation keeps the claim, so no other
    /// organisation can take the domain. Cleared when the record is found again. On a row too full for the whole of
    /// it, a lapse keeps only this and <see cref="LastMissedAt"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTimeOffset? LapsedAt { get; set; }

    /// <summary>
    /// The stored form of a domain: trimmed, lowercased (invariant), with any trailing dot removed.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="domain"/> is null.</exception>
    public static string Normalize(string domain)
    {
        ArgumentNullException.ThrowIfNull(domain);
        return domain.Trim().TrimEnd('.').ToLowerInvariant();
    }
}
