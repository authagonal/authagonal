namespace Authagonal.Core.Clustering;

/// <summary>
/// What an event bus logs while a poll keeps failing: the first failure, then at most one line a minute with the
/// number of failures since the last, and one when it succeeds again. Not thread-safe: a bus polls from one loop.
/// </summary>
public sealed class ClusterPollFailures
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private long? _lineAt;
    private int _unreported;

    /// <summary>
    /// Counts a failed poll and returns true when it is to be logged. <paramref name="sinceLastLine"/> is then the
    /// number of polls that failed since the previous line, this one included, or 0 for the first failure.
    /// </summary>
    public bool Failed(TimeProvider clock, out int sinceLastLine)
    {
        sinceLastLine = 0;
        if (_lineAt is { } at)
        {
            _unreported++;
            if (clock.GetElapsedTime(at) < Interval) return false;
            (sinceLastLine, _unreported) = (_unreported, 0);
        }

        _lineAt = clock.GetTimestamp();
        return true;
    }

    /// <summary>True for the first successful poll after a failed one.</summary>
    public bool Succeeded()
    {
        if (_lineAt is null) return false;
        (_lineAt, _unreported) = (null, 0);
        return true;
    }
}
