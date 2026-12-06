using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using InstaStream.Engine.Playback;
using InstaStream.UI.ViewModels;

namespace InstaStream.UI;

public sealed class TrimThumbnailSlot : INotifyPropertyChanged
{
    private BitmapSource? _thumbnail;

    public TrimThumbnailSlot(double timestampSeconds, string label)
    {
        TimestampSeconds = timestampSeconds;
        Label = label;
        Tooltip = $"Jump to {label}";
    }

    public double TimestampSeconds { get; }
    public string Label { get; }
    public string Tooltip { get; }

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class ClipTrimWindow : Window
{
    private const int ThumbnailStripCount = 8;

    private readonly PlaylistItemViewModel _itemVm;
    private readonly IMediaDecoderFactory _decoderFactory;
    private readonly bool _isLiveSource;
    private readonly ObservableCollection<TrimThumbnailSlot> _thumbnailSlots = new();

    private IMediaDecoder? _decoder;
    private WriteableBitmap? _previewBitmap;
    private readonly SemaphoreSlim _seekGate = new(1, 1);
    private CancellationTokenSource? _seekCts;
    private CancellationTokenSource? _thumbCts;
    private volatile bool _closed;
    private bool _suppressSliderEvent;
    private double _frameRate = 25.0;
    private TimeSpan _sourceDuration;
    private TimeSpan _inPoint;
    private TimeSpan _outPoint;
    private bool _hasValidOutPoint;

    public ClipTrimResult? Result { get; private set; }

    public ClipTrimWindow(PlaylistItemViewModel itemVm, IMediaDecoderFactory decoderFactory)
    {
        InitializeComponent();
        _itemVm = itemVm;
        _decoderFactory = decoderFactory;
        _isLiveSource = MainWindowViewModel.IsLiveOrStreamUri(itemVm.MediaItem.FilePath);

        _sourceDuration = itemVm.MediaItem.Duration;
        _frameRate = itemVm.MediaItem.FrameRate > 1.0 ? itemVm.MediaItem.FrameRate : 25.0;
        _inPoint = itemVm.MediaItem.InPoint > TimeSpan.Zero ? itemVm.MediaItem.InPoint : TimeSpan.Zero;
        _hasValidOutPoint = itemVm.MediaItem.HasValidOutPoint && itemVm.MediaItem.OutPoint > _inPoint;
        _outPoint = _hasValidOutPoint ? itemVm.MediaItem.OutPoint : TimeSpan.Zero;

        ClipTitleText.Text = $"TRIM CLIP: {itemVm.MediaItem.Name}";
        ClipPathText.Text = itemVm.MediaItem.FilePath;
        RefreshTrimBadges();

        Loaded += ClipTrimWindow_Loaded;
        Closed += ClipTrimWindow_Closed;
        RangeTrackGrid.SizeChanged += (_, _) => UpdateActiveRangeVisual();
    }

    private async void ClipTrimWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isLiveSource)
        {
            ScrubSlider.IsEnabled = false;
            NoVideoOverlay.Visibility = Visibility.Visible;
            NoVideoMessageText.Text = "Live NDI / Camera / Stream source detected.\nSet an Out Point duration below if you want timed auto-advance.";
            return;
        }

        try
        {
            NoVideoOverlay.Visibility = Visibility.Visible;
            NoVideoMessageText.Text = "Loading video preview frame...";

            _decoder = _decoderFactory.CreateDecoder(_itemVm.MediaItem.FilePath);
            var meta = await _decoder.ReadMetadataAsync(_itemVm.MediaItem.FilePath);
            if (!await _decoder.OpenAsync(_itemVm.MediaItem.FilePath))
            {
                NoVideoMessageText.Text = "Could not open video decoder for scrubbing.\nYou can still edit In / Out timecodes below.";
                ScrubSlider.IsEnabled = false;
                return;
            }

            if (meta.Duration > TimeSpan.Zero) _sourceDuration = meta.Duration;
            if (meta.FrameRate > 1.0) _frameRate = meta.FrameRate;
            ResolutionFpsText.Text = meta.Width > 0 && meta.Height > 0
                ? $"{meta.Width}x{meta.Height} @ {_frameRate:0.##} fps"
                : $"{_frameRate:0.##} fps";

            if (_inPoint >= _sourceDuration && _sourceDuration > TimeSpan.Zero)
                _inPoint = TimeSpan.Zero;
            if (_hasValidOutPoint && (_outPoint <= _inPoint || (_sourceDuration > TimeSpan.Zero && _outPoint > _sourceDuration)))
            {
                _outPoint = _sourceDuration;
                _hasValidOutPoint = false;
            }

            _suppressSliderEvent = true;
            ScrubSlider.Maximum = Math.Max(0.1, _sourceDuration.TotalSeconds);
            ScrubSlider.Value = Math.Clamp(_inPoint.TotalSeconds, 0.0, ScrubSlider.Maximum);
            ScrubSlider.IsEnabled = _sourceDuration > TimeSpan.Zero && _decoder.HasVideo;
            _suppressSliderEvent = false;

            TotalTimeText.Text = FormatTimecode(_sourceDuration);
            NoVideoOverlay.Visibility = _decoder.HasVideo ? Visibility.Collapsed : Visibility.Visible;
            if (!_decoder.HasVideo)
            {
                NoVideoMessageText.Text = "Audio-only or static source (no video scrub frames).\nYou can enter In / Out timecodes manually below.";
            }

            RefreshTrimBadges();
            if (_decoder.HasVideo)
            {
                await DecodeFrameAtAsync(_inPoint);
                if (_sourceDuration > TimeSpan.FromMilliseconds(500))
                {
                    StartThumbnailStripLoad();
                }
            }
        }
        catch (Exception ex)
        {
            NoVideoOverlay.Visibility = Visibility.Visible;
            NoVideoMessageText.Text = $"Preview unavailable: {ex.Message}";
            ScrubSlider.IsEnabled = false;
        }
    }

    private void ClipTrimWindow_Closed(object? sender, EventArgs e)
    {
        _closed = true;
        _seekCts?.Cancel();
        _seekCts?.Dispose();
        _seekCts = null;
        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _thumbCts = null;

        _ = Task.Run(async () =>
        {
            await _seekGate.WaitAsync().ConfigureAwait(false);
            try
            {
                _decoder?.Dispose();
                _decoder = null;
            }
            finally
            {
                _seekGate.Release();
            }
        });
    }

    private void ScrubSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvent || _closed) return;
        var pos = TimeSpan.FromSeconds(Math.Clamp(e.NewValue, 0.0, ScrubSlider.Maximum));
        PlayheadTimeText.Text = FormatTimecode(pos);

        _seekCts?.Cancel();
        _seekCts?.Dispose();
        _seekCts = new CancellationTokenSource();
        var token = _seekCts.Token;
        _ = DebouncedDecodeAsync(pos, token);
    }

    private async Task DebouncedDecodeAsync(TimeSpan pos, CancellationToken token)
    {
        try
        {
            await Task.Delay(25, token);
            if (!token.IsCancellationRequested && !_closed)
            {
                await DecodeFrameAtAsync(pos);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            InstaStream.Core.Domain.AppLog.Warn("ClipTrimWindow", "Debounced preview decode failed.", ex);
        }
    }

    private async Task DecodeFrameAtAsync(TimeSpan pos)
    {
        if (_closed || _decoder == null || !_decoder.HasVideo) return;
        await _seekGate.WaitAsync();
        try
        {
            if (_closed || _decoder == null) return;
            await _decoder.SeekAsync(pos);
            using var frame = await _decoder.ReadNextFrameAsync();
            if (!_closed && frame != null && frame.Data != IntPtr.Zero && frame.Width > 0 && frame.Height > 0 && frame.Stride > 0)
            {
                if (_previewBitmap == null ||
                    _previewBitmap.PixelWidth != frame.Width ||
                    _previewBitmap.PixelHeight != frame.Height)
                {
                    _previewBitmap = new WriteableBitmap(
                        frame.Width,
                        frame.Height,
                        96,
                        96,
                        PixelFormats.Bgra32,
                        null);
                    PreviewImage.Source = _previewBitmap;
                }

                _previewBitmap.WritePixels(
                    new Int32Rect(0, 0, frame.Width, frame.Height),
                    frame.Data,
                    frame.Stride * frame.Height,
                    frame.Stride);
            }
            if (!_closed)
            {
                PlayheadTimeText.Text = FormatTimecode(pos);
            }
        }
        catch (Exception ex)
        {
            InstaStream.Core.Domain.AppLog.Warn("ClipTrimWindow", "Frame preview decode failed.", ex);
        }
        finally
        {
            _seekGate.Release();
        }
    }

    private async Task StepPlayheadByAsync(TimeSpan delta)
    {
        var current = TimeSpan.FromSeconds(ScrubSlider.Value);
        var max = TimeSpan.FromSeconds(Math.Max(0.1, ScrubSlider.Maximum));
        var target = current + delta;
        if (target < TimeSpan.Zero) target = TimeSpan.Zero;
        if (target > max) target = max;

        _suppressSliderEvent = true;
        ScrubSlider.Value = target.TotalSeconds;
        PlayheadTimeText.Text = FormatTimecode(target);
        _suppressSliderEvent = false;
        await DecodeFrameAtAsync(target);
    }

    private async void StepMinus5s_Click(object sender, RoutedEventArgs e) => await StepPlayheadByAsync(TimeSpan.FromSeconds(-5));
    private async void StepMinus1s_Click(object sender, RoutedEventArgs e) => await StepPlayheadByAsync(TimeSpan.FromSeconds(-1));
    private async void StepMinus1f_Click(object sender, RoutedEventArgs e) => await StepPlayheadByAsync(TimeSpan.FromSeconds(-1.0 / Math.Max(1.0, _frameRate)));
    private async void StepPlus1f_Click(object sender, RoutedEventArgs e) => await StepPlayheadByAsync(TimeSpan.FromSeconds(1.0 / Math.Max(1.0, _frameRate)));
    private async void StepPlus1s_Click(object sender, RoutedEventArgs e) => await StepPlayheadByAsync(TimeSpan.FromSeconds(1));
    private async void StepPlus5s_Click(object sender, RoutedEventArgs e) => await StepPlayheadByAsync(TimeSpan.FromSeconds(5));

    private void SetIn_Click(object sender, RoutedEventArgs e)
    {
        var pos = TimeSpan.FromSeconds(ScrubSlider.Value);
        if (_hasValidOutPoint && pos >= _outPoint)
        {
            ValidationHintText.Text = "In Point adjusted; cleared Out Point because In >= old Out.";
            _hasValidOutPoint = false;
            _outPoint = TimeSpan.Zero;
        }
        _inPoint = pos;
        RefreshTrimBadges();
    }

    private void SetOut_Click(object sender, RoutedEventArgs e)
    {
        var pos = TimeSpan.FromSeconds(ScrubSlider.Value);
        if (pos <= _inPoint)
        {
            ValidationHintText.Text = "Out Point must be strictly greater than In Point.";
            return;
        }
        _outPoint = pos;
        _hasValidOutPoint = _sourceDuration <= TimeSpan.Zero || pos < _sourceDuration - TimeSpan.FromMilliseconds(20);
        RefreshTrimBadges();
    }

    private async void GoToIn_Click(object sender, RoutedEventArgs e) => await JumpToAsync(_inPoint);

    private async void GoToOut_Click(object sender, RoutedEventArgs e)
    {
        var target = _hasValidOutPoint ? _outPoint : _sourceDuration;
        if (target > TimeSpan.Zero) await JumpToAsync(target);
    }

    private async Task JumpToAsync(TimeSpan target)
    {
        _suppressSliderEvent = true;
        ScrubSlider.Value = Math.Clamp(target.TotalSeconds, 0.0, ScrubSlider.Maximum);
        PlayheadTimeText.Text = FormatTimecode(target);
        _suppressSliderEvent = false;
        await DecodeFrameAtAsync(target);
    }

    private void ResetFull_Click(object sender, RoutedEventArgs e)
    {
        _inPoint = TimeSpan.Zero;
        _outPoint = TimeSpan.Zero;
        _hasValidOutPoint = false;
        ValidationHintText.Text = "Reset to full source clip.";
        RefreshTrimBadges();
    }

    private async void TimecodeBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (!TryReadTimecodeBoxes(out var err))
        {
            ValidationHintText.Text = err;
            return;
        }

        ValidationHintText.Text = "Timecode updated.";
        RefreshTrimBadges();
        var target = ReferenceEquals(sender, OutPointBox)
            ? (_hasValidOutPoint ? _outPoint : _sourceDuration)
            : _inPoint;
        if (target >= TimeSpan.Zero)
        {
            await JumpToAsync(target);
        }
    }

    private void TimecodeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (TryReadTimecodeBoxes(out var err))
        {
            ValidationHintText.Text = "Timecode updated.";
            RefreshTrimBadges();
        }
        else if (!string.IsNullOrEmpty(err))
        {
            ValidationHintText.Text = err;
        }
    }

    private async void ThumbnailSlot_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || sender is not Button btn || btn.Tag is not double seconds) return;
        await JumpToAsync(TimeSpan.FromSeconds(seconds));
    }

    private void StartThumbnailStripLoad()
    {
        if (_closed || _sourceDuration <= TimeSpan.Zero) return;

        _thumbnailSlots.Clear();
        for (int i = 0; i < ThumbnailStripCount; i++)
        {
            double frac = (i + 0.5) / ThumbnailStripCount;
            var ts = TimeSpan.FromSeconds(_sourceDuration.TotalSeconds * frac);
            _thumbnailSlots.Add(new TrimThumbnailSlot(ts.TotalSeconds, FormatWholeHours(ts)));
        }

        ThumbnailStripItems.ItemsSource = _thumbnailSlots;
        ThumbnailProgressBar.Minimum = 0;
        ThumbnailProgressBar.Maximum = ThumbnailStripCount;
        ThumbnailProgressBar.Value = 0;
        ThumbnailProgressBar.Visibility = Visibility.Visible;
        ThumbnailStripHost.Visibility = Visibility.Visible;

        _thumbCts?.Cancel();
        _thumbCts?.Dispose();
        _thumbCts = new CancellationTokenSource();
        var token = _thumbCts.Token;
        string filePath = _itemVm.MediaItem.FilePath;
        var timestamps = new TimeSpan[ThumbnailStripCount];
        for (int i = 0; i < ThumbnailStripCount; i++)
        {
            timestamps[i] = TimeSpan.FromSeconds(_thumbnailSlots[i].TimestampSeconds);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var thumbDecoder = _decoderFactory.CreateDecoder(filePath);
                if (!await thumbDecoder.OpenAsync(filePath, token).ConfigureAwait(false) || !thumbDecoder.HasVideo)
                    return;

                for (int i = 0; i < timestamps.Length && !token.IsCancellationRequested && !_closed; i++)
                {
                    await thumbDecoder.SeekAsync(timestamps[i], token).ConfigureAwait(false);
                    using var frame = await thumbDecoder.ReadNextFrameAsync(token).ConfigureAwait(false);
                    BitmapSource? thumb = CreateScaledFrozenThumbnail(frame);
                    int slotIndex = i;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_closed || token.IsCancellationRequested) return;
                        if (thumb != null && slotIndex < _thumbnailSlots.Count)
                        {
                            _thumbnailSlots[slotIndex].Thumbnail = thumb;
                        }
                        ThumbnailProgressBar.Value = slotIndex + 1;
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLog.Warn("ClipTrimWindow", "Thumbnail strip generation failed.", ex);
            }
            finally
            {
                try
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!_closed)
                        {
                            ThumbnailProgressBar.Visibility = Visibility.Collapsed;
                        }
                    });
                }
                catch { }
            }
        }, token);
    }

    private static BitmapSource? CreateScaledFrozenThumbnail(IFrame? frame)
    {
        var full = frame != null ? MainWindowViewModel.CreateFrozenBitmapFromFrame(frame) : null;
        if (full == null) return null;
        if (full.PixelWidth <= 160) return full;

        double scale = 160.0 / full.PixelWidth;
        var scaled = new TransformedBitmap(full, new ScaleTransform(scale, scale));
        scaled.Freeze();
        return scaled;
    }

    private bool TryReadTimecodeBoxes(out string error)
    {
        error = string.Empty;
        if (!TryParseTimecode(InPointBox.Text, out var parsedIn))
        {
            error = "Invalid In Point format (use HH:MM:SS or MM:SS).";
            return false;
        }
        if (parsedIn < TimeSpan.Zero) parsedIn = TimeSpan.Zero;
        if (_sourceDuration > TimeSpan.Zero && parsedIn >= _sourceDuration)
        {
            error = "In Point must be less than source duration.";
            return false;
        }

        var outRaw = OutPointBox.Text.Trim();
        if (string.IsNullOrEmpty(outRaw) || outRaw.Equals("END", StringComparison.OrdinalIgnoreCase))
        {
            _inPoint = parsedIn;
            _outPoint = TimeSpan.Zero;
            _hasValidOutPoint = false;
            return true;
        }

        if (!TryParseTimecode(outRaw, out var parsedOut))
        {
            error = "Invalid Out Point format (use HH:MM:SS, MM:SS, or END).";
            return false;
        }
        if (parsedOut <= parsedIn)
        {
            error = "Out Point must be greater than In Point.";
            return false;
        }
        if (_sourceDuration > TimeSpan.Zero && parsedOut > _sourceDuration)
        {
            parsedOut = _sourceDuration;
        }

        _inPoint = parsedIn;
        _hasValidOutPoint = _sourceDuration <= TimeSpan.Zero || parsedOut < _sourceDuration - TimeSpan.FromMilliseconds(20);
        _outPoint = _hasValidOutPoint ? parsedOut : TimeSpan.Zero;
        return true;
    }

    private void RefreshTrimBadges()
    {
        InPointBox.Text = FormatTimecode(_inPoint);
        OutPointBox.Text = _hasValidOutPoint ? FormatTimecode(_outPoint) : (_sourceDuration > TimeSpan.Zero ? FormatTimecode(_sourceDuration) : "");

        var effectiveEnd = _hasValidOutPoint ? _outPoint : _sourceDuration;
        var airDur = effectiveEnd > _inPoint ? effectiveEnd - _inPoint : TimeSpan.Zero;

        SourceDurationBadge.Text = _sourceDuration > TimeSpan.Zero ? $"SOURCE: {FormatWholeHours(_sourceDuration)}" : "SOURCE: LIVE";
        TrimmedDurationBadge.Text = airDur > TimeSpan.Zero
            ? $"AIR DUR: {FormatWholeHours(airDur)}"
            : (_isLiveSource && !_hasValidOutPoint ? "AIR DUR: LIVE" : "AIR DUR: 00:00:00");

        UpdateActiveRangeVisual();
    }

    private void UpdateActiveRangeVisual()
    {
        double trackWidth = RangeTrackGrid.ActualWidth;
        if (trackWidth <= 2 || _sourceDuration <= TimeSpan.Zero)
        {
            ActiveRangeHighlight.Margin = new Thickness(0);
            ActiveRangeHighlight.Width = trackWidth > 0 ? trackWidth : 0;
            return;
        }

        double total = _sourceDuration.TotalSeconds;
        double startFrac = Math.Clamp(_inPoint.TotalSeconds / total, 0.0, 1.0);
        double endFrac = _hasValidOutPoint ? Math.Clamp(_outPoint.TotalSeconds / total, startFrac, 1.0) : 1.0;
        double left = startFrac * trackWidth;
        double width = Math.Max(2.0, (endFrac - startFrac) * trackWidth);
        ActiveRangeHighlight.Margin = new Thickness(left, 0, 0, 0);
        ActiveRangeHighlight.Width = width;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (!TryReadTimecodeBoxes(out var error))
        {
            ValidationHintText.Text = error;
            return;
        }
        Result = new ClipTrimResult(_inPoint, _outPoint, _hasValidOutPoint);
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private static string FormatWholeHours(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private static string FormatTimecode(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 10:00}";
    }

    private static bool TryParseTimecode(string text, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        var s = (text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(s)) return true;

        if (TimeSpan.TryParseExact(s, new[] { @"hh\:mm\:ss\.ff", @"hh\:mm\:ss\.fff", @"hh\:mm\:ss", @"h\:mm\:ss" }, CultureInfo.InvariantCulture, out result))
            return true;

        var parts = s.Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], out int mins) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double secs))
        {
            result = TimeSpan.FromMinutes(mins) + TimeSpan.FromSeconds(secs);
            return true;
        }

        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double rawSecs) && rawSecs >= 0)
        {
            result = TimeSpan.FromSeconds(rawSecs);
            return true;
        }

        return TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out result);
    }
}
