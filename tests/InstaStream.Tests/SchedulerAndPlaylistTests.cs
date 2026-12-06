using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using InstaStream.Data.Repositories;
using InstaStream.Engine.Graphics;
using InstaStream.Engine.Playback;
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

    [Fact]
    public async Task BroadcastSchedulerService_DoesNotDoubleFire_AfterExceeding2048Occurrences()
    {
        using var scheduler = new BroadcastSchedulerService(TimeZoneInfo.Utc);
        var ad = new AdBreak
        {
            Id = Guid.NewGuid(),
            Name = "Every Minute Spot",
            Interval = TimeSpan.FromMinutes(1),
            MaxDuration = TimeSpan.FromSeconds(15),
            IsEnabled = true
        };
        await scheduler.LoadAdBreaksAsync(new[] { ad });

        int firedCount = 0;
        scheduler.AdBreakTriggered += (_, _) => firedCount++;

        var startUtc = new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc);
        for (int minute = 0; minute < 2100; minute++)
        {
            var tickUtc = startUtc.AddMinutes(minute);
            scheduler.EvaluateAtUtc(tickUtc);
            // Re-evaluate 1 second later (inside the 2s lookback window) across the 2048 prune boundary.
            if (minute >= 2045)
            {
                scheduler.EvaluateAtUtc(tickUtc.AddSeconds(1));
            }
        }

        Assert.Equal(2100, firedCount);
    }

    [Fact]
    public async Task FFmpegPlaybackEngine_ConcurrentTransitionsAndAutoFill_DoNotDeadlockOrError()
    {
        var factory = new StubVideoDecoderFactory();
        using var engine = new FFmpegPlaybackEngine(decoderFactory: factory);
        var errors = new List<string>();
        engine.ErrorOccurred += (_, msg) => errors.Add(msg);

        static Playlist BuildPlaylist(string name, string prefix, int count) => new()
        {
            Name = name,
            AutoPlayNext = true,
            Items = Enumerable.Range(1, count).Select(i => new PlaylistItem
            {
                Order = i - 1,
                MediaItem = new MediaItem
                {
                    Id = Guid.NewGuid(),
                    Name = $"{prefix}_{i}",
                    FilePath = $"{prefix}_{i}.stub",
                    MediaType = MediaType.Video,
                    Duration = TimeSpan.FromMilliseconds(40),
                    FrameRate = 25.0
                }
            }).ToList()
        };

        var mainPlaylist = BuildPlaylist("Main", "Clip", 2);
        var fillerPlaylist = BuildPlaylist("Filler", "Filler", 1);

        int autoFillRuns = 0;
        engine.AutoFillHandler = async () =>
        {
            if (Interlocked.Increment(ref autoFillRuns) != 1) return false;
            await engine.LoadPlaylistAsync(fillerPlaylist);
            await engine.SeekToItemAsync(0);
            return true;
        };

        Assert.True(await engine.LoadPlaylistAsync(mainPlaylist));
        Assert.True(await engine.PlayAsync());

        // Trigger overlapping transitions and auto-fill without deadlocking.
        var transitions = Task.WhenAll(
            engine.NextAsync(),
            engine.NextAsync(),
            Task.Delay(60).ContinueWith(_ => engine.StopAsync()).Unwrap());

        var completed = await Task.WhenAny(transitions, Task.Delay(5000));
        Assert.Same(transitions, completed);
        await transitions;

        Assert.Empty(errors);
        Assert.Equal(PlaybackState.Stopped, engine.State);
    }

    [Fact]
    public async Task SkiaCGOverlayEngine_ComposeFrame_DrawsVectorOverlayWhenScaledWithoutMediaOverlay()
    {
        using var cg = new SkiaCGOverlayEngine();
        await cg.InitializeAsync(320, 180, 25.0);
        cg.IsClockEnabled = true;

        using var input = VideoFrame.AllocateBgra32(160, 90, TimeSpan.Zero, TimeSpan.FromMilliseconds(40), clearBuffer: true);
        using var composed = cg.ComposeFrame(input, AspectRatioMode.Letterbox);

        Assert.NotNull(composed);
        Assert.Equal(320, composed!.Width);
        Assert.Equal(180, composed.Height);

        int[] pixels = new int[320 * 180];
        Marshal.Copy(composed.Data, pixels, 0, pixels.Length);
        bool hasDrawnPixel = pixels.Any(px => (px & 0x00FFFFFF) != 0);
        Assert.True(hasDrawnPixel);
    }

    private sealed class StubVideoDecoderFactory : IMediaDecoderFactory
    {
        public IMediaDecoder CreateDecoder(string filePath) => new StubVideoDecoder();
    }

    private sealed class StubVideoDecoder : IMediaDecoder
    {
        private int _framesLeft;
        public bool HasVideo => true;
        public bool HasAudio => false;
        public TimeSpan Duration => TimeSpan.FromMilliseconds(40);
        public TimeSpan Position => TimeSpan.Zero;
        public bool IsEndOfStream => _framesLeft <= 0;

        public bool CanHandle(string filePath) => true;

        public Task<MediaMetadata> ReadMetadataAsync(string filePath) =>
            Task.FromResult(new MediaMetadata(Duration, 160, 90, 25.0, "Stub", null, 1024));

        public Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default)
        {
            _framesLeft = 2;
            return Task.FromResult(true);
        }

        public Task<IFrame?> ReadNextFrameAsync(CancellationToken cancellationToken = default)
        {
            if (_framesLeft-- <= 0) return Task.FromResult<IFrame?>(null);
            IFrame frame = VideoFrame.AllocateBgra32(160, 90, TimeSpan.Zero, TimeSpan.FromMilliseconds(20));
            return Task.FromResult<IFrame?>(frame);
        }

        public Task<bool> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
        {
            _framesLeft = 2;
            return Task.FromResult(true);
        }

        public void Close() { }
        public void Dispose() { }
    }
}
