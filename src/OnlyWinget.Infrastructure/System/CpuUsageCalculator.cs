namespace OnlyWinget.Infrastructure.System;

/// <summary>Turns cumulative idle and total processor times into the usage between two samples.</summary>
public sealed class CpuUsageCalculator
{
    // Windows updates these times in steps of about 16 ms: a shorter interval would give meaningless values.
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaximumReferenceAge = TimeSpan.FromSeconds(30);

    private (long Idle, long Total, TimeSpan TakenAt)? reference;
    private double? lastUsage;

    /// <returns>
    /// The usage percentage, or null when the sample can only serve as the reference for the next one.
    /// </returns>
    public double? Add(long idleTime, long totalTime, TimeSpan takenAt)
    {
        // An old reference would average over the whole period in which nobody was reading.
        if (reference is not { } previous || takenAt - previous.TakenAt > MaximumReferenceAge)
        {
            reference = (idleTime, totalTime, takenAt);
            lastUsage = null;
            return null;
        }

        var totalDelta = totalTime - previous.Total;
        if (totalDelta <= 0 || takenAt - previous.TakenAt < MinimumInterval)
        {
            return lastUsage;
        }

        reference = (idleTime, totalTime, takenAt);
        var usage = 100.0 * (1.0 - ((double)(idleTime - previous.Idle) / totalDelta));
        lastUsage = Math.Clamp(Math.Round(usage, 1), 0.0, 100.0);
        return lastUsage;
    }
}
