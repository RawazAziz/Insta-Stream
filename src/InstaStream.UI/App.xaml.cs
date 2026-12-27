using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using InstaStream.Data;
using InstaStream.Data.Repositories;
using InstaStream.Engine;
using InstaStream.Engine.Graphics;
using InstaStream.Engine.Output;
using InstaStream.Engine.Playback;
using InstaStream.Engine.Services;
using InstaStream.UI.Services;
using InstaStream.UI.ViewModels;
using InstaStream.Web;

namespace InstaStream.UI;

public partial class App : Application
{
    private IHost? _host;
    private WebApplication? _webRemoteApp;
    private FullscreenOutputWindow? _fullscreenWindow;
    private readonly AppPreferencesStore _preferencesStore = new();
    private AppPreferences _preferences = new();
    private bool _webRemoteEnabled = true;
    private int _webRemotePort = 5080;
    private string _webRemoteApiKey = string.Empty;
    private bool _exceptionHandlersRegistered;
    private Mutex? _singleInstanceMutex;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Prevent a second instance from opening and doubling audio output.
        _singleInstanceMutex = new Mutex(true, @"Local\InstaStream.Playout.SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            MessageBox.Show(
                "Insta Stream is already running.\n\nCheck the taskbar or Task Manager so two copies do not duplicate audio.",
                "Insta Stream Already Running",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        RegisterGlobalExceptionHandlers();
        RealTimePriority.DisableProcessPowerThrottling();
        AppLog.Info("App", "Insta Stream starting up.");

        try
        {
            _host = Host.CreateDefaultBuilder()
                .ConfigureServices((_, services) =>
                {
                    services.AddInstaStreamData();
                    services.AddInstaStreamEngine();
                    services.AddSingleton<InstaStream.UI.Services.AppUpdateService>();
                    services.AddSingleton<MainWindowViewModel>();
                    services.AddSingleton<MainWindow>();
                })
                .Build();

            await _host.StartAsync();

            var dbContext = _host.Services.GetRequiredService<InstaStream.Data.EntityFramework.InstaStreamDbContext>();
            await dbContext.InitializeDatabaseAsync();

            var persistence = _host.Services.GetRequiredService<PlayoutPersistenceService>();
            var channelSettings = await persistence.GetChannelSettingsAsync();
            AppThemeManager.ApplyTheme(channelSettings.Theme);
            var outSettings = await persistence.GetOrCreateOutputSettingsAsync();

            var hotkeyService = _host.Services.GetRequiredService<HotkeyService>();
            await hotkeyService.LoadAsync();

            _preferences = await _preferencesStore.LoadAsync();
            var optimizer = _host.Services.GetRequiredService<BroadcastOptimizerService>();
            optimizer.IsEnabled = _preferences.AutoOptimizeHeavyClips;
            AppThemeManager.ApplyPlaylistFontSize(_preferences.PlaylistFontSize);
            _webRemoteEnabled = _preferences.WebRemoteEnabled;
            _webRemotePort = _preferences.WebRemotePort;

            if (_host.Services.GetRequiredService<IPlaybackEngine>() is FFmpegPlaybackEngine playbackEngine)
            {
                playbackEngine.DefaultAspectRatioMode = _preferences.DefaultAspectRatioMode;
            }

            var outputDevice = _host.Services.GetRequiredService<IOutputDevice>();
            await outputDevice.InitializeAsync(channelSettings);

            var cgEngine = _host.Services.GetRequiredService<SkiaCGOverlayEngine>();
            var startSpec = VideoModeCatalog.Resolve(channelSettings.VideoMode);
            await cgEngine.InitializeAsync(startSpec.Width, startSpec.Height, startSpec.FrameRate, startSpec.IsInterlaced);
            await cgEngine.StartAsync();

            var audioOutput = _host.Services.GetRequiredService<IAudioOutput>();
            await audioOutput.InitializeAsync(48000, 2);

            var ndiOutput = _host.Services.GetRequiredService<INdiOutputService>();
            string ndiName = string.IsNullOrWhiteSpace(channelSettings.ChannelName) ? "Insta Stream" : channelSettings.ChannelName;
            ndiOutput.Initialize(ndiName);
            ndiOutput.SendBlackFrame(startSpec.Width, startSpec.Height, startSpec.FrameRate, startSpec.IsInterlaced);

            var deckLinkOutput = _host.Services.GetRequiredService<IDeckLinkOutputService>();
            if (deckLinkOutput.Initialize(channelSettings.VideoMode, _preferences.DeckLinkDeviceIndex) &&
                _preferences.DeckLinkOutputEnabled)
            {
                deckLinkOutput.SetEnabled(true);
            }

            var mainWindow = _host.Services.GetRequiredService<MainWindow>();
            var vm = _host.Services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeFromPersistenceAsync();
            vm.ApplyPersistedFillerSettings(_preferences.AutoFillEnabled, _preferences.SelectedFillerPlaylistName);
            vm.FollowOnAirRow = _preferences.FollowOnAirRow;
            vm.FollowOnAirPreferenceChanged = follow =>
            {
                _preferences.FollowOnAirRow = follow;
                _ = SavePreferencesSafeAsync();
            };
            vm.DeckLinkPreferencesChanged = (enabled, deviceIdx) =>
            {
                _preferences.DeckLinkOutputEnabled = enabled;
                _preferences.DeckLinkDeviceIndex = deviceIdx;
                _ = SavePreferencesSafeAsync();
            };
            vm.RefreshOutputStatuses();
            mainWindow.ApplySavedColumnLayout(_preferences);
            mainWindow.ColumnLayoutChanged = (widths, indices) =>
            {
                _preferences.RundownColumnWidths = widths;
                _preferences.RundownColumnDisplayIndices = indices;
                _ = SavePreferencesSafeAsync();
            };
            vm.AutoFillPreferencesChanged = (enabled, fillerName) =>
            {
                _preferences.AutoFillEnabled = enabled;
                _preferences.SelectedFillerPlaylistName = fillerName;
                _ = SavePreferencesSafeAsync();
            };

            if (!string.IsNullOrWhiteSpace(channelSettings.MediaRootPath) &&
                System.IO.Directory.Exists(channelSettings.MediaRootPath))
            {
                vm.WatchFolderPath = channelSettings.MediaRootPath;
                vm.IsWatchFolderEnabled = true;
            }

            if (channelSettings.ResumeAfterCrash)
            {
                await vm.TryRestoreCrashRecoveryAsync();
            }

            _webRemoteApiKey = PlayoutRemoteHost.GetOrCreateProtectedApiKey();
            await RestartWebRemoteAsync(vm);

            vm.OpenSettingsRequested = () => OpenSettingsDialogAsync(mainWindow, vm, persistence, outputDevice, cgEngine, ndiOutput);
            vm.NdiRuntimeMissingPromptRequested = () =>
            {
                var answer = MessageBox.Show(
                    mainWindow,
                    "NDI® Runtime (Processing.NDI.Lib.x64.dll) was not detected on this PC.\n\nWould you like to open https://ndi.video/tools/ to download the free NDI Tools / Runtime?",
                    "NDI® Runtime Not Found",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);
                if (answer == MessageBoxResult.Yes)
                {
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://ndi.video/tools/") { UseShellExecute = true });
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn("NDI", "Failed opening https://ndi.video/tools/", ex);
                    }
                }
                return Task.CompletedTask;
            };
            vm.OutputVideoModeChangedRequested = async mode =>
            {
                var chSettings = await persistence.GetChannelSettingsAsync();
                chSettings.VideoMode = mode;
                await persistence.SaveChannelSettingsAsync(chSettings);
            };
            vm.AddLiveSourceDialogRequested = () =>
            {
                var dlg = new AddLiveInputWindow { Owner = mainWindow };
                return Task.FromResult(dlg.ShowDialog() == true ? dlg.Result : null);
            };
            vm.EditClipTrimDialogRequested = (itemVm, decFactory) =>
            {
                var dlg = new ClipTrimWindow(itemVm, decFactory) { Owner = mainWindow };
                return Task.FromResult(dlg.ShowDialog() == true ? dlg.Result : null);
            };
            vm.EditClipCgDialogRequested = (itemVm, cg, presets) =>
            {
                var dlg = new ClipCgWindow(itemVm, cg, presets, Math.Max(1, vm.SelectedItemsCount)) { Owner = mainWindow };
                return Task.FromResult(dlg.ShowDialog() == true ? dlg.Result : null);
            };
            vm.FullscreenOutputRequested = (enable, screenIdx) => ToggleFullscreenOutputWindow(vm, enable, screenIdx);
            vm.OperatorUnlockPromptRequested = async msg =>
            {
                var userLock = await persistence.GetOrCreateOperatorLockSettingsAsync();
                if (string.IsNullOrEmpty(userLock.PasswordHash)) return true;
                var dlg = new OperatorPinWindow(msg) { Owner = mainWindow };
                if (dlg.ShowDialog() != true) return false;
                bool ok = await persistence.VerifyOperatorPinAsync(dlg.EnteredPin);
                if (!ok)
                {
                    MessageBox.Show(mainWindow, "Incorrect Operator PIN.", "Operator Lock", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                return ok;
            };
            vm.RefreshOutputStatuses();

            mainWindow.Show();
            mainWindow.ScheduleBackgroundUpdateCheck();
        }
        catch (Exception ex)
        {
            AppLog.Error("App", "Fatal startup initialization error.", ex);
            MessageBox.Show(
                $"Insta Stream failed to initialize:\n\n{ex.Message}\n\nLog folder: {AppLog.LogDirectory}",
                "Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        if (_exceptionHandlersRegistered) return;
        _exceptionHandlersRegistered = true;

        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Error("Dispatcher", "Unhandled UI exception.", args.Exception);
            args.Handled = true;
            try
            {
                var mainVm = _host?.Services.GetService<MainWindowViewModel>();
                if (mainVm != null)
                {
                    mainVm.StatusText = $"Recovered UI error (logged): {args.Exception.Message}";
                }
            }
            catch
            {
                // Best-effort status update
            }
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            AppLog.Error("AppDomain", $"Unhandled domain exception (terminating={args.IsTerminating}).", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("TaskScheduler", "Unobserved background task exception.", args.Exception);
            args.SetObserved();
        };
    }

    private async Task OpenSettingsDialogAsync(
        Window owner,
        MainWindowViewModel vm,
        PlayoutPersistenceService persistence,
        IOutputDevice outputDevice,
        SkiaCGOverlayEngine cgEngine,
        INdiOutputService ndiOutput)
    {
        var channelSettings = await persistence.GetChannelSettingsAsync();
        var outputSettings = await persistence.GetOrCreateOutputSettingsAsync();
        var operatorLock = await persistence.GetOrCreateOperatorLockSettingsAsync();
        var playbackEngine = _host!.Services.GetRequiredService<IPlaybackEngine>();
        var hotkeyService = _host.Services.GetRequiredService<HotkeyService>();
        var currentAspect = (playbackEngine as FFmpegPlaybackEngine)?.DefaultAspectRatioMode ?? AspectRatioMode.Letterbox;

        var deckLinkOutput = _host.Services.GetService<IDeckLinkOutputService>();
        string deckLinkStatus = deckLinkOutput != null && deckLinkOutput.IsAvailable
            ? $"Detected — {deckLinkOutput.ActiveDeviceName}"
            : "Not detected (install Blackmagic Desktop Video driver)";

        var optimizer = _host?.Services.GetService<BroadcastOptimizerService>();
        var dialog = new SettingsWindow(
            channelSettings,
            outputSettings,
            currentAspect,
            _webRemoteEnabled,
            _webRemotePort,
            _webRemoteApiKey,
            hotkeyService,
            operatorLock,
            _preferences.PlaylistFontSize,
            deckLinkStatus,
            _preferences.AutoOptimizeHeavyClips,
            cacheStatsProvider: optimizer != null ? () => optimizer.GetCacheStats() : null,
            clearCacheHandler: optimizer != null ? () => optimizer.ClearCache(vm.GetActivePlaylistFilePaths()) : null)
        {
            Owner = owner
        };

        if (dialog.ShowDialog() == true)
        {
            bool ndiNameChanged = !string.Equals(channelSettings.ChannelName, dialog.ResultChannelName, StringComparison.Ordinal);
            bool watchChanged = !string.Equals(channelSettings.MediaRootPath ?? string.Empty, dialog.ResultWatchFolderPath, StringComparison.OrdinalIgnoreCase);

            channelSettings.ChannelName = dialog.ResultChannelName;
            channelSettings.Theme = dialog.ResultThemeKey;
            channelSettings.VideoMode = dialog.ResultVideoMode;
            channelSettings.MediaRootPath = string.IsNullOrWhiteSpace(dialog.ResultWatchFolderPath) ? string.Empty : dialog.ResultWatchFolderPath;
            channelSettings.ResumeAfterCrash = dialog.ResultResumeAfterCrash;
            await persistence.SaveChannelSettingsAsync(channelSettings);
            AppThemeManager.ApplyTheme(channelSettings.Theme);

            if (watchChanged)
            {
                if (!string.IsNullOrWhiteSpace(dialog.ResultWatchFolderPath) &&
                    System.IO.Directory.Exists(dialog.ResultWatchFolderPath))
                {
                    await vm.SetWatchFolderAsync(dialog.ResultWatchFolderPath, enableWatcher: true);
                }
                else
                {
                    await vm.SetWatchFolderAsync(string.Empty, enableWatcher: false);
                }
            }

            outputSettings.DeviceName = dialog.ResultChannelName;
            outputSettings.ScreenIndex = dialog.ResultScreenIndex;
            outputSettings.StreamingUrl = dialog.ResultStreamingUrl;
            await persistence.SaveOutputSettingsAsync(outputSettings, dialog.ResultNewStreamKey);

            vm.SelectedOutputScreenIndex = dialog.ResultScreenIndex;
            if (_fullscreenWindow != null)
            {
                ToggleFullscreenOutputWindow(vm, true, dialog.ResultScreenIndex);
            }

            if (dialog.ResultClearOperatorPin)
            {
                await persistence.SaveOperatorPinAsync(dialog.ResultOperatorLockEnabled, string.Empty);
                vm.HasOperatorPin = false;
            }
            else
            {
                await persistence.SaveOperatorPinAsync(dialog.ResultOperatorLockEnabled, dialog.ResultNewOperatorPin);
                if (!string.IsNullOrEmpty(dialog.ResultNewOperatorPin))
                    vm.HasOperatorPin = true;
            }
            vm.IsOperatorLocked = dialog.ResultOperatorLockEnabled;

            foreach (var (action, gesture) in dialog.ResultHotkeys)
            {
                hotkeyService.Register(action, gesture);
            }
            await hotkeyService.SaveAsync();
            if (owner is MainWindow mw)
            {
                mw.RefreshHotkeyToolTips();
            }

            await outputDevice.InitializeAsync(channelSettings);
            var modeSpec = VideoModeCatalog.Resolve(channelSettings.VideoMode);
            int cw = modeSpec.Width;
            int ch = modeSpec.Height;
            double fps = modeSpec.FrameRate;
            await cgEngine.InitializeAsync(cw, ch, fps, modeSpec.IsInterlaced);
            vm.SetOutputVideoModeSilently(channelSettings.VideoMode);

            if (playbackEngine is FFmpegPlaybackEngine ffe)
            {
                ffe.DefaultAspectRatioMode = dialog.ResultAspectRatioMode;
            }

            if (ndiNameChanged)
            {
                ndiOutput.Shutdown();
                ndiOutput.Initialize(dialog.ResultChannelName);
                ndiOutput.SendBlackFrame(cw, ch, fps, modeSpec.IsInterlaced);
            }

            bool webChanged = _webRemoteEnabled != dialog.ResultWebRemoteEnabled || _webRemotePort != dialog.ResultWebRemotePort;
            _webRemoteEnabled = dialog.ResultWebRemoteEnabled;
            _webRemotePort = dialog.ResultWebRemotePort;
            _preferences.WebRemoteEnabled = _webRemoteEnabled;
            _preferences.WebRemotePort = _webRemotePort;
            _preferences.DefaultAspectRatioMode = dialog.ResultAspectRatioMode;
            _preferences.AutoFillEnabled = vm.AutoFillEnabled;
            _preferences.SelectedFillerPlaylistName = vm.SelectedFillerPlaylistName;
            _preferences.PlaylistFontSize = dialog.ResultPlaylistFontSize;
            _preferences.AutoOptimizeHeavyClips = dialog.ResultAutoOptimizeHeavyClips;
            if (optimizer != null) optimizer.IsEnabled = _preferences.AutoOptimizeHeavyClips;
            AppThemeManager.ApplyPlaylistFontSize(_preferences.PlaylistFontSize);
            await SavePreferencesSafeAsync();

            if (webChanged)
            {
                await RestartWebRemoteAsync(vm);
            }

            vm.RefreshOutputStatuses();
            vm.StatusText = $"Settings saved (NDI: \"{dialog.ResultChannelName}\", Canvas: {modeSpec.DisplayName}, Theme: {AppThemeManager.GetDisplayName(channelSettings.Theme)}, Playlist Font: {_preferences.PlaylistFontSize:0.#} pt).";
        }
    }

    private async Task SavePreferencesSafeAsync()
    {
        try
        {
            await _preferencesStore.SaveAsync(_preferences);
        }
        catch
        {
            // Ignore non-fatal preference write errors
        }
    }

    private async Task RestartWebRemoteAsync(MainWindowViewModel vm)
    {
        if (_webRemoteApp != null)
        {
            try { await _webRemoteApp.StopAsync(); } catch { }
            try { await _webRemoteApp.DisposeAsync(); } catch { }
            _webRemoteApp = null;
        }

        if (!_webRemoteEnabled || _host == null) return;

        try
        {
            var engine = _host.Services.GetRequiredService<IPlaybackEngine>();
            var ndi = _host.Services.GetRequiredService<INdiOutputService>();
            var cg = _host.Services.GetRequiredService<SkiaCGOverlayEngine>();
            var bridge = new EnginePlayoutRemoteBridge(
                engine,
                ndi,
                cg,
                queueProvider: () =>
                {
                    if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                        return Array.Empty<PlayoutRemoteQueueItem>();
                    List<PlayoutRemoteQueueItem> snapshot() => vm.PlaylistItems.Select(i => new PlayoutRemoteQueueItem(
                        i.Index,
                        i.MediaItem.Name,
                        i.EffectiveDuration.ToString(@"hh\:mm\:ss"),
                        i.MediaItem.MediaType.ToString(),
                        i.IsPlaying)).ToList();
                    return Dispatcher.CheckAccess() ? snapshot() : Dispatcher.Invoke(snapshot);
                },
                isLockedChecker: () => vm.IsOperatorLocked);

            _webRemoteApp = await PlayoutRemoteHost.StartEmbeddedAsync(_webRemotePort, _webRemoteApiKey, bridge);
        }
        catch (Exception ex)
        {
            vm.StatusText = $"Web Remote server note (port {_webRemotePort}): {ex.Message}";
        }
    }

    private void ToggleFullscreenOutputWindow(MainWindowViewModel vm, bool enable, int screenIndex)
    {
        if (enable)
        {
            if (_fullscreenWindow == null)
            {
                _fullscreenWindow = new FullscreenOutputWindow { DataContext = vm };
                _fullscreenWindow.Closed += (_, _) =>
                {
                    _fullscreenWindow = null;
                    if (vm.IsFullscreenOutputActive)
                        vm.IsFullscreenOutputActive = false;
                };
            }
            InstaStream.UI.Services.DisplayMonitorService.PlaceWindowFullscreenOnMonitor(_fullscreenWindow, screenIndex);
        }
        else if (_fullscreenWindow != null)
        {
            var win = _fullscreenWindow;
            _fullscreenWindow = null;
            win.Close();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_fullscreenWindow != null)
        {
            try { _fullscreenWindow.Close(); } catch { }
            _fullscreenWindow = null;
        }
        if (_host != null)
        {
            try
            {
                _host.Services.GetService<InstaStream.Engine.Services.CrashRecoveryService>()?.MarkCleanShutdown();
                _host.Services.GetService<IDeckLinkOutputService>()?.Shutdown();
                _host.Services.GetService<MainWindowViewModel>()?.Cleanup();
            }
            catch { }
        }

        var webApp = _webRemoteApp;
        _webRemoteApp = null;
        var host = _host;
        _host = null;

        try
        {
            Task.Run(async () =>
            {
                if (webApp != null)
                {
                    try { await webApp.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                    try { await webApp.DisposeAsync().ConfigureAwait(false); } catch { }
                }

                if (host != null)
                {
                    try { await host.StopAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                    try { host.Dispose(); } catch { }
                }
            }).Wait(4000);
        }
        catch
        {
            // Ensure shutdown never hangs on exit timeout
        }

        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;

        base.OnExit(e);
    }
}
