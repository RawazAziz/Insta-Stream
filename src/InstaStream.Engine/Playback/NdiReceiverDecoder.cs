using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Interfaces;
using InstaStream.Engine.Output;

namespace InstaStream.Engine.Playback;

/// <summary>
/// Real-time NDI network stream receiver decoder implementing IMediaDecoder.
/// Discovers/connects to live NDI sources on the LAN (ndi://&lt;source-name&gt;) using Processing.NDI.Lib.dll
/// and delivers opaque BGRA32 video frames plus interleaved IEEE float32 audio frames.
/// </summary>
public sealed class NdiReceiverDecoder : IMediaDecoder
{
    public const string SchemePrefix = "ndi://";

    private const uint FourCC_BGRA = 0x41524742u; // 'B','G','R','A'
    private const uint FourCC_BGRX = 0x58524742u; // 'B','G','R','X'
    private const int ColorFormat_BGRX_BGRA = 0;
    private const int Bandwidth_Highest = 100;
    private const int FrameType_None = 0;
    private const int FrameType_Video = 1;
    private const int FrameType_Audio = 2;

    private readonly object _lock = new();
    private readonly ConcurrentQueue<AudioFrame> _audioQueue = new();

    private IntPtr _dllHandle = IntPtr.Zero;
    private IntPtr _recvHandle = IntPtr.Zero;
    private NDIlib_initialize_delegate? _fnInit;
    private NDIlib_recv_create_v3_delegate? _fnRecvCreateV3;
    private NDIlib_recv_destroy_delegate? _fnRecvDestroy;
    private NDIlib_recv_capture_v2_delegate? _fnRecvCaptureV2;
    private NDIlib_recv_free_video_v2_delegate? _fnFreeVideoV2;
    private NDIlib_recv_free_audio_v2_delegate? _fnFreeAudioV2;

    private int _width = 1920;
    private int _height = 1080;
    private double _frameRate = 25.0;
    private int _audioSampleRate = 48000;
    private int _audioChannels = 2;
    private TimeSpan _position = TimeSpan.Zero;
    private TimeSpan _nextAudioTimestamp = TimeSpan.Zero;
    private long _frameNumber = 0;
    private long _audioFrameNumber = 0;
    private bool _isOpen;
    private bool _isEndOfStream;
    private bool _disposed;
    private int _activeCaptureCalls;
    private IntPtr _pendingDestroyHandle = IntPtr.Zero;
    private NDIlib_recv_destroy_delegate? _pendingDestroyFn;

    public bool HasVideo => true;
    public bool HasAudio => true;
    public int AudioSampleRate => _audioSampleRate;
    public int AudioChannels => _audioChannels;
    public TimeSpan Duration => TimeSpan.Zero; // Endless live input unless trimmed by OutPoint
    public TimeSpan Position => _position;
    public bool IsEndOfStream => _isEndOfStream;

    public bool CanHandle(string filePath)
        => !string.IsNullOrWhiteSpace(filePath) && filePath.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase);

    public static string ExtractSourceName(string ndiUri)
    {
        if (string.IsNullOrWhiteSpace(ndiUri)) return string.Empty;
        return ndiUri.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase)
            ? ndiUri[SchemePrefix.Length..].Trim()
            : ndiUri.Trim();
    }

    public Task<MediaMetadata> ReadMetadataAsync(string filePath)
    {
        var sourceName = ExtractSourceName(filePath);
        if (string.IsNullOrWhiteSpace(sourceName))
        {
            throw new MediaDecodeException("NDI source name cannot be empty (use ndi://<NDI Source Name>).", filePath);
        }

        if (NdiOutputService.ResolveNdiLibraryPath() == null)
        {
            throw new MediaDecodeException("NDI Runtime library not found on this machine.", filePath);
        }

        return Task.FromResult(new MediaMetadata(
            Duration: TimeSpan.Zero,
            Width: _width,
            Height: _height,
            FrameRate: _frameRate,
            VideoCodec: $"NDI-Live ({sourceName})",
            AudioCodec: "NDI-Float32",
            FileSize: 0));
    }

    public Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default)
    {
        Close();
        var sourceName = ExtractSourceName(filePath);
        if (string.IsNullOrWhiteSpace(sourceName))
        {
            throw new MediaDecodeException("NDI source name cannot be empty.", filePath);
        }

        if (!NdiOutputService.TryAcquireSharedRuntime(out var handle, out var err))
        {
            throw new MediaDecodeException(err ?? "NDI Runtime library could not be loaded.", filePath);
        }

        return Task.Run(() =>
        {
            try
            {
                lock (_lock)
                {
                    if (_disposed)
                    {
                        return false;
                    }
                    _dllHandle = handle;

                    _fnInit = GetExport<NDIlib_initialize_delegate>("NDIlib_initialize");
                    _fnRecvCreateV3 = GetExport<NDIlib_recv_create_v3_delegate>("NDIlib_recv_create_v3");
                    _fnRecvDestroy = GetExport<NDIlib_recv_destroy_delegate>("NDIlib_recv_destroy");
                    _fnRecvCaptureV2 = GetExport<NDIlib_recv_capture_v2_delegate>("NDIlib_recv_capture_v2");
                    _fnFreeVideoV2 = GetExport<NDIlib_recv_free_video_v2_delegate>("NDIlib_recv_free_video_v2");
                    _fnFreeAudioV2 = GetExport<NDIlib_recv_free_audio_v2_delegate>("NDIlib_recv_free_audio_v2");

                    IntPtr srcNamePtr = Marshal.StringToCoTaskMemUTF8(sourceName);
                    IntPtr recvNamePtr = Marshal.StringToCoTaskMemUTF8("InstaStream NDI Receiver");
                    try
                    {
                        var desc = new NDIlib_recv_create_v3_t
                        {
                            source_to_connect_to = new NDIlib_source_t
                            {
                                p_ndi_name = srcNamePtr,
                                p_url_address = IntPtr.Zero
                            },
                            color_format = ColorFormat_BGRX_BGRA,
                            bandwidth = Bandwidth_Highest,
                            allow_video_fields = false,
                            p_ndi_recv_name = recvNamePtr
                        };

                        _recvHandle = _fnRecvCreateV3(ref desc);
                        if (_recvHandle == IntPtr.Zero)
                        {
                            throw new MediaDecodeException($"Failed to create NDI receiver for '{sourceName}'.", filePath);
                        }
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(srcNamePtr);
                        Marshal.FreeCoTaskMem(recvNamePtr);
                    }

                    _position = TimeSpan.Zero;
                    _nextAudioTimestamp = TimeSpan.Zero;
                    _frameNumber = 0;
                    _audioFrameNumber = 0;
                    _isEndOfStream = false;
                    _isOpen = true;
                    return true;
                }
            }
            catch
            {
                Close();
                throw;
            }
        }, cancellationToken);
    }

    public Task<IFrame?> ReadNextFrameAsync(CancellationToken cancellationToken = default)
    {
        if (!_isOpen || _isEndOfStream) return Task.FromResult<IFrame?>(null);
        return Task.Run<IFrame?>(() => ReadNextVideoCore(cancellationToken), cancellationToken);
    }

    private unsafe IFrame? ReadNextVideoCore(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested && sw.ElapsedMilliseconds < 1200)
        {
            IntPtr recv;
            NDIlib_recv_capture_v2_delegate? captureFn;
            NDIlib_recv_free_video_v2_delegate? freeVideoFn;
            NDIlib_recv_free_audio_v2_delegate? freeAudioFn;
            lock (_lock)
            {
                if (!_isOpen || _disposed || _recvHandle == IntPtr.Zero) return null;
                recv = _recvHandle;
                captureFn = _fnRecvCaptureV2;
                freeVideoFn = _fnFreeVideoV2;
                freeAudioFn = _fnFreeAudioV2;
                Interlocked.Increment(ref _activeCaptureCalls);
            }

            try
            {
                if (captureFn == null) return null;

                NDIlib_video_frame_v2_t vFrame = default;
                NDIlib_audio_frame_v2_t aFrame = default;
                int fType = captureFn(recv, ref vFrame, ref aFrame, IntPtr.Zero, 60);

                if (fType == FrameType_Audio && aFrame.p_data != IntPtr.Zero && aFrame.no_samples > 0 && aFrame.no_channels > 0)
                {
                    try
                    {
                        EnqueueNdiAudioFrame(ref aFrame);
                    }
                    finally
                    {
                        freeAudioFn?.Invoke(recv, ref aFrame);
                    }
                    continue;
                }

                if (fType == FrameType_Video && vFrame.p_data != IntPtr.Zero && vFrame.xres > 0 && vFrame.yres > 0)
                {
                    try
                    {
                        _width = vFrame.xres;
                        _height = vFrame.yres;
                        if (vFrame.frame_rate_N > 0 && vFrame.frame_rate_D > 0)
                        {
                            _frameRate = Math.Clamp((double)vFrame.frame_rate_N / vFrame.frame_rate_D, 1.0, 120.0);
                        }
                        var interval = TimeSpan.FromSeconds(1.0 / _frameRate);
                        var frame = VideoFrame.AllocateBgra32(_width, _height, _position, interval, _frameNumber);

                        bool forceOpaque = vFrame.FourCC == FourCC_BGRX;
                        int srcStride = vFrame.line_stride_in_bytes > 0 ? vFrame.line_stride_in_bytes : _width * 4;
                        CopyNdiVideo(vFrame.p_data, srcStride, _width, _height, frame.Data, frame.Stride, forceOpaque);

                        _position += interval;
                        _frameNumber++;
                        return frame;
                    }
                    finally
                    {
                        freeVideoFn?.Invoke(recv, ref vFrame);
                    }
                }
            }
            finally
            {
                if (Interlocked.Decrement(ref _activeCaptureCalls) == 0)
                {
                    IntPtr toDestroy = IntPtr.Zero;
                    NDIlib_recv_destroy_delegate? destroyFn = null;
                    lock (_lock)
                    {
                        if (_activeCaptureCalls == 0 && _pendingDestroyHandle != IntPtr.Zero)
                        {
                            toDestroy = _pendingDestroyHandle;
                            destroyFn = _pendingDestroyFn;
                            _pendingDestroyHandle = IntPtr.Zero;
                            _pendingDestroyFn = null;
                        }
                    }
                    if (toDestroy != IntPtr.Zero && destroyFn != null)
                    {
                        try { destroyFn(toDestroy); } catch { }
                    }
                }
            }
        }

        // Keep live feed alive instead of terminating playback if source briefly stalls or has not connected yet
        var holdInterval = TimeSpan.FromSeconds(1.0 / _frameRate);
        var black = VideoFrame.AllocateBgra32(_width, _height, _position, holdInterval, _frameNumber++, clearBuffer: false);
        new Span<uint>((uint*)black.Data, black.BufferSize / 4).Fill(0xFF000000u);
        _position += holdInterval;
        return black;
    }

    private unsafe void EnqueueNdiAudioFrame(ref NDIlib_audio_frame_v2_t aFrame)
    {
        int sr = aFrame.sample_rate > 0 ? aFrame.sample_rate : 48000;
        int ch = aFrame.no_channels > 0 ? aFrame.no_channels : 2;
        int samples = aFrame.no_samples;
        _audioSampleRate = sr;
        _audioChannels = ch;

        var duration = TimeSpan.FromSeconds((double)samples / sr);
        // Advance monotonic audio PTS by sample duration instead of pinning every packet to video _position.
        TimeSpan audioTs;
        if (_audioFrameNumber == 0 || Math.Abs((_nextAudioTimestamp - _position).TotalMilliseconds) > 500)
        {
            audioTs = _position;
        }
        else
        {
            audioTs = _nextAudioTimestamp;
        }
        _nextAudioTimestamp = audioTs + duration;
        var af = AudioFrame.AllocateFloat32(sr, ch, samples, audioTs, duration, _audioFrameNumber++, clearBuffer: false);

        float* pDst = (float*)af.Data;
        int channelStrideFloats = aFrame.channel_stride_in_bytes > 0 ? aFrame.channel_stride_in_bytes / 4 : samples;
        float* pSrcBase = (float*)aFrame.p_data;

        for (int s = 0; s < samples; s++)
        {
            for (int c = 0; c < ch; c++)
            {
                pDst[s * ch + c] = pSrcBase[c * channelStrideFloats + s];
            }
        }

        lock (_lock)
        {
            if (!_isOpen || _disposed)
            {
                af.Dispose();
                return;
            }
            _audioQueue.Enqueue(af);
            while (_audioQueue.Count > 24 && _audioQueue.TryDequeue(out var dropped))
            {
                dropped.Dispose();
            }
        }
    }

    public Task<IAudioFrame?> ReadNextAudioFrameAsync(CancellationToken cancellationToken = default)
    {
        if (_audioQueue.TryDequeue(out var af))
        {
            return Task.FromResult<IAudioFrame?>(af);
        }
        return Task.FromResult<IAudioFrame?>(null);
    }

    public Task<bool> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
        => Task.FromResult(_isOpen);

    public void Close()
    {
        IntPtr recvToDestroy = IntPtr.Zero;
        NDIlib_recv_destroy_delegate? destroyFn = null;

        lock (_lock)
        {
            _isOpen = false;
            recvToDestroy = _recvHandle;
            destroyFn = _fnRecvDestroy;
            _recvHandle = IntPtr.Zero;
            _dllHandle = IntPtr.Zero;

            _fnInit = null;
            _fnRecvCreateV3 = null;
            _fnRecvDestroy = null;
            _fnRecvCaptureV2 = null;
            _fnFreeVideoV2 = null;
            _fnFreeAudioV2 = null;

            while (_audioQueue.TryDequeue(out var af))
            {
                af.Dispose();
            }
        }

        if (recvToDestroy != IntPtr.Zero && destroyFn != null)
        {
            SpinWait.SpinUntil(() => Volatile.Read(ref _activeCaptureCalls) == 0, 500);
            // Defer native destroy if a capture call is still blocked inside NDIlib to prevent use-after-free.
            bool canDestroyNow = false;
            lock (_lock)
            {
                if (Volatile.Read(ref _activeCaptureCalls) == 0)
                {
                    canDestroyNow = true;
                }
                else
                {
                    _pendingDestroyHandle = recvToDestroy;
                    _pendingDestroyFn = destroyFn;
                }
            }
            if (canDestroyNow)
            {
                try { destroyFn(recvToDestroy); } catch { }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Close();
    }

    private TDelegate GetExport<TDelegate>(string exportName) where TDelegate : Delegate
    {
        IntPtr addr = NativeLibrary.GetExport(_dllHandle, exportName);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(addr);
    }

    private static unsafe void CopyNdiVideo(
        IntPtr srcPtr,
        int srcStride,
        int width,
        int height,
        IntPtr dstPtr,
        int dstStride,
        bool forceOpaque)
    {
        int rowBytes = width * 4;
        for (int y = 0; y < height; y++)
        {
            byte* sRow = (byte*)srcPtr + (y * srcStride);
            byte* dRow = (byte*)dstPtr + (y * dstStride);
            Buffer.MemoryCopy(sRow, dRow, dstStride, rowBytes);
            if (forceOpaque)
            {
                for (int x = 3; x < rowBytes; x += 4)
                {
                    dRow[x] = 255;
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NDIlib_source_t
    {
        public IntPtr p_ndi_name;
        public IntPtr p_url_address;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NDIlib_recv_create_v3_t
    {
        public NDIlib_source_t source_to_connect_to;
        public int color_format;
        public int bandwidth;
        [MarshalAs(UnmanagedType.U1)]
        public bool allow_video_fields;
        public IntPtr p_ndi_recv_name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NDIlib_video_frame_v2_t
    {
        public int xres;
        public int yres;
        public uint FourCC;
        public int frame_rate_N;
        public int frame_rate_D;
        public float picture_aspect_ratio;
        public int frame_format_type;
        public long timecode;
        public IntPtr p_data;
        public int line_stride_in_bytes;
        public IntPtr p_metadata;
        public long timestamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NDIlib_audio_frame_v2_t
    {
        public int sample_rate;
        public int no_channels;
        public int no_samples;
        public long timecode;
        public IntPtr p_data;
        public int channel_stride_in_bytes;
        public IntPtr p_metadata;
        public long timestamp;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool NDIlib_initialize_delegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr NDIlib_recv_create_v3_delegate(ref NDIlib_recv_create_v3_t p_create_settings);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NDIlib_recv_destroy_delegate(IntPtr p_instance);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NDIlib_recv_capture_v2_delegate(
        IntPtr p_instance,
        ref NDIlib_video_frame_v2_t p_video_data,
        ref NDIlib_audio_frame_v2_t p_audio_data,
        IntPtr p_metadata,
        uint timeout_in_ms);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NDIlib_recv_free_video_v2_delegate(IntPtr p_instance, ref NDIlib_video_frame_v2_t p_video_data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NDIlib_recv_free_audio_v2_delegate(IntPtr p_instance, ref NDIlib_audio_frame_v2_t p_audio_data);
}
