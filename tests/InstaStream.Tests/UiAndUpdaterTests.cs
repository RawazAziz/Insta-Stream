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
        }
        finally
        {
            vm.Cleanup();
        }
    }
}
