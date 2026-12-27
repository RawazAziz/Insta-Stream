using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using InstaStream.Core.Domain;
using InstaStream.Engine.Services;
using InstaStream.UI.Services;
using DomainKeyGesture = InstaStream.Core.Interfaces.KeyGesture;

namespace InstaStream.UI;

public sealed class HotkeyEditRow
{
    public string Action { get; set; } = string.Empty;
    public DomainKeyGesture Gesture { get; set; } = new(Key.None, ModifierKeys.None);
    public string GestureText => HotkeyService.FormatGesture(Gesture);
}

public partial class SettingsWindow : Window
{
    private readonly ObservableCollection<HotkeyEditRow> _hotkeyRows = new();
    private readonly string _initialThemeKey;
    private readonly double _initialPlaylistFontSize;
    private readonly Func<int>? _clearCacheHandler;
    private readonly Func<(int FileCount, long TotalBytes)>? _cacheStatsProvider;
    private bool _suppressLivePreview = true;

    public string ResultChannelName { get; private set; } = "Insta Stream";
    public string ResultThemeKey { get; private set; } = AppThemeManager.ClassicKey;
    public double ResultPlaylistFontSize { get; private set; } = AppThemeManager.DefaultPlaylistFontSize;
    public DeckLinkVideoMode ResultVideoMode { get; private set; } = DeckLinkVideoMode.HD1080p25;
    public AspectRatioMode ResultAspectRatioMode { get; private set; } = AspectRatioMode.Letterbox;
    public int ResultScreenIndex { get; private set; } = 0;
    public string ResultWatchFolderPath { get; private set; } = string.Empty;
    public bool ResultResumeAfterCrash { get; private set; } = true;
    public bool ResultAutoOptimizeHeavyClips { get; private set; } = true;
    public string ResultStreamingUrl { get; private set; } = string.Empty;
    public string? ResultNewStreamKey { get; private set; }
    public bool ResultWebRemoteEnabled { get; private set; } = true;
    public int ResultWebRemotePort { get; private set; } = 5080;
    public bool ResultOperatorLockEnabled { get; private set; }
    public string? ResultNewOperatorPin { get; private set; }
    public bool ResultClearOperatorPin { get; private set; }
    public IReadOnlyDictionary<string, DomainKeyGesture> ResultHotkeys =>
        _hotkeyRows.ToDictionary(r => r.Action, r => r.Gesture, StringComparer.OrdinalIgnoreCase);

    public SettingsWindow(
        ChannelSettings channelSettings,
        OutputDeviceSettings outputSettings,
        AspectRatioMode aspectRatio,
        bool webRemoteEnabled,
        int webPort,
        string apiKey,
        HotkeyService? hotkeyService = null,
        UserSettings? operatorLock = null,
        double playlistFontSize = AppThemeManager.DefaultPlaylistFontSize,
        string? deckLinkStatus = null,
        bool autoOptimizeHeavyClips = true,
        Func<(int FileCount, long TotalBytes)>? cacheStatsProvider = null,
        Func<int>? clearCacheHandler = null)
    {
        InitializeComponent();
        _cacheStatsProvider = cacheStatsProvider;
        _clearCacheHandler = clearCacheHandler;
        if (!string.IsNullOrWhiteSpace(deckLinkStatus))
        {
            DeckLinkStatusText.Text = $"SDI / DeckLink Hardware: {deckLinkStatus}";
        }
        AutoOptimizeCheck.IsChecked = autoOptimizeHeavyClips;
        UpdateOptimizerCacheLabel();

        _initialThemeKey = AppThemeManager.NormalizeThemeKey(channelSettings.Theme);
        ResultThemeKey = _initialThemeKey;
        _initialPlaylistFontSize = AppThemeManager.NormalizePlaylistFontSize(playlistFontSize);
        ResultPlaylistFontSize = _initialPlaylistFontSize;

        ThemeBox.ItemsSource = AppThemeManager.AvailableThemes;
        ThemeBox.DisplayMemberPath = nameof(AppThemeOption.DisplayName);
        ThemeBox.SelectedValuePath = nameof(AppThemeOption.Key);
        ThemeBox.SelectedValue = _initialThemeKey;

        PlaylistFontSizeSlider.Minimum = AppThemeManager.MinPlaylistFontSize;
        PlaylistFontSizeSlider.Maximum = AppThemeManager.MaxPlaylistFontSize;
        PlaylistFontSizeSlider.Value = _initialPlaylistFontSize;
        UpdatePlaylistFontSizeLabel(_initialPlaylistFontSize);

        _suppressLivePreview = false;

        VideoModeBox.ItemsSource = VideoModeCatalog.All;
        VideoModeBox.DisplayMemberPath = nameof(VideoModeSpec.DisplayName);
        VideoModeBox.SelectedValuePath = nameof(VideoModeSpec.Mode);

        AspectRatioBox.ItemsSource = Enum.GetValues<AspectRatioMode>();

        var monitors = DisplayMonitorService.GetMonitors();
        MonitorsBox.ItemsSource = monitors;
        MonitorsBox.SelectedItem = monitors.FirstOrDefault(m => m.Index == outputSettings.ScreenIndex)
            ?? (monitors.Count > 1 ? monitors[1] : monitors[0]);

        ChannelNameBox.Text = string.IsNullOrWhiteSpace(channelSettings.ChannelName) ? "Insta Stream" : channelSettings.ChannelName;
        VideoModeBox.SelectedValue = channelSettings.VideoMode;
        if (VideoModeBox.SelectedItem == null && VideoModeCatalog.All.Count > 0)
            VideoModeBox.SelectedIndex = 0;
        AspectRatioBox.SelectedItem = aspectRatio;
        WatchFolderBox.Text = channelSettings.MediaRootPath ?? string.Empty;
        ResumeAfterCrashCheck.IsChecked = channelSettings.ResumeAfterCrash;

        StreamingUrlBox.Text = outputSettings.StreamingUrl ?? string.Empty;
        bool hasKey = !string.IsNullOrWhiteSpace(outputSettings.StreamKey);
        StreamKeyStatusText.Text = hasKey
            ? "Encrypted stream key is saved (enter new key above to replace)."
            : "No stream key stored.";

        EnableWebRemoteCheck.IsChecked = webRemoteEnabled;
        WebPortBox.Text = webPort.ToString();
        WebUrlText.Text = $"http://localhost:{webPort}/";
        ApiKeyBox.Text = apiKey;

        LockControlsCheck.IsChecked = operatorLock?.IsActive == true;
        bool hasPin = operatorLock != null && !string.IsNullOrEmpty(operatorLock.PasswordHash);
        OperatorPinStatusText.Text = hasPin
            ? "Operator PIN hash stored (SHA-256 salted)."
            : "No PIN configured yet.";

        var hkSource = hotkeyService ?? new HotkeyService();
        foreach (var (action, gesture) in hkSource.GetRegisteredHotkeys())
        {
            _hotkeyRows.Add(new HotkeyEditRow { Action = action, Gesture = gesture });
        }
        HotkeysListView.ItemsSource = _hotkeyRows;
    }

    private void HotkeysListView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HotkeysListView.SelectedItem is not HotkeyEditRow row) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin or Key.Tab)
            return;

        row.Gesture = new DomainKeyGesture(key, Keyboard.Modifiers);
        HotkeysListView.Items.Refresh();
        e.Handled = true;
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        var defaults = new HotkeyService();
        defaults.ResetDefaults();
        _hotkeyRows.Clear();
        foreach (var (action, gesture) in defaults.GetRegisteredHotkeys())
        {
            _hotkeyRows.Add(new HotkeyEditRow { Action = action, Gesture = gesture });
        }
        HotkeysListView.Items.Refresh();
    }

    private void ClearOperatorPin_Click(object sender, RoutedEventArgs e)
    {
        ResultClearOperatorPin = true;
        OperatorPinBox.Password = string.Empty;
        OperatorPinStatusText.Text = "PIN will be cleared on Save.";
    }

    private void OperatorPinBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(OperatorPinBox.Password))
        {
            ResultClearOperatorPin = false;
            OperatorPinStatusText.Text = "New PIN will be saved on Apply.";
        }
    }

    private void CopyApiKey_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(ApiKeyBox.Text))
        {
            Clipboard.SetText(ApiKeyBox.Text);
            MessageBox.Show(this, "API key copied to clipboard.", "Web Remote API", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void ClearOptimizerCache_Click(object sender, RoutedEventArgs e)
    {
        int removed = _clearCacheHandler?.Invoke() ?? 0;
        UpdateOptimizerCacheLabel();
        MessageBox.Show(this, $"Removed {removed} unused cached video file(s).", "Broadcast Cache", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void UpdateOptimizerCacheLabel()
    {
        if (OptimizerCacheStatusText == null) return;
        var (count, bytes) = _cacheStatsProvider?.Invoke() ?? (0, 0);
        if (count == 0)
        {
            OptimizerCacheStatusText.Text = "Cache: Empty";
        }
        else
        {
            double mb = bytes / (1024.0 * 1024.0);
            OptimizerCacheStatusText.Text = $"Cache: {count} file(s), {mb:F0} MB (unused files can be cleared)";
        }
    }

    private void BrowseWatchFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select Broadcast Media Watch Folder"
        };
        if (System.IO.Directory.Exists(WatchFolderBox.Text))
            dlg.InitialDirectory = WatchFolderBox.Text;
        if (dlg.ShowDialog(this) == true)
            WatchFolderBox.Text = dlg.FolderName;
    }

    private void NdiLink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            InstaStream.Core.Domain.AppLog.Warn("SettingsWindow", "Failed opening NDI website link.", ex);
        }
        e.Handled = true;
    }

    private void ThemeBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_suppressLivePreview) return;
        if (ThemeBox.SelectedValue is string key)
        {
            AppThemeManager.ApplyTheme(key);
        }
    }

    private void PlaylistFontSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double size = AppThemeManager.NormalizePlaylistFontSize(e.NewValue);
        UpdatePlaylistFontSizeLabel(size);
        if (_suppressLivePreview) return;
        AppThemeManager.ApplyPlaylistFontSize(size);
    }

    private void ResetPlaylistFontSize_Click(object sender, RoutedEventArgs e)
    {
        PlaylistFontSizeSlider.Value = AppThemeManager.DefaultPlaylistFontSize;
    }

    private void UpdatePlaylistFontSizeLabel(double size)
    {
        if (PlaylistFontSizeValueText == null) return;
        PlaylistFontSizeValueText.Text = Math.Abs(size - AppThemeManager.DefaultPlaylistFontSize) < 0.01
            ? $"{size:0.#} pt (Default)"
            : $"{size:0.#} pt";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ResultChannelName = string.IsNullOrWhiteSpace(ChannelNameBox.Text) ? "Insta Stream" : ChannelNameBox.Text.Trim();
        ResultThemeKey = ThemeBox.SelectedValue is string tk ? AppThemeManager.NormalizeThemeKey(tk) : _initialThemeKey;
        ResultPlaylistFontSize = AppThemeManager.NormalizePlaylistFontSize(PlaylistFontSizeSlider.Value);
        ResultVideoMode = VideoModeBox.SelectedValue is DeckLinkVideoMode vm ? vm : DeckLinkVideoMode.HD1080p25;
        ResultAspectRatioMode = AspectRatioBox.SelectedItem is AspectRatioMode am ? am : AspectRatioMode.Letterbox;
        ResultScreenIndex = MonitorsBox.SelectedItem is DisplayMonitorInfo mon ? mon.Index : 0;
        ResultWatchFolderPath = WatchFolderBox.Text.Trim();
        ResultResumeAfterCrash = ResumeAfterCrashCheck.IsChecked == true;
        ResultAutoOptimizeHeavyClips = AutoOptimizeCheck.IsChecked == true;
        ResultStreamingUrl = StreamingUrlBox.Text.Trim();
        ResultNewStreamKey = string.IsNullOrEmpty(StreamKeyBox.Password) ? null : StreamKeyBox.Password;
        ResultWebRemoteEnabled = EnableWebRemoteCheck.IsChecked == true;
        if (!int.TryParse(WebPortBox.Text.Trim(), out int port) || port < 1024 || port > 65535)
        {
            if (ResultWebRemoteEnabled)
            {
                MessageBox.Show(this, "Web Remote HTTP Port must be between 1024 and 65535.", "Invalid Port", MessageBoxButton.OK, MessageBoxImage.Warning);
                WebPortBox.Focus();
                return;
            }
            port = 5080;
        }
        ResultWebRemotePort = port;
        ResultOperatorLockEnabled = LockControlsCheck.IsChecked == true;
        ResultNewOperatorPin = string.IsNullOrEmpty(OperatorPinBox.Password) ? null : OperatorPinBox.Password;

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        AppThemeManager.ApplyTheme(_initialThemeKey);
        AppThemeManager.ApplyPlaylistFontSize(_initialPlaylistFontSize);
        DialogResult = false;
        Close();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (DialogResult != true)
        {
            AppThemeManager.ApplyTheme(_initialThemeKey);
            AppThemeManager.ApplyPlaylistFontSize(_initialPlaylistFontSize);
        }
        base.OnClosing(e);
    }
}
