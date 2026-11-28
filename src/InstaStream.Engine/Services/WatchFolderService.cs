using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Services;

/// <summary>
/// Watches a configured media hot-folder for new videos/audio/images and emits scanned MediaItems once files unlock.
/// </summary>
public sealed class WatchFolderService : IDisposable
{
    private readonly IMediaScanner _scanner;
    private readonly ConcurrentDictionary<string, DateTime> _seen = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private bool _disposed;

    public string? FolderPath { get; private set; }
    public bool IsWatching => _watcher?.EnableRaisingEvents == true;

    public event EventHandler<MediaItem>? MediaDiscovered;
    public event EventHandler<string>? WatchError;

    public WatchFolderService(IMediaScanner? scanner = null)
    {
        _scanner = scanner ?? new MediaScannerService();
    }

    public void StartWatching(string folderPath)
    {
        StopWatching();
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return;

        FolderPath = folderPath;
        _watcher = new FileSystemWatcher(folderPath)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size
        };
        _watcher.Created += OnFileDetected;
        _watcher.Renamed += (s, e) => OnFileDetected(s, new FileSystemEventArgs(WatcherChangeTypes.Created, folderPath, e.Name));
        _watcher.Error += (_, e) => WatchError?.Invoke(this, e.GetException().Message);
        _watcher.EnableRaisingEvents = true;
    }

    public void StopWatching()
    {
        if (_watcher != null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
    }

    private void OnFileDetected(object sender, FileSystemEventArgs e)
    {
        if (_disposed || string.IsNullOrWhiteSpace(e.FullPath)) return;
        if (!MediaScannerService.IsSupportedExtension(e.FullPath)) return;

        var now = DateTime.UtcNow;
        if (_seen.Count > 512)
        {
            foreach (var kv in _seen)
            {
                if ((now - kv.Value) > TimeSpan.FromMinutes(10))
                {
                    _seen.TryRemove(kv.Key, out _);
                }
            }
        }
        if (_seen.TryGetValue(e.FullPath, out var prev) && (now - prev) < TimeSpan.FromSeconds(2))
        {
            return;
        }
        _seen[e.FullPath] = now;

        _ = Task.Run(async () =>
        {
            try
            {
                await WaitUntilFileReadableAsync(e.FullPath).ConfigureAwait(false);
                if (!File.Exists(e.FullPath) || _disposed) return;

                var item = await _scanner.ScanAsync(e.FullPath).ConfigureAwait(false);
                MediaDiscovered?.Invoke(this, item);
            }
            catch (Exception ex)
            {
                WatchError?.Invoke(this, ex.Message);
            }
        });
    }

    private static async Task WaitUntilFileReadableAsync(string path)
    {
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(350).ConfigureAwait(false);
            try
            {
                await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length > 0) return;
            }
            catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatching();
    }
}
