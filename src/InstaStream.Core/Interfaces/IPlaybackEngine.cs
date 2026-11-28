using System;
using System.Linq.Expressions;
using System.Windows;
using System.Windows.Input;
using InstaStream.Core.Domain;

namespace InstaStream.Core.Interfaces;

public interface IFrame : IDisposable
{
    IntPtr Data { get; }
    int Width { get; }
    int Height { get; }
    int Stride { get; }
    PixelFormat Format { get; }
    TimeSpan Timestamp { get; }
    TimeSpan Duration { get; }
    bool IsKeyFrame { get; }
    long FrameNumber { get; }
}

public enum PixelFormat
{
    Unknown,
    YUV420P,
    YUV422P,
    YUV444P,
    NV12,
    P010,
    RGB24,
    RGBA32,
    BGRA32,
    ARGB32,
    ABGR32,
    V210,
    V216
}

public interface IAudioFrame : IDisposable
{
    IntPtr Data { get; }
    int Channels { get; }
    int SampleRate { get; }
    int Samples { get; }
    AudioSampleFormat Format { get; }
    TimeSpan Timestamp { get; }
    TimeSpan Duration { get; }
    long FrameNumber { get; }
}

public enum AudioSampleFormat
{
    Unknown,
    U8,
    S16,
    S32,
    FLT,
    DBL,
    U8P,
    S16P,
    S32P,
    FLTP,
    DBLP
}

public record PositionChangedArgs(MediaItem Clip, TimeSpan Position);

public record AudioLevelArgs(double LeftNormalized, double RightNormalized, double LeftDb, double RightDb);

public interface IPlaybackEngine : IDisposable
{
    event EventHandler<PlaybackState> StateChanged;
    event EventHandler<MediaItem> ClipStarted;
    event EventHandler<MediaItem> ClipEnded;
    event EventHandler<PositionChangedArgs> PositionChanged;
    event EventHandler<string> ErrorOccurred;
    event EventHandler<IFrame> FrameReady;
    event EventHandler<IAudioFrame> AudioFrameReady;

    PlaybackState State { get; }
    MediaItem? CurrentItem { get; }
    TimeSpan Position { get; }
    TimeSpan Duration { get; }
    double Speed { get; set; }
    double Volume { get; set; }
    bool IsMuted { get; set; }

    Task<bool> LoadPlaylistAsync(Playlist playlist);
    Task<bool> PlayAsync();
    Task PauseAsync();
    Task StopAsync();
    Task NextAsync();
    Task PreviousAsync();
    Task SeekAsync(TimeSpan position);
    Task SeekToItemAsync(int index);
    Task<MediaItem?> GetNextItemAsync();
    Task<MediaItem?> GetPreviousItemAsync();

    void SetOutputDevice(IOutputDevice outputDevice);
    void SetAudioOutput(IAudioOutput audioOutput);
}

public interface IOutputDevice : IDisposable
{
    event EventHandler<string> StatusChanged;
    event EventHandler<int> DroppedFrames;
    event EventHandler<int> LateFrames;

    string Name { get; }
    OutputMode Mode { get; }
    bool IsConnected { get; }
    bool IsRunning { get; }

    Task<bool> InitializeAsync(ChannelSettings settings);
    Task StartAsync();
    Task StopAsync();
    Task<bool> WriteFrameAsync(IFrame frame);
    Task<bool> WriteAudioAsync(IAudioFrame audioFrame);
    Task<OutputStatistics> GetStatisticsAsync();
    void ConfigureFillKey(bool enable, int fillIndex, int keyIndex);
}

public interface IAudioOutput : IDisposable
{
    Task<bool> InitializeAsync(int sampleRate, int channels);
    Task StartAsync();
    Task StopAsync();
    Task WriteAsync(IAudioFrame frame);
    double Volume { get; set; }
    bool IsMuted { get; set; }
}

public record OutputStatistics(
    long FramesOutput,
    long FramesDropped,
    long FramesLate,
    long AudioFramesOutput,
    long AudioFramesDropped,
    double CurrentFps,
    double CpuUsage,
    long MemoryUsageBytes
);

public interface IScheduler : IDisposable
{
    event EventHandler<ScheduleEntry> ScheduleTriggered;
    event EventHandler<ScheduleEntry> ScheduleEnded;
    event EventHandler<AdBreak> AdBreakTriggered;
    event EventHandler<AdBreak> AdBreakEnded;
    event EventHandler<string> ConflictDetected;

    Task<bool> LoadScheduleAsync(IEnumerable<ScheduleEntry> entries);
    Task<bool> LoadAdBreaksAsync(IEnumerable<AdBreak> adBreaks);
    Task StartAsync();
    Task StopAsync();
    Task<ScheduleEntry?> GetCurrentEntryAsync();
    Task<ScheduleEntry?> GetNextEntryAsync();
    Task<IEnumerable<ScheduleConflict>> CheckConflictsAsync();
    void EnableAutoFill(bool enabled, Guid fillerPlaylistId);
}

public record ScheduleConflict(
    ScheduleEntry Entry1,
    ScheduleEntry Entry2,
    TimeSpan OverlapDuration
);

public interface ICGEngine : IDisposable
{
    event EventHandler<CGElement> ElementAdded;
    event EventHandler<CGElement> ElementRemoved;
    event EventHandler<CGElement> ElementUpdated;
    event EventHandler<IFrame> CGFrameReady;

    Task<bool> InitializeAsync(int width, int height, double frameRate);
    Task StartAsync();
    Task StopAsync();
    Task<CGElement> AddElementAsync(CGElement element);
    Task RemoveElementAsync(Guid elementId);
    Task UpdateElementAsync(CGElement element);
    Task ClearAsync();
    Task<CGTemplate> LoadTemplateAsync(CGTemplate template);
    Task<CGTemplate> SaveTemplateAsync(string name, string description);
    Task SetTickerDataAsync(string data);
    Task<bool> WriteFrameAsync(IFrame videoFrame);
}

public record CGElement(
    Guid Id,
    CGElementType Type,
    string Name,
    double X,
    double Y,
    double Width,
    double Height,
    double Opacity,
    int ZIndex,
    bool IsVisible,
    TimeSpan InAnimation,
    TimeSpan OutAnimation,
    string JsonProperties
);

public interface IDeckLinkDevice : IOutputDevice
{
    Task<IEnumerable<DeckLinkDeviceInfo>> EnumerateDevicesAsync();
    Task<bool> SelectDeviceAsync(int deviceIndex);
    Task<IEnumerable<DeckLinkVideoMode>> GetSupportedModesAsync();
    Task<bool> SetVideoModeAsync(DeckLinkVideoMode mode);
    Task<bool> SetPixelFormatAsync(DeckLinkPixelFormat format);
    Task<bool> EnableInternalKeyerAsync(bool enable);
    Task<DeckLinkStatus> GetStatusAsync();
}

public record DeckLinkDeviceInfo(
    int Index,
    string ModelName,
    string DisplayName,
    bool SupportsInput,
    bool SupportsOutput,
    int SubDeviceCount,
    string FirmwareVersion
);

public record DeckLinkStatus(
    bool IsConnected,
    bool IsReceivingVideo,
    bool IsGenlocked,
    DeckLinkVideoMode CurrentMode,
    DeckLinkPixelFormat CurrentPixelFormat,
    long DroppedFrames,
    long LateFrames,
    double CurrentFps
);

public interface IDeckLinkInput : IDisposable
{
    event EventHandler<IFrame> FrameReceived;
    event EventHandler<IAudioFrame> AudioReceived;
    event EventHandler<string> StatusChanged;

    Task<bool> InitializeAsync(int deviceIndex, int subDeviceIndex);
    Task StartAsync();
    Task StopAsync();
    Task<bool> SetCallbackModeAsync(bool enable);
    DeckLinkStatus GetStatus();
}

public interface ITranscoder : IDisposable
{
    event EventHandler<double> ProgressChanged;
    event EventHandler<string> Completed;
    event EventHandler<string> Failed;

    Task<bool> TranscodeAsync(MediaItem source, MediaItem destination, TranscodeOptions options);
    Task<bool> CheckMediaAsync(MediaItem item);
    Task CancelAsync();
}

public record TranscodeOptions(
    string VideoCodec,
    string AudioCodec,
    int Width,
    int Height,
    double FrameRate,
    int VideoBitrate,
    int AudioBitrate,
    int AudioChannels,
    bool HardwareAcceleration
);

public interface IMediaScanner
{
    Task<MediaItem> ScanAsync(string filePath);
    Task<IEnumerable<MediaItem>> ScanFolderAsync(string folderPath, bool recursive);
    Task<bool> GenerateThumbnailAsync(MediaItem item, string outputPath, TimeSpan position);
    Task<bool> AnalyzeLoudnessAsync(MediaItem item);
}

public interface IPlayLogger
{
    Task LogPlayAsync(PlayLogEntry entry);
    Task<IEnumerable<PlayLogEntry>> GetLogsAsync(DateTime from, DateTime to);
    Task<byte[]> ExportCsvAsync(DateTime from, DateTime to);
    Task<byte[]> ExportPdfAsync(DateTime from, DateTime to);
    Task<AdProofReport> GenerateAdProofAsync(DateTime from, DateTime to);
}

public record AdProofReport(
    DateTime From,
    DateTime To,
    int TotalAdBreaks,
    int CompletedAdBreaks,
    int PartialAdBreaks,
    int MissedAdBreaks,
    TimeSpan TotalAdDuration,
    IEnumerable<AdBreakLog> BreakLogs
);

public record AdBreakLog(
    DateTime ScheduledTime,
    DateTime ActualStartTime,
    DateTime ActualEndTime,
    TimeSpan Duration,
    string Status,
    IEnumerable<PlayLogEntry> Items
);

public interface ILocalizationService
{
    string CurrentLanguage { get; }
    IEnumerable<string> SupportedLanguages { get; }
    Task SetLanguageAsync(string cultureCode);
    string GetString(string key);
    string GetString(string key, params object[] args);
}

public interface IThemeService
{
    string CurrentTheme { get; }
    IEnumerable<string> AvailableThemes { get; }
    Task SetThemeAsync(string themeName);
    ResourceDictionary GetThemeResources(string themeName);
}

public interface IHotkeyService
{
    event EventHandler<string> HotkeyPressed;
    void Register(string action, KeyGesture gesture);
    void Unregister(string action);
    IEnumerable<(string Action, KeyGesture Gesture)> GetRegisteredHotkeys();
    Task SaveAsync();
    Task LoadAsync();
}

public record KeyGesture(Key Key, ModifierKeys Modifiers);