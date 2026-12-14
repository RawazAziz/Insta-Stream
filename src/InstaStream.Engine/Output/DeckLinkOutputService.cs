using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using InstaStream.Engine.Playback;

namespace InstaStream.Engine.Output;

public interface IDeckLinkOutputService : IDisposable
{
    bool IsAvailable { get; }
    bool IsEnabled { get; }
    string ActiveDeviceName { get; }
    IReadOnlyList<string> DetectedDevices { get; }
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
/// Auto-detects playback-capable DeckLink devices/ports and degrades cleanly when no driver or card is installed.
/// </summary>
public sealed class DeckLinkOutputService : IDeckLinkOutputService
{
    private static readonly Guid ClsidDeckLinkIterator = new("ba6c6f44-6da5-4dce-94aa-ee2d1372a676");

    private const uint BmdDeckLinkVideoIoSupport = 0x76696F73; // 'vios'
    private const long BmdDeviceSupportsPlayback = 0x00000002;
    private const uint BmdFormat8BitBgra = 0x42475241; // 'BGRA'
    private const uint BmdFrameFlagDefault = 0x00000000;
    private const uint BmdVideoOutputFlagDefault = 0x00000000;
    private const uint BmdAudioSampleRate48kHz = 48000;
    private const uint BmdAudioSampleType16BitInteger = 16;
    private const uint BmdAudioOutputStreamContinuous = 0;
    private const uint BmdBufferAccessWrite = 2;

    private readonly object _lock = new();
    private readonly List<string> _detectedDevices = new();

    private IDeckLink? _activeDevice;
    private IDeckLinkOutput? _activeOutput;
    private IDeckLinkMutableVideoFrame? _reusableFrame;
    private int _frameWidth;
    private int _frameHeight;
    private IntPtr _pcm16Buffer = IntPtr.Zero;
    private int _pcm16CapacityBytes;

    private bool _isAvailable;
    private bool _isEnabled;
    private int _selectedDeviceIndex;
    private DeckLinkVideoMode _currentMode = DeckLinkVideoMode.HD1080p25;
    private bool _disposed;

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
    public int SelectedDeviceIndex => _selectedDeviceIndex;
    public DeckLinkVideoMode CurrentVideoMode => _currentMode;
    public string StatusMessage { get; private set; } = "DeckLink: Not Checked";

    public event EventHandler<string>? StatusChanged;

    public IReadOnlyList<string> RefreshDevices()
    {
        lock (_lock)
        {
            _detectedDevices.Clear();
            var devices = EnumeratePlaybackDevicesInternal();
            foreach (var d in devices)
            {
                _detectedDevices.Add(d.Name);
                ReleaseCom(d.Device);
            }

            _isAvailable = _detectedDevices.Count > 0;
            if (!_isAvailable)
            {
                ActiveDeviceName = "No DeckLink";
                UpdateStatus("DeckLink: No playback card detected");
            }
            else if (_selectedDeviceIndex < 0 || _selectedDeviceIndex >= _detectedDevices.Count)
            {
                _selectedDeviceIndex = 0;
                ActiveDeviceName = _detectedDevices[0];
            }
            else
            {
                ActiveDeviceName = _detectedDevices[_selectedDeviceIndex];
            }

            return _detectedDevices.ToArray();
        }
    }

    public bool Initialize(DeckLinkVideoMode mode = DeckLinkVideoMode.HD1080p25, int deviceIndex = 0)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            _currentMode = mode;
            _selectedDeviceIndex = Math.Max(0, deviceIndex);

            RefreshDevices();
            if (!_isAvailable)
            {
                return false;
            }

            if (_selectedDeviceIndex >= _detectedDevices.Count)
            {
                _selectedDeviceIndex = 0;
            }

            ActiveDeviceName = _detectedDevices[_selectedDeviceIndex];
            UpdateStatus(_isEnabled
                ? $"DeckLink Active: {ActiveDeviceName} ({VideoModeCatalog.Resolve(_currentMode).ShortCode})"
                : $"DeckLink Ready: {ActiveDeviceName} (Standby)");
            return true;
        }
    }

    public bool SetEnabled(bool enabled)
    {
        lock (_lock)
        {
            if (_disposed) return false;

            if (!enabled)
            {
                DisableOutputLocked();
                _isEnabled = false;
                UpdateStatus(_isAvailable
                    ? $"DeckLink OFF: {ActiveDeviceName}"
                    : "DeckLink: No playback card detected");
                return true;
            }

            if (!_isAvailable)
            {
                RefreshDevices();
                if (!_isAvailable)
                {
                    _isEnabled = false;
                    return false;
                }
            }

            if (!OpenAndStartOutputLocked(_selectedDeviceIndex, _currentMode))
            {
                _isEnabled = false;
                return false;
            }

            _isEnabled = true;
            var spec = VideoModeCatalog.Resolve(_currentMode);
            UpdateStatus($"DeckLink ON: {ActiveDeviceName} ({spec.ShortCode})");
            SendBlackFrameLocked(_currentMode);
            return true;
        }
    }

    public bool SelectDevice(int deviceIndex)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (!_isAvailable) RefreshDevices();
            if (deviceIndex < 0 || deviceIndex >= _detectedDevices.Count) return false;

            _selectedDeviceIndex = deviceIndex;
            ActiveDeviceName = _detectedDevices[deviceIndex];

            if (_isEnabled)
            {
                DisableOutputLocked();
                if (!OpenAndStartOutputLocked(_selectedDeviceIndex, _currentMode))
                {
                    _isEnabled = false;
                    return false;
                }
                var spec = VideoModeCatalog.Resolve(_currentMode);
                UpdateStatus($"DeckLink ON: {ActiveDeviceName} ({spec.ShortCode})");
                SendBlackFrameLocked(_currentMode);
            }
            else
            {
                UpdateStatus($"DeckLink Ready: {ActiveDeviceName} (Standby)");
            }
            return true;
        }
    }

    public bool SetVideoMode(DeckLinkVideoMode mode)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (_currentMode == mode && (!_isEnabled || _activeOutput != null)) return true;

            _currentMode = mode;
            if (!_isEnabled) return true;

            DisableOutputLocked();
            if (!OpenAndStartOutputLocked(_selectedDeviceIndex, _currentMode))
            {
                _isEnabled = false;
                return false;
            }

            var spec = VideoModeCatalog.Resolve(_currentMode);
            UpdateStatus($"DeckLink ON: {ActiveDeviceName} ({spec.ShortCode})");
            SendBlackFrameLocked(_currentMode);
            return true;
        }
    }

    public unsafe void SendVideoFrame(IFrame frame, double frameRate = 25.0, bool isInterlaced = false)
    {
        if (frame == null || frame.Data == IntPtr.Zero || frame.Width <= 0 || frame.Height <= 0)
            return;

        lock (_lock)
        {
            if (_disposed || !_isEnabled || _activeOutput == null)
                return;

            var spec = VideoModeCatalog.Resolve(_currentMode);
            if (!EnsureVideoFrameLocked(spec.Width, spec.Height))
                return;

            var buffer = _reusableFrame as IDeckLinkVideoBuffer;
            if (buffer == null) return;

            int hr = buffer.StartAccess(BmdBufferAccessWrite);
            if (hr != 0) return;

            try
            {
                hr = buffer.GetBytes(out IntPtr dstPtr);
                if (hr != 0 || dstPtr == IntPtr.Zero) return;

                int dstStride = _frameWidth * 4;
                int srcStride = frame.Stride > 0 ? frame.Stride : frame.Width * 4;

                if (frame.Width == _frameWidth && frame.Height == _frameHeight && srcStride == dstStride)
                {
                    long totalBytes = (long)dstStride * _frameHeight;
                    Buffer.MemoryCopy((void*)frame.Data, (void*)dstPtr, totalBytes, totalBytes);
                }
                else
                {
                    uint* pClear = (uint*)dstPtr;
                    int clearPixels = _frameWidth * _frameHeight;
                    for (int i = 0; i < clearPixels; i++) pClear[i] = 0xFF000000u;

                    int copyW = Math.Min(frame.Width, _frameWidth);
                    int copyH = Math.Min(frame.Height, _frameHeight);
                    int copyBytes = copyW * 4;
                    int dstOffsetX = (_frameWidth - copyW) / 2;
                    int dstOffsetY = (_frameHeight - copyH) / 2;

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
            }
            finally
            {
                buffer.EndAccess(BmdBufferAccessWrite);
            }

            _activeOutput.DisplayVideoFrameSync((IDeckLinkVideoFrame)_reusableFrame!);
        }
    }

    public unsafe void SendAudioFrame(IAudioFrame frame, float gain = 1.0f)
    {
        if (frame == null || frame.Data == IntPtr.Zero || frame.Samples <= 0 || frame.Channels <= 0)
            return;

        lock (_lock)
        {
            if (_disposed || !_isEnabled || _activeOutput == null)
                return;

            int samples = frame.Samples;
            int outChannels = 2;
            int neededBytes = samples * outChannels * sizeof(short);
            if (_pcm16Buffer == IntPtr.Zero || _pcm16CapacityBytes < neededBytes)
            {
                if (_pcm16Buffer != IntPtr.Zero) Marshal.FreeHGlobal(_pcm16Buffer);
                _pcm16Buffer = Marshal.AllocHGlobal(neededBytes);
                _pcm16CapacityBytes = neededBytes;
            }

            float* pSrc = (float*)frame.Data;
            short* pDst = (short*)_pcm16Buffer;
            float absGain = MathF.Max(0f, gain);
            int srcChannels = frame.Channels;

            if (frame.Format == AudioSampleFormat.FLTP)
            {
                float* ch0 = pSrc;
                float* ch1 = srcChannels > 1 ? pSrc + samples : pSrc;
                for (int s = 0; s < samples; s++)
                {
                    float l = AudioFrame.SoftLimitSample(ch0[s] * absGain, EnableSoftLimiter);
                    float r = AudioFrame.SoftLimitSample(ch1[s] * absGain, EnableSoftLimiter);
                    pDst[s * 2] = (short)Math.Clamp(l * 32767f, -32768f, 32767f);
                    pDst[s * 2 + 1] = (short)Math.Clamp(r * 32767f, -32768f, 32767f);
                }
            }
            else
            {
                for (int s = 0; s < samples; s++)
                {
                    int baseIdx = s * srcChannels;
                    float l = AudioFrame.SoftLimitSample(pSrc[baseIdx] * absGain, EnableSoftLimiter);
                    float r = srcChannels > 1
                        ? AudioFrame.SoftLimitSample(pSrc[baseIdx + 1] * absGain, EnableSoftLimiter)
                        : l;
                    pDst[s * 2] = (short)Math.Clamp(l * 32767f, -32768f, 32767f);
                    pDst[s * 2 + 1] = (short)Math.Clamp(r * 32767f, -32768f, 32767f);
                }
            }

            _activeOutput.WriteAudioSamplesSync(_pcm16Buffer, (uint)samples, out _);
        }
    }

    public void SendBlackFrame(DeckLinkVideoMode? mode = null)
    {
        lock (_lock)
        {
            if (_disposed || !_isEnabled || _activeOutput == null) return;
            SendBlackFrameLocked(mode ?? _currentMode);
        }
    }

    private unsafe void SendBlackFrameLocked(DeckLinkVideoMode mode)
    {
        var spec = VideoModeCatalog.Resolve(mode);
        if (!EnsureVideoFrameLocked(spec.Width, spec.Height)) return;
        if (_reusableFrame is not IDeckLinkVideoBuffer buffer) return;

        if (buffer.StartAccess(BmdBufferAccessWrite) != 0) return;
        try
        {
            if (buffer.GetBytes(out IntPtr dstPtr) == 0 && dstPtr != IntPtr.Zero)
            {
                uint* pPixels = (uint*)dstPtr;
                int count = _frameWidth * _frameHeight;
                for (int i = 0; i < count; i++) pPixels[i] = 0xFF000000u;
            }
        }
        finally
        {
            buffer.EndAccess(BmdBufferAccessWrite);
        }

        _activeOutput?.DisplayVideoFrameSync((IDeckLinkVideoFrame)_reusableFrame!);
    }

    private bool OpenAndStartOutputLocked(int deviceIndex, DeckLinkVideoMode mode)
    {
        DisableOutputLocked();

        var devices = EnumeratePlaybackDevicesInternal();
        if (devices.Count == 0 || deviceIndex < 0 || deviceIndex >= devices.Count)
        {
            foreach (var d in devices) ReleaseCom(d.Device);
            UpdateStatus("DeckLink: Selected port not found");
            return false;
        }

        IDeckLink? chosen = null;
        string chosenName = devices[deviceIndex].Name;
        for (int i = 0; i < devices.Count; i++)
        {
            if (i == deviceIndex) chosen = devices[i].Device;
            else ReleaseCom(devices[i].Device);
        }

        if (chosen is not IDeckLinkOutput output)
        {
            ReleaseCom(chosen);
            UpdateStatus($"DeckLink Error: '{chosenName}' does not expose IDeckLinkOutput");
            return false;
        }

        uint bmdMode = MapDisplayMode(mode);
        int hr = output.EnableVideoOutput(bmdMode, BmdVideoOutputFlagDefault);
        if (hr != 0)
        {
            ReleaseCom(output);
            ReleaseCom(chosen);
            UpdateStatus($"DeckLink Error: {chosenName} rejected {VideoModeCatalog.Resolve(mode).ShortCode} (0x{hr:X8})");
            AppLog.Warn("DeckLinkOutput", $"EnableVideoOutput failed on {chosenName} for {mode}: 0x{hr:X8}");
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
        ReleaseCom(_reusableFrame);
        _reusableFrame = null;
        _frameWidth = 0;
        _frameHeight = 0;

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

    private static List<(IDeckLink Device, string Name)> EnumeratePlaybackDevicesInternal()
    {
        var result = new List<(IDeckLink, string)>();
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
                if (dev is IDeckLinkProfileAttributes attrs)
                {
                    if (attrs.GetInt(BmdDeckLinkVideoIoSupport, out long ioSupport) == 0)
                    {
                        supportsPlayback = (ioSupport & BmdDeviceSupportsPlayback) != 0;
                    }
                }

                if (!supportsPlayback)
                {
                    ReleaseCom(dev);
                    continue;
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

                result.Add((dev, name));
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

    private void UpdateStatus(string message)
    {
        StatusMessage = message;
        StatusChanged?.Invoke(this, message);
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
        lock (_lock)
        {
            DisableOutputLocked();
            _isEnabled = false;
            if (_pcm16Buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_pcm16Buffer);
                _pcm16Buffer = IntPtr.Zero;
                _pcm16CapacityBytes = 0;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            Shutdown();
        }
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
