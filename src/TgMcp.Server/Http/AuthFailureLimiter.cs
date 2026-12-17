using System.Collections.Concurrent;

namespace TgMcp.Server.Http;

/// <summary>
/// Counts failed authentications per client address in a fixed window (default 10 per minute). Once the limit is
/// reached, every request from that address gets 429 until the window ends, even with a valid token.
/// </summary>
public sealed class AuthFailureLimiter
{
    /// <summary>Default failures per window.</summary>
    public const int DefaultLimit = 10;

    /// <summary>Most addresses tracked; beyond that, expired windows are pruned.</summary>
    public const int MaxTracked = 10_000;

    private readonly ConcurrentDictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    /// <summary>Creates the limiter.</summary>
    public AuthFailureLimiter(TimeProvider time, int limit = DefaultLimit, TimeSpan? window = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        _time = time;
        Limit = limit;
        Period = window ?? TimeSpan.FromMinutes(1);
    }

    /// <summary>Failures allowed per window.</summary>
    public int Limit { get; }

    /// <summary>Window length.</summary>
    public TimeSpan Period { get; }

    /// <summary>If <paramref name="client"/> is blocked, how long until it may try again.</summary>
    public TimeSpan? BlockedFor(string client)
    {
        if (!_windows.TryGetValue(client, out var w)) return null;
        lock (w)
        {
            var left = w.Start + Period - _time.GetUtcNow();
            if (left <= TimeSpan.Zero) return null;
            return w.Count >= Limit ? left : null;
        }
    }

    /// <summary>Records a failure; returns true if this failure reached the limit (the address is blocked from now on).</summary>
    public bool RecordFailure(string client)
    {
        var now = _time.GetUtcNow();
        if (_windows.Count >= MaxTracked) Prune(now);
        var w = _windows.GetOrAdd(client, _ => new Window(now));
        lock (w)
        {
            if (now - w.Start >= Period)
            {
                w.Start = now;
                w.Count = 0;
            }
            w.Count++;
            return w.Count == Limit;
        }
    }

    /// <summary>Number of the failure in the current window for <paramref name="client"/> (0 if none).</summary>
    public int Failures(string client)
    {
        if (!_windows.TryGetValue(client, out var w)) return 0;
        lock (w) return _time.GetUtcNow() - w.Start >= Period ? 0 : w.Count;
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, w) in _windows)
        {
            bool expired;
            lock (w) expired = now - w.Start >= Period;
            if (expired) _windows.TryRemove(key, out _);
        }
    }

    private sealed class Window(DateTimeOffset start)
    {
        public DateTimeOffset Start { get; set; } = start;

        public int Count { get; set; }
    }
}
