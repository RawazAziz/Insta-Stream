using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Output;

public interface INdiOutputService : IDisposable
{
    bool IsAvailable { get; }
    bool IsEnabled { get; }
    string SourceName { get; }
    string RuntimeVersion { get; }
    string StatusMessage { get; }
    event EventHandler<string>? StatusChanged;

    bool Initialize(string sourceName = "Insta Stream");
    bool SetEnabled(bool enabled);
    void SendVideoFrame(IFrame frame, double frameRate = 25.0, bool isInterlaced = false);
    void SendAudioFrame(IAudioFrame frame, float gain = 1.0f);
    void SendBlackFrame(int width = 1920, int height = 1080, double frameRate = 25.0, bool isInterlaced = false);
    void Shutdown();
}

/// <summary>
/// Native NDI broadcaster output loaded dynamically from system NDI Runtime or vMix's Processing.NDI.Lib.dll.
/// Exposes the program feed on the local network so vMix, NDI Studio Monitor, and OBS NDI inputs discover it automatically.
/// </summary>
public sealed class NdiOutputService : INdiOutputService
{
    private const long NdiTimecodeSynthesize = long.MaxValue;
    private const uint FourCC_BGRA = 0x41524742u; // 'B','G','R','A'

    private readonly object _lock = new();
    private readonly object _videoStageLock = new();
    private readonly object _audioQueueLock = new();
    private IntPtr _dllHandle = IntPtr.Zero;
    private IntPtr _senderHandle = IntPtr.Zero;
    private IntPtr _pendingDestroyHandle = IntPtr.Zero;
    private NDIlib_send_destroy_delegate? _pendingDestroyFn;
    private int _activeNativeCalls;
    private IntPtr _blackVideoBuffer = IntPtr.Zero;
    private int _blackVideoWidth = 0;
    private int _blackVideoHeight = 0;
    private readonly IntPtr[] _videoStagePtrs = new IntPtr[2];
    private readonly int[] _videoStageCaps = new int[2];
    private int _videoWriteSlot;
    private int _videoReadySlot = -1;
    private int _videoSendingSlot = -1;
    private int _videoStageW;
    private int _videoStageH;
    private int _videoStageStride;
    private int _videoStageFpsN;
    private int _videoStageFpsD;
    private bool _videoStageInterlaced;
    private bool _videoHasPending;
    private readonly AutoResetEvent _videoSignal = new(false);
    private Thread? _videoWorker;
    private volatile bool _videoWorkerRunning;
    // Bounded async audio queue so NDI network backpressure never stalls PlaybackLoop.
    private readonly Queue<(IntPtr Ptr, int ByteSize, int SampleRate, int Channels, int Samples)> _audioQueue = new();
    private readonly Stack<IntPtr> _audioChunkPool = new();
    private int _audioChunkPoolBytes;
    private readonly AutoResetEvent _audioSignal = new(false);
    private Thread? _audioWorker;
    private volatile bool _audioWorkerRunning;
    private bool _ndiInitialized;
    private bool _isEnabled = true;
    private bool _disposed;

    private NDIlib_initialize_delegate? _fnInit;
    private NDIlib_destroy_delegate? _fnDestroy;
    private NDIlib_version_delegate? _fnVersion;
    private NDIlib_send_create_delegate? _fnSendCreate;
    private NDIlib_send_destroy_delegate? _fnSendDestroy;
    private NDIlib_send_send_video_v2_delegate? _fnSendVideoV2;
    private NDIlib_send_send_audio_v2_delegate? _fnSendAudioV2;

    public bool EnableSoftLimiter { get; set; } = true;
    public bool IsAvailable { get; private set; }
    public bool IsEnabled => _isEnabled && IsAvailable && _senderHandle != IntPtr.Zero;
    public string SourceName { get; private set; } = "Insta Stream";
    public string RuntimeVersion { get; private set; } = "Not Loaded";
    public string StatusMessage { get; private set; } = "NDI: Idle";

    public event EventHandler<string>? StatusChanged;

    public bool Initialize(string sourceName = "Insta Stream")
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (!string.IsNullOrWhiteSpace(sourceName))
            {
                SourceName = sourceName.Trim();
            }

            if (_senderHandle != IntPtr.Zero)
            {
                return true;
            }

            if (!EnsureLibraryLoadedLocked())
            {
                return false;
            }

            if (!_ndiInitialized)
            {
                if (_fnInit == null || !_fnInit())
                {
                    UpdateStatus("NDI: Initialization failed (CPU SSE4.2 or runtime missing)");
                    IsAvailable = false;
                    return false;
                }
                _ndiInitialized = true;
            }

            RuntimeVersion = ReadVersionLocked();

            if (_isEnabled && !CreateSenderLocked())
            {
                return false;
            }

            IsAvailable = true;
            UpdateStatus(_isEnabled
                ? $"NDI Active: \"{SourceName}\" (Discoverable by vMix)"
                : $"NDI Standby: \"{SourceName}\" (Disabled)");
            return true;
        }
    }

    public bool SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            _isEnabled = enabled;

            if (enabled)
            {
                if (!IsAvailable && !EnsureLibraryLoadedLocked())
                {
                    return false;
                }
                if (!_ndiInitialized && _fnInit != null)
                {
                    _ndiInitialized = _fnInit();
                }
                if (_ndiInitialized && _senderHandle == IntPtr.Zero)
                {
                    CreateSenderLocked();
                }

                UpdateStatus(_senderHandle != IntPtr.Zero
                    ? $"NDI Active: \"{SourceName}\" (Discoverable by vMix)"
                    : "NDI Unavailable");
                return _senderHandle != IntPtr.Zero;
            }
            else
            {
                DestroySenderLocked();
                UpdateStatus("NDI: Disabled");
                return false;
            }
        }
    }

    public unsafe void SendVideoFrame(IFrame frame, double frameRate = 25.0, bool isInterlaced = false)
    {
        if (_disposed || !_isEnabled || _senderHandle == IntPtr.Zero || _fnSendVideoV2 == null ||
            frame == null || frame.Data == IntPtr.Zero || frame.Width <= 0 || frame.Height <= 0)
            return;

        var (fpsN, fpsD) = ToNdiRationalFrameRate(frameRate);
        int stride = frame.Stride > 0 ? frame.Stride : frame.Width * 4;
        int totalBytes = checked(stride * frame.Height);

        lock (_videoStageLock)
        {
            if (_disposed || !_isEnabled || _senderHandle == IntPtr.Zero || !_videoWorkerRunning)
                return;

            int slot = _videoWriteSlot;
            if (slot == _videoSendingSlot || slot == _videoReadySlot)
            {
                slot = (_videoSendingSlot != 0 && _videoReadySlot != 0) ? 0 : 1;
            }

            if (_videoStagePtrs[slot] == IntPtr.Zero || _videoStageCaps[slot] < totalBytes)
            {
                if (_videoStagePtrs[slot] != IntPtr.Zero) Marshal.FreeHGlobal(_videoStagePtrs[slot]);
                _videoStagePtrs[slot] = Marshal.AllocHGlobal(totalBytes);
                _videoStageCaps[slot] = totalBytes;
            }

            Buffer.MemoryCopy((void*)frame.Data, (void*)_videoStagePtrs[slot], totalBytes, totalBytes);
            _videoReadySlot = slot;
            _videoWriteSlot = 1 - slot;
            _videoStageW = frame.Width;
            _videoStageH = frame.Height;
            _videoStageStride = stride;
            _videoStageFpsN = fpsN;
            _videoStageFpsD = fpsD;
            _videoStageInterlaced = isInterlaced;
            _videoHasPending = true;
        }

        _videoSignal.Set();
    }

    public unsafe void SendAudioFrame(IAudioFrame frame, float gain = 1.0f)
    {
        if (_disposed || !_isEnabled || !_audioWorkerRunning || frame == null || frame.Data == IntPtr.Zero || frame.Samples <= 0 || frame.Channels <= 0)
            return;

        int samples = frame.Samples;
        int channels = frame.Channels;
        int neededBytes = checked(samples * channels * sizeof(float));

        lock (_audioQueueLock)
        {
            if (_disposed || !_isEnabled || !_audioWorkerRunning || _senderHandle == IntPtr.Zero)
                return;

            if (_audioChunkPoolBytes < neededBytes)
            {
                while (_audioChunkPool.Count > 0) Marshal.FreeHGlobal(_audioChunkPool.Pop());
                _audioChunkPoolBytes = neededBytes;
            }

            IntPtr chunkPtr = _audioChunkPool.Count > 0
                ? _audioChunkPool.Pop()
                : Marshal.AllocHGlobal(_audioChunkPoolBytes);

            // Convert interleaved IEEE float -> planar IEEE float (NDI audio_frame_v2 requirement)
            float* pSrc = (float*)frame.Data;
            float* pDst = (float*)chunkPtr;
            float absGain = MathF.Max(0f, gain);

            if (frame.Format == AudioSampleFormat.FLTP)
            {
                if (Math.Abs(absGain - 1.0f) < 0.0001f && !EnableSoftLimiter)
                {
                    Buffer.MemoryCopy(pSrc, pDst, neededBytes, neededBytes);
                }
                else
                {
                    int total = samples * channels;
                    for (int i = 0; i < total; i++)
                    {
                        pDst[i] = InstaStream.Engine.Playback.AudioFrame.SoftLimitSample(pSrc[i] * absGain, EnableSoftLimiter);
                    }
                }
            }
            else
            {
                for (int ch = 0; ch < channels; ch++)
                {
                    float* dstChannel = pDst + (ch * samples);
                    for (int s = 0; s < samples; s++)
                    {
                        dstChannel[s] = InstaStream.Engine.Playback.AudioFrame.SoftLimitSample(pSrc[s * channels + ch] * absGain, EnableSoftLimiter);
                    }
                }
            }

            while (_audioQueue.Count >= 24)
            {
                var dropped = _audioQueue.Dequeue();
                if (_audioChunkPool.Count < 32) _audioChunkPool.Push(dropped.Ptr);
                else Marshal.FreeHGlobal(dropped.Ptr);
            }

            _audioQueue.Enqueue((chunkPtr, neededBytes, frame.SampleRate, channels, samples));
        }

        _audioSignal.Set();
    }

    public unsafe void SendBlackFrame(int width = 1920, int height = 1080, double frameRate = 25.0, bool isInterlaced = false)
    {
        lock (_lock)
        {
            if (_disposed || !_isEnabled || _senderHandle == IntPtr.Zero || _fnSendVideoV2 == null)
                return;

            // Drop any queued video frame so the worker cannot overwrite this black frame milliseconds later.
            lock (_videoStageLock)
            {
                _videoHasPending = false;
                _videoReadySlot = -1;
            }

            if (width <= 0) width = 1920;
            if (height <= 0) height = 1080;

            if (_blackVideoBuffer == IntPtr.Zero || _blackVideoWidth != width || _blackVideoHeight != height)
            {
                if (_blackVideoBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_blackVideoBuffer);
                int byteSize = width * height * 4;
                _blackVideoBuffer = Marshal.AllocHGlobal(byteSize);
                _blackVideoWidth = width;
                _blackVideoHeight = height;

                // Opaque black BGRA pixels: (B=0, G=0, R=0, A=255) -> 0xFF000000
                new Span<uint>((uint*)_blackVideoBuffer, width * height).Fill(0xFF000000u);
            }

            var (fpsN, fpsD) = ToNdiRationalFrameRate(frameRate);
            var ndiFrame = new NDIlib_video_frame_v2_t
            {
                xres = width,
                yres = height,
                FourCC = FourCC_BGRA,
                frame_rate_N = fpsN,
                frame_rate_D = fpsD,
                picture_aspect_ratio = (float)width / height,
                frame_format_type = isInterlaced ? 0 : 1,
                timecode = NdiTimecodeSynthesize,
                p_data = _blackVideoBuffer,
                line_stride_in_bytes = width * 4,
                p_metadata = IntPtr.Zero,
                timestamp = 0
            };

            _fnSendVideoV2(_senderHandle, ref ndiFrame);
        }
    }

    /// <summary>
    /// Queries local NDI mDNS sources to verify visibility on the network (e.g., from vMix).
    /// </summary>
    public static IReadOnlyList<string> DiscoverLocalSources(int waitMs = 1500)
    {
        var results = new List<string>();
        if (!TryAcquireSharedRuntime(out var handle, out _)) return results;

        IntPtr finder = IntPtr.Zero;
        NDIlib_find_destroy_delegate? fnFindDestroy = null;
        try
        {
            if (!NativeLibrary.TryGetExport(handle, "NDIlib_find_create_v2", out var pFindCreate) ||
                !NativeLibrary.TryGetExport(handle, "NDIlib_find_wait_for_sources", out var pFindWait) ||
                !NativeLibrary.TryGetExport(handle, "NDIlib_find_get_current_sources", out var pFindGet) ||
                !NativeLibrary.TryGetExport(handle, "NDIlib_find_destroy", out var pFindDestroy))
            {
                return results;
            }

            var fnFindCreate = Marshal.GetDelegateForFunctionPointer<NDIlib_find_create_v2_delegate>(pFindCreate);
            var fnFindWait = Marshal.GetDelegateForFunctionPointer<NDIlib_find_wait_for_sources_delegate>(pFindWait);
            var fnFindGet = Marshal.GetDelegateForFunctionPointer<NDIlib_find_get_current_sources_delegate>(pFindGet);
            fnFindDestroy = Marshal.GetDelegateForFunctionPointer<NDIlib_find_destroy_delegate>(pFindDestroy);

            var settings = new NDIlib_find_create_t
            {
                show_local_sources = true,
                p_groups = IntPtr.Zero,
                p_extra_ips = IntPtr.Zero
            };
            finder = fnFindCreate(ref settings);
            if (finder == IntPtr.Zero) return results;

            int elapsed = 0;
            while (elapsed < waitMs)
            {
                int step = Math.Min(350, waitMs - elapsed);
                fnFindWait(finder, (uint)step);
                elapsed += step;

                IntPtr sourcesPtr = fnFindGet(finder, out uint count);
                if (count > 0 && sourcesPtr != IntPtr.Zero)
                {
                    int srcSize = Marshal.SizeOf<NDIlib_source_t>();
                    results.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        var src = Marshal.PtrToStructure<NDIlib_source_t>(IntPtr.Add(sourcesPtr, i * srcSize));
                        var name = Marshal.PtrToStringUTF8(src.p_ndi_name);
                        if (!string.IsNullOrWhiteSpace(name))
                        {
                            results.Add(name);
                        }
                    }
                    if (results.Count > 0) break;
                }
            }
        }
        finally
        {
            if (finder != IntPtr.Zero && fnFindDestroy != null)
            {
                fnFindDestroy(finder);
            }
        }

        return results;
    }

    public static string? ResolveNdiLibraryPath()
    {
        var candidates = new List<string>();
        string baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(baseDir, "Processing.NDI.Lib.x64.dll"));
        candidates.Add(Path.Combine(baseDir, "Processing.NDI.Lib.dll"));

        foreach (var envName in new[] { "NDI_RUNTIME_DIR_V6", "NDI_RUNTIME_DIR_V5", "NDI_RUNTIME_DIR_V4" })
        {
            var dir = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                candidates.Add(Path.Combine(dir, "Processing.NDI.Lib.x64.dll"));
                candidates.Add(Path.Combine(dir, "Processing.NDI.Lib.dll"));
            }
        }

        var sdkDir = Environment.GetEnvironmentVariable("NDI_SDK_DIR");
        if (!string.IsNullOrWhiteSpace(sdkDir))
        {
            candidates.Add(Path.Combine(sdkDir, "Bin", "x64", "Processing.NDI.Lib.x64.dll"));
            candidates.Add(Path.Combine(sdkDir, "Bin", "x64", "Processing.NDI.Lib.dll"));
        }

        candidates.Add(@"C:\Program Files\NDI\NDI 6 Runtime\v6\Processing.NDI.Lib.x64.dll");
        candidates.Add(@"C:\Program Files\NDI\NDI 6 Tools\Runtime\Processing.NDI.Lib.x64.dll");
        candidates.Add(@"C:\Program Files\NDI\NDI 6 SDK\Bin\x64\Processing.NDI.Lib.x64.dll");
        candidates.Add(@"C:\Program Files\NDI\NDI 5 Runtime\v5\Processing.NDI.Lib.x64.dll");
        candidates.Add(@"C:\Program Files\NDI\NDI 5 Tools\Runtime\Processing.NDI.Lib.x64.dll");
        candidates.Add(@"C:\Program Files\NDI\NDI 5 SDK\Bin\x64\Processing.NDI.Lib.x64.dll");
        candidates.Add(@"C:\Program Files\NDI\NDI 4 Runtime\v4\Processing.NDI.Lib.x64.dll");
        candidates.Add(@"C:\Program Files\obs-studio\obs-plugins\64bit\Processing.NDI.Lib.x64.dll");
        candidates.Add(@"C:\ProgramData\obs-studio\plugins\distroav\bin\64bit\Processing.NDI.Lib.x64.dll");
        candidates.Add(@"C:\Program Files (x86)\vMix\ndi\x64\Processing.NDI.Lib.dll");

        foreach (var path in candidates)
        {
            if (File.Exists(path)) return path;
        }

        return null;
    }

    private static readonly object SharedRuntimeLock = new();
    private static IntPtr _sharedDllHandle;
    private static bool _sharedNdiInitialized;

    internal static bool TryAcquireSharedRuntime(out IntPtr dllHandle, out string? errorMessage)
    {
        lock (SharedRuntimeLock)
        {
            if (_sharedDllHandle != IntPtr.Zero && _sharedNdiInitialized)
            {
                dllHandle = _sharedDllHandle;
                errorMessage = null;
                return true;
            }

            string? dllPath = ResolveNdiLibraryPath();
            if (dllPath == null)
            {
                dllHandle = IntPtr.Zero;
                errorMessage = "NDI: Runtime not installed (install NDI Tools/Runtime or vMix)";
                return false;
            }

            if (_sharedDllHandle == IntPtr.Zero && !NativeLibrary.TryLoad(dllPath, out _sharedDllHandle))
            {
                dllHandle = IntPtr.Zero;
                errorMessage = $"NDI: Failed to load '{Path.GetFileName(dllPath)}'";
                return false;
            }

            if (!_sharedNdiInitialized)
            {
                try
                {
                    IntPtr initAddr = NativeLibrary.GetExport(_sharedDllHandle, "NDIlib_initialize");
                    var fnInit = Marshal.GetDelegateForFunctionPointer<NDIlib_initialize_delegate>(initAddr);
                    if (!fnInit())
                    {
                        dllHandle = IntPtr.Zero;
                        errorMessage = "NDI: Initialization failed (CPU SSE4.2 or runtime missing)";
                        return false;
                    }
                    _sharedNdiInitialized = true;
                }
                catch (Exception ex)
                {
                    dllHandle = IntPtr.Zero;
                    errorMessage = $"NDI: Incompatible runtime exports ({ex.Message})";
                    return false;
                }
            }

            dllHandle = _sharedDllHandle;
            errorMessage = null;
            return true;
        }
    }

    private bool EnsureLibraryLoadedLocked()
    {
        if (_dllHandle != IntPtr.Zero) return true;

        if (!TryAcquireSharedRuntime(out _dllHandle, out var err))
        {
            IsAvailable = false;
            UpdateStatus(err ?? "NDI: Runtime unavailable");
            return false;
        }

        try
        {
            _fnInit = GetExport<NDIlib_initialize_delegate>("NDIlib_initialize");
            _fnDestroy = GetExport<NDIlib_destroy_delegate>("NDIlib_destroy");
            _fnVersion = GetExport<NDIlib_version_delegate>("NDIlib_version");
            _fnSendCreate = GetExport<NDIlib_send_create_delegate>("NDIlib_send_create");
            _fnSendDestroy = GetExport<NDIlib_send_destroy_delegate>("NDIlib_send_destroy");
            _fnSendVideoV2 = GetExport<NDIlib_send_send_video_v2_delegate>("NDIlib_send_send_video_v2");
            _fnSendAudioV2 = GetExport<NDIlib_send_send_audio_v2_delegate>("NDIlib_send_send_audio_v2");
            _ndiInitialized = true;
            IsAvailable = true;
            return true;
        }
        catch (Exception ex)
        {
            IsAvailable = false;
            UpdateStatus($"NDI: Incompatible runtime exports ({ex.Message})");
            return false;
        }
    }

    private TDelegate GetExport<TDelegate>(string exportName) where TDelegate : Delegate
    {
        IntPtr addr = NativeLibrary.GetExport(_dllHandle, exportName);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(addr);
    }

    private string ReadVersionLocked()
    {
        if (_fnVersion == null) return "Unknown";
        IntPtr ptr = _fnVersion();
        return Marshal.PtrToStringUTF8(ptr) ?? "Unknown";
    }

    private bool CreateSenderLocked()
    {
        if (_senderHandle != IntPtr.Zero) return true;
        if (_fnSendCreate == null) return false;

        IntPtr namePtr = Marshal.StringToCoTaskMemUTF8(SourceName);
        try
        {
            var settings = new NDIlib_send_create_t
            {
                p_ndi_name = namePtr,
                p_groups = IntPtr.Zero,
                clock_video = false, // PlaybackLoop paces frames to avoid blocking local audio/UI
                clock_audio = false
            };

            _senderHandle = _fnSendCreate(ref settings);
            if (_senderHandle == IntPtr.Zero)
            {
                UpdateStatus($"NDI: Failed to register sender \"{SourceName}\"");
                return false;
            }
            StartVideoWorkerLocked();
            return true;
        }
        finally
        {
            Marshal.FreeCoTaskMem(namePtr);
        }
    }

    private void StartVideoWorkerLocked()
    {
        if (_videoWorkerRunning || _senderHandle == IntPtr.Zero || _disposed) return;
        _videoWorkerRunning = true;
        _videoWorker = new Thread(VideoWorkerLoop)
        {
            IsBackground = true,
            Name = "NDI-VideoSender"
        };
        _videoWorker.Start();

        _audioWorkerRunning = true;
        _audioWorker = new Thread(AudioWorkerLoop)
        {
            IsBackground = true,
            Name = "NDI-AudioSender"
        };
        _audioWorker.Start();
    }

    private bool TryBeginNativeCall(out IntPtr sender)
    {
        lock (_lock)
        {
            sender = _senderHandle;
            if (sender == IntPtr.Zero || _disposed) return false;
            Interlocked.Increment(ref _activeNativeCalls);
            return true;
        }
    }

    private void EndNativeCall()
    {
        if (Interlocked.Decrement(ref _activeNativeCalls) != 0) return;
        IntPtr toDestroy = IntPtr.Zero;
        NDIlib_send_destroy_delegate? destroyFn = null;
        lock (_lock)
        {
            if (_activeNativeCalls == 0 && _pendingDestroyHandle != IntPtr.Zero)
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

    private void VideoWorkerLoop()
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
        while (_videoWorkerRunning)
        {
            _videoSignal.WaitOne(100);
            if (!_videoWorkerRunning) break;

            int slot, w, h, stride, fpsN, fpsD;
            bool interlaced;
            IntPtr pData;
            lock (_videoStageLock)
            {
                if (!_videoHasPending || _videoReadySlot < 0) continue;
                slot = _videoReadySlot;
                _videoSendingSlot = slot;
                _videoHasPending = false;
                w = _videoStageW;
                h = _videoStageH;
                stride = _videoStageStride;
                fpsN = _videoStageFpsN;
                fpsD = _videoStageFpsD;
                interlaced = _videoStageInterlaced;
                pData = _videoStagePtrs[slot];
            }

            try
            {
                var sendFn = _fnSendVideoV2;
                if (!_videoWorkerRunning || sendFn == null || pData == IntPtr.Zero)
                    continue;
                if (!TryBeginNativeCall(out var sender))
                    continue;

                try
                {
                    var ndiFrame = new NDIlib_video_frame_v2_t
                    {
                        xres = w,
                        yres = h,
                        FourCC = FourCC_BGRA,
                        frame_rate_N = fpsN,
                        frame_rate_D = fpsD,
                        picture_aspect_ratio = (float)w / h,
                        frame_format_type = interlaced ? 0 : 1,
                        timecode = NdiTimecodeSynthesize,
                        p_data = pData,
                        line_stride_in_bytes = stride,
                        p_metadata = IntPtr.Zero,
                        timestamp = 0
                    };

                    sendFn(sender, ref ndiFrame);
                }
                finally
                {
                    EndNativeCall();
                }
            }
            catch { }
            finally
            {
                lock (_videoStageLock)
                {
                    if (_videoSendingSlot == slot) _videoSendingSlot = -1;
                }
            }
        }
    }

    private void AudioWorkerLoop()
    {
        using var boost = InstaStream.Engine.Playback.RealTimePriority.BoostCurrentThread("Pro Audio", ThreadPriority.AboveNormal);
        while (_audioWorkerRunning)
        {
            _audioSignal.WaitOne(100);
            while (_audioWorkerRunning)
            {
                (IntPtr Ptr, int ByteSize, int SampleRate, int Channels, int Samples) item;
                lock (_audioQueueLock)
                {
                    if (_audioQueue.Count == 0) break;
                    item = _audioQueue.Dequeue();
                }

                try
                {
                    var sendAudioFn = _fnSendAudioV2;
                    if (_audioWorkerRunning && sendAudioFn != null && item.Ptr != IntPtr.Zero && TryBeginNativeCall(out var sender))
                    {
                        try
                        {
                            var ndiAudio = new NDIlib_audio_frame_v2_t
                            {
                                sample_rate = item.SampleRate,
                                no_channels = item.Channels,
                                no_samples = item.Samples,
                                timecode = NdiTimecodeSynthesize,
                                p_data = item.Ptr,
                                channel_stride_in_bytes = item.Samples * sizeof(float),
                                p_metadata = IntPtr.Zero,
                                timestamp = 0
                            };
                            sendAudioFn(sender, ref ndiAudio);
                        }
                        finally
                        {
                            EndNativeCall();
                        }
                    }
                }
                catch { }
                finally
                {
                    if (item.Ptr != IntPtr.Zero)
                    {
                        lock (_audioQueueLock)
                        {
                            if (_audioChunkPool.Count < 32 && _audioChunkPoolBytes >= item.ByteSize)
                                _audioChunkPool.Push(item.Ptr);
                            else
                                Marshal.FreeHGlobal(item.Ptr);
                        }
                    }
                }
            }
        }
    }

    private void DestroySenderLocked()
    {
        _videoWorkerRunning = false;
        _audioWorkerRunning = false;
        _videoSignal.Set();
        _audioSignal.Set();
        var worker = _videoWorker;
        _videoWorker = null;
        var audioWorker = _audioWorker;
        _audioWorker = null;
        if (worker != null && worker != Thread.CurrentThread) worker.Join(1500);
        if (audioWorker != null && audioWorker != Thread.CurrentThread) audioWorker.Join(1500);

        lock (_videoStageLock)
        {
            _videoHasPending = false;
            _videoReadySlot = -1;
            _videoSendingSlot = -1;
        }
        lock (_audioQueueLock)
        {
            while (_audioQueue.Count > 0)
            {
                var item = _audioQueue.Dequeue();
                if (_audioChunkPool.Count < 32) _audioChunkPool.Push(item.Ptr);
                else Marshal.FreeHGlobal(item.Ptr);
            }
        }

        var handle = _senderHandle;
        var destroyFn = _fnSendDestroy;
        _senderHandle = IntPtr.Zero;
        if (handle != IntPtr.Zero && destroyFn != null)
        {
            // Defer native destroy if a worker is still blocked inside NDIlib_send_send_* to avoid use-after-free.
            if (Volatile.Read(ref _activeNativeCalls) == 0)
            {
                try { destroyFn(handle); } catch { }
            }
            else
            {
                _pendingDestroyHandle = handle;
                _pendingDestroyFn = destroyFn;
            }
        }
    }

    private static (int N, int D) ToNdiRationalFrameRate(double fps)
    {
        if (Math.Abs(fps - 23.976) < 0.02) return (24000, 1001);
        if (Math.Abs(fps - 29.97) < 0.02) return (30000, 1001);
        if (Math.Abs(fps - 59.94) < 0.02) return (60000, 1001);
        if (fps <= 0 || double.IsNaN(fps) || double.IsInfinity(fps)) return (25000, 1000);
        return ((int)Math.Round(fps * 1000.0), 1000);
    }

    private void UpdateStatus(string msg)
    {
        StatusMessage = msg;
        StatusChanged?.Invoke(this, msg);
    }

    public void Shutdown()
    {
        bool notifyStopped = false;
        lock (_lock)
        {
            DestroySenderLocked();
            _ndiInitialized = false;
            StatusMessage = "NDI: Stopped";
            notifyStopped = true;
        }
        if (notifyStopped)
        {
            StatusChanged?.Invoke(this, "NDI: Stopped");
        }
    }

    public void Dispose()
    {
        Shutdown();

        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;

            lock (_audioQueueLock)
            {
                while (_audioChunkPool.Count > 0) Marshal.FreeHGlobal(_audioChunkPool.Pop());
                _audioChunkPoolBytes = 0;
            }

            if (_blackVideoBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_blackVideoBuffer);
                _blackVideoBuffer = IntPtr.Zero;
            }

            lock (_videoStageLock)
            {
                for (int i = 0; i < _videoStagePtrs.Length; i++)
                {
                    if (_videoStagePtrs[i] != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(_videoStagePtrs[i]);
                        _videoStagePtrs[i] = IntPtr.Zero;
                        _videoStageCaps[i] = 0;
                    }
                }
            }
            _videoSignal.Dispose();
            _audioSignal.Dispose();

            _fnInit = null;
            _fnDestroy = null;
            _fnVersion = null;
            _fnSendCreate = null;
            _fnSendDestroy = null;
            _fnSendVideoV2 = null;
            _fnSendAudioV2 = null;
            // Shared NDI runtime DLL stays mapped process-wide so internal C++ NDI runtime threads never unmap mid-process.
            _dllHandle = IntPtr.Zero;
        }
    }

    #region Native NDI ABI Structs & Delegates (64-bit)

    [StructLayout(LayoutKind.Sequential)]
    private struct NDIlib_send_create_t
    {
        public IntPtr p_ndi_name;
        public IntPtr p_groups;
        [MarshalAs(UnmanagedType.U1)]
        public bool clock_video;
        [MarshalAs(UnmanagedType.U1)]
        public bool clock_audio;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NDIlib_find_create_t
    {
        [MarshalAs(UnmanagedType.U1)]
        public bool show_local_sources;
        public IntPtr p_groups;
        public IntPtr p_extra_ips;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NDIlib_source_t
    {
        public IntPtr p_ndi_name;
        public IntPtr p_url_address;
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
    private delegate void NDIlib_destroy_delegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr NDIlib_version_delegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr NDIlib_send_create_delegate(ref NDIlib_send_create_t p_create_settings);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NDIlib_send_destroy_delegate(IntPtr p_instance);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NDIlib_send_send_video_v2_delegate(IntPtr p_instance, ref NDIlib_video_frame_v2_t p_video_data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NDIlib_send_send_audio_v2_delegate(IntPtr p_instance, ref NDIlib_audio_frame_v2_t p_audio_data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr NDIlib_find_create_v2_delegate(ref NDIlib_find_create_t p_create_settings);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NDIlib_find_destroy_delegate(IntPtr p_instance);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool NDIlib_find_wait_for_sources_delegate(IntPtr p_instance, uint timeout_in_ms);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr NDIlib_find_get_current_sources_delegate(IntPtr p_instance, out uint p_no_sources);

    #endregion
}
