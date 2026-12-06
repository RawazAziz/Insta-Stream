using System;
using System.Collections.Generic;

namespace InstaStream.Core.Domain;

/// <summary>
/// Thread-safe failed-attempt rate limiter that enforces temporary cooldowns after repeated auth/PIN failures.
/// </summary>
public sealed class FailedAttemptLimiter
{
    private readonly int _maxFailures;
    private readonly TimeSpan _cooldown;
    private readonly Func<DateTime> _utcNow;
    private readonly Dictionary<string, (int Failures, DateTime LockoutUntilUtc)> _entries = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public FailedAttemptLimiter(int maxFailures = 5, TimeSpan? cooldown = null, Func<DateTime>? utcNow = null)
    {
        if (maxFailures < 1) throw new ArgumentOutOfRangeException(nameof(maxFailures));
        _maxFailures = maxFailures;
        _cooldown = cooldown ?? TimeSpan.FromSeconds(30);
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public bool IsBlocked(string key, out TimeSpan remaining)
    {
        var now = _utcNow();
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var state) && state.LockoutUntilUtc > now)
            {
                remaining = state.LockoutUntilUtc - now;
                return true;
            }

            if (state.LockoutUntilUtc != DateTime.MinValue && state.LockoutUntilUtc <= now)
            {
                _entries.Remove(key);
            }
        }

        remaining = TimeSpan.Zero;
        return false;
    }

    public void RecordFailure(string key)
    {
        var now = _utcNow();
        lock (_lock)
        {
            _entries.TryGetValue(key, out var state);
            if (state.LockoutUntilUtc != DateTime.MinValue && state.LockoutUntilUtc <= now)
            {
                state = default;
            }

            int failures = state.Failures + 1;
            DateTime lockoutUntil = failures >= _maxFailures ? now + _cooldown : DateTime.MinValue;
            _entries[key] = (failures, lockoutUntil);

            if (_entries.Count > 1024)
            {
                PruneExpiredLocked(now);
            }
        }
    }

    public void Reset(string key)
    {
        lock (_lock)
        {
            _entries.Remove(key);
        }
    }

    private void PruneExpiredLocked(DateTime now)
    {
        var expired = new List<string>();
        foreach (var (k, v) in _entries)
        {
            if (v.LockoutUntilUtc != DateTime.MinValue && v.LockoutUntilUtc <= now)
            {
                expired.Add(k);
            }
        }
        foreach (var k in expired)
        {
            _entries.Remove(k);
        }
    }
}
