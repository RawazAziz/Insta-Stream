using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using InstaStream.Data.Repositories;
using InstaStream.Engine.Graphics;
using InstaStream.Engine.Logging;
using InstaStream.Engine.Output;
using InstaStream.Engine.Playback;
using InstaStream.Engine.Scheduling;
using InstaStream.Engine.Services;

namespace InstaStream.UI.ViewModels;

public sealed record LiveSourceSelection(string Name, string Uri, MediaType MediaType, TimeSpan? OptionalDuration);
public sealed record ClipTrimResult(TimeSpan InPoint, TimeSpan OutPoint, bool HasValidOutPoint);
public sealed record ClipCgConfigResult(Guid? PresetId, string? PresetName, CGTemplate? NewOrUpdatedTemplate, bool ClearPreset);

public partial class MainWindowViewModel : ObservableObject
{
    private readonly IPlaybackEngine _playbackEngine;
    private readonly SimulatedOutputDevice? _outputDevice;
    private readonly IMediaDecoderFactory _decoderFactory;
    private readonly INdiOutputService? _ndiOutput;
    private readonly IDeckLinkOutputService? _deckLinkOutput;
    private readonly IAudioOutput? _audioOutput;
    private readonly SkiaCGOverlayEngine? _cgEngine;
    private readonly BroadcastSchedulerService? _scheduler;
    private readonly IPlayLogger? _playLogger;
    private readonly PlayoutPersistenceService? _persistence;
    private readonly HotkeyService? _hotkeys;
    private readonly MediaScannerService? _scanner;
    private readonly WatchFolderService? _watchFolder;
    private readonly CrashRecoveryService? _crashRecovery;
    private readonly TickerDataFeedService _tickerFeed;
    private readonly BroadcastOptimizerService? _optimizer;
    private readonly Dispatcher? _dispatcher;
    private readonly DispatcherTimer? _wallClockTimer;
    private readonly string _jinglesPath;
    private readonly SemaphoreSlim _pvwGate = new(1, 1);
    private readonly SemaphoreSlim _persistGate = new(1, 1);
    private CancellationTokenSource? _saveDebounceCts;
    private volatile bool _hasPendingPlaylistSave;
    private Guid _lastFollowedItemId = Guid.Empty;
    private IMediaDecoder? _pvwDecoder;
    private PlaylistItemViewModel? _pvwPlaylistItemVm;

    private EventHandler<PlaybackState>? _onStateChanged;
    private EventHandler<MediaItem>? _onClipStarted;
    private EventHandler<MediaItem>? _onClipEnded;
    private EventHandler<PositionChangedArgs>? _onPositionChanged;
    private EventHandler<string>? _onErrorOccurred;
    private EventHandler<MediaItem>? _onClipCued;
    private EventHandler<AudioLevelArgs>? _onAudioLevelChanged;
    private EventHandler? _onCgSettingsChanged;
    private EventHandler<MediaItem>? _onWatchMediaDiscovered;
    private EventHandler<string>? _onWatchError;
    private EventHandler<WriteableBitmap?>? _onPreviewBitmapChanged;
    private EventHandler<string>? _onNdiStatusChanged;
    private EventHandler<string>? _onDeckLinkStatusChanged;
    private Task? _deckLinkRefreshTask;
    private EventHandler<PlayLogEntry>? _onPlayLogRecorded;
    private EventHandler<ScheduleEntry>? _onScheduleTriggered;
    private EventHandler<string>? _onConflictDetected;
    private EventHandler<string>? _onHotkeyPressed;
    private EventHandler<string>? _onOptimizerStatusChanged;
    private EventHandler<ClipOptimizedArgs>? _onClipOptimized;
    private bool _suppressCgSync;
    private bool _suppressSelectedSync;
    private bool _suppressOutputModeSync;
    private bool _isAutoFilling;
    private DateTime _lastCheckpointUtc = DateTime.MinValue;
    private DateTime _lastPredictedTimeRefreshUtc = DateTime.MinValue;
    private DateTime _lastPositionUiUtc = DateTime.MinValue;
    private DateTime _lastAudioLevelUiUtc = DateTime.MinValue;
    private int _lastDisplayedSecond = -1;
    private int _lastHudSecond = -1;
    private double _lastAudioPeakDb = double.NaN;
    private int _positionUiScheduled;
    private int _audioLevelUiScheduled;
    private PositionChangedArgs? _pendingPositionArgs;
    private AudioLevelArgs? _pendingAudioLevelArgs;
    private readonly System.Diagnostics.Process _currentProcess = System.Diagnostics.Process.GetCurrentProcess();
    private TimeSpan _cachedPlaylistTotalDuration = TimeSpan.Zero;
    private TimeSpan _cachedElapsedBeforeActive = TimeSpan.Zero;
    private int _cachedActiveSlotIndex = -1;
    private int _cachedNextSlotIndex = -1;
    private bool _hasAnchoredClipEnd;
    private Guid _anchoredActiveClipId;
    private TimeSpan _anchoredActiveEffDuration;
    private TimeSpan _anchoredActiveInPoint;
    private DateTime _anchoredActiveClipEnd;
    private DateTime? _rundownAnchorStart;
    private DateTime? _pausedFrozenClipEnd;
    private DateTime? _computedPlaylistEndLocal;
    private DateTime _lastCpuSampleUtc = DateTime.MinValue;
    private TimeSpan _lastCpuProcessorTime;

    // Transport & Active Clip
    [ObservableProperty] private PlaybackState _playbackState = PlaybackState.Stopped;
    [ObservableProperty] private MediaItem? _currentItem;
    [ObservableProperty] private MediaItem? _nextItem;
    [ObservableProperty] private TimeSpan _position = TimeSpan.Zero;
    [ObservableProperty] private TimeSpan _duration = TimeSpan.Zero;
    [ObservableProperty] private double _positionSeconds = 0.0;
    [ObservableProperty] private double _durationSeconds = 1.0;
    [ObservableProperty] private bool _canSeek = false;
    [ObservableProperty] private string _positionDisplay = "00:00:00";
    [ObservableProperty] private string _remainingDisplay = "-00:00:00";
    [ObservableProperty] private string _durationDisplay = "00:00:00";
    [ObservableProperty] private string _playlistTotalDisplay = "00:00:00 (0 items)";
    [ObservableProperty] private string _wallClockDisplay = DateTime.Now.ToString("HH:mm:ss");
    [ObservableProperty] private string _scheduleCountdownDisplay = "No Upcoming Schedule";
    [ObservableProperty] private string _cpuUsageDisplay = "CPU Usage : 0%";

    // Broadcast Playout Tally HUD & Digital Clock
    [ObservableProperty] private string _playlistHudText = "Playlist: 00:00:00 / 00:00:00";
    [ObservableProperty] private double _playlistProgressRatio = 0.0;
    [ObservableProperty] private string _playingHudTitle = "Standby: Ready for Playout";
    [ObservableProperty] private string _playingHudCounterAndTime = "(--/0) 00:00:00 / 00:00:00";
    [ObservableProperty] private double _clipProgressRatio = 0.0;
    [ObservableProperty] private string _cuedHudText = "Cued: (None)";
    [ObservableProperty] private string _outputVideoFormatHud = "1080p25";
    [ObservableProperty] private string _playlistEndTimeHudText = "Playlist End Time: --:--:--";
    [ObservableProperty] private string _playlistElapsedTotalBadge = "00:00:00 / 00:00:00";

    public bool IsUserSeeking { get; set; }

    // Playback Modes
    [ObservableProperty] private bool _loopPlaylist = false;
    [ObservableProperty] private bool _loopClip = false;
    [ObservableProperty] private bool _autoPlayNext = true;

    // Audio & Stereo Sound Bar
    [ObservableProperty] private double _volume = 1.0;
    [ObservableProperty] private string _volumePercentDisplay = "100%";
    [ObservableProperty] private bool _isMuted = false;
    [ObservableProperty] private bool _isAudioSupported = true;
    [ObservableProperty] private string _audioStatusLabel = "Audio: Active (48kHz Stereo)";
    [ObservableProperty] private double _leftAudioLevel = 0.0;
    [ObservableProperty] private double _rightAudioLevel = 0.0;
    [ObservableProperty] private string _audioPeakDbDisplay = "-∞ dB";

    // NDI, DeckLink, PVW & PGM Preview
    [ObservableProperty] private bool _isNdiAvailable = false;
    [ObservableProperty] private bool _isNdiEnabled = false;
    [ObservableProperty] private string _ndiStatusLabel = "NDI: Initializing...";
    [ObservableProperty] private bool _isDeckLinkAvailable = false;
    [ObservableProperty] private bool _isDeckLinkEnabled = false;
    [ObservableProperty] private string _deckLinkStatusLabel = "DeckLink: Not Detected";
    [ObservableProperty] private string _deckLinkMenuHeader = "DeckLink SDI Output (Not Detected)";
    [ObservableProperty] private int _selectedDeckLinkDeviceIndex = 0;
    public ObservableCollection<string> DetectedDeckLinkDevices { get; } = new();
    [ObservableProperty] private string _outputModeLabel = "OUTPUT: SIMULATED (1080p)";
    [ObservableProperty] private string _statusText = "Ready - Standby";
    [ObservableProperty] private WriteableBitmap? _previewBitmap;
    [ObservableProperty] private bool _isPreviewPlaceholderVisible = true;
    [ObservableProperty] private string _placeholderMessage = "STANDBY - NO MEDIA PLAYING";

    // Dual PVW (Preview) Monitor
    [ObservableProperty] private WriteableBitmap? _pvwPreviewBitmap;
    [ObservableProperty] private string _pvwTitleDisplay = "PVW: (No Clip Cued)";
    [ObservableProperty] private double _pvwPositionSeconds = 0.0;
    [ObservableProperty] private double _pvwDurationSeconds = 1.0;
    [ObservableProperty] private string _pvwPositionDisplay = "00:00:00";
    [ObservableProperty] private bool _canSeekPvw = false;
    [ObservableProperty] private bool _hasPvwClip = false;
    public bool IsUserSeekingPvw { get; set; }

    // Playlist & Selected Item Trim / Gain / Transition / Audio Track
    private readonly List<PlaylistItemViewModel> _selectedItems = new();
    private readonly List<PlaylistClipboardEntry> _clipboardItems = new();
    public IReadOnlyList<PlaylistItemViewModel> SelectedItems => _selectedItems;

    private sealed record PlaylistClipboardEntry(
        MediaItem Media,
        TransitionType Transition,
        TimeSpan TransitionDuration,
        Guid? CgTemplateId,
        string CgTemplateName,
        TimeSpan? FixedStartTime);

    [ObservableProperty] private ObservableCollection<PlaylistItemViewModel> _playlistItems = new();
    [ObservableProperty] private PlaylistItemViewModel? _selectedItem;
    [ObservableProperty] private bool _isPlaylistSearchVisible = false;
    [ObservableProperty] private string _playlistSearchQuery = string.Empty;
    [ObservableProperty] private string _playlistSearchMatchStatus = string.Empty;
    [ObservableProperty] private bool _playlistSearchHasNoMatch = false;
    [ObservableProperty] private int _selectedItemsCount = 0;
    [ObservableProperty] private string _selectedCountBadge = string.Empty;
    [ObservableProperty] private string _selectedSummaryTooltip = string.Empty;
    [ObservableProperty] private bool _hasClipboardItems = false;
    [ObservableProperty] private int _clipboardCount = 0;
    [ObservableProperty] private string _currentPlaylistName = "Main Rundown";
    [ObservableProperty] private string _newPlaylistNameInput = string.Empty;
    [ObservableProperty] private ObservableCollection<string> _savedPlaylistNames = new();
    [ObservableProperty] private ObservableCollection<string> _fillerPlaylistOptions = new() { "(Loop Active Rundown)" };
    [ObservableProperty] private string _selectedFillerPlaylistName = "(Loop Active Rundown)";
    [ObservableProperty] private string _scheduleTargetPlaylistName = "Main Rundown";
    [ObservableProperty] private double _selectedClipGainDb = 0.0;
    [ObservableProperty] private TransitionType _selectedClipTransition = TransitionType.Cut;
    [ObservableProperty] private AudioTrackSelection _selectedClipAudioTrack = AudioTrackSelection.Auto;
    [ObservableProperty] private string _selectedTrimDisplay = "Trim: Full Clip";

    // Broadcast Graphics (SkiaCGOverlayEngine) & CG Presets
    [ObservableProperty] private bool _isLogoEnabled = false;
    [ObservableProperty] private string _logoPathDisplay = "(No Logo Selected)";
    [ObservableProperty] private BugCorner _logoCorner = BugCorner.TopRight;
    [ObservableProperty] private double _logoOpacity = 0.9;
    [ObservableProperty] private bool _isClockOverlayEnabled = false;
    [ObservableProperty] private string _clockOverlayFormat = "HH:mm:ss";
    [ObservableProperty] private bool _isLowerThirdEnabled = false;
    [ObservableProperty] private string _lowerThirdTitle = "INSTA STREAM LIVE";
    [ObservableProperty] private string _lowerThirdSubtitle = "24/7 Automated Broadcast Playout";
    [ObservableProperty] private bool _isTickerEnabled = false;
    [ObservableProperty] private string _tickerText = "INSTA STREAM BROADCAST AUTOMATION  •  LIVE NDI PLAYOUT FEED  •  ";
    [ObservableProperty] private double _tickerSpeed = 130.0;
    [ObservableProperty] private ObservableCollection<CGTemplate> _cgPresets = new();
    [ObservableProperty] private CGTemplate? _selectedCgPreset;
    [ObservableProperty] private string _cgPresetNameInput = "Default Broadcast CG";

    // Media Library & Watch Folder
    [ObservableProperty] private ObservableCollection<MediaItem> _libraryItems = new();
    [ObservableProperty] private ObservableCollection<MediaItem> _filteredLibraryItems = new();
    [ObservableProperty] private MediaItem? _selectedLibraryItem;
    [ObservableProperty] private string _librarySearchQuery = string.Empty;
    [ObservableProperty] private string _watchFolderPath = string.Empty;
    [ObservableProperty] private bool _isWatchFolderEnabled = false;
    [ObservableProperty] private bool _watchAutoAddToQueue = true;
    [ObservableProperty] private string _watchStatusDisplay = "Watch Folder: Inactive";

    // Automation Scheduler
    [ObservableProperty] private ObservableCollection<ScheduleEntry> _scheduleEntries = new();
    [ObservableProperty] private ScheduleEntry? _selectedSchedule;
    [ObservableProperty] private string _newScheduleName = "Hourly Break";
    [ObservableProperty] private string _newScheduleTimeInput = DateTime.Now.AddMinutes(5).ToString("HH:mm");
    [ObservableProperty] private ScheduleType _newScheduleType = ScheduleType.HardStart;
    [ObservableProperty] private bool _newScheduleRecurring = false;
    [ObservableProperty] private bool _autoFillEnabled = false;

    // Jingles & As-Run Logs
    [ObservableProperty] private ObservableCollection<JinglePadViewModel> _jinglePads = new();
    [ObservableProperty] private ObservableCollection<PlayLogEntry> _asRunLogs = new();

    // Audio Loudness Normalization & Soft Limiter
    [ObservableProperty] private bool _isAutoLoudnessEnabled = false;
    [ObservableProperty] private double _targetLoudnessLufs = -23.0;
    [ObservableProperty] private bool _isSoftLimiterEnabled = true;

    // Fullscreen Monitor & Operator Lock
    [ObservableProperty] private bool _isFullscreenOutputActive = false;
    [ObservableProperty] private int _selectedOutputScreenIndex = 1;
    [ObservableProperty] private bool _isOperatorLocked = false;
    [ObservableProperty] private bool _hasOperatorPin = false;
    [ObservableProperty] private string _operatorLockLabel = "UNLOCKED";
    [ObservableProperty] private DeckLinkVideoMode _selectedOutputVideoMode = DeckLinkVideoMode.HD1080p25;

    // Follow On-Air Row & Non-Blocking Batch Scan Progress
    [ObservableProperty] private bool _followOnAirRow = true;
    [ObservableProperty] private bool _isScanningBatch = false;
    [ObservableProperty] private int _batchScanProgressPercent = 0;
    [ObservableProperty] private string _batchScanLabel = string.Empty;

    partial void OnFollowOnAirRowChanged(bool value)
    {
        FollowOnAirPreferenceChanged?.Invoke(value);
        if (value)
        {
            var activeVm = PlaylistItems.FirstOrDefault(vm => vm.IsPlaying);
            if (activeVm != null)
            {
                _lastFollowedItemId = activeVm.MediaItem.Id;
                FollowOnAirRequested?.Invoke(this, activeVm);
            }
        }
    }

    // Web Remote, Fullscreen, PIN, Live Input & Settings Callbacks
    public Action<bool>? FollowOnAirPreferenceChanged { get; set; }
    public Action<bool, int>? DeckLinkPreferencesChanged { get; set; }
    public event EventHandler<PlaylistItemViewModel>? FollowOnAirRequested;
    public event EventHandler<PlaylistItemViewModel>? PlaylistSearchMatched;
    public Func<Task>? OpenSettingsRequested { get; set; }
    public Func<Task>? NdiRuntimeMissingPromptRequested { get; set; }
    public Func<DeckLinkVideoMode, Task>? OutputVideoModeChangedRequested { get; set; }
    public Action<bool, int>? FullscreenOutputRequested { get; set; }
    public Func<string, Task<bool>>? OperatorUnlockPromptRequested { get; set; }
    public Func<Task<LiveSourceSelection?>>? AddLiveSourceDialogRequested { get; set; }
    public Func<string?>? BrowseCgFileDialogRequested { get; set; }
    public Func<string?>? SaveXmlDialogRequested { get; set; }
    public Func<string?>? OpenXmlDialogRequested { get; set; }
    public Func<PlaylistItemViewModel, IMediaDecoderFactory, Task<ClipTrimResult?>>? EditClipTrimDialogRequested { get; set; }
    public Func<PlaylistItemViewModel, SkiaCGOverlayEngine?, IReadOnlyList<CGTemplate>, Task<ClipCgConfigResult?>>? EditClipCgDialogRequested { get; set; }

    public IReadOnlyList<VideoModeSpec> AvailableVideoModes => VideoModeCatalog.All;
    public IReadOnlyList<BugCorner> AvailableLogoCorners { get; } = Enum.GetValues<BugCorner>();
    public IReadOnlyList<TransitionType> AvailableTransitions { get; } = Enum.GetValues<TransitionType>();
    public IReadOnlyList<ScheduleType> AvailableScheduleTypes { get; } = Enum.GetValues<ScheduleType>();
    public IReadOnlyList<AudioTrackSelection> AvailableAudioTracks { get; } = Enum.GetValues<AudioTrackSelection>();
    public IReadOnlyList<TickerDataSourceType> AvailableTickerSourceTypes { get; } = Enum.GetValues<TickerDataSourceType>();
    public IReadOnlyList<double> AvailableLoudnessTargets { get; } = new[] { -24.0, -23.0, -16.0, -14.0 };

    // Live Ticker Feeds & Subtitles
    [ObservableProperty] private TickerDataSourceType _tickerSourceType = TickerDataSourceType.RSS;
    [ObservableProperty] private string _tickerSourceLocation = string.Empty;
    [ObservableProperty] private bool _isTickerFeedLive = false;
    [ObservableProperty] private string _tickerFeedStatus = "Static manual text";
    [ObservableProperty] private bool _isSubtitlesEnabled = true;
    [ObservableProperty] private string _subtitlePathDisplay = "(Auto sidecar .srt or Browse)";

    // Commands
    public ICommand ToggleFullscreenCommand { get; }
    public ICommand ToggleOperatorLockCommand { get; }
    public ICommand BrowseTickerSourceCommand { get; }
    public ICommand SyncTickerFeedCommand { get; }
    public ICommand BrowseSubtitleCommand { get; }
    public ICommand ClearSubtitleCommand { get; }
    public ICommand PlayCommand { get; }
    public ICommand CueHoldSelectedCommand { get; }
    public ICommand CueSelectedCommand { get; }
    public ICommand CuePreviewCommand { get; }
    public ICommand TakePreviewToProgramCommand { get; }
    public ICommand MarkInPvwCommand { get; }
    public ICommand MarkOutPvwCommand { get; }
    public ICommand PauseCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand PreviousCommand { get; }
    public ICommand AddMediaCommand { get; }
    public ICommand AddLiveSourceCommand { get; }
    public ICommand AddTestPatternCommand { get; }
    public ICommand RemoveMediaCommand { get; }
    public ICommand CopyMediaCommand { get; }
    public ICommand CutMediaCommand { get; }
    public ICommand PasteMediaCommand { get; }
    public ICommand DuplicateMediaCommand { get; }
    public ICommand MoveUpCommand { get; }
    public ICommand MoveDownCommand { get; }
    public ICommand ClearPlaylistCommand { get; }
    public ICommand FindNextPlaylistMatchCommand { get; }
    public ICommand FindPreviousPlaylistMatchCommand { get; }
    public ICommand SavePlaylistCommand { get; }
    public ICommand CreatePlaylistCommand { get; }
    public ICommand DeletePlaylistCommand { get; }
    public ICommand LoadPlaylistByNameCommand { get; }
    public ICommand ExportM3uCommand { get; }
    public ICommand ImportM3uCommand { get; }
    public ICommand ExportXmlCommand { get; }
    public ICommand ImportXmlCommand { get; }
    public ICommand MarkInCommand { get; }
    public ICommand MarkOutCommand { get; }
    public ICommand ClearTrimCommand { get; }
    public ICommand ToggleMuteCommand { get; }
    public ICommand ToggleNdiCommand { get; }
    public ICommand ToggleDeckLinkCommand { get; }
    public ICommand BrowseLogoCommand { get; }
    public ICommand ClearCgCommand { get; }
    public ICommand SaveCgPresetCommand { get; }
    public ICommand LoadCgPresetCommand { get; }
    public ICommand DeleteCgPresetCommand { get; }
    public ICommand AssignCgPresetToClipCommand { get; }
    public ICommand BrowseClipCgFileCommand { get; }
    public ICommand ClearSelectedClipCgCommand { get; }
    public ICommand EditSelectedClipTrimCommand { get; }
    public ICommand EditSelectedClipCgCommand { get; }
    public ICommand ScanLibraryCommand { get; }
    public ICommand BrowseWatchFolderCommand { get; }
    public ICommand AddLibraryItemToQueueCommand { get; }
    public ICommand AddScheduleCommand { get; }
    public ICommand RemoveScheduleCommand { get; }
    public ICommand CheckScheduleConflictsCommand { get; }
    public ICommand ClearSelectedFixedStartCommand { get; }
    public ICommand SyncRundownTimesToNowCommand { get; }
    public ICommand RefreshLogsCommand { get; }
    public ICommand ExportLogsCsvCommand { get; }
    public ICommand ExportLogsPdfCommand { get; }
    public ICommand OpenSettingsCommand { get; }

    public MainWindowViewModel(
        IPlaybackEngine playbackEngine,
        IOutputDevice outputDevice,
        IMediaDecoderFactory? decoderFactory = null,
        INdiOutputService? ndiOutput = null,
        IAudioOutput? audioOutput = null,
        SkiaCGOverlayEngine? cgEngine = null,
        BroadcastSchedulerService? scheduler = null,
        IPlayLogger? playLogger = null,
        PlayoutPersistenceService? persistence = null,
        HotkeyService? hotkeys = null,
        MediaScannerService? scanner = null,
        WatchFolderService? watchFolder = null,
        CrashRecoveryService? crashRecovery = null,
        TickerDataFeedService? tickerFeed = null,
        IDeckLinkOutputService? deckLinkOutput = null,
        BroadcastOptimizerService? optimizer = null)
    {
        _playbackEngine = playbackEngine;
        _outputDevice = outputDevice as SimulatedOutputDevice;
        _decoderFactory = decoderFactory ?? new MediaDecoderFactory();
        _ndiOutput = ndiOutput;
        _deckLinkOutput = deckLinkOutput;
        _audioOutput = audioOutput;
        _cgEngine = cgEngine;
        _scheduler = scheduler;
        _playLogger = playLogger;
        _persistence = persistence;
        _hotkeys = hotkeys;
        _scanner = scanner ?? new MediaScannerService(_decoderFactory);
        _watchFolder = watchFolder;
        _crashRecovery = crashRecovery;
        _tickerFeed = tickerFeed ?? new TickerDataFeedService();
        _optimizer = optimizer;
        _dispatcher = Application.Current?.Dispatcher is { } appDispatcher && appDispatcher.CheckAccess()
            ? appDispatcher
            : null;
        _jinglesPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InstaStream",
            "jingles.json");

        ToggleFullscreenCommand = new RelayCommand(() => IsFullscreenOutputActive = !IsFullscreenOutputActive);
        ToggleOperatorLockCommand = new AsyncRelayCommand(ToggleOperatorLockAsync);
        BrowseTickerSourceCommand = new RelayCommand(BrowseTickerSourceFile);
        SyncTickerFeedCommand = new AsyncRelayCommand(SyncTickerFeedAsync);
        BrowseSubtitleCommand = new RelayCommand(BrowseSubtitleFile);
        ClearSubtitleCommand = new RelayCommand(ClearSubtitles);
        PlayCommand = new AsyncRelayCommand(PlayAsync);
        CueHoldSelectedCommand = new AsyncRelayCommand(CueHoldSelectedAsync);
        CueSelectedCommand = new AsyncRelayCommand(CueSelectedAsync);
        CuePreviewCommand = new AsyncRelayCommand(CueSelectedToPreviewAsync);
        TakePreviewToProgramCommand = new AsyncRelayCommand(TakePreviewToProgramAsync);
        MarkInPvwCommand = new RelayCommand(MarkInFromPreview);
        MarkOutPvwCommand = new RelayCommand(MarkOutFromPreview);
        PauseCommand = new AsyncRelayCommand(PauseAsync);
        StopCommand = new AsyncRelayCommand(StopAsync);
        NextCommand = new AsyncRelayCommand(NextAsync);
        PreviousCommand = new AsyncRelayCommand(PreviousAsync);
        AddMediaCommand = new AsyncRelayCommand(AddMediaAsync);
        AddLiveSourceCommand = new AsyncRelayCommand(AddLiveSourceAsync);
        AddTestPatternCommand = new RelayCommand(AddTestPattern);
        RemoveMediaCommand = new AsyncRelayCommand(RemoveMediaAsync);
        CopyMediaCommand = new RelayCommand(CopySelectedMedia);
        CutMediaCommand = new AsyncRelayCommand(CutSelectedMediaAsync);
        PasteMediaCommand = new AsyncRelayCommand(PasteMediaAsync);
        DuplicateMediaCommand = new AsyncRelayCommand(DuplicateSelectedMediaAsync);
        MoveUpCommand = new RelayCommand(MoveUp);
        MoveDownCommand = new RelayCommand(MoveDown);
        ClearPlaylistCommand = new AsyncRelayCommand(ClearPlaylistAsync);
        FindNextPlaylistMatchCommand = new RelayCommand(() => FindNextPlaylistMatch());
        FindPreviousPlaylistMatchCommand = new RelayCommand(() => FindPreviousPlaylistMatch());
        SavePlaylistCommand = new AsyncRelayCommand(SaveCurrentPlaylistAsync);
        CreatePlaylistCommand = new AsyncRelayCommand(CreatePlaylistAsync);
        DeletePlaylistCommand = new AsyncRelayCommand(DeleteCurrentPlaylistAsync);
        LoadPlaylistByNameCommand = new AsyncRelayCommand(LoadSelectedPlaylistByNameAsync);
        ExportM3uCommand = new AsyncRelayCommand(ExportM3uAsync);
        ImportM3uCommand = new AsyncRelayCommand(ImportM3uAsync);
        ExportXmlCommand = new AsyncRelayCommand(ExportXmlAsync);
        ImportXmlCommand = new AsyncRelayCommand(ImportXmlAsync);
        MarkInCommand = new RelayCommand(MarkInAtCurrentPosition);
        MarkOutCommand = new RelayCommand(MarkOutAtCurrentPosition);
        ClearTrimCommand = new RelayCommand(ClearSelectedTrim);
        ToggleMuteCommand = new RelayCommand(() => IsMuted = !IsMuted);
        ToggleNdiCommand = new RelayCommand(ToggleNdi);
        ToggleDeckLinkCommand = new RelayCommand(ToggleDeckLink);
        BrowseLogoCommand = new RelayCommand(BrowseLogoImage);
        ClearCgCommand = new RelayCommand(ClearAllGraphics);
        SaveCgPresetCommand = new AsyncRelayCommand(SaveCgPresetAsync);
        LoadCgPresetCommand = new AsyncRelayCommand(LoadSelectedCgPresetAsync);
        DeleteCgPresetCommand = new AsyncRelayCommand(DeleteSelectedCgPresetAsync);
        AssignCgPresetToClipCommand = new RelayCommand(AssignSelectedCgPresetToClip);
        BrowseClipCgFileCommand = new AsyncRelayCommand(BrowseAndAttachClipCgFileAsync);
        ClearSelectedClipCgCommand = new RelayCommand(() => AssignPresetToSelectedClip(null));
        EditSelectedClipTrimCommand = new AsyncRelayCommand(EditSelectedClipTrimAsync);
        EditSelectedClipCgCommand = new AsyncRelayCommand(EditSelectedClipCgAsync);
        ScanLibraryCommand = new AsyncRelayCommand(ScanWatchFolderAsync);
        BrowseWatchFolderCommand = new AsyncRelayCommand(BrowseAndSetWatchFolderAsync);
        AddLibraryItemToQueueCommand = new AsyncRelayCommand(AddSelectedLibraryItemToQueueAsync);
        AddScheduleCommand = new AsyncRelayCommand(AddScheduleEntryAsync);
        RemoveScheduleCommand = new AsyncRelayCommand(RemoveSelectedScheduleAsync);
        CheckScheduleConflictsCommand = new AsyncRelayCommand(CheckScheduleConflictsAsync);
        ClearSelectedFixedStartCommand = new RelayCommand(ClearSelectedFixedStartTime);
        SyncRundownTimesToNowCommand = new RelayCommand(SyncRundownTimesToNow);
        RefreshLogsCommand = new AsyncRelayCommand(RefreshAsRunLogsAsync);
        ExportLogsCsvCommand = new AsyncRelayCommand(ExportLogsCsvAsync);
        ExportLogsPdfCommand = new AsyncRelayCommand(ExportLogsPdfAsync);
        OpenSettingsCommand = new AsyncRelayCommand(async () =>
        {
            if (IsOperatorLocked && OperatorUnlockPromptRequested != null)
            {
                if (!await OperatorUnlockPromptRequested("Enter PIN to open protected settings:"))
                {
                    StatusText = "Settings access blocked while controls are locked.";
                    return;
                }
            }
            if (OpenSettingsRequested != null) await OpenSettingsRequested();
        });

        InitializeJinglePads();
        WireEngineEvents();

        if (_dispatcher != null)
        {
            _wallClockTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => UpdateWallClockAndCountdown(), _dispatcher);
            _wallClockTimer.Start();
        }

        RefreshOutputStatuses();
        UpdatePlaceholder();
    }

    private void WireEngineEvents()
    {
        _onStateChanged = (_, state) => RunOnUi(() =>
        {
            var prevState = PlaybackState;
            PlaybackState = state;
            if (state == PlaybackState.Stopped && CurrentItem == null)
            {
                if (prevState != PlaybackState.Stopped)
                {
                    _rundownAnchorStart = PlaylistItems.Count > 0 ? TruncateToWholeSecond(DateTime.Now) : null;
                }
                _hasAnchoredClipEnd = false;
                _pausedFrozenClipEnd = null;
                Position = TimeSpan.Zero;
                PositionSeconds = 0.0;
                CanSeek = false;
                LeftAudioLevel = 0.0;
                RightAudioLevel = 0.0;
                AudioPeakDbDisplay = "-∞ dB";
                PositionDisplay = "00:00:00";
                RemainingDisplay = "-00:00:00";
                UpdateActiveMarker();
                UpdatePredictedAirTimes();
                UpdatePlayoutStatusHud();
            }
            else if (state == PlaybackState.Paused && prevState != PlaybackState.Paused)
            {
                _hasAnchoredClipEnd = false;
                _pausedFrozenClipEnd = null;
                UpdatePredictedAirTimes();
                UpdatePlayoutStatusHud();
            }
            UpdatePlaceholder();
            UpdateStatusForState(state);
        });
        _playbackEngine.StateChanged += _onStateChanged;

        _onClipStarted = (_, item) => RunOnUi(() => OnClipActivated(item, isCuedHold: false));
        _playbackEngine.ClipStarted += _onClipStarted;

        _onClipEnded = (_, item) => RunOnUi(() =>
        {
            if (CurrentItem?.Id == item.Id)
            {
                CurrentItem = null;
                CanSeek = false;
            }
            if (_optimizer != null && _optimizer.TryGetOptimizedPath(item.FilePath, out var cachedPath))
            {
                ApplyOptimizedClipPath(new ClipOptimizedArgs(item.FilePath, cachedPath, VideoModeCatalog.Resolve(SelectedOutputVideoMode)));
            }
            UpdateActiveMarker();
            UpdatePredictedAirTimes();
            UpdatePlaceholder();
            UpdatePlayoutStatusHud();
        });
        _playbackEngine.ClipEnded += _onClipEnded;

        if (_optimizer != null)
        {
            _onOptimizerStatusChanged = (_, msg) => RunOnUi(() => StatusText = msg);
            _onClipOptimized = (_, args) => RunOnUi(() => ApplyOptimizedClipPath(args));
            _optimizer.StatusChanged += _onOptimizerStatusChanged;
            _optimizer.ClipOptimized += _onClipOptimized;
        }

        _onPositionChanged = (_, e) =>
        {
            var nowUtc = DateTime.UtcNow;
            int wholeSec = (int)Math.Max(0, e.Position.TotalSeconds);
            bool secChanged = wholeSec != _lastDisplayedSecond;
            if (_dispatcher != null && PlaybackState == PlaybackState.Playing &&
                !secChanged &&
                (nowUtc - _lastPositionUiUtc) < TimeSpan.FromMilliseconds(200))
            {
                return;
            }
            _lastDisplayedSecond = wholeSec;
            _lastPositionUiUtc = nowUtc;
            Volatile.Write(ref _pendingPositionArgs, e);

            if (_dispatcher == null || _dispatcher.CheckAccess())
            {
                ApplyPendingPositionOnUi();
            }
            else if (Interlocked.Exchange(ref _positionUiScheduled, 1) == 0 &&
                     !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ApplyPendingPositionOnUi));
            }
        };
        _playbackEngine.PositionChanged += _onPositionChanged;

        _onErrorOccurred = (_, err) => RunOnUi(() =>
        {
            StatusText = $"OPERATOR ALERT: {err}";
        });
        _playbackEngine.ErrorOccurred += _onErrorOccurred;

        if (_playbackEngine is FFmpegPlaybackEngine concreteEngine)
        {
            _onClipCued = (_, item) => RunOnUi(() => OnClipActivated(item, isCuedHold: true));
            concreteEngine.ClipCued += _onClipCued;

            _onAudioLevelChanged = (_, levels) =>
            {
                var nowUtc = DateTime.UtcNow;
                bool isSilent = levels.LeftDb <= -59.5 && levels.RightDb <= -59.5;
                if (_dispatcher != null && !isSilent &&
                    (nowUtc - _lastAudioLevelUiUtc) < TimeSpan.FromMilliseconds(65))
                {
                    return;
                }
                _lastAudioLevelUiUtc = nowUtc;
                Volatile.Write(ref _pendingAudioLevelArgs, levels);

                if (_dispatcher == null || _dispatcher.CheckAccess())
                {
                    ApplyPendingAudioLevelOnUi();
                }
                else if (Interlocked.Exchange(ref _audioLevelUiScheduled, 1) == 0 &&
                         !_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
                {
                    _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ApplyPendingAudioLevelOnUi));
                }
            };
            concreteEngine.AudioLevelChanged += _onAudioLevelChanged;
            concreteEngine.AutoFillHandler = TryTriggerFillerAutoFillAsync;
            concreteEngine.TemplateResolver = id => _persistence != null
                ? _persistence.GetCgTemplateByIdAsync(id)
                : Task.FromResult<CGTemplate?>(null);
        }

        if (_cgEngine != null)
        {
            _onCgSettingsChanged = (_, _) => RunOnUi(SyncPropertiesFromCgEngine);
            _cgEngine.OverlaySettingsChanged += _onCgSettingsChanged;
        }

        if (_watchFolder != null)
        {
            _onWatchMediaDiscovered = (_, item) => RunOnUi(() => _ = HandleWatchedMediaDiscoveredAsync(item));
            _onWatchError = (_, err) => RunOnUi(() => WatchStatusDisplay = $"Watch Error: {err}");
            _watchFolder.MediaDiscovered += _onWatchMediaDiscovered;
            _watchFolder.WatchError += _onWatchError;
        }

        if (_outputDevice != null)
        {
            _onPreviewBitmapChanged = (_, bmp) => RunOnUi(() => PreviewBitmap = bmp);
            _outputDevice.PreviewBitmapChanged += _onPreviewBitmapChanged;
            PreviewBitmap = _outputDevice.GetPreviewBitmap();
        }

        if (_ndiOutput != null)
        {
            _onNdiStatusChanged = (_, _) => RunOnUi(RefreshOutputStatuses);
            _ndiOutput.StatusChanged += _onNdiStatusChanged;
        }

        if (_deckLinkOutput != null)
        {
            _onDeckLinkStatusChanged = (_, _) => RunOnUi(RefreshOutputStatuses);
            _deckLinkOutput.StatusChanged += _onDeckLinkStatusChanged;
        }

        if (_playLogger is PlayLoggerService pls)
        {
            _onPlayLogRecorded = (_, entry) => RunOnUi(() =>
            {
                AsRunLogs.Insert(0, entry);
                while (AsRunLogs.Count > 250) AsRunLogs.RemoveAt(AsRunLogs.Count - 1);
            });
            pls.LogRecorded += _onPlayLogRecorded;
        }

        if (_scheduler != null)
        {
            _onScheduleTriggered = (_, entry) => RunOnUi(async () => await HandleScheduledEventAsync(entry));
            _onConflictDetected = (_, msg) => RunOnUi(() => StatusText = msg);
            _scheduler.ScheduleTriggered += _onScheduleTriggered;
            _scheduler.ConflictDetected += _onConflictDetected;
        }

        if (_hotkeys != null)
        {
            _onHotkeyPressed = (_, action) => RunOnUi(() => _ = HandleHotkeyAsync(action));
            _hotkeys.HotkeyPressed += _onHotkeyPressed;
        }
    }

    private void OnClipActivated(MediaItem item, bool isCuedHold)
    {
        bool clipChanged = CurrentItem?.Id != item.Id;
        CurrentItem = item;
        if (clipChanged)
        {
            Position = item.InPoint;
            PositionSeconds = item.InPoint.TotalSeconds;
            PositionDisplay = item.InPoint.ToString(@"hh\:mm\:ss");
        }
        _hasAnchoredClipEnd = false;
        _pausedFrozenClipEnd = null;

        var effDur = item.HasValidOutPoint && item.OutPoint > item.InPoint
            ? item.OutPoint - item.InPoint
            : item.Duration;
        Duration = effDur;
        DurationSeconds = Math.Max(0.1, (item.HasValidOutPoint && item.OutPoint > item.InPoint ? item.OutPoint : item.Duration).TotalSeconds);
        CanSeek = item.Duration > TimeSpan.Zero && !IsLiveOrStreamUri(item.FilePath);
        DurationDisplay = effDur <= TimeSpan.Zero && IsLiveOrStreamUri(item.FilePath) ? "LIVE" : effDur.ToString(@"hh\:mm\:ss");

        var prevTotalDuration = _cachedPlaylistTotalDuration;
        bool playlistRowMatched = false;
        foreach (var vm in PlaylistItems)
        {
            if (vm.MediaItem.Id != item.Id) continue;
            if (!ReferenceEquals(vm.MediaItem, item))
            {
                if (item.Duration > TimeSpan.Zero) vm.MediaItem.Duration = item.Duration;
                if (item.Width > 0) vm.MediaItem.Width = item.Width;
                if (item.Height > 0) vm.MediaItem.Height = item.Height;
                if (item.FrameRate > 0) vm.MediaItem.FrameRate = item.FrameRate;
                if (!string.IsNullOrWhiteSpace(item.VideoCodec)) vm.MediaItem.VideoCodec = item.VideoCodec;
                if (!string.IsNullOrWhiteSpace(item.AudioCodec)) vm.MediaItem.AudioCodec = item.AudioCodec;
                if (item.FileSize > 0) vm.MediaItem.FileSize = item.FileSize;
            }
            vm.RefreshDisplay();
            playlistRowMatched = true;
            break;
        }

        UpdateActiveMarker();
        UpdateNextItem();
        if (playlistRowMatched)
        {
            UpdatePlaylistTotals();
            if (prevTotalDuration > TimeSpan.Zero && _cachedPlaylistTotalDuration != prevTotalDuration)
            {
                ScheduleDebouncedPlaylistSave();
            }
        }
        else
        {
            UpdatePredictedAirTimes();
            UpdatePlayoutStatusHud();
        }
        UpdatePlaceholder();
        _lastHudSecond = -1;
        _lastAudioPeakDb = double.NaN;

        var mediaInfo = item.Width > 0 && item.Height > 0
            ? $"{item.Width}x{item.Height} @ {item.FrameRate:F0}fps"
            : "Audio";
        StatusText = isCuedHold
            ? $"CUED (READY): {item.Name} ({mediaInfo})"
            : $"ON AIR: {item.Name} ({mediaInfo})";
    }

    public async Task InitializeFromPersistenceAsync()
    {
        if (_persistence == null) return;

        try
        {
            var settings = await _persistence.GetChannelSettingsAsync();
            var modeSpec = VideoModeCatalog.Resolve(settings.VideoMode);
            if (_cgEngine != null)
            {
                await _cgEngine.InitializeAsync(modeSpec.Width, modeSpec.Height, modeSpec.FrameRate, modeSpec.IsInterlaced);
            }
            SetOutputVideoModeSilently(settings.VideoMode);

            if (!string.IsNullOrWhiteSpace(settings.MediaRootPath))
            {
                WatchFolderPath = settings.MediaRootPath;
                if (Directory.Exists(settings.MediaRootPath))
                {
                    await ScanWatchFolderAsync();
                }
            }

            var allPlaylists = await _persistence.GetAllPlaylistsAsync();
            RefreshPlaylistLists(allPlaylists.Select(p => p.Name));

            var mainPlaylist = await _persistence.LoadOrCreatePlaylistAsync(CurrentPlaylistName);
            ApplyLoadedPlaylist(mainPlaylist);
            if (!SavedPlaylistNames.Contains(mainPlaylist.Name))
            {
                SavedPlaylistNames.Add(mainPlaylist.Name);
                RefreshFillerPlaylistOptions();
            }

            var templates = await _persistence.GetCgTemplatesAsync();
            CgPresets.Clear();
            foreach (var t in templates) CgPresets.Add(t);
            SelectedCgPreset = CgPresets.FirstOrDefault();

            var outSettings = await _persistence.GetOrCreateOutputSettingsAsync();
            SelectedOutputScreenIndex = outSettings.ScreenIndex;

            var opUser = await _persistence.GetOrCreateOperatorLockSettingsAsync();
            HasOperatorPin = !string.IsNullOrEmpty(opUser.PasswordHash);
            IsOperatorLocked = opUser.IsActive;

            var schedules = await _persistence.GetScheduleEntriesAsync();
            ScheduleEntries.Clear();
            foreach (var s in schedules) ScheduleEntries.Add(s);
            if (_scheduler != null)
            {
                await _scheduler.LoadScheduleAsync(ScheduleEntries);
                await _scheduler.StartAsync();
            }

            await RefreshAsRunLogsAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Persistence initialization note: {ex.Message}";
        }
    }

    private void ApplyLoadedPlaylist(Playlist playlist)
    {
        PlaylistItems.Clear();
        _hasAnchoredClipEnd = false;
        _pausedFrozenClipEnd = null;
        _rundownAnchorStart = playlist.Items.Any() ? TruncateToWholeSecond(DateTime.Now) : null;

        int idx = 0;
        var optSpec = VideoModeCatalog.Resolve(SelectedOutputVideoMode);
        foreach (var pi in playlist.Items.OrderBy(i => i.Order))
        {
            if (pi.MediaItem == null) continue;
            var vm = new PlaylistItemViewModel(
                pi.MediaItem,
                idx++,
                pi.Transition,
                pi.TransitionDuration,
                pi.CGTemplateId,
                pi.CGTemplate?.Name,
                pi.FixedStartTime);
            PlaylistItems.Add(vm);
            _optimizer?.Enqueue(pi.MediaItem, optSpec);
        }
        CurrentPlaylistName = playlist.Name;
        LoopPlaylist = playlist.Loop;
        AutoPlayNext = playlist.AutoPlayNext;
        UpdatePlaylistTotals();
        UpdatePredictedAirTimes();
        _ = SyncEnginePlaylistAsync();
        UpdatePlaceholder();
        _ = BackfillMediaTelemetryAsync(PlaylistItems.ToList());
    }

    partial void OnVolumeChanged(double value)
    {
        var clamped = Math.Clamp(value, 0.0, 1.0);
        _playbackEngine.Volume = clamped;
        VolumePercentDisplay = $"{Math.Round(clamped * 100):0}%";
    }

    partial void OnIsMutedChanged(bool value) => _playbackEngine.IsMuted = value;

    partial void OnLoopPlaylistChanged(bool value)
    {
        if (_playbackEngine is FFmpegPlaybackEngine eng) eng.LoopPlaylist = value;
        UpdatePredictedAirTimes();
        UpdateNextItem();
        ScheduleDebouncedPlaylistSave();
    }

    partial void OnLoopClipChanged(bool value)
    {
        if (_playbackEngine is FFmpegPlaybackEngine eng) eng.LoopClip = value;
    }

    partial void OnAutoPlayNextChanged(bool value)
    {
        if (_playbackEngine is FFmpegPlaybackEngine eng) eng.AutoPlayNext = value;
        ScheduleDebouncedPlaylistSave();
    }

    public Action<bool, string?>? AutoFillPreferencesChanged { get; set; }

    public void ApplyPersistedFillerSettings(bool autoFillEnabled, string? fillerPlaylistName)
    {
        AutoFillEnabled = autoFillEnabled;
        if (!string.IsNullOrWhiteSpace(fillerPlaylistName) && FillerPlaylistOptions.Contains(fillerPlaylistName))
        {
            SelectedFillerPlaylistName = fillerPlaylistName;
        }
    }

    partial void OnAutoFillEnabledChanged(bool value)
    {
        if (_scheduler != null)
        {
            _scheduler.EnableAutoFill(value, Guid.Empty);
        }
        AutoFillPreferencesChanged?.Invoke(value, SelectedFillerPlaylistName);
    }

    partial void OnSelectedFillerPlaylistNameChanged(string value)
    {
        AutoFillPreferencesChanged?.Invoke(AutoFillEnabled, value);
    }

    partial void OnSelectedItemChanged(PlaylistItemViewModel? value)
    {
        if (value == null) return;
        _suppressSelectedSync = true;
        try
        {
            SelectedClipGainDb = value.MediaItem.AudioGainDb;
            SelectedClipTransition = value.Transition;
            SelectedClipAudioTrack = value.MediaItem.AudioTrack;
            UpdateTrimDisplay(value.MediaItem);
        }
        finally
        {
            _suppressSelectedSync = false;
        }
    }

    partial void OnSelectedOutputVideoModeChanged(DeckLinkVideoMode value)
    {
        if (_suppressOutputModeSync) return;
        _ = ApplyOutputVideoModeAsync(value);
    }

    public void SetOutputVideoModeSilently(DeckLinkVideoMode mode)
    {
        _suppressOutputModeSync = true;
        try
        {
            SelectedOutputVideoMode = mode;
        }
        finally
        {
            _suppressOutputModeSync = false;
        }
        RefreshOutputStatuses();
    }

    public async Task ApplyOutputVideoModeAsync(DeckLinkVideoMode mode)
    {
        if (SelectedOutputVideoMode != mode)
        {
            SetOutputVideoModeSilently(mode);
        }

        var spec = VideoModeCatalog.Resolve(mode);
        if (_cgEngine != null)
        {
            await _cgEngine.InitializeAsync(spec.Width, spec.Height, spec.FrameRate, spec.IsInterlaced);
        }

        if (_outputDevice != null)
        {
            await _outputDevice.InitializeAsync(new ChannelSettings { VideoMode = mode });
        }

        if (OutputVideoModeChangedRequested != null)
        {
            await OutputVideoModeChangedRequested(mode);
        }
        else if (_persistence != null)
        {
            try
            {
                var settings = await _persistence.GetChannelSettingsAsync();
                settings.VideoMode = mode;
                await _persistence.SaveChannelSettingsAsync(settings);
            }
            catch { }
        }

        if (_ndiOutput != null && PlaybackState == PlaybackState.Stopped)
        {
            _ndiOutput.SendBlackFrame(spec.Width, spec.Height, spec.FrameRate, spec.IsInterlaced);
        }

        _deckLinkOutput?.SetVideoMode(mode);

        RefreshOutputStatuses();
        StatusText = $"Output Canvas: {spec.DisplayName}";
    }

    partial void OnSelectedClipGainDbChanged(double value)
    {
        if (_suppressSelectedSync || SelectedItem == null) return;
        SelectedItem.MediaItem.AudioGainDb = Math.Clamp(value, -24.0, 18.0);
        ScheduleDebouncedPlaylistSave();
    }

    partial void OnSelectedClipTransitionChanged(TransitionType value)
    {
        if (_suppressSelectedSync || SelectedItem == null) return;
        SelectedItem.Transition = value;
        _ = SyncEnginePlaylistAsync();
        ScheduleDebouncedPlaylistSave();
    }

    partial void OnSelectedClipAudioTrackChanged(AudioTrackSelection value)
    {
        if (_suppressSelectedSync || SelectedItem == null) return;
        SelectedItem.MediaItem.AudioTrack = value;
        _ = SyncEnginePlaylistAsync();
        ScheduleDebouncedPlaylistSave();
    }

    partial void OnLibrarySearchQueryChanged(string value) => ApplyLibraryFilter();

    partial void OnIsAutoLoudnessEnabledChanged(bool value)
    {
        if (_playbackEngine is FFmpegPlaybackEngine eng)
        {
            eng.AutoLoudnessNormalization = value;
            eng.TargetLoudnessLufs = TargetLoudnessLufs;
            StatusText = value
                ? $"Audio Auto-LUFS Normalization ON (Target: {TargetLoudnessLufs:0} LUFS)"
                : "Audio Auto-LUFS Normalization OFF";
        }
    }

    partial void OnTargetLoudnessLufsChanged(double value)
    {
        if (_playbackEngine is FFmpegPlaybackEngine eng)
        {
            eng.TargetLoudnessLufs = value;
        }
    }

    partial void OnIsSoftLimiterEnabledChanged(bool value)
    {
        if (_playbackEngine is FFmpegPlaybackEngine eng)
        {
            eng.EnableSoftLimiter = value;
        }
    }

    public void SetMainWindowMinimized(bool isMinimized)
    {
        if (_outputDevice != null)
        {
            _outputDevice.IsMainWindowMinimized = isMinimized;
        }
    }

    partial void OnIsFullscreenOutputActiveChanged(bool value)
    {
        if (_outputDevice != null)
        {
            _outputDevice.IsFullscreenActive = value;
        }
        FullscreenOutputRequested?.Invoke(value, SelectedOutputScreenIndex);
        StatusText = value
            ? $"Fullscreen Program Output active on Display {SelectedOutputScreenIndex + 1}."
            : "Fullscreen Program Output closed.";
    }

    partial void OnIsOperatorLockedChanged(bool value)
    {
        OperatorLockLabel = value ? "LOCKED" : "UNLOCKED";
    }

    partial void OnIsSubtitlesEnabledChanged(bool value)
    {
        if (_cgEngine != null)
        {
            _cgEngine.IsSubtitlesEnabled = value;
            if (!value) _cgEngine.ActiveSubtitleText = null;
        }
    }

    partial void OnIsTickerFeedLiveChanged(bool value)
    {
        if (value)
        {
            if (string.IsNullOrWhiteSpace(TickerSourceLocation))
            {
                TickerFeedStatus = "Enter RSS URL or file path first";
                return;
            }
            _ = SyncTickerFeedAsync();
            _tickerFeed.StartPolling(TickerSourceType, TickerSourceLocation, TimeSpan.FromSeconds(30), text => RunOnUi(() =>
            {
                TickerText = text;
                IsTickerEnabled = true;
                TickerFeedStatus = $"Live sync ({DateTime.Now:HH:mm:ss})";
            }));
        }
        else
        {
            _tickerFeed.StopPolling();
            TickerFeedStatus = "Live feed paused";
        }
    }

    partial void OnIsWatchFolderEnabledChanged(bool value)
    {
        if (_watchFolder == null)
        {
            WatchStatusDisplay = "Watch Folder service unavailable";
            return;
        }
        if (value)
        {
            if (string.IsNullOrWhiteSpace(WatchFolderPath) || !Directory.Exists(WatchFolderPath))
            {
                WatchStatusDisplay = "Select a valid folder first";
                return;
            }
            _watchFolder.StartWatching(WatchFolderPath);
            WatchStatusDisplay = $"Watching: {WatchFolderPath}";
        }
        else
        {
            _watchFolder.StopWatching();
            WatchStatusDisplay = "Watch Folder: Paused";
        }
    }

    // CG Property Sync
    partial void OnIsLogoEnabledChanged(bool value) { if (!_suppressCgSync && _cgEngine != null) _cgEngine.IsLogoEnabled = value; }
    partial void OnLogoCornerChanged(BugCorner value) { if (!_suppressCgSync && _cgEngine != null) _cgEngine.LogoCorner = value; }
    partial void OnLogoOpacityChanged(double value) { if (!_suppressCgSync && _cgEngine != null) _cgEngine.LogoOpacity = value; }
    partial void OnIsClockOverlayEnabledChanged(bool value) { if (!_suppressCgSync && _cgEngine != null) _cgEngine.IsClockEnabled = value; }
    partial void OnClockOverlayFormatChanged(string value) { if (!_suppressCgSync && _cgEngine != null) _cgEngine.ClockFormat = value; }
    partial void OnIsLowerThirdEnabledChanged(bool value) { if (!_suppressCgSync && _cgEngine != null) _cgEngine.IsLowerThirdEnabled = value; }
    partial void OnLowerThirdTitleChanged(string value) { if (!_suppressCgSync && _cgEngine != null) _cgEngine.LowerThirdTitle = value; }
    partial void OnLowerThirdSubtitleChanged(string value) { if (!_suppressCgSync && _cgEngine != null) _cgEngine.LowerThirdSubtitle = value; }
    partial void OnIsTickerEnabledChanged(bool value) { if (!_suppressCgSync && _cgEngine != null) _cgEngine.IsTickerEnabled = value; }
    partial void OnTickerTextChanged(string value) { if (!_suppressCgSync && _cgEngine != null) _cgEngine.TickerText = value; }
    partial void OnTickerSpeedChanged(double value) { if (!_suppressCgSync && _cgEngine != null) _cgEngine.TickerSpeedPixelsPerSec = value; }

    private void RunOnUi(Action action)
    {
        if (_dispatcher == null || _dispatcher.CheckAccess())
        {
            action();
        }
        else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
        {
            _dispatcher.BeginInvoke(action);
        }
    }

    public void RefreshOutputStatuses()
    {
        if (_audioOutput is NAudioOutput nAudio)
        {
            IsAudioSupported = true;
            AudioStatusLabel = nAudio.StatusMessage;
        }
        else
        {
            AudioStatusLabel = "Audio: Program Meter Active";
        }

        if (_ndiOutput != null)
        {
            IsNdiAvailable = _ndiOutput.IsAvailable;
            IsNdiEnabled = _ndiOutput.IsEnabled;
            NdiStatusLabel = _ndiOutput.IsEnabled
                ? $"NDI ON: \"{_ndiOutput.SourceName}\""
                : (_ndiOutput.IsAvailable ? "NDI: OFF" : "NDI: No Runtime");
        }
        else
        {
            IsNdiAvailable = false;
            IsNdiEnabled = false;
            NdiStatusLabel = "NDI: Inactive";
        }

        if (_deckLinkOutput != null)
        {
            IsDeckLinkAvailable = _deckLinkOutput.IsAvailable;
            IsDeckLinkEnabled = _deckLinkOutput.IsEnabled;
            SelectedDeckLinkDeviceIndex = _deckLinkOutput.SelectedDeviceIndex;
            DeckLinkStatusLabel = _deckLinkOutput.IsEnabled
                ? $"DeckLink ON: {_deckLinkOutput.ActiveDeviceName}"
                : (_deckLinkOutput.IsAvailable ? $"DeckLink Ready: {_deckLinkOutput.ActiveDeviceName}" : "DeckLink: Not Detected");
            DeckLinkMenuHeader = _deckLinkOutput.IsAvailable
                ? $"Send via DeckLink ({_deckLinkOutput.ActiveDeviceName})"
                : "Send via DeckLink (Not Detected)";

            var devices = _deckLinkOutput.DetectedDevices;
            if (!DetectedDeckLinkDevices.SequenceEqual(devices))
            {
                DetectedDeckLinkDevices.Clear();
                foreach (var d in devices) DetectedDeckLinkDevices.Add(d);
            }
        }
        else
        {
            IsDeckLinkAvailable = false;
            IsDeckLinkEnabled = false;
            DeckLinkStatusLabel = "DeckLink: Not Detected";
            DeckLinkMenuHeader = "Send via DeckLink (Not Detected)";
        }

        OnPropertyChanged(nameof(IsDeckLinkOutputChecked));
        OnPropertyChanged(nameof(DetectedDeckLinkBusyStates));

        var spec = VideoModeCatalog.Resolve(SelectedOutputVideoMode);
        OutputVideoFormatHud = spec.ShortCode;
        var activeOutputs = string.Empty;
        if (_ndiOutput?.IsEnabled == true) activeOutputs += "NDI+";
        if (_deckLinkOutput?.IsEnabled == true) activeOutputs += "SDI+";

        if (_cgEngine != null)
        {
            OutputModeLabel = $"OUTPUT: {activeOutputs}PREVIEW ({spec.ShortCode})";
        }
        else
        {
            OutputModeLabel = $"OUTPUT: {activeOutputs}SIMULATED ({spec.ShortCode})";
        }
    }

    public void ToggleNdi()
    {
        if (_ndiOutput == null) return;
        if (!_ndiOutput.IsAvailable && !_ndiOutput.Initialize())
        {
            RefreshOutputStatuses();
            StatusText = _ndiOutput.StatusMessage;
            if (NdiRuntimeMissingPromptRequested != null)
            {
                _ = NdiRuntimeMissingPromptRequested();
            }
            return;
        }
        _ndiOutput.SetEnabled(!_ndiOutput.IsEnabled);
        RefreshOutputStatuses();
        StatusText = _ndiOutput.StatusMessage;
    }

    public bool IsDeckLinkOutputChecked
    {
        get => IsDeckLinkEnabled;
        set => SetDeckLinkEnabled(value);
    }

    public IReadOnlyList<bool> DetectedDeckLinkBusyStates =>
        _deckLinkOutput?.DetectedDeviceBusyStates ?? Array.Empty<bool>();

    /// <summary>
    /// Queries DeckLink devices away from the UI thread so opening the Tools menu never blocks on COM
    /// enumeration. Callers may await this to rebuild menus once the results have been applied.
    /// </summary>
    public Task RefreshDeckLinkDevicesAsync()
    {
        var output = _deckLinkOutput;
        if (output == null) return Task.CompletedTask;

        // Coalesce overlapping calls (e.g. the Tools submenu and the DeckLink port submenu both open).
        if (_deckLinkRefreshTask is { IsCompleted: false }) return _deckLinkRefreshTask;

        _deckLinkRefreshTask = RefreshDeckLinkDevicesCoreAsync(output);
        return _deckLinkRefreshTask;
    }

    private async Task RefreshDeckLinkDevicesCoreAsync(IDeckLinkOutputService output)
    {
        try
        {
            await Task.Run(output.RefreshDevices).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("DeckLinkOutput", "DeckLink device refresh failed.", ex);
        }

        await RunOnUiAsync(RefreshOutputStatuses).ConfigureAwait(false);
    }

    public void ToggleDeckLink() => SetDeckLinkEnabled(!IsDeckLinkEnabled);

    public void SetDeckLinkEnabled(bool enabled)
    {
        if (_deckLinkOutput == null) return;
        if (enabled && !_deckLinkOutput.IsAvailable && !_deckLinkOutput.Initialize(SelectedOutputVideoMode, SelectedDeckLinkDeviceIndex))
        {
            RefreshOutputStatuses();
            StatusText = _deckLinkOutput.StatusMessage;
            return;
        }
        _deckLinkOutput.SetEnabled(enabled);
        DeckLinkPreferencesChanged?.Invoke(_deckLinkOutput.IsEnabled, _deckLinkOutput.SelectedDeviceIndex);
        RefreshOutputStatuses();
        StatusText = _deckLinkOutput.StatusMessage;
    }

    public void SelectDeckLinkDevice(int index)
    {
        if (_deckLinkOutput == null) return;
        if (_deckLinkOutput.SelectDevice(index))
        {
            SelectedDeckLinkDeviceIndex = index;
            DeckLinkPreferencesChanged?.Invoke(_deckLinkOutput.IsEnabled, index);
        }
        RefreshOutputStatuses();
        StatusText = _deckLinkOutput.StatusMessage;
    }

    public async Task SeekToSecondsAsync(double seconds)
    {
        if (!CanSeek) return;
        var targetPos = TimeSpan.FromSeconds(Math.Clamp(seconds, 0.0, DurationSeconds));
        await _playbackEngine.SeekAsync(targetPos);
        Position = targetPos;
        _hasAnchoredClipEnd = false;
        _pausedFrozenClipEnd = null;
        UpdatePredictedAirTimes();
        UpdatePlayoutStatusHud();
    }

    private void UpdateWallClockAndCountdown()
    {
        WallClockDisplay = DateTime.Now.ToString("HH:mm:ss");
        SampleCpuUsage();
        if (_scheduler != null)
        {
            var nowUtc = DateTime.UtcNow;
            DateTime? soonest = null;
            string? soonestName = null;
            foreach (var entry in ScheduleEntries.Where(e => e.IsActive))
            {
                var next = _scheduler.GetNextTriggerUtc(entry, nowUtc);
                if (next.HasValue && (!soonest.HasValue || next.Value < soonest.Value))
                {
                    soonest = next;
                    soonestName = entry.Name;
                }
            }

            if (soonest.HasValue)
            {
                var rem = soonest.Value - nowUtc;
                if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
                ScheduleCountdownDisplay = $"Next: {soonestName} in {rem:hh\\:mm\\:ss}";
            }
            else
            {
                ScheduleCountdownDisplay = "No Upcoming Schedule";
            }
        }
    }

    private void UpdatePlaceholder()
    {
        if (PlaybackState == PlaybackState.Playing || PlaybackState == PlaybackState.Paused)
        {
            if (CurrentItem != null && CurrentItem.MediaType == MediaType.Audio)
            {
                IsPreviewPlaceholderVisible = true;
                PlaceholderMessage = $"AUDIO ONLY\n{CurrentItem.Name}";
            }
            else
            {
                IsPreviewPlaceholderVisible = false;
            }
        }
        else
        {
            IsPreviewPlaceholderVisible = CurrentItem == null;
            PlaceholderMessage = PlaylistItems.Count == 0
                ? "NO MEDIA QUEUED\nImport files, live NDI/camera inputs, or drag media here"
                : "PGM STANDBY\nSelect an item and press PLAY or CUE";
        }
    }

    private void UpdateStatusForState(PlaybackState state)
    {
        switch (state)
        {
            case PlaybackState.Playing:
                StatusText = CurrentItem != null ? $"ON AIR: {CurrentItem.Name}" : "Playing";
                break;
            case PlaybackState.Paused:
                StatusText = CurrentItem != null ? $"PAUSED / CUED: {CurrentItem.Name}" : "Paused";
                break;
            case PlaybackState.Stopped:
                StatusText = "Playout Stopped [Queue Preserved]";
                break;
        }
    }

    private void ApplyPendingPositionOnUi()
    {
        Interlocked.Exchange(ref _positionUiScheduled, 0);
        var e = Interlocked.Exchange(ref _pendingPositionArgs, null);
        if (e == null) return;

        Position = e.Position;
        if (!e.Clip.HasValidOutPoint &&
            !IsLiveOrStreamUri(e.Clip.FilePath) &&
            e.Position.TotalSeconds > DurationSeconds)
        {
            DurationSeconds = Math.Max(DurationSeconds, e.Position.TotalSeconds);
        }
        if (!IsUserSeeking)
        {
            PositionSeconds = Math.Clamp(e.Position.TotalSeconds, 0.0, Math.Max(0.1, DurationSeconds));
        }

        int wholeSec = (int)Math.Max(0, e.Position.TotalSeconds);
        bool formatText = wholeSec != _lastHudSecond || PlaybackState != PlaybackState.Playing;
        if (formatText)
        {
            _lastHudSecond = wholeSec;
            PositionDisplay = e.Position.ToString(@"hh\:mm\:ss");

            var endBound = Duration > TimeSpan.Zero ? Duration : e.Clip.Duration;
            if (endBound < TimeSpan.Zero) endBound = TimeSpan.Zero;
            if (endBound <= TimeSpan.Zero && IsLiveOrStreamUri(e.Clip.FilePath))
            {
                RemainingDisplay = "LIVE";
            }
            else
            {
                var elapsedWithinClip = e.Position - e.Clip.InPoint;
                if (elapsedWithinClip < TimeSpan.Zero) elapsedWithinClip = TimeSpan.Zero;
                var rem = endBound - elapsedWithinClip;
                if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
                RemainingDisplay = "-" + rem.ToString(@"hh\:mm\:ss");
            }
        }

        UpdatePlayoutStatusHud(recomputeSummary: false, formatText: formatText);

        var uiNow = DateTime.UtcNow;
        if (!_hasAnchoredClipEnd ||
            ((uiNow - _lastPredictedTimeRefreshUtc) >= TimeSpan.FromSeconds(3) && NeedsActiveEndReanchor()))
        {
            _lastPredictedTimeRefreshUtc = uiNow;
            UpdatePredictedAirTimes();
        }

        if (_crashRecovery != null &&
            PlaybackState == PlaybackState.Playing &&
            (uiNow - _lastCheckpointUtc) >= TimeSpan.FromSeconds(2))
        {
            _lastCheckpointUtc = uiNow;
            var activeIdx = FindActivePlaylistIndex();
            if (activeIdx >= 0)
            {
                var plName = CurrentPlaylistName;
                var clipPath = e.Clip.FilePath;
                var pos = e.Position;
                _ = Task.Run(() => _crashRecovery.SaveCheckpoint(plName, activeIdx, clipPath, pos, wasPlaying: true));
            }
        }
    }

    private void ApplyPendingAudioLevelOnUi()
    {
        Interlocked.Exchange(ref _audioLevelUiScheduled, 0);
        var levels = Interlocked.Exchange(ref _pendingAudioLevelArgs, null);
        if (levels == null) return;

        LeftAudioLevel = levels.LeftNormalized;
        RightAudioLevel = levels.RightNormalized;
        double peakDb = Math.Max(levels.LeftDb, levels.RightDb);
        if (peakDb <= -59.5)
        {
            if (!double.IsNegativeInfinity(_lastAudioPeakDb))
            {
                _lastAudioPeakDb = double.NegativeInfinity;
                AudioPeakDbDisplay = "-∞ dB";
            }
        }
        else if (double.IsNaN(_lastAudioPeakDb) || double.IsNegativeInfinity(_lastAudioPeakDb) || Math.Abs(peakDb - _lastAudioPeakDb) >= 0.2)
        {
            _lastAudioPeakDb = peakDb;
            AudioPeakDbDisplay = $"{peakDb:F1} dB";
        }
    }

    private void SampleCpuUsage()
    {
        try
        {
            var nowUtc = DateTime.UtcNow;
            _currentProcess.Refresh();
            var totalProc = _currentProcess.TotalProcessorTime;
            if (_lastCpuSampleUtc != DateTime.MinValue)
            {
                var wallMs = (nowUtc - _lastCpuSampleUtc).TotalMilliseconds;
                if (wallMs >= 1000)
                {
                    var cpuMs = (totalProc - _lastCpuProcessorTime).TotalMilliseconds;
                    double pct = (cpuMs / (wallMs * Math.Max(1, Environment.ProcessorCount))) * 100.0;
                    int rounded = (int)Math.Round(Math.Clamp(pct, 0.0, 100.0));
                    CpuUsageDisplay = $"CPU Usage : {rounded}%";
                    _lastCpuSampleUtc = nowUtc;
                    _lastCpuProcessorTime = totalProc;
                }
            }
            else
            {
                _lastCpuSampleUtc = nowUtc;
                _lastCpuProcessorTime = totalProc;
            }
        }
        catch
        {
            // Ignore counter read failures under constrained sandboxes
        }
    }

    private void UpdateActiveMarker()
    {
        int activeIdx = -1;
        PlaylistItemViewModel? activeVm = null;
        for (int i = 0; i < PlaylistItems.Count; i++)
        {
            var vm = PlaylistItems[i];
            vm.IsPlaying = CurrentItem != null && vm.MediaItem.Id == CurrentItem.Id;
            vm.IsCuedNext = !vm.IsPlaying && NextItem != null && vm.MediaItem.Id == NextItem.Id;
            if (vm.IsPlaying && activeIdx < 0)
            {
                activeIdx = i;
                activeVm = vm;
            }
        }

        bool hasActivePlayback = activeIdx >= 0 && CurrentItem != null;
        for (int i = 0; i < PlaylistItems.Count; i++)
        {
            var vm = PlaylistItems[i];
            vm.IsPlayed = hasActivePlayback && i < activeIdx && !vm.IsPlaying && !vm.IsCuedNext;
        }

        if (activeVm == null)
        {
            _lastFollowedItemId = Guid.Empty;
        }
        else if (FollowOnAirRow && _lastFollowedItemId != activeVm.MediaItem.Id)
        {
            _lastFollowedItemId = activeVm.MediaItem.Id;
            FollowOnAirRequested?.Invoke(this, activeVm);
        }
    }

    private void UpdateNextItem()
    {
        if (CurrentItem == null || PlaylistItems.Count == 0)
        {
            NextItem = null;
            UpdateActiveMarker();
            UpdatePlayoutStatusHud();
            return;
        }

        var activeIndex = -1;
        for (int i = 0; i < PlaylistItems.Count; i++)
        {
            if (PlaylistItems[i].MediaItem.Id == CurrentItem.Id)
            {
                activeIndex = i;
                break;
            }
        }

        if (activeIndex >= 0 && activeIndex + 1 < PlaylistItems.Count)
        {
            NextItem = PlaylistItems[activeIndex + 1].MediaItem;
        }
        else if (LoopPlaylist && PlaylistItems.Count > 0)
        {
            NextItem = PlaylistItems[0].MediaItem;
        }
        else
        {
            NextItem = null;
        }

        UpdateActiveMarker();
        UpdatePlayoutStatusHud();
    }

    private void UpdatePlaylistTotals()
    {
        var total = TimeSpan.Zero;
        foreach (var vm in PlaylistItems)
        {
            if (vm.MediaItem.IsValid)
            {
                total += vm.ToPlaylistItem().EffectiveDuration;
            }
        }
        PlaylistTotalDisplay = $"{total:hh\\:mm\\:ss} ({PlaylistItems.Count} item{(PlaylistItems.Count == 1 ? "" : "s")})";
        RefreshSelectedSummary();
        UpdatePredictedAirTimes();
        UpdatePlayoutStatusHud();
    }

    private void UpdatePlayoutStatusHud(bool recomputeSummary = true, bool formatText = true)
    {
        int totalCount = PlaylistItems.Count;

        if (recomputeSummary || _cachedActiveSlotIndex >= totalCount || _cachedNextSlotIndex >= totalCount)
        {
            _cachedActiveSlotIndex = FindActivePlaylistIndex();

            var totalDur = TimeSpan.Zero;
            var elapsedBefore = TimeSpan.Zero;
            int nextIdx = -1;
            var nextId = NextItem?.Id;

            for (int i = 0; i < totalCount; i++)
            {
                var vm = PlaylistItems[i];
                if (nextId.HasValue && nextIdx < 0 && vm.MediaItem.Id == nextId.Value)
                {
                    nextIdx = i;
                }
                if (!vm.MediaItem.IsValid) continue;
                var eff = vm.EffectiveDuration;
                totalDur += eff;
                if (_cachedActiveSlotIndex >= 0 && i < _cachedActiveSlotIndex)
                {
                    elapsedBefore += eff;
                }
            }

            _cachedPlaylistTotalDuration = totalDur;
            _cachedElapsedBeforeActive = elapsedBefore;
            _cachedNextSlotIndex = nextIdx;

            if (NextItem != null && nextIdx >= 0)
            {
                CuedHudText = $"Cued: ({nextIdx + 1}/{totalCount}) {NextItem.Name}";
            }
            else if (CurrentItem == null && totalCount > 0)
            {
                CuedHudText = $"Cued: (1/{totalCount}) {PlaylistItems[0].MediaItem.Name}";
            }
            else
            {
                CuedHudText = "Cued: (None)";
            }
        }

        int activeIdx = _cachedActiveSlotIndex;
        var totalDuration = _cachedPlaylistTotalDuration;
        var elapsedBeforeActive = _cachedElapsedBeforeActive;

        var elapsedInClip = TimeSpan.Zero;
        if (CurrentItem != null)
        {
            var effClipDur = Duration > TimeSpan.Zero
                ? Duration
                : (CurrentItem.HasValidOutPoint && CurrentItem.OutPoint > CurrentItem.InPoint
                    ? CurrentItem.OutPoint - CurrentItem.InPoint
                    : CurrentItem.Duration);

            var rawElapsed = Position - CurrentItem.InPoint;
            if (rawElapsed > TimeSpan.Zero) elapsedInClip = rawElapsed;

            var remInClip = effClipDur > elapsedInClip ? effClipDur - elapsedInClip : TimeSpan.Zero;
            ClipProgressRatio = effClipDur > TimeSpan.Zero
                ? Math.Clamp(elapsedInClip.TotalSeconds / effClipDur.TotalSeconds, 0.0, 1.0)
                : 0.0;

            if (formatText || recomputeSummary)
            {
                string slotText = activeIdx >= 0 ? $"{activeIdx + 1}/{totalCount}" : $"--/{totalCount}";
                PlayingHudTitle = $"Playing: {CurrentItem.Name}";
                PlayingHudCounterAndTime = effClipDur <= TimeSpan.Zero && IsLiveOrStreamUri(CurrentItem.FilePath)
                    ? $"({slotText}) {FormatHudDuration(elapsedInClip)} / LIVE"
                    : $"({slotText}) {FormatHudDuration(elapsedInClip)} / {FormatHudDuration(remInClip)}";
            }
        }
        else
        {
            ClipProgressRatio = 0.0;
            if (formatText || recomputeSummary)
            {
                PlayingHudTitle = "Standby: Ready for Playout";
                PlayingHudCounterAndTime = $"(--/{totalCount}) 00:00:00 / 00:00:00";
            }
        }

        var elapsedPlaylist = elapsedBeforeActive + elapsedInClip;
        if (elapsedPlaylist > totalDuration) elapsedPlaylist = totalDuration;
        var remainingPlaylist = totalDuration > elapsedPlaylist ? totalDuration - elapsedPlaylist : TimeSpan.Zero;

        PlaylistProgressRatio = totalDuration > TimeSpan.Zero
            ? Math.Clamp(elapsedPlaylist.TotalSeconds / totalDuration.TotalSeconds, 0.0, 1.0)
            : 0.0;

        if (formatText || recomputeSummary)
        {
            PlaylistHudText = $"Playlist: {FormatHudDuration(totalDuration)} / {FormatHudDuration(remainingPlaylist)}";
            PlaylistElapsedTotalBadge = $"{FormatHudDuration(elapsedPlaylist)} / {FormatHudDuration(totalDuration)}";

            if (totalCount > 0 && _computedPlaylistEndLocal == null)
            {
                UpdatePredictedAirTimes();
            }
            DateTime playlistEndLocal = _computedPlaylistEndLocal ?? (TruncateToWholeSecond(DateTime.Now) + remainingPlaylist);
            PlaylistEndTimeHudText = totalCount > 0
                ? $"Playlist End Time: {playlistEndLocal:HH:mm:ss}"
                : "Playlist End Time: --:--:--";
        }
    }

    private static string FormatHudDuration(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private void UpdateTrimDisplay(MediaItem item)
    {
        SelectedTrimDisplay = item.HasValidOutPoint && item.OutPoint > item.InPoint
            ? $"In {item.InPoint:mm\\:ss} → Out {item.OutPoint:mm\\:ss} ({item.OutPoint - item.InPoint:mm\\:ss})"
            : (item.InPoint > TimeSpan.Zero ? $"In {item.InPoint:mm\\:ss} → End" : "Trim: Full Clip");
    }

    private Playlist BuildCurrentDomainPlaylist()
    {
        return new Playlist
        {
            Name = CurrentPlaylistName,
            Loop = LoopPlaylist,
            AutoPlayNext = AutoPlayNext,
            Items = PlaylistItems.Select(vm => vm.ToPlaylistItem()).ToList()
        };
    }

    private async Task SyncEnginePlaylistAsync()
    {
        var playlist = BuildCurrentDomainPlaylist();

        if (_playbackEngine is FFmpegPlaybackEngine ffmpegEngine &&
            (PlaybackState != PlaybackState.Stopped || CurrentItem != null))
        {
            ffmpegEngine.UpdatePlaylist(playlist);
            return;
        }

        await _playbackEngine.LoadPlaylistAsync(playlist);
    }

    private async Task PersistPlaylistSafeAsync()
    {
        await FlushPendingPlaylistSaveAsync();
    }

    private void ScheduleDebouncedPlaylistSave(int delayMs = 350)
    {
        if (_persistence == null) return;

        _hasPendingPlaylistSave = true;
        _saveDebounceCts?.Cancel();
        _saveDebounceCts?.Dispose();
        var cts = new CancellationTokenSource();
        _saveDebounceCts = cts;

        _ = DebounceSaveWorkerAsync(cts.Token, delayMs);
    }

    private async Task DebounceSaveWorkerAsync(CancellationToken token, int delayMs)
    {
        try
        {
            await Task.Delay(delayMs, token);
            if (!token.IsCancellationRequested)
            {
                await FlushPendingPlaylistSaveAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer edit or explicit flush
        }
        catch (Exception ex)
        {
            AppLog.Warn("Persistence", "Debounced playlist save failed.", ex);
        }
    }

    public async Task FlushPendingPlaylistSaveAsync()
    {
        _saveDebounceCts?.Cancel();
        _saveDebounceCts?.Dispose();
        _saveDebounceCts = null;
        _hasPendingPlaylistSave = false;

        if (_persistence == null) return;

        List<PlaylistItem>? itemsSnapshot = null;
        string playlistName = "Main Rundown";
        bool loop = false;
        bool autoPlayNext = true;

        await RunOnUiAsync(() =>
        {
            itemsSnapshot = PlaylistItems.Select(vm => vm.ToPlaylistItem()).ToList();
            playlistName = CurrentPlaylistName;
            loop = LoopPlaylist;
            autoPlayNext = AutoPlayNext;
        }).ConfigureAwait(false);

        if (itemsSnapshot != null)
        {
            await SaveSnapshotCoreAsync(playlistName, itemsSnapshot, loop, autoPlayNext).ConfigureAwait(false);
        }
    }

    private async Task SaveSnapshotCoreAsync(
        string playlistName,
        IReadOnlyList<PlaylistItem> itemsSnapshot,
        bool loop,
        bool autoPlayNext)
    {
        if (_persistence == null) return;

        await _persistGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _persistence.SavePlaylistAsync(playlistName, itemsSnapshot, loop, autoPlayNext).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Persistence", "Failed persisting active playlist.", ex);
        }
        finally
        {
            _persistGate.Release();
        }
    }

    public async Task SaveCurrentPlaylistAsync()
    {
        await PersistPlaylistSafeAsync();
        if (_persistence != null)
        {
            var all = await _persistence.GetAllPlaylistsAsync();
            RefreshPlaylistLists(all.Select(p => p.Name));
        }
        StatusText = $"Saved playlist '{CurrentPlaylistName}' ({PlaylistItems.Count} items).";
    }

    public async Task CreatePlaylistAsync()
    {
        var name = string.IsNullOrWhiteSpace(NewPlaylistNameInput)
            ? $"Rundown {SavedPlaylistNames.Count + 1}"
            : NewPlaylistNameInput.Trim();
        NewPlaylistNameInput = string.Empty;

        CurrentPlaylistName = name;
        PlaylistItems.Clear();
        UpdatePlaylistTotals();
        UpdatePlaceholder();

        if (_persistence != null)
        {
            await _persistence.SavePlaylistAsync(name, Array.Empty<PlaylistItem>(), LoopPlaylist, AutoPlayNext);
            var all = await _persistence.GetAllPlaylistsAsync();
            RefreshPlaylistLists(all.Select(p => p.Name));
        }
        else if (!SavedPlaylistNames.Contains(name))
        {
            SavedPlaylistNames.Add(name);
            RefreshFillerPlaylistOptions();
        }
        StatusText = $"Created & switched to playlist '{name}'.";
    }

    public async Task DeleteCurrentPlaylistAsync()
    {
        if (!CheckUnlocked("delete playlist")) return;
        if (string.Equals(CurrentPlaylistName, "Main Rundown", StringComparison.OrdinalIgnoreCase))
        {
            StatusText = "Cannot delete default 'Main Rundown' playlist.";
            return;
        }
        var toDelete = CurrentPlaylistName;
        if (_persistence != null)
        {
            await _persistence.DeletePlaylistAsync(toDelete);
            var all = await _persistence.GetAllPlaylistsAsync();
            RefreshPlaylistLists(all.Select(p => p.Name));
            var main = await _persistence.LoadOrCreatePlaylistAsync("Main Rundown");
            ApplyLoadedPlaylist(main);
        }
        else
        {
            SavedPlaylistNames.Remove(toDelete);
            CurrentPlaylistName = SavedPlaylistNames.FirstOrDefault() ?? "Main Rundown";
            PlaylistItems.Clear();
            RefreshFillerPlaylistOptions();
        }
        StatusText = $"Deleted playlist '{toDelete}'. Switched to '{CurrentPlaylistName}'.";
    }

    public async Task LoadSelectedPlaylistByNameAsync()
    {
        if (_persistence == null || string.IsNullOrWhiteSpace(CurrentPlaylistName)) return;
        var loaded = await _persistence.LoadOrCreatePlaylistAsync(CurrentPlaylistName);
        ApplyLoadedPlaylist(loaded);
        StatusText = $"Loaded playlist '{loaded.Name}' ({PlaylistItems.Count} items).";
    }

    public async Task PlayAsync()
    {
        if (PlaylistItems.Count == 0 && CurrentItem == null)
        {
            StatusText = "Cannot Play: Playlist is empty. Please add media files.";
            return;
        }

        if (PlaybackState == PlaybackState.Paused)
        {
            await _playbackEngine.PlayAsync();
            return;
        }

        if (CurrentItem == null)
        {
            var targetVm = SelectedItem ?? PlaylistItems.FirstOrDefault();
            if (targetVm != null)
            {
                var playlist = BuildCurrentDomainPlaylist();
                if (_playbackEngine is FFmpegPlaybackEngine ffmpegEngine)
                {
                    ffmpegEngine.UpdatePlaylist(playlist);
                }
                else
                {
                    await _playbackEngine.LoadPlaylistAsync(playlist);
                }
                var index = PlaylistItems.IndexOf(targetVm);
                await _playbackEngine.SeekToItemAsync(index);
                return;
            }
        }

        await _playbackEngine.PlayAsync();
    }

    /// <summary>
    /// Broadcast Cue-and-Hold: loads frame 0 into Preview + NDI standby and waits for PLAY/TAKE.
    /// </summary>
    public async Task CueHoldSelectedAsync()
    {
        var target = SelectedItem ?? PlaylistItems.FirstOrDefault();
        if (target == null)
        {
            StatusText = "Select an item in the playlist to cue.";
            return;
        }

        var playlist = BuildCurrentDomainPlaylist();
        if (_playbackEngine is FFmpegPlaybackEngine ffmpegEngine)
        {
            ffmpegEngine.UpdatePlaylist(playlist);
            var index = PlaylistItems.IndexOf(target);
            await ffmpegEngine.CueItemAsync(index);
        }
        else
        {
            await CueSelectedAsync();
        }
    }

    public async Task CueSelectedAsync()
    {
        if (SelectedItem == null)
        {
            StatusText = "Select an item in the playlist to cue.";
            return;
        }

        await SyncEnginePlaylistAsync();
        var index = PlaylistItems.IndexOf(SelectedItem);
        await _playbackEngine.SeekToItemAsync(index);
    }

    public async Task PauseAsync()
    {
        if (PlaybackState == PlaybackState.Playing)
        {
            await _playbackEngine.PauseAsync();
            StatusText = "PAUSED on air";
        }
    }

    public async Task StopAsync()
    {
        if (!CheckUnlocked("STOP on-air output")) return;
        await _playbackEngine.StopAsync();
        Position = TimeSpan.Zero;
        PositionSeconds = 0.0;
        CanSeek = false;
        LeftAudioLevel = 0.0;
        RightAudioLevel = 0.0;
        AudioPeakDbDisplay = "-∞ dB";
        PositionDisplay = "00:00:00";
        RemainingDisplay = "-00:00:00";
        CurrentItem = null;
        _hasAnchoredClipEnd = false;
        _pausedFrozenClipEnd = null;
        _rundownAnchorStart = PlaylistItems.Count > 0 ? TruncateToWholeSecond(DateTime.Now) : null;
        UpdateActiveMarker();
        UpdatePredictedAirTimes();
        UpdatePlayoutStatusHud();
        UpdatePlaceholder();
        _crashRecovery?.MarkCleanShutdown();
        StatusText = "Playout stopped. Playlist preserved.";
    }

    public async Task NextAsync() => await _playbackEngine.NextAsync();
    public async Task PreviousAsync() => await _playbackEngine.PreviousAsync();

    public async Task AddMediaAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import Broadcast Media Files",
            Filter = "All Supported Media|*.mp4;*.mov;*.wmv;*.avi;*.mkv;*.m4v;*.mpg;*.mpeg;*.ts;*.mp3;*.wav;*.aac;*.m4a;*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff|" +
                     "Video Files (*.mp4, *.mov, *.wmv, *.avi, *.mkv, *.m4v, *.ts)|*.mp4;*.mov;*.wmv;*.avi;*.mkv;*.m4v;*.mpg;*.mpeg;*.ts|" +
                     "Audio Files (*.mp3, *.wav, *.aac, *.m4a)|*.mp3;*.wav;*.aac;*.m4a|" +
                     "Image Files (*.png, *.jpg, *.bmp, *.gif, *.webp, *.tif)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff|" +
                     "All Files (*.*)|*.*",
            Multiselect = true
        };

        if (dialog.ShowDialog() == true)
        {
            await ImportFilesAsync(dialog.FileNames);
        }
    }

    private int ResolveInsertionIndex()
    {
        var anchor = GetTargetItems().LastOrDefault();
        if (anchor != null)
        {
            int idx = PlaylistItems.IndexOf(anchor);
            if (idx >= 0) return idx + 1;
        }
        return PlaylistItems.Count;
    }

    private int InsertAtCursor(PlaylistItemViewModel vm, int insertIndex)
    {
        int clamped = Math.Clamp(insertIndex, 0, PlaylistItems.Count);
        PlaylistItems.Insert(clamped, vm);
        return clamped + 1;
    }

    public Task ImportFilesAsync(IEnumerable<string> filePaths)
        => ImportFilesAsync(filePaths, insertAtIndex: null);

    public async Task ImportFilesAsync(IEnumerable<string> filePaths, int? insertAtIndex)
    {
        var expandedMediaFiles = new List<string>();
        var playlistFiles = new List<string>();

        foreach (var entry in filePaths)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            if (Directory.Exists(entry))
            {
                try
                {
                    expandedMediaFiles.AddRange(
                        Directory.EnumerateFiles(entry, "*.*", SearchOption.AllDirectories)
                            .Where(MediaScannerService.IsSupportedExtension)
                            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
                }
                catch { }
                continue;
            }

            if (File.Exists(entry) && IsPlaylistFileExtension(entry))
            {
                playlistFiles.Add(entry);
            }
            else if (File.Exists(entry))
            {
                expandedMediaFiles.Add(entry);
            }
        }

        foreach (var playlistFile in playlistFiles)
        {
            await ImportXmlFromFileAsync(playlistFile);
        }

        if (expandedMediaFiles.Count == 0) return;

        int addedCount = 0;
        int failedCount = 0;
        string? lastError = null;
        int insertIndex = insertAtIndex.HasValue
            ? Math.Clamp(insertAtIndex.Value, 0, PlaylistItems.Count)
            : ResolveInsertionIndex();

        bool showProgress = expandedMediaFiles.Count > 1;
        if (showProgress)
        {
            IsScanningBatch = true;
            BatchScanProgressPercent = 0;
            BatchScanLabel = $"Scanning 0/{expandedMediaFiles.Count}...";
            StatusText = $"Scanning {expandedMediaFiles.Count} media files...";
        }

        try
        {
            var progress = showProgress
                ? new Progress<(int Completed, int Total, string FileName)>(p =>
                {
                    BatchScanProgressPercent = p.Total > 0 ? (int)Math.Round(p.Completed * 100.0 / p.Total) : 0;
                    BatchScanLabel = $"Scan {p.Completed}/{p.Total}";
                    StatusText = $"Scanning ({p.Completed}/{p.Total}): {p.FileName}";
                })
                : null;

            IReadOnlyList<MediaItem> scannedItems = _scanner != null
                ? await _scanner.ScanBatchAsync(expandedMediaFiles, analyzeLoudness: true, progress: progress)
                : Array.Empty<MediaItem>();

            var optSpec = VideoModeCatalog.Resolve(SelectedOutputVideoMode);
            foreach (var item in scannedItems)
            {
                if (item.IsCorrupt)
                {
                    failedCount++;
                    lastError = $"Failed to import '{item.Name}': {item.ErrorMessage ?? "Unreadable media"}";
                    continue;
                }

                var vm = new PlaylistItemViewModel(item, insertIndex);
                insertIndex = InsertAtCursor(vm, insertIndex);
                addedCount++;
                _optimizer?.Enqueue(item, optSpec);
            }
        }
        catch (Exception ex)
        {
            failedCount++;
            lastError = $"Batch import failed: {ex.Message}";
            AppLog.Warn("Import", "Batch media scan encountered an error.", ex);
        }
        finally
        {
            IsScanningBatch = false;
            BatchScanProgressPercent = 0;
            BatchScanLabel = string.Empty;
        }

        ReorderIndices();
        UpdatePlaylistTotals();
        UpdateNextItem();
        await SyncEnginePlaylistAsync();
        await PersistPlaylistSafeAsync();

        StatusText = failedCount > 0
            ? (addedCount > 0 ? $"Imported {addedCount} file(s), {failedCount} failed: {lastError}" : lastError!)
            : $"Imported {addedCount} file(s). Total items: {PlaylistItems.Count}.";
        UpdatePlaceholder();
    }

    public async Task AddLiveSourceAsync()
    {
        if (AddLiveSourceDialogRequested == null)
        {
            StatusText = "Live Input dialog handler is not registered.";
            return;
        }
        var selection = await AddLiveSourceDialogRequested();
        if (selection == null) return;

        var item = new MediaItem
        {
            Name = selection.Name,
            FilePath = selection.Uri,
            MediaType = selection.MediaType,
            Duration = selection.OptionalDuration ?? TimeSpan.Zero,
            OutPoint = selection.OptionalDuration ?? TimeSpan.Zero,
            HasValidOutPoint = selection.OptionalDuration.HasValue && selection.OptionalDuration.Value > TimeSpan.Zero,
            Width = 1920,
            Height = 1080,
            FrameRate = 25.0,
            VideoCodec = selection.Uri.StartsWith("ndi://", StringComparison.OrdinalIgnoreCase)
                ? "NDI-Live"
                : (selection.Uri.StartsWith("cam://", StringComparison.OrdinalIgnoreCase) ? "MF-Capture" : "Stream-Live")
        };

        int insertIndex = ResolveInsertionIndex();
        InsertAtCursor(new PlaylistItemViewModel(item, insertIndex), insertIndex);
        ReorderIndices();
        UpdatePlaylistTotals();
        UpdateNextItem();
        await SyncEnginePlaylistAsync();
        await PersistPlaylistSafeAsync();
        UpdatePlaceholder();
        StatusText = $"Added live source '{item.Name}' ({item.FilePath}).";
    }

    public static bool IsLiveOrStreamUri(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return path.StartsWith("ndi://", StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith("cam://", StringComparison.OrdinalIgnoreCase) ||
               FfmpegStreamDecoder.IsStreamUri(path);
    }

    public void AddTestPattern()
    {
        var item = new MediaItem
        {
            Name = "[SMPTE Color Bars Test Pattern]",
            FilePath = TestPatternDecoder.SmpteBarsUri,
            MediaType = MediaType.LiveInput,
            Duration = TimeSpan.FromMinutes(10),
            Width = 1920,
            Height = 1080,
            FrameRate = 25.0,
            VideoCodec = "SMPTE-Bars",
            AudioCodec = null
        };

        int insertIndex = ResolveInsertionIndex();
        var vm = new PlaylistItemViewModel(item, insertIndex);
        InsertAtCursor(vm, insertIndex);

        ReorderIndices();
        UpdatePlaylistTotals();
        UpdateNextItem();
        _ = SyncEnginePlaylistAsync();
        ScheduleDebouncedPlaylistSave();

        StatusText = "Added SMPTE 75% Color Bars test pattern to queue.";
        UpdatePlaceholder();
    }

    public void SetSelectedItems(IEnumerable<PlaylistItemViewModel> items)
    {
        _selectedItems.Clear();
        if (items != null)
        {
            var seen = new HashSet<PlaylistItemViewModel>();
            foreach (var item in items)
            {
                if (item != null && PlaylistItems.Contains(item) && seen.Add(item))
                {
                    _selectedItems.Add(item);
                }
            }
            _selectedItems.Sort((a, b) => a.Index.CompareTo(b.Index));
        }

        RefreshSelectedSummary();
    }

    private void RefreshSelectedSummary()
    {
        for (int i = _selectedItems.Count - 1; i >= 0; i--)
        {
            if (!PlaylistItems.Contains(_selectedItems[i]))
            {
                _selectedItems.RemoveAt(i);
            }
        }

        SelectedItemsCount = _selectedItems.Count;
        if (SelectedItemsCount <= 1)
        {
            SelectedCountBadge = string.Empty;
            SelectedSummaryTooltip = string.Empty;
            return;
        }

        var selectedDur = TimeSpan.Zero;
        bool hasLive = false;
        foreach (var vm in _selectedItems)
        {
            if (IsUnboundedLiveItem(vm))
            {
                hasLive = true;
            }
            else if (vm.MediaItem.IsValid)
            {
                selectedDur += vm.EffectiveDuration;
            }
        }

        string durText = FormatHudDuration(selectedDur);
        if (hasLive)
        {
            durText += " + LIVE";
        }

        SelectedCountBadge = $"{SelectedItemsCount} SELECTED • {durText}";
        int totalMins = (int)selectedDur.TotalMinutes;
        SelectedSummaryTooltip = $"{SelectedItemsCount} clips selected — Combined duration: {durText} ({totalMins}m {selectedDur.Seconds:D2}s)";
    }

    private List<PlaylistItemViewModel> GetTargetItems()
    {
        var targets = _selectedItems
            .Where(i => PlaylistItems.Contains(i))
            .OrderBy(i => i.Index)
            .ToList();

        if (targets.Count == 0 && SelectedItem != null && PlaylistItems.Contains(SelectedItem))
        {
            targets.Add(SelectedItem);
        }

        return targets;
    }

    public async Task RemoveMediaAsync()
    {
        if (!CheckUnlocked("remove playlist item")) return;
        var targets = GetTargetItems();
        if (targets.Count == 0) return;

        var wasActive = CurrentItem != null && targets.Any(t => t.MediaItem.Id == CurrentItem.Id);
        foreach (var target in targets)
        {
            PlaylistItems.Remove(target);
        }

        _selectedItems.Clear();
        SelectedItemsCount = 0;
        SelectedCountBadge = string.Empty;

        ReorderIndices();
        UpdatePlaylistTotals();

        if (wasActive)
        {
            if (PlaylistItems.Count > 0)
            {
                await SyncEnginePlaylistAsync();
                await _playbackEngine.NextAsync();
            }
            else
            {
                await StopAsync();
            }
        }
        else
        {
            await SyncEnginePlaylistAsync();
        }

        await PersistPlaylistSafeAsync();
        UpdateNextItem();
        UpdatePlaceholder();
        StatusText = targets.Count == 1
            ? $"Removed item: {targets[0].MediaItem.Name}"
            : $"Removed {targets.Count} selected items.";
    }

    public void CopySelectedMedia()
    {
        var targets = GetTargetItems();
        if (targets.Count == 0)
        {
            StatusText = "Select one or more clips to copy.";
            return;
        }

        StoreClipboardEntries(targets, preserveFixedStart: false);
        StatusText = targets.Count == 1
            ? $"Copied '{targets[0].MediaItem.Name}' to clipboard (Ctrl+V to paste)."
            : $"Copied {targets.Count} clips to clipboard (Ctrl+V to paste).";
    }

    public async Task CutSelectedMediaAsync()
    {
        if (!CheckUnlocked("cut playlist item")) return;
        var targets = GetTargetItems();
        if (targets.Count == 0)
        {
            StatusText = "Select one or more clips to cut.";
            return;
        }

        StoreClipboardEntries(targets, preserveFixedStart: true);
        int count = targets.Count;
        string firstName = targets[0].MediaItem.Name;
        await RemoveMediaAsync();
        StatusText = count == 1
            ? $"Cut '{firstName}' to clipboard (Ctrl+V to paste)."
            : $"Cut {count} clips to clipboard (Ctrl+V to paste).";
    }

    public Task PasteMediaAsync()
    {
        if (!CheckUnlocked("paste playlist item")) return Task.CompletedTask;
        if (_clipboardItems.Count == 0)
        {
            StatusText = "Clipboard is empty. Copy or Cut a clip first (Ctrl+C / Ctrl+X).";
            return Task.CompletedTask;
        }

        return InsertClonedEntriesAsync(_clipboardItems, "Pasted");
    }

    public Task DuplicateSelectedMediaAsync()
    {
        if (!CheckUnlocked("duplicate playlist item")) return Task.CompletedTask;
        var targets = GetTargetItems();
        if (targets.Count == 0)
        {
            StatusText = "Select one or more clips to duplicate.";
            return Task.CompletedTask;
        }

        var entries = targets.Select(t => CreateClipboardEntry(t, preserveFixedStart: false)).ToList();
        return InsertClonedEntriesAsync(entries, "Duplicated");
    }

    private void StoreClipboardEntries(IReadOnlyList<PlaylistItemViewModel> targets, bool preserveFixedStart)
    {
        _clipboardItems.Clear();
        foreach (var target in targets)
        {
            _clipboardItems.Add(CreateClipboardEntry(target, preserveFixedStart));
        }
        ClipboardCount = _clipboardItems.Count;
        HasClipboardItems = _clipboardItems.Count > 0;
    }

    private static PlaylistClipboardEntry CreateClipboardEntry(PlaylistItemViewModel source, bool preserveFixedStart)
    {
        var clonedMedia = source.MediaItem.Clone();
        clonedMedia.Id = Guid.NewGuid();
        return new PlaylistClipboardEntry(
            clonedMedia,
            source.Transition,
            source.TransitionDuration,
            source.CgTemplateId,
            source.CgTemplateName,
            preserveFixedStart ? source.FixedStartTime : null);
    }

    private async Task InsertClonedEntriesAsync(IReadOnlyList<PlaylistClipboardEntry> entries, string actionVerb)
    {
        if (entries.Count == 0) return;

        int insertIndex = ResolveInsertionIndex();
        int landingSlot = insertIndex + 1;
        var inserted = new List<PlaylistItemViewModel>(entries.Count);

        foreach (var entry in entries)
        {
            var mediaCopy = entry.Media.Clone();
            mediaCopy.Id = Guid.NewGuid();
            var vm = new PlaylistItemViewModel(
                mediaCopy,
                insertIndex,
                entry.Transition,
                entry.TransitionDuration,
                entry.CgTemplateId,
                entry.CgTemplateName,
                entry.FixedStartTime);
            insertIndex = InsertAtCursor(vm, insertIndex);
            inserted.Add(vm);
        }

        ReorderIndices();
        UpdatePlaylistTotals();
        UpdateNextItem();
        await SyncEnginePlaylistAsync();
        await PersistPlaylistSafeAsync();
        UpdatePlaceholder();

        if (inserted.Count > 0)
        {
            SelectedItem = inserted[0];
            SetSelectedItems(inserted);
        }

        StatusText = inserted.Count == 1
            ? $"{actionVerb} '{inserted[0].MediaItem.Name}' at slot #{landingSlot}."
            : $"{actionVerb} {inserted.Count} clips starting at slot #{landingSlot}.";
    }

    public void MoveUp()
    {
        if (!CheckUnlocked("reorder playlist")) return;
        var targets = GetTargetItems();
        if (targets.Count == 0) return;

        var indices = targets.Select(t => PlaylistItems.IndexOf(t)).Where(i => i >= 0).OrderBy(i => i).ToList();
        if (indices.Count == 0 || indices[0] == 0) return;

        foreach (var idx in indices)
        {
            PlaylistItems.Move(idx, idx - 1);
        }

        ReorderIndices();
        UpdatePredictedAirTimes();
        _ = SyncEnginePlaylistAsync();
        ScheduleDebouncedPlaylistSave();
        UpdateNextItem();
    }

    public void MoveDown()
    {
        if (!CheckUnlocked("reorder playlist")) return;
        var targets = GetTargetItems();
        if (targets.Count == 0) return;

        var indices = targets.Select(t => PlaylistItems.IndexOf(t)).Where(i => i >= 0).OrderByDescending(i => i).ToList();
        if (indices.Count == 0 || indices[0] >= PlaylistItems.Count - 1) return;

        foreach (var idx in indices)
        {
            PlaylistItems.Move(idx, idx + 1);
        }

        ReorderIndices();
        UpdatePredictedAirTimes();
        _ = SyncEnginePlaylistAsync();
        ScheduleDebouncedPlaylistSave();
        UpdateNextItem();
    }

    public bool MoveSelectedToPosition(int targetPositionOneBased)
    {
        var targets = GetTargetItems();
        if (targets.Count == 0 || PlaylistItems.Count < 2) return false;
        int clampedSlotIndex = Math.Clamp(targetPositionOneBased - 1, 0, PlaylistItems.Count - 1);
        return MoveItemsToSlot(targets, clampedSlotIndex);
    }

    public bool MoveItemsToSlot(IReadOnlyList<PlaylistItemViewModel> targets, int targetSlotIndex)
    {
        if (!CheckUnlocked("reorder playlist")) return false;
        if (targets.Count == 0 || PlaylistItems.Count < 2) return false;

        var validSet = targets.Where(PlaylistItems.Contains).ToHashSet();
        if (validSet.Count == 0) return false;

        int clampedTarget = Math.Clamp(targetSlotIndex, 0, PlaylistItems.Count - 1);
        var moved = new List<PlaylistItemViewModel>(validSet.Count);
        var remaining = new List<PlaylistItemViewModel>(PlaylistItems.Count - validSet.Count);
        int movedAtOrBeforeTarget = 0;
        int firstOrigIndex = int.MaxValue;

        for (int i = 0; i < PlaylistItems.Count; i++)
        {
            var item = PlaylistItems[i];
            if (validSet.Contains(item))
            {
                moved.Add(item);
                if (i < firstOrigIndex) firstOrigIndex = i;
                if (i <= clampedTarget) movedAtOrBeforeTarget++;
            }
            else
            {
                remaining.Add(item);
            }
        }

        int insertAt = clampedTarget > firstOrigIndex
            ? Math.Clamp(clampedTarget - movedAtOrBeforeTarget + 1, 0, remaining.Count)
            : Math.Clamp(clampedTarget, 0, remaining.Count);

        var reordered = new List<PlaylistItemViewModel>(PlaylistItems.Count);
        reordered.AddRange(remaining.Take(insertAt));
        reordered.AddRange(moved);
        reordered.AddRange(remaining.Skip(insertAt));

        bool changed = false;
        for (int i = 0; i < reordered.Count; i++)
        {
            if (!ReferenceEquals(PlaylistItems[i], reordered[i]))
            {
                changed = true;
                int currentIdx = PlaylistItems.IndexOf(reordered[i]);
                PlaylistItems.Move(currentIdx, i);
            }
        }

        if (!changed) return false;

        ReorderIndices();
        UpdatePredictedAirTimes();
        _ = SyncEnginePlaylistAsync();
        ScheduleDebouncedPlaylistSave();
        UpdateNextItem();

        SelectedItem = moved[0];
        SetSelectedItems(moved);

        var landingSlot = moved[0].DisplayNumber;
        StatusText = moved.Count == 1
            ? $"Moved '{moved[0].MediaItem.Name}' to #{landingSlot}."
            : $"Moved {moved.Count} selected items starting at #{landingSlot}.";
        return true;
    }

    public async Task ClearPlaylistAsync()
    {
        if (!CheckUnlocked("clear playlist")) return;
        await _playbackEngine.StopAsync();
        PlaylistItems.Clear();
        CurrentItem = null;
        NextItem = null;
        Position = TimeSpan.Zero;
        PositionSeconds = 0.0;
        Duration = TimeSpan.Zero;
        DurationSeconds = 1.0;
        CanSeek = false;
        _hasAnchoredClipEnd = false;
        _pausedFrozenClipEnd = null;
        _rundownAnchorStart = null;
        _computedPlaylistEndLocal = null;
        LeftAudioLevel = 0.0;
        RightAudioLevel = 0.0;
        AudioPeakDbDisplay = "-∞ dB";
        PositionDisplay = "00:00:00";
        RemainingDisplay = "-00:00:00";
        DurationDisplay = "00:00:00";
        await SyncEnginePlaylistAsync();
        await PersistPlaylistSafeAsync();
        UpdatePlaylistTotals();
        UpdatePlaceholder();
        StatusText = "Playlist cleared completely.";
    }

    private void MarkInAtCurrentPosition()
    {
        if (!CheckUnlocked("set In-Point")) return;
        if (CurrentItem == null)
        {
            StatusText = "Start playback or cue a clip on air before marking PGM In-Point.";
            return;
        }
        if (SelectedItem != null && SelectedItem.MediaItem.Id != CurrentItem.Id)
        {
            StatusText = $"PGM playhead belongs to '{CurrentItem.Name}'. Use Trim Editor on '{SelectedItem.MediaItem.Name}' or select the on-air clip.";
            return;
        }
        var target = SelectedItem ?? PlaylistItems.FirstOrDefault(p => p.MediaItem.Id == CurrentItem.Id);
        var item = target?.MediaItem ?? CurrentItem;
        item.InPoint = Position < item.Duration ? Position : TimeSpan.Zero;
        if (item.HasValidOutPoint && item.OutPoint <= item.InPoint) item.HasValidOutPoint = false;
        UpdateTrimDisplay(item);
        UpdatePlaylistTotals();
        target?.RefreshDisplay();
        ScheduleDebouncedPlaylistSave();
        StatusText = $"Set In-Point on '{item.Name}' to {item.InPoint:hh\\:mm\\:ss}.";
    }

    private void MarkOutAtCurrentPosition()
    {
        if (!CheckUnlocked("set Out-Point")) return;
        if (CurrentItem == null)
        {
            StatusText = "Start playback or cue a clip on air before marking PGM Out-Point.";
            return;
        }
        if (SelectedItem != null && SelectedItem.MediaItem.Id != CurrentItem.Id)
        {
            StatusText = $"PGM playhead belongs to '{CurrentItem.Name}'. Use Trim Editor on '{SelectedItem.MediaItem.Name}' or select the on-air clip.";
            return;
        }
        var target = SelectedItem ?? PlaylistItems.FirstOrDefault(p => p.MediaItem.Id == CurrentItem.Id);
        var item = target?.MediaItem ?? CurrentItem;
        if (Position <= item.InPoint) return;

        PlaylistItemViewModel? continuation = null;
        if (target != null)
        {
            continuation = ApplyTrimAndSplitContinuation(target, item.InPoint, Position, true);
            _ = SyncEnginePlaylistAsync();
        }
        else
        {
            item.OutPoint = Position;
            item.HasValidOutPoint = true;
            UpdateTrimDisplay(item);
            UpdatePlaylistTotals();
        }

        ScheduleDebouncedPlaylistSave();
        StatusText = FormatTrimStatusMessage(string.Empty, item, continuation);
    }

    private void ClearSelectedTrim()
    {
        var targets = GetTargetItems();
        if (targets.Count == 0)
        {
            if (CurrentItem == null) return;
            CurrentItem.InPoint = TimeSpan.Zero;
            CurrentItem.OutPoint = TimeSpan.Zero;
            CurrentItem.HasValidOutPoint = false;
            UpdateTrimDisplay(CurrentItem);
            UpdatePlaylistTotals();
            ScheduleDebouncedPlaylistSave();
            StatusText = $"Cleared trim points on '{CurrentItem.Name}'.";
            return;
        }

        foreach (var vm in targets)
        {
            vm.MediaItem.InPoint = TimeSpan.Zero;
            vm.MediaItem.OutPoint = TimeSpan.Zero;
            vm.MediaItem.HasValidOutPoint = false;
            vm.RefreshDisplay();
        }
        UpdateTrimDisplay(targets[0].MediaItem);
        UpdatePlaylistTotals();
        _ = SyncEnginePlaylistAsync();
        ScheduleDebouncedPlaylistSave();
        StatusText = targets.Count == 1
            ? $"Cleared trim points on '{targets[0].MediaItem.Name}'."
            : $"Cleared trim points on {targets.Count} selected clips.";
    }

    private void BrowseLogoImage()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Station Bug / Channel Logo (PNG with transparency recommended)",
            Filter = "Images (*.png;*.jpg;*.bmp;*.webp)|*.png;*.jpg;*.jpeg;*.bmp;*.webp"
        };
        if (dlg.ShowDialog() == true && _cgEngine != null)
        {
            _cgEngine.SetLogoImage(dlg.FileName);
            LogoPathDisplay = Path.GetFileName(dlg.FileName);
            IsLogoEnabled = true;
            StatusText = $"Loaded station bug logo: {LogoPathDisplay}";
        }
    }

    private void ClearAllGraphics()
    {
        IsLogoEnabled = false;
        IsClockOverlayEnabled = false;
        IsLowerThirdEnabled = false;
        IsTickerEnabled = false;
        _cgEngine?.ClearAsync();
        StatusText = "Cleared all live CG overlays.";
    }

    private async Task AddScheduleEntryAsync()
    {
        if (!TimeSpan.TryParse(NewScheduleTimeInput.Trim(), out var timeOfDay))
        {
            StatusText = "Enter schedule time as HH:mm (e.g. 14:30).";
            return;
        }

        var nowLocal = DateTime.Now;
        var scheduledLocal = nowLocal.Date.Add(timeOfDay);
        if (scheduledLocal <= nowLocal && !NewScheduleRecurring)
        {
            scheduledLocal = scheduledLocal.AddDays(1);
        }

        var entry = new ScheduleEntry
        {
            Id = Guid.NewGuid(),
            Name = string.IsNullOrWhiteSpace(NewScheduleName) ? "Scheduled Event" : NewScheduleName.Trim(),
            PlaylistId = Guid.Empty,
            StartTime = scheduledLocal.ToUniversalTime(),
            ScheduleType = NewScheduleType,
            IsRecurring = NewScheduleRecurring,
            IsActive = true
        };

        if (_persistence != null)
        {
            var targetName = string.IsNullOrWhiteSpace(ScheduleTargetPlaylistName)
                ? CurrentPlaylistName
                : ScheduleTargetPlaylistName;
            var targetPl = await _persistence.LoadOrCreatePlaylistAsync(targetName);
            entry.PlaylistId = targetPl.Id;
            await _persistence.SaveScheduleEntryAsync(entry);
        }

        ScheduleEntries.Add(entry);
        if (_scheduler != null)
        {
            await _scheduler.LoadScheduleAsync(ScheduleEntries);
            await _scheduler.StartAsync();
        }
        StatusText = $"Scheduled '{entry.Name}' at {scheduledLocal:HH:mm} ({entry.ScheduleType}).";
    }

    private async Task RemoveSelectedScheduleAsync()
    {
        if (!CheckUnlocked("remove scheduled event")) return;
        if (SelectedSchedule == null) return;
        var target = SelectedSchedule;
        ScheduleEntries.Remove(target);
        if (_persistence != null) await _persistence.DeleteScheduleEntryAsync(target.Id);
        if (_scheduler != null) await _scheduler.LoadScheduleAsync(ScheduleEntries);
        StatusText = $"Removed schedule '{target.Name}'.";
    }

    private async Task CheckScheduleConflictsAsync()
    {
        if (_scheduler == null) return;
        var conflicts = (await _scheduler.CheckConflictsAsync()).ToList();
        StatusText = conflicts.Count == 0
            ? "Schedule check: No timing conflicts detected."
            : $"Schedule warning: {conflicts.Count} conflict(s) detected.";
    }

    private async Task HandleScheduledEventAsync(ScheduleEntry entry)
    {
        StatusText = $"SCHEDULE TRIGGERED ({entry.ScheduleType}): {entry.Name}";
        if (_persistence != null && entry.PlaylistId != Guid.Empty)
        {
            var all = await _persistence.GetAllPlaylistsAsync();
            var match = all.FirstOrDefault(p => p.Id == entry.PlaylistId);
            if (match != null && match.Items.Any())
            {
                ApplyLoadedPlaylist(match);
            }
        }

        if (entry.ScheduleType == ScheduleType.HardStart && PlaylistItems.Count > 0)
        {
            await _playbackEngine.SeekToItemAsync(0);
        }
        else if (PlaybackState == PlaybackState.Stopped && PlaylistItems.Count > 0)
        {
            await PlayAsync();
        }
    }

    private void InitializeJinglePads()
    {
        for (int i = 1; i <= 6; i++)
        {
            JinglePads.Add(new JinglePadViewModel(
                i,
                $"F{i}: Empty Pad",
                null,
                TriggerJinglePadAsync,
                AssignJinglePad));
        }

        try
        {
            if (File.Exists(_jinglesPath))
            {
                var saved = JsonSerializer.Deserialize<List<JingleDto>>(File.ReadAllText(_jinglesPath));
                if (saved != null)
                {
                    foreach (var s in saved)
                    {
                        var pad = JinglePads.FirstOrDefault(p => p.Index == s.Index);
                        if (pad != null && !string.IsNullOrEmpty(s.FilePath))
                        {
                            pad.FilePath = s.FilePath;
                            pad.Label = $"F{s.Index}: {Path.GetFileNameWithoutExtension(s.FilePath)}";
                        }
                    }
                }
            }
        }
        catch { }
    }

    private void AssignJinglePad(JinglePadViewModel pad)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Assign Stinger / Jingle to Pad F{pad.Index}",
            Filter = "Media & Audio|*.mp4;*.mov;*.mp3;*.wav;*.aac;*.m4a;*.png;*.jpg"
        };
        if (dlg.ShowDialog() == true)
        {
            pad.FilePath = dlg.FileName;
            pad.Label = $"F{pad.Index}: {Path.GetFileNameWithoutExtension(dlg.FileName)}";
            SaveJingles();
            StatusText = $"Assigned '{pad.Label}' to instant cart pad.";
        }
    }

    private async Task TriggerJinglePadAsync(JinglePadViewModel pad)
    {
        if (string.IsNullOrWhiteSpace(pad.FilePath) || !File.Exists(pad.FilePath))
        {
            AssignJinglePad(pad);
            return;
        }

        await ImportFilesAsync(new[] { pad.FilePath });
        await _playbackEngine.SeekToItemAsync(PlaylistItems.Count - 1);
    }

    private void SaveJingles()
    {
        try
        {
            var dir = Path.GetDirectoryName(_jinglesPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var list = JinglePads.Select(p => new JingleDto(p.Index, p.FilePath)).ToList();
            File.WriteAllText(_jinglesPath, JsonSerializer.Serialize(list));
        }
        catch { }
    }

    private async Task HandleHotkeyAsync(string action)
    {
        switch (action)
        {
            case "PlayPause":
                if (PlaybackState == PlaybackState.Playing) await PauseAsync();
                else await PlayAsync();
                break;
            case "Play": await PlayAsync(); break;
            case "Cue": await CueHoldSelectedAsync(); break;
            case "Stop": await StopAsync(); break;
            case "Next": await NextAsync(); break;
            case "Mute": IsMuted = !IsMuted; break;
            case "MarkIn": MarkInAtCurrentPosition(); break;
            case "MarkOut": MarkOutAtCurrentPosition(); break;
            case "Jingle1": await TriggerJinglePadAsync(JinglePads[0]); break;
            case "Jingle2": await TriggerJinglePadAsync(JinglePads[1]); break;
            case "Jingle3": await TriggerJinglePadAsync(JinglePads[2]); break;
            case "Jingle4": await TriggerJinglePadAsync(JinglePads[3]); break;
        }
    }

    private async Task RefreshAsRunLogsAsync()
    {
        if (_playLogger == null) return;
        var logs = await _playLogger.GetLogsAsync(DateTime.UtcNow.AddDays(-7), DateTime.UtcNow.AddDays(1));
        AsRunLogs.Clear();
        foreach (var l in logs) AsRunLogs.Add(l);
    }

    private async Task ExportLogsCsvAsync()
    {
        if (_playLogger == null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export As-Run Report (CSV)",
            Filter = "CSV File (*.csv)|*.csv",
            FileName = $"InstaStream_AsRun_{DateTime.Now:yyyyMMdd}.csv"
        };
        if (dlg.ShowDialog() == true)
        {
            var bytes = await _playLogger.ExportCsvAsync(DateTime.UtcNow.AddDays(-30), DateTime.UtcNow.AddDays(1));
            await File.WriteAllBytesAsync(dlg.FileName, bytes);
            StatusText = $"Exported As-Run CSV log to '{Path.GetFileName(dlg.FileName)}'.";
        }
    }

    private async Task ExportLogsPdfAsync()
    {
        if (_playLogger == null) return;
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Proof-of-Play Certificate (PDF)",
            Filter = "PDF Document (*.pdf)|*.pdf",
            FileName = $"InstaStream_ProofOfPlay_{DateTime.Now:yyyyMMdd}.pdf"
        };
        if (dlg.ShowDialog() == true)
        {
            var bytes = await _playLogger.ExportPdfAsync(DateTime.UtcNow.AddDays(-30), DateTime.UtcNow.AddDays(1));
            await File.WriteAllBytesAsync(dlg.FileName, bytes);
            StatusText = $"Exported Proof-of-Play PDF report to '{Path.GetFileName(dlg.FileName)}'.";
        }
    }

    private async Task ExportM3uAsync()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Playlist (.m3u)",
            Filter = "M3U Playlist (*.m3u)|*.m3u",
            FileName = $"{CurrentPlaylistName}.m3u"
        };
        if (dlg.ShowDialog() == true)
        {
            await PlayoutPersistenceService.ExportM3uAsync(dlg.FileName, PlaylistItems.Select(vm => vm.MediaItem));
            StatusText = $"Exported M3U playlist to '{Path.GetFileName(dlg.FileName)}'.";
        }
    }

    private async Task ImportM3uAsync()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import Playlist (.m3u / .m3u8)",
            Filter = "M3U Playlists (*.m3u;*.m3u8)|*.m3u;*.m3u8"
        };
        if (dlg.ShowDialog() == true)
        {
            var paths = await PlayoutPersistenceService.ReadM3uPathsAsync(dlg.FileName);
            await ImportFilesAsync(paths);
        }
    }

    public async Task ExportXmlAsync()
    {
        string? filePath = null;
        if (SaveXmlDialogRequested != null)
        {
            filePath = SaveXmlDialogRequested();
        }
        else
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Save Rundown Playlist (.xml)",
                Filter = "Broadcast XML Rundown (*.xml)|*.xml|All Files (*.*)|*.*",
                FileName = $"{CurrentPlaylistName}.xml",
                DefaultExt = ".xml"
            };
            if (dlg.ShowDialog() == true)
            {
                filePath = dlg.FileName;
            }
        }

        if (string.IsNullOrWhiteSpace(filePath)) return;
        await SaveXmlToFileAsync(filePath);
    }

    public async Task SaveXmlToFileAsync(string filePath)
    {
        var playlist = BuildCurrentDomainPlaylist();
        var presetMap = CgPresets.ToDictionary(p => p.Id, p => p);
        foreach (var item in playlist.Items)
        {
            if (item.CGTemplateId.HasValue && item.CGTemplate == null && presetMap.TryGetValue(item.CGTemplateId.Value, out var tpl))
            {
                item.CGTemplate = tpl;
            }
        }

        await PlaylistXmlSerializer.SaveAsync(filePath, playlist);
        StatusText = $"Saved XML rundown ({PlaylistItems.Count} clip(s)) to '{Path.GetFileName(filePath)}'.";
    }

    private static readonly string[] PlaylistImportExtensions = { ".xml", ".ply", ".m3u", ".m3u8" };

    public static bool IsPlaylistFileExtension(string? path)
    {
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) &&
               Array.Exists(PlaylistImportExtensions, e => e.Equals(ext, StringComparison.OrdinalIgnoreCase));
    }

    public async Task ImportXmlAsync()
    {
        string? filePath = null;
        if (OpenXmlDialogRequested != null)
        {
            filePath = OpenXmlDialogRequested();
        }
        else
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Import Playlist (.xml, .ply, .m3u)",
                Filter = "All Supported Playlists (*.xml;*.ply;*.m3u;*.m3u8)|*.xml;*.ply;*.m3u;*.m3u8|" +
                         "Broadcast XML Rundown (*.xml)|*.xml|" +
                         "PlayBox / AirBox Playlist (*.ply)|*.ply|" +
                         "M3U Playlist (*.m3u;*.m3u8)|*.m3u;*.m3u8|" +
                         "All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true)
            {
                filePath = dlg.FileName;
            }
        }

        if (string.IsNullOrWhiteSpace(filePath)) return;
        await ImportXmlFromFileAsync(filePath);
    }

    public async Task ImportXmlFromFileAsync(string filePath)
    {
        try
        {
            bool wasEmpty = PlaylistItems.Count == 0;
            var (loaded, embeddedTemplates) = await PlaylistXmlSerializer.LoadAsync(filePath);

            // Resolve embedded CG templates into CgPresets + persistence
            var idMap = new Dictionary<Guid, CGTemplate>();
            foreach (var tpl in embeddedTemplates)
            {
                var resolved = CgPresets.FirstOrDefault(p =>
                    string.Equals(p.Name, tpl.Name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(p.JsonData, tpl.JsonData, StringComparison.Ordinal));

                if (resolved == null)
                {
                    if (_persistence != null)
                    {
                        resolved = await _persistence.SaveCgTemplateAsync(tpl.Name, tpl.JsonData, tpl.Description);
                    }
                    else
                    {
                        resolved = tpl;
                    }

                    var dupByName = CgPresets.FirstOrDefault(p => string.Equals(p.Name, resolved.Name, StringComparison.OrdinalIgnoreCase));
                    if (dupByName != null) CgPresets.Remove(dupByName);
                    CgPresets.Add(resolved);
                }

                idMap[tpl.Id] = resolved;
            }

            int insertIndex = ResolveInsertionIndex();
            int importedCount = 0;
            int missingCount = 0;

            foreach (var item in loaded.Items.OrderBy(i => i.Order))
            {
                if (item.MediaItem == null) continue;

                var media = item.MediaItem;
                bool missing = !IsLiveOrStreamUri(media.FilePath) && !File.Exists(media.FilePath);
                media.IsMissing = missing;
                if (missing)
                {
                    missingCount++;
                }
                else if (NeedsTelemetryProbe(media))
                {
                    try
                    {
                        using var dec = _decoderFactory.CreateDecoder(media.FilePath);
                        var meta = await dec.ReadMetadataAsync(media.FilePath);
                        if (meta.Duration > TimeSpan.Zero && media.Duration <= TimeSpan.Zero) media.Duration = meta.Duration;
                        if (meta.Width > 0) media.Width = meta.Width;
                        if (meta.Height > 0) media.Height = meta.Height;
                        if (meta.FrameRate > 0) media.FrameRate = meta.FrameRate;
                        if (!string.IsNullOrWhiteSpace(meta.VideoCodec)) media.VideoCodec = meta.VideoCodec;
                        if (!string.IsNullOrWhiteSpace(meta.AudioCodec)) media.AudioCodec = meta.AudioCodec;
                        if (meta.FileSize > 0) media.FileSize = meta.FileSize;
                    }
                    catch { }
                }

                Guid? cgId = item.CGTemplateId;
                string cgName = item.CGTemplate?.Name ?? string.Empty;
                if (cgId.HasValue && idMap.TryGetValue(cgId.Value, out var savedTpl))
                {
                    cgId = savedTpl.Id;
                    cgName = savedTpl.Name;
                }

                var vm = new PlaylistItemViewModel(media, insertIndex, item.Transition, item.TransitionDuration, cgId, cgName, item.FixedStartTime);
                insertIndex = InsertAtCursor(vm, insertIndex);
                importedCount++;
            }

            if (wasEmpty)
            {
                LoopPlaylist = loaded.Loop;
                AutoPlayNext = loaded.AutoPlayNext;
            }

            ReorderIndices();
            UpdatePlaylistTotals();
            UpdateNextItem();
            await SyncEnginePlaylistAsync();
            await PersistPlaylistSafeAsync();
            UpdatePlaceholder();

            StatusText = missingCount > 0
                ? $"Imported {importedCount} clip(s) from '{Path.GetFileName(filePath)}' ({missingCount} missing highlighted red)."
                : $"Imported {importedCount} clip(s) from '{Path.GetFileName(filePath)}'.";
        }
        catch (Exception ex)
        {
            StatusText = $"Failed to import playlist: {ex.Message}";
        }
    }

    public void SyncPropertiesFromCgEngine()
    {
        if (_cgEngine == null) return;
        _suppressCgSync = true;
        try
        {
            IsLogoEnabled = _cgEngine.IsLogoEnabled;
            LogoCorner = _cgEngine.LogoCorner;
            LogoOpacity = _cgEngine.LogoOpacity;
            LogoPathDisplay = string.IsNullOrWhiteSpace(_cgEngine.LogoImagePath)
                ? "(No Logo Selected)"
                : Path.GetFileName(_cgEngine.LogoImagePath);
            IsClockOverlayEnabled = _cgEngine.IsClockEnabled;
            ClockOverlayFormat = _cgEngine.ClockFormat;
            IsLowerThirdEnabled = _cgEngine.IsLowerThirdEnabled;
            LowerThirdTitle = _cgEngine.LowerThirdTitle;
            LowerThirdSubtitle = _cgEngine.LowerThirdSubtitle;
            IsTickerEnabled = _cgEngine.IsTickerEnabled;
            TickerText = _cgEngine.TickerText;
            TickerSpeed = _cgEngine.TickerSpeedPixelsPerSec;
        }
        finally
        {
            _suppressCgSync = false;
        }
    }

    public int FindActivePlaylistIndex()
    {
        for (int i = 0; i < PlaylistItems.Count; i++)
        {
            if (PlaylistItems[i].IsPlaying) return i;
        }
        if (CurrentItem != null)
        {
            for (int i = 0; i < PlaylistItems.Count; i++)
            {
                if (PlaylistItems[i].MediaItem.Id == CurrentItem.Id) return i;
            }
        }
        return -1;
    }

    public void UpdatePredictedAirTimes()
    {
        if (PlaylistItems.Count == 0)
        {
            _hasAnchoredClipEnd = false;
            _pausedFrozenClipEnd = null;
            _rundownAnchorStart = null;
            _computedPlaylistEndLocal = null;
            return;
        }

        var now = DateTime.Now;
        _rundownAnchorStart ??= TruncateToWholeSecond(now);
        var activeIdx = FindActivePlaylistIndex();

        if (activeIdx >= 0 && (PlaybackState == PlaybackState.Playing || PlaybackState == PlaybackState.Paused))
        {
            var activeItem = PlaylistItems[activeIdx];
            activeItem.PredictedStartDisplay = PlaybackState == PlaybackState.Playing ? "ON AIR" : "CUED";

            DateTime cursor;
            if (IsUnboundedLiveItem(activeItem))
            {
                _hasAnchoredClipEnd = false;
                _pausedFrozenClipEnd = null;
                activeItem.PredictedEndDisplay = "LIVE";
                cursor = TruncateToWholeSecond(now);
            }
            else
            {
                var currentPos = CurrentItem?.Id == activeItem.MediaItem.Id ? Position : activeItem.MediaItem.InPoint;
                var rem = ComputeRemainingForItem(activeItem, currentPos);

                if (PlaybackState == PlaybackState.Playing)
                {
                    _pausedFrozenClipEnd = null;
                    var rawExpectedEnd = now + rem;
                    bool sameClip = _hasAnchoredClipEnd &&
                                    _anchoredActiveClipId == activeItem.MediaItem.Id &&
                                    _anchoredActiveEffDuration == activeItem.EffectiveDuration &&
                                    _anchoredActiveInPoint == activeItem.MediaItem.InPoint;

                    // Keep the predicted end time locked solid across minor frame/clock jitter; re-anchor only on clip change or large jump (>3s)
                    if (!sameClip || Math.Abs((rawExpectedEnd - _anchoredActiveClipEnd).TotalSeconds) > 3.0)
                    {
                        _anchoredActiveClipId = activeItem.MediaItem.Id;
                        _anchoredActiveEffDuration = activeItem.EffectiveDuration;
                        _anchoredActiveInPoint = activeItem.MediaItem.InPoint;
                        _anchoredActiveClipEnd = RoundToWholeSecond(rawExpectedEnd);
                        _hasAnchoredClipEnd = true;
                    }
                    cursor = _anchoredActiveClipEnd;
                }
                else
                {
                    bool samePaused = _pausedFrozenClipEnd.HasValue &&
                                      _anchoredActiveClipId == activeItem.MediaItem.Id &&
                                      _anchoredActiveEffDuration == activeItem.EffectiveDuration &&
                                      _anchoredActiveInPoint == activeItem.MediaItem.InPoint;
                    if (!samePaused)
                    {
                        _anchoredActiveClipId = activeItem.MediaItem.Id;
                        _anchoredActiveEffDuration = activeItem.EffectiveDuration;
                        _anchoredActiveInPoint = activeItem.MediaItem.InPoint;
                        _pausedFrozenClipEnd = RoundToWholeSecond(now + rem);
                    }
                    cursor = _pausedFrozenClipEnd!.Value;
                }

                activeItem.PredictedEndDisplay = cursor.ToString("HH:mm:ss");
            }

            for (int i = activeIdx + 1; i < PlaylistItems.Count; i++)
            {
                cursor = UpdateScheduledWindowForItem(PlaylistItems[i], cursor);
            }
            _computedPlaylistEndLocal = cursor;

            if (LoopPlaylist)
            {
                var nextLoopCursor = cursor;
                for (int i = 0; i < activeIdx; i++)
                {
                    nextLoopCursor = UpdateScheduledWindowForItem(PlaylistItems[i], nextLoopCursor);
                }
            }
            else
            {
                for (int i = 0; i < activeIdx; i++)
                {
                    PlaylistItems[i].PredictedStartDisplay = "AIRED";
                    PlaylistItems[i].PredictedEndDisplay = "--:--:--";
                }
            }
        }
        else
        {
            _hasAnchoredClipEnd = false;
            _pausedFrozenClipEnd = null;
            var cursor = _rundownAnchorStart.Value;
            for (int i = 0; i < PlaylistItems.Count; i++)
            {
                cursor = UpdateScheduledWindowForItem(PlaylistItems[i], cursor);
            }
            _computedPlaylistEndLocal = cursor;
        }
    }

    private static TimeSpan ComputeRemainingForItem(PlaylistItemViewModel activeItem, TimeSpan position)
    {
        var elapsed = position - activeItem.MediaItem.InPoint;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var rem = activeItem.EffectiveDuration - elapsed;
        return rem < TimeSpan.Zero ? TimeSpan.Zero : rem;
    }

    private bool NeedsActiveEndReanchor()
    {
        if (PlaybackState != PlaybackState.Playing || !_hasAnchoredClipEnd || CurrentItem == null)
            return false;
        int activeIdx = FindActivePlaylistIndex();
        if (activeIdx < 0 || activeIdx >= PlaylistItems.Count) return false;
        var activeItem = PlaylistItems[activeIdx];
        if (activeItem.MediaItem.Id != _anchoredActiveClipId || IsUnboundedLiveItem(activeItem))
            return false;

        var rem = ComputeRemainingForItem(activeItem, Position);
        var rawExpectedEnd = DateTime.Now + rem;
        return Math.Abs((rawExpectedEnd - _anchoredActiveClipEnd).TotalSeconds) > 3.0;
    }

    public static TimeSpan NormalizeTimeOfDay(TimeSpan value)
    {
        var ticks = value.Ticks % TimeSpan.TicksPerDay;
        if (ticks < 0) ticks += TimeSpan.TicksPerDay;
        return TimeSpan.FromTicks(ticks);
    }

    private static DateTime ResolveFixedStartDateTime(DateTime referenceCursor, TimeSpan fixedTimeOfDay)
    {
        var normalized = NormalizeTimeOfDay(fixedTimeOfDay);
        var candidate = referenceCursor.Date.Add(normalized);
        if (candidate < referenceCursor - TimeSpan.FromHours(12))
        {
            candidate = candidate.AddDays(1);
        }
        return candidate;
    }

    public void SetPlaylistStartTime(TimeSpan startTimeOfDay)
    {
        if (!CheckUnlocked("set playlist start time")) return;
        var normalized = NormalizeTimeOfDay(startTimeOfDay);
        _rundownAnchorStart = TruncateToWholeSecond(DateTime.Today.Add(normalized));
        UpdatePredictedAirTimes();
        UpdatePlayoutStatusHud();
        StatusText = $"Playlist start time anchored at {normalized:hh\\:mm\\:ss}.";
    }

    public void SyncRundownTimesToNow()
    {
        _rundownAnchorStart = PlaylistItems.Count > 0 ? TruncateToWholeSecond(DateTime.Now) : null;
        _hasAnchoredClipEnd = false;
        _pausedFrozenClipEnd = null;
        UpdatePredictedAirTimes();
        UpdatePlayoutStatusHud();
        StatusText = "Synced unpinned rundown times to current clock (pinned slots preserved).";
    }

    public void SetSelectedFixedStartTime(TimeSpan? fixedStartTime)
    {
        if (!CheckUnlocked("set fixed start time")) return;
        var target = SelectedItem ?? GetTargetItems().FirstOrDefault();
        if (target == null)
        {
            StatusText = "Select a playlist clip first.";
            return;
        }

        target.FixedStartTime = fixedStartTime.HasValue ? NormalizeTimeOfDay(fixedStartTime.Value) : null;
        UpdatePredictedAirTimes();
        UpdatePlayoutStatusHud();
        ScheduleDebouncedPlaylistSave();

        StatusText = target.FixedStartTime.HasValue
            ? $"Pinned '{target.MediaItem.Name}' start time at {target.FixedStartTime.Value:hh\\:mm\\:ss}."
            : $"Cleared fixed start time on '{target.MediaItem.Name}'.";
    }

    public void ClearSelectedFixedStartTime()
    {
        if (!CheckUnlocked("clear fixed start time")) return;
        var targets = GetTargetItems().Where(t => t.FixedStartTime.HasValue).ToList();
        if (targets.Count == 0) return;

        foreach (var target in targets)
        {
            target.FixedStartTime = null;
        }
        UpdatePredictedAirTimes();
        UpdatePlayoutStatusHud();
        ScheduleDebouncedPlaylistSave();
        StatusText = targets.Count == 1
            ? $"Cleared fixed start time on '{targets[0].MediaItem.Name}'."
            : $"Cleared fixed start time on {targets.Count} selected clips.";
    }

    private static DateTime TruncateToWholeSecond(DateTime dt)
        => new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, dt.Second, dt.Kind);

    private static DateTime RoundToWholeSecond(DateTime dt)
    {
        var truncated = TruncateToWholeSecond(dt);
        return (dt - truncated).TotalMilliseconds >= 500.0
            ? truncated.AddSeconds(1)
            : truncated;
    }

    private static bool IsUnboundedLiveItem(PlaylistItemViewModel item) =>
        item.EffectiveDuration <= TimeSpan.Zero && IsLiveOrStreamUri(item.MediaItem.FilePath);

    private static DateTime UpdateScheduledWindowForItem(PlaylistItemViewModel item, DateTime startCursor)
    {
        DateTime effectiveStart = item.FixedStartTime.HasValue
            ? ResolveFixedStartDateTime(startCursor, item.FixedStartTime.Value)
            : startCursor;

        item.PredictedStartDisplay = item.FixedStartTime.HasValue
            ? NormalizeTimeOfDay(item.FixedStartTime.Value).ToString(@"hh\:mm\:ss")
            : effectiveStart.ToString("HH:mm:ss");

        if (IsUnboundedLiveItem(item))
        {
            item.PredictedEndDisplay = "LIVE";
            return effectiveStart;
        }
        var endCursor = effectiveStart + item.EffectiveDuration;
        item.PredictedEndDisplay = endCursor.ToString("HH:mm:ss");
        return endCursor;
    }

    public async Task CueSelectedToPreviewAsync()
    {
        var target = SelectedItem ?? PlaylistItems.FirstOrDefault();
        if (target == null)
        {
            StatusText = "Select an item in the playlist to preview in PVW.";
            return;
        }

        await _pvwGate.WaitAsync();
        try
        {
            _pvwDecoder?.Dispose();
            _pvwDecoder = null;
            _pvwPlaylistItemVm = target;

            IMediaDecoder? dec = null;
            try
            {
                dec = _decoderFactory.CreateDecoder(target.MediaItem.FilePath);
                var meta = await dec.ReadMetadataAsync(target.MediaItem.FilePath);
                if (!await dec.OpenAsync(target.MediaItem.FilePath))
                {
                    dec.Dispose();
                    dec = null;
                    StatusText = $"PVW could not open '{target.MediaItem.Name}'.";
                    return;
                }

                _pvwDecoder = dec;
                dec = null;

                var initialPos = target.MediaItem.InPoint > TimeSpan.Zero ? target.MediaItem.InPoint : TimeSpan.Zero;
                if (initialPos > TimeSpan.Zero)
                {
                    await _pvwDecoder.SeekAsync(initialPos);
                }

                WriteableBitmap? bmp = null;
                if (_pvwDecoder.HasVideo)
                {
                    using var frame = await _pvwDecoder.ReadNextFrameAsync();
                    if (frame != null)
                    {
                        bmp = CreateFrozenBitmapFromFrame(frame);
                    }
                }

                var effDur = target.MediaItem.Duration > TimeSpan.Zero ? target.MediaItem.Duration : meta.Duration;
                PvwDurationSeconds = Math.Max(0.1, effDur.TotalSeconds);
                PvwPositionSeconds = Math.Clamp(initialPos.TotalSeconds, 0.0, PvwDurationSeconds);
                PvwPositionDisplay = initialPos.ToString(@"hh\:mm\:ss");
                PvwTitleDisplay = $"PVW: {target.MediaItem.Name}";
                CanSeekPvw = effDur > TimeSpan.Zero && _pvwDecoder.HasVideo;
                HasPvwClip = true;
                PvwPreviewBitmap = bmp;
                StatusText = $"PVW Cued: {target.MediaItem.Name} (scrub & trim safely without affecting PGM)";
            }
            catch (Exception ex)
            {
                dec?.Dispose();
                StatusText = $"PVW preview error: {ex.Message}";
            }
        }
        finally
        {
            _pvwGate.Release();
        }
    }

    public async Task SeekPvwToSecondsAsync(double seconds)
    {
        if (!CanSeekPvw) return;
        await _pvwGate.WaitAsync();
        try
        {
            if (_pvwDecoder == null || !CanSeekPvw) return;
            var pos = TimeSpan.FromSeconds(Math.Clamp(seconds, 0.0, PvwDurationSeconds));
            await _pvwDecoder.SeekAsync(pos);
            using var frame = await _pvwDecoder.ReadNextFrameAsync();
            if (frame != null)
            {
                PvwPreviewBitmap = CreateFrozenBitmapFromFrame(frame);
                PvwPositionSeconds = frame.Timestamp.TotalSeconds;
                PvwPositionDisplay = frame.Timestamp.ToString(@"hh\:mm\:ss");
            }
            else
            {
                PvwPositionSeconds = pos.TotalSeconds;
                PvwPositionDisplay = pos.ToString(@"hh\:mm\:ss");
            }
        }
        catch { }
        finally
        {
            _pvwGate.Release();
        }
    }

    public void MarkInFromPreview()
    {
        var target = _pvwPlaylistItemVm ?? SelectedItem;
        if (target == null) return;
        var pos = TimeSpan.FromSeconds(Math.Max(0, PvwPositionSeconds));
        target.MediaItem.InPoint = pos < target.MediaItem.Duration || target.MediaItem.Duration == TimeSpan.Zero ? pos : TimeSpan.Zero;
        if (target.MediaItem.HasValidOutPoint && target.MediaItem.OutPoint <= target.MediaItem.InPoint)
            target.MediaItem.HasValidOutPoint = false;
        UpdateTrimDisplay(target.MediaItem);
        target.RefreshDisplay();
        UpdatePlaylistTotals();
        _ = SyncEnginePlaylistAsync();
        ScheduleDebouncedPlaylistSave();
        StatusText = $"PVW Set In-Point on '{target.MediaItem.Name}' to {target.MediaItem.InPoint:hh\\:mm\\:ss}.";
    }

    public void MarkOutFromPreview()
    {
        var target = _pvwPlaylistItemVm ?? SelectedItem;
        if (target == null) return;
        var pos = TimeSpan.FromSeconds(Math.Max(0, PvwPositionSeconds));
        if (pos > target.MediaItem.InPoint)
        {
            var continuation = ApplyTrimAndSplitContinuation(target, target.MediaItem.InPoint, pos, true);
            _ = SyncEnginePlaylistAsync();
            ScheduleDebouncedPlaylistSave();
            StatusText = FormatTrimStatusMessage("PVW: ", target.MediaItem, continuation);
        }
    }

    public async Task TakePreviewToProgramAsync()
    {
        var target = _pvwPlaylistItemVm ?? SelectedItem;
        if (target == null)
        {
            StatusText = "Cue a clip in PVW or select a clip first before clicking TAKE.";
            return;
        }

        var idx = PlaylistItems.IndexOf(target);
        if (idx < 0)
        {
            PlaylistItems.Add(target);
            ReorderIndices();
            idx = PlaylistItems.Count - 1;
        }

        await SyncEnginePlaylistAsync();
        if (_playbackEngine is FFmpegPlaybackEngine eng)
        {
            eng.UpdatePlaylist(BuildCurrentDomainPlaylist());
        }
        await _playbackEngine.SeekToItemAsync(idx);
        StatusText = $"TAKE PVW -> PGM ON AIR: {target.MediaItem.Name}";
    }

    public async Task SaveCgPresetAsync()
    {
        if (_cgEngine == null) return;
        var name = string.IsNullOrWhiteSpace(CgPresetNameInput) ? "CG Preset" : CgPresetNameInput.Trim();
        var tpl = await _cgEngine.SaveTemplateAsync(name, "Broadcast CG Overlay Preset");
        if (_persistence != null)
        {
            var saved = await _persistence.SaveCgTemplateAsync(tpl.Name, tpl.JsonData, tpl.Description);
            var existing = CgPresets.FirstOrDefault(p => p.Id == saved.Id || p.Name == saved.Name);
            if (existing != null) CgPresets.Remove(existing);
            CgPresets.Add(saved);
            SelectedCgPreset = saved;
        }
        else
        {
            CgPresets.Add(tpl);
            SelectedCgPreset = tpl;
        }
        StatusText = $"Saved CG preset '{name}'.";
    }

    public async Task LoadSelectedCgPresetAsync()
    {
        if (_cgEngine == null || SelectedCgPreset == null) return;
        await _cgEngine.LoadTemplateAsync(SelectedCgPreset);
        SyncPropertiesFromCgEngine();
        StatusText = $"Loaded CG preset '{SelectedCgPreset.Name}'.";
    }

    public async Task DeleteSelectedCgPresetAsync()
    {
        if (SelectedCgPreset == null) return;
        var target = SelectedCgPreset;
        CgPresets.Remove(target);
        SelectedCgPreset = CgPresets.FirstOrDefault();
        if (_persistence != null)
        {
            await _persistence.DeleteCgTemplateAsync(target.Id);
        }
        StatusText = $"Deleted CG preset '{target.Name}'.";
    }

    public void AssignSelectedCgPresetToClip() => AssignPresetToSelectedClip(SelectedCgPreset);

    public void AssignPresetToSelectedClip(CGTemplate? preset)
    {
        var targets = GetTargetItems();
        if (targets.Count == 0)
        {
            StatusText = "Select one or more playlist clips first to attach CG.";
            return;
        }
        if (!CheckUnlocked("assign clip CG preset")) return;

        foreach (var t in targets)
        {
            t.CgTemplateId = preset?.Id;
            t.CgTemplateName = preset?.Name ?? string.Empty;
            t.RefreshDisplay();
        }
        _ = SyncEnginePlaylistAsync();
        ScheduleDebouncedPlaylistSave();
        StatusText = targets.Count == 1
            ? (preset != null
                ? $"Attached CG '{preset.Name}' to '{targets[0].MediaItem.Name}'."
                : $"Cleared auto-CG on '{targets[0].MediaItem.Name}'.")
            : (preset != null
                ? $"Attached CG '{preset.Name}' to {targets.Count} selected clips."
                : $"Cleared auto-CG on {targets.Count} selected clips.");
    }

    private PlaylistItemViewModel? ApplyTrimAndSplitContinuation(
        PlaylistItemViewModel target,
        TimeSpan newIn,
        TimeSpan newOut,
        bool newHasValidOutPoint)
    {
        var origEnd = target.MediaItem.HasValidOutPoint && target.MediaItem.OutPoint > target.MediaItem.InPoint
            ? target.MediaItem.OutPoint
            : target.MediaItem.Duration;

        PlaylistItemViewModel? continuation = null;
        var targetIdx = PlaylistItems.IndexOf(target);
        if (targetIdx >= 0
            && newHasValidOutPoint
            && newOut > newIn
            && origEnd > newOut + TimeSpan.FromMilliseconds(50))
        {
            var continuationMedia = target.MediaItem.Clone();
            continuationMedia.InPoint = newOut;
            continuationMedia.OutPoint = origEnd;
            continuationMedia.HasValidOutPoint = true;

            continuation = new PlaylistItemViewModel(
                continuationMedia,
                targetIdx + 1,
                target.Transition,
                target.TransitionDuration,
                target.CgTemplateId,
                target.CgTemplateName);
        }

        target.MediaItem.InPoint = newIn;
        target.MediaItem.OutPoint = newOut;
        target.MediaItem.HasValidOutPoint = newHasValidOutPoint;
        UpdateTrimDisplay(target.MediaItem);
        target.RefreshDisplay();

        if (continuation != null)
        {
            PlaylistItems.Insert(continuation.Index, continuation);
            ReorderIndices();
            UpdateNextItem();
        }

        UpdatePlaylistTotals();
        return continuation;
    }

    private static string FormatTrimStatusMessage(
        string prefix,
        MediaItem trimmedItem,
        PlaylistItemViewModel? continuation)
    {
        if (continuation != null)
        {
            return $"{prefix}Split '{trimmedItem.Name}': {trimmedItem.InPoint:hh\\:mm\\:ss}-{trimmedItem.OutPoint:hh\\:mm\\:ss} + continuation {continuation.MediaItem.InPoint:hh\\:mm\\:ss}-{continuation.MediaItem.OutPoint:hh\\:mm\\:ss} added below.";
        }

        return trimmedItem.HasValidOutPoint
            ? $"{prefix}Trimmed '{trimmedItem.Name}' to {trimmedItem.InPoint:hh\\:mm\\:ss} - {trimmedItem.OutPoint:hh\\:mm\\:ss}."
            : (trimmedItem.InPoint > TimeSpan.Zero
                ? $"{prefix}Trimmed '{trimmedItem.Name}' In-Point to {trimmedItem.InPoint:hh\\:mm\\:ss}."
                : $"{prefix}Reset '{trimmedItem.Name}' to full clip.");
    }

    public async Task EditSelectedClipTrimAsync()
    {
        if (SelectedItem == null)
        {
            StatusText = "Select a clip first to trim.";
            return;
        }
        if (!CheckUnlocked("trim playlist clip")) return;
        if (EditClipTrimDialogRequested == null) return;

        var target = SelectedItem;
        var res = await EditClipTrimDialogRequested(target, _decoderFactory);
        if (res == null) return;

        var continuation = ApplyTrimAndSplitContinuation(target, res.InPoint, res.OutPoint, res.HasValidOutPoint);
        await SyncEnginePlaylistAsync();
        await PersistPlaylistSafeAsync();

        StatusText = FormatTrimStatusMessage(string.Empty, target.MediaItem, continuation);
    }

    public const string CgMediaFileDialogFilter =
        "All CG Video & Images|*.mov;*.mp4;*.mkv;*.avi;*.webm;*.wmv;*.m4v;*.mxf;*.flv;*.ts;*.mpg;*.mpeg;*.vob;*.3gp;*.ogv;*.png;*.apng;*.gif;*.webp;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.tga|" +
        "QuickTime & Video Overlays (*.mov, *.mp4, *.webm, *.avi)|*.mov;*.mp4;*.mkv;*.avi;*.webm;*.wmv;*.m4v;*.mxf;*.flv;*.ts;*.mpg;*.mpeg;*.vob;*.3gp;*.ogv|" +
        "Images & Animated CG (*.png, *.gif, *.webp, *.tga)|*.png;*.apng;*.gif;*.webp;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.tga|" +
        "All Files (*.*)|*.*";

    public static CGTemplate CreateMediaOverlayTemplate(string filePath, bool loop = true, double opacity = 1.0)
    {
        var state = new SkiaCGOverlayEngine.CgPresetState
        {
            MediaOverlayPath = filePath,
            MediaOverlayLoop = loop,
            MediaOverlayOpacity = Math.Clamp(opacity, 0.05, 1.0)
        };
        return new CGTemplate
        {
            Id = Guid.NewGuid(),
            Name = Path.GetFileName(filePath),
            Description = $"CG Media File: {filePath}",
            JsonData = SkiaCGOverlayEngine.SerializePresetJson(state)
        };
    }

    public async Task BrowseAndAttachClipCgFileAsync()
    {
        var targets = GetTargetItems();
        if (targets.Count == 0)
        {
            StatusText = "Select one or more playlist clips first to add a CG file.";
            return;
        }
        if (!CheckUnlocked("attach clip CG file")) return;

        string? filePath = null;
        if (BrowseCgFileDialogRequested != null)
        {
            filePath = BrowseCgFileDialogRequested();
        }
        else
        {
            string targetDesc = targets.Count == 1
                ? $"'{targets[0].MediaItem.Name}'"
                : $"{targets.Count} selected clips";
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = $"Browse CG Overlay for {targetDesc} (.mov, .mp4, .webm, .gif, .png, All Formats)",
                Filter = CgMediaFileDialogFilter
            };
            if (dlg.ShowDialog() == true)
            {
                filePath = dlg.FileName;
            }
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return;

        var tpl = CreateMediaOverlayTemplate(filePath, loop: true, opacity: 1.0);
        await AttachAndPersistClipCgTemplateAsync(tpl);
    }

    private async Task AttachAndPersistClipCgTemplateAsync(CGTemplate tpl)
    {
        if (_persistence != null)
        {
            tpl = await _persistence.SaveCgTemplateAsync(tpl.Name, tpl.JsonData, tpl.Description);
        }

        var existing = CgPresets.FirstOrDefault(p =>
            p.Id == tpl.Id ||
            string.Equals(p.Name, tpl.Name, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            CgPresets.Remove(existing);
        }
        CgPresets.Add(tpl);
        SelectedCgPreset = tpl;
        AssignPresetToSelectedClip(tpl);
    }

    public async Task EditSelectedClipCgAsync()
    {
        var targets = GetTargetItems();
        if (targets.Count == 0)
        {
            StatusText = "Select one or more clips first to configure CG.";
            return;
        }
        if (!CheckUnlocked("configure clip CG")) return;
        if (EditClipCgDialogRequested == null) return;

        var primary = targets[0];
        var res = await EditClipCgDialogRequested(primary, _cgEngine, CgPresets.ToList());
        if (res == null) return;

        if (res.ClearPreset)
        {
            AssignPresetToSelectedClip(null);
            return;
        }

        if (res.NewOrUpdatedTemplate != null)
        {
            await AttachAndPersistClipCgTemplateAsync(res.NewOrUpdatedTemplate);
            return;
        }

        if (res.PresetId.HasValue)
        {
            var match = CgPresets.FirstOrDefault(p => p.Id == res.PresetId.Value);
            if (match != null)
            {
                AssignPresetToSelectedClip(match);
            }
        }
    }

    public void SetSelectedClipTransition(TransitionType transition)
    {
        var targets = GetTargetItems();
        if (targets.Count == 0) return;
        if (!CheckUnlocked("set clip transition")) return;

        _suppressSelectedSync = true;
        try
        {
            foreach (var t in targets) t.Transition = transition;
            SelectedClipTransition = transition;
        }
        finally
        {
            _suppressSelectedSync = false;
        }
        _ = SyncEnginePlaylistAsync();
        ScheduleDebouncedPlaylistSave();
        StatusText = targets.Count == 1
            ? $"Transition on '{targets[0].MediaItem.Name}' set to {transition}."
            : $"Transition set to {transition} on {targets.Count} selected clips.";
    }

    public void SetSelectedClipAudioTrack(AudioTrackSelection track)
    {
        var targets = GetTargetItems();
        if (targets.Count == 0) return;
        if (!CheckUnlocked("set clip audio track")) return;

        _suppressSelectedSync = true;
        try
        {
            foreach (var t in targets) t.MediaItem.AudioTrack = track;
            SelectedClipAudioTrack = track;
        }
        finally
        {
            _suppressSelectedSync = false;
        }
        _ = SyncEnginePlaylistAsync();
        ScheduleDebouncedPlaylistSave();
        StatusText = targets.Count == 1
            ? $"Audio track on '{targets[0].MediaItem.Name}' set to {track}."
            : $"Audio track set to {track} on {targets.Count} selected clips.";
    }

    public async Task BrowseAndSetWatchFolderAsync()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select Broadcast Media Library / Watch Folder"
        };
        if (Directory.Exists(WatchFolderPath))
            dlg.InitialDirectory = WatchFolderPath;

        if (dlg.ShowDialog() == true)
        {
            await SetWatchFolderAsync(dlg.FolderName, enableWatcher: true);
        }
    }

    public async Task SetWatchFolderAsync(string folderPath, bool enableWatcher)
    {
        WatchFolderPath = folderPath ?? string.Empty;
        if (_persistence != null)
        {
            var settings = await _persistence.GetChannelSettingsAsync();
            settings.MediaRootPath = WatchFolderPath;
            await _persistence.SaveChannelSettingsAsync(settings);
        }

        if (string.IsNullOrWhiteSpace(WatchFolderPath))
        {
            IsWatchFolderEnabled = false;
            _watchFolder?.StopWatching();
            LibraryItems.Clear();
            ApplyLibraryFilter();
            WatchStatusDisplay = "Watch folder cleared";
            return;
        }

        await ScanWatchFolderAsync();
        IsWatchFolderEnabled = enableWatcher;
    }

    public async Task ScanWatchFolderAsync()
    {
        if (_scanner == null || string.IsNullOrWhiteSpace(WatchFolderPath) || !Directory.Exists(WatchFolderPath))
        {
            WatchStatusDisplay = "Select a valid media folder to scan";
            return;
        }

        WatchStatusDisplay = $"Scanning '{Path.GetFileName(WatchFolderPath)}'...";
        var scanned = (await _scanner.ScanFolderAsync(WatchFolderPath, recursive: true)).ToList();
        var thumbDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InstaStream",
            "Thumbnails");

        LibraryItems.Clear();
        foreach (var item in scanned)
        {
            if (item.MediaType == MediaType.Video && string.IsNullOrEmpty(item.ThumbnailPath))
            {
                var thumbPath = Path.Combine(thumbDir, $"{item.Id}.jpg");
                var seekPos = item.Duration > TimeSpan.FromSeconds(2) ? TimeSpan.FromSeconds(1) : TimeSpan.Zero;
                if (await _scanner.GenerateThumbnailAsync(item, thumbPath, seekPos))
                {
                    item.ThumbnailPath = thumbPath;
                }
            }
            if (item.MediaType != MediaType.Image)
            {
                await _scanner.AnalyzeLoudnessAsync(item);
            }
            LibraryItems.Add(item);
        }
        ApplyLibraryFilter();
        WatchStatusDisplay = $"Library: {LibraryItems.Count} item(s) in '{WatchFolderPath}'";
    }

    private async Task HandleWatchedMediaDiscoveredAsync(MediaItem item)
    {
        var existing = LibraryItems.FirstOrDefault(m => string.Equals(m.FilePath, item.FilePath, StringComparison.OrdinalIgnoreCase));
        if (existing == null)
        {
            if (_scanner != null && item.MediaType == MediaType.Video)
            {
                var thumbDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "InstaStream",
                    "Thumbnails");
                var thumbPath = Path.Combine(thumbDir, $"{item.Id}.jpg");
                if (await _scanner.GenerateThumbnailAsync(item, thumbPath, TimeSpan.FromSeconds(1)))
                    item.ThumbnailPath = thumbPath;
            }
            LibraryItems.Insert(0, item);
            ApplyLibraryFilter();
        }

        if (WatchAutoAddToQueue &&
            !PlaylistItems.Any(p => string.Equals(p.MediaItem.FilePath, item.FilePath, StringComparison.OrdinalIgnoreCase)))
        {
            var cloned = item.Clone();
            var vm = new PlaylistItemViewModel(cloned, PlaylistItems.Count);
            PlaylistItems.Add(vm);
            _optimizer?.Enqueue(cloned, VideoModeCatalog.Resolve(SelectedOutputVideoMode));
            ReorderIndices();
            UpdatePlaylistTotals();
            await SyncEnginePlaylistAsync();
            await PersistPlaylistSafeAsync();
            UpdatePlaceholder();
        }
        WatchStatusDisplay = $"Watch Folder added: {item.Name}";
    }

    private void ApplyLibraryFilter()
    {
        var q = LibrarySearchQuery?.Trim() ?? string.Empty;
        FilteredLibraryItems.Clear();
        foreach (var item in LibraryItems)
        {
            if (string.IsNullOrEmpty(q) ||
                item.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                item.FilePath.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredLibraryItems.Add(item);
            }
        }
    }

    partial void OnPlaylistSearchQueryChanged(string value) => NavigatePlaylistSearch(direction: 0);

    public void OpenPlaylistSearch()
    {
        IsPlaylistSearchVisible = true;
        if (!string.IsNullOrWhiteSpace(PlaylistSearchQuery))
        {
            NavigatePlaylistSearch(direction: 0);
        }
        else
        {
            PlaylistSearchMatchStatus = string.Empty;
            PlaylistSearchHasNoMatch = false;
        }
    }

    public void ClosePlaylistSearch()
    {
        IsPlaylistSearchVisible = false;
        PlaylistSearchQuery = string.Empty;
        PlaylistSearchMatchStatus = string.Empty;
        PlaylistSearchHasNoMatch = false;
    }

    public PlaylistItemViewModel? FindNextPlaylistMatch() => NavigatePlaylistSearch(direction: 1);

    public PlaylistItemViewModel? FindPreviousPlaylistMatch() => NavigatePlaylistSearch(direction: -1);

    public static bool MatchesPlaylistSearchQuery(PlaylistItemViewModel item, string? query)
    {
        var q = query?.Trim();
        if (string.IsNullOrEmpty(q) || item == null) return false;

        if (q.StartsWith('#') && int.TryParse(q.AsSpan(1), out int exactRow))
        {
            return item.DisplayNumber == exactRow;
        }

        return (item.MediaItem?.Name?.Contains(q, StringComparison.OrdinalIgnoreCase) == true) ||
               (!string.IsNullOrEmpty(item.FilePathDisplay) && item.FilePathDisplay.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
               item.DisplayNumber.ToString().Equals(q, StringComparison.Ordinal);
    }

    private PlaylistItemViewModel? NavigatePlaylistSearch(int direction)
    {
        var q = PlaylistSearchQuery?.Trim();
        if (string.IsNullOrEmpty(q))
        {
            PlaylistSearchMatchStatus = string.Empty;
            PlaylistSearchHasNoMatch = false;
            return null;
        }

        var matches = new List<int>();
        for (int i = 0; i < PlaylistItems.Count; i++)
        {
            if (MatchesPlaylistSearchQuery(PlaylistItems[i], q))
            {
                matches.Add(i);
            }
        }

        if (matches.Count == 0)
        {
            PlaylistSearchMatchStatus = "0 / 0";
            PlaylistSearchHasNoMatch = true;
            return null;
        }

        int currentIdx = SelectedItem != null ? PlaylistItems.IndexOf(SelectedItem) : -1;
        int matchPosition = 0;
        if (direction > 0)
        {
            int next = matches.FindIndex(idx => idx > currentIdx);
            matchPosition = next >= 0 ? next : 0;
        }
        else if (direction < 0)
        {
            int prev = matches.FindLastIndex(idx => idx < currentIdx);
            matchPosition = prev >= 0 ? prev : matches.Count - 1;
        }
        else
        {
            int exact = currentIdx >= 0 ? matches.IndexOf(currentIdx) : -1;
            if (exact >= 0)
            {
                matchPosition = exact;
            }
            else
            {
                int atOrAfter = currentIdx >= 0 ? matches.FindIndex(idx => idx >= currentIdx) : 0;
                matchPosition = atOrAfter >= 0 ? atOrAfter : 0;
            }
        }

        var matchItem = PlaylistItems[matches[matchPosition]];
        SelectedItem = matchItem;
        SetSelectedItems(new[] { matchItem });
        PlaylistSearchHasNoMatch = false;
        PlaylistSearchMatchStatus = $"{matchPosition + 1} / {matches.Count}";
        PlaylistSearchMatched?.Invoke(this, matchItem);
        return matchItem;
    }

    public async Task AddSelectedLibraryItemToQueueAsync()
    {
        if (SelectedLibraryItem == null) return;
        var clone = SelectedLibraryItem.Clone();
        clone.Id = Guid.NewGuid();
        int insertIndex = ResolveInsertionIndex();
        InsertAtCursor(new PlaylistItemViewModel(clone, insertIndex), insertIndex);
        ReorderIndices();
        UpdatePlaylistTotals();
        UpdateNextItem();
        await SyncEnginePlaylistAsync();
        await PersistPlaylistSafeAsync();
        UpdatePlaceholder();
        StatusText = $"Added '{clone.Name}' from Media Library to playlist.";
    }

    public async Task<bool> TryTriggerFillerAutoFillAsync()
    {
        if (!AutoFillEnabled || _isAutoFilling) return false;
        _isAutoFilling = true;
        try
        {
            var targetName = SelectedFillerPlaylistName;
            if (!string.IsNullOrWhiteSpace(targetName) &&
                !string.Equals(targetName, "(Loop Active Rundown)", StringComparison.OrdinalIgnoreCase) &&
                _persistence != null)
            {
                var filler = await _persistence.LoadOrCreatePlaylistAsync(targetName);
                if (filler.Items.Any())
                {
                    await RunOnUiAsync(() => ApplyLoadedPlaylist(filler));
                    await _playbackEngine.LoadPlaylistAsync(filler);
                    await _playbackEngine.SeekToItemAsync(0);
                    RunOnUi(() => StatusText = $"AUTO-FILL ACTIVE: Playing Filler Playlist '{filler.Name}'");
                    return true;
                }
            }

            if (PlaylistItems.Count > 0)
            {
                await _playbackEngine.SeekToItemAsync(0);
                RunOnUi(() => StatusText = "AUTO-FILL: Looping active rundown");
                return true;
            }
            return false;
        }
        finally
        {
            _isAutoFilling = false;
        }
    }

    public async Task<bool> TryRestoreCrashRecoveryAsync()
    {
        if (_crashRecovery == null) return false;
        var state = _crashRecovery.TryLoadRecoverableState();
        if (state == null || !File.Exists(state.FilePath)) return false;

        if (_persistence != null && !string.IsNullOrWhiteSpace(state.PlaylistName) &&
            !string.Equals(CurrentPlaylistName, state.PlaylistName, StringComparison.OrdinalIgnoreCase))
        {
            var recoveredPl = await _persistence.LoadOrCreatePlaylistAsync(state.PlaylistName);
            if (recoveredPl.Items.Any())
            {
                ApplyLoadedPlaylist(recoveredPl);
            }
        }

        int targetIdx = -1;
        if (state.ActiveItemIndex >= 0 && state.ActiveItemIndex < PlaylistItems.Count &&
            string.Equals(PlaylistItems[state.ActiveItemIndex].MediaItem.FilePath, state.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            targetIdx = state.ActiveItemIndex;
        }
        else
        {
            for (int i = 0; i < PlaylistItems.Count; i++)
            {
                if (string.Equals(PlaylistItems[i].MediaItem.FilePath, state.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    targetIdx = i;
                    break;
                }
            }
        }

        if (targetIdx < 0)
        {
            await ImportFilesAsync(new[] { state.FilePath });
            targetIdx = PlaylistItems.Count - 1;
        }
        if (targetIdx < 0) return false;

        await SyncEnginePlaylistAsync();
        await _playbackEngine.SeekToItemAsync(targetIdx);
        var resumePos = TimeSpan.FromTicks(state.PositionTicks);
        if (resumePos > TimeSpan.FromSeconds(1))
        {
            await _playbackEngine.SeekAsync(resumePos);
        }
        StatusText = $"Crash Recovery: Resumed '{PlaylistItems[targetIdx].MediaItem.Name}' at {resumePos:hh\\:mm\\:ss}.";
        return true;
    }

    private bool CheckUnlocked(string actionName)
    {
        if (!IsOperatorLocked) return true;
        StatusText = $"LOCKED: Unlock operator controls before attempting to {actionName}.";
        return false;
    }

    public async Task ToggleOperatorLockAsync()
    {
        if (!IsOperatorLocked)
        {
            IsOperatorLocked = true;
            if (_persistence != null)
                await _persistence.SaveOperatorPinAsync(true, null);
            StatusText = "Broadcast controls locked against accidental changes.";
        }
        else
        {
            if (HasOperatorPin && OperatorUnlockPromptRequested != null)
            {
                bool verified = await OperatorUnlockPromptRequested("Enter Operator PIN to unlock controls:");
                if (!verified)
                {
                    StatusText = "Unlock cancelled / invalid PIN.";
                    return;
                }
            }
            IsOperatorLocked = false;
            if (_persistence != null)
                await _persistence.SaveOperatorPinAsync(false, null);
            StatusText = "Broadcast controls unlocked.";
        }
    }

    private void BrowseTickerSourceFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Ticker Text, CSV, or RSS XML File",
            Filter = "Ticker Files (*.txt;*.csv;*.xml;*.rss)|*.txt;*.csv;*.xml;*.rss|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            TickerSourceLocation = dlg.FileName;
            var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            TickerSourceType = ext switch
            {
                ".csv" => TickerDataSourceType.CSV,
                ".xml" or ".rss" => TickerDataSourceType.RSS,
                _ => TickerDataSourceType.TextFile
            };
            _ = SyncTickerFeedAsync();
        }
    }

    public async Task SyncTickerFeedAsync()
    {
        if (string.IsNullOrWhiteSpace(TickerSourceLocation))
        {
            TickerFeedStatus = "Enter RSS URL or browse local file first";
            return;
        }
        try
        {
            TickerFeedStatus = "Fetching feed...";
            var text = await _tickerFeed.FetchTickerTextAsync(TickerSourceType, TickerSourceLocation);
            if (!string.IsNullOrWhiteSpace(text))
            {
                TickerText = text;
                IsTickerEnabled = true;
                TickerFeedStatus = $"Synced ({DateTime.Now:HH:mm:ss})";
                StatusText = "Ticker updated from live data source.";
            }
            else
            {
                TickerFeedStatus = "No items found in source";
            }
        }
        catch (Exception ex)
        {
            TickerFeedStatus = $"Feed error: {ex.Message}";
        }
    }

    private void BrowseSubtitleFile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select SubRip (.srt) Subtitle File",
            Filter = "SubRip Subtitles (*.srt)|*.srt|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            if (_playbackEngine is FFmpegPlaybackEngine eng)
            {
                eng.SetSubtitles(dlg.FileName);
            }
            SubtitlePathDisplay = Path.GetFileName(dlg.FileName);
            IsSubtitlesEnabled = true;
            StatusText = $"Loaded closed-caption subtitle file: {SubtitlePathDisplay}";
        }
    }

    private void ClearSubtitles()
    {
        if (_playbackEngine is FFmpegPlaybackEngine eng)
        {
            eng.SetSubtitles(null);
        }
        if (_cgEngine != null)
        {
            _cgEngine.ActiveSubtitleText = null;
        }
        SubtitlePathDisplay = "(Auto sidecar .srt or Browse)";
        StatusText = "Cleared manual subtitle file.";
    }

    public void Cleanup()
    {
        bool flushNeeded = _hasPendingPlaylistSave;
        _hasPendingPlaylistSave = false;
        _saveDebounceCts?.Cancel();
        _saveDebounceCts?.Dispose();
        _saveDebounceCts = null;

        if (flushNeeded && _persistence != null)
        {
            try
            {
                var snapshot = PlaylistItems.Select(vm => vm.ToPlaylistItem()).ToList();
                string playlistName = CurrentPlaylistName;
                bool loop = LoopPlaylist;
                bool autoPlayNext = AutoPlayNext;
                Task.Run(() => SaveSnapshotCoreAsync(playlistName, snapshot, loop, autoPlayNext)).Wait(2000);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Cleanup", "Pending playlist flush timed out on cleanup.", ex);
            }
        }

        _wallClockTimer?.Stop();

        if (_onStateChanged != null) _playbackEngine.StateChanged -= _onStateChanged;
        if (_onClipStarted != null) _playbackEngine.ClipStarted -= _onClipStarted;
        if (_onClipEnded != null) _playbackEngine.ClipEnded -= _onClipEnded;
        if (_onPositionChanged != null) _playbackEngine.PositionChanged -= _onPositionChanged;
        if (_onErrorOccurred != null) _playbackEngine.ErrorOccurred -= _onErrorOccurred;

        if (_playbackEngine is FFmpegPlaybackEngine concreteEngine)
        {
            if (_onClipCued != null) concreteEngine.ClipCued -= _onClipCued;
            if (_onAudioLevelChanged != null) concreteEngine.AudioLevelChanged -= _onAudioLevelChanged;
            concreteEngine.AutoFillHandler = null;
            concreteEngine.TemplateResolver = null;
        }

        if (_cgEngine != null && _onCgSettingsChanged != null)
            _cgEngine.OverlaySettingsChanged -= _onCgSettingsChanged;

        if (_watchFolder != null)
        {
            if (_onWatchMediaDiscovered != null) _watchFolder.MediaDiscovered -= _onWatchMediaDiscovered;
            if (_onWatchError != null) _watchFolder.WatchError -= _onWatchError;
            _watchFolder.StopWatching();
        }

        if (_outputDevice != null && _onPreviewBitmapChanged != null)
            _outputDevice.PreviewBitmapChanged -= _onPreviewBitmapChanged;

        if (_ndiOutput != null && _onNdiStatusChanged != null)
            _ndiOutput.StatusChanged -= _onNdiStatusChanged;

        if (_deckLinkOutput != null && _onDeckLinkStatusChanged != null)
            _deckLinkOutput.StatusChanged -= _onDeckLinkStatusChanged;

        if (_playLogger is PlayLoggerService pls && _onPlayLogRecorded != null)
            pls.LogRecorded -= _onPlayLogRecorded;

        if (_scheduler != null)
        {
            if (_onScheduleTriggered != null) _scheduler.ScheduleTriggered -= _onScheduleTriggered;
            if (_onConflictDetected != null) _scheduler.ConflictDetected -= _onConflictDetected;
        }

        if (_hotkeys != null && _onHotkeyPressed != null)
            _hotkeys.HotkeyPressed -= _onHotkeyPressed;

        if (_optimizer != null)
        {
            if (_onOptimizerStatusChanged != null) _optimizer.StatusChanged -= _onOptimizerStatusChanged;
            if (_onClipOptimized != null) _optimizer.ClipOptimized -= _onClipOptimized;
        }

        _pvwDecoder?.Dispose();
        _pvwDecoder = null;
        _tickerFeed.StopPolling();
        _currentProcess.Dispose();
    }

    public ISet<string> GetActivePlaylistFilePaths()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vm in PlaylistItems)
        {
            if (!string.IsNullOrWhiteSpace(vm.MediaItem.FilePath))
                set.Add(vm.MediaItem.FilePath);
        }
        return set;
    }

    private void ApplyOptimizedClipPath(ClipOptimizedArgs args)
    {
        bool swapped = false;
        foreach (var vm in PlaylistItems)
        {
            if (!string.Equals(vm.MediaItem.FilePath, args.SourcePath, StringComparison.OrdinalIgnoreCase))
                continue;
            // Never swap the file path of the clip currently playing on air.
            if (CurrentItem?.Id == vm.MediaItem.Id && PlaybackState != PlaybackState.Stopped)
                continue;

            vm.MediaItem.FilePath = args.OptimizedPath;
            vm.MediaItem.Width = args.TargetSpec.Width;
            vm.MediaItem.Height = args.TargetSpec.Height;
            vm.MediaItem.FrameRate = args.TargetSpec.FrameRate;
            vm.MediaItem.VideoCodec = "Progressive";
            vm.MediaItem.AudioCodec = "48.00KHz 2Ch";
            vm.RefreshDisplay();
            swapped = true;
        }

        if (swapped)
        {
            _ = SyncEnginePlaylistAsync();
            _ = PersistPlaylistSafeAsync();
        }
    }

    private void RefreshPlaylistLists(IEnumerable<string> names)
    {
        SavedPlaylistNames.Clear();
        foreach (var n in names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x))
            SavedPlaylistNames.Add(n);
        if (!SavedPlaylistNames.Contains(CurrentPlaylistName))
            SavedPlaylistNames.Add(CurrentPlaylistName);
        if (!SavedPlaylistNames.Contains(ScheduleTargetPlaylistName))
            ScheduleTargetPlaylistName = CurrentPlaylistName;
        RefreshFillerPlaylistOptions();
    }

    private void RefreshFillerPlaylistOptions()
    {
        var current = SelectedFillerPlaylistName;
        FillerPlaylistOptions.Clear();
        FillerPlaylistOptions.Add("(Loop Active Rundown)");
        foreach (var n in SavedPlaylistNames)
            FillerPlaylistOptions.Add(n);
        SelectedFillerPlaylistName = FillerPlaylistOptions.Contains(current) ? current : "(Loop Active Rundown)";
    }

    private Task RunOnUiAsync(Action action)
    {
        if (_dispatcher == null || _dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return _dispatcher.InvokeAsync(action).Task;
    }

    internal static WriteableBitmap? CreateFrozenBitmapFromFrame(IFrame frame)
    {
        if (frame == null || frame.Data == IntPtr.Zero || frame.Width <= 0 || frame.Height <= 0 || frame.Stride <= 0)
            return null;
        try
        {
            var wb = new WriteableBitmap(frame.Width, frame.Height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
            int size = frame.Stride * frame.Height;
            wb.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Data, size, frame.Stride);
            wb.Freeze();
            return wb;
        }
        catch
        {
            return null;
        }
    }

    public static (int Width, int Height, double Fps) ResolveModeDimensions(DeckLinkVideoMode mode)
    {
        var spec = VideoModeCatalog.Resolve(mode);
        return (spec.Width, spec.Height, spec.FrameRate);
    }

    private void ReorderIndices()
    {
        for (int i = 0; i < PlaylistItems.Count; i++)
        {
            PlaylistItems[i].Index = i;
        }
    }

    public static bool EvaluateIsMissingFile(MediaItem item)
    {
        if (item == null) return true;
        if (item.IsCorrupt) return true;
        if (string.IsNullOrWhiteSpace(item.FilePath)) return item.IsMissing;
        if (item.FilePath.Contains("://", StringComparison.Ordinal)) return false;
        return !File.Exists(item.FilePath);
    }

    public static string FormatMediaSummary(MediaItem item, bool isMissing = false)
    {
        if (item == null) return string.Empty;
        if (IsLiveOrStreamUri(item.FilePath))
        {
            return item.Width > 0 && item.Height > 0
                ? $"{item.Width}x{item.Height}@{(item.FrameRate > 0 ? item.FrameRate : 25.0):0.00} LIVE"
                : "LIVE STREAM";
        }

        if (item.MediaType == MediaType.Audio)
        {
            var audioOnly = !string.IsNullOrWhiteSpace(item.AudioCodec) ? item.AudioCodec : "Audio";
            return isMissing ? $"MISSING | {audioOnly}" : audioOnly;
        }

        if (item.Width > 0 && item.Height > 0)
        {
            if (item.MediaType == MediaType.Image)
            {
                var imgText = $"{item.Width}x{item.Height} Still Image";
                return isMissing ? $"MISSING | {imgText}" : imgText;
            }

            double fps = item.FrameRate > 0 ? item.FrameRate : 25.0;
            string aspect = FormatAspectRatioLabel(item.Width, item.Height);
            string scan = ResolveScanLabel(item.VideoCodec);
            string audioPart = !string.IsNullOrWhiteSpace(item.AudioCodec) ? $" {item.AudioCodec}" : string.Empty;
            string summary = $"{item.Width}x{item.Height}@{fps:0.00} {aspect} {scan}{audioPart}";
            return isMissing ? $"MISSING | {summary}" : summary;
        }

        return isMissing ? "MISSING FILE" : item.MediaType.ToString();
    }

    private static string ResolveScanLabel(string? videoCodec)
    {
        if (string.IsNullOrWhiteSpace(videoCodec)) return "Progressive";
        if (videoCodec.Contains("Field1First", StringComparison.OrdinalIgnoreCase) ||
            videoCodec.Contains("Interlaced", StringComparison.OrdinalIgnoreCase))
            return "Field1First";
        if (videoCodec.Contains("Field2First", StringComparison.OrdinalIgnoreCase))
            return "Field2First";
        if (videoCodec.Contains("Mixed", StringComparison.OrdinalIgnoreCase))
            return "Mixed";
        return "Progressive";
    }

    private static string FormatAspectRatioLabel(int width, int height)
    {
        if (width <= 0 || height <= 0) return "16:9";
        int a = width, b = height;
        while (b != 0)
        {
            int t = a % b;
            a = b;
            b = t;
        }
        return a > 0 ? $"{width / a}:{height / a}" : "16:9";
    }

    private static bool NeedsTelemetryProbe(MediaItem media) =>
        !IsLiveOrStreamUri(media.FilePath) &&
        media.MediaType != MediaType.Image &&
        (media.Width <= 0 ||
         media.Height <= 0 ||
         media.Duration <= TimeSpan.Zero ||
         media.Duration == TimeSpan.FromSeconds(30) ||
         string.IsNullOrWhiteSpace(media.VideoCodec) ||
         string.Equals(media.VideoCodec, "MF/H264-HEVC", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(media.AudioCodec, "MF/PCM-Audio", StringComparison.OrdinalIgnoreCase));

    private async Task BackfillMediaTelemetryAsync(IReadOnlyList<PlaylistItemViewModel> items)
    {
        bool anyUpdated = false;
        var metadataCache = new Dictionary<string, MediaMetadata>(StringComparer.OrdinalIgnoreCase);

        foreach (var vm in items)
        {
            var media = vm.MediaItem;
            bool missing = EvaluateIsMissingFile(media);
            if (missing != media.IsMissing)
            {
                media.IsMissing = missing;
                anyUpdated = true;
                await RunOnUiAsync(() => vm.RefreshDisplay());
            }
            if (missing || !NeedsTelemetryProbe(media)) continue;

            try
            {
                if (!metadataCache.TryGetValue(media.FilePath, out var meta))
                {
                    using var dec = _decoderFactory.CreateDecoder(media.FilePath);
                    meta = await dec.ReadMetadataAsync(media.FilePath);
                    metadataCache[media.FilePath] = meta;
                }

                bool itemChanged = false;
                if (meta.Duration > TimeSpan.Zero &&
                    (media.Duration <= TimeSpan.Zero || media.Duration == TimeSpan.FromSeconds(30)) &&
                    media.Duration != meta.Duration)
                {
                    media.Duration = meta.Duration;
                    itemChanged = true;
                }
                if (meta.Width > 0 && media.Width != meta.Width)
                {
                    media.Width = meta.Width;
                    itemChanged = true;
                }
                if (meta.Height > 0 && media.Height != meta.Height)
                {
                    media.Height = meta.Height;
                    itemChanged = true;
                }
                if (meta.FrameRate > 0 && Math.Abs(media.FrameRate - meta.FrameRate) > 0.001)
                {
                    media.FrameRate = meta.FrameRate;
                    itemChanged = true;
                }
                if (!string.IsNullOrWhiteSpace(meta.VideoCodec) &&
                    !string.Equals(media.VideoCodec, meta.VideoCodec, StringComparison.Ordinal))
                {
                    media.VideoCodec = meta.VideoCodec;
                    itemChanged = true;
                }
                if (!string.IsNullOrWhiteSpace(meta.AudioCodec) &&
                    !string.Equals(media.AudioCodec, meta.AudioCodec, StringComparison.Ordinal))
                {
                    media.AudioCodec = meta.AudioCodec;
                    itemChanged = true;
                }
                if (meta.FileSize > 0 && media.FileSize != meta.FileSize)
                {
                    media.FileSize = meta.FileSize;
                    itemChanged = true;
                }

                if (itemChanged)
                {
                    anyUpdated = true;
                    await RunOnUiAsync(() => vm.RefreshDisplay());
                }
            }
            catch { }
        }

        if (anyUpdated)
        {
            await RunOnUiAsync(() =>
            {
                UpdatePlaylistTotals();
                UpdatePredictedAirTimes();
            });
            await PersistPlaylistSafeAsync();
        }
    }

    private static MediaType GetMediaType(string file)
    {
        var ext = Path.GetExtension(file).ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".mkv" or ".mov" or ".avi" or ".mpg" or ".mpeg" or ".ts" or ".wmv" or ".m4v" or ".vob" or ".3gp" => MediaType.Video,
            ".mp3" or ".wav" or ".aac" or ".m4a" => MediaType.Audio,
            ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff" => MediaType.Image,
            _ => MediaType.Video
        };
    }

    private sealed record JingleDto(int Index, string? FilePath);
}

public partial class PlaylistItemViewModel : ObservableObject
{
    public MediaItem MediaItem { get; }

    [ObservableProperty] private int _index;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isCuedNext;
    [ObservableProperty] private bool _isPlayed;
    [ObservableProperty] private bool _isMissingFile;
    [ObservableProperty] private TransitionType _transition = TransitionType.Cut;
    [ObservableProperty] private TimeSpan _transitionDuration = TimeSpan.FromSeconds(0.5);
    [ObservableProperty] private string _predictedStartDisplay = "--:--:--";
    [ObservableProperty] private string _predictedEndDisplay = "--:--:--";
    [ObservableProperty] private Guid? _cgTemplateId;
    [ObservableProperty] private string _cgTemplateName = string.Empty;
    [ObservableProperty] private TimeSpan? _fixedStartTime;

    public bool IsFixedStartTime => FixedStartTime.HasValue;

    partial void OnFixedStartTimeChanged(TimeSpan? value) => OnPropertyChanged(nameof(IsFixedStartTime));

    public PlaylistItemViewModel(
        MediaItem mediaItem,
        int index,
        TransitionType transition = TransitionType.Cut,
        TimeSpan? transitionDuration = null,
        Guid? cgTemplateId = null,
        string? cgTemplateName = null,
        TimeSpan? fixedStartTime = null)
    {
        MediaItem = mediaItem;
        Index = index;
        Transition = transition;
        if (transitionDuration.HasValue) TransitionDuration = transitionDuration.Value;
        CgTemplateId = cgTemplateId;
        CgTemplateName = cgTemplateName ?? string.Empty;
        _fixedStartTime = fixedStartTime.HasValue ? MainWindowViewModel.NormalizeTimeOfDay(fixedStartTime.Value) : null;
        _isMissingFile = MainWindowViewModel.EvaluateIsMissingFile(mediaItem);
    }

    public int DisplayNumber => Index + 1;

    public string FilePathDisplay => MediaItem.FilePath;

    public string MediaSummary => MainWindowViewModel.FormatMediaSummary(MediaItem, IsMissingFile);

    partial void OnIndexChanged(int value) => OnPropertyChanged(nameof(DisplayNumber));

    public TimeSpan EffectiveDuration => MediaItem.HasValidOutPoint && MediaItem.OutPoint > MediaItem.InPoint
        ? MediaItem.OutPoint - MediaItem.InPoint
        : MediaItem.Duration;

    public string DurationFormatted =>
        EffectiveDuration <= TimeSpan.Zero && MainWindowViewModel.IsLiveOrStreamUri(MediaItem.FilePath)
            ? "LIVE"
            : EffectiveDuration.ToString(@"hh\:mm\:ss");

    public string TrimSummary =>
        MediaItem.HasValidOutPoint && MediaItem.OutPoint > MediaItem.InPoint
            ? $"{MediaItem.InPoint:mm\\:ss}-{MediaItem.OutPoint:mm\\:ss}"
            : (MediaItem.InPoint > TimeSpan.Zero ? $"{MediaItem.InPoint:mm\\:ss}+" : "Full");

    public string DisplayName => $"{Index + 1}. {MediaItem.Name} ({EffectiveDuration:hh\\:mm\\:ss})";

    public void RefreshDisplay()
    {
        IsMissingFile = MainWindowViewModel.EvaluateIsMissingFile(MediaItem);
        OnPropertyChanged(nameof(EffectiveDuration));
        OnPropertyChanged(nameof(DurationFormatted));
        OnPropertyChanged(nameof(TrimSummary));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(CgTemplateName));
        OnPropertyChanged(nameof(FilePathDisplay));
        OnPropertyChanged(nameof(MediaSummary));
    }

    public PlaylistItem ToPlaylistItem()
    {
        return new PlaylistItem
        {
            MediaItemId = MediaItem.Id,
            MediaItem = MediaItem,
            Order = Index,
            Transition = Transition,
            TransitionDuration = TransitionDuration,
            FixedStartTime = FixedStartTime,
            CGTemplateId = CgTemplateId
        };
    }
}

public partial class JinglePadViewModel : ObservableObject
{
    public int Index { get; }
    [ObservableProperty] private string _label;
    [ObservableProperty] private string? _filePath;
    public ICommand TriggerCommand { get; }
    public ICommand AssignCommand { get; }

    public JinglePadViewModel(
        int index,
        string label,
        string? filePath,
        Func<JinglePadViewModel, Task> onTrigger,
        Action<JinglePadViewModel> onAssign)
    {
        Index = index;
        _label = label;
        _filePath = filePath;
        TriggerCommand = new AsyncRelayCommand(() => onTrigger(this));
        AssignCommand = new RelayCommand(() => onAssign(this));
    }
}
