using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Playback;

/// <summary>
/// Decodes still images (PNG, JPG, BMP, GIF, WebP, TIFF) using WIC into BGRA32 video frames.
/// The output frames carry the authentic image pixels from the selected file.
/// </summary>
public sealed class ImageMediaDecoder : IMediaDecoder
{
    private static readonly string[] SupportedExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff" };

    private byte[]? _pixelBuffer;
    private int _width;
    private int _height;
    private int _stride;
    private TimeSpan _duration = TimeSpan.FromSeconds(5);
    private TimeSpan _position = TimeSpan.Zero;
    private long _frameNumber = 0;
    private readonly TimeSpan _frameInterval = TimeSpan.FromMilliseconds(40); // 25 fps
    private bool _isEndOfStream;
    private bool _isOpen;

    public TimeSpan Duration => _duration;
    public TimeSpan Position => _position;
    public bool IsEndOfStream => _isEndOfStream;

    public bool CanHandle(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return Array.Exists(SupportedExtensions, e => e == ext);
    }

    public Task<MediaMetadata> ReadMetadataAsync(string filePath)
    {
        if (!File.Exists(filePath))
        {
            throw new MediaDecodeException($"Image file not found: '{filePath}'", filePath);
        }

        try
        {
            using var stream = File.OpenRead(filePath);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            var info = new FileInfo(filePath);

            return Task.FromResult(new MediaMetadata(
                Duration: TimeSpan.FromSeconds(5),
                Width: width,
                Height: height,
                FrameRate: 25.0,
                VideoCodec: "WIC/" + Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant(),
                AudioCodec: null,
                FileSize: info.Length
            ));
        }
        catch (Exception ex)
        {
            throw new MediaDecodeException($"Failed to inspect image '{filePath}': {ex.Message}", filePath, ex);
        }
    }

    public Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default)
    {
        Close();

        if (!File.Exists(filePath))
        {
            throw new MediaDecodeException($"Image file does not exist: '{filePath}'", filePath);
        }

        try
        {
            using var stream = File.OpenRead(filePath);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];

            _width = frame.PixelWidth;
            _height = frame.PixelHeight;
            _stride = _width * 4;

            // Convert to 32-bit BGRA format to match broadcast preview requirements
            var formatted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            _pixelBuffer = new byte[_stride * _height];
            formatted.CopyPixels(_pixelBuffer, _stride, 0);

            _position = TimeSpan.Zero;
            _frameNumber = 0;
            _isEndOfStream = false;
            _isOpen = true;

            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            throw new MediaDecodeException($"Failed to load image file '{filePath}': {ex.Message}", filePath, ex);
        }
    }

    public Task<IFrame?> ReadNextFrameAsync(CancellationToken cancellationToken = default)
    {
        if (!_isOpen || _pixelBuffer == null || _isEndOfStream)
        {
            return Task.FromResult<IFrame?>(null);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IFrame?>(cancellationToken);
        }

        if (_position >= _duration)
        {
            _isEndOfStream = true;
            return Task.FromResult<IFrame?>(null);
        }

        // Allocate a VideoFrame and copy the decoded image pixels into it (no pre-clear needed)
        var frame = VideoFrame.AllocateBgra32(_width, _height, _position, _frameInterval, _frameNumber, clearBuffer: false);
        frame.CopyFrom(_pixelBuffer);

        _position += _frameInterval;
        _frameNumber++;

        return Task.FromResult<IFrame?>(frame);
    }

    public Task<bool> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        if (!_isOpen) return Task.FromResult(false);

        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        if (position > _duration) position = _duration;

        _position = position;
        _frameNumber = (long)(_position.TotalSeconds * 25.0);
        _isEndOfStream = _position >= _duration;

        return Task.FromResult(true);
    }

    public void Close()
    {
        _isOpen = false;
        _pixelBuffer = null;
        _isEndOfStream = false;
        _position = TimeSpan.Zero;
        _frameNumber = 0;
    }

    public void Dispose()
    {
        Close();
    }
}
