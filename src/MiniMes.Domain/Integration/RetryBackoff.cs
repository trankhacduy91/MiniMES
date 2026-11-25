using MiniMes.Domain.Common;

namespace MiniMes.Domain.Integration;

// Spec M8 2.4: how long the outbox waits before the next try. Exponential (5 s, 10 s, 20 s ... capped at 10 min)
// so a broker that is down for an hour is not hammered every 2 s, plus jitter so 50 messages that failed together
// do not all retry in the same second. Pure: the caller passes the random part, the tests pass fixed values.
public static class RetryBackoff
{
    public static readonly TimeSpan First = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan Cap = TimeSpan.FromMinutes(10);
    public const double MaxJitter = 0.2;

    // attempt = the number of failed tries so far (1 after the first failure).
    // jitter in [-0.2, 0.2] scales the delay by (1 + jitter); applied after the cap, so the longest wait is 12 min.
    public static TimeSpan Next(int attempt, double jitter)
    {
        if (attempt < 1) throw new DomainException("Attempt must be at least 1.");
        if (double.IsNaN(jitter) || jitter < -MaxJitter || jitter > MaxJitter)
            throw new DomainException($"Jitter must be between -{MaxJitter} and {MaxJitter}.");

        // 5 s x 2^7 = 640 s is already above the cap: stop doubling there, and never overflow for attempt 1000.
        var doublings = Math.Min(attempt - 1, 7);
        var delay = TimeSpan.FromTicks(Math.Min(First.Ticks << doublings, Cap.Ticks));
        return TimeSpan.FromTicks((long)(delay.Ticks * (1 + jitter)));
    }
}
