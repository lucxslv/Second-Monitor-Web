namespace SecondMonitor.Agent.Session;

public readonly record struct RateLimitDecision(bool IsAllowed, TimeSpan RetryAfter, string Reason);

public readonly record struct RateLimitOutcome(bool GlobalLimitTriggered, TimeSpan NextDelay, bool IpLockedOut);

public sealed class AuthRateLimiter
{
    private const int MaxConsecutiveIpFailures = 5;
    private const int ProgressiveBackoffStartAttempt = 3;
    private const int MaxGlobalFailuresPerWindow = 10;
    private static readonly TimeSpan IpLockoutDuration = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan GlobalWindow = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan GlobalBackoffDuration = TimeSpan.FromMinutes(1);

    private sealed class IpAttemptState
    {
        public int ConsecutiveFailures { get; set; }
        public DateTimeOffset BlockedUntilUtc { get; set; } = DateTimeOffset.MinValue;
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, IpAttemptState> _ipStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<DateTimeOffset> _globalFailureTimestamps = new();
    private DateTimeOffset _globalBlockedUntilUtc = DateTimeOffset.MinValue;

    public RateLimitDecision CheckPreAuth(string clientIp, DateTimeOffset nowUtc)
    {
        string key = string.IsNullOrWhiteSpace(clientIp) ? "unknown" : clientIp.Trim();

        lock (_sync)
        {
            PruneGlobalQueue(nowUtc);

            if (nowUtc < _globalBlockedUntilUtc)
            {
                return new RateLimitDecision(
                    false,
                    _globalBlockedUntilUtc - nowUtc,
                    "Global authentication rate limit exceeded; active PIN invalidated.");
            }

            if (_ipStates.TryGetValue(key, out var state) && nowUtc < state.BlockedUntilUtc)
            {
                return new RateLimitDecision(
                    false,
                    state.BlockedUntilUtc - nowUtc,
                    state.ConsecutiveFailures >= MaxConsecutiveIpFailures
                        ? "IP temporarily locked out after maximum failed attempts."
                        : "Progressive backoff active for IP.");
            }

            return new RateLimitDecision(true, TimeSpan.Zero, string.Empty);
        }
    }

    public RateLimitOutcome RecordFailure(string clientIp, DateTimeOffset nowUtc)
    {
        string key = string.IsNullOrWhiteSpace(clientIp) ? "unknown" : clientIp.Trim();

        lock (_sync)
        {
            PruneGlobalQueue(nowUtc);
            _globalFailureTimestamps.Enqueue(nowUtc);

            bool globalTriggered = false;
            if (_globalFailureTimestamps.Count >= MaxGlobalFailuresPerWindow)
            {
                globalTriggered = true;
                _globalBlockedUntilUtc = nowUtc.Add(GlobalBackoffDuration);
            }

            if (!_ipStates.TryGetValue(key, out var state))
            {
                state = new IpAttemptState();
                _ipStates[key] = state;
            }

            state.ConsecutiveFailures++;

            TimeSpan nextDelay = TimeSpan.Zero;
            bool ipLockedOut = false;

            if (state.ConsecutiveFailures >= MaxConsecutiveIpFailures)
            {
                ipLockedOut = true;
                nextDelay = IpLockoutDuration;
                state.BlockedUntilUtc = nowUtc.Add(IpLockoutDuration);
            }
            else if (state.ConsecutiveFailures >= ProgressiveBackoffStartAttempt)
            {
                int exponent = state.ConsecutiveFailures - 2; // 3rd -> 2^1=2s, 4th -> 2^2=4s
                nextDelay = TimeSpan.FromSeconds(Math.Pow(2, exponent));
                state.BlockedUntilUtc = nowUtc.Add(nextDelay);
            }

            return new RateLimitOutcome(globalTriggered, nextDelay, ipLockedOut);
        }
    }

    public void RecordSuccess(string clientIp)
    {
        string key = string.IsNullOrWhiteSpace(clientIp) ? "unknown" : clientIp.Trim();

        lock (_sync)
        {
            _ipStates.Remove(key);
        }
    }

    private void PruneGlobalQueue(DateTimeOffset nowUtc)
    {
        DateTimeOffset cutoff = nowUtc - GlobalWindow;
        while (_globalFailureTimestamps.Count > 0 && _globalFailureTimestamps.Peek() < cutoff)
        {
            _globalFailureTimestamps.Dequeue();
        }
    }
}
