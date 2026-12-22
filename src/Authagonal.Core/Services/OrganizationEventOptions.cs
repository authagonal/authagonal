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

    /// <summary>How long a delivered event is kept before it is purged. Default 30 days.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> for a setting that cannot work.</summary>
    public void Validate()
    {
        Positive(PendingTimeout, nameof(PendingTimeout));
        Positive(PollInterval, nameof(PollInterval));
        Positive(RetryInitialDelay, nameof(RetryInitialDelay));
        Positive(RetryMaxDelay, nameof(RetryMaxDelay));
        Positive(Retention, nameof(Retention));
        if (RetryMaxDelay < RetryInitialDelay)
            throw new ArgumentOutOfRangeException(nameof(RetryMaxDelay), RetryMaxDelay,
                $"{nameof(RetryMaxDelay)} must not be shorter than {nameof(RetryInitialDelay)}.");
    }

    private static void Positive(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(name, value, $"{name} must be positive.");
    }
}
