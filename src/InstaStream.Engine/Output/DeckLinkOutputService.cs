using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Output;

public interface IDeckLinkOutputService : IDisposable
{
    bool IsAvailable { get; }
    bool IsEnabled { get; }
    string ActiveDeviceName { get; }
    IReadOnlyList<string> DetectedDevices { get; }
    IReadOnlyList<bool> DetectedDeviceBusyStates { get; }
    int SelectedDeviceIndex { get; }
    DeckLinkVideoMode CurrentVideoMode { get; }
    string StatusMessage { get; }
    event EventHandler<string>? StatusChanged;

    IReadOnlyList<string> RefreshDevices();
    bool Initialize(DeckLinkVideoMode mode = DeckLinkVideoMode.HD1080p25, int deviceIndex = 0);
    bool SetEnabled(bool enabled);
    bool SelectDevice(int deviceIndex);
    bool SetVideoMode(DeckLinkVideoMode mode);
    void SendVideoFrame(IFrame frame, double frameRate = 25.0, bool isInterlaced = false);
    void SendAudioFrame(IAudioFrame frame, float gain = 1.0f);
    void SendBlackFrame(DeckLinkVideoMode? mode = null);
    void Shutdown();
}

/// <summary>
/// Native Blackmagic DeckLink SDI/HDMI hardware output using Desktop Video COM interop (DeckLinkAPI64.dll).
/// Runs all COM calls in an MTA apartment so WPF STA callers and background MTA playback loops never trigger
/// cross-apartment E_NOINTERFACE failures, auto-detects free playback ports, and degrades harmlessly when absent.
/// </summary>
public sealed class DeckLinkOutputService : IDeckLinkOutputService
{
    private static readonly Guid ClsidDeckLinkIterator = new("ba6c6f44-6da5-4dce-94aa-ee2d1372a676");

    private const uint BmdDeckLinkVideoIoSupport = 0x76696F73; // 'vios'
    private const uint BmdDeckLinkDuplex = 0x64757078; // 'dupx'
    private const long BmdDuplexInactive = 0x6478696E; // 'dxin'
    private const long BmdDeviceSupportsPlayback = 0x00000002;
    private const uint BmdDeckLinkStatusBusy = 0x62757379; // 'busy'
    private const uint BmdFormat8BitBgra = 0x42475241; // 'BGRA'
    private const uint BmdFrameFlagDefault = 0x00000000;
    private const uint BmdVideoOutputFlagDefault = 0x00000000;
    private const uint BmdAudioSampleRate48kHz = 48000;
    private const uint BmdAudioSampleType16BitInteger = 16;
    private const uint BmdAudioOutputStreamContinuous = 0;
    private const uint BmdBufferAccessWrite = 2;

    private readonly object _lock = new();
    private readonly object _videoStageLock = new();
    private readonly object _audioQueueLock = new();
    private readonly List<string> _detectedDevices = new();
    private readonly List<bool> _deviceBusyStates = new();

    private IDeckLink? _activeDevice;
    private IDeckLinkOutput? _activeOutput;
    private IDeckLinkMutableVideoFrame? _reusableFrame;
    private int _frameWidth;
    private int _frameHeight;
    private readonly DeckLinkAudioResampler _audioResampler = new();

    // Non-blocking video staging (2-slot latest-frame-wins so V-sync never stalls PlaybackLoop)
    private readonly IntPtr[] _videoStagePtrs = new IntPtr[2];
    private readonly int[] _videoStageCaps = new int[2];
    private int _videoWriteSlot;
    private int _videoReadySlot = -1;
    private int _videoSendingSlot = -1;
    private int _videoStageW;
    private int _videoStageH;
    private bool _videoHasPending;
    private readonly AutoResetEvent _videoSignal = new(false);
    private Thread? _videoWorker;

    // Non-blocking audio queue (dedicated MTA worker so WriteAudioSamplesSync never blocks video/UI)
    private readonly Queue<(IntPtr Ptr, int ByteSize, int Frames)> _audioQueue = new();
    private readonly Stack<IntPtr> _audioChunkPool = new();
    private int _audioChunkPoolBytes;
    private readonly AutoResetEvent _audioSignal = new(false);
    private Thread? _audioWorker;

    private volatile bool _workersRunning;
    private bool _isAvailable;
    private bool _isEnabled;
    private int _selectedDeviceIndex;
    private DeckLinkVideoMode _currentMode = DeckLinkVideoMode.HD1080p25;
    private bool _disposed;
    private bool _loggedVideoFailure;
    private bool _loggedAudioFailure;

    public bool EnableSoftLimiter { get; set; } = true;
    public bool IsAvailable => _isAvailable;
    public bool IsEnabled => _isEnabled && _isAvailable && _activeOutput != null;
    public string ActiveDeviceName { get; private set; } = "No DeckLink";
    public IReadOnlyList<string> DetectedDevices
    {
        get
        {
            lock (_lock) return _detectedDevices.ToArray();
        }
    }
    public IReadOnlyList<bool> DetectedDeviceBusyStates
    {
        get
        {
            lock (_lock) return _deviceBusyStates.ToArray();
        }
    }
    public int SelectedDeviceIndex => _selectedDeviceIndex;
    public DeckLinkVideoMode CurrentVideoMode => _currentMode;
    public string StatusMessage { get; private set; } = "DeckLink: Not Checked";

    public event EventHandler<string>? StatusChanged;

    public IReadOnlyList<string> RefreshDevices()
    {
        string? pendingStatus = null;
        string[] snapshot;
        RunOnMta(() =>
        {
            lock (_lock)
            {
                _detectedDevices.Clear();
                _deviceBusyStates.Clear();

                var devices = EnumeratePlaybackDevicesInternal();
                foreach (var d in devices)
                {
                    _detectedDevices.Add(d.Name);
                    // Active output held by this service itself shouldn't mark our own chosen port as externally busy.
                    bool busyByOther = d.IsBusy && !(_isEnabled && _selectedDeviceIndex == _detectedDevices.Count - 1);
                    _deviceBusyStates.Add(busyByOther);
                    ReleaseCom(d.Device);
                }

                _isAvailable = _detectedDevices.Count > 0;
                if (!_isAvailable)
                {
                    ActiveDeviceName = "No DeckLink";
                    pendingStatus = SetStatusLocked("DeckLink: No playback card detected");
                }
                else
                {
                    if (_selectedDeviceIndex < 0 || _selectedDeviceIndex >= _detectedDevices.Count)
                    {
                        int firstFree = _deviceBusyStates.IndexOf(false);
                        _selectedDeviceIndex = firstFree >= 0 ? firstFree : 0;
                    }
                    ActiveDeviceName = _detectedDevices[_selectedDeviceIndex];
                    if (!_isEnabled)
                    {
                        pendingStatus = SetStatusLocked($"DeckLink Ready: {ActiveDeviceName} (Standby)");
                    }
                }
            }
        });

        lock (_lock) snapshot = _detectedDevices.ToArray();
        if (pendingStatus != null) StatusChanged?.Invoke(this, pendingStatus);
        return snapshot;
    }

    public bool Initialize(DeckLinkVideoMode mode = DeckLinkVideoMode.HD1080p25, int deviceIndex = 0)
    {
        string? pendingStatus = null;
        bool ok = RunOnMta(() =>
        {
            lock (_lock)
            {
                if (_disposed) return false;
                _currentMode = mode;
                _selectedDeviceIndex = Math.Max(0, deviceIndex);

                RefreshDevicesInternalLocked();
                if (!_isAvailable)
                {
                    pendingStatus = SetStatusLocked("DeckLink: No playback card detected");
                    return false;
                }

                if (_selectedDeviceIndex >= _detectedDevices.Count)
                {
                    _selectedDeviceIndex = 0;
                }

                // If saved port is currently held by another app while another port is free, pick the free port.
                if (!_isEnabled && _deviceBusyStates[_selectedDeviceIndex])
                {
                    int firstFree = _deviceBusyStates.IndexOf(false);
                    if (firstFree >= 0) _selectedDeviceIndex = firstFree;
                }

                ActiveDeviceName = _detectedDevices[_selectedDeviceIndex];
                pendingStatus = SetStatusLocked(_isEnabled
                    ? $"DeckLink ON: {ActiveDeviceName} ({VideoModeCatalog.Resolve(_currentMode).ShortCode})"
                    : $"DeckLink Ready: {ActiveDeviceName} (Standby)");
                return true;
            }
        });

        if (pendingStatus != null) StatusChanged?.Invoke(this, pendingStatus);
        return ok;
    }

    public bool SetEnabled(bool enabled)
    {
        string? pendingStatus = null;
        bool ok = RunOnMta(() =>
        {
            lock (_lock)
            {
                if (_disposed) return false;

                if (!enabled)
                {
                    DisableOutputLocked();
                    _isEnabled = false;
                    _loggedVideoFailure = false;
                    _loggedAudioFailure = false;
                    pendingStatus = SetStatusLocked(_isAvailable
                        ? $"DeckLink OFF: {ActiveDeviceName}"
                        : "DeckLink: No playback card detected");
                    return true;
                }

                if (!_isAvailable)
                {
                    RefreshDevicesInternalLocked();
                    if (!_isAvailable)
                    {
                        _isEnabled = false;
                        pendingStatus = SetStatusLocked("DeckLink: No playback card detected");
                        return false;
                    }
                }

                if (!OpenAndStartOutputLocked(_selectedDeviceIndex, _currentMode, out var errorMsg))
                {
                    _isEnabled = false;
                    pendingStatus = SetStatusLocked(errorMsg ?? $"DeckLink unavailable on {ActiveDeviceName}");
                    return false;
                }

                _isEnabled = true;
                _loggedVideoFailure = false;
                _loggedAudioFailure = false;
                var spec = VideoModeCatalog.Resolve(_currentMode);
                pendingStatus = SetStatusLocked($"DeckLink ON: {ActiveDeviceName} ({spec.ShortCode})");
                SendBlackFrameLocked(_currentMode);
                StartWorkersLocked();
                return true;
            }
        });

        if (pendingStatus != null) StatusChanged?.Invoke(this, pendingStatus);
        return ok;
    }

    public bool SelectDevice(int deviceIndex)
    {
        string? pendingStatus = null;
        bool ok = RunOnMta(() =>
        {
            lock (_lock)
            {
                if (_disposed) return false;
                if (!_isAvailable) RefreshDevicesInternalLocked();
                if (deviceIndex < 0 || deviceIndex >= _detectedDevices.Count) return false;

                int previousIndex = _selectedDeviceIndex;
                _selectedDeviceIndex = deviceIndex;
                ActiveDeviceName = _detectedDevices[deviceIndex];

                if (_isEnabled)
                {
                    DisableOutputLocked();
                    if (!OpenAndStartOutputLocked(_selectedDeviceIndex, _currentMode, out var errorMsg))
                    {
                        _selectedDeviceIndex = previousIndex;
                        if (previousIndex >= 0 && previousIndex < _detectedDevices.Count)
                        {
                            ActiveDeviceName = _detectedDevices[previousIndex];
                        }
                        _isEnabled = false;
                        pendingStatus = SetStatusLocked(errorMsg ?? $"DeckLink port '{_detectedDevices[deviceIndex]}' is busy or unavailable.");
                        return false;
                    }
                    var spec = VideoModeCatalog.Resolve(_currentMode);
                    pendingStatus = SetStatusLocked($"DeckLink ON: {ActiveDeviceName} ({spec.ShortCode})");
                    SendBlackFrameLocked(_currentMode);
                    StartWorkersLocked();
                }
                else
                {
                    pendingStatus = SetStatusLocked($"DeckLink Ready: {ActiveDeviceName} (Standby)");
                }
                return true;
            }
        });

        if (pendingStatus != null) StatusChanged?.Invoke(this, pendingStatus);
        return ok;
    }

    public bool SetVideoMode(DeckLinkVideoMode mode)
    {
        string? pendingStatus = null;
        bool ok = RunOnMta(() =>
        {
            lock (_lock)
            {
                if (_disposed) return false;
                if (_currentMode == mode && (!_isEnabled || _activeOutput != null)) return true;

                _currentMode = mode;
                if (!_isEnabled) return true;

                DisableOutputLocked();
                if (!OpenAndStartOutputLocked(_selectedDeviceIndex, _currentMode, out var errorMsg))
                {
                    _isEnabled = false;
                    pendingStatus = SetStatusLocked(errorMsg ?? $"DeckLink rejected {VideoModeCatalog.Resolve(mode).ShortCode}");
                    return false;
                }

                var spec = VideoModeCatalog.Resolve(_currentMode);
                pendingStatus = SetStatusLocked($"DeckLink ON: {ActiveDeviceName} ({spec.ShortCode})");
                SendBlackFrameLocked(_currentMode);
                StartWorkersLocked();
                return true;
            }
        });

        if (pendingStatus != null) StatusChanged?.Invoke(this, pendingStatus);
        return ok;
    }

    public unsafe void SendVideoFrame(IFrame frame, double frameRate = 25.0, bool isInterlaced = false)
    {
        if (_disposed || !_isEnabled || !_workersRunning || frame == null || frame.Data == IntPtr.Zero || frame.Width <= 0 || frame.Height <= 0)
            return;

        var spec = VideoModeCatalog.Resolve(_currentMode);
        int targetW = spec.Width;
        int targetH = spec.Height;
        int dstStride = targetW * 4;
        int totalBytes = checked(dstStride * targetH);
        int srcStride = frame.Stride > 0 ? frame.Stride : frame.Width * 4;

        lock (_videoStageLock)
        {
            if (_disposed || !_isEnabled || !_workersRunning)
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

            IntPtr dstPtr = _videoStagePtrs[slot];
            if (frame.Width == targetW && frame.Height == targetH && srcStride == dstStride)
            {
                Buffer.MemoryCopy((void*)frame.Data, (void*)dstPtr, totalBytes, totalBytes);
            }
            else
            {
                uint* pClear = (uint*)dstPtr;
                int clearPixels = targetW * targetH;
                new Span<uint>(pClear, clearPixels).Fill(0xFF000000u);

                int copyW = Math.Min(frame.Width, targetW);
                int copyH = Math.Min(frame.Height, targetH);
                int copyBytes = copyW * 4;
                int dstOffsetX = (targetW - copyW) / 2;
                int dstOffsetY = (targetH - copyH) / 2;

                byte* pSrcBase = (byte*)frame.Data;
                byte* pDstBase = (byte*)dstPtr;
                for (int y = 0; y < copyH; y++)
                {
                    Buffer.MemoryCopy(
                        pSrcBase + (y * srcStride),
                        pDstBase + ((dstOffsetY + y) * dstStride) + (dstOffsetX * 4),
                        copyBytes,
                        copyBytes);
                }
            }

            _videoReadySlot = slot;
            _videoWriteSlot = 1 - slot;
            _videoStageW = targetW;
            _videoStageH = targetH;
            _videoHasPending = true;
        }

        _videoSignal.Set();
    }

    public unsafe void SendAudioFrame(IAudioFrame frame, float gain = 1.0f)
    {
        if (_disposed || !_isEnabled || !_workersRunning || frame == null || frame.Data == IntPtr.Zero || frame.Samples <= 0 || frame.Channels <= 0)
            return;

        lock (_audioQueueLock)
        {
            if (_disposed || !_isEnabled || !_workersRunning)
                return;

            try
            {
                int srcRate = frame.SampleRate > 0 ? frame.SampleRate : (int)BmdAudioSampleRate48kHz;
                int neededBytes = DeckLinkAudioResampler.MaximumOutputBytes(frame.Samples, srcRate);

                if (_audioChunkPoolBytes < neededBytes)
                {
                    while (_audioChunkPool.Count > 0) Marshal.FreeHGlobal(_audioChunkPool.Pop());
                    _audioChunkPoolBytes = neededBytes;
                }

                IntPtr chunkPtr = _audioChunkPool.Count > 0
                    ? _audioChunkPool.Pop()
                    : Marshal.AllocHGlobal(_audioChunkPoolBytes);

                int outFrames = _audioResampler.Process(
                    frame,
                    chunkPtr,
                    _audioChunkPoolBytes,
                    gain,
                    EnableSoftLimiter);

                if (outFrames <= 0)
                {
                    if (_audioChunkPool.Count < 32) _audioChunkPool.Push(chunkPtr);
                    else Marshal.FreeHGlobal(chunkPtr);
                    return;
                }

                // Cap queued audio to avoid unbounded latency if DeckLink falls behind
                while (_audioQueue.Count >= 24)
                {
                    var dropped = _audioQueue.Dequeue();
                    if (_audioChunkPool.Count < 32) _audioChunkPool.Push(dropped.Ptr);
                    else Marshal.FreeHGlobal(dropped.Ptr);
                }

                _audioQueue.Enqueue((chunkPtr, outFrames * 2 * sizeof(short), outFrames));
            }
            catch (Exception ex)
            {
                if (!_loggedAudioFailure)
                {
                    _loggedAudioFailure = true;
                    AppLog.Warn("DeckLinkOutput", $"SendAudioFrame error on '{ActiveDeviceName}'.", ex);
                }
                return;
            }
        }

        _audioSignal.Set();
    }

    public void ResetAudioBuffer()
    {
        lock (_audioQueueLock)
        {
            _audioResampler.Reset();
            while (_audioQueue.Count > 0)
            {
                var item = _audioQueue.Dequeue();
                if (_audioChunkPool.Count < 32) _audioChunkPool.Push(item.Ptr);
                else Marshal.FreeHGlobal(item.Ptr);
            }
        }
    }

    public unsafe void SendBlackFrame(DeckLinkVideoMode? mode = null)
    {
        if (_disposed || !_isEnabled || !_workersRunning) return;

        var spec = VideoModeCatalog.Resolve(mode ?? _currentMode);
        int targetW = spec.Width;
        int targetH = spec.Height;
        int totalBytes = checked(targetW * targetH * 4);

        lock (_videoStageLock)
        {
            if (_disposed || !_isEnabled || !_workersRunning) return;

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

            new Span<uint>((uint*)_videoStagePtrs[slot], targetW * targetH).Fill(0xFF000000u);

            _videoReadySlot = slot;
            _videoWriteSlot = 1 - slot;
            _videoStageW = targetW;
            _videoStageH = targetH;
            _videoHasPending = true;
        }

        _videoSignal.Set();
    }

    private void StartWorkersLocked()
    {
        if (_workersRunning || _activeOutput == null || _disposed) return;
        _workersRunning = true;

        _videoWorker = new Thread(VideoWorkerLoop)
        {
            IsBackground = true,
            Name = "DeckLink-Video"
        };
        _videoWorker.SetApartmentState(ApartmentState.MTA);
        _videoWorker.Start();

        _audioWorker = new Thread(AudioWorkerLoop)
        {
            IsBackground = true,
            Name = "DeckLink-Audio"
        };
        _audioWorker.SetApartmentState(ApartmentState.MTA);
        _audioWorker.Start();
    }

    private void StopWorkersLocked()
    {
        _workersRunning = false;
        _videoSignal.Set();
        _audioSignal.Set();

        var vw = _videoWorker;
        _videoWorker = null;
        var aw = _audioWorker;
        _audioWorker = null;

        if (vw != null && vw != Thread.CurrentThread) vw.Join(1500);
        if (aw != null && aw != Thread.CurrentThread) aw.Join(1500);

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
    }

    private unsafe void VideoWorkerLoop()
    {
        // Keep video worker out of MMCSS "Pro Audio" so blitting/V-sync never starves audio output.
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { }
        while (_workersRunning)
        {
            _videoSignal.WaitOne(100);
            if (!_workersRunning) break;

            int slot, w, h;
            IntPtr srcPtr;
            lock (_videoStageLock)
            {
                if (!_videoHasPending || _videoReadySlot < 0) continue;
                slot = _videoReadySlot;
                _videoSendingSlot = slot;
                _videoHasPending = false;
                w = _videoStageW;
                h = _videoStageH;
                srcPtr = _videoStagePtrs[slot];
            }

            try
            {
                var output = _activeOutput;
                if (!_workersRunning || output == null || srcPtr == IntPtr.Zero) continue;
                if (!EnsureVideoFrameLocked(w, h)) continue;

                var buffer = _reusableFrame as IDeckLinkVideoBuffer;
                if (buffer == null) continue;

                if (buffer.StartAccess(BmdBufferAccessWrite) != 0) continue;
                try
                {
                    if (buffer.GetBytes(out IntPtr dstPtr) == 0 && dstPtr != IntPtr.Zero)
                    {
                        long totalBytes = (long)w * h * 4;
                        Buffer.MemoryCopy((void*)srcPtr, (void*)dstPtr, totalBytes, totalBytes);
                    }
                }
                finally
                {
                    buffer.EndAccess(BmdBufferAccessWrite);
                }

                int dispHr = output.DisplayVideoFrameSync((IDeckLinkVideoFrame)_reusableFrame!);
                if (dispHr < 0 && !_loggedVideoFailure)
                {
                    _loggedVideoFailure = true;
                    AppLog.Warn("DeckLinkOutput", $"DisplayVideoFrameSync failed on '{ActiveDeviceName}': 0x{dispHr:X8}");
                }
            }
            catch (Exception ex)
            {
                if (!_loggedVideoFailure)
                {
                    _loggedVideoFailure = true;
                    AppLog.Warn("DeckLinkOutput", $"SendVideoFrame error on '{ActiveDeviceName}'.", ex);
                }
            }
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
        while (_workersRunning)
        {
            _audioSignal.WaitOne(100);
            while (_workersRunning)
            {
                (IntPtr Ptr, int ByteSize, int Frames) item;
                lock (_audioQueueLock)
                {
                    if (_audioQueue.Count == 0) break;
                    item = _audioQueue.Dequeue();
                }

                try
                {
                    var output = _activeOutput;
                    if (_workersRunning && output != null && item.Ptr != IntPtr.Zero && item.Frames > 0)
                    {
                        int hr = output.WriteAudioSamplesSync(item.Ptr, (uint)item.Frames, out _);
                        if (hr < 0 && !_loggedAudioFailure)
                        {
                            _loggedAudioFailure = true;
                            AppLog.Warn("DeckLinkOutput", $"WriteAudioSamplesSync failed on '{ActiveDeviceName}': 0x{hr:X8}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!_loggedAudioFailure)
                    {
                        _loggedAudioFailure = true;
                        AppLog.Warn("DeckLinkOutput", $"SendAudioFrame error on '{ActiveDeviceName}'.", ex);
                    }
                }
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

    private unsafe void SendBlackFrameLocked(DeckLinkVideoMode mode)
    {
        try
        {
            var spec = VideoModeCatalog.Resolve(mode);
            if (!EnsureVideoFrameLocked(spec.Width, spec.Height)) return;
            if (_reusableFrame is not IDeckLinkVideoBuffer buffer) return;

            if (buffer.StartAccess(BmdBufferAccessWrite) != 0) return;
            try
            {
                if (buffer.GetBytes(out IntPtr dstPtr) == 0 && dstPtr != IntPtr.Zero)
                {
                    new Span<uint>((uint*)dstPtr, _frameWidth * _frameHeight).Fill(0xFF000000u);
                }
            }
            finally
            {
                buffer.EndAccess(BmdBufferAccessWrite);
            }

            _activeOutput?.DisplayVideoFrameSync((IDeckLinkVideoFrame)_reusableFrame!);
        }
        catch (Exception ex)
        {
            AppLog.Warn("DeckLinkOutput", $"SendBlackFrame failed on '{ActiveDeviceName}'.", ex);
        }
    }

    private void RefreshDevicesInternalLocked()
    {
        _detectedDevices.Clear();
        _deviceBusyStates.Clear();

        var devices = EnumeratePlaybackDevicesInternal();
        foreach (var d in devices)
        {
            _detectedDevices.Add(d.Name);
            _deviceBusyStates.Add(d.IsBusy);
            ReleaseCom(d.Device);
        }

        _isAvailable = _detectedDevices.Count > 0;
        if (!_isAvailable)
        {
            ActiveDeviceName = "No DeckLink";
        }
    }

    private bool OpenAndStartOutputLocked(int deviceIndex, DeckLinkVideoMode mode, out string? errorMsg)
    {
        errorMsg = null;
        DisableOutputLocked();

        var devices = EnumeratePlaybackDevicesInternal();
        if (devices.Count == 0 || deviceIndex < 0 || deviceIndex >= devices.Count)
        {
            foreach (var d in devices) ReleaseCom(d.Device);
            errorMsg = "DeckLink: Selected port not found";
            return false;
        }

        IDeckLink? chosen = null;
        string chosenName = devices[deviceIndex].Name;
        bool chosenBusy = devices[deviceIndex].IsBusy;
        for (int i = 0; i < devices.Count; i++)
        {
            if (i == deviceIndex) chosen = devices[i].Device;
            else ReleaseCom(devices[i].Device);
        }

        if (chosen is not IDeckLinkOutput output)
        {
            ReleaseCom(chosen);
            errorMsg = $"DeckLink Error: '{chosenName}' does not support video output";
            return false;
        }

        uint bmdMode = MapDisplayMode(mode);
        int hr = output.EnableVideoOutput(bmdMode, BmdVideoOutputFlagDefault);
        if (hr != 0)
        {
            ReleaseCom(output);
            ReleaseCom(chosen);
            errorMsg = chosenBusy
                ? $"DeckLink '{chosenName}' is in use by another app — select a free port in Tools"
                : $"DeckLink Error: '{chosenName}' rejected {VideoModeCatalog.Resolve(mode).ShortCode} (0x{hr:X8})";
            AppLog.Warn("DeckLinkOutput", $"EnableVideoOutput failed on {chosenName} for {mode} (busy={chosenBusy}): 0x{hr:X8}");
            return false;
        }

        int audioHr = output.EnableAudioOutput(
            BmdAudioSampleRate48kHz,
            BmdAudioSampleType16BitInteger,
            2,
            BmdAudioOutputStreamContinuous);
        if (audioHr != 0)
        {
            AppLog.Warn("DeckLinkOutput", $"EnableAudioOutput failed on {chosenName}: 0x{audioHr:X8}");
        }

        _activeDevice = chosen;
        _activeOutput = output;
        ActiveDeviceName = chosenName;
        return true;
    }

    private bool EnsureVideoFrameLocked(int width, int height)
    {
        if (_activeOutput == null) return false;
        if (_reusableFrame != null && _frameWidth == width && _frameHeight == height)
            return true;

        ReleaseCom(_reusableFrame);
        _reusableFrame = null;

        int hr = _activeOutput.CreateVideoFrame(
            width,
            height,
            width * 4,
            BmdFormat8BitBgra,
            BmdFrameFlagDefault,
            out var created);

        if (hr != 0 || created == null)
        {
            return false;
        }

        _reusableFrame = created;
        _frameWidth = width;
        _frameHeight = height;
        return true;
    }

    private void DisableOutputLocked()
    {
        StopWorkersLocked();

        ReleaseCom(_reusableFrame);
        _reusableFrame = null;
        _frameWidth = 0;
        _frameHeight = 0;
        _audioResampler.Reset();

        if (_activeOutput != null)
        {
            try { _activeOutput.DisableAudioOutput(); } catch { }
            try { _activeOutput.DisableVideoOutput(); } catch { }
            ReleaseCom(_activeOutput);
            _activeOutput = null;
        }

        if (_activeDevice != null)
        {
            ReleaseCom(_activeDevice);
            _activeDevice = null;
        }
    }

    private static List<(IDeckLink Device, string Name, bool IsBusy)> EnumeratePlaybackDevicesInternal()
    {
        var result = new List<(IDeckLink, string, bool)>();
        IDeckLinkIterator? iterator = null;
        try
        {
            var iterType = Type.GetTypeFromCLSID(ClsidDeckLinkIterator, throwOnError: false);
            if (iterType == null) return result;
            iterator = Activator.CreateInstance(iterType) as IDeckLinkIterator;
            if (iterator == null) return result;

            while (iterator.Next(out var dev) == 0 && dev != null)
            {
                bool supportsPlayback = true;
                bool isInactive = false;
                if (dev is IDeckLinkProfileAttributes attrs)
                {
                    if (attrs.GetInt(BmdDeckLinkVideoIoSupport, out long ioSupport) == 0)
                    {
                        supportsPlayback = (ioSupport & BmdDeviceSupportsPlayback) != 0;
                    }
                    if (attrs.GetInt(BmdDeckLinkDuplex, out long duplex) == 0)
                    {
                        isInactive = duplex == BmdDuplexInactive;
                    }
                }

                if (!supportsPlayback || isInactive)
                {
                    ReleaseCom(dev);
                    continue;
                }

                bool isBusy = false;
                if (dev is IDeckLinkStatus status && status.GetInt(BmdDeckLinkStatusBusy, out long busyVal) == 0)
                {
                    isBusy = busyVal != 0;
                }

                string name = "Blackmagic DeckLink";
                try
                {
                    if (dev.GetDisplayName(out string? disp) == 0 && !string.IsNullOrWhiteSpace(disp))
                        name = disp.Trim();
                    else if (dev.GetModelName(out string? model) == 0 && !string.IsNullOrWhiteSpace(model))
                        name = model.Trim();
                }
                catch { }

                result.Add((dev, name, isBusy));
            }
        }
        catch (COMException)
        {
            // Desktop Video driver not installed or COM class unregistered
        }
        catch (Exception ex)
        {
            AppLog.Warn("DeckLinkOutput", "DeckLink device enumeration failed.", ex);
        }
        finally
        {
            ReleaseCom(iterator);
        }

        return result;
    }

    public static uint MapDisplayMode(DeckLinkVideoMode mode) => mode switch
    {
        DeckLinkVideoMode.NTSC => 0x6E747363,         // 'ntsc'
        DeckLinkVideoMode.NTSC480p5994 => 0x6E747370,  // 'ntsp'
        DeckLinkVideoMode.PAL => 0x70616C20,          // 'pal '
        DeckLinkVideoMode.PAL576p50 => 0x70616C70,    // 'palp'
        DeckLinkVideoMode.HD720p25 or
        DeckLinkVideoMode.HD720p50 => 0x68703530,     // 'hp50'
        DeckLinkVideoMode.HD720p2997 or
        DeckLinkVideoMode.HD720p5994 => 0x68703539,   // 'hp59'
        DeckLinkVideoMode.HD720p30 or
        DeckLinkVideoMode.HD720p60 => 0x68703630,     // 'hp60'
        DeckLinkVideoMode.HD1080i50 => 0x48693530,    // 'Hi50'
        DeckLinkVideoMode.HD1080i5994 => 0x48693539,  // 'Hi59'
        DeckLinkVideoMode.HD1080i60 => 0x48693630,    // 'Hi60'
        DeckLinkVideoMode.HD1080p2398 => 0x32337073,  // '23ps'
        DeckLinkVideoMode.HD1080p24 => 0x32347073,    // '24ps'
        DeckLinkVideoMode.HD1080p25 => 0x48703235,    // 'Hp25'
        DeckLinkVideoMode.HD1080p2997 => 0x48703239,  // 'Hp29'
        DeckLinkVideoMode.HD1080p30 => 0x48703330,    // 'Hp30'
        DeckLinkVideoMode.HD1080p50 => 0x48703530,    // 'Hp50'
        DeckLinkVideoMode.HD1080p5994 => 0x48703539,  // 'Hp59'
        DeckLinkVideoMode.HD1080p60 => 0x48703630,    // 'Hp60'
        DeckLinkVideoMode.UHD2160p25 => 0x346B3235,   // '4k25'
        DeckLinkVideoMode.UHD2160p2997 => 0x346B3239, // '4k29'
        DeckLinkVideoMode.UHD2160p30 => 0x346B3330,   // '4k30'
        DeckLinkVideoMode.UHD2160p50 => 0x346B3530,   // '4k50'
        DeckLinkVideoMode.UHD2160p5994 => 0x346B3539, // '4k59'
        DeckLinkVideoMode.UHD2160p60 => 0x346B3630,   // '4k60'
        _ => 0x48703235                               // 'Hp25'
    };

    private string SetStatusLocked(string message)
    {
        StatusMessage = message;
        return message;
    }

    private static void RunOnMta(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA)
        {
            action();
            return;
        }

        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        if (captured != null) ExceptionDispatchInfo.Capture(captured).Throw();
    }

    private static T RunOnMta<T>(Func<T> func)
    {
        T result = default!;
        RunOnMta(() => { result = func(); });
        return result;
    }

    private static void ReleaseCom(object? comObj)
    {
        if (comObj != null && Marshal.IsComObject(comObj))
        {
            try { Marshal.ReleaseComObject(comObj); } catch { }
        }
    }

    public void Shutdown()
    {
        RunOnMta(() =>
        {
            lock (_lock)
            {
                DisableOutputLocked();
                _isEnabled = false;
            }
        });
    }

    public void Dispose()
    {
        RunOnMta(() =>
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                DisableOutputLocked();
                _isEnabled = false;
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
                lock (_audioQueueLock)
                {
                    while (_audioChunkPool.Count > 0) Marshal.FreeHGlobal(_audioChunkPool.Pop());
                    _audioChunkPoolBytes = 0;
                }
                _videoSignal.Dispose();
                _audioSignal.Dispose();
            }
        });
    }

    // COM interfaces matching DeckLinkAPI64.dll (Desktop Video 14.3+ / 15.1) TypeLib vtable order

    [ComImport, Guid("50fb36cd-3063-4b73-bdbb-958087f2d8ba"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeckLinkIterator
    {
        [PreserveSig]
        int Next([MarshalAs(UnmanagedType.Interface)] out IDeckLink? deckLinkInstance);
    }

    [ComImport, Guid("c418fbdd-0587-48ed-8fe5-640f0a14af91"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeckLink
    {
        [PreserveSig]
        int GetModelName([MarshalAs(UnmanagedType.BStr)] out string? modelName);
        [PreserveSig]
        int GetDisplayName([MarshalAs(UnmanagedType.BStr)] out string? displayName);
    }

    [ComImport, Guid("17d4bf8e-4911-473a-80a0-731cf6ff345b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeckLinkProfileAttributes
    {
        [PreserveSig]
        int GetFlag(uint cfgID, [MarshalAs(UnmanagedType.Bool)] out bool value);
        [PreserveSig]
        int GetInt(uint cfgID, out long value);
        [PreserveSig]
        int GetFloat(uint cfgID, out double value);
        [PreserveSig]
        int GetString(uint cfgID, [MarshalAs(UnmanagedType.BStr)] out string? value);
    }

    [ComImport, Guid("5f558200-4028-49bc-beac-db3fa4a96e46"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeckLinkStatus
    {
        [PreserveSig] int GetFlag(uint statusID, [MarshalAs(UnmanagedType.Bool)] out bool value);
        [PreserveSig] int GetInt(uint statusID, out long value);
        [PreserveSig] int GetFloat(uint statusID, out double value);
        [PreserveSig] int GetString(uint statusID, [MarshalAs(UnmanagedType.BStr)] out string? value);
        [PreserveSig] int GetBytes(uint statusID, IntPtr buffer, ref uint bufferSize);
    }

    [ComImport, Guid("6502091c-615f-4f51-baf6-45c4256dd5b0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeckLinkVideoFrame
    {
        [PreserveSig] int GetWidth();
        [PreserveSig] int GetHeight();
        [PreserveSig] int GetRowBytes();
        [PreserveSig] uint GetPixelFormat();
        [PreserveSig] uint GetFlags();
        [PreserveSig] int GetTimecode(uint format, out IntPtr timecode);
        [PreserveSig] int GetAncillaryData(out IntPtr ancillary);
    }

    [ComImport, Guid("cf9eb134-0374-4c5b-95fa-1ec14819ff62"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeckLinkMutableVideoFrame
    {
        [PreserveSig] int GetWidth();
        [PreserveSig] int GetHeight();
        [PreserveSig] int GetRowBytes();
        [PreserveSig] uint GetPixelFormat();
        [PreserveSig] uint GetFlags();
        [PreserveSig] int GetTimecode(uint format, out IntPtr timecode);
        [PreserveSig] int GetAncillaryData(out IntPtr ancillary);
        [PreserveSig] int SetFlags(uint newFlags);
        [PreserveSig] int SetTimecode(uint format, IntPtr timecode);
        [PreserveSig] int SetTimecodeFromComponents(uint format, byte hours, byte minutes, byte seconds, byte frames, uint flags);
        [PreserveSig] int SetAncillaryData(IntPtr ancillary);
        [PreserveSig] int SetTimecodeUserBits(uint format, uint userBits);
        [PreserveSig] int SetInterfaceProvider(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] object iface);
    }

    [ComImport, Guid("ccb4b64a-5c86-4e02-b778-885d352709fe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeckLinkVideoBuffer
    {
        [PreserveSig] int GetBytes(out IntPtr buffer);
        [PreserveSig] int StartAccess(uint flags);
        [PreserveSig] int EndAccess(uint flags);
    }

    [ComImport, Guid("1a8077f1-9fe2-4533-8147-2294305e253f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeckLinkOutput
    {
        [PreserveSig]
        int DoesSupportVideoMode(uint connection, uint requestedMode, uint requestedPixelFormat, uint conversionMode, uint flags, out uint actualMode, [MarshalAs(UnmanagedType.Bool)] out bool supported);
        [PreserveSig]
        int GetDisplayMode(uint displayMode, out IntPtr resultDisplayMode);
        [PreserveSig]
        int GetDisplayModeIterator(out IntPtr iterator);
        [PreserveSig]
        int SetScreenPreviewCallback(IntPtr previewCallback);
        [PreserveSig]
        int EnableVideoOutput(uint displayMode, uint flags);
        [PreserveSig]
        int DisableVideoOutput();
        [PreserveSig]
        int CreateVideoFrame(int width, int height, int rowBytes, uint pixelFormat, uint flags, [MarshalAs(UnmanagedType.Interface)] out IDeckLinkMutableVideoFrame? outFrame);
        [PreserveSig]
        int CreateVideoFrameWithBuffer(int width, int height, int rowBytes, uint pixelFormat, uint flags, [MarshalAs(UnmanagedType.Interface)] IDeckLinkVideoBuffer buffer, [MarshalAs(UnmanagedType.Interface)] out IDeckLinkMutableVideoFrame? outFrame);
        [PreserveSig]
        int RowBytesForPixelFormat(uint pixelFormat, int width, out int rowBytes);
        [PreserveSig]
        int CreateAncillaryData(uint pixelFormat, out IntPtr outBuffer);
        [PreserveSig]
        int DisplayVideoFrameSync([MarshalAs(UnmanagedType.Interface)] IDeckLinkVideoFrame theFrame);
        [PreserveSig]
        int ScheduleVideoFrame([MarshalAs(UnmanagedType.Interface)] IDeckLinkVideoFrame theFrame, long displayTime, long displayDuration, long timeScale);
        [PreserveSig]
        int SetScheduledFrameCompletionCallback(IntPtr theCallback);
        [PreserveSig]
        int GetBufferedVideoFrameCount(out uint bufferedFrameCount);
        [PreserveSig]
        int EnableAudioOutput(uint sampleRate, uint sampleType, uint channelCount, uint streamType);
        [PreserveSig]
        int DisableAudioOutput();
        [PreserveSig]
        int WriteAudioSamplesSync(IntPtr buffer, uint sampleFrameCount, out uint sampleFramesWritten);
    }
}
