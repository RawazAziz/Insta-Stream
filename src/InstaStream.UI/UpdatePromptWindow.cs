using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using InstaStream.Core.Domain;
using InstaStream.UI.Services;
using InstaStream.UI.ViewModels;

namespace InstaStream.UI;

public sealed class UpdatePromptWindow : Window
{
    private readonly AppUpdateService _updateService;
    private readonly AppUpdateInfo _updateInfo;
    private readonly MainWindowViewModel? _viewModel;
    private readonly Button _actionBtn;
    private readonly Button _laterBtn;
    private readonly ProgressBar _progressBar;
    private readonly TextBlock _statusText;

    private CancellationTokenSource? _downloadCts;
    private string? _downloadedInstallerPath;
    private bool _isDownloading;

    public UpdatePromptWindow(
        AppUpdateService updateService,
        AppUpdateInfo updateInfo,
        MainWindowViewModel? viewModel = null)
    {
        _updateService = updateService;
        _updateInfo = updateInfo;
        _viewModel = viewModel;

        Title = $"Update Available - Insta Stream v{AppUpdateService.GetInstalledDisplayVersion(updateInfo.LatestVersion)}";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        SetResourceReference(BackgroundProperty, "StudioCanvasBrush");
        SetResourceReference(ForegroundProperty, "StudioTextPrimaryBrush");

        try
        {
            var iconUri = new Uri("pack://application:,,,/InstaStream.UI;component/Assets/instastream.ico", UriKind.Absolute);
            Icon = System.Windows.Media.Imaging.BitmapFrame.Create(iconUri);
        }
        catch { }

        var layout = new StackPanel { Margin = new Thickness(18) };

        var titleText = new TextBlock
        {
            Text = "Update Available",
            FontSize = 17,
            FontWeight = FontWeights.Bold
        };
        titleText.SetResourceReference(ForegroundProperty, "StudioTextPrimaryBrush");
        layout.Children.Add(titleText);

        var versionText = new TextBlock
        {
            Text = $"{_updateInfo.ReleaseName}  (Installed: v{AppUpdateService.GetInstalledDisplayVersion(_updateInfo.CurrentVersion)}  ->  Latest: v{AppUpdateService.GetInstalledDisplayVersion(_updateInfo.LatestVersion)})",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 10),
            TextWrapping = TextWrapping.Wrap
        };
        versionText.SetResourceReference(ForegroundProperty, "StudioAccentHoverBrush");
        layout.Children.Add(versionText);

        var notesBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(_updateInfo.ReleaseNotes)
                ? "A newer release of Insta Stream is available on GitHub."
                : _updateInfo.ReleaseNotes.Trim(),
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 200,
            MinHeight = 90,
            Padding = new Thickness(10, 8, 10, 8),
            FontSize = 11.5,
            BorderThickness = new Thickness(1)
        };
        notesBox.SetResourceReference(BackgroundProperty, "StudioCardBrush");
        notesBox.SetResourceReference(BorderBrushProperty, "StudioBorderBrush");
        notesBox.SetResourceReference(ForegroundProperty, "StudioTextPrimaryBrush");
        layout.Children.Add(notesBox);

        string sizeLabel = _updateInfo.AssetSizeBytes > 0
            ? $" ({_updateInfo.AssetSizeBytes / (1024.0 * 1024.0):F1} MB)"
            : string.Empty;
        string initialStatus = !string.IsNullOrWhiteSpace(_updateInfo.DownloadUrl)
            ? $"Installer ready: {_updateInfo.AssetName}{sizeLabel}"
            : "No direct .exe asset attached; open the GitHub release page to download.";

        _statusText = new TextBlock
        {
            Text = initialStatus,
            FontSize = 11.5,
            Margin = new Thickness(0, 10, 0, 4),
            TextWrapping = TextWrapping.Wrap
        };
        _statusText.SetResourceReference(ForegroundProperty, "StudioTextMutedBrush");
        layout.Children.Add(_statusText);

        _progressBar = new ProgressBar
        {
            Height = 8,
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 2, 0, 8)
        };
        layout.Children.Add(_progressBar);

        var footerGrid = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var openReleaseBtn = new Button
        {
            Content = "View Release Notes",
            Padding = new Thickness(10, 5, 10, 5)
        };
        openReleaseBtn.Style = TryFindResource("StudioButton") as Style;
        openReleaseBtn.Click += (_, _) => OpenReleasePage();
        Grid.SetColumn(openReleaseBtn, 0);
        footerGrid.Children.Add(openReleaseBtn);

        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal };
        _laterBtn = new Button
        {
            Content = "Later",
            IsCancel = true,
            MinWidth = 86,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 8, 0)
        };
        _laterBtn.Style = TryFindResource("StudioButton") as Style;
        _laterBtn.Click += (_, _) =>
        {
            if (_isDownloading)
            {
                _downloadCts?.Cancel();
            }
            else
            {
                Close();
            }
        };

        _actionBtn = new Button
        {
            Content = string.IsNullOrWhiteSpace(_updateInfo.DownloadUrl) ? "Open Release Page" : "Download & Install",
            IsDefault = true,
            MinWidth = 148,
            Padding = new Thickness(14, 5, 14, 5)
        };
        _actionBtn.Style = TryFindResource("StudioPrimaryButton") as Style;
        _actionBtn.Click += async (_, _) => await HandleActionClickAsync();

        rightButtons.Children.Add(_laterBtn);
        rightButtons.Children.Add(_actionBtn);
        Grid.SetColumn(rightButtons, 2);
        footerGrid.Children.Add(rightButtons);

        layout.Children.Add(footerGrid);
        Content = layout;

        Closing += (_, _) => _downloadCts?.Cancel();
    }

    private async Task HandleActionClickAsync()
    {
        if (string.IsNullOrWhiteSpace(_updateInfo.DownloadUrl))
        {
            OpenReleasePage();
            return;
        }

        if (!string.IsNullOrWhiteSpace(_downloadedInstallerPath))
        {
            await LaunchDownloadedInstallerAndExitAsync(_downloadedInstallerPath);
            return;
        }

        if (_isDownloading) return;

        _isDownloading = true;
        _actionBtn.IsEnabled = false;
        _actionBtn.Content = "Downloading...";
        _laterBtn.Content = "Cancel";
        _laterBtn.IsCancel = false;
        _progressBar.Visibility = Visibility.Visible;
        _progressBar.Value = 0;

        _downloadCts = new CancellationTokenSource();
        var progress = new Progress<AppUpdateDownloadProgress>(p =>
        {
            if (p.Fraction.HasValue)
            {
                _progressBar.IsIndeterminate = false;
                _progressBar.Value = p.Fraction.Value * 100.0;
                double gotMb = p.BytesReceived / (1024.0 * 1024.0);
                double totalMb = (p.TotalBytes ?? 0) / (1024.0 * 1024.0);
                _statusText.Text = $"Downloading {_updateInfo.AssetName}... {gotMb:F1} / {totalMb:F1} MB ({p.Fraction.Value * 100.0:F0}%)";
            }
            else
            {
                _progressBar.IsIndeterminate = true;
                _statusText.Text = $"Downloading {_updateInfo.AssetName}... {p.BytesReceived / (1024.0 * 1024.0):F1} MB";
            }
        });

        try
        {
            string installerPath = await _updateService.DownloadInstallerAsync(_updateInfo, progress, _downloadCts.Token);
            _downloadedInstallerPath = installerPath;
            _progressBar.IsIndeterminate = false;
            _progressBar.Value = 100;
            _statusText.Text = "Download complete. Launching installer...";
            await LaunchDownloadedInstallerAndExitAsync(installerPath);
        }
        catch (OperationCanceledException)
        {
            _progressBar.Visibility = Visibility.Collapsed;
            _statusText.Text = "Download cancelled.";
            ResetActionButton("Download & Install");
        }
        catch (Exception ex)
        {
            _progressBar.Visibility = Visibility.Collapsed;
            _statusText.Text = $"Update download failed: {ex.Message}";
            ResetActionButton("Retry Download");
        }
        finally
        {
            _isDownloading = false;
            _downloadCts?.Dispose();
            _downloadCts = null;
        }
    }

    private async Task LaunchDownloadedInstallerAndExitAsync(string installerPath)
    {
        if (_viewModel?.PlaybackState == PlaybackState.Playing)
        {
            var confirm = MessageBox.Show(
                this,
                "Playout is currently ON AIR.\n\nStop playback and close Insta Stream to run the installer now?",
                "Confirm Update Install",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
            {
                _statusText.Text = "Installer downloaded and ready. Click 'Launch Installer Now' when off air.";
                ResetActionButton("Launch Installer Now");
                return;
            }

            try { await _viewModel.StopAsync(); } catch { }
        }

        try
        {
            AppUpdateService.LaunchInstaller(installerPath);
            Application.Current?.Shutdown();
        }
        catch (Exception ex)
        {
            _statusText.Text = $"Could not launch installer: {ex.Message}";
            ResetActionButton("Launch Installer Now");
        }
    }

    private void ResetActionButton(string label)
    {
        _actionBtn.IsEnabled = true;
        _actionBtn.Content = label;
        _laterBtn.Content = "Later";
        _laterBtn.IsCancel = true;
    }

    private void OpenReleasePage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_updateInfo.ReleasePageUrl) { UseShellExecute = true });
        }
        catch { }
    }
}
