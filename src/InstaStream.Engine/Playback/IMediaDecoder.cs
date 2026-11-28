using System;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Playback;

public class MediaDecodeException : Exception
{
    public string? FilePath { get; }

    public MediaDecodeException(string message, string? filePath = null, Exception? innerException = null)
        : base(message, innerException)
    {
        FilePath = filePath;
    }
}

public record MediaMetadata(
    TimeSpan Duration,
    int Width,
    int Height,
    double FrameRate,
    string? VideoCodec,
    string? AudioCodec,
    long FileSize
);

public interface IMediaDecoder : IDisposable
{
    bool CanHandle(string filePath);
    Task<MediaMetadata> ReadMetadataAsync(string filePath);
    Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default);
    Task<IFrame?> ReadNextFrameAsync(CancellationToken cancellationToken = default);
    Task<IAudioFrame?> ReadNextAudioFrameAsync(CancellationToken cancellationToken = default) => Task.FromResult<IAudioFrame?>(null);
    Task<bool> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default);
    bool HasVideo => true;
    bool HasAudio => false;
    TimeSpan Duration { get; }
    TimeSpan Position { get; }
    bool IsEndOfStream { get; }
    void Close();
}
