using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using InstaStream.Engine.Graphics;
using InstaStream.Engine.Output;

namespace InstaStream.Engine.Playback;

/// <summary>
/// Broadcast playout playback engine.
/// Coordinates real media decoding (video + audio), SkiaSharp CG/transition compositing,
/// gapless next-clip pre-warming, As-Run logging, playback timing, VU metering,
/// WPF preview output, NAudio playback, NDI output, and playlist progression.
/// </summary>
public class FFmpegPlaybackEngine : IPlaybackEngine
{
    public event EventHandler<PlaybackState>? StateChanged;
    public event EventHandler<MediaItem>? ClipStarted;
    public event EventHandler<MediaItem>? ClipCued;
    public event EventHandler<MediaItem>? ClipEnded;
    public event EventHandler<PositionChangedArgs>? PositionChanged;
    public event EventHandler<string>? ErrorOccurred;
    public event EventHandler<IFrame>? FrameReady;
    public event EventHandler<IAudioFrame>? AudioFrameReady;
    public event EventHandler<AudioLevelArgs>? AudioLevelChanged;
    public event EventHandler? PlaylistCompleted;

    /// <summary>Optional async handler invoked when a non-looping playlist finishes; return true if a Filler playlist was loaded &amp; started.</summary>
    public Func<Task<bool>>? AutoFillHandler { get; set; }

    /// <summary>Optional async lookup for PlaylistItem.CGTemplateId when not pre-hydrated.</summary>
    public Func<Guid, Task<CGTemplate?>>? TemplateResolver { get; set; }

    private readonly IMediaDecoderFactory _decoderFactory;
    private IOutputDevice? _outputDevice;
    private IAudioOutput? _audioOutput;
    private INdiOutputService? _ndiOutput;
    private IDeckLinkOutputService? _deckLinkOutput;
    private SkiaCGOverlayEngine? _cgEngine;
    private IPlayLogger? _playLogger;

    private CancellationTokenSource _cts = new();
    private Task? _playbackTask;
    private readonly object _stateLock = new();
    private readonly object _preloadLock = new();
    private readonly SemaphoreSlim _transitionGate = new(1, 1);
    private readonly AsyncLocal<int> _transitionDepth = new();
    private long _playbackGeneration;
    private bool _disposed;

    private MediaItem? _currentItem;
    private PlaylistItem? _currentPlaylistItem;
    private Playlist? _currentPlaylist;
    private int _currentItemIndex = -1;
    private PlaybackState _state = PlaybackState.Stopped;
    private double _speed = 1.0;
    private double _volume = 1.0;
    private bool _isMuted = false;

    private IMediaDecoder? _currentDecoder;
    private IMediaDecoder? _preloadedDecoder;
    private string? _preloadedFilePath;
    private Guid _preloadedMediaItemId;
    private AudioTrackSelection _preloadedAudioTrack = AudioTrackSelection.Auto;
    private MediaMetadata? _preloadedMetadata;
    private bool _preloadRequested;

    private VideoFrame? _dissolveSnapshot;
    private VideoFrame? _lastFrameSnapshot;
    private DateTime _clipPlaybackStartUtc;
    private bool _clipLogged;
    private bool _clipCgApplied;
    private bool _lastCgWasClipAuto;
    private float _transitionAudioGain = 1.0f;
    private IReadOnlyList<SubtitleCue> _activeSubtitles = Array.Empty<SubtitleCue>();
    private string? _explicitSubtitleOverride;

    private TransitionType _nextItemTransition = TransitionType.Cut;
    private TimeSpan _position = TimeSpan.Zero;
    private TimeSpan _lastAudioPosition = TimeSpan.Zero;
    private TimeSpan _duration = TimeSpan.Zero;
    private double _smoothedLeftPeak = 0.0;
    private double _smoothedRightPeak = 0.0;
    private DateTime _lastSlowFrameLogUtc = DateTime.MinValue;
    private readonly TimeSpan _defaultFrameInterval = TimeSpan.FromMilliseconds(40); // 25 fps

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    public PlaybackState State
    {
        get => _state;
        private set
        {
            if (_state != value)
            {
                _state = value;
                StateChanged?.Invoke(this, value);
            }
        }
    }

    public MediaItem? CurrentItem => _currentItem;
    public TimeSpan Position => _position;
    public TimeSpan Duration => _duration;
    public double Speed { get => _speed; set => _speed = Math.Clamp(value, 0.1, 4.0); }
    public bool LoopPlaylist { get; set; }
    public bool LoopClip { get; set; }
    public bool AutoPlayNext { get; set; } = true;
    public AspectRatioMode DefaultAspectRatioMode { get; set; } = AspectRatioMode.Letterbox;
    public bool AutoLoudnessNormalization { get; set; } = false;
    public double TargetLoudnessLufs { get; set; } = -23.0;
    public bool EnableSoftLimiter { get; set; } = true;
    public string? ActiveSubtitlePath { get; private set; }
    public bool IsCued => _currentItem != null && State == PlaybackState.Paused;

    public double Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0.0, 2.0);
            if (_audioOutput != null) _audioOutput.Volume = _volume;
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            _isMuted = value;
            if (_audioOutput != null) _audioOutput.IsMuted = value;
        }
    }

    public FFmpegPlaybackEngine(
        IOutputDevice? outputDevice = null,
        IAudioOutput? audioOutput = null,
        IMediaDecoderFactory? decoderFactory = null,
        INdiOutputService? ndiOutput = null,
        SkiaCGOverlayEngine? cgEngine = null,
        IPlayLogger? playLogger = null,
        IDeckLinkOutputService? deckLinkOutput = null)
    {
        _outputDevice = outputDevice;
        _audioOutput = audioOutput;
        _decoderFactory = decoderFactory ?? new MediaDecoderFactory();
        _ndiOutput = ndiOutput;
        _cgEngine = cgEngine;
        _playLogger = playLogger;
        _deckLinkOutput = deckLinkOutput;

        if (_audioOutput != null)
        {
            _audioOutput.Volume = _volume;
            _audioOutput.IsMuted = _isMuted;
        }
    }

    public void SetOutputDevice(IOutputDevice outputDevice)
    {
        _outputDevice = outputDevice;
    }

    public void SetAudioOutput(IAudioOutput audioOutput)
    {
        _audioOutput = audioOutput;
        if (_audioOutput != null)
        {
            _audioOutput.Volume = _volume;
            _audioOutput.IsMuted = _isMuted;
        }
    }

    public void SetNdiOutput(INdiOutputService ndiOutput)
    {
        _ndiOutput = ndiOutput;
    }

    public void SetDeckLinkOutput(IDeckLinkOutputService deckLinkOutput)
    {
        _deckLinkOutput = deckLinkOutput;
    }

    /// <summary>
    /// Replaces the playlist reference without interrupting currently playing media.
    /// Keeps the active item index synchronized across queue add/remove/reorder edits.
    /// </summary>
    public void UpdatePlaylist(Playlist playlist)
    {
        _currentPlaylist = playlist;
        if (playlist == null || playlist.Items == null || !playlist.Items.Any())
        {
            _currentItemIndex = -1;
            InvalidatePreloadedDecoder();
            return;
        }

        if (_currentItem != null)
        {
            var ordered = playlist.Items.OrderBy(i => i.Order).ToList();
            _currentItemIndex = ordered.FindIndex(i => i.MediaItem?.Id == _currentItem.Id);
            if (_currentItemIndex >= 0)
            {
                _currentPlaylistItem = ordered[_currentItemIndex];
                var nextIdx = _currentItemIndex + 1;
                var nextItem = nextIdx < ordered.Count
                    ? ordered[nextIdx].MediaItem
                    : ((LoopPlaylist || playlist.Loop) && ordered.Count > 0 ? ordered[0].MediaItem : null);

                lock (_preloadLock)
                {
                    if (_preloadedDecoder != null &&
                        (nextItem == null ||
                         _preloadedMediaItemId != nextItem.Id ||
                         !string.Equals(_preloadedFilePath, nextItem.FilePath, StringComparison.OrdinalIgnoreCase) ||
                         _preloadedAudioTrack != nextItem.AudioTrack))
                    {
                        _preloadedDecoder.Dispose();
                        _preloadedDecoder = null;
                        _preloadedFilePath = null;
                        _preloadedMediaItemId = Guid.Empty;
                        _preloadedAudioTrack = AudioTrackSelection.Auto;
                        _preloadedMetadata = null;
                        _preloadRequested = false;
                    }
                }
            }
        }
        else
        {
            _currentItemIndex = -1;
            InvalidatePreloadedDecoder();
        }
        RefreshNextItemTransitionCache();
    }

    private void InvalidatePreloadedDecoder()
    {
        lock (_preloadLock)
        {
            _preloadedDecoder?.Dispose();
            _preloadedDecoder = null;
            _preloadedFilePath = null;
            _preloadedMediaItemId = Guid.Empty;
            _preloadedAudioTrack = AudioTrackSelection.Auto;
            _preloadedMetadata = null;
            _preloadRequested = false;
        }
    }

    public void SetCgEngine(SkiaCGOverlayEngine cgEngine) => _cgEngine = cgEngine;
    public void SetPlayLogger(IPlayLogger playLogger) => _playLogger = playLogger;

    private async Task<T> RunSerializedAsync<T>(Func<Task<T>> action)
    {
        if (_transitionDepth.Value > 0)
        {
            return await action().ConfigureAwait(false);
        }

        await _transitionGate.WaitAsync().ConfigureAwait(false);
        _transitionDepth.Value++;
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _transitionDepth.Value--;
            _transitionGate.Release();
        }
    }

    private Task RunSerializedAsync(Func<Task> action) =>
        RunSerializedAsync(async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        });

    public Task<bool> LoadPlaylistAsync(Playlist playlist) =>
        RunSerializedAsync(() => LoadPlaylistCoreAsync(playlist));

    private async Task<bool> LoadPlaylistCoreAsync(Playlist playlist)
    {
        if (playlist == null || playlist.Items == null || !playlist.Items.Any())
        {
            _currentPlaylist = playlist;
            _currentItemIndex = -1;
            return false;
        }

        _currentPlaylist = playlist;
        _currentItemIndex = 0;
        var ordered = playlist.Items.OrderBy(i => i.Order).ToList();
        _currentPlaylistItem = ordered[0];
        return await LoadItemCoreAsync(_currentPlaylistItem.MediaItem).ConfigureAwait(false);
    }

    public Task<bool> LoadItemAsync(MediaItem? item) =>
        RunSerializedAsync(() => LoadItemCoreAsync(item));

    private async Task<bool> LoadItemCoreAsync(MediaItem? item)
    {
        if (item == null)
        {
            CloseCurrentDecoder();
            _currentItem = null;
            _position = TimeSpan.Zero;
            _duration = TimeSpan.Zero;
            return false;
        }

        CloseCurrentDecoder();
        _preloadRequested = false;
        _clipCgApplied = false;
        _transitionAudioGain = 1.0f;

        try
        {
            MediaMetadata? metadata = null;
            IMediaDecoder? preloaded = null;

            lock (_preloadLock)
            {
                if (_preloadedDecoder != null &&
                    (_preloadedMediaItemId == Guid.Empty || _preloadedMediaItemId == item.Id) &&
                    string.Equals(_preloadedFilePath, item.FilePath, StringComparison.OrdinalIgnoreCase) &&
                    _preloadedAudioTrack == item.AudioTrack)
                {
                    preloaded = _preloadedDecoder;
                    metadata = _preloadedMetadata;
                    _preloadedDecoder = null;
                    _preloadedFilePath = null;
                    _preloadedMediaItemId = Guid.Empty;
                    _preloadedAudioTrack = AudioTrackSelection.Auto;
                    _preloadedMetadata = null;
                }
            }

            if (preloaded != null && metadata != null)
            {
                _currentDecoder = preloaded;
            }
            else
            {
                _currentDecoder = _decoderFactory.CreateDecoder(item.FilePath);
                if (_currentDecoder is MediaFoundationVideoDecoder mfDec)
                {
                    mfDec.PreferredAudioTrackIndex = ResolveAudioTrackPreference(item.AudioTrack);
                    await mfDec.OpenAsync(item.FilePath).ConfigureAwait(false);
                    metadata = mfDec.LastOpenedMetadata ?? await mfDec.ReadMetadataAsync(item.FilePath).ConfigureAwait(false);
                }
                else
                {
                    metadata = await _currentDecoder.ReadMetadataAsync(item.FilePath).ConfigureAwait(false);
                    await _currentDecoder.OpenAsync(item.FilePath).ConfigureAwait(false);
                }
            }

            if (metadata.Duration > TimeSpan.Zero) item.Duration = metadata.Duration;
            if (metadata.Width > 0) item.Width = metadata.Width;
            if (metadata.Height > 0) item.Height = metadata.Height;
            if (metadata.FrameRate > 0) item.FrameRate = metadata.FrameRate;
            if (!string.IsNullOrEmpty(metadata.VideoCodec)) item.VideoCodec = metadata.VideoCodec;
            if (!string.IsNullOrEmpty(metadata.AudioCodec)) item.AudioCodec = metadata.AudioCodec;
            if (metadata.FileSize > 0) item.FileSize = metadata.FileSize;

            bool isLiveOrStream = item.MediaType == MediaType.Stream ||
                (!string.IsNullOrEmpty(item.FilePath) && FfmpegStreamDecoder.IsStreamUri(item.FilePath));
            var resolvedDuration = metadata.Duration > TimeSpan.Zero
                ? metadata.Duration
                : (!isLiveOrStream ? item.Duration : TimeSpan.Zero);

            _currentItem = item;
            _duration = item.HasValidOutPoint && item.OutPoint > item.InPoint
                ? item.OutPoint - item.InPoint
                : resolvedDuration;

            _position = item.InPoint;
            _lastAudioPosition = item.InPoint;
            if (item.InPoint > TimeSpan.Zero)
            {
                await _currentDecoder.SeekAsync(item.InPoint).ConfigureAwait(false);
            }

            _clipLogged = false;
            LoadClipSubtitles(item.FilePath);
            RefreshNextItemTransitionCache();
            return true;
        }
        catch (Exception ex)
        {
            item.IsCorrupt = true;
            item.ErrorMessage = ex.Message;
            ErrorOccurred?.Invoke(this, $"Failed to load '{item.Name}': {ex.Message}");
            CloseCurrentDecoder();
            return false;
        }
    }

    private async Task StopLoopOnlyAsync()
    {
        Task? runningTask;
        lock (_stateLock)
        {
            _playbackGeneration++;
            _cts.Cancel();
            runningTask = _playbackTask;
            _playbackTask = null;
        }

        if (runningTask != null)
        {
            try { await runningTask.ConfigureAwait(false); } catch { }
        }
    }

    public Task<bool> PlayAsync() => RunSerializedAsync(PlayCoreAsync);

    private async Task<bool> PlayCoreAsync()
    {
        if (_currentItem == null)
        {
            if (_currentPlaylist != null && _currentPlaylist.Items.Any())
            {
                var first = _currentPlaylist.Items.OrderBy(i => i.Order).First().MediaItem;
                if (!await LoadItemCoreAsync(first).ConfigureAwait(false)) return false;
            }
            else
            {
                return false;
            }
        }

        Task? previousTask = null;
        lock (_stateLock)
        {
            if (_disposed) return false;
            if (State == PlaybackState.Playing && _playbackTask != null && !_playbackTask.IsCompleted)
            {
                return true;
            }
            previousTask = _playbackTask;
        }

        // Wait for any previous paused/stopping loop to exit cleanly before touching the output/decoder
        if (previousTask != null)
        {
            _cts.Cancel();
            try { await previousTask.ConfigureAwait(false); } catch { }
        }

        // Ensure output devices are running BEFORE launching PlaybackLoop so the first frames are never dropped
        if (_outputDevice != null && !_outputDevice.IsRunning)
        {
            await _outputDevice.StartAsync().ConfigureAwait(false);
        }
        if (_audioOutput != null)
        {
            await _audioOutput.StartAsync().ConfigureAwait(false);
        }

        CancellationToken token;
        long generation;
        lock (_stateLock)
        {
            if (_disposed) return false;
            if (State == PlaybackState.Playing && _playbackTask != null && !_playbackTask.IsCompleted)
            {
                return true;
            }

            State = PlaybackState.Playing;
            _cts.Cancel();
            _cts.Dispose();
            _cts = new CancellationTokenSource();
            token = _cts.Token;
            generation = ++_playbackGeneration;
            if (_clipPlaybackStartUtc == default || !_clipLogged)
            {
                _clipPlaybackStartUtc = DateTime.UtcNow;
                _clipLogged = false;
            }
            _playbackTask = StartDedicatedPlaybackThread(token, generation);
        }

        await ApplyClipCgTemplateIfSetAsync().ConfigureAwait(false);
        ClipStarted?.Invoke(this, _currentItem!);
        return true;
    }

    private Task StartDedicatedPlaybackThread(CancellationToken token, long generation)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                // Keep video playback below "Pro Audio" so it never competes with audio engine / audiodg.exe.
                using var boost = RealTimePriority.BoostCurrentThread("Playback", ThreadPriority.AboveNormal);
                PlaybackLoop(token, generation).GetAwaiter().GetResult();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "InstaStream-Playback"
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return tcs.Task;
    }

    public Task PauseAsync() => RunSerializedAsync(PauseCoreAsync);

    private async Task PauseCoreAsync()
    {
        lock (_stateLock)
        {
            if (State != PlaybackState.Playing) return;
            State = PlaybackState.Paused;
            // Audio output clears its buffer on StopAsync, so rewind audio cursor to match video position on resume.
            _lastAudioPosition = _position;
            _playbackGeneration++;
            _cts.Cancel();
        }

        if (_audioOutput != null)
        {
            await _audioOutput.StopAsync().ConfigureAwait(false);
        }
        ResetAudioMeters();
    }

    public Task StopAsync() => RunSerializedAsync(StopCoreAsync);

    private async Task StopCoreAsync()
    {
        var endedItem = _currentItem;
        if (endedItem != null && !_clipLogged)
        {
            await LogClipCompletionAsync(endedItem, PlaybackState.Stopped).ConfigureAwait(false);
        }

        Task? loopTask;
        bool clearClipCg;

        lock (_stateLock)
        {
            _playbackGeneration++;
            _cts.Cancel();
            loopTask = _playbackTask;
            _playbackTask = null;
            _position = TimeSpan.Zero;
            _lastAudioPosition = TimeSpan.Zero;
            _duration = TimeSpan.Zero;
            State = PlaybackState.Stopped;
            _currentItemIndex = -1;

            CloseCurrentDecoder();
            _currentItem = null;
            _currentPlaylistItem = null;
            clearClipCg = _lastCgWasClipAuto;
            _lastCgWasClipAuto = false;
            _activeSubtitles = Array.Empty<SubtitleCue>();
            ActiveSubtitlePath = null;
            if (_cgEngine != null) _cgEngine.ActiveSubtitleText = null;
            DisposeSnapshots();
        }

        if (clearClipCg && _cgEngine != null)
        {
            await _cgEngine.ClearAsync().ConfigureAwait(false);
        }

        if (loopTask != null)
        {
            try { await loopTask.ConfigureAwait(false); } catch { }
        }

        if (_audioOutput != null)
        {
            await _audioOutput.StopAsync().ConfigureAwait(false);
        }
        ResetAudioMeters();

        if (_outputDevice != null)
        {
            await _outputDevice.StopAsync().ConfigureAwait(false);
        }
        _ndiOutput?.SendBlackFrame(
            _cgEngine?.CanvasWidth ?? 1920,
            _cgEngine?.CanvasHeight ?? 1080,
            _cgEngine?.CanvasFrameRate ?? 25.0,
            _cgEngine?.IsInterlaced ?? false);
        _deckLinkOutput?.SendBlackFrame();

        if (endedItem != null)
        {
            ClipEnded?.Invoke(this, endedItem);
        }

        VideoFrame.TrimPool();
        AudioFrame.TrimPool();
    }

    public Task NextAsync() => RunSerializedAsync(NextCoreAsync);

    private async Task NextCoreAsync()
    {
        var previousItem = _currentItem;
        await StopLoopOnlyAsync().ConfigureAwait(false);

        if (previousItem != null && !_clipLogged)
        {
            _ = LogClipCompletionAsync(previousItem, PlaybackState.Stopped);
        }

        // Capture last rendered frame as dissolve outgoing frame if next item uses Dissolve
        CaptureDissolveSnapshotFromLast();

        if (_currentPlaylist == null || !_currentPlaylist.Items.Any())
        {
            await StopCoreAsync().ConfigureAwait(false);
            return;
        }

        var items = _currentPlaylist.Items.OrderBy(i => i.Order).ToList();

        if (previousItem != null)
        {
            ClipEnded?.Invoke(this, previousItem);
        }

        bool loopQueue = LoopPlaylist || _currentPlaylist.Loop;
        // Iterate up to items.Count times to skip unreadable items without infinite recursion on Loop playlists
        for (int attempt = 0; attempt < items.Count; attempt++)
        {
            var nextIndex = _currentItemIndex + 1;
            if (nextIndex >= items.Count)
            {
                if (loopQueue)
                {
                    nextIndex = 0;
                }
                else
                {
                    if (AutoFillHandler != null)
                    {
                        try
                        {
                            if (await AutoFillHandler().ConfigureAwait(false))
                                return;
                        }
                        catch (Exception ex)
                        {
                            AppLog.Warn("PlaybackEngine", "AutoFill handler failed.", ex);
                        }
                    }
                    PlaylistCompleted?.Invoke(this, EventArgs.Empty);
                    await StopCoreAsync().ConfigureAwait(false);
                    return;
                }
            }

            _currentItemIndex = nextIndex;
            _currentPlaylistItem = items[nextIndex];
            if (await LoadItemCoreAsync(_currentPlaylistItem.MediaItem).ConfigureAwait(false))
            {
                await PlayCoreAsync().ConfigureAwait(false);
                return;
            }
        }

        await StopCoreAsync().ConfigureAwait(false);
    }

    public Task PreviousAsync() => RunSerializedAsync(PreviousCoreAsync);

    private async Task PreviousCoreAsync()
    {
        if (_currentPlaylist == null || !_currentPlaylist.Items.Any()) return;

        await StopLoopOnlyAsync().ConfigureAwait(false);

        var items = _currentPlaylist.Items.OrderBy(i => i.Order).ToList();
        var prevIndex = _currentItemIndex - 1;

        bool loopQueue = LoopPlaylist || _currentPlaylist.Loop;
        if (prevIndex < 0)
        {
            prevIndex = loopQueue ? items.Count - 1 : 0;
        }

        _currentItemIndex = prevIndex;
        _currentPlaylistItem = items[prevIndex];
        (_audioOutput as NAudioOutput)?.ClearBuffer();
        (_deckLinkOutput as DeckLinkOutputService)?.ResetAudioBuffer();
        if (await LoadItemCoreAsync(_currentPlaylistItem.MediaItem).ConfigureAwait(false))
        {
            await PlayCoreAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Broadcast Cue-and-Hold: loads the selected item at InPoint, renders its first frame to preview + NDI,
    /// and holds in Paused state ready for instant TAKE / PLAY.
    /// </summary>
    public Task<bool> CueItemAsync(int index) =>
        RunSerializedAsync(() => CueItemCoreAsync(index));

    private async Task<bool> CueItemCoreAsync(int index)
    {
        if (_currentPlaylist == null) return false;

        var items = _currentPlaylist.Items.OrderBy(i => i.Order).ToList();
        if (index < 0 || index >= items.Count) return false;

        await StopLoopOnlyAsync().ConfigureAwait(false);
        if (_audioOutput != null) await _audioOutput.StopAsync().ConfigureAwait(false);
        ResetAudioMeters();

        _currentItemIndex = index;
        _currentPlaylistItem = items[index];
        if (!await LoadItemCoreAsync(_currentPlaylistItem.MediaItem).ConfigureAwait(false))
        {
            return false;
        }

        if (_outputDevice != null && !_outputDevice.IsRunning)
        {
            await _outputDevice.StartAsync().ConfigureAwait(false);
        }

        State = PlaybackState.Paused;

        await ApplyClipCgTemplateIfSetAsync().ConfigureAwait(false);

        if (_currentDecoder != null && _currentDecoder.HasVideo)
        {
            using var frame0 = await _currentDecoder.ReadNextFrameAsync().ConfigureAwait(false);
            if (frame0 != null)
            {
                await DeliverVideoFrameAsync(frame0, 1.0, useDissolve: false).ConfigureAwait(false);
            }
        }

        PositionChanged?.Invoke(this, new PositionChangedArgs(_currentItem!, _position));
        ClipCued?.Invoke(this, _currentItem!);
        return true;
    }

    public Task SeekAsync(TimeSpan position) =>
        RunSerializedAsync(() => SeekCoreAsync(position));

    private async Task SeekCoreAsync(TimeSpan position)
    {
        if (_currentDecoder != null && _currentItem != null)
        {
            if (position < TimeSpan.Zero) position = TimeSpan.Zero;
            var maxEnd = _currentItem.HasValidOutPoint && _currentItem.OutPoint > _currentItem.InPoint
                ? _currentItem.OutPoint
                : _currentItem.Duration;
            if (maxEnd > TimeSpan.Zero && position > maxEnd) position = maxEnd;

            bool wasPlaying = State == PlaybackState.Playing;
            if (wasPlaying)
            {
                await StopLoopOnlyAsync().ConfigureAwait(false);
            }

            await _currentDecoder.SeekAsync(position).ConfigureAwait(false);
            _position = position;
            _lastAudioPosition = position;
            if (_audioOutput is NAudioOutput nAudio)
            {
                nAudio.ClearBuffer();
            }
            (_deckLinkOutput as DeckLinkOutputService)?.ResetAudioBuffer();

            if (wasPlaying)
            {
                lock (_stateLock)
                {
                    if (!_disposed && State == PlaybackState.Playing && _currentDecoder != null)
                    {
                        _cts.Cancel();
                        _cts.Dispose();
                        _cts = new CancellationTokenSource();
                        long gen = ++_playbackGeneration;
                        _playbackTask = StartDedicatedPlaybackThread(_cts.Token, gen);
                    }
                }
            }
            else if (State == PlaybackState.Paused && _currentDecoder.HasVideo)
            {
                using var previewFrame = await _currentDecoder.ReadNextFrameAsync().ConfigureAwait(false);
                if (previewFrame != null)
                {
                    _position = previewFrame.Timestamp;
                    await DeliverVideoFrameAsync(previewFrame, 1.0, useDissolve: false).ConfigureAwait(false);
                }
            }

            PositionChanged?.Invoke(this, new PositionChangedArgs(_currentItem, _position));
        }
    }

    public Task SeekToItemAsync(int index) =>
        RunSerializedAsync(() => SeekToItemCoreAsync(index));

    private async Task SeekToItemCoreAsync(int index)
    {
        if (_currentPlaylist == null) return;

        var items = _currentPlaylist.Items.OrderBy(i => i.Order).ToList();
        if (index >= 0 && index < items.Count)
        {
            await StopLoopOnlyAsync().ConfigureAwait(false);
            if (_currentItem != null && !_clipLogged)
            {
                _ = LogClipCompletionAsync(_currentItem, PlaybackState.Stopped);
            }
            CaptureDissolveSnapshotFromLast();
            _currentItemIndex = index;
            _currentPlaylistItem = items[index];
            (_audioOutput as NAudioOutput)?.ClearBuffer();
            (_deckLinkOutput as DeckLinkOutputService)?.ResetAudioBuffer();
            if (await LoadItemCoreAsync(_currentPlaylistItem.MediaItem).ConfigureAwait(false))
            {
                await PlayCoreAsync().ConfigureAwait(false);
            }
        }
    }

    public Task<MediaItem?> GetNextItemAsync()
    {
        if (_currentPlaylist == null || !_currentPlaylist.Items.Any()) return Task.FromResult<MediaItem?>(null);

        var items = _currentPlaylist.Items.OrderBy(i => i.Order).ToList();
        var nextIndex = _currentItemIndex + 1;
        if (nextIndex >= items.Count)
        {
            if (LoopPlaylist || _currentPlaylist.Loop) nextIndex = 0;
            else return Task.FromResult<MediaItem?>(null);
        }

        return Task.FromResult<MediaItem?>(items[nextIndex].MediaItem);
    }

    public Task<MediaItem?> GetPreviousItemAsync()
    {
        if (_currentPlaylist == null || !_currentPlaylist.Items.Any()) return Task.FromResult<MediaItem?>(null);

        var items = _currentPlaylist.Items.OrderBy(i => i.Order).ToList();
        var prevIndex = _currentItemIndex - 1;
        if (prevIndex < 0)
        {
            if (_currentPlaylist.Loop) prevIndex = items.Count - 1;
            else return Task.FromResult<MediaItem?>(null);
        }

        return Task.FromResult<MediaItem?>(items[prevIndex].MediaItem);
    }

    private async Task PlaybackLoop(CancellationToken token, long generation)
    {
        _transitionDepth.Value = 0;
        var stopwatch = Stopwatch.StartNew();
        var nextTargetElapsed = TimeSpan.Zero;
        double clipFps = _currentItem?.FrameRate > 0 ? _currentItem.FrameRate : 25.0;
        bool reachedOutOrEos = false;
        string? errorMsg = null;
        bool highResTimerActive = false;
        using var waitTimer = RealTimePriority.CreateWaitTimer();
        int consecutiveVideoSkips = 0;
        bool hasPtsAnchor = false;
        TimeSpan anchorPts = TimeSpan.Zero;
        TimeSpan anchorWall = TimeSpan.Zero;
        TimeSpan lastVideoPts = TimeSpan.MinValue;
        double lastSpeed = _speed;

        try { highResTimerActive = timeBeginPeriod(1) == 0; } catch { }

        try
        {
        while (!token.IsCancellationRequested && _currentItem != null && _currentDecoder != null)
        {
            if (State != PlaybackState.Playing)
            {
                await Task.Delay(15, token).ConfigureAwait(false);
                nextTargetElapsed = stopwatch.Elapsed;
                hasPtsAnchor = false;
                consecutiveVideoSkips = 0;
                continue;
            }

            try
            {
                var item = _currentItem;
                var effectiveEnd = item.HasValidOutPoint && item.OutPoint > item.InPoint
                    ? item.OutPoint
                    : item.Duration;

                if (effectiveEnd > TimeSpan.Zero && _position >= effectiveEnd && item.HasValidOutPoint)
                {
                    if (LoopClip)
                    {
                        await _currentDecoder.SeekAsync(item.InPoint, token).ConfigureAwait(false);
                        _position = item.InPoint;
                        _lastAudioPosition = item.InPoint;
                        (_audioOutput as NAudioOutput)?.ClearBuffer();
                        (_deckLinkOutput as DeckLinkOutputService)?.ResetAudioBuffer();
                        nextTargetElapsed = stopwatch.Elapsed;
                        hasPtsAnchor = false;
                        lastVideoPts = TimeSpan.MinValue;
                        consecutiveVideoSkips = 0;
                        continue;
                    }
                    reachedOutOrEos = true;
                    break;
                }

                // Trigger gapless pre-warm of next clip when <= 1.5s remain (skip for short stingers < 3s)
                if (!_preloadRequested && effectiveEnd >= TimeSpan.FromSeconds(3) && (effectiveEnd - _position) <= TimeSpan.FromSeconds(1.5))
                {
                    _preloadRequested = true;
                    _ = Task.Run(PreloadNextItemAsync);
                }

                TimeSpan stepInterval;

                if (_currentDecoder.HasVideo)
                {
                    var decodeStart = stopwatch.Elapsed;
                    var frame = await _currentDecoder.ReadNextFrameAsync(token).ConfigureAwait(false);
                    var decodeMs = (stopwatch.Elapsed - decodeStart).TotalMilliseconds;
                    if (decodeMs > 45.0 && (DateTime.UtcNow - _lastSlowFrameLogUtc) >= TimeSpan.FromSeconds(5))
                    {
                        _lastSlowFrameLogUtc = DateTime.UtcNow;
                        AppLog.Warn("PlaybackPerf",
                            $"Slow decode {decodeMs:F0}ms for '{item.Name}' ({item.Width}x{item.Height}@{item.FrameRate:0.##}, {item.VideoCodec}).");
                    }
                    if (frame == null || _currentDecoder.IsEndOfStream)
                    {
                        if (LoopClip && await _currentDecoder.SeekAsync(item.InPoint, token).ConfigureAwait(false))
                        {
                            _position = item.InPoint;
                            _lastAudioPosition = item.InPoint;
                            (_audioOutput as NAudioOutput)?.ClearBuffer();
                            (_deckLinkOutput as DeckLinkOutputService)?.ResetAudioBuffer();
                            nextTargetElapsed = stopwatch.Elapsed;
                            hasPtsAnchor = false;
                            lastVideoPts = TimeSpan.MinValue;
                            consecutiveVideoSkips = 0;
                            continue;
                        }
                        reachedOutOrEos = true;
                        break;
                    }

                    bool skipRenderForCatchup = false;
                    using (frame)
                    {
                        stepInterval = frame.Duration > TimeSpan.Zero ? frame.Duration : _defaultFrameInterval;
                        _position = frame.Timestamp;

                        if (lastSpeed != _speed)
                        {
                            lastSpeed = _speed;
                            hasPtsAnchor = false;
                        }

                        var pacedInterval = TimeSpan.FromTicks((long)(stepInterval.Ticks / _speed));
                        bool isFileWithDuration = effectiveEnd > TimeSpan.Zero;
                        if (isFileWithDuration)
                        {
                            var ptsDelta = lastVideoPts != TimeSpan.MinValue ? frame.Timestamp - lastVideoPts : TimeSpan.Zero;
                            bool ptsJump = hasPtsAnchor && lastVideoPts != TimeSpan.MinValue &&
                                           (ptsDelta < TimeSpan.Zero || ptsDelta > TimeSpan.FromTicks(stepInterval.Ticks * 4));
                            if (!hasPtsAnchor || frame.Timestamp < anchorPts || ptsJump)
                            {
                                // Re-anchor cleanly on start or erratic/VFR PTS jumps so clips don't rush or freeze.
                                anchorPts = frame.Timestamp;
                                anchorWall = stopwatch.Elapsed;
                                nextTargetElapsed = ptsJump ? anchorWall + pacedInterval : anchorWall;
                                hasPtsAnchor = true;
                            }
                            else if (frame.Timestamp > lastVideoPts)
                            {
                                // Anchor pacing to actual decoded PTS so VFR/imperfect FPS headers never drift into slow motion
                                nextTargetElapsed = anchorWall + TimeSpan.FromTicks((long)((frame.Timestamp - anchorPts).Ticks / _speed));
                            }
                            else
                            {
                                nextTargetElapsed += pacedInterval;
                            }
                        }
                        else
                        {
                            nextTargetElapsed += pacedInterval;
                        }
                        lastVideoPts = frame.Timestamp;

                        if (_cgEngine != null)
                        {
                            _cgEngine.ActiveSubtitleText = (_cgEngine.IsSubtitlesEnabled && _activeSubtitles.Count > 0)
                                ? SrtSubtitleParser.LookupCueText(_activeSubtitles, _position)
                                : null;
                        }

                        var elapsedInClip = _position > item.InPoint ? _position - item.InPoint : stopwatch.Elapsed;
                        var remaining = effectiveEnd > _position ? effectiveEnd - _position : TimeSpan.MaxValue;
                        var (alpha, useDissolve, transition, audioGain) = ComputeTransitionState(elapsedInClip, remaining);
                        _transitionAudioGain = audioGain;

                        if (_currentDecoder.HasAudio)
                        {
                            // Keep a healthy 300 ms cushion; top up ahead if a 45+ min clip's audio crystal runs faster than QPC.
                            var audioTarget = _position + TimeSpan.FromMilliseconds(300);
                            if (_position > TimeSpan.FromMilliseconds(200) &&
                                _audioOutput is NAudioOutput localAudio &&
                                localAudio.IsAvailable &&
                                localAudio.BufferedDuration < TimeSpan.FromMilliseconds(160))
                            {
                                var topUp = _lastAudioPosition + TimeSpan.FromMilliseconds(120);
                                if (topUp > audioTarget) audioTarget = topUp;
                            }
                            await PumpAudioUntilAsync(audioTarget, token).ConfigureAwait(false);
                        }
                        else
                        {
                            DecayAudioMeters();
                        }

                        var lag = stopwatch.Elapsed - nextTargetElapsed;
                        if (lag > stepInterval &&
                            lag <= TimeSpan.FromMilliseconds(350) &&
                            consecutiveVideoSkips < 1 &&
                            remaining > TimeSpan.FromMilliseconds(120) &&
                            !useDissolve)
                        {
                            skipRenderForCatchup = true;
                            consecutiveVideoSkips++;
                        }
                        else
                        {
                            consecutiveVideoSkips = 0;
                            bool captureForTransition = _nextItemTransition is TransitionType.Dissolve or TransitionType.Wipe &&
                                                        remaining <= TimeSpan.FromSeconds(1.5);
                            await DeliverVideoFrameAsync(frame, alpha, useDissolve, transition, captureForTransition).ConfigureAwait(false);
                        }
                    }

                    if (!skipRenderForCatchup)
                    {
                        PositionChanged?.Invoke(this, new PositionChangedArgs(_currentItem, _position));
                    }
                }
                else if (_currentDecoder.HasAudio)
                {
                    var audioFrame = await _currentDecoder.ReadNextAudioFrameAsync(token).ConfigureAwait(false);
                    if (audioFrame == null || _currentDecoder.IsEndOfStream)
                    {
                        if (LoopClip && await _currentDecoder.SeekAsync(item.InPoint, token).ConfigureAwait(false))
                        {
                            _position = item.InPoint;
                            _lastAudioPosition = item.InPoint;
                            (_audioOutput as NAudioOutput)?.ClearBuffer();
                            (_deckLinkOutput as DeckLinkOutputService)?.ResetAudioBuffer();
                            nextTargetElapsed = stopwatch.Elapsed;
                            hasPtsAnchor = false;
                            consecutiveVideoSkips = 0;
                            continue;
                        }
                        reachedOutOrEos = true;
                        break;
                    }

                    using (audioFrame)
                    {
                        stepInterval = audioFrame.Duration > TimeSpan.Zero
                            ? audioFrame.Duration
                            : TimeSpan.FromMilliseconds(20);
                        _position = audioFrame.Timestamp;
                        await ProcessAudioFrameAsync(audioFrame).ConfigureAwait(false);
                    }

                    nextTargetElapsed += TimeSpan.FromTicks((long)(stepInterval.Ticks / _speed));
                    PositionChanged?.Invoke(this, new PositionChangedArgs(_currentItem, _position));
                }
                else
                {
                    reachedOutOrEos = true;
                    break;
                }

                var now = stopwatch.Elapsed;
                if (now > nextTargetElapsed + TimeSpan.FromMilliseconds(350))
                {
                    // Re-anchor promptly after stalls > 350ms so video resumes smoothly at 1x instead of speeding.
                    if ((DateTime.UtcNow - _lastSlowFrameLogUtc) >= TimeSpan.FromSeconds(5))
                    {
                        _lastSlowFrameLogUtc = DateTime.UtcNow;
                        var stallMs = (now - nextTargetElapsed).TotalMilliseconds;
                        AppLog.Warn("PlaybackPerf",
                            $"Re-anchored after {stallMs:F0}ms lag on '{_currentItem?.Name}' ({_currentItem?.Width}x{_currentItem?.Height}@{_currentItem?.FrameRate:0.##}).");
                    }
                    anchorPts = _position;
                    anchorWall = now;
                    nextTargetElapsed = now;
                    consecutiveVideoSkips = 0;
                }
                else
                {
                    var sleep = nextTargetElapsed - now;
                    if (sleep > TimeSpan.FromMilliseconds(1))
                    {
                        waitTimer.Wait(sleep, token);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
                ErrorOccurred?.Invoke(this, $"Playback error: {ex.Message}");
                break;
            }
        }
        }
        finally
        {
            if (highResTimerActive)
            {
                try { timeEndPeriod(1); } catch { }
            }
        }

        if (!token.IsCancellationRequested && State == PlaybackState.Playing)
        {
            var finishedItem = _currentItem;
            bool advanceNext = AutoPlayNext || (_currentPlaylist?.AutoPlayNext == true);
            _ = Task.Run(() => CompleteNaturalPlaybackAsync(
                token, generation, finishedItem, reachedOutOrEos, errorMsg, advanceNext));
        }
    }

    private async Task CompleteNaturalPlaybackAsync(
        CancellationToken loopToken,
        long loopGeneration,
        MediaItem? finishedItem,
        bool reachedOutOrEos,
        string? errorMsg,
        bool advanceNext)
    {
        try
        {
            await RunSerializedAsync(async () =>
            {
                lock (_stateLock)
                {
                    if (_disposed || loopToken.IsCancellationRequested ||
                        _playbackGeneration != loopGeneration || State != PlaybackState.Playing)
                    {
                        return;
                    }
                }

                if (finishedItem != null && ReferenceEquals(finishedItem, _currentItem) && !_clipLogged)
                {
                    if (errorMsg != null)
                    {
                        _ = LogClipCompletionAsync(finishedItem, PlaybackState.Error, errorMsg);
                    }
                    else if (reachedOutOrEos)
                    {
                        _ = LogClipCompletionAsync(finishedItem, PlaybackState.Stopped);
                    }
                }

                if (advanceNext)
                {
                    await NextCoreAsync().ConfigureAwait(false);
                }
                else
                {
                    await StopCoreAsync().ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn("PlaybackEngine", "Clip-end transition failed.", ex);
        }
    }

    private (double Alpha, bool UseDissolve, TransitionType Transition, float AudioGain) ComputeTransitionState(
        TimeSpan elapsedInClip,
        TimeSpan remainingInClip)
    {
        float tailGain = 1.0f;
        if (!LoopClip && remainingInClip <= TimeSpan.FromMilliseconds(320) && remainingInClip > TimeSpan.Zero)
        {
            var nextTrans = PeekNextPlaylistItemTransition();
            if (nextTrans is TransitionType.Fade or TransitionType.Dissolve or TransitionType.Wipe)
            {
                tailGain = (float)Math.Clamp(remainingInClip.TotalSeconds / 0.32, 0.08, 1.0);
            }
        }

        if (_currentPlaylistItem == null) return (1.0, false, TransitionType.Cut, tailGain);

        var trans = _currentPlaylistItem.Transition;
        var dur = _currentPlaylistItem.TransitionDuration;
        if (trans == TransitionType.Cut || dur <= TimeSpan.Zero || elapsedInClip >= dur)
        {
            if (_dissolveSnapshot != null && elapsedInClip >= dur)
            {
                _dissolveSnapshot.Dispose();
                _dissolveSnapshot = null;
            }
            return (1.0, false, TransitionType.Cut, tailGain);
        }

        double progress = Math.Clamp(elapsedInClip.TotalSeconds / dur.TotalSeconds, 0.0, 1.0);
        bool useOutgoing = (trans == TransitionType.Dissolve || trans == TransitionType.Wipe) && _dissolveSnapshot != null;
        float entryGain = (float)progress;
        return (progress, useOutgoing, trans, Math.Min(entryGain, tailGain));
    }

    private void RefreshNextItemTransitionCache()
    {
        if (_currentPlaylist == null || _currentPlaylist.Items == null || !_currentPlaylist.Items.Any())
        {
            _nextItemTransition = TransitionType.Cut;
            return;
        }
        var items = _currentPlaylist.Items.OrderBy(i => i.Order).ToList();
        var nextIndex = _currentItemIndex + 1;
        if (nextIndex >= items.Count)
        {
            if (LoopPlaylist || _currentPlaylist.Loop) nextIndex = 0;
            else
            {
                _nextItemTransition = TransitionType.Cut;
                return;
            }
        }
        _nextItemTransition = items[nextIndex].Transition;
    }

    private TransitionType PeekNextPlaylistItemTransition() => _nextItemTransition;

    private async Task ApplyClipCgTemplateIfSetAsync()
    {
        if (_clipCgApplied || _cgEngine == null)
            return;

        _clipCgApplied = true;

        if (_currentPlaylistItem?.CGTemplateId == null)
        {
            if (_lastCgWasClipAuto)
            {
                _lastCgWasClipAuto = false;
                await _cgEngine.ClearAsync().ConfigureAwait(false);
            }
            return;
        }

        var tpl = _currentPlaylistItem.CGTemplate;
        if (tpl == null && TemplateResolver != null)
        {
            try { tpl = await TemplateResolver(_currentPlaylistItem.CGTemplateId.Value).ConfigureAwait(false); }
            catch { }
        }
        if (tpl != null)
        {
            _lastCgWasClipAuto = true;
            await _cgEngine.LoadTemplateAsync(tpl).ConfigureAwait(false);
        }
    }

    private static int ResolveAudioTrackPreference(AudioTrackSelection selection) => selection switch
    {
        AudioTrackSelection.Track1 => 0,
        AudioTrackSelection.Track2 => 1,
        AudioTrackSelection.Track3 => 2,
        AudioTrackSelection.Track4 => 3,
        _ => -1
    };

    private async Task DeliverVideoFrameAsync(
        IFrame rawFrame,
        double alpha,
        bool useDissolve,
        TransitionType transition = TransitionType.Cut,
        bool captureSnapshot = true)
    {
        double clipFps = _currentItem?.FrameRate > 0 ? _currentItem.FrameRate : 25.0;
        var aspect = _currentItem?.AspectRatioMode ?? DefaultAspectRatioMode;

        VideoFrame? ownedOutput = null;
        IFrame finalFrame = _cgEngine != null
            ? _cgEngine.ComposeOrApplyInPlace(
                rawFrame,
                aspect,
                useDissolve ? _dissolveSnapshot : null,
                alpha,
                transition,
                out ownedOutput)
            : rawFrame;

        try
        {
            // Only pay the full-frame snapshot copy cost when approaching a Dissolve or Wipe transition
            if (captureSnapshot && _nextItemTransition is TransitionType.Dissolve or TransitionType.Wipe)
            {
                SnapshotLastFrame(finalFrame);
            }

            FrameReady?.Invoke(this, finalFrame);

            if (_outputDevice != null)
            {
                await _outputDevice.WriteFrameAsync(finalFrame).ConfigureAwait(false);
            }

            // Keep NDI/DeckLink locked to the active channel frame rate (e.g. 25.0 fps for 1080i50) instead of switching per clip.
            double outputFps = _cgEngine?.CanvasFrameRate > 0 ? _cgEngine.CanvasFrameRate : clipFps;
            _ndiOutput?.SendVideoFrame(finalFrame, outputFps, _cgEngine?.IsInterlaced ?? false);
            _deckLinkOutput?.SendVideoFrame(finalFrame, outputFps, _cgEngine?.IsInterlaced ?? false);
        }
        finally
        {
            ownedOutput?.Dispose();
        }
    }

    private void SnapshotLastFrame(IFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.Data == IntPtr.Zero) return;
        try
        {
            if (_lastFrameSnapshot == null ||
                _lastFrameSnapshot.Width != frame.Width ||
                _lastFrameSnapshot.Height != frame.Height)
            {
                _lastFrameSnapshot?.Dispose();
                _lastFrameSnapshot = VideoFrame.AllocateBgra32(frame.Width, frame.Height, frame.Timestamp, frame.Duration);
            }
            _lastFrameSnapshot.CopyFrom(frame.Data, _lastFrameSnapshot.BufferSize);
        }
        catch (Exception ex)
        {
            AppLog.Warn("PlaybackEngine", "Capture frame snapshot failed.", ex);
        }
    }

    private void CaptureDissolveSnapshotFromLast()
    {
        _dissolveSnapshot?.Dispose();
        _dissolveSnapshot = _lastFrameSnapshot;
        _lastFrameSnapshot = null;
    }

    private async Task PreloadNextItemAsync()
    {
        try
        {
            var nextItem = await GetNextItemAsync().ConfigureAwait(false);
            if (nextItem == null || string.IsNullOrWhiteSpace(nextItem.FilePath)) return;
            if (nextItem.FilePath.StartsWith("cam://", StringComparison.OrdinalIgnoreCase) ||
                nextItem.FilePath.StartsWith("ndi://", StringComparison.OrdinalIgnoreCase) ||
                FfmpegStreamDecoder.IsStreamUri(nextItem.FilePath))
            {
                // Never pre-open live hardware cameras or live network sockets while current clip is still running
                return;
            }

            lock (_preloadLock)
            {
                if (_preloadedMediaItemId == nextItem.Id &&
                    _preloadedFilePath == nextItem.FilePath &&
                    _preloadedDecoder != null)
                {
                    return;
                }
            }

            var dec = _decoderFactory.CreateDecoder(nextItem.FilePath);
            try
            {
                MediaMetadata meta;
                if (dec is MediaFoundationVideoDecoder mfDec)
                {
                    mfDec.PreferredAudioTrackIndex = ResolveAudioTrackPreference(nextItem.AudioTrack);
                    await mfDec.OpenAsync(nextItem.FilePath).ConfigureAwait(false);
                    meta = mfDec.LastOpenedMetadata ?? await mfDec.ReadMetadataAsync(nextItem.FilePath).ConfigureAwait(false);
                }
                else
                {
                    meta = await dec.ReadMetadataAsync(nextItem.FilePath).ConfigureAwait(false);
                    await dec.OpenAsync(nextItem.FilePath).ConfigureAwait(false);
                }

                lock (_preloadLock)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    _preloadedDecoder?.Dispose();
                    _preloadedDecoder = dec;
                    dec = null!;
                    _preloadedFilePath = nextItem.FilePath;
                    _preloadedMediaItemId = nextItem.Id;
                    _preloadedAudioTrack = nextItem.AudioTrack;
                    _preloadedMetadata = meta;
                }
            }
            finally
            {
                dec?.Dispose();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("PlaybackEngine", "Preload of next clip failed.", ex);
        }
    }

    private async Task LogClipCompletionAsync(MediaItem item, PlaybackState endState, string? error = null)
    {
        _clipLogged = true;
        if (_playLogger == null) return;

        var now = DateTime.UtcNow;
        var start = _clipPlaybackStartUtc == default ? now : _clipPlaybackStartUtc;
        var entry = new PlayLogEntry
        {
            MediaItemId = item.Id,
            PlaylistId = _currentPlaylist?.Id,
            PlannedStartTime = start,
            ActualStartTime = start,
            ActualEndTime = now,
            PlannedDuration = _duration,
            ActualDuration = now - start,
            EndState = endState,
            ErrorMessage = error
        };

        try { await _playLogger.LogPlayAsync(entry).ConfigureAwait(false); }
        catch (Exception ex) { AppLog.Warn("PlaybackEngine", "Failed writing As-Run play log.", ex); }
    }

    private async Task PumpAudioUntilAsync(TimeSpan targetTimestamp, CancellationToken token)
    {
        if (_currentDecoder == null || !_currentDecoder.HasAudio) return;

        int pulled = 0;
        while (_lastAudioPosition <= targetTimestamp && pulled++ < 32 && !token.IsCancellationRequested)
        {
            var audioFrame = await _currentDecoder.ReadNextAudioFrameAsync(token).ConfigureAwait(false);
            if (audioFrame == null)
            {
                break;
            }

            using (audioFrame)
            {
                _lastAudioPosition = audioFrame.Timestamp + audioFrame.Duration;
                await ProcessAudioFrameAsync(audioFrame).ConfigureAwait(false);
            }
        }
    }

    public void SetSubtitles(string? srtPath)
    {
        _explicitSubtitleOverride = string.IsNullOrWhiteSpace(srtPath) ? null : srtPath.Trim();
        LoadClipSubtitles(_currentItem?.FilePath);
    }

    private void LoadClipSubtitles(string? clipPath)
    {
        string? target = _explicitSubtitleOverride;
        if (string.IsNullOrWhiteSpace(target) && !string.IsNullOrWhiteSpace(clipPath))
        {
            target = SrtSubtitleParser.TryFindMatchingSrt(clipPath);
        }

        if (!string.IsNullOrWhiteSpace(target) && File.Exists(target))
        {
            _activeSubtitles = SrtSubtitleParser.ParseFile(target);
            ActiveSubtitlePath = target;
        }
        else
        {
            _activeSubtitles = Array.Empty<SubtitleCue>();
            ActiveSubtitlePath = null;
        }
        if (_cgEngine != null) _cgEngine.ActiveSubtitleText = null;
    }

    public double ComputeEffectiveGainDb(MediaItem? item)
    {
        if (item == null) return 0.0;
        double clipDb = Math.Clamp(item.AudioGainDb, -36.0, 24.0);
        if (!AutoLoudnessNormalization) return clipDb;

        double measuredLufs = Math.Clamp(item.LoudnessLufs, -50.0, -3.0);
        double normDelta = Math.Clamp(TargetLoudnessLufs - measuredLufs, -12.0, 12.0);
        return Math.Clamp(clipDb + normDelta, -36.0, 24.0);
    }

    private async Task ProcessAudioFrameAsync(IAudioFrame audioFrame)
    {
        double effectiveDb = ComputeEffectiveGainDb(_currentItem);
        float clipGain = MathF.Pow(10f, (float)(effectiveDb / 20.0));
        float gain = _isMuted ? 0f : (float)_volume * clipGain * _transitionAudioGain;

        if (audioFrame is AudioFrame concreteAudio)
        {
            var (leftPeak, rightPeak) = concreteAudio.MeasureStereoPeak(gain, EnableSoftLimiter);
            EmitAudioLevels(leftPeak, rightPeak);
        }

        AudioFrameReady?.Invoke(this, audioFrame);

        if (_audioOutput != null)
        {
            bool skipLocalWrite = false;
            if (_audioOutput is NAudioOutput nAudioOut)
            {
                nAudioOut.EnableSoftLimiter = EnableSoftLimiter;
                // Gate only local speaker writes so a stalled Windows audio device never freezes NDI, DeckLink, or VU meters.
                skipLocalWrite = nAudioOut.BufferedDuration >= TimeSpan.FromMilliseconds(700);
            }
            if (!skipLocalWrite)
            {
                _audioOutput.Volume = Math.Clamp(_volume * clipGain * _transitionAudioGain, 0.0, 2.0);
                _audioOutput.IsMuted = _isMuted;
                await _audioOutput.WriteAsync(audioFrame).ConfigureAwait(false);
            }
        }

        if (_ndiOutput is NdiOutputService ndiOut)
        {
            ndiOut.EnableSoftLimiter = EnableSoftLimiter;
        }
        _ndiOutput?.SendAudioFrame(audioFrame, gain);

        if (_deckLinkOutput is DeckLinkOutputService dlOut)
        {
            dlOut.EnableSoftLimiter = EnableSoftLimiter;
        }
        _deckLinkOutput?.SendAudioFrame(audioFrame, gain);
    }

    private void EmitAudioLevels(double leftPeak, double rightPeak)
    {
        _smoothedLeftPeak = Math.Max(leftPeak, _smoothedLeftPeak * 0.72);
        _smoothedRightPeak = Math.Max(rightPeak, _smoothedRightPeak * 0.72);

        double leftDb = LinearPeakToDb(_smoothedLeftPeak);
        double rightDb = LinearPeakToDb(_smoothedRightPeak);
        double leftNorm = DbToNormalized(leftDb);
        double rightNorm = DbToNormalized(rightDb);

        AudioLevelChanged?.Invoke(this, new AudioLevelArgs(leftNorm, rightNorm, leftDb, rightDb));
    }

    private void DecayAudioMeters()
    {
        if (_smoothedLeftPeak > 0.0005 || _smoothedRightPeak > 0.0005)
        {
            _smoothedLeftPeak *= 0.72;
            _smoothedRightPeak *= 0.72;
            EmitAudioLevels(0, 0);
        }
    }

    private void ResetAudioMeters()
    {
        _smoothedLeftPeak = 0.0;
        _smoothedRightPeak = 0.0;
        AudioLevelChanged?.Invoke(this, new AudioLevelArgs(0.0, 0.0, -60.0, -60.0));
    }

    private static double LinearPeakToDb(double peak)
    {
        if (peak <= 0.001) return -60.0;
        return Math.Clamp(20.0 * Math.Log10(peak), -60.0, 0.0);
    }

    private static double DbToNormalized(double db)
    {
        return Math.Clamp((db + 60.0) / 60.0, 0.0, 1.0);
    }

    private void CloseCurrentDecoder()
    {
        if (_currentDecoder != null)
        {
            try
            {
                _currentDecoder.Close();
                _currentDecoder.Dispose();
            }
            catch { }
            _currentDecoder = null;
        }
    }

    private void DisposeSnapshots()
    {
        _dissolveSnapshot?.Dispose();
        _dissolveSnapshot = null;
        _lastFrameSnapshot?.Dispose();
        _lastFrameSnapshot = null;
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _playbackGeneration++;
            _cts.Cancel();
        }
        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch { }

        CloseCurrentDecoder();
        lock (_preloadLock)
        {
            _preloadedDecoder?.Dispose();
            _preloadedDecoder = null;
        }
        DisposeSnapshots();
        _cts.Dispose();
        _transitionGate.Dispose();
    }
}
