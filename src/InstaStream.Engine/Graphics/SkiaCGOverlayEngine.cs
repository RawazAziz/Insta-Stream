using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using InstaStream.Engine.Playback;
using SkiaSharp;

namespace InstaStream.Engine.Graphics;

public enum BugCorner
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight
}

/// <summary>
/// SkiaSharp real-time broadcast Character Generator (CG), canvas scaler, and transition compositor.
/// Composites Station Logo Bug, Live On-Air Clock, Lower Third Banner, Scrolling Ticker, and Fade/Dissolve
/// transitions directly into BGRA32 output frames for both WPF preview and NDI output.
/// </summary>
public sealed class SkiaCGOverlayEngine : ICGEngine
{
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<Guid, CGElement> _customElements = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private int _canvasWidth = 1920;
    private int _canvasHeight = 1080;
    private double _frameRate = 25.0;
    private bool _isRunning;
    private SKImage? _logoImage;
    private SKImage? _scaledLogoImage;
    private byte[]? _scaledLogoBytes;
    private int[]? _scaledLogoRowMinX;
    private int[]? _scaledLogoRowMaxX;
    private int _scaledLogoW;
    private int _scaledLogoH;
    private string? _logoPath;

    private ClipMediaCgPlayer? _mediaOverlayPlayer;
    private SKBitmap? _mediaOverlaySourceBitmap;
    private byte[]? _staticOverlayBytes;
    private int[]? _staticRowMinX;
    private int[]? _staticRowMaxX;
    private int _staticCropX;
    private int _staticCropY;
    private int _staticCropW;
    private int _staticCropH;
    private int _staticCropStride;
    private string? _mediaOverlayPath;
    private float _tickerX;
    private DateTime _lastTickUtc = DateTime.UtcNow;

    // Reusable Skia vector paint & font cache (eliminates per-frame native Skia object allocation)
    private int _cachedSkiaHeight;
    private SKFont? _clockFont;
    private SKFont? _l3TitleFont;
    private SKFont? _l3SubFont;
    private SKFont? _tickerFont;
    private SKFont? _subFont;
    private SKFont? _customFont;
    private SKPaint? _logoPaint;
    private SKPaint? _darkPillPaint;
    private SKPaint? _redAccentPaint;
    private SKPaint? _blueAccentPaint;
    private SKPaint? _blueLinePaint;
    private SKPaint? _whitePaint;
    private SKPaint? _subBluePaint;
    private SKPaint? _tickerBgPaint;
    private SKPaint? _wipeEdgePaint;
    private SKPaint? _drawFramePaint;
    private string? _cachedTickerRaw;
    private string? _cachedTickerFormatted;
    private float _cachedTickerAdvance;
    private int _cachedTickerCanvasHeight;
    private long _cachedClockSecond = -1;
    private string? _cachedClockFormat;
    private string _cachedClockText = "";
    private float _cachedClockWidth;
    private float _cachedClockCanvasHeight;
    private byte[]? _vectorCacheBytes;
    private int[]? _vectorCacheRowMinX;
    private int[]? _vectorCacheRowMaxX;
    private int _vectorCacheMinY;
    private int _vectorCacheMaxY = -1;
    private string? _vectorCacheKey;
    private int _vectorCacheW;
    private int _vectorCacheH;

    public event EventHandler<CGElement>? ElementAdded;
    public event EventHandler<CGElement>? ElementRemoved;
    public event EventHandler<CGElement>? ElementUpdated;
    public event EventHandler<IFrame>? CGFrameReady;
    public event EventHandler? OverlaySettingsChanged;

    public void NotifyOverlayChanged() => OverlaySettingsChanged?.Invoke(this, EventArgs.Empty);

    // Broadcast CG Settings (thread-safe via _lock or volatile primitives)
    public bool IsLogoEnabled { get; set; }
    public string? LogoImagePath
    {
        get => _logoPath;
        set => SetLogoImage(value);
    }
    public BugCorner LogoCorner { get; set; } = BugCorner.TopRight;
    public double LogoOpacity { get; set; } = 0.90;
    public double LogoScale { get; set; } = 0.14; // Relative to canvas height

    public bool IsClockEnabled { get; set; }
    public string ClockFormat { get; set; } = "HH:mm:ss";

    public bool IsLowerThirdEnabled { get; set; }
    public string LowerThirdTitle { get; set; } = "INSTA STREAM LIVE";
    public string LowerThirdSubtitle { get; set; } = "24/7 Automated Broadcast Playout";

    public bool IsTickerEnabled { get; set; }
    public string TickerText { get; set; } = "INSTA STREAM BROADCAST AUTOMATION  •  LIVE NDI PLAYOUT FEED  •  ";
    public double TickerSpeedPixelsPerSec { get; set; } = 130.0;
    public TickerDataSourceType TickerSourceType { get; set; } = TickerDataSourceType.TextFile;
    public string TickerSourceLocation { get; set; } = string.Empty;

    public bool IsSubtitlesEnabled { get; set; } = true;
    public string? ActiveSubtitleText { get; set; }

    public string? MediaOverlayPath => _mediaOverlayPath;
    public bool MediaOverlayLoop { get; set; } = true;
    public double MediaOverlayOpacity { get; set; } = 1.0;
    public bool HasMediaOverlay => _staticOverlayBytes != null || _mediaOverlaySourceBitmap != null || _mediaOverlayPlayer != null;

    private bool HasNonLogoVectorOverlays =>
        IsClockEnabled ||
        (IsLowerThirdEnabled && (!string.IsNullOrWhiteSpace(LowerThirdTitle) || !string.IsNullOrWhiteSpace(LowerThirdSubtitle))) ||
        (IsTickerEnabled && !string.IsNullOrWhiteSpace(TickerText)) ||
        (IsSubtitlesEnabled && !string.IsNullOrWhiteSpace(ActiveSubtitleText)) ||
        !_customElements.IsEmpty;

    private bool HasVectorSkiaOverlays =>
        (IsLogoEnabled && _logoImage != null) ||
        HasNonLogoVectorOverlays;

    public bool IsFadeOutActive { get; set; }
    public int CanvasWidth => _canvasWidth;
    public int CanvasHeight => _canvasHeight;
    public double CanvasFrameRate => _frameRate;
    public bool IsInterlaced { get; private set; }

    public bool HasAnyActiveOverlay =>
        HasMediaOverlay ||
        HasVectorSkiaOverlays;

    public Task<bool> InitializeAsync(int width, int height, double frameRate) =>
        InitializeAsync(width, height, frameRate, isInterlaced: false);

    public Task<bool> InitializeAsync(int width, int height, double frameRate, bool isInterlaced)
    {
        lock (_lock)
        {
            _canvasWidth = width > 0 ? width : 1920;
            _canvasHeight = height > 0 ? height : 1080;
            _frameRate = frameRate > 0 ? frameRate : 25.0;
            IsInterlaced = isInterlaced;
            _tickerX = _canvasWidth;

            InvalidateScaledLogoLocked();
            DisposeSkiaPaintCacheLocked();

            if (_mediaOverlaySourceBitmap != null)
            {
                BuildCroppedStaticOverlayLocked(_mediaOverlaySourceBitmap);
            }

            if (_mediaOverlayPlayer != null && !string.IsNullOrWhiteSpace(_mediaOverlayPath))
            {
                string activePath = _mediaOverlayPath;
                bool activeLoop = MediaOverlayLoop;
                _mediaOverlayPlayer.Dispose();
                _mediaOverlayPlayer = new ClipMediaCgPlayer(activePath, _canvasWidth, _canvasHeight, _frameRate, activeLoop);
            }
        }
        return Task.FromResult(true);
    }

    public Task StartAsync()
    {
        _isRunning = true;
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        _isRunning = false;
        return Task.CompletedTask;
    }

    public void SetMediaOverlay(string? path, bool loop = true, double opacity = 1.0)
    {
        lock (_lock)
        {
            SetMediaOverlayLocked(path, loop, opacity);
        }
        NotifyOverlayChanged();
    }

    private void SetMediaOverlayLocked(string? path, bool loop, double opacity)
    {
        _mediaOverlayPlayer?.Dispose();
        _mediaOverlayPlayer = null;
        _mediaOverlaySourceBitmap?.Dispose();
        _mediaOverlaySourceBitmap = null;
        _staticOverlayBytes = null;
        _staticRowMinX = null;
        _staticRowMaxX = null;
        _staticCropW = 0;
        _staticCropH = 0;
        _mediaOverlayPath = null;
        MediaOverlayLoop = loop;
        MediaOverlayOpacity = Math.Clamp(opacity, 0.05, 1.0);

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        _mediaOverlayPath = path;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (IsStaticCgImageExtension(ext))
        {
            SKBitmap? loaded = null;
            try
            {
                using var stream = File.OpenRead(path);
                using var decoded = SKBitmap.Decode(stream);
                if (decoded != null)
                {
                    loaded = decoded.Copy(SKColorType.Bgra8888);
                }
            }
            catch { }

            // Fallback via WPF/WIC decoder (handles TIFF/multi-page/unusual bitmap formats cleanly)
            if (loaded == null)
            {
                try
                {
                    using var wicStream = File.OpenRead(path);
                    var wicDec = System.Windows.Media.Imaging.BitmapDecoder.Create(
                        wicStream,
                        System.Windows.Media.Imaging.BitmapCreateOptions.None,
                        System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                    var wicFrame = wicDec.Frames[0];
                    var conv = new System.Windows.Media.Imaging.FormatConvertedBitmap(
                        wicFrame,
                        System.Windows.Media.PixelFormats.Bgra32,
                        null,
                        0);
                    int w = conv.PixelWidth;
                    int h = conv.PixelHeight;
                    int stride = w * 4;
                    var px = new byte[stride * h];
                    conv.CopyPixels(px, stride, 0);
                    loaded = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
                    System.Runtime.InteropServices.Marshal.Copy(px, 0, loaded.GetPixels(), px.Length);
                }
                catch
                {
                    loaded?.Dispose();
                    loaded = null;
                }
            }

            if (loaded != null)
            {
                _mediaOverlaySourceBitmap = loaded;
                BuildCroppedStaticOverlayLocked(loaded);
                return;
            }
        }

        // Video / animated CG formats (.mov, .mp4, .mkv, .avi, .webm, .wmv, .gif, .apng, .tga, etc.)
        _mediaOverlayPlayer = new ClipMediaCgPlayer(path, _canvasWidth, _canvasHeight, _frameRate, loop);
    }

    private unsafe void BuildCroppedStaticOverlayLocked(SKBitmap source)
    {
        int w = _canvasWidth;
        int h = _canvasHeight;
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        if (surface == null) return;

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        float aspect = (float)source.Width / Math.Max(1, source.Height);
        float canvasAspect = (float)w / Math.Max(1, h);
        float drawW = aspect >= canvasAspect ? w : h * aspect;
        float drawH = aspect >= canvasAspect ? w / Math.Max(0.01f, aspect) : h;
        float drawX = (w - drawW) * 0.5f;
        float drawY = (h - drawH) * 0.5f;

        using var srcImg = SKImage.FromBitmap(source);
        using var paint = new SKPaint { IsAntialias = true };
        canvas.DrawImage(srcImg, SKRect.Create(drawX, drawY, drawW, drawH),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        canvas.Flush();

        using var fullBmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        if (!surface.ReadPixels(fullBmp.Info, fullBmp.GetPixels(), fullBmp.RowBytes, 0, 0))
            return;

        byte* pFull = (byte*)fullBmp.GetPixels();
        int rowBytes = fullBmp.RowBytes;
        int minX = w, minY = h, maxX = -1, maxY = -1;

        for (int y = 0; y < h; y++)
        {
            uint* row = (uint*)(pFull + y * rowBytes);
            for (int x = 0; x < w; x++)
            {
                if ((row[x] & 0xFF000000u) != 0)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            _staticOverlayBytes = null;
            _staticRowMinX = null;
            _staticRowMaxX = null;
            _staticCropW = 0;
            _staticCropH = 0;
            return;
        }

        _staticCropX = minX;
        _staticCropY = minY;
        _staticCropW = (maxX - minX) + 1;
        _staticCropH = (maxY - minY) + 1;
        _staticCropStride = _staticCropW * 4;
        _staticOverlayBytes = new byte[_staticCropStride * _staticCropH];
        var rowMin = new int[_staticCropH];
        var rowMax = new int[_staticCropH];

        fixed (byte* pDst = _staticOverlayBytes)
        {
            for (int r = 0; r < _staticCropH; r++)
            {
                Buffer.MemoryCopy(
                    pFull + (minY + r) * rowBytes + minX * 4,
                    pDst + r * _staticCropStride,
                    _staticCropStride,
                    _staticCropStride);

                uint* dstPixels = (uint*)(pDst + r * _staticCropStride);
                int rMin = -1;
                int rMax = -1;
                for (int x = 0; x < _staticCropW; x++)
                {
                    if ((dstPixels[x] & 0xFF000000u) != 0)
                    {
                        rMin = x;
                        break;
                    }
                }
                if (rMin >= 0)
                {
                    for (int x = _staticCropW - 1; x >= rMin; x--)
                    {
                        if ((dstPixels[x] & 0xFF000000u) != 0)
                        {
                            rMax = x;
                            break;
                        }
                    }
                }
                rowMin[r] = rMin;
                rowMax[r] = rMax;
            }
        }

        _staticRowMinX = rowMin;
        _staticRowMaxX = rowMax;
    }

    private static bool IsStaticCgImageExtension(string ext) => ext switch
    {
        ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".tif" or ".tiff" => true,
        _ => false
    };

    public void SetLogoImage(string? path)
    {
        lock (_lock)
        {
            _logoPath = path;
            _logoImage?.Dispose();
            _logoImage = null;
            InvalidateScaledLogoLocked();
            DisposeSkiaPaintCacheLocked();

            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                try
                {
                    using var stream = File.OpenRead(path);
                    using var decoded = SKBitmap.Decode(stream);
                    if (decoded != null)
                    {
                        using var rgba = decoded.Copy(SKColorType.Bgra8888);
                        if (rgba != null)
                        {
                            _logoImage = SKImage.FromBitmap(rgba);
                        }
                    }
                }
                catch { }
            }
        }
    }

    public Task<CGElement> AddElementAsync(CGElement element)
    {
        _customElements[element.Id] = element;
        ElementAdded?.Invoke(this, element);
        return Task.FromResult(element);
    }

    public Task RemoveElementAsync(Guid elementId)
    {
        if (_customElements.TryRemove(elementId, out var removed))
        {
            ElementRemoved?.Invoke(this, removed);
        }
        return Task.CompletedTask;
    }

    public Task UpdateElementAsync(CGElement element)
    {
        _customElements[element.Id] = element;
        ElementUpdated?.Invoke(this, element);
        return Task.CompletedTask;
    }

    public Task ClearAsync()
    {
        IsLogoEnabled = false;
        IsClockEnabled = false;
        IsLowerThirdEnabled = false;
        IsTickerEnabled = false;
        lock (_lock)
        {
            SetMediaOverlayLocked(null, true, 1.0);
        }
        _customElements.Clear();
        NotifyOverlayChanged();
        return Task.CompletedTask;
    }

    public Task<CGTemplate> LoadTemplateAsync(CGTemplate template)
    {
        var dto = template != null ? TryDeserializePresetJson(template.JsonData) : null;
        if (dto != null)
        {
            IsLogoEnabled = dto.IsLogoEnabled;
            LogoCorner = dto.LogoCorner;
            LogoOpacity = Math.Clamp(dto.LogoOpacity, 0.05, 1.0);
            LogoScale = Math.Clamp(dto.LogoScale, 0.04, 0.35);
            if (!string.IsNullOrWhiteSpace(dto.LogoImagePath))
                SetLogoImage(dto.LogoImagePath);

            IsClockEnabled = dto.IsClockEnabled;
            ClockFormat = string.IsNullOrWhiteSpace(dto.ClockFormat) ? "HH:mm:ss" : dto.ClockFormat;

            IsLowerThirdEnabled = dto.IsLowerThirdEnabled;
            LowerThirdTitle = dto.LowerThirdTitle ?? string.Empty;
            LowerThirdSubtitle = dto.LowerThirdSubtitle ?? string.Empty;

            IsTickerEnabled = dto.IsTickerEnabled;
            TickerText = dto.TickerText ?? string.Empty;
            TickerSpeedPixelsPerSec = Math.Clamp(dto.TickerSpeedPixelsPerSec, 20.0, 600.0);

            ClipMediaCgPlayer? spawnedPlayer;
            lock (_lock)
            {
                SetMediaOverlayLocked(dto.MediaOverlayPath, dto.MediaOverlayLoop, dto.MediaOverlayOpacity);
                spawnedPlayer = _mediaOverlayPlayer;
            }

            if (spawnedPlayer != null)
            {
                spawnedPlayer.WaitForFirstFrame(100);
            }

            NotifyOverlayChanged();
        }
        return Task.FromResult(template ?? new CGTemplate());
    }

    public Task<CGTemplate> SaveTemplateAsync(string name, string description)
    {
        var dto = CapturePresetState();
        var template = new CGTemplate
        {
            Name = string.IsNullOrWhiteSpace(name) ? "CG Preset" : name.Trim(),
            Description = description ?? string.Empty,
            JsonData = SerializePresetJson(dto)
        };
        return Task.FromResult(template);
    }

    public CgPresetState CapturePresetState() => new()
    {
        IsLogoEnabled = IsLogoEnabled,
        LogoImagePath = _logoPath,
        LogoCorner = LogoCorner,
        LogoOpacity = LogoOpacity,
        LogoScale = LogoScale,
        IsClockEnabled = IsClockEnabled,
        ClockFormat = ClockFormat,
        IsLowerThirdEnabled = IsLowerThirdEnabled,
        LowerThirdTitle = LowerThirdTitle,
        LowerThirdSubtitle = LowerThirdSubtitle,
        IsTickerEnabled = IsTickerEnabled,
        TickerText = TickerText,
        TickerSpeedPixelsPerSec = TickerSpeedPixelsPerSec,
        MediaOverlayPath = _mediaOverlayPath,
        MediaOverlayLoop = MediaOverlayLoop,
        MediaOverlayOpacity = MediaOverlayOpacity
    };

    public static string SerializePresetJson(CgPresetState state) => JsonSerializer.Serialize(state);

    public static CgPresetState? TryDeserializePresetJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<CgPresetState>(json); }
        catch { return null; }
    }

    public sealed class CgPresetState
    {
        public bool IsLogoEnabled { get; set; }
        public string? LogoImagePath { get; set; }
        public BugCorner LogoCorner { get; set; } = BugCorner.TopRight;
        public double LogoOpacity { get; set; } = 0.90;
        public double LogoScale { get; set; } = 0.14;
        public bool IsClockEnabled { get; set; }
        public string ClockFormat { get; set; } = "HH:mm:ss";
        public bool IsLowerThirdEnabled { get; set; }
        public string LowerThirdTitle { get; set; } = string.Empty;
        public string LowerThirdSubtitle { get; set; } = string.Empty;
        public bool IsTickerEnabled { get; set; }
        public string TickerText { get; set; } = string.Empty;
        public double TickerSpeedPixelsPerSec { get; set; } = 130.0;
        public string? MediaOverlayPath { get; set; }
        public bool MediaOverlayLoop { get; set; } = true;
        public double MediaOverlayOpacity { get; set; } = 1.0;
    }

    public Task SetTickerDataAsync(string data)
    {
        TickerText = data ?? string.Empty;
        return Task.CompletedTask;
    }

    public Task<bool> WriteFrameAsync(IFrame videoFrame)
    {
        return Task.FromResult(videoFrame != null && _isRunning);
    }

    /// <summary>
    /// Zero-copy fast path for owned source frames: blends active CG overlays directly onto sourceFrame when
    /// source dimensions match channel canvas and no resize/transition is needed. Allocates a new VideoFrame only when required.
    /// </summary>
    public IFrame ComposeOrApplyInPlace(
        IFrame sourceFrame,
        AspectRatioMode aspectMode,
        IFrame? dissolveFromFrame,
        double transitionAlpha,
        TransitionType transition,
        out VideoFrame? newlyAllocatedFrame)
    {
        newlyAllocatedFrame = null;
        if (sourceFrame == null || sourceFrame.Data == IntPtr.Zero)
        {
            return sourceFrame!;
        }

        int canvasW, canvasH;
        bool hasAny;
        lock (_lock)
        {
            canvasW = _canvasWidth;
            canvasH = _canvasHeight;
            hasAny = HasAnyActiveOverlay;
        }

        bool needsResize = sourceFrame.Width != canvasW || sourceFrame.Height != canvasH;
        bool needsFadeOrDissolve = dissolveFromFrame != null || transitionAlpha < 0.999;

        if (!needsResize && !needsFadeOrDissolve)
        {
            if (!hasAny)
            {
                return sourceFrame;
            }

            ApplyActiveOverlays(sourceFrame.Data, sourceFrame.Stride, canvasW, canvasH);
            CGFrameReady?.Invoke(this, sourceFrame);
            return sourceFrame;
        }

        newlyAllocatedFrame = ComposeFrame(sourceFrame, aspectMode, dissolveFromFrame, transitionAlpha, transition);
        return (IFrame?)newlyAllocatedFrame ?? sourceFrame;
    }

    /// <summary>
    /// Renders normalized channel-resolution output (applying aspect mode, fade/dissolve, and active CG overlays)
    /// into a newly owned VideoFrame. Returns null if the source frame already matches canvas dimensions with no overlays.
    /// </summary>
    public VideoFrame? ComposeFrame(
        IFrame sourceFrame,
        AspectRatioMode aspectMode = AspectRatioMode.Letterbox,
        IFrame? dissolveFromFrame = null,
        double transitionAlpha = 1.0,
        TransitionType transition = TransitionType.Cut)
    {
        if (sourceFrame == null || sourceFrame.Data == IntPtr.Zero) return null;

        int canvasW, canvasH;
        bool hasAny;
        lock (_lock)
        {
            canvasW = _canvasWidth;
            canvasH = _canvasHeight;
            hasAny = HasAnyActiveOverlay;
        }

        bool needsResize = sourceFrame.Width != canvasW || sourceFrame.Height != canvasH;
        bool needsFadeOrDissolve = dissolveFromFrame != null || transitionAlpha < 0.999;

        if (!needsResize && !needsFadeOrDissolve && !hasAny)
        {
            return null; // Fast zero-copy path
        }

        var output = VideoFrame.AllocateBgra32(
            canvasW,
            canvasH,
            sourceFrame.Timestamp,
            sourceFrame.Duration,
            sourceFrame.FrameNumber,
            clearBuffer: false);

        try
        {
            bool canDirectCopyBase = !needsResize && !needsFadeOrDissolve;
            if (canDirectCopyBase)
            {
                // Copy matching base video directly without zero-clearing or Skia redraw
                output.CopyFrom(sourceFrame.Data, output.BufferSize);
                ApplyActiveOverlays(output.Data, output.Stride, canvasW, canvasH);
            }
            else
            {
                bool hasMedia;
                bool hasLogo;
                bool hasOtherVector;
                lock (_lock)
                {
                    var outInfo = new SKImageInfo(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                    using var surface = SKSurface.Create(outInfo, output.Data, output.Stride);
                    if (surface == null)
                    {
                        output.Dispose();
                        return null;
                    }

                    var canvas = surface.Canvas;
                    canvas.Clear(SKColors.Black);

                    float clampedAlpha = (float)Math.Clamp(transitionAlpha, 0.0, 1.0);

                    if (transition == TransitionType.Wipe &&
                        dissolveFromFrame != null &&
                        dissolveFromFrame.Data != IntPtr.Zero &&
                        clampedAlpha < 0.999f)
                    {
                        DrawScaledFrameLocked(canvas, dissolveFromFrame, aspectMode, 1.0f, canvasW, canvasH);
                        float wipeX = canvasW * clampedAlpha;
                        canvas.Save();
                        canvas.ClipRect(SKRect.Create(0, 0, wipeX, canvasH));
                        DrawScaledFrameLocked(canvas, sourceFrame, aspectMode, 1.0f, canvasW, canvasH);
                        canvas.Restore();

                        EnsureSkiaPaintCacheLocked(canvasH);
                        _wipeEdgePaint!.StrokeWidth = Math.Max(2f, canvasW / 480f);
                        canvas.DrawLine(wipeX, 0, wipeX, canvasH, _wipeEdgePaint);
                    }
                    else
                    {
                        if (dissolveFromFrame != null && dissolveFromFrame.Data != IntPtr.Zero && clampedAlpha < 0.999f)
                        {
                            DrawScaledFrameLocked(canvas, dissolveFromFrame, aspectMode, 1.0f, canvasW, canvasH);
                        }
                        DrawScaledFrameLocked(canvas, sourceFrame, aspectMode, clampedAlpha, canvasW, canvasH);
                    }

                    hasMedia = HasMediaOverlay;
                    hasLogo = IsLogoEnabled && _logoImage != null;
                    hasOtherVector = HasNonLogoVectorOverlays;
                    if (hasOtherVector && !hasMedia)
                    {
                        DrawBroadcastOverlaysLocked(canvas, canvasW, canvasH);
                    }
                    canvas.Flush();
                }

                if (hasMedia)
                {
                    BlendMediaOverlayDirect(output.Data, output.Stride, canvasW, canvasH);
                }

                if (hasLogo && (!hasOtherVector || hasMedia))
                {
                    BlendScaledLogoDirect(output.Data, output.Stride, canvasW, canvasH);
                }

                if (hasOtherVector && hasMedia)
                {
                    lock (_lock)
                    {
                        if (HasNonLogoVectorOverlays)
                        {
                            var outInfo = new SKImageInfo(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                            using var overlaySurf = SKSurface.Create(outInfo, output.Data, output.Stride);
                            if (overlaySurf != null)
                            {
                                DrawBroadcastOverlaysLocked(overlaySurf.Canvas, canvasW, canvasH, skipLogo: hasLogo);
                                overlaySurf.Canvas.Flush();
                            }
                        }
                    }
                }
            }

            CGFrameReady?.Invoke(this, output);
            return output;
        }
        catch
        {
            output.Dispose();
            return null;
        }
    }

    private void ApplyActiveOverlays(IntPtr targetData, int targetStride, int canvasW, int canvasH)
    {
        bool hasMedia;
        bool hasLogo;
        bool hasOtherVector;
        lock (_lock)
        {
            hasMedia = HasMediaOverlay;
            hasLogo = IsLogoEnabled && _logoImage != null;
            hasOtherVector = HasNonLogoVectorOverlays;
        }

        if (hasMedia)
        {
            BlendMediaOverlayDirect(targetData, targetStride, canvasW, canvasH);
        }

        // Fast direct-blend path when only the corner logo bug is enabled (avoids per-frame SKSurface creation)
        if (hasLogo && !hasOtherVector)
        {
            BlendScaledLogoDirect(targetData, targetStride, canvasW, canvasH);
            return;
        }

        if (hasLogo || hasOtherVector)
        {
            byte[]? vecBytes = null;
            int[]? vecMinX = null;
            int[]? vecMaxX = null;
            int vecMinY = 0, vecMaxY = -1;
            bool usedCache = false;

            lock (_lock)
            {
                if (!HasVectorSkiaOverlays) return;
                // Cache non-ticker, non-custom vector overlays (Clock/Logo/LowerThird/Subtitles) so 24/25 frames skip SKSurface.
                if (!IsTickerEnabled && _customElements.IsEmpty)
                {
                    long sec = IsClockEnabled ? DateTime.Now.Ticks / TimeSpan.TicksPerSecond : -1;
                    string key = string.Join("|",
                        canvasW, canvasH,
                        IsLogoEnabled && _logoImage != null, _logoPath ?? "", LogoCorner, LogoOpacity.ToString("F2"), LogoScale.ToString("F3"),
                        IsClockEnabled, ClockFormat ?? "", sec,
                        IsLowerThirdEnabled, LowerThirdTitle ?? "", LowerThirdSubtitle ?? "",
                        IsSubtitlesEnabled, ActiveSubtitleText ?? "");

                    if (_vectorCacheBytes == null || _vectorCacheW != canvasW || _vectorCacheH != canvasH || _vectorCacheKey != key)
                    {
                        RebuildVectorCacheLocked(canvasW, canvasH, key);
                    }

                    vecBytes = _vectorCacheBytes;
                    vecMinX = _vectorCacheRowMinX;
                    vecMaxX = _vectorCacheRowMaxX;
                    vecMinY = _vectorCacheMinY;
                    vecMaxY = _vectorCacheMaxY;
                    usedCache = vecBytes != null;
                }

                if (!usedCache)
                {
                    var outInfo = new SKImageInfo(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                    using var surface = SKSurface.Create(outInfo, targetData, targetStride);
                    if (surface != null)
                    {
                        DrawBroadcastOverlaysLocked(surface.Canvas, canvasW, canvasH);
                        surface.Canvas.Flush();
                    }
                }
            }

            if (usedCache && vecBytes != null && vecMaxY >= vecMinY)
            {
                BlendBgraSpansUnsafe(
                    targetData, targetStride, 0, vecMinY,
                    vecBytes, canvasW * 4, 0, vecMinY,
                    canvasW, vecMaxY - vecMinY + 1,
                    vecMinX, vecMaxX, vecMinY,
                    1.0);
            }
        }
    }

    private unsafe void RebuildVectorCacheLocked(int canvasW, int canvasH, string key)
    {
        int stride = canvasW * 4;
        int totalBytes = stride * canvasH;
        var info = new SKImageInfo(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var surface = SKSurface.Create(info);
        if (surface == null)
        {
            _vectorCacheBytes = null;
            _vectorCacheKey = null;
            _vectorCacheMaxY = -1;
            return;
        }

        surface.Canvas.Clear(SKColors.Transparent);
        DrawBroadcastOverlaysLocked(surface.Canvas, canvasW, canvasH);
        surface.Canvas.Flush();

        if (_vectorCacheBytes == null || _vectorCacheBytes.Length != totalBytes)
        {
            _vectorCacheBytes = new byte[totalBytes];
            _vectorCacheRowMinX = new int[canvasH];
            _vectorCacheRowMaxX = new int[canvasH];
        }

        fixed (byte* pDst = _vectorCacheBytes)
        {
            if (surface.ReadPixels(info, (IntPtr)pDst, stride, 0, 0))
            {
                ClipMediaCgPlayer.ComputeActiveRowBounds(
                    _vectorCacheBytes, canvasW, canvasH,
                    _vectorCacheRowMinX!, _vectorCacheRowMaxX!,
                    out _vectorCacheMinY, out _vectorCacheMaxY);
                _vectorCacheW = canvasW;
                _vectorCacheH = canvasH;
                _vectorCacheKey = key;
                return;
            }
        }

        _vectorCacheBytes = null;
        _vectorCacheKey = null;
        _vectorCacheMaxY = -1;
    }

    private void InvalidateScaledLogoLocked()
    {
        _scaledLogoImage?.Dispose();
        _scaledLogoImage = null;
        _scaledLogoBytes = null;
        _scaledLogoRowMinX = null;
        _scaledLogoRowMaxX = null;
        _scaledLogoW = 0;
        _scaledLogoH = 0;
    }

    private unsafe void EnsureScaledLogoLocked(int canvasH)
    {
        if (_logoImage == null) return;
        int targetH = Math.Max(1, (int)Math.Round(canvasH * Math.Clamp(LogoScale, 0.04, 0.35)));
        float aspect = (float)_logoImage.Width / Math.Max(1, _logoImage.Height);
        int targetW = Math.Max(1, (int)Math.Round(targetH * aspect));

        if (_scaledLogoImage != null && _scaledLogoBytes != null && _scaledLogoW == targetW && _scaledLogoH == targetH)
            return;

        InvalidateScaledLogoLocked();
        using var scaledSurf = SKSurface.Create(new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        if (scaledSurf == null) return;

        scaledSurf.Canvas.Clear(SKColors.Transparent);
        scaledSurf.Canvas.DrawImage(_logoImage, SKRect.Create(0, 0, targetW, targetH),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        scaledSurf.Canvas.Flush();

        var bytes = new byte[targetW * targetH * 4];
        fixed (byte* pDst = bytes)
        {
            if (scaledSurf.ReadPixels(new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Unpremul), (IntPtr)pDst, targetW * 4, 0, 0))
            {
                var rowMin = new int[targetH];
                var rowMax = new int[targetH];
                ClipMediaCgPlayer.ComputeActiveRowBounds(bytes, targetW, targetH, rowMin, rowMax, out _, out _);
                _scaledLogoBytes = bytes;
                _scaledLogoRowMinX = rowMin;
                _scaledLogoRowMaxX = rowMax;
            }
        }

        _scaledLogoImage = scaledSurf.Snapshot();
        _scaledLogoW = targetW;
        _scaledLogoH = targetH;
    }

    private void BlendScaledLogoDirect(IntPtr dstData, int dstStride, int canvasW, int canvasH)
    {
        byte[]? logoBytes;
        int[]? rowMinX;
        int[]? rowMaxX;
        int logoW, logoH, x, y;
        double opacity;

        lock (_lock)
        {
            if (!IsLogoEnabled || _logoImage == null) return;
            EnsureScaledLogoLocked(canvasH);
            logoBytes = _scaledLogoBytes;
            rowMinX = _scaledLogoRowMinX;
            rowMaxX = _scaledLogoRowMaxX;
            logoW = _scaledLogoW;
            logoH = _scaledLogoH;
            if (logoBytes == null || logoW <= 0 || logoH <= 0) return;

            float safeMarginX = canvasW * 0.03f;
            float safeMarginY = canvasH * 0.04f;
            x = (int)Math.Round(LogoCorner is BugCorner.TopLeft or BugCorner.BottomLeft
                ? safeMarginX
                : canvasW - safeMarginX - logoW);
            y = (int)Math.Round(LogoCorner is BugCorner.TopLeft or BugCorner.TopRight
                ? safeMarginY
                : canvasH - safeMarginY - logoH - (IsTickerEnabled ? canvasH * 0.06f : 0f));
            opacity = Math.Clamp(LogoOpacity, 0.05, 1.0);
        }

        int srcX = x < 0 ? -x : 0;
        int srcY = y < 0 ? -y : 0;
        int dstX = Math.Max(0, x);
        int dstY = Math.Max(0, y);
        int drawW = Math.Min(logoW - srcX, canvasW - dstX);
        int drawH = Math.Min(logoH - srcY, canvasH - dstY);
        if (drawW <= 0 || drawH <= 0) return;

        BlendBgraSpansUnsafe(
            dstData, dstStride, dstX, dstY,
            logoBytes, logoW * 4, srcX, srcY,
            drawW, drawH,
            rowMinX, rowMaxX, srcY,
            opacity);
    }

    private void BlendMediaOverlayDirect(IntPtr dstData, int dstStride, int canvasW, int canvasH)
    {
        ClipMediaCgPlayer? player;
        byte[]? staticBytes;
        int[]? staticMinX;
        int[]? staticMaxX;
        int cropX, cropY, cropW, cropH, cropStride;
        double opacity;

        lock (_lock)
        {
            player = _mediaOverlayPlayer;
            staticBytes = _staticOverlayBytes;
            staticMinX = _staticRowMinX;
            staticMaxX = _staticRowMaxX;
            cropX = _staticCropX;
            cropY = _staticCropY;
            cropW = _staticCropW;
            cropH = _staticCropH;
            cropStride = _staticCropStride;
            opacity = MediaOverlayOpacity;
        }

        if (player != null && player.TryAcquireLatestFrame(out var playerBuf, out var pRowMinX, out var pRowMaxX, out int minY, out int maxY) && playerBuf != null)
        {
            try
            {
                if (maxY >= minY)
                {
                    int w = Math.Min(canvasW, player.Width);
                    int srcStride = player.Width * 4;
                    int rows = Math.Min(canvasH, maxY + 1) - minY;
                    if (rows > 0)
                    {
                        BlendBgraSpansUnsafe(
                            dstData, dstStride, 0, minY,
                            playerBuf, srcStride, 0, minY,
                            w, rows,
                            pRowMinX, pRowMaxX, minY,
                            opacity);
                    }
                }
            }
            finally
            {
                player.ReleaseLatestFrame();
            }
        }
        else if (staticBytes != null && cropW > 0 && cropH > 0)
        {
            int drawW = Math.Min(cropW, canvasW - cropX);
            int drawH = Math.Min(cropH, canvasH - cropY);
            if (drawW > 0 && drawH > 0)
            {
                BlendBgraSpansUnsafe(
                    dstData, dstStride, cropX, cropY,
                    staticBytes, cropStride, 0, 0,
                    drawW, drawH,
                    staticMinX, staticMaxX, 0,
                    opacity);
            }
        }
    }

    private static unsafe void BlendBgraSpansUnsafe(
        IntPtr dstBase,
        int dstStride,
        int dstX,
        int dstY,
        byte[] srcBytes,
        int srcStride,
        int srcX,
        int srcY,
        int width,
        int height,
        int[]? rowMinX,
        int[]? rowMaxX,
        int spanOffsetY,
        double opacity)
    {
        bool fullOpacity = opacity >= 0.999;
        uint opacityScale = (uint)Math.Clamp(Math.Round(opacity * 255.0), 1, 255);

        fixed (byte* pSrcFixed = srcBytes)
        {
            byte* pSrcBase = pSrcFixed;
            byte* pDstBase = (byte*)dstBase;

            // Avoid ThreadPool scheduling overhead for corner logos and small/medium overlays
            if ((long)width * height >= 400_000)
            {
                const int ChunkSize = 128;
                int chunks = (height + ChunkSize - 1) / ChunkSize;
                Parallel.For(0, chunks, chunkIdx =>
                {
                    int startRow = chunkIdx * ChunkSize;
                    int endRow = Math.Min(height, startRow + ChunkSize);
                    BlendRowRangeUnsafe(
                        pDstBase, dstStride, dstX, dstY,
                        pSrcBase, srcStride, srcX, srcY,
                        width, startRow, endRow,
                        rowMinX, rowMaxX, spanOffsetY,
                        fullOpacity, opacityScale);
                });
            }
            else
            {
                BlendRowRangeUnsafe(
                    pDstBase, dstStride, dstX, dstY,
                    pSrcBase, srcStride, srcX, srcY,
                    width, 0, height,
                    rowMinX, rowMaxX, spanOffsetY,
                    fullOpacity, opacityScale);
            }
        }
    }

    private static unsafe void BlendRowRangeUnsafe(
        byte* pDstBase,
        int dstStride,
        int dstX,
        int dstY,
        byte* pSrcBase,
        int srcStride,
        int srcX,
        int srcY,
        int width,
        int startRow,
        int endRow,
        int[]? rowMinX,
        int[]? rowMaxX,
        int spanOffsetY,
        bool fullOpacity,
        uint opacityScale)
    {
        for (int row = startRow; row < endRow; row++)
        {
            int xStart = 0;
            int xEnd = width;

            if (rowMinX != null && rowMaxX != null)
            {
                int spanIdx = spanOffsetY + row;
                if ((uint)spanIdx < (uint)rowMinX.Length)
                {
                    int rMin = rowMinX[spanIdx];
                    if (rMin < 0) continue; // Completely transparent row
                    int rMax = rowMaxX[spanIdx];
                    if (rMax < rMin) continue;

                    xStart = Math.Max(0, rMin - srcX);
                    xEnd = Math.Min(width, (rMax - srcX) + 1);
                    if (xStart >= xEnd) continue;
                }
            }

            uint* dRow = (uint*)(pDstBase + (dstY + row) * dstStride + dstX * 4);
            uint* sRow = (uint*)(pSrcBase + (srcY + row) * srcStride + srcX * 4);

            int x = xStart;
            while (x + 1 < xEnd)
            {
                ulong pair = *(ulong*)(sRow + x);
                if ((pair & 0xFF000000FF000000UL) == 0)
                {
                    x += 2;
                    continue;
                }

                uint s0 = sRow[x];
                uint a0 = s0 >> 24;
                if (a0 != 0)
                {
                    if (fullOpacity && a0 == 255) dRow[x] = s0;
                    else dRow[x] = BlendSinglePixel(dRow[x], s0, fullOpacity ? a0 : ((a0 * opacityScale + 127u) / 255u));
                }

                uint s1 = sRow[x + 1];
                uint a1 = s1 >> 24;
                if (a1 != 0)
                {
                    if (fullOpacity && a1 == 255) dRow[x + 1] = s1;
                    else dRow[x + 1] = BlendSinglePixel(dRow[x + 1], s1, fullOpacity ? a1 : ((a1 * opacityScale + 127u) / 255u));
                }
                x += 2;
            }

            if (x < xEnd)
            {
                uint s = sRow[x];
                uint a = s >> 24;
                if (a != 0)
                {
                    if (fullOpacity && a == 255) dRow[x] = s;
                    else dRow[x] = BlendSinglePixel(dRow[x], s, fullOpacity ? a : ((a * opacityScale + 127u) / 255u));
                }
            }
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static uint BlendSinglePixel(uint dstPx, uint srcPx, uint a)
    {
        if (a == 0) return dstPx;
        if (a >= 255) return srcPx | 0xFF000000u;

        uint invA = 255u - a;
        uint sb = srcPx & 0xFFu;
        uint sg = (srcPx >> 8) & 0xFFu;
        uint sr = (srcPx >> 16) & 0xFFu;

        uint db = dstPx & 0xFFu;
        uint dg = (dstPx >> 8) & 0xFFu;
        uint dr = (dstPx >> 16) & 0xFFu;

        uint tb = sb * a + db * invA;
        uint tg = sg * a + dg * invA;
        uint tr = sr * a + dr * invA;

        uint ob = (tb + 1u + (tb >> 8)) >> 8;
        uint og = (tg + 1u + (tg >> 8)) >> 8;
        uint or_ = (tr + 1u + (tr >> 8)) >> 8;

        return ob | (og << 8) | (or_ << 16) | 0xFF000000u;
    }

    private void DrawScaledFrameLocked(SKCanvas canvas, IFrame frame, AspectRatioMode mode, float opacity, int canvasW, int canvasH)
    {
        var srcInfo = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var srcImage = SKImage.FromPixels(srcInfo, frame.Data, frame.Stride);
        if (srcImage == null) return;

        SKRect destRect;
        if (mode == AspectRatioMode.Original)
        {
            float left = (canvasW - frame.Width) / 2f;
            float top = (canvasH - frame.Height) / 2f;
            destRect = SKRect.Create(left, top, frame.Width, frame.Height);
        }
        else if (mode == AspectRatioMode.Stretch)
        {
            destRect = SKRect.Create(0, 0, canvasW, canvasH);
        }
        else
        {
            float scaleX = (float)canvasW / frame.Width;
            float scaleY = (float)canvasH / frame.Height;
            float scale = mode == AspectRatioMode.Crop ? Math.Max(scaleX, scaleY) : Math.Min(scaleX, scaleY);
            float w = frame.Width * scale;
            float h = frame.Height * scale;
            destRect = SKRect.Create((canvasW - w) / 2f, (canvasH - h) / 2f, w, h);
        }

        EnsureSkiaPaintCacheLocked(canvasH);
        _drawFramePaint!.Color = SKColors.White.WithAlpha((byte)Math.Clamp(opacity * 255f, 0f, 255f));
        canvas.DrawImage(srcImage, destRect, new SKSamplingOptions(SKFilterMode.Linear), _drawFramePaint);
    }

    private void EnsureSkiaPaintCacheLocked(int h)
    {
        if (_cachedSkiaHeight == h && _clockFont != null) return;

        DisposeSkiaPaintCacheLocked();
        _cachedSkiaHeight = h;

        _clockFont = new SKFont(SKTypeface.Default, h * 0.032f) { Embolden = true };
        _l3TitleFont = new SKFont(SKTypeface.Default, h * 0.034f) { Embolden = true };
        _l3SubFont = new SKFont(SKTypeface.Default, h * 0.023f);
        _tickerFont = new SKFont(SKTypeface.Default, h * 0.028f) { Embolden = true };
        _subFont = new SKFont(SKTypeface.Default, h * 0.032f) { Embolden = true };
        _customFont = new SKFont(SKTypeface.Default, h * 0.03f);

        _logoPaint = new SKPaint();
        _darkPillPaint = new SKPaint { Color = new SKColor(14, 18, 26, 215), IsAntialias = true };
        _redAccentPaint = new SKPaint { Color = new SKColor(216, 0, 0, 240), IsAntialias = true };
        _blueAccentPaint = new SKPaint { Color = new SKColor(0, 120, 212, 255), IsAntialias = true };
        _blueLinePaint = new SKPaint { Color = new SKColor(0, 120, 212, 255), StrokeWidth = 2 };
        _whitePaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        _subBluePaint = new SKPaint { Color = new SKColor(200, 220, 240), IsAntialias = true };
        _tickerBgPaint = new SKPaint { Color = new SKColor(12, 16, 24, 230) };
        _wipeEdgePaint = new SKPaint { Color = new SKColor(0, 150, 255, 220), IsAntialias = true };
        _drawFramePaint = new SKPaint();
    }

    private void DisposeSkiaPaintCacheLocked()
    {
        _cachedSkiaHeight = 0;
        _cachedTickerRaw = null;
        _cachedTickerFormatted = null;
        _cachedTickerCanvasHeight = 0;
        _vectorCacheKey = null;
        _vectorCacheBytes = null;
        _vectorCacheRowMinX = null;
        _vectorCacheRowMaxX = null;
        _vectorCacheMaxY = -1;

        _clockFont?.Dispose(); _clockFont = null;
        _l3TitleFont?.Dispose(); _l3TitleFont = null;
        _l3SubFont?.Dispose(); _l3SubFont = null;
        _tickerFont?.Dispose(); _tickerFont = null;
        _subFont?.Dispose(); _subFont = null;
        _customFont?.Dispose(); _customFont = null;
        _logoPaint?.Dispose(); _logoPaint = null;
        _darkPillPaint?.Dispose(); _darkPillPaint = null;
        _redAccentPaint?.Dispose(); _redAccentPaint = null;
        _blueAccentPaint?.Dispose(); _blueAccentPaint = null;
        _blueLinePaint?.Dispose(); _blueLinePaint = null;
        _whitePaint?.Dispose(); _whitePaint = null;
        _subBluePaint?.Dispose(); _subBluePaint = null;
        _tickerBgPaint?.Dispose(); _tickerBgPaint = null;
        _wipeEdgePaint?.Dispose(); _wipeEdgePaint = null;
        _drawFramePaint?.Dispose(); _drawFramePaint = null;
    }

    private void DrawBroadcastOverlaysLocked(SKCanvas canvas, int canvasW, int canvasH, bool skipLogo = false)
    {
        var now = DateTime.UtcNow;
        var dt = Math.Clamp((now - _lastTickUtc).TotalSeconds, 0.0, 0.25);
        _lastTickUtc = now;

        float w = canvasW;
        float h = canvasH;
        int intH = canvasH;
        EnsureSkiaPaintCacheLocked(intH);

            float safeMarginX = w * 0.03f;
            float safeMarginY = h * 0.04f;

            // 1. Station Logo / Bug (pre-scaled once to target canvas dimensions)
            if (!skipLogo && IsLogoEnabled && _logoImage != null)
            {
                EnsureScaledLogoLocked(intH);
                int targetW = _scaledLogoW;
                int targetH = _scaledLogoH;
                if (targetW > 0 && targetH > 0)
                {
                    float x = LogoCorner is BugCorner.TopLeft or BugCorner.BottomLeft
                        ? safeMarginX
                        : w - safeMarginX - targetW;
                    float y = LogoCorner is BugCorner.TopLeft or BugCorner.TopRight
                        ? safeMarginY
                        : h - safeMarginY - targetH - (IsTickerEnabled ? h * 0.06f : 0f);

                    _logoPaint!.Color = SKColors.White.WithAlpha((byte)Math.Clamp(LogoOpacity * 255.0, 0, 255));
                    canvas.DrawImage(_scaledLogoImage ?? _logoImage, SKRect.Create(x, y, targetW, targetH),
                        new SKSamplingOptions(SKFilterMode.Nearest), _logoPaint);
                }
            }

            // 2. Live Broadcast Clock Pill
            if (IsClockEnabled)
            {
                var wallNow = DateTime.Now;
                long currentSecond = wallNow.Ticks / TimeSpan.TicksPerSecond;
                string fmt = string.IsNullOrWhiteSpace(ClockFormat) ? "HH:mm:ss" : ClockFormat;
                if (currentSecond != _cachedClockSecond || fmt != _cachedClockFormat || h != _cachedClockCanvasHeight)
                {
                    string timeText;
                    try { timeText = wallNow.ToString(fmt); }
                    catch { timeText = wallNow.ToString("HH:mm:ss"); }

                    _cachedClockSecond = currentSecond;
                    _cachedClockFormat = fmt;
                    _cachedClockText = timeText;
                    _cachedClockWidth = _clockFont!.MeasureText(timeText);
                    _cachedClockCanvasHeight = h;
                }

                float padX = h * 0.018f;
                float boxW = _cachedClockWidth + padX * 2f;
                float boxH = h * 0.052f;
                float boxX = LogoEnabledConflictLeft() ? w - safeMarginX - boxW : safeMarginX;
                float boxY = safeMarginY;

                canvas.DrawRoundRect(SKRect.Create(boxX, boxY, boxW, boxH), 6, 6, _darkPillPaint!);
                canvas.DrawRoundRect(SKRect.Create(boxX, boxY, 5, boxH), 3, 3, _redAccentPaint!);
                canvas.DrawText(_cachedClockText, boxX + padX + 2, boxY + boxH * 0.68f, _clockFont!, _whitePaint!);
            }

            // 3. Lower-Third Title + Subtitle Banner
            if (IsLowerThirdEnabled && (!string.IsNullOrWhiteSpace(LowerThirdTitle) || !string.IsNullOrWhiteSpace(LowerThirdSubtitle)))
            {
                float barBottom = IsTickerEnabled ? h - h * 0.068f : h - safeMarginY;
                float cardH = h * 0.11f;
                float cardY = barBottom - cardH - h * 0.015f;
                float cardW = w * 0.48f;

                canvas.DrawRoundRect(SKRect.Create(safeMarginX, cardY, cardW, cardH), 6, 6, _darkPillPaint!);
                canvas.DrawRect(SKRect.Create(safeMarginX, cardY, 8, cardH), _blueAccentPaint!);
                canvas.DrawText(LowerThirdTitle ?? "", safeMarginX + 22, cardY + cardH * 0.45f, _l3TitleFont!, _whitePaint!);
                canvas.DrawText(LowerThirdSubtitle ?? "", safeMarginX + 22, cardY + cardH * 0.82f, _l3SubFont!, _subBluePaint!);
            }

            // 4. Scrolling Ticker Bar at Bottom (cached string + measured width)
            if (IsTickerEnabled && !string.IsNullOrWhiteSpace(TickerText))
            {
                float barH = h * 0.056f;
                float barY = h - barH;

                canvas.DrawRect(SKRect.Create(0, barY, w, barH), _tickerBgPaint!);
                canvas.DrawLine(0, barY, w, barY, _blueLinePaint!);

                if (!string.Equals(_cachedTickerRaw, TickerText, StringComparison.Ordinal) || _cachedTickerCanvasHeight != intH)
                {
                    _cachedTickerRaw = TickerText;
                    _cachedTickerFormatted = TickerText.Trim() + "   •   ";
                    _cachedTickerAdvance = Math.Max(40f, _tickerFont!.MeasureText(_cachedTickerFormatted));
                    _cachedTickerCanvasHeight = intH;
                }

                string full = _cachedTickerFormatted!;
                float singleWidth = _cachedTickerAdvance;
                _tickerX -= (float)(TickerSpeedPixelsPerSec * dt * (w / 1920.0));
                if (_tickerX <= -singleWidth) _tickerX += singleWidth;

                canvas.Save();
                canvas.ClipRect(SKRect.Create(0, barY, w, barH));
                float drawX = _tickerX;
                float baselineY = barY + barH * 0.70f;
                while (drawX < w)
                {
                    canvas.DrawText(full, drawX, baselineY, _tickerFont!, _whitePaint!);
                    drawX += singleWidth;
                }
                canvas.Restore();
            }

            // 5. Burned-In Closed Captions / .SRT Subtitles
            if (IsSubtitlesEnabled && !string.IsNullOrWhiteSpace(ActiveSubtitleText))
            {
                var subLines = ActiveSubtitleText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (subLines.Length > 0)
                {
                    float maxLineW = 0f;
                    foreach (var line in subLines)
                    {
                        float lw = _subFont!.MeasureText(line);
                        if (lw > maxLineW) maxLineW = lw;
                    }

                    float lineH = h * 0.042f;
                    float padX = h * 0.024f;
                    float padY = h * 0.014f;
                    float boxW = Math.Min(w * 0.88f, maxLineW + padX * 2f);
                    float boxH = subLines.Length * lineH + padY * 2f;
                    float bottomAnchor = IsTickerEnabled ? h - h * 0.072f : h - safeMarginY * 1.15f;
                    float boxX = (w - boxW) * 0.5f;
                    float boxY = bottomAnchor - boxH;

                    canvas.DrawRoundRect(SKRect.Create(boxX, boxY, boxW, boxH), 6, 6, _darkPillPaint!);
                    for (int li = 0; li < subLines.Length; li++)
                    {
                        float lw = _subFont!.MeasureText(subLines[li]);
                        float tx = (w - lw) * 0.5f;
                        float ty = boxY + padY + lineH * (li + 0.78f);
                        canvas.DrawText(subLines[li], tx, ty, _subFont, _whitePaint!);
                    }
                }
            }

            // 6. Custom ICGEngine text/shape elements
            foreach (var elem in _customElements.Values)
            {
                if (!elem.IsVisible) continue;
                _whitePaint!.Color = SKColors.White.WithAlpha((byte)Math.Clamp(elem.Opacity * 255, 0, 255));
                canvas.DrawText(elem.Name, (float)elem.X, (float)elem.Y, _customFont!, _whitePaint);
                _whitePaint.Color = SKColors.White;
            }
    }

    private bool LogoEnabledConflictLeft() =>
        IsLogoEnabled && _logoImage != null && LogoCorner == BugCorner.TopLeft;

    public void Dispose()
    {
        lock (_lock)
        {
            _mediaOverlayPlayer?.Dispose();
            _mediaOverlayPlayer = null;
            _mediaOverlaySourceBitmap?.Dispose();
            _mediaOverlaySourceBitmap = null;
            _staticOverlayBytes = null;
            _staticRowMinX = null;
            _staticRowMaxX = null;
            InvalidateScaledLogoLocked();
            _logoImage?.Dispose();
            _logoImage = null;
            DisposeSkiaPaintCacheLocked();
        }
    }
}
