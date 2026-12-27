using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Engine.Playback;

namespace InstaStream.Engine.Services;

public sealed record ClipOptimizedArgs(string SourcePath, string OptimizedPath, VideoModeSpec TargetSpec);

/// <summary>
/// Quietly transcodes truly heavy or risky video clips (4K/oversized, >35 fps, MKV/AVI/TS/VOB/FLV/3GP)
/// into broadcast-ready H.264 MP4 (48 kHz AAC) matching the active output format using bundled ffmpeg.exe.
/// Runs one job at a time at BelowNormal priority with -threads 2 so live playout is never starved.
/// </summary>
public sealed class BroadcastOptimizerService : IDisposable
{
    private static readonly string[] RiskyExtensions = { ".mkv", ".avi", ".ts", ".vob", ".flv", ".3gp" };

    private readonly string _cacheDir;
    private readonly object _stateLock = new();
    private readonly Queue<(string SourcePath, VideoModeSpec Spec)> _queue = new();
    private readonly HashSet<string> _queuedOrActiveKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _completedBySource = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource _cts = new();
    private Process? _activeProcess;
    private Task? _workerTask;
    private bool _disposed;

    public bool IsEnabled { get; set; } = true;
    public string CacheDirectory => _cacheDir;

    public event EventHandler<string>? StatusChanged;
    public event EventHandler<ClipOptimizedArgs>? ClipOptimized;

    public BroadcastOptimizerService(string? cacheDirectory = null)
    {
        _cacheDir = string.IsNullOrWhiteSpace(cacheDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "InstaStream",
                "BroadcastCache")
            : cacheDirectory;
    }

    public bool IsInCache(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        try
        {
            var full = Path.GetFullPath(filePath);
            var dir = Path.GetFullPath(_cacheDir);
            if (!dir.EndsWith(Path.DirectorySeparatorChar)) dir += Path.DirectorySeparatorChar;
            return full.StartsWith(dir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns true only for heavy/risky local video files (never normal 1080i50/1080p25 MP4, audio, images, or live streams).
    /// </summary>
    public static bool NeedsOptimization(MediaItem item, int targetWidth, int targetHeight, double targetFps)
    {
        if (item == null || item.IsCorrupt || item.IsMissing) return false;
        if (item.MediaType != MediaType.Video) return false;
        if (string.IsNullOrWhiteSpace(item.FilePath) || item.FilePath.Contains("://", StringComparison.Ordinal)) return false;

        if (item.Width > 1920 || item.Height > 1080) return true;
        if (targetWidth > 0 && targetHeight > 0 && (item.Width > targetWidth || item.Height > targetHeight)) return true;
        if (item.FrameRate > 35.0) return true;

        var ext = Path.GetExtension(item.FilePath);
        if (!string.IsNullOrEmpty(ext) && Array.Exists(RiskyExtensions, e => e.Equals(ext, StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    public string GetCacheOutputPath(string sourcePath, int targetWidth, int targetHeight, double targetFps)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        long size = 0;
        long mtimeTicks = 0;
        try
        {
            var fi = new FileInfo(fullPath);
            if (fi.Exists)
            {
                size = fi.Length;
                mtimeTicks = fi.LastWriteTimeUtc.Ticks;
            }
        }
        catch { }

        string keyInput = $"{fullPath.ToLowerInvariant()}|{size}|{mtimeTicks}|{targetWidth}x{targetHeight}@{targetFps:0.###}";
        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(keyInput));
        string shortHash = Convert.ToHexString(hashBytes)[..16].ToLowerInvariant();

        string rawName = Path.GetFileNameWithoutExtension(fullPath);
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(Math.Min(rawName.Length, 48));
        foreach (char c in rawName)
        {
            if (sb.Length >= 48) break;
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        string safeName = sb.Length > 0 ? sb.ToString().Trim() : "clip";
        return Path.Combine(_cacheDir, $"{safeName}_{shortHash}.mp4");
    }

    public bool TryGetOptimizedPath(string sourcePath, out string optimizedPath)
    {
        if (!string.IsNullOrWhiteSpace(sourcePath) &&
            _completedBySource.TryGetValue(sourcePath, out var cached) &&
            File.Exists(cached))
        {
            optimizedPath = cached;
            return true;
        }
        optimizedPath = string.Empty;
        return false;
    }

    public void Enqueue(MediaItem item, VideoModeSpec targetSpec)
    {
        if (_disposed || !IsEnabled || item == null) return;
        if (IsInCache(item.FilePath)) return;
        if (!NeedsOptimization(item, targetSpec.Width, targetSpec.Height, targetSpec.FrameRate)) return;
        if (!File.Exists(item.FilePath)) return;

        string outputPath = GetCacheOutputPath(item.FilePath, targetSpec.Width, targetSpec.Height, targetSpec.FrameRate);
        if (IsValidCacheFile(outputPath))
        {
            _completedBySource[item.FilePath] = outputPath;
            ClipOptimized?.Invoke(this, new ClipOptimizedArgs(item.FilePath, outputPath, targetSpec));
            return;
        }

        if (FfmpegStreamDecoder.ResolveFfmpegPath() == null)
            return;

        string dedupKey = $"{Path.GetFullPath(item.FilePath)}|{targetSpec.Width}x{targetSpec.Height}@{targetSpec.FrameRate:0.###}";
        lock (_stateLock)
        {
            if (_disposed || !_queuedOrActiveKeys.Add(dedupKey)) return;
            _queue.Enqueue((item.FilePath, targetSpec));
            if (_workerTask == null || _workerTask.IsCompleted)
            {
                var token = _cts.Token;
                _workerTask = Task.Run(() => WorkerLoopAsync(token), token);
            }
        }
    }

    public static string BuildFfmpegArgs(string inputPath, string tempOutputPath, int targetWidth, int targetHeight, double targetFps)
    {
        string safeIn = inputPath.Replace("\"", "\\\"");
        string safeOut = tempOutputPath.Replace("\"", "\\\"");
        int w = targetWidth > 0 ? targetWidth : 1920;
        int h = targetHeight > 0 ? targetHeight : 1080;
        double fps = targetFps > 0 ? targetFps : 25.0;
        string fpsStr = fps.ToString("0.###", CultureInfo.InvariantCulture);
        int gop = Math.Max(15, (int)Math.Round(fps * 2));
        string vf = $"scale={w}:{h}:force_original_aspect_ratio=decrease,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,fps={fpsStr},format=yuv420p";

        return $"-y -hide_banner -loglevel error -threads 2 -i \"{safeIn}\" -vf \"{vf}\" " +
               $"-c:v libx264 -preset veryfast -crf 20 -g {gop} " +
               $"-c:a aac -ar 48000 -ac 2 -b:a 192k -movflags +faststart \"{safeOut}\"";
    }

    public (int FileCount, long TotalBytes) GetCacheStats()
    {
        if (!Directory.Exists(_cacheDir)) return (0, 0);
        int count = 0;
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(_cacheDir, "*.mp4"))
            {
                if (f.EndsWith(".part.mp4", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    total += new FileInfo(f).Length;
                    count++;
                }
                catch { }
            }
        }
        catch { }
        return (count, total);
    }

    public int ClearCache(ISet<string>? activePaths = null)
    {
        if (!Directory.Exists(_cacheDir)) return 0;
        var protectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (activePaths != null)
        {
            foreach (var p in activePaths)
            {
                if (!string.IsNullOrWhiteSpace(p))
                {
                    try { protectedSet.Add(Path.GetFullPath(p)); } catch { }
                }
            }
        }

        int deleted = 0;
        foreach (var file in Directory.EnumerateFiles(_cacheDir, "*.mp4").ToList())
        {
            try
            {
                var full = Path.GetFullPath(file);
                if (protectedSet.Contains(full)) continue;
                File.Delete(full);
                deleted++;
            }
            catch { }
        }

        foreach (var kvp in _completedBySource.ToArray())
        {
            if (!File.Exists(kvp.Value))
                _completedBySource.TryRemove(kvp.Key, out _);
        }

        return deleted;
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            (string SourcePath, VideoModeSpec Spec) job;
            int remaining;
            lock (_stateLock)
            {
                if (_queue.Count == 0) return;
                job = _queue.Dequeue();
                remaining = _queue.Count;
            }

            string dedupKey = $"{Path.GetFullPath(job.SourcePath)}|{job.Spec.Width}x{job.Spec.Height}@{job.Spec.FrameRate:0.###}";
            try
            {
                await OptimizeOneAsync(job.SourcePath, job.Spec, remaining, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                AppLog.Warn("BroadcastOptimizer", $"Failed optimizing '{job.SourcePath}'.", ex);
            }
            finally
            {
                lock (_stateLock)
                {
                    _queuedOrActiveKeys.Remove(dedupKey);
                }
            }
        }
    }

    private async Task OptimizeOneAsync(string sourcePath, VideoModeSpec spec, int queuedAfterThis, CancellationToken ct)
    {
        if (!File.Exists(sourcePath)) return;
        string? ffmpegPath = FfmpegStreamDecoder.ResolveFfmpegPath();
        if (ffmpegPath == null) return;

        Directory.CreateDirectory(_cacheDir);
        string outputPath = GetCacheOutputPath(sourcePath, spec.Width, spec.Height, spec.FrameRate);
        if (IsValidCacheFile(outputPath))
        {
            _completedBySource[sourcePath] = outputPath;
            ClipOptimized?.Invoke(this, new ClipOptimizedArgs(sourcePath, outputPath, spec));
            return;
        }

        string tempPath = outputPath[..^4] + ".part.mp4";
        string displayName = Path.GetFileName(sourcePath);
        string queueNote = queuedAfterThis > 0 ? $" ({queuedAfterThis} more queued)" : string.Empty;
        StatusChanged?.Invoke(this, $"Optimizing '{displayName}' for {spec.ShortCode}{queueNote}...");

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = BuildFfmpegArgs(sourcePath, tempPath, spec.Width, spec.Height, spec.FrameRate),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        var stderr = new StringBuilder();
        var proc = new Process { StartInfo = psi };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data) && stderr.Length < 2048)
                stderr.AppendLine(e.Data);
        };

        try
        {
            if (!proc.Start()) return;
            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            proc.BeginErrorReadLine();

            bool aborted = false;
            lock (_stateLock)
            {
                if (_disposed || ct.IsCancellationRequested) aborted = true;
                else _activeProcess = proc;
            }
            if (aborted)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return;
            }

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode == 0 && IsValidCacheFile(tempPath))
            {
                File.Move(tempPath, outputPath, overwrite: true);
                _completedBySource[sourcePath] = outputPath;
                AppLog.Info("BroadcastOptimizer", $"Optimized '{displayName}' -> '{outputPath}'.");
                StatusChanged?.Invoke(this, $"Optimized '{displayName}' for smooth {spec.ShortCode} playback.");
                ClipOptimized?.Invoke(this, new ClipOptimizedArgs(sourcePath, outputPath, spec));
            }
            else
            {
                TryDeleteFile(tempPath);
                AppLog.Warn("BroadcastOptimizer", $"FFmpeg exited {proc.ExitCode} for '{displayName}': {stderr.ToString().Trim()}");
            }
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempPath);
            throw;
        }
        finally
        {
            bool shouldDispose = false;
            lock (_stateLock)
            {
                if (ReferenceEquals(_activeProcess, proc))
                {
                    _activeProcess = null;
                    shouldDispose = true;
                }
            }
            if (shouldDispose)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                try { proc.Dispose(); } catch { }
            }
        }
    }

    private static bool IsValidCacheFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.Length > 1024;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        Process? procToStop;
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _queue.Clear();
            procToStop = _activeProcess;
            _activeProcess = null;
        }

        try { _cts.Cancel(); } catch { }
        if (procToStop != null)
        {
            try { if (!procToStop.HasExited) procToStop.Kill(entireProcessTree: true); } catch { }
            try { procToStop.Dispose(); } catch { }
        }
        _cts.Dispose();
    }
}
