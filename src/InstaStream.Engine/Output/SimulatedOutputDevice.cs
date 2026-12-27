using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Output;

/// <summary>
/// Simulated video output device that routes rendered frames to an in-memory preview bitmap.
/// Clearly labeled as [Simulated] and intended for development and non-hardware deployments.
/// </summary>
public class SimulatedOutputDevice : IOutputDevice
{
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<string>? ErrorOccurred;
    public event EventHandler<int>? DroppedFrames;
    public event EventHandler<int>? LateFrames;
    public event EventHandler<WriteableBitmap?>? PreviewBitmapChanged;

    public string Name => "Simulated Output [Software Preview]";
    public OutputMode Mode => OutputMode.Simulated;
    public bool IsConnected => true;
    public bool IsRunning { get; private set; }

    private readonly object _lock = new();
    private readonly Dispatcher? _explicitDispatcher;
    private long _framesOutput = 0;
    private long _framesDropped = 0;
    private long _framesLate = 0;
    private long _audioFramesOutput = 0;
    private long _audioFramesDropped = 0;
    private DateTime _startTime;
    private DateTime _lastFrameUtc = DateTime.MinValue;
    private WriteableBitmap? _previewBitmap;
    private int _width = 1920;
    private int _height = 1080;
    private readonly byte[]?[] _frameRing = new byte[3][];
    private int _frontSlot = 0;
    private int _writeSlot = 1;
    private int _uiSlot = -1;
    private bool _hasFrame;
    private int _latestWidth;
    private int _latestHeight;
    private int _latestStride;
    private int _uiRenderScheduled;
    private long _lastUiRenderTicks;
    private volatile bool _disposed;

    public bool IsFullscreenActive { get; set; }
    public bool IsMainWindowMinimized { get; set; }

    public int CurrentWidth => _width;
    public int CurrentHeight => _height;
    public long FramesOutput => _framesOutput;

    public SimulatedOutputDevice(Dispatcher? uiDispatcher = null)
    {
        _explicitDispatcher = uiDispatcher;
        StatusChanged?.Invoke(this, "Simulated output initialized");
    }

    private Dispatcher? ResolveDispatcher() => _explicitDispatcher ?? Application.Current?.Dispatcher;

    public Task<bool> InitializeAsync(ChannelSettings settings)
    {
        try
        {
            if (settings == null)
            {
                var error = "Initialization failed: ChannelSettings cannot be null.";
                ErrorOccurred?.Invoke(this, error);
                StatusChanged?.Invoke(this, error);
                return Task.FromResult(false);
            }

            var spec = VideoModeCatalog.Resolve(settings.VideoMode);
            _width = spec.Width;
            _height = spec.Height;

            EnsurePreviewBitmap(_width, _height);

            StatusChanged?.Invoke(this, $"Simulated Output Initialized ({_width}x{_height})");
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            var msg = $"Simulated output initialization error: {ex.Message}";
            ErrorOccurred?.Invoke(this, msg);
            StatusChanged?.Invoke(this, msg);
            return Task.FromResult(false);
        }
    }

    public Task StartAsync()
    {
        lock (_lock)
        {
            IsRunning = true;
            _startTime = DateTime.UtcNow;
            _framesOutput = 0;
            _framesDropped = 0;
            _framesLate = 0;
            _audioFramesOutput = 0;
            _audioFramesDropped = 0;
        }

        StatusChanged?.Invoke(this, "Simulated Output Running");
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        lock (_lock)
        {
            IsRunning = false;
        }

        StatusChanged?.Invoke(this, "Simulated Output Stopped");
        return Task.CompletedTask;
    }

    public Task<bool> WriteFrameAsync(IFrame frame)
    {
        if (_disposed || frame == null || frame.Data == IntPtr.Zero)
            return Task.FromResult(false);

        if (!IsRunning)
        {
            Interlocked.Increment(ref _framesDropped);
            DroppedFrames?.Invoke(this, 1);
            return Task.FromResult(false);
        }

        // Skip preview frame copies and DWM uploads while minimized (unless fullscreen monitor is active).
        if (IsMainWindowMinimized && !IsFullscreenActive)
        {
            Interlocked.Increment(ref _framesOutput);
            return Task.FromResult(true);
        }

        bool dropped = false;
        bool late = false;

        lock (_lock)
        {
            if (_disposed || !IsRunning)
            {
                Interlocked.Increment(ref _framesDropped);
                dropped = true;
            }
            else
            {
                if (_lastFrameUtc != DateTime.MinValue)
                {
                    var gap = DateTime.UtcNow - _lastFrameUtc;
                    if (gap > TimeSpan.FromMilliseconds(150))
                    {
                        Interlocked.Increment(ref _framesLate);
                        late = true;
                    }
                }
                _lastFrameUtc = DateTime.UtcNow;

                var srcWidth = frame.Width;
                var srcHeight = frame.Height;
                var srcStride = frame.Stride > 0 ? frame.Stride : srcWidth * 4;

                // Downscale large frames for the small console preview monitor to slash memory copy & UI upload cost
                int scaleFactor = 1;
                if (!IsFullscreenActive)
                {
                    if (srcWidth >= 2560) scaleFactor = 4;
                    else if (srcWidth >= 1280) scaleFactor = 2;
                }

                int width = scaleFactor > 1 ? Math.Max(1, srcWidth / scaleFactor) : srcWidth;
                int height = scaleFactor > 1 ? Math.Max(1, srcHeight / scaleFactor) : srcHeight;
                int stride = scaleFactor > 1 ? width * 4 : srcStride;
                var bufferSize = stride * height;

                int writeSlot = _writeSlot;
                var writeBuf = _frameRing[writeSlot];
                if (writeBuf == null || writeBuf.Length != bufferSize)
                {
                    writeBuf = new byte[bufferSize];
                    _frameRing[writeSlot] = writeBuf;
                }
                unsafe
                {
                    fixed (byte* pDst = writeBuf)
                    {
                        if (scaleFactor == 1)
                        {
                            Buffer.MemoryCopy((void*)frame.Data, pDst, bufferSize, bufferSize);
                        }
                        else
                        {
                            byte* pSrcBase = (byte*)frame.Data;
                            uint* pDst32 = (uint*)pDst;
                            for (int y = 0; y < height; y++)
                            {
                                uint* pSrcRow = (uint*)(pSrcBase + ((long)y * scaleFactor * srcStride));
                                uint* pDstRow = pDst32 + ((long)y * width);
                                for (int x = 0; x < width; x++)
                                {
                                    pDstRow[x] = pSrcRow[x * scaleFactor];
                                }
                            }
                        }
                    }
                }

                _frontSlot = writeSlot;
                _hasFrame = true;
                _latestWidth = width;
                _latestHeight = height;
                _latestStride = stride;
                for (int i = 0; i < 3; i++)
                {
                    if (i != _frontSlot && i != _uiSlot)
                    {
                        _writeSlot = i;
                        break;
                    }
                }

                _framesOutput++;
            }
        }

        if (dropped)
        {
            DroppedFrames?.Invoke(this, 1);
            return Task.FromResult(false);
        }
        if (late)
        {
            LateFrames?.Invoke(this, 1);
        }

        // Dispatch UI render outside _lock to prevent deadlocks and coalesce frames under heavy load
        var dispatcher = ResolveDispatcher();
        if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
        {
            if (dispatcher.CheckAccess())
            {
                RenderLatestToPreviewBitmap();
            }
            else
            {
                // Cap tiny monitor preview uploads to ~30fps when fullscreen monitor is closed
                long nowTicks = Environment.TickCount64;
                if (IsFullscreenActive || (nowTicks - Interlocked.Read(ref _lastUiRenderTicks)) >= 32)
                {
                    if (Interlocked.Exchange(ref _uiRenderScheduled, 1) == 0)
                    {
                        Interlocked.Exchange(ref _lastUiRenderTicks, nowTicks);
                        dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(RenderLatestToPreviewBitmap));
                    }
                }
            }
        }

        return Task.FromResult(true);
    }

    private void RenderLatestToPreviewBitmap()
    {
        // Reset scheduling gate BEFORE acquiring _lock so any concurrent frame will re-schedule cleanly
        Interlocked.Exchange(ref _uiRenderScheduled, 0);
        if (_disposed) return;

        int width, height, stride, byteCount;
        byte[]? readBuf;
        lock (_lock)
        {
            if (_disposed || !_hasFrame || _latestWidth <= 0 || _latestHeight <= 0)
                return;

            width = _latestWidth;
            height = _latestHeight;
            stride = _latestStride;
            byteCount = stride * height;
            readBuf = _frameRing[_frontSlot];
            if (readBuf == null || readBuf.Length < byteCount)
                return;

            _uiSlot = _frontSlot;
        }

        try
        {
            EnsurePreviewBitmap(width, height);
            var bmp = _previewBitmap;
            if (!_disposed && bmp != null && bmp.PixelWidth == width && bmp.PixelHeight == height)
            {
                bmp.Lock();
                try
                {
                    bmp.WritePixels(
                        new Int32Rect(0, 0, width, height),
                        readBuf,
                        stride,
                        0);
                }
                finally
                {
                    bmp.Unlock();
                }
            }
        }
        finally
        {
            lock (_lock)
            {
                _uiSlot = -1;
            }
        }
    }

    private void EnsurePreviewBitmap(int width, int height)
    {
        if (_disposed) return;

        if (_previewBitmap == null || _previewBitmap.PixelWidth != width || _previewBitmap.PixelHeight != height)
        {
            var dispatcher = ResolveDispatcher();
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    // Avoid blocking the real-time playback thread on an occluded/throttled UI dispatcher.
                    dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => EnsurePreviewBitmap(width, height)));
                }
                return;
            }

            try
            {
                _previewBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
                _width = width;
                _height = height;
                PreviewBitmapChanged?.Invoke(this, _previewBitmap);
            }
            catch
            {
                // In headless unit test runners without WPF dispatcher/STA, preview bitmap creation can be skipped
            }
        }
    }

    /// <summary>
    /// Returns a copy of the latest rendered frame buffer for testing verification.
    /// </summary>
    public byte[]? GetLatestFrameCopy()
    {
        lock (_lock)
        {
            if (!_hasFrame) return null;
            var latest = _frameRing[_frontSlot];
            if (latest == null) return null;
            var copy = new byte[latest.Length];
            Buffer.BlockCopy(latest, 0, copy, 0, latest.Length);
            return copy;
        }
    }

    public Task<bool> WriteAudioAsync(IAudioFrame audioFrame)
    {
        if (!IsRunning) return Task.FromResult(false);

        lock (_lock)
        {
            _audioFramesOutput++;
        }
        return Task.FromResult(true);
    }

    public Task<OutputStatistics> GetStatisticsAsync()
    {
        var elapsed = DateTime.UtcNow - _startTime;
        var fps = elapsed.TotalSeconds > 0 ? _framesOutput / elapsed.TotalSeconds : 0;

        return Task.FromResult(new OutputStatistics(
            _framesOutput, _framesDropped, _framesLate,
            _audioFramesOutput, _audioFramesDropped,
            fps, 0, GC.GetTotalMemory(false)));
    }

    public void ConfigureFillKey(bool enable, int fillIndex, int keyIndex)
    {
        StatusChanged?.Invoke(this, $"Fill+Key: {(enable ? "Enabled" : "Disabled")} Fill:{fillIndex} Key:{keyIndex}");
    }

    public WriteableBitmap? GetPreviewBitmap() => _previewBitmap;

    public void Dispose()
    {
        _disposed = true;
        StopAsync().GetAwaiter().GetResult();
        lock (_lock)
        {
            _previewBitmap = null;
            _hasFrame = false;
            Array.Clear(_frameRing, 0, _frameRing.Length);
        }
    }
}
