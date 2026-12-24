namespace Authagonal.Core.Services;

/// <summary>
/// Settings for organisation event capture and delivery, configured through
/// <c>AddAuthagonalOrganizationEvents&lt;TSink&gt;(configure)</c>. That call also registers the configured
/// instance as a singleton service, so its presence in the container is how other components tell that
/// events are turned on.
/// </summary>
public sealed class OrganizationEventOptions
{
    /// <summary>
    /// How old a pending entry (a write announced whose events were never committed) must be before the
    /// dispatcher resolves it from the store's current state. Default 30 seconds.
    /// </summary>
    public TimeSpan PendingTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often the dispatcher looks for work when nothing in this process has signalled it. Default
    /// 2 seconds.
    /// </summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The wait before an event the sink threw on is offered again. Each further failure of the same event
    /// doubles it, up to <see cref="RetryMaxDelay"/>. Default 1 second.
    /// </summary>
    public TimeSpan RetryInitialDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between attempts at one event. Default 5 minutes.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long a delivered event is kept before it is purged. Default 30 days, at least 1 hour: a
    /// pending entry is kept that long and is compared with what was committed since.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(30);

    // Past these, the dispatcher's date arithmetic and waits fail at run time instead of at startup.
    private static readonly TimeSpan LongestSpan = TimeSpan.FromDays(36500);
    private static readonly TimeSpan LongestPollInterval = TimeSpan.FromDays(1);
    // The dispatcher's OrganizationEventRecorder.LongestWrite, which Core cannot see.
    private static readonly TimeSpan ShortestRetention = TimeSpan.FromHours(1);

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> for a setting that cannot work: one that is
    /// not positive, a <see cref="PollInterval"/> over a day, any other setting over 36500 days, or a
    /// <see cref="Retention"/> under an hour.</summary>
    public void Validate()
    {
        InRange(PendingTimeout, LongestSpan, nameof(PendingTimeout));
        InRange(PollInterval, LongestPollInterval, nameof(PollInterval));
        InRange(RetryInitialDelay, LongestSpan, nameof(RetryInitialDelay));
        InRange(RetryMaxDelay, LongestSpan, nameof(RetryMaxDelay));
        InRange(Retention, LongestSpan, nameof(Retention));
        if (Retention < ShortestRetention)
            throw new ArgumentOutOfRangeException(nameof(Retention), Retention,
                $"{nameof(Retention)} must be at least {ShortestRetention.TotalHours:0} hour(s).");
        if (RetryMaxDelay < RetryInitialDelay)
            throw new ArgumentOutOfRangeException(nameof(RetryMaxDelay), RetryMaxDelay,
                $"{nameof(RetryMaxDelay)} must not be shorter than {nameof(RetryInitialDelay)}.");
    }

    private static void InRange(TimeSpan value, TimeSpan longest, string name)
    {
        if (value <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be positive.");
        if (value > longest)
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be at most {longest.TotalDays:0} day(s).");
    }
}
