using System.Diagnostics;

namespace SyncBoard.Core.Security;

/// <summary>Thread-safe token bucket used for per-client rate limiting (cursor datagrams, drawing operations).</summary>
public sealed class TokenBucket
{
    private readonly double _ratePerSecond;
    private readonly double _burst;
    private readonly object _lock = new();
    private double _tokens;
    private long _last;

    public TokenBucket(double ratePerSecond, double burst)
    {
        _ratePerSecond = ratePerSecond;
        _burst = burst;
        _tokens = burst;
        _last = Stopwatch.GetTimestamp();
    }

    public bool TryTake() => TryTake(Stopwatch.GetTimestamp());

    /// <summary>Overload with an explicit timestamp (Stopwatch ticks) so it can be unit-tested deterministically.</summary>
    public bool TryTake(long timestamp)
    {
        lock (_lock)
        {
            double elapsed = (timestamp - _last) / (double)Stopwatch.Frequency;
            if (elapsed > 0)
            {
                _tokens = Math.Min(_burst, _tokens + elapsed * _ratePerSecond);
                _last = timestamp;
            }
            if (_tokens < 1) return false;
            _tokens -= 1;
            return true;
        }
    }
}
