using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using InstaStream.Engine.Output;
using InstaStream.Engine.Playback;
using InstaStream.UI.Services;
using InstaStream.UI.ViewModels;
using Xunit;

namespace InstaStream.Tests;

public sealed class UiAndUpdaterTests : IDisposable
{
    private readonly string _tempDir;

    public UiAndUpdaterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "InstaStreamUiTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class MockHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }

    [Fact]
    public async Task AppUpdateService_ChecksReleaseAndRejectsMismatchedSha256()
    {
        byte[] payload = Encoding.UTF8.GetBytes("fake-installer-payload");
        string realSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        string wrongSha = new string('0', 64);

        string releaseJson = $$"""
        {
          "tag_name": "v1.0.5",
          "name": "Insta Stream v1.0.5",
          "body": "Release notes",
          "html_url": "https://github.com/RawazAziz/Insta-Stream/releases/tag/v1.0.5",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "InstaStreamSetup-1.0.5-x64.exe",
              "browser_download_url": "https://example.test/InstaStreamSetup-1.0.5-x64.exe",
              "size": {{payload.Length}},
              "digest": "sha256:{{wrongSha}}"
            }
          ]
        }
        """;

        using var http = new HttpClient(new MockHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("latest", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload)
            };
        }));

        var svc = new AppUpdateService(http, "https://example.test/releases/latest", new Version(1, 0, 4, 0));
        var info = await svc.CheckForUpdateAsync();

        Assert.True(info.UpdateAvailable);
        Assert.Equal("v1.0.5", info.TagName);
        Assert.Equal(wrongSha, info.ExpectedSha256);

        await Assert.ThrowsAsync<InvalidDataException>(() => svc.DownloadInstallerAsync(info));

        // Now verify valid SHA succeeds cleanly
        var validInfo = info with { ExpectedSha256 = realSha };
        string downloadedPath = await svc.DownloadInstallerAsync(validInfo);
        Assert.True(File.Exists(downloadedPath));
        try { Directory.Delete(Path.GetDirectoryName(downloadedPath)!, recursive: true); } catch { }
    }

    [Fact]
    public async Task MainWindowViewModel_MultiSelectDurationAndCopyPaste_WorkCorrectly()
    {
        using var playback = new FFmpegPlaybackEngine();
        using var output = new SimulatedOutputDevice();
        var vm = new MainWindowViewModel(playback, output);
        try
        {
            var fileA = Path.Combine(_tempDir, "clipA.mp4");
            var fileB = Path.Combine(_tempDir, "clipB.mp4");
            await File.WriteAllBytesAsync(fileA, new byte[] { 1 });
            await File.WriteAllBytesAsync(fileB, new byte[] { 2 });

            var vmA = new PlaylistItemViewModel(new MediaItem
            {
                Name = "Clip A",
                FilePath = fileA,
                Duration = TimeSpan.FromMinutes(25),
                InPoint = TimeSpan.FromMinutes(5),
                OutPoint = TimeSpan.FromMinutes(25),
                HasValidOutPoint = true
            }, index: 0);
            var vmB = new PlaylistItemViewModel(new MediaItem
            {
                Name = "Clip B",
                FilePath = fileB,
                Duration = TimeSpan.FromMinutes(20)
            }, index: 1);
            var vmLive = new PlaylistItemViewModel(new MediaItem
            {
                Name = "Live Feed",
                FilePath = "ndi://STUDIO-CAM-1",
                MediaType = MediaType.LiveInput,
                Duration = TimeSpan.Zero
            }, index: 2);

            vm.PlaylistItems.Add(vmA);
            vm.PlaylistItems.Add(vmB);
            vm.PlaylistItems.Add(vmLive);

            // Single selection clears multi-select duration pill
            vm.SetSelectedItems(new[] { vmA });
            Assert.Equal(string.Empty, vm.SelectedCountBadge);

            // Two trimmed clips: 20m + 20m = 00:40:00
            vm.SetSelectedItems(new[] { vmA, vmB });
            Assert.Equal("2 SELECTED • 00:40:00", vm.SelectedCountBadge);

            // Including unbounded live stream appends + LIVE
            vm.SetSelectedItems(new[] { vmA, vmB, vmLive });
            Assert.Equal("3 SELECTED • 00:40:00 + LIVE", vm.SelectedCountBadge);

            // Copy & Paste clones items below selection with independent MediaItem IDs
            vm.SetSelectedItems(new[] { vmA });
            vm.CopySelectedMedia();
            await vm.PasteMediaAsync();

            Assert.Equal(4, vm.PlaylistItems.Count);
            Assert.NotEqual(vm.PlaylistItems[0].MediaItem.Id, vm.PlaylistItems[1].MediaItem.Id);
            Assert.Equal(TimeSpan.FromMinutes(5), vm.PlaylistItems[1].MediaItem.InPoint);

            // Verify Shift+Click range selection works both forward and backward from an anchor
            var forwardRange = InstaStream.UI.MainWindow.ComputeShiftSelectionRange(vm.PlaylistItems, vm.PlaylistItems[1], vm.PlaylistItems[3]);
            Assert.Equal(new[] { vm.PlaylistItems[1], vm.PlaylistItems[2], vm.PlaylistItems[3] }, forwardRange);

            var backwardRange = InstaStream.UI.MainWindow.ComputeShiftSelectionRange(vm.PlaylistItems, vm.PlaylistItems[3], vm.PlaylistItems[0]);
            Assert.Equal(new[] { vm.PlaylistItems[0], vm.PlaylistItems[1], vm.PlaylistItems[2], vm.PlaylistItems[3] }, backwardRange);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    [Fact]
    public void MainWindowViewModel_PlaylistSearch_NavigatesMatchesWrapsAndResets()
    {
        using var playback = new FFmpegPlaybackEngine();
        using var output = new SimulatedOutputDevice();
        var vm = new MainWindowViewModel(playback, output);
        try
        {
            var row1 = new PlaylistItemViewModel(new MediaItem { Name = "Morning News Intro", FilePath = @"D:\Media\morning_news.mp4" }, index: 0);
            var row2 = new PlaylistItemViewModel(new MediaItem { Name = "Commercial Break", FilePath = @"D:\Media\ads_01.mp4" }, index: 1);
            var row3 = new PlaylistItemViewModel(new MediaItem { Name = "Evening Bulletin", FilePath = @"D:\Media\evening_news_feed.mp4" }, index: 2);
            vm.PlaylistItems.Add(row1);
            vm.PlaylistItems.Add(row2);
            vm.PlaylistItems.Add(row3);

            PlaylistItemViewModel? lastMatched = null;
            vm.PlaylistSearchMatched += (_, item) => lastMatched = item;

            vm.OpenPlaylistSearch();
            Assert.True(vm.IsPlaylistSearchVisible);

            // Live query matches Name (row1) and FilePath (row3)
            vm.PlaylistSearchQuery = "news";
            Assert.Same(row1, vm.SelectedItem);
            Assert.Same(row1, lastMatched);
            Assert.Equal("1 / 2", vm.PlaylistSearchMatchStatus);
            Assert.False(vm.PlaylistSearchHasNoMatch);

            // Next -> row3, Next again -> wraps to row1
            vm.FindNextPlaylistMatch();
            Assert.Same(row3, vm.SelectedItem);
            Assert.Equal("2 / 2", vm.PlaylistSearchMatchStatus);

            vm.FindNextPlaylistMatch();
            Assert.Same(row1, vm.SelectedItem);
            Assert.Equal("1 / 2", vm.PlaylistSearchMatchStatus);

            // Previous wraps back to row3
            vm.FindPreviousPlaylistMatch();
            Assert.Same(row3, vm.SelectedItem);
            Assert.Equal("2 / 2", vm.PlaylistSearchMatchStatus);

            // Exact row # search
            vm.PlaylistSearchQuery = "#2";
            Assert.Same(row2, vm.SelectedItem);
            Assert.Equal("1 / 1", vm.PlaylistSearchMatchStatus);

            // Missing query indicates 0 / 0 without throwing
            vm.PlaylistSearchQuery = "not_in_playlist";
            Assert.Equal("0 / 0", vm.PlaylistSearchMatchStatus);
            Assert.True(vm.PlaylistSearchHasNoMatch);

            // Esc / close resets state cleanly
            vm.ClosePlaylistSearch();
            Assert.False(vm.IsPlaylistSearchVisible);
            Assert.Equal(string.Empty, vm.PlaylistSearchQuery);
            Assert.Equal(string.Empty, vm.PlaylistSearchMatchStatus);
            Assert.False(vm.PlaylistSearchHasNoMatch);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    [Fact]
    public void DeckLinkOutput_MapsDisplayModesAndTogglesViewModelState()
    {
        Assert.Equal(0x48703235u, DeckLinkOutputService.MapDisplayMode(DeckLinkVideoMode.HD1080p25));
        Assert.Equal(0x48693530u, DeckLinkOutputService.MapDisplayMode(DeckLinkVideoMode.HD1080i50));
        Assert.Equal(0x346B3530u, DeckLinkOutputService.MapDisplayMode(DeckLinkVideoMode.UHD2160p50));

        using var playback = new FFmpegPlaybackEngine();
        using var output = new SimulatedOutputDevice();
        using var fakeDeckLink = new StubDeckLinkOutputService();
        fakeDeckLink.Initialize(DeckLinkVideoMode.HD1080p25, 0);

        var vm = new MainWindowViewModel(playback, output, deckLinkOutput: fakeDeckLink);
        try
        {
            bool? savedEnabled = null;
            int? savedIdx = null;
            vm.DeckLinkPreferencesChanged = (en, idx) => { savedEnabled = en; savedIdx = idx; };

            vm.RefreshOutputStatuses();
            Assert.True(vm.IsDeckLinkAvailable);
            Assert.False(vm.IsDeckLinkEnabled);
            Assert.Equal(2, vm.DetectedDeckLinkDevices.Count);
            Assert.Contains("DeckLink 8K Pro (1)", vm.DeckLinkMenuHeader);

            vm.ToggleDeckLink();
            Assert.True(vm.IsDeckLinkEnabled);
            Assert.True(vm.IsDeckLinkOutputChecked);
            Assert.True(savedEnabled);
            Assert.Equal(0, savedIdx);
            Assert.Contains("SDI+", vm.OutputModeLabel);

            vm.IsDeckLinkOutputChecked = false;
            Assert.False(vm.IsDeckLinkEnabled);

            vm.SelectDeckLinkDevice(1);
            Assert.Equal(1, vm.SelectedDeckLinkDeviceIndex);
            Assert.Equal(1, savedIdx);
            Assert.Contains("DeckLink 8K Pro (2)", vm.DeckLinkMenuHeader);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    [Fact]
    public async Task DeckLinkViewModel_RefreshDevices_DoesNotBlockCaller_AndAppliesNewDeviceList()
    {
        using var playback = new FFmpegPlaybackEngine();
        using var output = new SimulatedOutputDevice();
        using var fakeDeckLink = new StubDeckLinkOutputService();
        fakeDeckLink.Initialize(DeckLinkVideoMode.HD1080p25, 0);

        var vm = new MainWindowViewModel(playback, output, deckLinkOutput: fakeDeckLink);
        try
        {
            Assert.Equal(2, vm.DetectedDeckLinkDevices.Count);

            fakeDeckLink.RefreshDelayMs = 250;
            fakeDeckLink.QueueDevicesForNextRefresh("DeckLink A", "DeckLink B", "DeckLink C");

            var refreshTask = vm.RefreshDeckLinkDevicesAsync();

            // The call must return before the slow device enumeration has finished, and concurrent
            // callers (Tools submenu + port submenu) must share the same in-flight refresh.
            Assert.False(refreshTask.IsCompleted);
            Assert.Same(refreshTask, vm.RefreshDeckLinkDevicesAsync());

            await refreshTask;

            Assert.Equal(1, fakeDeckLink.RefreshCallCount);
            Assert.NotEqual(Environment.CurrentManagedThreadId, fakeDeckLink.RefreshThreadId);
            Assert.Equal(3, vm.DetectedDeckLinkDevices.Count);
            Assert.Equal("DeckLink C", vm.DetectedDeckLinkDevices[2]);
            Assert.Contains("DeckLink A", vm.DeckLinkMenuHeader);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    [Fact]
    public void DeckLinkOutputService_InitializedOnStaThread_WorksOnMtaWorkerThread()
    {
        using var dl = new DeckLinkOutputService();
        bool available = false;
        bool enabled = false;
        Exception? staEx = null;

        var staThread = new Thread(() =>
        {
            try
            {
                available = dl.Initialize(DeckLinkVideoMode.HD1080p25, 0);
                if (available)
                {
                    enabled = dl.SetEnabled(true);
                }
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        Assert.Null(staEx);
        if (!available)
        {
            Assert.False(dl.IsEnabled);
            return;
        }

        Assert.NotEmpty(dl.DetectedDevices);
        Assert.True(enabled, dl.StatusMessage);

        // Now send video + 44.1kHz audio from an MTA thread (same pattern as PlaybackLoop)
        using var frame = VideoFrame.AllocateBgra32(1920, 1080, TimeSpan.Zero, TimeSpan.FromMilliseconds(40));
        dl.SendVideoFrame(frame, 25.0, false);
        using var audio44k = AudioFrame.AllocateFloat32(44100, 2, 1764, TimeSpan.Zero, TimeSpan.FromMilliseconds(40));
        dl.SendAudioFrame(audio44k, 1.0f);

        Assert.True(dl.SetEnabled(false));
    }

    private sealed class StubDeckLinkOutputService : IDeckLinkOutputService
    {
        private string[] _devices = { "Blackmagic DeckLink 8K Pro (1)", "Blackmagic DeckLink 8K Pro (2)" };
        private bool[] _busy = { false, true };
        private string[]? _pendingDevices;
        public bool IsAvailable { get; private set; }
        public bool IsEnabled { get; private set; }
        public string ActiveDeviceName { get; private set; } = "No DeckLink";
        public System.Collections.Generic.IReadOnlyList<string> DetectedDevices => _devices;
        public System.Collections.Generic.IReadOnlyList<bool> DetectedDeviceBusyStates => _busy;
        public int SelectedDeviceIndex { get; private set; }
        public int RefreshDelayMs { get; set; }
        public int RefreshCallCount { get; private set; }
        public int RefreshThreadId { get; private set; }
        public DeckLinkVideoMode CurrentVideoMode { get; private set; } = DeckLinkVideoMode.HD1080p25;
        public string StatusMessage { get; private set; } = "DeckLink: Ready";
        public event EventHandler<string>? StatusChanged;

        public void QueueDevicesForNextRefresh(params string[] devices) => _pendingDevices = devices;

        public System.Collections.Generic.IReadOnlyList<string> RefreshDevices()
        {
            RefreshCallCount++;
            RefreshThreadId = Environment.CurrentManagedThreadId;
            if (RefreshDelayMs > 0) Thread.Sleep(RefreshDelayMs);
            if (_pendingDevices != null)
            {
                _devices = _pendingDevices;
                _busy = new bool[_devices.Length];
                _pendingDevices = null;
                if (_devices.Length > 0)
                    ActiveDeviceName = _devices[Math.Clamp(SelectedDeviceIndex, 0, _devices.Length - 1)];
            }
            return _devices;
        }

        public bool Initialize(DeckLinkVideoMode mode = DeckLinkVideoMode.HD1080p25, int deviceIndex = 0)
        {
            CurrentVideoMode = mode;
            SelectedDeviceIndex = Math.Clamp(deviceIndex, 0, _devices.Length - 1);
            ActiveDeviceName = _devices[SelectedDeviceIndex];
            IsAvailable = true;
            StatusChanged?.Invoke(this, StatusMessage);
            return true;
        }

        public bool SetEnabled(bool enabled)
        {
            IsEnabled = enabled && IsAvailable;
            StatusMessage = IsEnabled ? $"DeckLink ON: {ActiveDeviceName}" : $"DeckLink OFF: {ActiveDeviceName}";
            StatusChanged?.Invoke(this, StatusMessage);
            return true;
        }

        public bool SelectDevice(int deviceIndex)
        {
            if (deviceIndex < 0 || deviceIndex >= _devices.Length) return false;
            SelectedDeviceIndex = deviceIndex;
            ActiveDeviceName = _devices[deviceIndex];
            StatusMessage = $"DeckLink: {ActiveDeviceName}";
            StatusChanged?.Invoke(this, StatusMessage);
            return true;
        }

        public bool SetVideoMode(DeckLinkVideoMode mode)
        {
            CurrentVideoMode = mode;
            return true;
        }

        public void SendVideoFrame(IFrame frame, double frameRate = 25.0, bool isInterlaced = false) { }
        public void SendAudioFrame(IAudioFrame frame, float gain = 1.0f) { }
        public void SendBlackFrame(DeckLinkVideoMode? mode = null) { }
        public void Shutdown() => IsEnabled = false;
        public void Dispose() => Shutdown();
    }
}
