using System;
using System.Linq;

namespace InstaStream.Core.Domain;

/// <summary>
/// Provides explicit recurrence calculation and time-zone handling for broadcast schedule entries.
/// </summary>
public static class ScheduleRecurrenceHelper
{
    /// <summary>
    /// Calculates the next scheduled occurrence for a ScheduleEntry strictly after the specified UTC time.
    /// Returns null if the schedule entry is inactive, expired, or has no future occurrences.
    /// </summary>
    public static DateTime? GetNextOccurrenceUtc(ScheduleEntry entry, DateTime afterUtc, TimeZoneInfo? timeZone = null)
    {
        if (entry == null || !entry.IsActive) return null;

        var tz = timeZone ?? TimeZoneInfo.Utc;
        var startUtc = entry.StartTime.Kind == DateTimeKind.Utc
            ? entry.StartTime
            : DateTime.SpecifyKind(entry.StartTime, DateTimeKind.Utc);

        DateTime? endUtc = entry.EndTime.HasValue
            ? (entry.EndTime.Value.Kind == DateTimeKind.Utc
                ? entry.EndTime.Value
                : DateTime.SpecifyKind(entry.EndTime.Value, DateTimeKind.Utc))
            : null;

        if (endUtc.HasValue && afterUtc >= endUtc.Value)
        {
            return null;
        }

        if (!entry.IsRecurring)
        {
            return startUtc > afterUtc ? startUtc : null;
        }

        // Convert reference time to local time in target schedule time zone
        var localStart = TimeZoneInfo.ConvertTimeFromUtc(startUtc, tz);
        var localAfter = TimeZoneInfo.ConvertTimeFromUtc(afterUtc, tz);

        var scheduledTimeOfDay = localStart.TimeOfDay;
        var checkDate = localAfter.Date;

        var days = entry.RecurrenceDays != null && entry.RecurrenceDays.Length > 0
            ? entry.RecurrenceDays
            : new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };

        // Look ahead up to 14 days for the next valid occurrence
        for (int i = 0; i <= 14; i++)
        {
            var candidateDate = checkDate.AddDays(i);
            if (days.Contains(candidateDate.DayOfWeek))
            {
                var candidateLocal = DateTime.SpecifyKind(candidateDate.Add(scheduledTimeOfDay), DateTimeKind.Unspecified);
                // Advance past spring-forward invalid wall times (DST gap)
                int guardMinutes = 0;
                while (tz.IsInvalidTime(candidateLocal) && guardMinutes < 180)
                {
                    candidateLocal = candidateLocal.AddMinutes(1);
                    guardMinutes++;
                }

                if (candidateLocal > localAfter)
                {
                    var candidateUtc = TimeZoneInfo.ConvertTimeToUtc(candidateLocal, tz);
                    if (endUtc.HasValue && candidateUtc >= endUtc.Value)
                    {
                        return null;
                    }
                    return candidateUtc;
                }
            }
        }

        return null;
    }
}
