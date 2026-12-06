using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using InstaStream.Engine.Playback;
using SkiaSharp;

namespace InstaStream.Engine.Services;

/// <summary>
/// Scans media files/folders using MediaFoundation/WIC decoders and generates scaled SkiaSharp thumbnails.
/// </summary>
public sealed class MediaScannerService : IMediaScanner
{
    public static readonly string[] SupportedExtensions =
    {
        ".mp4", ".mov", ".wmv", ".avi", ".mkv", ".m4v",
        ".mp3", ".wav", ".aac", ".m4a",
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff"
    };

    private readonly IMediaDecoderFactory _decoderFactory;

    public MediaScannerService(IMediaDecoderFactory? decoderFactory = null)
    {
        _decoderFactory = decoderFactory ?? new MediaDecoderFactory();
    }

    public static bool IsSupportedExtension(string path)
    {
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && Array.Exists(SupportedExtensions, e => e.Equals(ext, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<MediaItem> ScanAsync(string filePath)
    {
        bool isUri = !string.IsNullOrWhiteSpace(filePath) && filePath.Contains("://", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(filePath) || (!isUri && !File.Exists(filePath)))
        {
            return new MediaItem
            {
                Name = Path.GetFileNameWithoutExtension(filePath ?? "Missing"),
                FilePath = filePath ?? string.Empty,
                IsMissing = true
            };
        }

        try
        {
            using var decoder = _decoderFactory.CreateDecoder(filePath);
            var metadata = await decoder.ReadMetadataAsync(filePath).ConfigureAwait(false);
            MediaType mediaType;
            if (filePath.StartsWith("ndi://", StringComparison.OrdinalIgnoreCase) ||
                filePath.StartsWith("cam://", StringComparison.OrdinalIgnoreCase) ||
                filePath.StartsWith("test://", StringComparison.OrdinalIgnoreCase))
            {
                mediaType = MediaType.LiveInput;
            }
            else if (isUri)
            {
                mediaType = MediaType.Stream;
            }
            else
            {
                var ext = Path.GetExtension(filePath).ToLowerInvariant();
                mediaType = ext switch
                {
                    ".mp3" or ".wav" or ".aac" or ".m4a" => MediaType.Audio,
                    ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff" => MediaType.Image,
                    _ => MediaType.Video
                };
            }

            return new MediaItem
            {
                Name = isUri ? filePath : Path.GetFileNameWithoutExtension(filePath),
                FilePath = filePath,
                MediaType = mediaType,
                Duration = metadata.Duration,
                Width = metadata.Width,
                Height = metadata.Height,
                FrameRate = metadata.FrameRate,
                VideoCodec = metadata.VideoCodec,
                AudioCodec = metadata.AudioCodec,
                FileSize = metadata.FileSize
            };
        }
        catch (Exception ex)
        {
            return new MediaItem
            {
                Name = Path.GetFileNameWithoutExtension(filePath),
                FilePath = filePath,
                IsCorrupt = true,
                ErrorMessage = ex.Message
            };
        }
    }

    public async Task<IReadOnlyList<MediaItem>> ScanBatchAsync(
        IEnumerable<string> filePaths,
        bool analyzeLoudness = false,
        int maxConcurrency = 0,
        IProgress<(int Completed, int Total, string FileName)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var files = (filePaths ?? Array.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        if (files.Count == 0)
            return Array.Empty<MediaItem>();

        int workers = maxConcurrency > 0 ? maxConcurrency : Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        using var gate = new SemaphoreSlim(workers, workers);
        var results = new MediaItem?[files.Count];
        int completed = 0;

        var tasks = Enumerable.Range(0, files.Count).Select(async idx =>
        {
            string path = files[idx];
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = await ScanAsync(path).ConfigureAwait(false);
                if (analyzeLoudness && !item.IsMissing && !item.IsCorrupt && item.MediaType != MediaType.Image)
                {
                    await AnalyzeLoudnessAsync(item).ConfigureAwait(false);
                }
                results[idx] = item;
            }
            finally
            {
                gate.Release();
                int done = Interlocked.Increment(ref completed);
                progress?.Report((done, files.Count, Path.GetFileName(path)));
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.Where(r => r != null).Select(r => r!).ToList();
    }

    public async Task<IEnumerable<MediaItem>> ScanFolderAsync(string folderPath, bool recursive)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
        {
            return Array.Empty<MediaItem>();
        }

        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var files = Directory.EnumerateFiles(folderPath, "*.*", option)
            .Where(IsSupportedExtension)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return await ScanBatchAsync(files, analyzeLoudness: false).ConfigureAwait(false);
    }

    public async Task<bool> GenerateThumbnailAsync(MediaItem item, string outputPath, TimeSpan position)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.FilePath) || !File.Exists(item.FilePath))
            return false;

        try
        {
            using var decoder = _decoderFactory.CreateDecoder(item.FilePath);
            if (!await decoder.OpenAsync(item.FilePath).ConfigureAwait(false)) return false;
            if (!decoder.HasVideo) return false;

            if (position > TimeSpan.Zero)
            {
                await decoder.SeekAsync(position).ConfigureAwait(false);
            }

            using var frame = await decoder.ReadNextFrameAsync().ConfigureAwait(false);
            if (frame == null || frame.Data == IntPtr.Zero || frame.Width <= 0 || frame.Height <= 0)
                return false;

            var dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var srcInfo = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            using var srcImg = SKImage.FromPixels(srcInfo, frame.Data, frame.Stride);
            if (srcImg == null) return false;

            const int thumbW = 160;
            const int thumbH = 90;
            using var surface = SKSurface.Create(new SKImageInfo(thumbW, thumbH, SKColorType.Bgra8888, SKAlphaType.Premul));
            surface.Canvas.Clear(SKColors.Black);
            surface.Canvas.DrawImage(srcImg, SKRect.Create(0, 0, thumbW, thumbH), new SKSamplingOptions(SKFilterMode.Linear));
            surface.Canvas.Flush();

            using var snapshot = surface.Snapshot();
            var fmt = outputPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg;
            using var encoded = snapshot.Encode(fmt, 85);
            await using var fs = File.Create(outputPath);
            encoded.SaveTo(fs);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> AnalyzeLoudnessAsync(MediaItem item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.FilePath) || !File.Exists(item.FilePath))
            return false;

        try
        {
            using var decoder = _decoderFactory.CreateDecoder(item.FilePath);
            if (!await decoder.OpenAsync(item.FilePath).ConfigureAwait(false)) return false;
            if (!decoder.HasAudio) return false;

            double sumSq = 0;
            long count = 0;
            for (int i = 0; i < 40; i++)
            {
                using var af = await decoder.ReadNextAudioFrameAsync().ConfigureAwait(false);
                if (af == null) break;
                if (af is AudioFrame concrete)
                {
                    var (l, r) = concrete.MeasureStereoPeak(1.0f);
                    double avg = (l + r) * 0.5;
                    sumSq += avg * avg;
                    count++;
                }
            }

            if (count == 0) return false;
            double rms = Math.Sqrt(sumSq / count);
            item.LoudnessLufs = rms <= 1e-4 ? -60.0 : Math.Clamp(20.0 * Math.Log10(rms), -60.0, 0.0);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
