using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Scheduling;

/// <summary>
/// Wall-clock broadcast automation scheduler supporting Hard Start, Soft Start, recurring TZ rules,
/// conflict checks, and Auto-Fill filler playback when main rundown finishes.
/// </summary>
public sealed class BroadcastSchedulerService : IScheduler
{
    private readonly List<ScheduleEntry> _entries = new();
    private readonly List<AdBreak> _adBreaks = new();
    private readonly Dictionary<string, DateTime> _firedOccurrences = new();
    private readonly object _lock = new();
    private readonly TimeZoneInfo _timeZone;

    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private ScheduleEntry? _currentEntry;
    private readonly List<(AdBreak Break, DateTime EndUtc)> _activeAdBreaks = new();
    private bool _autoFillEnabled;
    private Guid _fillerPlaylistId;

    public event EventHandler<ScheduleEntry>? ScheduleTriggered;
    public event EventHandler<ScheduleEntry>? ScheduleEnded;
    public event EventHandler<AdBreak>? AdBreakTriggered;
    public event EventHandler<AdBreak>? AdBreakEnded;
    public event EventHandler<string>? ConflictDetected;

    public bool IsRunning => _pollTask != null && !_pollTask.IsCompleted;
    public bool AutoFillEnabled => _autoFillEnabled;
    public Guid FillerPlaylistId => _fillerPlaylistId;

    public BroadcastSchedulerService(TimeZoneInfo? timeZone = null)
    {
        _timeZone = timeZone ?? TimeZoneInfo.Local;
    }

    public Task<bool> LoadScheduleAsync(IEnumerable<ScheduleEntry> entries)
    {
        lock (_lock)
        {
            _entries.Clear();
            if (entries != null)
            {
                _entries.AddRange(entries);
            }
            _firedOccurrences.Clear();
        }
        return Task.FromResult(true);
    }

    public Task<bool> LoadAdBreaksAsync(IEnumerable<AdBreak> adBreaks)
    {
        lock (_lock)
        {
            _adBreaks.Clear();
            if (adBreaks != null)
            {
                _adBreaks.AddRange(adBreaks);
            }
        }
        return Task.FromResult(true);
    }

    public Task StartAsync()
    {
        lock (_lock)
        {
            if (_pollTask != null && !_pollTask.IsCompleted) return Task.CompletedTask;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _pollTask = Task.Run(() => MonitorLoopAsync(token), token);
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_lock)
        {
            cts = _cts;
            _cts = null;
            task = _pollTask;
            _pollTask = null;
        }

        if (cts != null)
        {
            cts.Cancel();
            if (task != null)
            {
                try { await task.ConfigureAwait(false); } catch { }
            }
            cts.Dispose();
        }
    }

    public Task<ScheduleEntry?> GetCurrentEntryAsync()
    {
        lock (_lock) return Task.FromResult(_currentEntry);
    }

    public Task<ScheduleEntry?> GetNextEntryAsync()
    {
        var nowUtc = DateTime.UtcNow;
        ScheduleEntry? bestEntry = null;
        DateTime bestTime = DateTime.MaxValue;

        lock (_lock)
        {
            foreach (var entry in _entries)
            {
                var nextUtc = ScheduleRecurrenceHelper.GetNextOccurrenceUtc(entry, nowUtc, _timeZone);
                if (nextUtc.HasValue && nextUtc.Value < bestTime)
                {
                    bestTime = nextUtc.Value;
                    bestEntry = entry;
                }
            }
        }

        return Task.FromResult(bestEntry);
    }

    public DateTime? GetNextTriggerUtc(ScheduleEntry entry, DateTime afterUtc)
        => ScheduleRecurrenceHelper.GetNextOccurrenceUtc(entry, afterUtc, _timeZone);

    public Task<IEnumerable<ScheduleConflict>> CheckConflictsAsync()
    {
        var conflicts = new List<ScheduleConflict>();
        var messages = new List<string>();
        var nowUtc = DateTime.UtcNow.AddMinutes(-1);

        lock (_lock)
        {
            var upcoming = _entries
                .Where(e => e.IsActive)
                .Select(e => (Entry: e, Start: ScheduleRecurrenceHelper.GetNextOccurrenceUtc(e, nowUtc, _timeZone)))
                .Where(x => x.Start.HasValue)
                .OrderBy(x => x.Start!.Value)
                .ToList();

            for (int i = 0; i < upcoming.Count; i++)
            {
                var a = upcoming[i];
                var aEnd = a.Entry.EndTime.HasValue
                    ? NormalizeUtc(a.Entry.EndTime.Value)
                    : a.Start!.Value.AddMinutes(5);
                for (int j = i + 1; j < upcoming.Count; j++)
                {
                    var b = upcoming[j];
                    if (b.Start!.Value < aEnd)
                    {
                        var overlap = aEnd - b.Start!.Value;
                        conflicts.Add(new ScheduleConflict(a.Entry, b.Entry, overlap));
                        messages.Add($"Schedule conflict: '{a.Entry.Name}' overlaps '{b.Entry.Name}' by {overlap:mm\\:ss}");
                    }
                }
            }
        }

        foreach (var msg in messages)
        {
            ConflictDetected?.Invoke(this, msg);
        }

        return Task.FromResult<IEnumerable<ScheduleConflict>>(conflicts);
    }

    public void EnableAutoFill(bool enabled, Guid fillerPlaylistId)
    {
        _autoFillEnabled = enabled;
        _fillerPlaylistId = fillerPlaylistId;
    }

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    /// <summary>
    /// Evaluates pending due events at the given UTC time (exposed for deterministic unit testing as well as monitor loop).
    /// </summary>
    public void EvaluateAtUtc(DateTime utcNow)
    {
        utcNow = NormalizeUtc(utcNow);
        var dueEntries = new List<ScheduleEntry>();
        ScheduleEntry? endedEntry = null;
        var triggeredAds = new List<AdBreak>();
        var endedAds = new List<AdBreak>();

        lock (_lock)
        {
            var probeWindowStart = utcNow.AddSeconds(-2);
            if (_firedOccurrences.Count > 2048)
            {
                // Keep recent entries around the probe window so pruning never re-fires an active trigger.
                var cutoff = probeWindowStart.AddMinutes(-1);
                foreach (var staleKey in _firedOccurrences
                             .Where(kv => kv.Value < cutoff)
                             .Select(kv => kv.Key)
                             .ToList())
                {
                    _firedOccurrences.Remove(staleKey);
                }
            }

            foreach (var entry in _entries.OrderByDescending(e => e.Priority))
            {
                if (!entry.IsActive) continue;
                var occ = ScheduleRecurrenceHelper.GetNextOccurrenceUtc(entry, probeWindowStart, _timeZone);
                if (occ.HasValue && occ.Value <= utcNow && occ.Value >= probeWindowStart)
                {
                    string key = $"{entry.Id}:{occ.Value:yyyyMMddHHmmss}";
                    if (_firedOccurrences.TryAdd(key, utcNow))
                    {
                        dueEntries.Add(entry);
                    }
                }
            }

            // Check expired current entry EndTime
            if (_currentEntry?.EndTime is DateTime rawEndTime && utcNow >= NormalizeUtc(rawEndTime))
            {
                endedEntry = _currentEntry;
                _currentEntry = null;
            }

            // Expire active AdBreaks whose Duration has elapsed
            for (int i = _activeAdBreaks.Count - 1; i >= 0; i--)
            {
                if (utcNow >= _activeAdBreaks[i].EndUtc)
                {
                    endedAds.Add(_activeAdBreaks[i].Break);
                    _activeAdBreaks.RemoveAt(i);
                }
            }

            // Evaluate due AdBreaks (FixedStartTime or repeating Interval)
            foreach (var ad in _adBreaks)
            {
                if (!ad.IsEnabled) continue;

                DateTime? fireSlotUtc = null;
                if (ad.FixedStartTime.HasValue)
                {
                    var fixedUtc = NormalizeUtc(ad.FixedStartTime.Value);
                    if (fixedUtc <= utcNow && fixedUtc >= probeWindowStart)
                        fireSlotUtc = fixedUtc;
                }
                else if (ad.Interval > TimeSpan.Zero)
                {
                    long intervalTicks = ad.Interval.Ticks;
                    long slotTicks = (utcNow.Ticks / intervalTicks) * intervalTicks;
                    var slotUtc = new DateTime(slotTicks, DateTimeKind.Utc);
                    if ((utcNow - slotUtc) <= TimeSpan.FromSeconds(2))
                        fireSlotUtc = slotUtc;
                }

                if (fireSlotUtc.HasValue)
                {
                    string adKey = $"AD:{ad.Id}:{fireSlotUtc.Value:yyyyMMddHHmmss}";
                    if (_firedOccurrences.TryAdd(adKey, utcNow))
                    {
                        triggeredAds.Add(ad);
                        if (ad.MaxDuration > TimeSpan.Zero)
                        {
                            _activeAdBreaks.Add((ad, utcNow + ad.MaxDuration));
                        }
                        else
                        {
                            endedAds.Add(ad);
                        }
                    }
                }
            }
        }

        if (endedEntry != null)
        {
            ScheduleEnded?.Invoke(this, endedEntry);
        }

        foreach (var entry in dueEntries)
        {
            lock (_lock) _currentEntry = entry;
            ScheduleTriggered?.Invoke(this, entry);
        }

        foreach (var ad in triggeredAds)
        {
            AdBreakTriggered?.Invoke(this, ad);
        }

        foreach (var ad in endedAds)
        {
            AdBreakEnded?.Invoke(this, ad);
        }
    }

    private async Task MonitorLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                EvaluateAtUtc(DateTime.UtcNow);
                await Task.Delay(250, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                AppLog.Warn("Scheduler", "Monitor loop evaluation error.", ex);
            }
        }
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
    }
}
