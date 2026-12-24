using System.Diagnostics;

namespace Modgud.Authentication.Api;

/// <summary>
/// Makes the response time of an anti-enumeration endpoint independent of the work behind
/// it. The moment of the answer is drawn when the request starts, instead of a delay added
/// after the work: only that way does work done for known accounts alone not show.
/// Slow work (a mail) still has to leave the request; this covers the database round trips.
/// </summary>
internal sealed class UniformResponseTime
{
    private const int MinimumMs = 300;
    private const int MaximumMs = 500;
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(200);

    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly TimeSpan _target;

    private UniformResponseTime(TimeSpan target) => _target = target;

    public static UniformResponseTime Start()
    {
#pragma warning disable CA5394, SCS0005 // Jitter, not a secret.
        return new(TimeSpan.FromMilliseconds(Random.Shared.Next(MinimumMs, MaximumMs)));
#pragma warning restore CA5394, SCS0005
    }

    /// <summary>Waits until the drawn moment.</summary>
    public Task HoldAsync() => Task.Delay(Remaining(_target, Stopwatch.GetElapsedTime(_started)));

    /// <summary>Work that overran the target is rounded up to a whole step, so the overrun
    /// itself is not readable from the response time.</summary>
    internal static TimeSpan Remaining(TimeSpan target, TimeSpan elapsed)
    {
        while (target < elapsed) target += Step;
        return target - elapsed;
    }
}
