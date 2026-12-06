using System;
using System.Threading.Tasks;
using System.Windows;
using InstaStream.Core.Domain;
using InstaStream.Engine.Output;
using InstaStream.Engine.Playback;
using InstaStream.UI.ViewModels;

namespace InstaStream.UI;

public partial class AddLiveInputWindow : Window
{
    public LiveSourceSelection? Result { get; private set; }

    public AddLiveInputWindow()
    {
        InitializeComponent();
        LoadCameras();
        var ffPath = FfmpegStreamDecoder.ResolveFfmpegPath();
        FfmpegStreamStatusText.Text = ffPath != null
            ? $"FFmpeg Stream Decoder Ready: {ffPath}"
            : "Note: ffmpeg.exe not detected; http/https/rtsp fall back to Media Foundation, while rtmp/srt require ffmpeg.exe.";
    }

    private void LoadCameras()
    {
        var devices = CameraCaptureDecoder.EnumerateVideoCaptureDevices();
        CamerasList.ItemsSource = devices;
        if (devices.Count > 0) CamerasList.SelectedIndex = 0;
    }

    private async void ScanNdi_Click(object sender, RoutedEventArgs e)
    {
        ScanNdiBtn.IsEnabled = false;
        ScanNdiBtn.Content = "Scanning...";
        try
        {
            var found = await Task.Run(() => NdiOutputService.DiscoverLocalSources(1500));
            NdiSourcesList.ItemsSource = found;
            if (found.Count > 0) NdiSourcesList.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            AppLog.Warn("AddLiveInput", "NDI LAN discovery failed.", ex);
            FfmpegStreamStatusText.Text = $"NDI scan error: {ex.Message}";
        }
        finally
        {
            ScanNdiBtn.Content = "SCAN LAN NDI";
            ScanNdiBtn.IsEnabled = true;
        }
    }

    private void RefreshCameras_Click(object sender, RoutedEventArgs e) => LoadCameras();

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        TimeSpan? duration = null;
        if (TimedLiveCheck.IsChecked == true &&
            double.TryParse(DurationSecondsBox.Text.Trim(), out double sec) && sec > 0)
        {
            duration = TimeSpan.FromSeconds(sec);
        }

        switch (SourceTabs.SelectedIndex)
        {
            case 0: // NDI
                var ndiName = !string.IsNullOrWhiteSpace(ManualNdiBox.Text)
                    ? ManualNdiBox.Text.Trim()
                    : (NdiSourcesList.SelectedItem as string);
                if (string.IsNullOrWhiteSpace(ndiName))
                {
                    MessageBox.Show(this, "Scan and select an NDI source or type its NDI name.", "NDI Input", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                Result = new LiveSourceSelection($"[NDI] {ndiName}", $"{NdiReceiverDecoder.SchemePrefix}{ndiName}", MediaType.LiveInput, duration);
                break;

            case 1: // Camera
                if (CamerasList.SelectedItem is not CaptureDeviceInfo cam)
                {
                    MessageBox.Show(this, "No camera or capture card selected.", "Camera Input", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                Result = new LiveSourceSelection($"[CAM] {cam.FriendlyName}", cam.Uri, MediaType.LiveInput, duration);
                break;

            case 2: // RTMP/SRT/HLS
                var url = StreamUrlBox.Text.Trim();
                if (!FfmpegStreamDecoder.IsStreamUri(url))
                {
                    MessageBox.Show(this, "Enter a valid stream URL starting with rtmp://, srt://, rtsp://, http://, https://, or udp://.", "Network Stream", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                var label = string.IsNullOrWhiteSpace(StreamLabelBox.Text) ? url : StreamLabelBox.Text.Trim();
                Result = new LiveSourceSelection($"[STREAM] {label}", url, MediaType.Stream, duration);
                break;
        }

        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
