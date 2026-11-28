using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Playback;

public sealed record CaptureDeviceInfo(int Index, string FriendlyName, string SymbolicLink)
{
    public string Uri => $"{CameraCaptureDecoder.SchemePrefix}{Index}";
    public string DisplayLabel => $"Camera {Index + 1}: {FriendlyName}";
}

/// <summary>
/// Live webcam and HDMI/SDI capture-card decoder backed by Windows Media Foundation (MFEnumDeviceSources + IMFSourceReader).
/// Handles cam://&lt;index&gt; or cam://&lt;name&gt; URIs directly as switchable broadcast playlist inputs.
/// </summary>
public sealed class CameraCaptureDecoder : IMediaDecoder
{
    public const string SchemePrefix = "cam://";

    private readonly MediaFoundationVideoDecoder _inner = new();

    public bool HasVideo => _inner.HasVideo;
    public bool HasAudio => _inner.HasAudio;
    public int AudioSampleRate => _inner.AudioSampleRate;
    public int AudioChannels => _inner.AudioChannels;
    public TimeSpan Duration => TimeSpan.Zero; // Endless live capture until manually switched
    public TimeSpan Position => _inner.Position;
    public bool IsEndOfStream => _inner.IsEndOfStream;

    public static IReadOnlyList<CaptureDeviceInfo> EnumerateVideoCaptureDevices()
        => MediaFoundationVideoDecoder.EnumerateVideoCaptureDevices();

    public bool CanHandle(string filePath)
        => !string.IsNullOrWhiteSpace(filePath) && filePath.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase);

    public Task<MediaMetadata> ReadMetadataAsync(string filePath)
        => _inner.ReadMetadataAsync(filePath);

    public Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default)
        => _inner.OpenAsync(filePath, cancellationToken);

    public Task<IFrame?> ReadNextFrameAsync(CancellationToken cancellationToken = default)
        => _inner.ReadNextFrameAsync(cancellationToken);

    public Task<IAudioFrame?> ReadNextAudioFrameAsync(CancellationToken cancellationToken = default)
        => _inner.ReadNextAudioFrameAsync(cancellationToken);

    public Task<bool> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
        => _inner.SeekAsync(position, cancellationToken);

    public void Close() => _inner.Close();

    public void Dispose() => _inner.Dispose();
}
