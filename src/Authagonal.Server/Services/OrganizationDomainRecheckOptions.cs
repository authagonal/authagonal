namespace Authagonal.Server.Services;

/// <summary>
/// The scheduled re-check of verified organisation domains, bound from
/// <c>Organizations:DomainRecheck</c>.
/// </summary>
public sealed class OrganizationDomainRecheckOptions
{
    /// <summary>The configuration section these are bound from.</summary>
    public const string SectionName = "Organizations:DomainRecheck";

    /// <summary>The largest <see cref="IntervalHours"/>: a year.</summary>
    public const int MaximumIntervalHours = 8760;

    /// <summary>The largest <see cref="GraceDays"/>.</summary>
    public const int MaximumGraceDays = 365;

    /// <summary>The largest <see cref="DelayMinutes"/>: 30 days.</summary>
    public const int MaximumDelayMinutes = 43200;

    /// <summary>The largest <see cref="SweepIntervalMinutes"/>: 30 days.</summary>
    public const int MaximumSweepIntervalMinutes = 43200;

    /// <summary>
    /// Whether verified domains are looked up again at all. Switching it off stops new lapses; a domain that
    /// has already lapsed stays lapsed until it is verified again.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Roughly how often each verified domain is looked up, give or take a tenth. From 1 to
    /// <see cref="MaximumIntervalHours"/>.
    /// </summary>
    public int IntervalHours { get; set; } = 24;

    /// <summary>
    /// How long the record must have gone unfound before the domain lapses. At least
    /// <see cref="OrganizationOperations.MinMissedChecksToLapse"/> checks must also have missed it. From 0 to
    /// <see cref="MaximumGraceDays"/>.
    /// </summary>
    public int GraceDays { get; set; } = 7;

    /// <summary>
    /// How long after start the leader first looks for domains that are due. From 0 to
    /// <see cref="MaximumDelayMinutes"/>.
    /// </summary>
    public int DelayMinutes { get; set; } = 10;

    /// <summary>
    /// How often the leader looks for domains that are due. From 1 to <see cref="MaximumSweepIntervalMinutes"/>.
    /// </summary>
    public int SweepIntervalMinutes { get; set; } = 60;

    /// <summary>
    /// A run takes no further page of organisations once it has made this many lookups; the next run carries
    /// on from there. At least 1.
    /// </summary>
    public int MaxLookupsPerRun { get; set; } = 500;

    /// <summary>
    /// A name that no claimant controls, looked up when a domain's record cannot be. If this one is answered,
    /// the resolver works and the failure counts as a miss; if not, the failure says nothing about the domain.
    /// The name has to fail whenever the server cannot reach the DNS its claimed domains live in, so a name that
    /// only an internal resolver serves is wrong when the claimed domains are public: every failed lookup would
    /// then count as a miss.
    /// </summary>
    public string ControlName { get; set; } = "example.com";

    // Whether a name can be asked of DNS as it is written (RFC 1035 section 2.3.4 for the lengths, the last dot
    // not counted). A lookup of one that cannot fails every time, so no other failed lookup would count.
    internal static bool IsDnsName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name.EndsWith('.')) name = name[..^1];
        return name.Length <= 253 && name.Split('.').All(label =>
            label.Length is >= 1 and <= 63 && label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    }
}
