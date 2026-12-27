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
using InstaStream.Engine.Output;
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

    [Fact]
    public async Task SkiaCGOverlayEngine_InPlaceLogoBug_BlendsWithoutSkSurfaceAllocation()
    {
        string logoPath = Path.Combine(_tempDir, "logo.png");
        using (var bmp = new SkiaSharp.SKBitmap(64, 64, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Unpremul))
        {
            bmp.Erase(new SkiaSharp.SKColor(255, 128, 0, 255));
            using var img = SkiaSharp.SKImage.FromBitmap(bmp);
            using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(logoPath, data.ToArray());
        }

        using var cg = new SkiaCGOverlayEngine();
        await cg.InitializeAsync(320, 180, 25.0);
        cg.LogoImagePath = logoPath;
        cg.LogoCorner = BugCorner.TopRight;
        cg.LogoOpacity = 0.9;
        cg.IsLogoEnabled = true;

        using var frame = VideoFrame.AllocateBgra32(320, 180, TimeSpan.Zero, TimeSpan.FromMilliseconds(40), clearBuffer: true);
        var result = cg.ComposeOrApplyInPlace(frame, AspectRatioMode.Letterbox, null, 1.0, TransitionType.Cut, out var allocated);

        Assert.Null(allocated);
        Assert.Same(frame, result);

        int[] pixels = new int[320 * 180];
        Marshal.Copy(frame.Data, pixels, 0, pixels.Length);
        bool hasLogoPixel = pixels.Any(px => (px & 0x00FFFFFF) != 0);
        Assert.True(hasLogoPixel);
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

    [Fact]
    public async Task FFmpegPlaybackEngine_SkipsVideoRenderWhenBehind_WhileStillPumpingAudioAndPoolingFrames()
    {
        for (int i = 0; i < 4; i++)
        {
            using var af = AudioFrame.AllocateFloat32(48000, 2, 960, TimeSpan.Zero, TimeSpan.FromMilliseconds(20), clearBuffer: false);
            Assert.NotEqual(IntPtr.Zero, af.Data);
        }

        var factory = new LaggingAvDecoderFactory();
        var slowOut = new SlowOutputStub(delayMs: 55);
        using var engine = new FFmpegPlaybackEngine(outputDevice: slowOut, decoderFactory: factory);

        var playlist = new Playlist
        {
            Name = "Catchup",
            AutoPlayNext = false,
            Items =
            {
                new PlaylistItem
                {
                    Order = 0,
                    MediaItem = new MediaItem
                    {
                        Id = Guid.NewGuid(),
                        Name = "LagClip",
                        FilePath = "lag.stub",
                        MediaType = MediaType.Video,
                        Duration = TimeSpan.FromMilliseconds(400),
                        FrameRate = 25.0
                    }
                }
            }
        };

        int audioFramesDelivered = 0;
        engine.AudioFrameReady += (_, _) => Interlocked.Increment(ref audioFramesDelivered);

        var completedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.PlaylistCompleted += (_, _) => completedTcs.TrySetResult();

        Assert.True(await engine.LoadPlaylistAsync(playlist));
        Assert.True(await engine.PlayAsync());

        await Task.WhenAny(completedTcs.Task, Task.Delay(3000));
        await engine.StopAsync();

        // All audio frames must still be pumped even when slow video output forces catch-up skips
        Assert.Equal(20, audioFramesDelivered);
        Assert.True(slowOut.FramesWritten < 10, $"Expected catch-up skips (<10 rendered frames), got {slowOut.FramesWritten}.");
    }

    private sealed class SlowOutputStub : IOutputDevice
    {
        private readonly int _delayMs;
        public int FramesWritten { get; private set; }
        public SlowOutputStub(int delayMs) => _delayMs = delayMs;
        public string Name => "SlowStub";
        public OutputMode Mode => OutputMode.Simulated;
        public bool IsConnected => true;
        public bool IsRunning { get; private set; }
        public event EventHandler<string>? StatusChanged { add { } remove { } }
        public event EventHandler<string>? ErrorOccurred { add { } remove { } }
        public event EventHandler<int>? DroppedFrames { add { } remove { } }
        public event EventHandler<int>? LateFrames { add { } remove { } }
        public Task<bool> InitializeAsync(ChannelSettings settings) => Task.FromResult(true);
        public Task StartAsync() { IsRunning = true; return Task.CompletedTask; }
        public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }
        public async Task<bool> WriteFrameAsync(IFrame frame)
        {
            FramesWritten++;
            await Task.Delay(_delayMs).ConfigureAwait(false);
            return true;
        }
        public Task<bool> WriteAudioAsync(IAudioFrame audioFrame) => Task.FromResult(true);
        public Task<OutputStatistics> GetStatisticsAsync() => Task.FromResult(new OutputStatistics(FramesWritten, 0, 0, 0, 0, 25, 0, 0));
        public void ConfigureFillKey(bool enable, int fillIndex, int keyIndex) { }
        public void Dispose() { }
    }

    private sealed class LaggingAvDecoderFactory : IMediaDecoderFactory
    {
        public IMediaDecoder CreateDecoder(string filePath) => new LaggingAvDecoder();
    }

    private sealed class LaggingAvDecoder : IMediaDecoder
    {
        private int _videoIdx;
        private int _audioIdx;
        private const int TotalVideoFrames = 10;
        private const int TotalAudioFrames = 20;

        public bool HasVideo => true;
        public bool HasAudio => true;
        public int AudioSampleRate => 48000;
        public int AudioChannels => 2;
        public TimeSpan Duration => TimeSpan.FromMilliseconds(400);
        public TimeSpan Position => TimeSpan.FromMilliseconds(_videoIdx * 40);
        public bool IsEndOfStream => _videoIdx >= TotalVideoFrames;

        public bool CanHandle(string filePath) => true;
        public Task<MediaMetadata> ReadMetadataAsync(string filePath) =>
            Task.FromResult(new MediaMetadata(Duration, 160, 90, 25.0, "Stub", "PCM", 1024));
        public Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default)
        {
            _videoIdx = 0;
            _audioIdx = 0;
            return Task.FromResult(true);
        }
        public Task<IFrame?> ReadNextFrameAsync(CancellationToken cancellationToken = default)
        {
            if (_videoIdx >= TotalVideoFrames) return Task.FromResult<IFrame?>(null);
            var ts = TimeSpan.FromMilliseconds(_videoIdx * 40);
            _videoIdx++;
            IFrame frame = VideoFrame.AllocateBgra32(160, 90, ts, TimeSpan.FromMilliseconds(40), _videoIdx, clearBuffer: false);
            return Task.FromResult<IFrame?>(frame);
        }
        public Task<IAudioFrame?> ReadNextAudioFrameAsync(CancellationToken cancellationToken = default)
        {
            if (_audioIdx >= TotalAudioFrames) return Task.FromResult<IAudioFrame?>(null);
            var ts = TimeSpan.FromMilliseconds(_audioIdx * 20);
            _audioIdx++;
            IAudioFrame af = AudioFrame.AllocateFloat32(48000, 2, 960, ts, TimeSpan.FromMilliseconds(20), _audioIdx, clearBuffer: false);
            return Task.FromResult<IAudioFrame?>(af);
        }
        public Task<bool> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void Close() { }
        public void Dispose() { }
    }

    [Fact]
    public void RealTimePriority_TimerWaitsAndCancels_AndBoostRestores()
    {
        RealTimePriority.DisableProcessPowerThrottling();

        using (RealTimePriority.BoostCurrentThread("Pro Audio", ThreadPriority.AboveNormal))
        {
            Assert.Equal(ThreadPriority.AboveNormal, Thread.CurrentThread.Priority);
        }

        using var timer = RealTimePriority.CreateWaitTimer();
        using var cts = new CancellationTokenSource(40);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        timer.Wait(TimeSpan.FromSeconds(5), cts.Token);
        sw.Stop();
        Assert.True(cts.IsCancellationRequested);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Expected early cancel, waited {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void FramePools_TrimAndConvertPcm24AndPcm32Int()
    {
        for (int i = 0; i < 6; i++)
        {
            using var vf = VideoFrame.AllocateBgra32(16 + i, 16, TimeSpan.Zero, TimeSpan.FromMilliseconds(40), clearBuffer: false);
            Assert.NotEqual(IntPtr.Zero, vf.Data);
        }
        for (int i = 0; i < 10; i++)
        {
            using var af = AudioFrame.AllocateFloat32(48000, 2, 128 + i, TimeSpan.Zero, TimeSpan.FromMilliseconds(10), clearBuffer: false);
            Assert.NotEqual(IntPtr.Zero, af.Data);
        }
        VideoFrame.TrimPool();
        AudioFrame.TrimPool();

        // 24-bit signed PCM: +0x400000 (+0.5) and -0x400000 (-0.5)
        byte[] pcm24 = { 0x00, 0x00, 0x40, 0x00, 0x00, 0xC0 };
        var ptr24 = Marshal.AllocHGlobal(pcm24.Length);
        try
        {
            Marshal.Copy(pcm24, 0, ptr24, pcm24.Length);
            using var af24 = AudioFrame.AllocateFloat32(48000, 2, 1, TimeSpan.Zero, TimeSpan.Zero, clearBuffer: true);
            af24.CopyFromPcm24ToFloat(ptr24, pcm24.Length);
            float[] out24 = new float[2];
            Marshal.Copy(af24.Data, out24, 0, 2);
            Assert.InRange(out24[0], 0.499f, 0.501f);
            Assert.InRange(out24[1], -0.501f, -0.499f);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr24);
        }

        // 32-bit signed integer PCM: int.MaxValue / 2 (~0.5) and int.MinValue / 2 (-0.5)
        int[] pcm32 = { 1073741824, -1073741824 };
        var ptr32 = Marshal.AllocHGlobal(pcm32.Length * 4);
        try
        {
            Marshal.Copy(pcm32, 0, ptr32, pcm32.Length);
            using var af32 = AudioFrame.AllocateFloat32(48000, 2, 1, TimeSpan.Zero, TimeSpan.Zero, clearBuffer: true);
            af32.CopyFromPcm32IntToFloat(ptr32, pcm32.Length * 4);
            float[] out32 = new float[2];
            Marshal.Copy(af32.Data, out32, 0, 2);
            Assert.InRange(out32[0], 0.499f, 0.501f);
            Assert.InRange(out32[1], -0.501f, -0.499f);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr32);
        }
    }

    [Fact]
    public async Task SimulatedOutputDevice_SkipsPreviewCopyWhenMinimizedWithoutFullscreen()
    {
        using var output = new SimulatedOutputDevice();
        await output.StartAsync();
        output.IsMainWindowMinimized = true;
        output.IsFullscreenActive = false;

        int previewEvents = 0;
        output.PreviewBitmapChanged += (_, _) => Interlocked.Increment(ref previewEvents);

        using var frame = VideoFrame.AllocateBgra32(1920, 1080, TimeSpan.Zero, TimeSpan.FromMilliseconds(40), clearBuffer: false);
        Assert.True(await output.WriteFrameAsync(frame));
        Assert.Equal(1, output.FramesOutput);
        Assert.Equal(0, previewEvents);
    }

    [Fact]
    public async Task FFmpegPlaybackEngine_LiveSeekWhilePlaying_ContinuesCleanlyWithoutRace()
    {
        var factory = new SeekableAvDecoderFactory();
        var outDev = new SlowOutputStub(delayMs: 0);
        using var engine = new FFmpegPlaybackEngine(outputDevice: outDev, decoderFactory: factory);

        var playlist = new Playlist
        {
            Name = "LiveSeek",
            AutoPlayNext = false,
            Items =
            {
                new PlaylistItem
                {
                    Order = 0,
                    MediaItem = new MediaItem
                    {
                        Id = Guid.NewGuid(),
                        Name = "SeekClip",
                        FilePath = "seek.stub",
                        MediaType = MediaType.Video,
                        Duration = TimeSpan.FromSeconds(10),
                        FrameRate = 25.0
                    }
                }
            }
        };

        var errors = new List<string>();
        engine.ErrorOccurred += (_, msg) => errors.Add(msg);

        Assert.True(await engine.LoadPlaylistAsync(playlist));
        Assert.True(await engine.PlayAsync());
        await Task.Delay(80);
        await engine.SeekAsync(TimeSpan.FromSeconds(4));
        await Task.Delay(80);
        Assert.True(engine.Position >= TimeSpan.FromSeconds(3.9), $"Expected position near 4s after seek, got {engine.Position}.");
        await engine.PauseAsync();
        await engine.PlayAsync();
        await Task.Delay(60);
        await engine.StopAsync();
        Assert.Empty(errors);
    }

    [Fact]
    public async Task SkiaCGOverlayEngine_CachedVectorOverlay_RendersIdenticallyAcrossFrames()
    {
        using var cg = new SkiaCGOverlayEngine();
        await cg.InitializeAsync(320, 180, 25.0);
        cg.IsClockEnabled = true;
        cg.ClockFormat = "'12:00:00'";
        cg.IsLowerThirdEnabled = true;
        cg.LowerThirdTitle = "LIVE";
        cg.LowerThirdSubtitle = "TEST";

        using var f1 = VideoFrame.AllocateBgra32(320, 180, TimeSpan.Zero, TimeSpan.FromMilliseconds(40), clearBuffer: true);
        using var f2 = VideoFrame.AllocateBgra32(320, 180, TimeSpan.Zero, TimeSpan.FromMilliseconds(40), clearBuffer: true);
        cg.ComposeOrApplyInPlace(f1, AspectRatioMode.Letterbox, null, 1.0, TransitionType.Cut, out var alloc1);
        cg.ComposeOrApplyInPlace(f2, AspectRatioMode.Letterbox, null, 1.0, TransitionType.Cut, out var alloc2);
        Assert.Null(alloc1);
        Assert.Null(alloc2);

        int[] p1 = new int[320 * 180];
        int[] p2 = new int[320 * 180];
        Marshal.Copy(f1.Data, p1, 0, p1.Length);
        Marshal.Copy(f2.Data, p2, 0, p2.Length);
        Assert.Contains(p1, px => (px & 0x00FFFFFF) != 0);
        Assert.Equal(p1, p2);
    }

    [Fact]
    public async Task NAudioOutput_HandlesMixedSampleRatesAndStopWithoutThrowing()
    {
        using var audio = new NAudioOutput();
        await audio.InitializeAsync(48000, 2);
        await audio.StartAsync();

        using var f48 = AudioFrame.AllocateFloat32(48000, 2, 960, TimeSpan.Zero, TimeSpan.FromMilliseconds(20), clearBuffer: true);
        using var f44 = AudioFrame.AllocateFloat32(44100, 1, 882, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(20), clearBuffer: true);
        await audio.WriteAsync(f48);
        await audio.WriteAsync(f44);
        audio.ClearBuffer();
        await audio.StopAsync();
    }

    [Fact]
    public async Task FFmpegPlaybackEngine_ReanchorsOnLargePtsJump_WithoutStalling()
    {
        var factory = new PtsJumpDecoderFactory();
        var outDev = new SlowOutputStub(delayMs: 0);
        using var engine = new FFmpegPlaybackEngine(outputDevice: outDev, decoderFactory: factory);

        var playlist = new Playlist
        {
            Name = "PtsJump",
            AutoPlayNext = false,
            Items =
            {
                new PlaylistItem
                {
                    Order = 0,
                    MediaItem = new MediaItem
                    {
                        Id = Guid.NewGuid(),
                        Name = "JumpClip",
                        FilePath = "jump.stub",
                        MediaType = MediaType.Video,
                        Duration = TimeSpan.FromSeconds(10),
                        FrameRate = 25.0
                    }
                }
            }
        };

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.PlaylistCompleted += (_, _) => done.TrySetResult();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(await engine.LoadPlaylistAsync(playlist));
        Assert.True(await engine.PlayAsync());
        var finished = await Task.WhenAny(done.Task, Task.Delay(2500));
        sw.Stop();
        await engine.StopAsync();

        Assert.Same(done.Task, finished);
        // 5 frames * 40ms with a +5s PTS jump between frame 2 and 3 must finish near ~200ms, not wait 5s.
        Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected PTS jump re-anchor, took {sw.ElapsedMilliseconds} ms.");
        Assert.Equal(5, outDev.FramesWritten);
    }

    private sealed class PtsJumpDecoderFactory : IMediaDecoderFactory
    {
        public IMediaDecoder CreateDecoder(string filePath) => new PtsJumpDecoder();
    }

    private sealed class PtsJumpDecoder : IMediaDecoder
    {
        private static readonly long[] PtsMs = { 0, 40, 5040, 5080, 5120 };
        private int _idx;
        public bool HasVideo => true;
        public bool HasAudio => false;
        public TimeSpan Duration => TimeSpan.FromSeconds(10);
        public TimeSpan Position => TimeSpan.Zero;
        public bool IsEndOfStream => _idx > PtsMs.Length;
        public bool CanHandle(string filePath) => true;
        public Task<MediaMetadata> ReadMetadataAsync(string filePath) =>
            Task.FromResult(new MediaMetadata(Duration, 160, 90, 25.0, "Stub", null, 1024));
        public Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default) { _idx = 0; return Task.FromResult(true); }
        public Task<IFrame?> ReadNextFrameAsync(CancellationToken cancellationToken = default)
        {
            if (_idx >= PtsMs.Length) { _idx = PtsMs.Length + 1; return Task.FromResult<IFrame?>(null); }
            var f = VideoFrame.AllocateBgra32(160, 90, TimeSpan.FromMilliseconds(PtsMs[_idx++]), TimeSpan.FromMilliseconds(40), _idx, clearBuffer: false);
            return Task.FromResult<IFrame?>(f);
        }
        public Task<bool> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void Close() { }
        public void Dispose() { }
    }

    private sealed class SeekableAvDecoderFactory : IMediaDecoderFactory
    {
        public IMediaDecoder CreateDecoder(string filePath) => new SeekableAvDecoder();
    }

    private sealed class SeekableAvDecoder : IMediaDecoder
    {
        private TimeSpan _pos;
        private TimeSpan _audioPos;
        public bool HasVideo => true;
        public bool HasAudio => true;
        public int AudioSampleRate => 48000;
        public int AudioChannels => 2;
        public TimeSpan Duration => TimeSpan.FromSeconds(10);
        public TimeSpan Position => _pos;
        public bool IsEndOfStream => _pos >= Duration;
        public bool CanHandle(string filePath) => true;
        public Task<MediaMetadata> ReadMetadataAsync(string filePath) =>
            Task.FromResult(new MediaMetadata(Duration, 160, 90, 25.0, "Stub", "PCM", 1024));
        public Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default)
        {
            _pos = TimeSpan.Zero;
            _audioPos = TimeSpan.Zero;
            return Task.FromResult(true);
        }
        public Task<IFrame?> ReadNextFrameAsync(CancellationToken cancellationToken = default)
        {
            if (_pos >= Duration) return Task.FromResult<IFrame?>(null);
            var f = VideoFrame.AllocateBgra32(160, 90, _pos, TimeSpan.FromMilliseconds(40), clearBuffer: false);
            _pos += TimeSpan.FromMilliseconds(40);
            return Task.FromResult<IFrame?>(f);
        }
        public Task<IAudioFrame?> ReadNextAudioFrameAsync(CancellationToken cancellationToken = default)
        {
            if (_audioPos >= Duration) return Task.FromResult<IAudioFrame?>(null);
            var a = AudioFrame.AllocateFloat32(48000, 2, 960, _audioPos, TimeSpan.FromMilliseconds(20), clearBuffer: false);
            _audioPos += TimeSpan.FromMilliseconds(20);
            return Task.FromResult<IAudioFrame?>(a);
        }
        public Task<bool> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
        {
            _pos = position;
            _audioPos = position;
            return Task.FromResult(true);
        }
        public void Close() { }
        public void Dispose() { }
    }

    [Fact]
    public void BroadcastOptimizerService_DetectsHeavyClips_BuildsArgs_AndProtectsActiveCacheFiles()
    {
        var cacheDir = Path.Combine(_tempDir, "cache");
        using var opt = new BroadcastOptimizerService(cacheDir);

        var ok1080i50 = new MediaItem { FilePath = @"C:\m\news.mp4", MediaType = MediaType.Video, Width = 1920, Height = 1080, FrameRate = 25.0 };
        var big4k = new MediaItem { FilePath = @"C:\m\drone.mp4", MediaType = MediaType.Video, Width = 3840, Height = 2160, FrameRate = 25.0 };
        var highFps = new MediaItem { FilePath = @"C:\m\sports.mp4", MediaType = MediaType.Video, Width = 1920, Height = 1080, FrameRate = 59.94 };
        var mkv = new MediaItem { FilePath = @"C:\m\movie.mkv", MediaType = MediaType.Video, Width = 1920, Height = 1080, FrameRate = 25.0 };
        var audio = new MediaItem { FilePath = @"C:\m\song.mp3", MediaType = MediaType.Audio };
        var stream = new MediaItem { FilePath = "ndi://CAM1", MediaType = MediaType.LiveInput, Width = 3840, Height = 2160, FrameRate = 60.0 };

        Assert.False(BroadcastOptimizerService.NeedsOptimization(ok1080i50, 1920, 1080, 25.0));
        Assert.True(BroadcastOptimizerService.NeedsOptimization(big4k, 1920, 1080, 25.0));
        Assert.True(BroadcastOptimizerService.NeedsOptimization(highFps, 1920, 1080, 25.0));
        Assert.True(BroadcastOptimizerService.NeedsOptimization(mkv, 1920, 1080, 25.0));
        Assert.False(BroadcastOptimizerService.NeedsOptimization(audio, 1920, 1080, 25.0));
        Assert.False(BroadcastOptimizerService.NeedsOptimization(stream, 1920, 1080, 25.0));

        var args = BroadcastOptimizerService.BuildFfmpegArgs(@"C:\m\in.mkv", @"C:\c\out.part.mp4", 1920, 1080, 25.0);
        Assert.Contains("-threads 2", args);
        Assert.Contains("scale=1920:1080", args);
        Assert.Contains("fps=25", args);
        Assert.Contains("-c:v libx264", args);
        Assert.Contains("-ar 48000", args);
        Assert.Contains("+faststart", args);

        var p1 = opt.GetCacheOutputPath(@"C:\m\drone.mp4", 1920, 1080, 25.0);
        var p2 = opt.GetCacheOutputPath(@"C:\m\drone.mp4", 1920, 1080, 25.0);
        var p3 = opt.GetCacheOutputPath(@"C:\m\drone.mp4", 1280, 720, 50.0);
        Assert.Equal(p1, p2);
        Assert.NotEqual(p1, p3);

        Directory.CreateDirectory(cacheDir);
        var kept = Path.Combine(cacheDir, "active_111.mp4");
        var unused = Path.Combine(cacheDir, "old_222.mp4");
        File.WriteAllText(kept, "keep");
        File.WriteAllText(unused, "delete");
        Assert.True(opt.IsInCache(kept));

        int deleted = opt.ClearCache(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { kept });
        Assert.Equal(1, deleted);
        Assert.True(File.Exists(kept));
        Assert.False(File.Exists(unused));
    }
}
