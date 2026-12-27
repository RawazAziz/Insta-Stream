using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Playback;

/// <summary>
/// Native Windows Media Foundation video decoder.
/// Decodes containers (.mp4, .mov, .wmv, .avi, .mkv, .m4v) natively on Windows 10/11
/// into 32-bit BGRA frames without external native dependencies or licensing concerns.
/// </summary>
public sealed class MediaFoundationVideoDecoder : IMediaDecoder
{
    private static readonly string[] SupportedExtensions =
        { ".mp4", ".mov", ".wmv", ".avi", ".mkv", ".m4v", ".mpg", ".mpeg", ".ts", ".vob", ".3gp", ".mp3", ".wav", ".aac", ".m4a" };

    private static bool _mfStarted;
    private static readonly object MfLock = new();
    private readonly object _readerLock = new();

    private IMFSourceReader? _sourceReader;
    private int _width = 1920;
    private int _height = 1080;
    private int _stride;
    private int _sourceStride;
    private double _frameRate = 25.0;
    private bool _hasVideo = true;
    private bool _hasAudio;
    private int _audioSampleRate = 48000;
    private int _audioChannels = 2;
    private int _audioBitsPerSample = 32;
    private bool _audioIsFloat = true;
    private uint _activeAudioStreamIndex = MF_SOURCE_READER_FIRST_AUDIO_STREAM;
    private TimeSpan _duration = TimeSpan.Zero;
    private TimeSpan _position = TimeSpan.Zero;
    private long _frameNumber = 0;
    private long _audioFrameNumber = 0;
    private bool _isEndOfStream;
    private bool _isAudioEndOfStream;
    private bool _isOpen;
    private bool _isLiveSource;
    private long _baseTimestampHns = long.MinValue;
    private IMFActivate? _activeCaptureActivate;
    private string? _currentFilePath;

    public MediaMetadata? LastOpenedMetadata { get; private set; }

    /// <summary>
    /// Disabled by default (matching v1.0.5/v1.0.6) to avoid DXVA GPU-to-CPU RGB32 readback stalls on some drivers.
    /// </summary>
    public bool EnableHardwareTransforms { get; set; } = false;

    /// <summary>
    /// 0-based audio stream track index (-1 = Auto/First audio stream).
    /// </summary>
    public int PreferredAudioTrackIndex { get; set; } = -1;

    public bool HasVideo => _hasVideo;
    public bool HasAudio => _hasAudio;
    public int AudioSampleRate => _audioSampleRate;
    public int AudioChannels => _audioChannels;
    public TimeSpan Duration => _duration;
    public TimeSpan Position => _position;
    public bool IsEndOfStream => _isEndOfStream;

    public MediaFoundationVideoDecoder()
    {
        EnsureMFStarted();
    }

    private static void EnsureMFStarted()
    {
        lock (MfLock)
        {
            if (!_mfStarted)
            {
                int hr = MFStartup(0x00020070, 0);
                if (hr != 0)
                {
                    throw new MediaDecodeException($"Failed to initialize Windows Media Foundation (HRESULT: 0x{hr:X8})");
                }
                _mfStarted = true;
            }
        }
    }

    public bool CanHandle(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        if (filePath.StartsWith("cam://", StringComparison.OrdinalIgnoreCase) ||
            filePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            filePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            filePath.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return Array.Exists(SupportedExtensions, e => e == ext);
    }

    private static Task<T> RunOnMtaAsync<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
        {
            return Task.FromResult(action());
        }
        return Task.Run(action);
    }

    private static void RunOnMta(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
        {
            action();
            return;
        }
        Task.Run(action).GetAwaiter().GetResult();
    }

    public static IReadOnlyList<CaptureDeviceInfo> EnumerateVideoCaptureDevices()
    {
        var devices = new List<CaptureDeviceInfo>();
        RunOnMta(() =>
        {
            EnsureMFStarted();
            IMFAttributes? attr = null;
            IntPtr ppDevices = IntPtr.Zero;
            uint count = 0;
            try
            {
                if (MFCreateAttributes(out attr, 1) != 0 || attr == null) return;
                var attrKey = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE;
                var vidCapGuid = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID;
                if (attr.SetGUID(ref attrKey, ref vidCapGuid) != 0) return;

                if (MFEnumDeviceSources(attr, out ppDevices, out count) != 0 || ppDevices == IntPtr.Zero)
                    return;

                var friendlyKey = MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME;
                var linkKey = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK;

                for (int i = 0; i < count; i++)
                {
                    IntPtr pUnk = Marshal.ReadIntPtr(ppDevices, i * IntPtr.Size);
                    if (pUnk == IntPtr.Zero) continue;
                    IMFActivate? activate = null;
                    try
                    {
                        activate = (IMFActivate)Marshal.GetObjectForIUnknown(pUnk);
                        Marshal.Release(pUnk);

                        string name = $"Camera {i + 1}";
                        if (activate.GetAllocatedString(ref friendlyKey, out var fName, out _) == 0 && !string.IsNullOrWhiteSpace(fName))
                            name = fName;

                        string symLink = string.Empty;
                        if (activate.GetAllocatedString(ref linkKey, out var sLink, out _) == 0 && !string.IsNullOrWhiteSpace(sLink))
                            symLink = sLink;

                        devices.Add(new CaptureDeviceInfo(devices.Count, name, symLink));
                    }
                    catch { }
                    finally
                    {
                        if (activate != null) Marshal.ReleaseComObject(activate);
                    }
                }
            }
            catch { }
            finally
            {
                if (ppDevices != IntPtr.Zero) Marshal.FreeCoTaskMem(ppDevices);
                if (attr != null) Marshal.ReleaseComObject(attr);
            }
        });
        return devices;
    }

    public Task<MediaMetadata> ReadMetadataAsync(string filePath)
    {
        if (filePath.StartsWith("cam://", StringComparison.OrdinalIgnoreCase))
        {
            var caps = EnumerateVideoCaptureDevices();
            var matched = FindMatchingCaptureDevice(caps, filePath);
            if (matched == null)
            {
                throw new MediaDecodeException($"No Windows camera/capture card found matching '{filePath}'.", filePath);
            }
            return Task.FromResult(new MediaMetadata(
                Duration: TimeSpan.Zero,
                Width: 1920,
                Height: 1080,
                FrameRate: 30.0,
                VideoCodec: $"MF-Capture ({matched.FriendlyName})",
                AudioCodec: null,
                FileSize: 0));
        }

        bool isNetworkUrl = filePath.Contains("://", StringComparison.Ordinal);
        if (!isNetworkUrl && !File.Exists(filePath))
        {
            throw new MediaDecodeException($"Video file not found: '{filePath}'", filePath);
        }

        return RunOnMtaAsync(() =>
        {
            try
            {
                EnsureMFStarted();
                int hr = MFCreateSourceReaderFromURL(filePath, null, out var reader);
                if (hr != 0 || reader == null)
                {
                    throw new MediaDecodeException($"Cannot open video source for '{filePath}' (HRESULT: 0x{hr:X8})", filePath);
                }

                try
                {
                    var duration = isNetworkUrl ? TimeSpan.Zero : ReadDuration(reader);
                    var hasVideo = ProbeStreamExists(reader, MF_SOURCE_READER_FIRST_VIDEO_STREAM);
                    var hasAudio = ProbeStreamExists(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM);
                    if (!hasVideo && !hasAudio)
                    {
                        throw new MediaDecodeException($"No playable video or audio streams found in '{filePath}'.", filePath);
                    }

                    var (width, height, _, frameRate) = hasVideo ? ReadVideoFormat(reader) : (0, 0, 0, 25.0);
                    string? scanLabel = hasVideo ? ReadVideoScanLabel(reader) : null;
                    string? audioSummary = hasAudio ? ReadAudioFormatSummary(reader) : null;
                    long size = isNetworkUrl ? 0 : new FileInfo(filePath).Length;

                    return new MediaMetadata(
                        Duration: duration,
                        Width: width,
                        Height: height,
                        FrameRate: frameRate,
                        VideoCodec: scanLabel ?? (hasVideo ? "Progressive" : null),
                        AudioCodec: audioSummary ?? (hasAudio ? "48.00KHz 2Ch 16Bits" : null),
                        FileSize: size);
                }
                finally
                {
                    Marshal.ReleaseComObject(reader);
                }
            }
            catch (Exception ex) when (ex is not MediaDecodeException)
            {
                throw new MediaDecodeException($"Failed to inspect media '{filePath}': {ex.Message}", filePath, ex);
            }
        });
    }

    public Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default)
    {
        Close();

        bool isCamera = filePath.StartsWith("cam://", StringComparison.OrdinalIgnoreCase);
        bool isNetworkUrl = !isCamera && filePath.Contains("://", StringComparison.Ordinal);
        if (!isCamera && !isNetworkUrl && !File.Exists(filePath))
        {
            throw new MediaDecodeException($"Video file does not exist: '{filePath}'", filePath);
        }

        return RunOnMtaAsync(() =>
        {
            try
            {
                EnsureMFStarted();
                IMFAttributes? attributes = null;
                IMFSourceReader? reader = null;
                IMFActivate? selectedActivate = null;
                try
                {
                    try
                    {
                        if (MFCreateAttributes(out attributes, 2) == 0 && attributes != null)
                        {
                            var guidVideoProc = MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING;
                            attributes.SetUINT32(ref guidVideoProc, 1);
                            if (!isCamera && EnableHardwareTransforms)
                            {
                                var guidHw = MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS;
                                attributes.SetUINT32(ref guidHw, 1);
                            }
                        }

                        if (isCamera)
                        {
                            selectedActivate = ActivateCaptureDeviceByUri(filePath, out var friendlyName);
                            var iidMediaSource = IID_IMFMediaSource;
                            int ahr = selectedActivate.ActivateObject(ref iidMediaSource, out object sourceObj);
                            if (ahr != 0 || sourceObj == null)
                            {
                                throw new MediaDecodeException($"Failed to activate camera '{friendlyName}' (HRESULT: 0x{ahr:X8})", filePath);
                            }
                            try
                            {
                                int rhr = MFCreateSourceReaderFromMediaSource(sourceObj, attributes, out reader);
                                if (rhr != 0 || reader == null)
                                {
                                    throw new MediaDecodeException($"Failed to open SourceReader for camera '{friendlyName}' (HRESULT: 0x{rhr:X8})", filePath);
                                }
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(sourceObj);
                            }
                        }
                        else
                        {
                            int hr = MFCreateSourceReaderFromURL(filePath, attributes, out reader);
                            if (hr != 0 || reader == null)
                            {
                                // Fallback to software MFTs if hardware transforms failed to initialize
                                if (attributes != null)
                                {
                                    var guidHw = MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS;
                                    attributes.SetUINT32(ref guidHw, 0);
                                    hr = MFCreateSourceReaderFromURL(filePath, attributes, out reader);
                                }
                                if (hr != 0 || reader == null)
                                {
                                    throw new MediaDecodeException($"Failed to open media reader for '{filePath}' (HRESULT: 0x{hr:X8})", filePath);
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (attributes != null) Marshal.ReleaseComObject(attributes);
                    }

                    // Configure video and audio output streams (supports video+audio, video-only, and audio-only files)
                    StreamConfigResult streamConfig;
                    try
                    {
                        streamConfig = ConfigureOutputStreams(reader, filePath, PreferredAudioTrackIndex);
                    }
                    catch when (!isCamera)
                    {
                        // Retry once with software transforms in case a hardware decoder rejected RGB32 output
                        Marshal.ReleaseComObject(reader);
                        reader = null;
                        if (MFCreateAttributes(out var swAttrs, 1) == 0 && swAttrs != null)
                        {
                            try
                            {
                                var guidVideoProc = MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING;
                                swAttrs.SetUINT32(ref guidVideoProc, 1);
                                int swHr = MFCreateSourceReaderFromURL(filePath, swAttrs, out reader);
                                if (swHr != 0 || reader == null)
                                    throw new MediaDecodeException($"Failed to open media reader for '{filePath}' (HRESULT: 0x{swHr:X8})", filePath);
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(swAttrs);
                            }
                        }
                        else
                        {
                            throw;
                        }
                        streamConfig = ConfigureOutputStreams(reader, filePath, PreferredAudioTrackIndex);
                    }

                    _isLiveSource = isCamera || isNetworkUrl;
                    _baseTimestampHns = long.MinValue;
                    _duration = isCamera ? TimeSpan.Zero : (isNetworkUrl ? TimeSpan.Zero : ReadDuration(reader));
                    _hasVideo = streamConfig.HasVideo;
                    _hasAudio = streamConfig.HasAudio;
                    _activeAudioStreamIndex = streamConfig.AudioStreamIndex;

                    if (_hasVideo)
                    {
                        var (w, h, srcStride, fps) = ReadVideoFormat(reader);
                        _width = w > 0 ? w : 1920;
                        _height = h > 0 ? h : 1080;
                        _stride = _width * 4;
                        _sourceStride = srcStride != 0 ? srcStride : _stride;
                        _frameRate = fps > 0 ? fps : 25.0;
                    }
                    else
                    {
                        _width = 0;
                        _height = 0;
                        _stride = 0;
                        _sourceStride = 0;
                        _frameRate = 25.0;
                    }

                    _audioSampleRate = streamConfig.SampleRate;
                    _audioChannels = streamConfig.Channels;
                    _audioBitsPerSample = streamConfig.BitsPerSample;
                    _audioIsFloat = streamConfig.IsFloat;

                    string? scanLabel = _hasVideo ? ReadVideoScanLabel(reader) : null;
                    string? audioSummary = _hasAudio ? ReadAudioFormatSummary(reader) : null;
                    long fileSize = (!isCamera && !isNetworkUrl) ? new FileInfo(filePath).Length : 0;
                    LastOpenedMetadata = new MediaMetadata(
                        Duration: _duration,
                        Width: _width,
                        Height: _height,
                        FrameRate: _frameRate,
                        VideoCodec: scanLabel ?? (_hasVideo ? "Progressive" : null),
                        AudioCodec: audioSummary ?? (_hasAudio ? "48.00KHz 2Ch 16Bits" : null),
                        FileSize: fileSize);

                    lock (_readerLock)
                    {
                        _sourceReader = reader;
                        _activeCaptureActivate = selectedActivate;
                        reader = null;
                        selectedActivate = null;
                        _position = TimeSpan.Zero;
                        _frameNumber = 0;
                        _audioFrameNumber = 0;
                        _isEndOfStream = false;
                        _isAudioEndOfStream = !_hasAudio;
                        _isOpen = true;
                        _currentFilePath = filePath;
                    }

                    return true;
                }
                finally
                {
                    if (reader != null)
                    {
                        try { Marshal.ReleaseComObject(reader); } catch { }
                    }
                    if (selectedActivate != null)
                    {
                        try { selectedActivate.ShutdownObject(); } catch { }
                        try { Marshal.ReleaseComObject(selectedActivate); } catch { }
                    }
                }
            }
            catch (Exception ex) when (ex is not MediaDecodeException)
            {
                Close();
                throw new MediaDecodeException($"Failed to open media '{filePath}': {ex.Message}", filePath, ex);
            }
        });
    }

    public Task<IFrame?> ReadNextFrameAsync(CancellationToken cancellationToken = default)
    {
        if (!_isOpen || !_hasVideo || _sourceReader == null || _isEndOfStream)
        {
            return Task.FromResult<IFrame?>(null);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IFrame?>(cancellationToken);
        }

        return RunOnMtaAsync<IFrame?>(() => ReadNextFrameCore(cancellationToken));
    }

    public Task<IAudioFrame?> ReadNextAudioFrameAsync(CancellationToken cancellationToken = default)
    {
        if (!_isOpen || !_hasAudio || _sourceReader == null || _isAudioEndOfStream)
        {
            return Task.FromResult<IAudioFrame?>(null);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IAudioFrame?>(cancellationToken);
        }

        return RunOnMtaAsync<IAudioFrame?>(() => ReadNextAudioFrameCore(cancellationToken));
    }

    private IAudioFrame? ReadNextAudioFrameCore(CancellationToken cancellationToken)
    {
        lock (_readerLock)
        {
            if (!_isOpen || !_hasAudio || _sourceReader == null || _isAudioEndOfStream)
            {
                return null;
            }

            try
            {
                int attempts = 0;
                while (attempts++ < 64 && !cancellationToken.IsCancellationRequested)
                {
                    int hr = _sourceReader.ReadSample(
                        _activeAudioStreamIndex,
                        0,
                        out _,
                        out uint streamFlags,
                        out long timestampHns,
                        out var sample);

                    if (hr != 0)
                    {
                        return null;
                    }

                    if ((streamFlags & MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                    {
                        _isAudioEndOfStream = true;
                        if (!_hasVideo)
                        {
                            _isEndOfStream = true;
                            _position = _duration;
                        }
                        return null;
                    }

                    if (sample == null)
                    {
                        continue;
                    }

                    try
                    {
                        long effectiveHns = timestampHns;
                        if (_isLiveSource)
                        {
                            if (_baseTimestampHns == long.MinValue) _baseTimestampHns = timestampHns;
                            effectiveHns = Math.Max(0, timestampHns - _baseTimestampHns);
                        }
                        var timestamp = TimeSpan.FromTicks(effectiveHns);
                        if (!_hasVideo)
                        {
                            _position = timestamp;
                        }

                        hr = sample.ConvertToContiguousBuffer(out var mediaBuffer);
                        try
                        {
                            if (hr != 0 || mediaBuffer == null)
                            {
                                continue;
                            }

                            hr = mediaBuffer.Lock(out var pBufferData, out _, out int currentLength);
                            if (hr != 0 || pBufferData == IntPtr.Zero || currentLength <= 0)
                            {
                                continue;
                            }

                            try
                            {
                                int bytesPerInputSample = Math.Max(1, _audioBitsPerSample / 8);
                                int sampleFrames = currentLength / (bytesPerInputSample * Math.Max(1, _audioChannels));
                                if (sampleFrames <= 0) continue;

                                var duration = TimeSpan.FromSeconds((double)sampleFrames / _audioSampleRate);
                                var audioFrame = AudioFrame.AllocateFloat32(
                                    _audioSampleRate,
                                    _audioChannels,
                                    sampleFrames,
                                    timestamp,
                                    duration,
                                    _audioFrameNumber,
                                    clearBuffer: false);

                                try
                                {
                                    if (_audioIsFloat)
                                    {
                                        audioFrame.CopyFromFloat(pBufferData, currentLength);
                                    }
                                    else if (_audioBitsPerSample == 32)
                                    {
                                        audioFrame.CopyFromPcm32IntToFloat(pBufferData, currentLength);
                                    }
                                    else if (_audioBitsPerSample == 24)
                                    {
                                        audioFrame.CopyFromPcm24ToFloat(pBufferData, currentLength);
                                    }
                                    else
                                    {
                                        audioFrame.CopyFromPcm16ToFloat(pBufferData, currentLength);
                                    }
                                }
                                catch
                                {
                                    audioFrame.Dispose();
                                    throw;
                                }

                                _audioFrameNumber++;
                                return audioFrame;
                            }
                            finally
                            {
                                mediaBuffer.Unlock();
                            }
                        }
                        finally
                        {
                            if (mediaBuffer != null)
                            {
                                Marshal.ReleaseComObject(mediaBuffer);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(sample);
                    }
                }

                return null;
            }
            catch
            {
                return null;
            }
        }
    }

    private IFrame? ReadNextFrameCore(CancellationToken cancellationToken)
    {
        lock (_readerLock)
        {
            if (!_isOpen || _sourceReader == null || _isEndOfStream)
            {
                return null;
            }

            try
            {
                int attempts = 0;
                while (attempts++ < 100 && !cancellationToken.IsCancellationRequested)
                {
                    int hr = _sourceReader.ReadSample(
                        MF_SOURCE_READER_FIRST_VIDEO_STREAM,
                        0,
                        out _,
                        out uint streamFlags,
                        out long timestampHns,
                        out var sample);

                    if (hr != 0)
                    {
                        throw new MediaDecodeException($"Error reading video frame (HRESULT: 0x{hr:X8})", _currentFilePath);
                    }

                    if ((streamFlags & MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                    {
                        _isEndOfStream = true;
                        _position = _duration;
                        return null;
                    }

                    if (sample == null)
                    {
                        continue;
                    }

                    try
                    {
                        long effectiveHns = timestampHns;
                        if (_isLiveSource)
                        {
                            if (_baseTimestampHns == long.MinValue) _baseTimestampHns = timestampHns;
                            effectiveHns = Math.Max(0, timestampHns - _baseTimestampHns);
                        }
                        var timestamp = TimeSpan.FromTicks(effectiveHns);
                        _position = timestamp;

                        hr = sample.ConvertToContiguousBuffer(out var mediaBuffer);
                        try
                        {
                            if (hr != 0 || mediaBuffer == null)
                            {
                                continue;
                            }

                            hr = mediaBuffer.Lock(out var pBufferData, out _, out int currentLength);
                            if (hr != 0 || pBufferData == IntPtr.Zero)
                            {
                                continue;
                            }

                            try
                            {
                                var interval = TimeSpan.FromSeconds(1.0 / _frameRate);
                                var frame = VideoFrame.AllocateBgra32(_width, _height, timestamp, interval, _frameNumber, clearBuffer: false);
                                try
                                {
                                    // MFVideoFormat_RGB32 is X8R8G8B8 with X=0; enforce A=0xFF so WPF Bgra32 displays opaque video.
                                    CopyRgb32AsOpaqueBgra32(pBufferData, currentLength, _width, _height, _sourceStride, frame.Data, frame.Stride);
                                }
                                catch
                                {
                                    frame.Dispose();
                                    throw;
                                }

                                _frameNumber++;
                                return frame;
                            }
                            finally
                            {
                                mediaBuffer.Unlock();
                            }
                        }
                        finally
                        {
                            if (mediaBuffer != null)
                            {
                                Marshal.ReleaseComObject(mediaBuffer);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(sample);
                    }
                }

                return null;
            }
            catch (Exception ex) when (ex is not MediaDecodeException)
            {
                throw new MediaDecodeException($"Frame read error from '{_currentFilePath}': {ex.Message}", _currentFilePath, ex);
            }
        }
    }

    internal static unsafe void CopyRgb32AsOpaqueBgra32(
        IntPtr srcPtr,
        int srcByteLength,
        int width,
        int height,
        int srcStride,
        IntPtr dstPtr,
        int dstStride)
    {
        bool isBottomUp = srcStride < 0;
        int absSrcStride = Math.Abs(srcStride);
        int rowBytes = width * 4;
        if (absSrcStride < rowBytes)
        {
            absSrcStride = rowBytes;
        }

        byte* srcBase = (byte*)srcPtr;
        byte* dstBase = (byte*)dstPtr;
        bool le = BitConverter.IsLittleEndian;

        for (int y = 0; y < height; y++)
        {
            int srcY = isBottomUp ? (height - 1 - y) : y;
            long srcOffset = (long)srcY * absSrcStride;
            if (srcOffset >= srcByteLength)
            {
                continue;
            }

            int availableBytes = (int)Math.Min(rowBytes, srcByteLength - srcOffset);
            int pixelsToCopy = availableBytes / 4;

            uint* pSrc = (uint*)(srcBase + srcOffset);
            uint* pDst = (uint*)(dstBase + ((long)y * dstStride));

            int x = 0;
            if (le)
            {
                if (Vector256.IsHardwareAccelerated && pixelsToCopy >= 8)
                {
                    var alphaMask256 = Vector256.Create(0xFF000000u);
                    int vecEnd = pixelsToCopy - (pixelsToCopy & 7);
                    for (; x < vecEnd; x += 8)
                    {
                        var v = Vector256.Load(pSrc + x);
                        Vector256.Store(v | alphaMask256, pDst + x);
                    }
                }
                else if (Vector128.IsHardwareAccelerated && pixelsToCopy >= 4)
                {
                    var alphaMask128 = Vector128.Create(0xFF000000u);
                    int vecEnd = pixelsToCopy - (pixelsToCopy & 3);
                    for (; x < vecEnd; x += 4)
                    {
                        var v = Vector128.Load(pSrc + x);
                        Vector128.Store(v | alphaMask128, pDst + x);
                    }
                }

                for (; x < pixelsToCopy; x++)
                {
                    pDst[x] = pSrc[x] | 0xFF000000u;
                }
            }
            else
            {
                for (; x < pixelsToCopy; x++)
                {
                    pDst[x] = pSrc[x] | 0x000000FFu;
                }
            }
        }
    }

    public Task<bool> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        if (!_isOpen || _sourceReader == null) return Task.FromResult(false);
        if (_isLiveSource) return Task.FromResult(true);

        return RunOnMtaAsync(() =>
        {
            lock (_readerLock)
            {
                if (!_isOpen || _sourceReader == null) return false;
                try
                {
                    if (position < TimeSpan.Zero) position = TimeSpan.Zero;
                    if (position > _duration && _duration > TimeSpan.Zero) position = _duration;

                    var pvar = Marshal.AllocCoTaskMem(24);
                    try
                    {
                        for (int i = 0; i < 24; i++) Marshal.WriteByte(pvar, i, 0);
                        Marshal.WriteInt16(pvar, 0, 20); // VT_I8
                        Marshal.WriteInt64(pvar, 8, position.Ticks);

                        var guidNull = Guid.Empty;
                        int hr = _sourceReader.SetCurrentPosition(ref guidNull, pvar);
                        if (hr == 0)
                        {
                            _sourceReader.Flush(MF_SOURCE_READER_ALL_STREAMS);
                            _position = position;
                            _frameNumber = (long)(_position.TotalSeconds * _frameRate);
                            _isEndOfStream = position >= _duration && _duration > TimeSpan.Zero;
                            _isAudioEndOfStream = !_hasAudio || _isEndOfStream;
                            return true;
                        }
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(pvar);
                    }

                    return false;
                }
                catch
                {
                    return false;
                }
            }
        });
    }

    public void Close()
    {
        IMFSourceReader? readerToRelease = null;
        IMFActivate? activateToRelease = null;
        lock (_readerLock)
        {
            if (_sourceReader != null)
            {
                readerToRelease = _sourceReader;
                _sourceReader = null;
            }
            if (_activeCaptureActivate != null)
            {
                activateToRelease = _activeCaptureActivate;
                _activeCaptureActivate = null;
            }
            _isOpen = false;
            _isLiveSource = false;
            _baseTimestampHns = long.MinValue;
            _hasVideo = true;
            _hasAudio = false;
            _isEndOfStream = false;
            _isAudioEndOfStream = true;
            _position = TimeSpan.Zero;
            _frameNumber = 0;
            _audioFrameNumber = 0;
            _currentFilePath = null;
        }

        if (readerToRelease != null || activateToRelease != null)
        {
            RunOnMta(() =>
            {
                if (readerToRelease != null)
                {
                    try { Marshal.ReleaseComObject(readerToRelease); } catch { }
                }
                if (activateToRelease != null)
                {
                    try { activateToRelease.ShutdownObject(); } catch { }
                    try { Marshal.ReleaseComObject(activateToRelease); } catch { }
                }
            });
        }
    }

    public void Dispose()
    {
        Close();
    }

    private static TimeSpan ReadDuration(IMFSourceReader reader)
    {
        IntPtr pvar = IntPtr.Zero;
        try
        {
            pvar = Marshal.AllocCoTaskMem(24);
            for (int i = 0; i < 24; i++) Marshal.WriteByte(pvar, i, 0);

            var guidDuration = MF_PD_DURATION;
            int hr = reader.GetPresentationAttribute(MF_SOURCE_READER_MEDIASOURCE, ref guidDuration, pvar);
            if (hr == 0)
            {
                ushort vt = unchecked((ushort)Marshal.ReadInt16(pvar, 0));
                if (vt == 21 || vt == 20) // VT_UI8 or VT_I8
                {
                    long ticks = Marshal.ReadInt64(pvar, 8);
                    if (ticks > 0)
                    {
                        return TimeSpan.FromTicks(ticks);
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (pvar != IntPtr.Zero)
            {
                try { PropVariantClear(pvar); } catch { }
                Marshal.FreeCoTaskMem(pvar);
            }
        }

        return TimeSpan.Zero;
    }

    private static (int Width, int Height, int Stride, double FrameRate) ReadVideoFormat(IMFSourceReader reader)
    {
        int width = 1920;
        int height = 1080;
        int stride = 0;
        double fps = 25.0;

        try
        {
            int hr = reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, out var mediaType);
            if (hr == 0 && mediaType != null)
            {
                try
                {
                    var guidFrameSize = MF_MT_FRAME_SIZE;
                    if (mediaType.GetUINT64(ref guidFrameSize, out ulong sizeVal) == 0)
                    {
                        width = (int)(sizeVal >> 32);
                        height = (int)(sizeVal & 0xFFFFFFFF);
                    }

                    var guidDefaultStride = MF_MT_DEFAULT_STRIDE;
                    if (mediaType.GetUINT32(ref guidDefaultStride, out uint strideVal) == 0)
                    {
                        stride = unchecked((int)strideVal);
                    }

                    var guidFrameRate = MF_MT_FRAME_RATE;
                    if (mediaType.GetUINT64(ref guidFrameRate, out ulong rateVal) == 0)
                    {
                        uint num = (uint)(rateVal >> 32);
                        uint den = (uint)(rateVal & 0xFFFFFFFF);
                        if (den > 0) fps = (double)num / den;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(mediaType);
                }
            }
        }
        catch { }

        if (stride == 0 && width > 0)
        {
            stride = width * 4;
        }

        return (width, height, stride, fps);
    }

    private static string ReadVideoScanLabel(IMFSourceReader reader)
    {
        try
        {
            int hr = reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, out var mediaType);
            if (hr == 0 && mediaType != null)
            {
                try
                {
                    var guidInterlace = MF_MT_INTERLACE_MODE;
                    if (mediaType.GetUINT32(ref guidInterlace, out uint mode) == 0)
                    {
                        return mode switch
                        {
                            3 or 5 => "Field1First",
                            4 or 6 => "Field2First",
                            7 => "Mixed",
                            _ => "Progressive"
                        };
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(mediaType);
                }
            }
        }
        catch { }

        return "Progressive";
    }

    private static string? ReadAudioFormatSummary(IMFSourceReader reader)
    {
        try
        {
            int hr = reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_AUDIO_STREAM, out var mediaType);
            if (hr == 0 && mediaType != null)
            {
                try
                {
                    int sampleRate = 48000;
                    int channels = 2;
                    int bits = 16;

                    var guidSr = MF_MT_AUDIO_SAMPLES_PER_SECOND;
                    if (mediaType.GetUINT32(ref guidSr, out uint sr) == 0 && sr > 0)
                        sampleRate = (int)sr;

                    var guidCh = MF_MT_AUDIO_NUM_CHANNELS;
                    if (mediaType.GetUINT32(ref guidCh, out uint ch) == 0 && ch > 0)
                        channels = (int)ch;

                    var guidBps = MF_MT_AUDIO_BITS_PER_SAMPLE;
                    if (mediaType.GetUINT32(ref guidBps, out uint b) == 0 && b > 0)
                        bits = (int)b;

                    return $"{sampleRate / 1000.0:0.00}KHz {channels}Ch {bits}Bits";
                }
                finally
                {
                    Marshal.ReleaseComObject(mediaType);
                }
            }
        }
        catch { }

        return null;
    }

    private static bool ProbeStreamExists(IMFSourceReader reader, uint streamIndex)
    {
        try
        {
            int hr = reader.GetCurrentMediaType(streamIndex, out var mt);
            if (hr == 0 && mt != null)
            {
                Marshal.ReleaseComObject(mt);
                return true;
            }
        }
        catch { }
        return false;
    }

    private sealed record StreamConfigResult(bool HasVideo, bool HasAudio, uint AudioStreamIndex, int SampleRate, int Channels, int BitsPerSample, bool IsFloat);

    private static uint ResolveAudioStreamIndex(IMFSourceReader reader, int preferredTrackIndex)
    {
        if (preferredTrackIndex < 0) return MF_SOURCE_READER_FIRST_AUDIO_STREAM;

        int audioFound = 0;
        for (uint s = 0; s < 16; s++)
        {
            try
            {
                int hr = reader.GetCurrentMediaType(s, out var mt);
                if (hr != 0 || mt == null) break;
                try
                {
                    var guidMajor = MF_MT_MAJOR_TYPE;
                    if (mt.GetGUID(ref guidMajor, out Guid major) == 0 && major == MFMediaType_Audio)
                    {
                        if (audioFound == preferredTrackIndex) return s;
                        audioFound++;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(mt);
                }
            }
            catch
            {
                break;
            }
        }
        return MF_SOURCE_READER_FIRST_AUDIO_STREAM;
    }

    private static StreamConfigResult ConfigureOutputStreams(IMFSourceReader reader, string filePath, int preferredAudioTrack)
    {
        reader.SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS, false);

        bool hasVideo = false;
        if (reader.SetStreamSelection(MF_SOURCE_READER_FIRST_VIDEO_STREAM, true) == 0 &&
            ProbeStreamExists(reader, MF_SOURCE_READER_FIRST_VIDEO_STREAM))
        {
            int hr = MFCreateMediaType(out var outputType);
            if (hr != 0 || outputType == null)
            {
                throw new MediaDecodeException($"Failed to create video output media type (HRESULT: 0x{hr:X8})", filePath);
            }

            try
            {
                var guidMajor = MF_MT_MAJOR_TYPE;
                var guidVideo = MFMediaType_Video;
                outputType.SetGUID(ref guidMajor, ref guidVideo);

                var guidSubtype = MF_MT_SUBTYPE;
                var guidRgb32 = MFVideoFormat_RGB32;
                outputType.SetGUID(ref guidSubtype, ref guidRgb32);

                hr = reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, IntPtr.Zero, outputType);
                if (hr != 0)
                {
                    throw new MediaDecodeException($"Failed to configure RGB32 video decoder for '{filePath}' (HRESULT: 0x{hr:X8})", filePath);
                }
                hasVideo = true;
            }
            finally
            {
                Marshal.ReleaseComObject(outputType);
            }
        }
        else
        {
            reader.SetStreamSelection(MF_SOURCE_READER_FIRST_VIDEO_STREAM, false);
        }

        bool hasAudio = false;
        int sampleRate = 48000;
        int channels = 2;
        int bitsPerSample = 32;
        bool isFloat = true;
        uint audioStreamIdx = ResolveAudioStreamIndex(reader, preferredAudioTrack);

        if (reader.SetStreamSelection(audioStreamIdx, true) == 0 &&
            ProbeStreamExists(reader, audioStreamIdx))
        {
            int hr = MFCreateMediaType(out var audioType);
            if (hr == 0 && audioType != null)
            {
                try
                {
                    var guidMajor = MF_MT_MAJOR_TYPE;
                    var guidAudio = MFMediaType_Audio;
                    audioType.SetGUID(ref guidMajor, ref guidAudio);

                    var guidSubtype = MF_MT_SUBTYPE;
                    var guidFloat = MFAudioFormat_Float;
                    audioType.SetGUID(ref guidSubtype, ref guidFloat);

                    var guidCh = MF_MT_AUDIO_NUM_CHANNELS;
                    audioType.SetUINT32(ref guidCh, 2);

                    var guidSr = MF_MT_AUDIO_SAMPLES_PER_SECOND;
                    audioType.SetUINT32(ref guidSr, 48000);

                    hr = reader.SetCurrentMediaType(audioStreamIdx, IntPtr.Zero, audioType);
                    if (hr != 0)
                    {
                        // Retry requesting IEEE float at native channels & sample rate
                        MFCreateMediaType(out var nativeFloatType);
                        if (nativeFloatType != null)
                        {
                            try
                            {
                                nativeFloatType.SetGUID(ref guidMajor, ref guidAudio);
                                nativeFloatType.SetGUID(ref guidSubtype, ref guidFloat);
                                hr = reader.SetCurrentMediaType(audioStreamIdx, IntPtr.Zero, nativeFloatType);
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(nativeFloatType);
                            }
                        }
                    }

                    if (hr != 0)
                    {
                        // Fallback to 16-bit PCM
                        MFCreateMediaType(out var pcmType);
                        if (pcmType != null)
                        {
                            try
                            {
                                var guidPcm = MFAudioFormat_PCM;
                                pcmType.SetGUID(ref guidMajor, ref guidAudio);
                                pcmType.SetGUID(ref guidSubtype, ref guidPcm);
                                hr = reader.SetCurrentMediaType(audioStreamIdx, IntPtr.Zero, pcmType);
                                if (hr == 0) isFloat = false;
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(pcmType);
                            }
                        }
                    }

                    if (hr == 0 && reader.GetCurrentMediaType(audioStreamIdx, out var actualAudioType) == 0 && actualAudioType != null)
                    {
                        try
                        {
                            if (actualAudioType.GetUINT32(ref guidCh, out uint chVal) == 0 && chVal > 0)
                                channels = (int)chVal;
                            if (actualAudioType.GetUINT32(ref guidSr, out uint srVal) == 0 && srVal > 0)
                                sampleRate = (int)srVal;

                            var guidBps = MF_MT_AUDIO_BITS_PER_SAMPLE;
                            if (actualAudioType.GetUINT32(ref guidBps, out uint bpsVal) == 0 && bpsVal > 0)
                                bitsPerSample = (int)bpsVal;

                            if (actualAudioType.GetGUID(ref guidSubtype, out Guid actualSub) == 0)
                                isFloat = actualSub == MFAudioFormat_Float;

                            hasAudio = true;
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(actualAudioType);
                        }
                    }
                    else
                    {
                        reader.SetStreamSelection(audioStreamIdx, false);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(audioType);
                }
            }
        }
        else
        {
            reader.SetStreamSelection(audioStreamIdx, false);
        }

        if (!hasVideo && !hasAudio)
        {
            throw new MediaDecodeException($"No decodable video or audio stream found in '{filePath}'.", filePath);
        }

        return new StreamConfigResult(hasVideo, hasAudio, audioStreamIdx, sampleRate, channels, bitsPerSample, isFloat);
    }

    private static CaptureDeviceInfo? FindMatchingCaptureDevice(IReadOnlyList<CaptureDeviceInfo> devices, string camUri)
    {
        if (devices.Count == 0) return null;
        var key = camUri.StartsWith("cam://", StringComparison.OrdinalIgnoreCase)
            ? camUri["cam://".Length..].Trim()
            : camUri.Trim();
        if (int.TryParse(key, out int idx))
        {
            return idx >= 0 && idx < devices.Count ? devices[idx] : null;
        }
        return devices.FirstOrDefault(d =>
            string.Equals(d.SymbolicLink, key, StringComparison.OrdinalIgnoreCase) ||
            d.FriendlyName.Contains(key, StringComparison.OrdinalIgnoreCase));
    }

    private static IMFActivate ActivateCaptureDeviceByUri(string camUri, out string friendlyName)
    {
        IMFAttributes? attr = null;
        IntPtr ppDevices = IntPtr.Zero;
        uint count = 0;
        var key = camUri.StartsWith("cam://", StringComparison.OrdinalIgnoreCase)
            ? camUri["cam://".Length..].Trim()
            : camUri.Trim();
        bool hasIndex = int.TryParse(key, out int targetIdx);

        try
        {
            if (MFCreateAttributes(out attr, 1) != 0 || attr == null)
            {
                throw new MediaDecodeException("Failed to create Media Foundation capture enumeration attributes.", camUri);
            }
            var attrKey = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE;
            var vidCap = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID;
            attr.SetGUID(ref attrKey, ref vidCap);

            if (MFEnumDeviceSources(attr, out ppDevices, out count) != 0 || count == 0 || ppDevices == IntPtr.Zero)
            {
                throw new MediaDecodeException("No connected Windows camera or video capture card found.", camUri);
            }

            var friendlyKey = MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME;
            var linkKey = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK;

            IMFActivate? chosen = null;
            friendlyName = "Capture Device";

            try
            {
                for (int i = 0; i < count; i++)
                {
                    IntPtr pUnk = Marshal.ReadIntPtr(ppDevices, i * IntPtr.Size);
                    if (pUnk == IntPtr.Zero) continue;
                    var activate = (IMFActivate)Marshal.GetObjectForIUnknown(pUnk);
                    Marshal.Release(pUnk);

                    bool keepActivate = false;
                    try
                    {
                        string fName = $"Camera {i + 1}";
                        if (activate.GetAllocatedString(ref friendlyKey, out var n, out _) == 0 && !string.IsNullOrWhiteSpace(n))
                            fName = n;
                        string sLink = string.Empty;
                        if (activate.GetAllocatedString(ref linkKey, out var l, out _) == 0 && !string.IsNullOrWhiteSpace(l))
                            sLink = l;

                        bool match = hasIndex
                            ? (i == targetIdx)
                            : (string.Equals(sLink, key, StringComparison.OrdinalIgnoreCase) || fName.Contains(key, StringComparison.OrdinalIgnoreCase));

                        if (chosen == null && match)
                        {
                            chosen = activate;
                            friendlyName = fName;
                            keepActivate = true;
                        }
                    }
                    finally
                    {
                        if (!keepActivate)
                        {
                            Marshal.ReleaseComObject(activate);
                        }
                    }
                }

                if (chosen == null)
                {
                    throw new MediaDecodeException($"Capture device '{camUri}' not found ({count} device(s) attached).", camUri);
                }
                var result = chosen;
                chosen = null;
                return result;
            }
            finally
            {
                if (chosen != null)
                {
                    try { Marshal.ReleaseComObject(chosen); } catch { }
                }
            }
        }
        finally
        {
            if (ppDevices != IntPtr.Zero) Marshal.FreeCoTaskMem(ppDevices);
            if (attr != null) Marshal.ReleaseComObject(attr);
        }
    }

    #region Media Foundation COM Interop

    private static readonly Guid MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE = new("c60ac5fe-252a-478f-a0ef-bc8fa5f7cad3");
    private static readonly Guid MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID = new("8ac3587a-4ae7-42d8-99e0-0a6013eef90f");
    private static readonly Guid MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME = new("60d0e559-52f8-4fa2-bbce-acdb34a8ec01");
    private static readonly Guid MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK = new("58f0aad8-22bf-4f8a-bb3d-d2c4978c6e2f");
    private static readonly Guid IID_IMFMediaSource = new("279a808d-aec7-40c8-9c6b-a6b492c78a66");

    private const uint MF_SOURCE_READER_ALL_STREAMS = 0xFFFFFFFE;
    private const uint MF_SOURCE_READER_FIRST_AUDIO_STREAM = 0xFFFFFFFD;
    private const uint MF_SOURCE_READER_FIRST_VIDEO_STREAM = 0xFFFFFFFC;
    private const uint MF_SOURCE_READER_MEDIASOURCE = 0xFFFFFFFF;
    private const uint MF_SOURCE_READERF_ENDOFSTREAM = 0x00000001;

    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFAudioFormat_Float = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static readonly Guid MF_PD_DURATION = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static readonly Guid MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING = new("fb394f3d-ccf1-42ee-bbb3-f9b845d5681d");
    private static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("a634a91c-822b-41b9-a494-4de4643612b0");

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType([MarshalAs(UnmanagedType.Interface)] out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes([MarshalAs(UnmanagedType.Interface)] out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(IntPtr pvar);

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IntPtr pTheirs, int MatchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] out string ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, [In, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IntPtr pDest);
    }

    [DllImport("mfreadwrite.dll", ExactSpelling = true)]
    private static extern int MFCreateSourceReaderFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string pwszURL,
        [MarshalAs(UnmanagedType.Interface)] IMFAttributes? pAttributes,
        [MarshalAs(UnmanagedType.Interface)] out IMFSourceReader ppSourceReader);

    [DllImport("mfreadwrite.dll", ExactSpelling = true)]
    private static extern int MFCreateSourceReaderFromMediaSource(
        [MarshalAs(UnmanagedType.IUnknown)] object pMediaSource,
        [MarshalAs(UnmanagedType.Interface)] IMFAttributes? pAttributes,
        [MarshalAs(UnmanagedType.Interface)] out IMFSourceReader ppSourceReader);

    [DllImport("mf.dll", ExactSpelling = true)]
    private static extern int MFEnumDeviceSources(
        [MarshalAs(UnmanagedType.Interface)] IMFAttributes pAttributes,
        out IntPtr pppSourceActivate,
        out uint pcSourceActivate);

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("7FEE9E9A-4A89-47A6-899C-B6A53A70FB67")]
    private interface IMFActivate
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IntPtr pTheirs, int MatchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] out string ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, [In, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IntPtr pDest);
        [PreserveSig] int ActivateObject(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        [PreserveSig] int ShutdownObject();
        [PreserveSig] int DetachObject();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
    private interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] out bool pfSelected);
        [PreserveSig] int SetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] bool fSelected);
        [PreserveSig] int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, [MarshalAs(UnmanagedType.Interface)] out IMFMediaType ppMediaType);
        [PreserveSig] int GetCurrentMediaType(uint dwStreamIndex, [MarshalAs(UnmanagedType.Interface)] out IMFMediaType ppMediaType);
        [PreserveSig] int SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, [MarshalAs(UnmanagedType.Interface)] IMFMediaType pMediaType);
        [PreserveSig] int SetCurrentPosition(ref Guid guidTimeFormat, IntPtr varPosition);
        [PreserveSig] int ReadSample(
            uint dwStreamIndex,
            uint dwControlFlags,
            out uint pdwActualStreamIndex,
            out uint pdwStreamFlags,
            out long pllTimestamp,
            [MarshalAs(UnmanagedType.Interface)] out IMFSample ppSample);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int GetServiceForStream(uint dwStreamIndex, ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
        [PreserveSig] int GetPresentationAttribute(uint dwStreamIndex, ref Guid guidAttributeId, IntPtr pvarAttribute);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
    private interface IMFMediaType
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IntPtr pTheirs, int MatchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] out string ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, [In, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IntPtr pDest);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    private interface IMFSample
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IntPtr pTheirs, int MatchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] out string ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, [Out, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, [In, MarshalAs(UnmanagedType.LPArray)] byte[] pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IntPtr pDest);
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long pllSampleTime);
        [PreserveSig] int SetSampleTime(long llSampleTime);
        [PreserveSig] int GetSampleDuration(out long pllSampleDuration);
        [PreserveSig] int SetSampleDuration(long llSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, [MarshalAs(UnmanagedType.Interface)] out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer([MarshalAs(UnmanagedType.Interface)] out IMFMediaBuffer ppBuffer);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045fa593-8799-42b8-bc8d-8968c6453507")]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out int pcbMaxLength, out int pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out int pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(int cbCurrentLength);
        [PreserveSig] int GetMaxLength(out int pcbMaxLength);
    }

    #endregion
}
