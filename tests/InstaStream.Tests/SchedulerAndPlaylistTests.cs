using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Data.Repositories;
using InstaStream.Engine.Scheduling;
using InstaStream.Engine.Services;
using Xunit;

namespace InstaStream.Tests;

public sealed class SchedulerAndPlaylistTests : IDisposable
{
    private readonly string _tempDir;

    public SchedulerAndPlaylistTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "InstaStreamSchedTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task BroadcastSchedulerService_TriggersDueEntryOnce_AndDetectsOverlap()
    {
        using var scheduler = new BroadcastSchedulerService(TimeZoneInfo.Utc);
        var baseUtc = new DateTime(2026, 12, 6, 14, 0, 0, DateTimeKind.Utc);

        var entryA = new ScheduleEntry
        {
            Id = Guid.NewGuid(),
            Name = "News Top of Hour",
            StartTime = baseUtc,
            EndTime = baseUtc.AddMinutes(15),
            IsActive = true,
            Priority = 10
        };
        var entryB = new ScheduleEntry
        {
            Id = Guid.NewGuid(),
            Name = "Overlapping Show",
            StartTime = baseUtc.AddMinutes(10),
            EndTime = baseUtc.AddMinutes(30),
            IsActive = true,
            Priority = 5
        };

        await scheduler.LoadScheduleAsync(new[] { entryA, entryB });
        var occ = ScheduleRecurrenceHelper.GetNextOccurrenceUtc(entryA, baseUtc.AddSeconds(-1), TimeZoneInfo.Utc);
        Assert.Equal(baseUtc, occ);

        int firedCount = 0;
        scheduler.ScheduleTriggered += (_, e) =>
        {
            if (e.Id == entryA.Id) firedCount++;
        };

        scheduler.EvaluateAtUtc(baseUtc);
        scheduler.EvaluateAtUtc(baseUtc.AddSeconds(1));
        Assert.Equal(1, firedCount);

        var futureUtc = DateTime.UtcNow.AddHours(2);
        await scheduler.LoadScheduleAsync(new[]
        {
            new ScheduleEntry { Id = Guid.NewGuid(), Name = "Future A", StartTime = futureUtc, EndTime = futureUtc.AddMinutes(20), IsActive = true },
            new ScheduleEntry { Id = Guid.NewGuid(), Name = "Future B", StartTime = futureUtc.AddMinutes(10), EndTime = futureUtc.AddMinutes(30), IsActive = true }
        });
        var conflicts = (await scheduler.CheckConflictsAsync()).ToList();
        Assert.Single(conflicts);
    }

    [Fact]
    public void ScheduleRecurrenceHelper_RespectsAllowedDays()
    {
        var friday = new DateTime(2026, 12, 4, 18, 30, 0, DateTimeKind.Utc);
        var entry = new ScheduleEntry
        {
            Name = "Sunday Program",
            StartTime = friday,
            IsActive = true,
            IsRecurring = true,
            RecurrenceDays = new[] { DayOfWeek.Sunday }
        };

        var next = ScheduleRecurrenceHelper.GetNextOccurrenceUtc(entry, friday, TimeZoneInfo.Utc);
        Assert.NotNull(next);
        Assert.Equal(DayOfWeek.Sunday, next!.Value.DayOfWeek);
        Assert.Equal(new TimeSpan(18, 30, 0), next.Value.TimeOfDay);
    }

    [Fact]
    public async Task PlaylistXmlSerializer_RoundTripsClipMetadata()
    {
        string xmlPath = Path.Combine(_tempDir, "rundown.xml");
        var playlist = new Playlist
        {
            Name = "Evening News",
            Loop = true,
            AutoPlayNext = true,
            Items = new[]
            {
                new PlaylistItem
                {
                    Order = 0,
                    Transition = TransitionType.Dissolve,
                    TransitionDuration = TimeSpan.FromMilliseconds(750),
                    FixedStartTime = new TimeSpan(20, 0, 0),
                    MediaItem = new MediaItem
                    {
                        Name = "Opener",
                        FilePath = @"D:\Media\opener.mp4",
                        MediaType = MediaType.Video,
                        Duration = TimeSpan.FromMinutes(2),
                        InPoint = TimeSpan.FromSeconds(5),
                        OutPoint = TimeSpan.FromSeconds(95),
                        HasValidOutPoint = true,
                        AudioTrack = AudioTrackSelection.Track2,
                        AudioGainDb = -3.5,
                        AspectRatioMode = AspectRatioMode.Crop
                    }
                }
            }.ToList()
        };

        await PlaylistXmlSerializer.SaveAsync(xmlPath, playlist);
        var (loaded, _) = await PlaylistXmlSerializer.LoadAsync(xmlPath);

        Assert.Equal("Evening News", loaded.Name);
        Assert.True(loaded.Loop);
        var item = Assert.Single(loaded.Items);
        Assert.Equal(TransitionType.Dissolve, item.Transition);
        Assert.Equal(new TimeSpan(20, 0, 0), item.FixedStartTime);
        Assert.Equal(TimeSpan.FromSeconds(5), item.MediaItem!.InPoint);
        Assert.Equal(TimeSpan.FromSeconds(95), item.MediaItem.OutPoint);
        Assert.True(item.MediaItem.HasValidOutPoint);
        Assert.Equal(AudioTrackSelection.Track2, item.MediaItem.AudioTrack);
        Assert.Equal(-3.5, item.MediaItem.AudioGainDb, 3);
    }

    [Fact]
    public async Task MediaScannerService_ScanBatchAsync_PreservesOrderAndReportsProgress()
    {
        var scanner = new MediaScannerService();
        var paths = new List<string>();
        for (int i = 0; i < 6; i++)
        {
            var p = Path.Combine(_tempDir, $"frame_{i}.png");
            await File.WriteAllBytesAsync(p, new byte[] { 137, 80, 78, 71 });
            paths.Add(p);
        }

        int reports = 0;
        var progress = new Progress<(int Completed, int Total, string FileName)>(p =>
        {
            System.Threading.Interlocked.Increment(ref reports);
            Assert.Equal(6, p.Total);
        });

        var items = await scanner.ScanBatchAsync(paths, analyzeLoudness: false, maxConcurrency: 2, progress: progress);

        Assert.Equal(6, items.Count);
        for (int i = 0; i < 6; i++)
        {
            Assert.Equal($"frame_{i}", items[i].Name);
        }
    }
}
