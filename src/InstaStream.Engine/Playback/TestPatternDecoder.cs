using System;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Playback;

/// <summary>
/// Explicit, opt-in SMPTE color bar generator.
/// Used ONLY when specifically requested as an internal test pattern (e.g. "test://smpte-bars").
/// Never masquerades as loaded user media.
/// </summary>
public sealed class TestPatternDecoder : IMediaDecoder
{
    public const string SchemePrefix = "test://";
    public const string SmpteBarsUri = "test://smpte-bars";

    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;
    private readonly byte[] _barsPixelBuffer;
    private TimeSpan _duration = TimeSpan.FromMinutes(10); // Standard test tone/bars roll
    private TimeSpan _position = TimeSpan.Zero;
    private long _frameNumber = 0;
    private readonly TimeSpan _frameInterval = TimeSpan.FromMilliseconds(40); // 25 fps
    private bool _isEndOfStream;
    private bool _isOpen;

    public TimeSpan Duration => _duration;
    public TimeSpan Position => _position;
    public bool IsEndOfStream => _isEndOfStream;

    public TestPatternDecoder(int width = 1920, int height = 1080)
    {
        _width = width;
        _height = height;
        _stride = width * 4;
        _barsPixelBuffer = new byte[_stride * height];
        GenerateSmpteBars(_barsPixelBuffer, width, height, _stride);
    }

    public bool CanHandle(string filePath)
    {
        return !string.IsNullOrWhiteSpace(filePath) && filePath.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase);
    }

    public Task<MediaMetadata> ReadMetadataAsync(string filePath)
    {
        return Task.FromResult(new MediaMetadata(
            Duration: _duration,
            Width: _width,
            Height: _height,
            FrameRate: 25.0,
            VideoCodec: "SMPTE-Bars-Generator",
            AudioCodec: null,
            FileSize: 0
        ));
    }

    public Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default)
    {
        _position = TimeSpan.Zero;
        _frameNumber = 0;
        _isEndOfStream = false;
        _isOpen = true;
        return Task.FromResult(true);
    }

    public Task<IFrame?> ReadNextFrameAsync(CancellationToken cancellationToken = default)
    {
        if (!_isOpen || _isEndOfStream) return Task.FromResult<IFrame?>(null);

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IFrame?>(cancellationToken);
        }

        if (_position >= _duration)
        {
            _isEndOfStream = true;
            return Task.FromResult<IFrame?>(null);
        }

        var frame = VideoFrame.AllocateBgra32(_width, _height, _position, _frameInterval, _frameNumber, clearBuffer: false);
        frame.CopyFrom(_barsPixelBuffer);

        _position += _frameInterval;
        _frameNumber++;

        return Task.FromResult<IFrame?>(frame);
    }

    public Task<bool> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        if (!_isOpen) return Task.FromResult(false);
        _position = position;
        _isEndOfStream = _position >= _duration;
        return Task.FromResult(true);
    }

    public void Close()
    {
        _isOpen = false;
        _position = TimeSpan.Zero;
        _frameNumber = 0;
    }

    public void Dispose()
    {
        Close();
    }

    private static void GenerateSmpteBars(byte[] buffer, int width, int height, int stride)
    {
        // 75% SMPTE color bars: White, Yellow, Cyan, Green, Magenta, Red, Blue, Black
        // In BGRA format (B, G, R, A)
        var barColors = new (byte B, byte G, byte R, byte A)[]
        {
            (191, 191, 191, 255), // 75% White
            (0,   191, 191, 255), // Yellow
            (191, 191, 0,   255), // Cyan
            (0,   191, 0,   255), // Green
            (191, 0,   191, 255), // Magenta
            (0,   0,   191, 255), // Red
            (191, 0,   0,   255), // Blue
            (0,   0,   0,   255)  // Black
        };

        var barCount = barColors.Length;
        var barWidth = width / barCount;

        for (int y = 0; y < height; y++)
        {
            var rowOffset = y * stride;
            for (int x = 0; x < width; x++)
            {
                var barIndex = Math.Min(x / barWidth, barCount - 1);
                var color = barColors[barIndex];
                var pixelOffset = rowOffset + (x * 4);

                buffer[pixelOffset] = color.B;
                buffer[pixelOffset + 1] = color.G;
                buffer[pixelOffset + 2] = color.R;
                buffer[pixelOffset + 3] = color.A;
            }
        }
    }
}
