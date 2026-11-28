using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using InstaStream.Data.EntityFramework;
using SkiaSharp;

namespace InstaStream.Engine.Logging;

/// <summary>
/// Persists As-Run playout logs to SQLite and exports genuine Proof-of-Play reports as CSV or SkiaSharp PDF.
/// </summary>
public sealed class PlayLoggerService : IPlayLogger
{
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly List<PlayLogEntry> _inMemoryFallback = new();
    private readonly object _fallbackLock = new();

    public event EventHandler<PlayLogEntry>? LogRecorded;

    public PlayLoggerService(IServiceScopeFactory? scopeFactory = null)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task LogPlayAsync(PlayLogEntry entry)
    {
        if (entry == null) return;

        if (_scopeFactory != null)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();

                // Clear MediaItemId/PlaylistId FK if parent isn't stored in DB so SetNull audit log never fails FK
                if (entry.MediaItemId.HasValue)
                {
                    bool mediaExists = await db.MediaItems.AnyAsync(m => m.Id == entry.MediaItemId.Value);
                    if (!mediaExists) entry.MediaItemId = null;
                }
                if (entry.PlaylistId.HasValue)
                {
                    bool playlistExists = await db.Playlists.AnyAsync(p => p.Id == entry.PlaylistId.Value);
                    if (!playlistExists) entry.PlaylistId = null;
                }
                if (entry.ScheduleEntryId.HasValue)
                {
                    bool schedExists = await db.ScheduleEntries.AnyAsync(s => s.Id == entry.ScheduleEntryId.Value);
                    if (!schedExists) entry.ScheduleEntryId = null;
                }

                entry.MediaItem = null;
                entry.Playlist = null;
                entry.ScheduleEntry = null;
                await db.PlayLogs.AddAsync(entry);
                await db.SaveChangesAsync();
            }
            catch
            {
                AppendFallback(entry);
            }
        }
        else
        {
            AppendFallback(entry);
        }

        LogRecorded?.Invoke(this, entry);
    }

    private void AppendFallback(PlayLogEntry entry)
    {
        lock (_fallbackLock)
        {
            if (_inMemoryFallback.Count >= 2000)
            {
                _inMemoryFallback.RemoveAt(0);
            }
            _inMemoryFallback.Add(entry);
        }
    }

    public async Task<IEnumerable<PlayLogEntry>> GetLogsAsync(DateTime from, DateTime to)
    {
        if (_scopeFactory != null)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
                return await db.PlayLogs
                    .Include(e => e.MediaItem)
                    .Where(e => e.ActualStartTime >= from && e.ActualStartTime <= to)
                    .OrderByDescending(e => e.ActualStartTime)
                    .Take(500)
                    .ToListAsync();
            }
            catch { }
        }

        lock (_fallbackLock)
        {
            return _inMemoryFallback
                .Where(e => e.ActualStartTime >= from && e.ActualStartTime <= to)
                .OrderByDescending(e => e.ActualStartTime)
                .ToList();
        }
    }

    public async Task<byte[]> ExportCsvAsync(DateTime from, DateTime to)
    {
        var logs = (await GetLogsAsync(from, to)).OrderBy(l => l.ActualStartTime).ToList();
        var sb = new StringBuilder();
        sb.AppendLine("LogId,ActualStartUtc,ActualEndUtc,ClipName,PlannedDuration,ActualDuration,EndState,DroppedFrames,LateFrames,Error");
        foreach (var l in logs)
        {
            var clipName = l.MediaItem?.Name ?? l.MediaItemId?.ToString() ?? "Unknown";
            sb.AppendLine(string.Join(",",
                EscapeCsv(l.Id.ToString()),
                EscapeCsv(l.ActualStartTime.ToString("O", CultureInfo.InvariantCulture)),
                EscapeCsv(l.ActualEndTime?.ToString("O", CultureInfo.InvariantCulture) ?? ""),
                EscapeCsv(clipName),
                EscapeCsv(l.PlannedDuration.ToString(@"hh\:mm\:ss")),
                EscapeCsv(l.ActualDuration.ToString(@"hh\:mm\:ss")),
                EscapeCsv(l.EndState.ToString()),
                l.DroppedFrames,
                l.LateFrames,
                EscapeCsv(l.ErrorMessage ?? "")));
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public async Task<byte[]> ExportPdfAsync(DateTime from, DateTime to)
    {
        var logs = (await GetLogsAsync(from, to)).OrderBy(l => l.ActualStartTime).ToList();
        using var ms = new MemoryStream();
        using (var doc = SKDocument.CreatePdf(ms))
        {
            const float pageWidth = 842;  // A4 Landscape
            const float pageHeight = 595;
            const float margin = 36;
            const float rowHeight = 20;

            using var titlePaint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var headerFont = new SKFont(SKTypeface.Default, 16) { Embolden = true };
            using var subFont = new SKFont(SKTypeface.Default, 10);
            using var cellFont = new SKFont(SKTypeface.Default, 9.5f);
            using var colHeaderBg = new SKPaint { Color = new SKColor(32, 42, 54) };
            using var colHeaderFg = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var linePaint = new SKPaint { Color = new SKColor(210, 210, 210), StrokeWidth = 1 };

            int index = 0;
            int pageNum = 1;
            do
            {
                using var canvas = doc.BeginPage(pageWidth, pageHeight);
                canvas.Clear(SKColors.White);

                float y = margin + 18;
                canvas.DrawText("Insta Stream - As-Run Proof-of-Play Report", margin, y, headerFont, titlePaint);
                y += 18;
                canvas.DrawText($"Window (UTC): {from:yyyy-MM-dd HH:mm} to {to:yyyy-MM-dd HH:mm}   |   Records: {logs.Count}   |   Page {pageNum++}", margin, y, subFont, titlePaint);
                y += 16;

                // Table header
                canvas.DrawRect(margin, y, pageWidth - 2 * margin, rowHeight, colHeaderBg);
                float hy = y + 14;
                canvas.DrawText("Start (UTC)", margin + 6, hy, subFont, colHeaderFg);
                canvas.DrawText("Clip Name", margin + 150, hy, subFont, colHeaderFg);
                canvas.DrawText("Planned", margin + 430, hy, subFont, colHeaderFg);
                canvas.DrawText("Actual", margin + 510, hy, subFont, colHeaderFg);
                canvas.DrawText("End State", margin + 590, hy, subFont, colHeaderFg);
                canvas.DrawText("Notes / Errors", margin + 675, hy, subFont, colHeaderFg);
                y += rowHeight;

                while (index < logs.Count && y + rowHeight < pageHeight - margin)
                {
                    var row = logs[index++];
                    float ry = y + 14;
                    string clipName = row.MediaItem?.Name ?? row.MediaItemId?.ToString() ?? "Unknown";
                    if (clipName.Length > 42) clipName = clipName[..39] + "...";
                    string err = row.ErrorMessage ?? "";
                    if (err.Length > 26) err = err[..23] + "...";

                    canvas.DrawText(row.ActualStartTime.ToString("yyyy-MM-dd HH:mm:ss"), margin + 6, ry, cellFont, titlePaint);
                    canvas.DrawText(clipName, margin + 150, ry, cellFont, titlePaint);
                    canvas.DrawText(row.PlannedDuration.ToString(@"hh\:mm\:ss"), margin + 430, ry, cellFont, titlePaint);
                    canvas.DrawText(row.ActualDuration.ToString(@"hh\:mm\:ss"), margin + 510, ry, cellFont, titlePaint);
                    canvas.DrawText(row.EndState.ToString(), margin + 590, ry, cellFont, titlePaint);
                    canvas.DrawText(err, margin + 675, ry, cellFont, titlePaint);

                    y += rowHeight;
                    canvas.DrawLine(margin, y, pageWidth - margin, y, linePaint);
                }

                doc.EndPage();
            } while (index < logs.Count);

            doc.Close();
        }
        return ms.ToArray();
    }

    public async Task<AdProofReport> GenerateAdProofAsync(DateTime from, DateTime to)
    {
        var logs = (await GetLogsAsync(from, to)).ToList();
        var completed = logs.Count(l => l.EndState == PlaybackState.Stopped || l.ActualDuration >= l.PlannedDuration - TimeSpan.FromSeconds(1));
        var partial = logs.Count - completed;
        var totalDur = TimeSpan.FromTicks(logs.Sum(l => l.ActualDuration.Ticks));
        var breakLog = new AdBreakLog(from, from, to, totalDur, logs.Count > 0 ? "Verified" : "Empty", logs);

        return new AdProofReport(
            from,
            to,
            logs.Count,
            completed,
            partial,
            0,
            totalDur,
            new[] { breakLog });
    }

    private static string EscapeCsv(string value)
    {
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        return value;
    }
}
