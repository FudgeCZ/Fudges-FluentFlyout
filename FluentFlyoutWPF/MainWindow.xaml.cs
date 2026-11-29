// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using FluentFlyout.Classes;
using FluentFlyout.Classes.Settings;
using FluentFlyout.Classes.Utils;
using FluentFlyout.Controls;
using FluentFlyout.Windows;
using FluentFlyoutWPF.Classes;
using FluentFlyoutWPF.Classes.Services;
using FluentFlyoutWPF.Classes.Utils;
using FluentFlyoutWPF.ViewModels;
using FluentFlyoutWPF.Windows;
using MicaWPF.Controls;
using MicaWPF.Core.Extensions;
using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Windows.ApplicationModel;
using Windows.Media.Control;
using static FluentFlyout.Classes.NativeMethods;
using static FluentFlyoutWPF.Classes.Utils.MonitorUtil;
using static WindowsMediaController.MediaManager;


namespace FluentFlyoutWPF;

public partial class MainWindow : MicaWindow
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    private int WM_TASKBARCREATED, WM_SHELLHOOK;

    private IntPtr _hookId = IntPtr.Zero;
    private LowLevelKeyboardProc _hookProc;

    private CancellationTokenSource cts; // to close the flyout after a certain time
    private long _lastFlyoutTime = 0;

    public readonly WindowsMediaController.MediaManager mediaManager = new();

    // for detecting changes in settings (lazy way)
    private int _position = SettingsManager.Current.Position;
    private bool _layout = SettingsManager.Current.CompactLayout;
    private bool _repeatEnabled = SettingsManager.Current.RepeatEnabled;
    private bool _shuffleEnabled = SettingsManager.Current.ShuffleEnabled;
    private bool _playerInfoEnabled = SettingsManager.Current.PlayerInfoEnabled;
    private bool _centerTitleArtist = SettingsManager.Current.CenterTitleArtist;
    private bool _seekBarEnabled = SettingsManager.Current.SeekbarEnabled;
    private bool _alwaysDisplay = SettingsManager.Current.MediaFlyoutAlwaysDisplay;
    private bool _mediaSessionSupportsSeekbar = false; // default off to handle initialization
    private bool _acrylicEnabled = false; // default off to handle initialization
    private int _themeOption = SettingsManager.Current.AppTheme;

    static Mutex singleton = new Mutex(true, "FluentFlyout"); // to prevent multiple instances of the app
    private bool _volumeShortcutKeyDown;
    private NextUpWindow? nextUpWindow = null; // to prevent multiple instances of NextUpWindow
    private string currentTitle = ""; // to prevent NextUpWindow from showing the same song

    private readonly int _seekbarUpdateInterval = 300;
    private readonly Timer _positionTimer;
    private bool _isActive;
    private bool _isDragging;
    private bool _isHiding = true;

    private LockWindow? lockWindow;
    private DateTime _lastSelfUpdateTimestamp = DateTime.MinValue;

    private readonly object _taskbarWindowsLock = new();
    internal readonly List<TaskbarWindow> taskbarWindows = [];
    internal TaskbarWindow? taskbarWindow
    {
        get
        {
            lock (_taskbarWindowsLock)
                return taskbarWindows.FirstOrDefault();
        }
    }

    internal List<TaskbarWindow> GetTaskbarWindowsSnapshot()
    {
        lock (_taskbarWindowsLock)
            return [.. taskbarWindows];
    }

    private VolumeMixerWindow? volumeMixerWindow;

    private readonly DispatcherTimer _displayRefreshTimer;
    private string _pendingDisplayRefreshReason = "Unknown";
    private bool _displayRefreshInProgress;
    private bool _isCleaningUp;
    private readonly string _previousVersion = string.Empty;

    internal static volatile bool ExplorerRestarting = false;

    public MainWindow()
    {
        DataContext = SettingsManager.Current;
        WindowHelper.SetNoActivate(this); // prevents some fullscreen apps from minimizing
        InitializeComponent();
        WindowHelper.SetTopmost(this); // more prevention of fullscreen apps minimizing

        _displayRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1000)
        };
        _displayRefreshTimer.Tick += DisplayRefreshTimer_Tick;

        if (!singleton.WaitOne(TimeSpan.Zero, true)) // if another instance is already running, close this one
        {
            // Signal the existing instance synchronously before exiting
            try
            {
                using EventWaitHandle settingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "FluentFlyout_OpenSettings");
                settingsEvent.Set();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to signal existing instance");
            }

            Environment.Exit(0);
        }

        Logger.Info("Starting FluentFlyout MainWindow");

        // in the existing instance, listen for the signal to open settings
        Task.Run(() =>
        {
            try
            {
                using (EventWaitHandle settingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "FluentFlyout_OpenSettings"))
                {
                    while (true)
                    {
                        settingsEvent.WaitOne();
                        Application.Current.Dispatcher.Invoke(() => { SettingsWindow.ShowInstance(); });
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Settings event listener error");
            }
        });

        try
        {
            SettingsManager.RestoreSettings();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to restore settings: {ex.Message}");
            Logger.Error(ex, "Failed to restore settings");
        }

        // RestoreSettings may replace SettingsManager.Current instance, so rebind DataContext.
        DataContext = SettingsManager.Current;

        if (SettingsManager.Current.Startup == true) // add to startup programs if enabled, needs improvement
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", true);
            string? executablePath = Environment.ProcessPath;
            if (key != null && executablePath != null)
                key.SetValue("FluentFlyout", executablePath);
        }

        // display tray icon if enabled
        if (!SettingsManager.Current.NIconHide)
        {
            nIcon.Visibility = Visibility.Visible;
        }

        cts = new CancellationTokenSource();

        mediaManager.Start();

        // dedicated 1s heartbeat so the taskbar widget time always reflects the
        // player's own timeline updates, regardless of flyout visibility/state
        _widgetTimeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _widgetTimeTimer.Tick += (_, _) =>
        {
            if (GetTaskbarWindowsSnapshot().Count == 0) return;
            UpdateTaskbarWidgetExtras();
            UpdateLyricsWidget();
            if (IsYtmActiveWithBridge())
                _ = RefreshYtmStateAsync();
        };
        _widgetTimeTimer.Start();

        // start the phone receiver (Phone Music Listener bridge) with restored settings
        Classes.Services.Phone.PhoneReceiverService.Instance.ApplyFromSettings();

        _hookProc = HookCallback;
        _hookId = SetHook(_hookProc);

        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -Width - 20; // workaround for window appearing on the screen before the animation starts
        CustomWindowChrome.CaptionHeight = 0; // hide the title bar

        mediaManager.OnAnyMediaPropertyChanged += MediaManager_OnAnyMediaPropertyChanged;
        mediaManager.OnAnyPlaybackStateChanged += CurrentSession_OnPlaybackStateChanged;
        mediaManager.OnAnyTimelinePropertyChanged += MediaManager_OnAnyTimelinePropertyChanged;
        mediaManager.OnAnySessionClosed += MediaManager_OnAnySessionClosed;

        InitializeHeadsetControls();

        WM_TASKBARCREATED = RegisterWindowMessage("TaskbarCreated");
        WM_SHELLHOOK = RegisterWindowMessage("SHELLHOOK");
        RegisterShellHookWindow(new WindowInteropHelper(this).Handle);

        _positionTimer = new Timer(SeekbarUpdateUi, null, Timeout.Infinite, Timeout.Infinite);
        if (_seekBarEnabled && GetActiveMediaSession()?.ControlSession is { } initControlSession)
        {
            try
            {
                var initTimeline = initControlSession.GetTimelineProperties();
                if (initTimeline != null)
                    UpdateSeekbarCurrentDuration(initTimeline.Position);
            }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
            {
                Logger.Debug(ex, "Failed to read initial timeline properties");
            }
        }

        _previousVersion = SettingsManager.Current.LastKnownVersion;

        // apply other things on new thread
        Dispatcher.Invoke(() =>
        {
            LocalizationManager.ApplyLocalization();

            try // update last known version. packaged (MSIX/Store) builds read the package identity
            {
                var version = Package.Current.Id.Version;
                SettingsManager.Current.LastKnownVersion = $"v{version.Major}.{version.Minor}.{version.Build}";
            }
            catch
            {
                // unpackaged (zip/loose exe) builds: fall back to the assembly version so
                // update checks work; "debug" would disable them entirely
                try
                {
                    var asm = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                    SettingsManager.Current.LastKnownVersion = asm != null && asm.Major > 0
                        ? $"v{asm.Major}.{asm.Minor}.{asm.Build}"
                        : "debug";
                }
                catch
                {
                    SettingsManager.Current.LastKnownVersion = "debug";
                }
            }

            Logger.Info($"Current version: {SettingsManager.Current.LastKnownVersion}");

            Notifications.ShowFirstOrUpdateNotification(_previousVersion, SettingsManager.Current.LastKnownVersion);
            FlowDirection = SettingsManager.Current.FlowDirection;

            // check for updates on startup
            _ = CheckForUpdatesOnStartupAsync();
        });
    }

    private void OnboardingExperiment(string previousVersion)
    {
        // show onboarding to new users (no previous version stored = user has never run the app before)
        if (string.IsNullOrEmpty(previousVersion))
        {
            if (ExperimentsService.HasExperiments)
            {
                if (ExperimentsService.CheckUuidInExperiment("onboarding") == "A")
                    OnboardingWindow.ShowInstance();
                else
                {
                    SettingsWindow.ShowInstance();
                    _ = TelemetryService.SendTelemetryEventAsync("onboarding_completed", "onboarding");
                }
            }
            else
                OnboardingWindow.ShowInstance();
        }
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        UpdateInstallerService.CleanupStaleBackups();
        try
        {
            var result = await UpdateCheckerService.CheckForUpdatesAsync(SettingsManager.Current.LastKnownVersion);

            if (result.Success)
            {
                UpdateState.Current.IsUpdateAvailable = result.IsUpdateAvailable;
                UpdateState.Current.NewestVersion = result.NewestVersion;
                UpdateState.Current.UpdateUrl = result.UpdateUrl;
                UpdateState.Current.DownloadUrl = result.DownloadUrl;
                UpdateState.Current.CanAutoUpdate = result.IsUpdateAvailable && !string.IsNullOrEmpty(result.DownloadUrl);
                UpdateState.Current.LastUpdateCheck = result.CheckedAt;

                if (result.IsUpdateAvailable)
                {
                    Notifications.ShowUpdateAvailableNotification(result.NewestVersion, result.UpdateUrl);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to check for updates on startup");
        }
    }

    public bool IsSessionAllowed(MediaSession? session)
    {
        if (session == null) return false;
        if (!SettingsManager.Current.AppFilteringEnabled) return true;

        string appId = session.Id ?? string.Empty;
        string appName = MediaPlayerData.GetAndCacheMediaPlayerData(appId).Item1 ?? appId;

        if (SettingsManager.Current.AppFilteringMode == 0) // Blacklist mode
        {
            if (SettingsManager.Current.BlockedApps != null &&
                SettingsManager.Current.BlockedApps.Any(b => MatchesFilterEntry(b, appName, appId)))
                return false;

            return true;
        }
        else // Whitelist mode
        {
            if (SettingsManager.Current.AllowedApps != null &&
                SettingsManager.Current.AllowedApps.Any(a => MatchesFilterEntry(a, appName, appId)))
                return true;

            return false;
        }
    }

    // display names are matched in full: entries always hold a whole app name, and a substring match let one entry
    // swallow others (blocking "Amazon Music" also blocked "Amazon Music SMTC Bridge"). the session id keeps substring
    // matching so an entry can still target a whole package or publisher
    private static bool MatchesFilterEntry(string entry, string appName, string appId)
    {
        if (string.IsNullOrWhiteSpace(entry)) return false; // an empty entry would match every session

        return appName.Equals(entry, StringComparison.OrdinalIgnoreCase) || appId.Contains(entry, StringComparison.OrdinalIgnoreCase);
    }

    public MediaSession? GetActiveMediaSession()
    {
        var validSessions = mediaManager.CurrentMediaSessions.Values.Where(IsSessionAllowed).ToList();

        if (validSessions.Count == 0) return null;

        var pinnedId = SettingsManager.Current.PinnedSessionId;
        if (!string.IsNullOrEmpty(pinnedId))
        {
            var pinned = validSessions.FirstOrDefault(s => s.Id == pinnedId);
            if (pinned != null)
                return pinned;

            SettingsManager.Current.PinnedSessionId = string.Empty;
        }

        // user-chosen priority app beats the focused session
        var priorityApp = SettingsManager.Current.MediaSessionPriorityApp;
        if (!string.IsNullOrWhiteSpace(priorityApp))
        {
            var prioritized = validSessions.FirstOrDefault(s =>
            {
                string name = MediaPlayerData.GetAndCacheMediaPlayerData(s.Id).Item1;
                return name.Equals(priorityApp, StringComparison.OrdinalIgnoreCase) ||
                       name.Contains(priorityApp, StringComparison.OrdinalIgnoreCase) ||
                       priorityApp.Contains(name, StringComparison.OrdinalIgnoreCase);
            });
            if (prioritized != null)
                return prioritized;
        }

        var focused = mediaManager.GetFocusedSession();
        if (focused != null && validSessions.Any(s => s.Id == focused.Id))
            return focused;

        return validSessions.FirstOrDefault();
    }

    public float? GetActiveMediaAppVolume()
    {
        if (volumeMixerWindow?.ViewModel is not { } volumeMixerViewModel ||
            GetActiveMediaSession() is not { } activeSession)
            return null;

        int? processId = MediaPlayerData.GetAndCacheProcessId(activeSession.Id);
        return processId.HasValue
            ? volumeMixerViewModel.GetSessionVolume(processId.Value)
            : null;
    }

    public void AdjustTaskbarVolume(float delta, int? modeOverride = null)
    {
        if (volumeMixerWindow?.ViewModel is not { } volumeMixerViewModel) return;

        int mode = modeOverride ?? SettingsManager.Current.TaskbarWidgetScrollVolumeMode;
        switch (mode)
        {
            // 0 = disabled, 1 = master volume, 2 = active media session
            case 1:
                bool success = volumeMixerViewModel.TryAdjustMasterVolume(delta);

                if (success && SettingsManager.Current.VolumeControlEnabled)
                    volumeMixerWindow?.ShowFlyout();
                break;

            case 2:
                if (GetActiveMediaSession() is not { } activeSession) return;

                int? processId = MediaPlayerData.GetAndCacheProcessId(activeSession.Id);
                if (processId.HasValue)
                {
                    volumeMixerViewModel.TryAdjustSessionVolume(processId.Value, delta);
                }
                break;
        }
    }

    public void RefreshFilteredMedia()
    {
        UpdateTaskbar();

        if (IsVisible)
        {
            var activeSession = GetActiveMediaSession();

            UpdateUI(activeSession);

            if (activeSession?.ControlSession != null)
            {
                try
                {
                    HandlePlayBackState(activeSession.ControlSession.GetPlaybackInfo()?.PlaybackStatus);
                }
                catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
                {
                    Logger.Debug(ex, "Failed to read playback state in RefreshFilteredMedia");
                    HandlePlayBackState(GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
                }
            }
            else
            {
                HandlePlayBackState(GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
            }
        }
    }

    public async Task<bool> TrySkipPreviousAsync()
    {
        var focusedSession = GetActiveMediaSession();
        if (focusedSession?.ControlSession == null) return false;
        try
        {
            return await focusedSession.ControlSession.TrySkipPreviousAsync();
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Failed to skip previous");
            return false;
        }
    }

    public async Task<bool> TryTogglePlayPauseAsync()
    {
        var focusedSession = GetActiveMediaSession();
        if (focusedSession?.ControlSession == null) return false;
        try
        {
            return await focusedSession.ControlSession.TryTogglePlayPauseAsync();
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Failed to toggle play/pause");
            return false;
        }
    }

    public async Task<bool> TrySkipNextAsync()
    {
        var focusedSession = GetActiveMediaSession();
        if (focusedSession?.ControlSession == null) return false;
        try
        {
            return await focusedSession.ControlSession.TrySkipNextAsync();
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Failed to skip next");
            return false;
        }
    }

    private bool? _ytmShuffleState;                 // YT Music shuffle state from the bridge
    private int? _ytmRepeatState;                   // 0 off, 1 all, 2 one
    private DateTime _lastYtmStateFetch = DateTime.MinValue;

    /// <summary>True when the focused session is YT Music and the bridge can control it.</summary>
    private bool IsYtmActiveWithBridge()
    {
        return SettingsManager.Current.YtmBridgeEnabled && IsYtmSession(GetActiveMediaSession());
    }

    /// <summary>Pulls shuffle/repeat state from the YT Music bridge (debounced) and refreshes the UI.</summary>
    private async Task RefreshYtmStateAsync(bool force = false)
    {
        if (!IsYtmActiveWithBridge())
        {
            _ytmShuffleState = null;
            _ytmRepeatState = null;
            return;
        }
        if (!force && (DateTime.UtcNow - _lastYtmStateFetch).TotalSeconds < 4) return;
        _lastYtmStateFetch = DateTime.UtcNow;

        (_ytmShuffleState, _ytmRepeatState) = await YtmBridgeService.Instance.GetShuffleRepeatStateAsync();
        UpdateTaskbarWidgetExtras();
        if (GetActiveMediaSession() is { } session && IsYtmSession(session))
            UpdateUI(session);
    }

    private static bool IsYtmSession(MediaSession? session)
    {
        if (session?.Id == null) return false;
        string id = session.Id.ToLowerInvariant();
        return id.Contains("youtube music") || id.Contains("youtube-music") || id.Contains("youtube_music");
    }

    public async Task<bool> TryToggleShuffleAsync()
    {
        var focusedSession = GetActiveMediaSession();
        if (focusedSession?.ControlSession == null) return false;

        if (ZcympBridgeService.IsZcympSession(focusedSession.Id) && await ZcympBridgeService.Instance.ControlAsync("shuffle"))
            return true;

        // SMTC cannot set shuffle for other apps' sessions — route YouTube Music
        // through its API Server plugin instead
        if (SettingsManager.Current.YtmBridgeEnabled && IsYtmSession(focusedSession))
        {
            bool ok = await YtmBridgeService.Instance.ToggleShuffleAsync();
            if (ok) await RefreshYtmStateAsync(force: true);
            return ok;
        }

        try
        {
            var playbackInfo = focusedSession.ControlSession.GetPlaybackInfo();
            if (playbackInfo == null) return false;
            bool shuffleOn = playbackInfo.IsShuffleActive == true;
            return await focusedSession.ControlSession.TryChangeShuffleActiveAsync(!shuffleOn);
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Failed to toggle shuffle");
            return false;
        }
    }

    public async Task<bool> TryCycleRepeatAsync()
    {
        var focusedSession = GetActiveMediaSession();
        if (focusedSession?.ControlSession == null) return false;

        if (ZcympBridgeService.IsZcympSession(focusedSession.Id) && await ZcympBridgeService.Instance.ControlAsync("repeat"))
        {
            await Task.Delay(300);
            await ZcympBridgeService.Instance.GetSongAsync();
            return true;
        }

        if (SettingsManager.Current.YtmBridgeEnabled && IsYtmSession(focusedSession))
        {
            bool ok = await YtmBridgeService.Instance.CycleRepeatAsync();
            if (ok) await RefreshYtmStateAsync(force: true);
            return ok;
        }

        try
        {
            var playbackInfo = focusedSession.ControlSession.GetPlaybackInfo();
            if (playbackInfo == null) return false;
            var next = playbackInfo.AutoRepeatMode switch
            {
                global::Windows.Media.MediaPlaybackAutoRepeatMode.List => global::Windows.Media.MediaPlaybackAutoRepeatMode.Track,
                global::Windows.Media.MediaPlaybackAutoRepeatMode.Track => global::Windows.Media.MediaPlaybackAutoRepeatMode.None,
                _ => global::Windows.Media.MediaPlaybackAutoRepeatMode.List,
            };
            return await focusedSession.ControlSession.TryChangeAutoRepeatModeAsync(next);
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Failed to cycle repeat");
            return false;
        }
    }

    /// <summary>
    /// Pushes shuffle/repeat states and the time readout to all taskbar widgets.
    /// </summary>
    public void UpdateTaskbarWidgetExtras()
    {
        if (_isCleaningUp || Dispatcher.HasShutdownStarted) return;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdateTaskbarWidgetExtras);
            return;
        }

        var windows = GetTaskbarWindowsSnapshot();
        if (windows.Count == 0) return;

        try
        {
            if (GetActiveMediaSession() is not { } session || session.ControlSession == null)
            {
                foreach (var tw in windows)
                {
                    tw.Widget.UpdateShuffleRepeat(null, null);
                    tw.Widget.UpdateTimeText("");
                    tw.Widget.SetTimeline(TimeSpan.Zero, DateTime.MinValue, false, TimeSpan.Zero);
                }
                return;
            }

            var info = session.ControlSession.GetPlaybackInfo();

            if (info == null || info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed)
            {
                foreach (var tw in windows)
                {
                    tw.Widget.UpdateShuffleRepeat(null, null);
                    tw.Widget.UpdateTimeText("");
                    tw.Widget.SetTimeline(TimeSpan.Zero, DateTime.MinValue, false, TimeSpan.Zero);
                }
                return;
            }

            bool ytm = SettingsManager.Current.YtmBridgeEnabled && IsYtmSession(session);
            bool zc = ZcympBridgeService.IsZcympSession(session.Id) && ZcympBridgeService.Instance.Repeat.HasValue;
            int? repeatMode = info.AutoRepeatMode switch
            {
                global::Windows.Media.MediaPlaybackAutoRepeatMode.List => 1,
                global::Windows.Media.MediaPlaybackAutoRepeatMode.Track => 2,
                global::Windows.Media.MediaPlaybackAutoRepeatMode.None => 0,
                _ => null,
            };

            // real data from the player's own timeline updates; extrapolate between
            // pushes only while actually playing
            var timeline = session.ControlSession.GetTimelineProperties();
            if (timeline == null) return;

            bool isPlaying = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var pos = isPlaying
                ? timeline.Position + (DateTime.Now - timeline.LastUpdatedTime.DateTime)
                : timeline.Position;
            string time = $"{FormatTime(pos)} / {FormatTime(timeline.EndTime)}";

            foreach (var tw in windows)
            {
                tw.Widget.UpdateShuffleRepeat(
                    ytm ? _ytmShuffleState : info.IsShuffleActive,
                    ytm ? _ytmRepeatState : (ZcympBridgeService.IsZcympSession(session.Id) && ZcympBridgeService.Instance.Repeat.HasValue ? ZcympBridgeService.Instance.Repeat : repeatMode),
                    ytm || zc ? true : null,
                    ytm || zc ? true : null);
                tw.Widget.UpdateTimeText(time);
                tw.Widget.SetTimeline(pos, timeline.LastUpdatedTime.DateTime, isPlaying, timeline.EndTime);
            }
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to update taskbar widget extras");
        }
    }

    private static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    /// <summary>Requests lyrics for the current track (taskbar lyrics widget).</summary>
    public void NotifyLyricsTrackChanged(string title, string artist)
    {
        if (!SettingsManager.Current.IsAnyMonitorLyricsEnabled || _isCleaningUp || Dispatcher.HasShutdownStarted) return;

        string key = $"{artist}|{title}";
        TimeSpan duration = TimeSpan.Zero;
        try
        {
            if (GetActiveMediaSession()?.ControlSession is { } controlSession)
                duration = controlSession.GetTimelineProperties()?.EndTime ?? TimeSpan.Zero;
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to read timeline for lyrics");
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (_isCleaningUp || key == _lyricsTrackKey) return;
            _lyricsTrackKey = key;
            foreach (var tw in GetTaskbarWindowsSnapshot())
            {
                tw.Lyrics.SetTrack(artist, title, duration);
            }
        });
    }

    /// <summary>
    /// 1 Hz lyrics upkeep: pushes the playing track if it changed (the
    /// MediaPropertyChanged event can be missed when a session publishes metadata
    /// before the media manager registers it — e.g. the phone receiver), and feeds
    /// the playback clock. Positions are extrapolated in the control between pushes.
    /// Also drives the visualizer app gate.
    /// </summary>
    private async void UpdateLyricsWidget()
    {
        if (_isCleaningUp || Dispatcher.HasShutdownStarted) return;

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(UpdateLyricsWidget);
            return;
        }

        if (GetTaskbarWindowsSnapshot().Count == 0) return;

        try
        {
            if (GetActiveMediaSession() is not { } session || session.ControlSession == null)
            {
                LogLyricsHeartbeat("no session");
                return;
            }

            var info = session.ControlSession.GetPlaybackInfo();
            if (info == null || info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed)
            {
                LogLyricsHeartbeat($"closed ({session.Id})");
                return;
            }

            var mediaProps = TryGetMediaProperties(session.ControlSession);
            if (mediaProps == null || string.IsNullOrWhiteSpace(mediaProps.Title))
            {
                LogLyricsHeartbeat($"no props/title ({session.Id})");
                return;
            }

            LogLyricsHeartbeat($"{info.PlaybackStatus} '{mediaProps.Title}'");

            NotifyLyricsTrackChanged(mediaProps.Title, mediaProps.Artist);

            // always feed the clock: it also drives the pause auto-hide
            var timeline = session.ControlSession.GetTimelineProperties();
            if (timeline == null) return;

            bool playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            // Chromium-hosted YT Music sessions (e.g. the Opera sidebar) update their SMTC
            // status tens of seconds late, which kept the pause-hidden lyrics away long
            // after an audible resume. The desktop app's own API server reports instantly,
            // so for YT Music sessions it wins the playing flag — but only while it is
            // actually playing the same track the session reports.
            if ((SettingsManager.Current.YtmBridgeEnabled && IsYtmSession(session)) || ZcympBridgeService.IsZcympSession(session.Id))
            {
                var bridge = await GetBridgeSongCachedAsync();
                if (_isCleaningUp) return;
                if (GetActiveMediaSession() is not { } currentSession || currentSession.Id != session.Id || currentSession.ControlSession == null)
                    return;

                if (bridge != null && TitlesMatch(bridge.Title, mediaProps.Title))
                    playing = !bridge.IsPaused;
            }

            foreach (var tw in GetTaskbarWindowsSnapshot())
            {
                tw.Lyrics.SetClock(timeline.Position, timeline.LastUpdatedTime.DateTime, playing);
            }

            UpdateVisualizerGate(mediaProps.Title, mediaProps.Artist,
                info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing);
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Failed to update lyrics widget");
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to update lyrics widget");
        }
    }

    private Classes.Services.YtmBridgeService.BridgeSong? _lastBridgeSong;
    private DateTime _lastBridgeSongFetch = DateTime.MinValue;

    /// <summary>Debounced (2 s) bridge song poll for the lyrics clock override.</summary>
    private async Task<Classes.Services.YtmBridgeService.BridgeSong?> GetBridgeSongCachedAsync()
    {
        if (_lastBridgeSongFetch != DateTime.MinValue && (DateTime.Now - _lastBridgeSongFetch).TotalSeconds < 2)
            return _lastBridgeSong;
        _lastBridgeSongFetch = DateTime.Now;
        _lastBridgeSong = await Classes.Services.YtmBridgeService.Instance.GetSongAsync();
        return _lastBridgeSong;
    }

    /// <summary>Tolerant title comparison for bridge-vs-session identity (spacing ignored).</summary>
    private static bool TitlesMatch(string a, string b)
    {
        string na = a.Replace(" ", "").ToLowerInvariant();
        string nb = b.Replace(" ", "").ToLowerInvariant();
        return na.Length > 0 && nb.Length > 0 && (na.Contains(nb, StringComparison.Ordinal) || nb.Contains(na, StringComparison.Ordinal));
    }

    /// <summary>
    /// Visualizer app gate: when a target app is configured, the equalizer animates
    /// only while that app is the playing session (matched like the priority app).
    /// </summary>
    private void UpdateVisualizerGate(string title, string artist, bool playing)
    {
        var target = SettingsManager.Current.TaskbarVisualizerTargetApp;
        if (string.IsNullOrWhiteSpace(target))
        {
            Visualizer.TargetAudible = true;
            return;
        }

        bool audible = playing;
        if (audible)
        {
            try
            {
                if (GetActiveMediaSession() is { } activeSession && !string.IsNullOrEmpty(activeSession.Id))
                {
                    string app = MediaPlayerData.GetAndCacheMediaPlayerData(activeSession.Id).Item1;
                    audible = app.Contains(target, StringComparison.OrdinalIgnoreCase) ||
                              target.Contains(app, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    audible = false;
                }
            }
            catch (Exception ex)
            {
                Logger.Debug(ex, "Failed to resolve visualizer gate app");
            }
        }

        Visualizer.TargetAudible = audible;
    }

    /// <summary>
    /// Pushes the already-playing track to the lyrics widget (startup / taskbar window recreation).
    /// </summary>
    public void PushInitialLyricsTrack()
    {
        try
        {
            if (GetActiveMediaSession() is not { } session || session.ControlSession == null) return;
            var info = TryGetMediaProperties(session.ControlSession);
            if (info == null || string.IsNullOrWhiteSpace(info.Title)) return;
            _lyricsTrackKey = "";
            NotifyLyricsTrackChanged(info.Title, info.Artist);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to push initial lyrics track");
        }
    }

    private string _lyricsTrackKey = ""; // track identity already pushed to the lyrics widget
    private string _lastLyricsHeartbeat = ""; // last distinct heartbeat state, for change-only logging

    /// <summary>Logs the lyrics heartbeat only when its state changes (NLog collapses repeats).</summary>
    private void LogLyricsHeartbeat(string state)
    {
        if (state == _lastLyricsHeartbeat) return;
        _lastLyricsHeartbeat = state;
        Logger.Info("Lyrics heartbeat: {0}", state);
    }

    public void RefreshMediaUi()
    {
        if (GetActiveMediaSession() is { } session)
            UpdateUI(session);
    }

    public async Task<bool> TryOpenMediaPlayerAsync()
    {
        try
        {
            if (GetActiveMediaSession() is { } activeSession && activeSession.ControlSession != null)
            {
                var mediaProperties = TryGetMediaProperties(activeSession.ControlSession);
                return await Task.Run(() => MediaPlayerData.TryActivateMediaPlayer(activeSession.Id, mediaProperties?.Title));
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to open media player");
        }
        return false;
    }

    private static GlobalSystemMediaTransportControlsSessionMediaProperties? TryGetMediaProperties(GlobalSystemMediaTransportControlsSession? controlSession)
    {
        if (controlSession == null) return null;

        try
        {
            return controlSession.TryGetMediaPropertiesAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Error(ex, "Failed to retrieve data from the player");
            return null;
        }
    }

    private void openSettings(object? sender, EventArgs e)
    {
        SettingsWindow.ShowInstance();
    }

    public static int getDuration() // get the duration of the animation based on the speed setting
    {
        int msDuration = SettingsManager.Current.FlyoutAnimationSpeed switch
        {
            0 => 0, // off
            1 => 150, // 0.5x
            2 => 300, // 1x
            3 => 450, // 1.5x
            4 => 600, // 2x
            _ => 900 // 3x
        };
        return msDuration;
    }

    public EasingFunctionBase getEasingStyle(bool easeOut)
    {
        EasingMode easingMode = easeOut ? EasingMode.EaseOut : EasingMode.EaseIn;
        EasingFunctionBase easingStyle = SettingsManager.Current.FlyoutAnimationEasingStyle switch
        {
            // 0 is linear, null
            1 => new SineEase { EasingMode = easingMode }, // sine
            2 => new QuadraticEase { EasingMode = easingMode }, // quadratic
            _ => new CubicEase { EasingMode = easingMode }, // cubic
        };
        return easingStyle;
    }

    private MonitorUtil.MonitorInfo getSelectedMonitor()
    {
        return MonitorUtil.GetSelectedMonitor(SettingsManager.Current.FlyoutSelectedMonitor);
    }

    /// <summary>
    /// Computes the final resting position (left, top) for a window based on the current
    /// position setting and the selected monitor's work area.
    /// </summary>
    private static double GetBottomCenterFlyoutBottomMargin(bool reserveNativeVolumeOsdSpace)
    {
        if (!reserveNativeVolumeOsdSpace)
            return 16;

        return SettingsManager.Current.VolumeControlEnabled && SettingsManager.Current.VolumeControlAboveMediaFlyout ? 16 : 80;
    }

    private (double left, double top) GetFinalPosition(Rect windowRect, Rect workArea, bool reserveNativeVolumeOsdSpace = false)
    {
        int position = SettingsManager.Current.Position;
        double left = position switch
        {
            0 or 3 => workArea.Left + 16,
            2 or 5 => workArea.Left + workArea.Width - windowRect.Width - 16,
            _ => workArea.Left + workArea.Width / 2 - windowRect.Width / 2
        };
        double top = position switch
        {
            0 or 2 => workArea.Top + workArea.Height - windowRect.Height - 16,
            1 => workArea.Top + workArea.Height - windowRect.Height - GetBottomCenterFlyoutBottomMargin(reserveNativeVolumeOsdSpace),
            _ => workArea.Top + 16
        };
        return (left, top);
    }

    private static double GetWindowDpiScaleY(Window window, MonitorInfo monitor)
    {
        if (PresentationSource.FromVisual(window)?.CompositionTarget is { } target &&
            target.TransformToDevice.M22 > 0)
        {
            return target.TransformToDevice.M22;
        }

        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            uint windowDpi = GetDpiForWindow(hwnd);
            if (windowDpi > 0)
                return windowDpi / 96.0;
        }

        return monitor.dpiY > 0 ? monitor.dpiY / 96.0 : 1.0;
    }

    public void OpenAnimation(MicaWindow window, bool alwaysBottom = false, MonitorInfo? selectedMonitor = null, MicaWindow? aboveReference = null, bool reserveNativeVolumeOsdSpace = false)
    {
        if (window.Triggers[0] is not EventTrigger eventTriggers)
        {
            Logger.Error("OpenAnimation: EventTriggers is null.");
            return;
        }
        if (eventTriggers.Actions[0] is not BeginStoryboard beginStoryboard)
        {
            Logger.Error("OpenAnimation: BeginStoryboard is null.");
            return;
        }
        var storyboard = beginStoryboard.Storyboard;

        DoubleAnimation moveAnimation = (DoubleAnimation)storyboard.Children[0];
        var monitor = selectedMonitor != null ? selectedMonitor.Value : getSelectedMonitor();
        var workArea = monitor.workArea;

        // prevent flickering
        WindowHelper.SetVisibility(window, false); // window.Visibility = Visibility.Hidden works with some delay

        // Update the DPI by moving the window to the target workArea, ignoring WPF scaling
        WindowHelper.SetPosition(window, workArea.Left, workArea.Top);
        window.UpdateLayout();
        var windowRect = WindowHelper.GetPlacement(window); // here we take the updated window size in raw coordinates.

        double window_left = 0;

        // If a reference window is provided and visible, position the window next to it
        if (aboveReference != null && aboveReference.IsVisible)
        {
            // Here we work with raw monitor coordinates, without taking DPI into account.
            double dpiScaleX = monitor.dpiX > 0 ? monitor.dpiX / 96.0 : 1.0;
            double dpiScaleY = monitor.dpiY > 0 ? monitor.dpiY / 96.0 : 1.0;
            double refWidth = aboveReference.Width * dpiScaleX;
            double refHeight = aboveReference.Height * dpiScaleY;
            var refRect = new Rect(0, 0, refWidth, refHeight);
            var (refLeft, refTop) = GetFinalPosition(refRect, workArea, reserveNativeVolumeOsdSpace);

            window_left = refLeft + refWidth / 2 - windowRect.Width / 2;
            double aboveTop = refTop - windowRect.Height - 8;
            bool isTop = SettingsManager.Current.Position switch
            {
                3 or 4 or 5 => true,
                _ => false
            };

            // If the reference window is too close to the top edge, we place the flyout below it instead of above to prevent it from going off-screen.
            if (isTop)
                aboveTop = refTop + refHeight + 8;

            moveAnimation.To = aboveTop;
            if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                moveAnimation.From = moveAnimation.To;
            else
                moveAnimation.From = isTop ? aboveTop - 20 : aboveTop + 20;
        }
        // default behavior: position the flyout based on the user's settings
        else if (alwaysBottom == false)
        {
            _position = SettingsManager.Current.Position;
            if (_position == 0)
            {
                window_left = workArea.Left + 16;
                moveAnimation.To = workArea.Top + workArea.Height - windowRect.Height - 16;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0) // if off, don't animate (just appear at the bottom)
                    moveAnimation.From = moveAnimation.To;
                else
                    moveAnimation.From = workArea.Top + workArea.Height - windowRect.Height + 4; // appear from the bottom of the screen
            }
            else if (_position == 1)
            {
                window_left = workArea.Left + workArea.Width / 2 - windowRect.Width / 2;
                double bottomMargin = GetBottomCenterFlyoutBottomMargin(reserveNativeVolumeOsdSpace);
                double moveTo = workArea.Top + workArea.Height - windowRect.Height - bottomMargin;
                moveAnimation.To = moveTo;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                    moveAnimation.From = moveTo;
                else
                    moveAnimation.From = moveTo + 20;
            }
            else if (_position == 2)
            {
                window_left = workArea.Left + workArea.Width - windowRect.Width - 16;
                moveAnimation.To = workArea.Top + workArea.Height - windowRect.Height - 16;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                    moveAnimation.From = moveAnimation.To;
                else
                    moveAnimation.From = workArea.Top + workArea.Height - windowRect.Height + 4;
            }
            else if (_position == 3)
            {
                window_left = workArea.Left + 16;
                moveAnimation.To = workArea.Top + 16;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                    moveAnimation.From = moveAnimation.To;
                else
                    moveAnimation.From = workArea.Top + -4;
            }
            else if (_position == 4)
            {
                window_left = workArea.Left + workArea.Width / 2 - windowRect.Width / 2;
                moveAnimation.To = workArea.Top + 16;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                    moveAnimation.From = moveAnimation.To;
                else
                    moveAnimation.From = workArea.Top + -4;
            }
            else if (_position == 5)
            {
                window_left = workArea.Left + workArea.Width - windowRect.Width - 16;
                moveAnimation.To = workArea.Top + 16;
                if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                    moveAnimation.From = moveAnimation.To;
                else
                    moveAnimation.From = workArea.Top + -4;
            }
        }
        // other cases (e.g. if alwaysBottom is true): position the flyout at the bottom center of the screen
        else
        {
            window_left = workArea.Left + workArea.Width / 2 - windowRect.Width / 2;
            moveAnimation.To = workArea.Top + workArea.Height - windowRect.Height - 16;
            if (SettingsManager.Current.FlyoutAnimationSpeed == 0)
                moveAnimation.From = moveAnimation.To;
            else
                moveAnimation.From = workArea.Top + workArea.Height - windowRect.Height + 4;
        }

        // Set the initial position in raw coordinates.
        WindowHelper.SetPosition(window, window_left, moveAnimation.From!.Value);

        // Next coordinates will be used to set Window.Top, which takes WPF DPI scaling into account.
        double windowDpiScaleY = GetWindowDpiScaleY(window, monitor);
        moveAnimation.From /= windowDpiScaleY;
        moveAnimation.To /= windowDpiScaleY;

        int msDuration = getDuration();

        DoubleAnimation opacityAnimation = (DoubleAnimation)storyboard.Children[1];
        opacityAnimation.From = SettingsManager.Current.FlyoutAnimationSpeed == 0 ? 1 : 0;
        opacityAnimation.To = 1;
        opacityAnimation.Duration = new Duration(TimeSpan.FromMilliseconds(msDuration));

        if (SettingsManager.Current.FlyoutAnimationEasingStyle == 0) moveAnimation.EasingFunction = opacityAnimation.EasingFunction = null;
        else moveAnimation.EasingFunction = opacityAnimation.EasingFunction = getEasingStyle(true);
        moveAnimation.Duration = new Duration(TimeSpan.FromMilliseconds(msDuration));

        storyboard.Begin(window);
        WindowHelper.SetVisibility(window, true);
        WindowHelper.SetTopmost(window);
    }

    public void CloseAnimation(MicaWindow window, MonitorInfo? selectedMonitor = null)
    {
        if (window.Triggers[0] is not EventTrigger eventTriggers)
        {
            Logger.Error("CloseAnimation: EventTriggers is null.");
            return;
        }
        if (eventTriggers.Actions[0] is not BeginStoryboard beginStoryboard)
        {
            Logger.Error("CloseAnimation: BeginStoryboard is null.");
            return;
        }
        var storyboard = beginStoryboard.Storyboard;

        DoubleAnimation moveAnimation = (DoubleAnimation)storyboard.Children[0];
        var monitor = selectedMonitor != null ? selectedMonitor.Value : getSelectedMonitor();
        var workArea = monitor.workArea;
        window.UpdateLayout();
        Rect windowRect = WindowHelper.GetPlacement(window);

        // Use the window's actual current position as the animation start
        moveAnimation.From = windowRect.Top;

        if (SettingsManager.Current.FlyoutAnimationSpeed != 0)
        {
            // Determine slide direction
            bool isTopHalf = windowRect.Top + windowRect.Height / 2 < workArea.Top + workArea.Height / 2;
            moveAnimation.To = windowRect.Top + (isTopHalf ? -20 : 20);
        }
        else
        {
            moveAnimation.To = windowRect.Top;
        }

        double windowDpiScaleY = GetWindowDpiScaleY(window, monitor);
        moveAnimation.From /= windowDpiScaleY;
        moveAnimation.To /= windowDpiScaleY;

        int msDuration = getDuration();

        DoubleAnimation opacityAnimation = (DoubleAnimation)storyboard.Children[1];
        opacityAnimation.From = 1;
        opacityAnimation.To = 0;
        opacityAnimation.Duration = new Duration(TimeSpan.FromMilliseconds(msDuration));

        if (SettingsManager.Current.FlyoutAnimationEasingStyle == 0) moveAnimation.EasingFunction = opacityAnimation.EasingFunction = null;
        else moveAnimation.EasingFunction = opacityAnimation.EasingFunction = getEasingStyle(false);
        moveAnimation.Duration = new Duration(TimeSpan.FromMilliseconds(msDuration));

        storyboard.Begin(window);
    }

    public void UpdateTaskbar()
    {
        var activeSession = GetActiveMediaSession();
        if (!mediaManager.IsStarted || activeSession == null || activeSession.ControlSession == null)
        {
            foreach (var tw in GetTaskbarWindowsSnapshot())
            {
                tw.UpdateUi("-", "-", null, GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
            }
            UpdateTaskbarWidgetExtras();
            return;
        }

        try
        {
            var songInfo = TryGetMediaProperties(activeSession.ControlSession);
            if (songInfo == null)
            {
                UpdateTaskbarWidgetExtras();
                return;
            }

            var playbackInfo = activeSession.ControlSession.GetPlaybackInfo();
            var thumbnail = BitmapHelper.GetThumbnail(songInfo.Thumbnail ?? ZcympBridgeService.Instance.FallbackThumbnail(songInfo.Title));
            BitmapHelper.GetDominantColors(1);
            foreach (var tw in GetTaskbarWindowsSnapshot())
            {
                tw.UpdateUi(songInfo.Title, songInfo.Artist, thumbnail, playbackInfo?.PlaybackStatus, playbackInfo?.Controls);
            }
            UpdateTaskbarWidgetExtras();
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Failed to update taskbar");
        }
    }

    public void reportBug(object? sender, EventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "https://github.com/unchihugo/FluentFlyout/issues/new/choose",
            UseShellExecute = true
        });
    }

    private void openRepository(object? sender, EventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "https://github.com/unchihugo/FluentFlyout",
            UseShellExecute = true
        });
    }

    public void openLogsFolder(object? sender, EventArgs e)
    {
        try
        {
            Process.Start("explorer.exe", FileSystemHelper.GetLogsPath());
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to open logs folder");
        }
    }

    private void pauseOtherMediaSessionsIfNeeded(MediaSession mediaSession)
    {
        if (SettingsManager.Current.PauseOtherSessionsEnabled && mediaSession.ControlSession != null)
        {
            try
            {
                if (mediaSession.ControlSession.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    _ = PauseOtherSessions(mediaSession);
                }
            }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
            {
                Logger.Debug(ex, "Failed to check playback status before pausing other sessions");
            }
        }
    }

    private void CurrentSession_OnPlaybackStateChanged(MediaSession mediaSession, GlobalSystemMediaTransportControlsSessionPlaybackInfo? playbackInfo = null)
    {
#if DEBUG
        try
        {
            Logger.Debug("Playback state changed: " + mediaSession.Id + " " + mediaSession.ControlSession?.GetPlaybackInfo()?.PlaybackStatus);
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Playback state changed debug read failed");
        }
#endif
        pauseOtherMediaSessionsIfNeeded(mediaSession);

        var focusedSession = GetActiveMediaSession();
        if (focusedSession == null || focusedSession.ControlSession == null)
        {
            foreach (var tw in GetTaskbarWindowsSnapshot())
            {
                tw.UpdateUi("-", "-", null, GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
            }
            UpdateTaskbarWidgetExtras();
            return;
        }

        GlobalSystemMediaTransportControlsSessionPlaybackInfo? tbPlayback = null;
        try
        {
            var tbSongInfo = TryGetMediaProperties(focusedSession.ControlSession);
            if (tbSongInfo != null)
            {
                var tbThumbnail = BitmapHelper.GetThumbnail(tbSongInfo.Thumbnail ?? ZcympBridgeService.Instance.FallbackThumbnail(tbSongInfo.Title));
                BitmapHelper.GetDominantColors(1);
                tbPlayback = focusedSession.ControlSession.GetPlaybackInfo();

                foreach (var tw in GetTaskbarWindowsSnapshot())
                {
                    tw.UpdateUi(tbSongInfo.Title, tbSongInfo.Artist, tbThumbnail, tbPlayback?.PlaybackStatus, tbPlayback?.Controls);
                }
                UpdateTaskbarWidgetExtras();
            }
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Failed to update taskbar on playback state change");
        }

        var statusToReport = playbackInfo?.PlaybackStatus ?? tbPlayback?.PlaybackStatus;
        if (_isCleaningUp || Dispatcher.HasShutdownStarted) return;

        Dispatcher.BeginInvoke(() =>
        {
            if (_isCleaningUp) return;
            if (IsVisible)
            {
                UpdateUI(focusedSession);
                HandlePlayBackState(statusToReport);
            }
        });
    }

    // for determining whether MediaPropertyChanged has no changes
    private string previousMediaProperty = "";
    private int previousMediaPropertyThumbnail = 0;
    private void MediaManager_OnAnyMediaPropertyChanged(MediaSession mediaSession, GlobalSystemMediaTransportControlsSessionMediaProperties mediaProperties)
    {
        // sometimes mediaSession.ControlSession can be null
        if (mediaSession.ControlSession == null)
            return;

#if DEBUG
        try
        {
            Logger.Debug("Media property changed: " + mediaProperties.Title + " " + mediaSession.ControlSession?.GetPlaybackInfo()?.PlaybackStatus);
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Media property changed debug read failed");
        }
#endif
        var currentActiveSession = GetActiveMediaSession();
        if (currentActiveSession == null || currentActiveSession.ControlSession == null)
        {
            foreach (var tw in GetTaskbarWindowsSnapshot())
            {
                tw.UpdateUi("-", "-", null, GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
            }
            UpdateTaskbarWidgetExtras();
            return;
        }

        GlobalSystemMediaTransportControlsSessionMediaProperties? songInfo;
        GlobalSystemMediaTransportControlsSessionPlaybackInfo? playbackInfo;
        try
        {
            songInfo = TryGetMediaProperties(currentActiveSession.ControlSession);
            if (songInfo == null)
                return;

            playbackInfo = currentActiveSession.ControlSession.GetPlaybackInfo();
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Failed to read media properties/playback info");
            return;
        }

        string check = songInfo.Title + songInfo.Artist + playbackInfo?.PlaybackStatus;
        int checkThumbnail = BitmapHelper.GetStableThumbnailHash(songInfo.Thumbnail);
        bool onlyThumbnailChanged = false;
        if (previousMediaProperty == check)
        {
            onlyThumbnailChanged = true;
            if (previousMediaPropertyThumbnail == checkThumbnail)
                return; // prevent multiple calls for the same song info
        }

        previousMediaProperty = check;
        previousMediaPropertyThumbnail = checkThumbnail;

        var thumbnail = BitmapHelper.GetThumbnail(songInfo.Thumbnail ?? ZcympBridgeService.Instance.FallbackThumbnail(songInfo.Title));
        BitmapHelper.GetDominantColors(1);

        foreach (var tw in GetTaskbarWindowsSnapshot())
        {
            tw.UpdateUi(songInfo.Title, songInfo.Artist, thumbnail, playbackInfo?.PlaybackStatus, playbackInfo?.Controls);
        }

        NotifyLyricsTrackChanged(songInfo.Title, songInfo.Artist);

        pauseOtherMediaSessionsIfNeeded(mediaSession);

        if (_isCleaningUp || Dispatcher.HasShutdownStarted) return;

        bool hasThumbnail = songInfo.Thumbnail != null;
        string songTitle = songInfo.Title;
        string songArtist = songInfo.Artist;
        var playbackStatus = playbackInfo?.PlaybackStatus;

        Dispatcher.BeginInvoke(() =>
        {
            if (_isCleaningUp) return;

            if (SettingsManager.Current.NextUpEnabled && !FullscreenDetector.IsFullscreenApplicationRunning()) // show NextUpWindow if enabled in settings
            {
                void createNewNextUpWindow()
                {
                    if (nextUpWindow == null && playbackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    {
                        nextUpWindow = new NextUpWindow(songTitle, songArtist, thumbnail);
                        currentTitle = songTitle;
                        nextUpWindow.Closed += (s, e) => nextUpWindow = null; // set nextUpWindow to null when closed
                    }
                }

                if (nextUpWindow == null && !IsVisible && hasThumbnail && currentTitle != songTitle)
                {
                    createNewNextUpWindow();
                }
                else if (nextUpWindow != null && !onlyThumbnailChanged)
                {
                    WindowHelper.SetVisibility(nextUpWindow, false); // prevents rare flickering during rapid closing
                    nextUpWindow.Close(); // must be cleared by the Closed event
                    createNewNextUpWindow();
                }
                else if (nextUpWindow != null && hasThumbnail)
                {
                    nextUpWindow?.UpdateThumbnail(thumbnail);
                }
            }

            if (IsVisible)
            {
                var focusedSession = GetActiveMediaSession();
                if (focusedSession?.ControlSession != null)
                {
                    try
                    {
                        HandlePlayBackState(focusedSession.ControlSession.GetPlaybackInfo()?.PlaybackStatus);
                        UpdateUI(focusedSession);
                    }
                    catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
                    {
                        Logger.Debug(ex, "Failed to refresh UI on media property change");
                    }
                }
            }
        });
    }

    private void MediaManager_OnAnyTimelinePropertyChanged(MediaSession mediaSession, GlobalSystemMediaTransportControlsSessionTimelineProperties timelineProperties)
    {
        if (GetActiveMediaSession() is not { } session || session.Id != mediaSession.Id) return;

        if (_seekBarEnabled && !_isCleaningUp && !Dispatcher.HasShutdownStarted)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_isCleaningUp || Visibility != Visibility.Visible || _isHiding || _isDragging) return;
                if (session.ControlSession == null) return;

                try
                {
                    var timeline = session.ControlSession.GetTimelineProperties();
                    var playback = session.ControlSession.GetPlaybackInfo();
                    if (timeline != null)
                    {
                        _lastSelfUpdateTimestamp = DateTime.Now;
                        UpdateSeekbarCurrentDuration(timeline.Position);
                    }
                    if (playback != null)
                    {
                        HandlePlayBackState(playback.PlaybackStatus);
                    }
                }
                catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
                {
                    Logger.Debug(ex, "Failed to update seekbar on timeline change");
                }
            });
        }

        UpdateTaskbarWidgetExtras();
        UpdateLyricsWidget();
    }

    private void MediaManager_OnAnySessionClosed(MediaSession mediaSession)
    {
#if DEBUG
        Logger.Debug("Session closed: " + (mediaSession.Id).ToString());
#endif
        if (!string.IsNullOrEmpty(SettingsManager.Current.PinnedSessionId)
            && SettingsManager.Current.PinnedSessionId == mediaSession.Id)
        {
            SettingsManager.Current.PinnedSessionId = string.Empty;
        }

        // nothing playing anymore — the lyrics widget must not linger
        if (GetActiveMediaSession() == null)
        {
            _lyricsTrackKey = "";
            foreach (var tw in GetTaskbarWindowsSnapshot())
            {
                var window = tw;
                window.Dispatcher.BeginInvoke(() => window.Lyrics.Clear());
            }
        }

        UpdateTaskbar();
    }

    private static IntPtr SetHook(LowLevelKeyboardProc proc) // set the keyboard hook
    {
        using Process curProcess = Process.GetCurrentProcess();
        using ProcessModule? curModule = curProcess.MainModule;
        if (curModule == null)
        {
            Logger.Warn("Failed to set keyboard hook - FluentFlyout will now rely on WndProc only");
            return IntPtr.Zero;
        }
        IntPtr hook = SetWindowsHookEx(WH_KEYBOARD_LL, proc, GetModuleHandle(curModule.ModuleName), 0);
        if (hook == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            Logger.Warn($"SetWindowsHookEx failed (Win32Error={error}) - FluentFlyout will now rely on WndProc only");
        }
        return hook;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            bool isKeyDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
            bool isKeyUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;

            if (isKeyDown || isKeyUp)
            {
                int vkCode = Marshal.ReadInt32(lParam);

                if (vkCode == VK_V)
                {
                    if (isKeyUp)
                    {
                        _volumeShortcutKeyDown = false;
                    }
                    else if (isKeyDown && !_volumeShortcutKeyDown)
                    {
                        _volumeShortcutKeyDown = true;

                        if (SettingsManager.Current.VolumeFlyoutShortcutEnabled
                            && (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
                            && (GetAsyncKeyState(VK_MENU) & 0x8000) != 0)
                        {
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (_isCleaningUp) return;
                                var activeSession = GetActiveMediaSession();
                                if (activeSession == null) ShowVolumeFlyout();
                                else ShowMediaFlyout(withVolume: true);
                            });
                        }
                    }
                }

                bool mediaKeysPressed = vkCode == 0xB3 || vkCode == 0xB0 || vkCode == 0xB1 || vkCode == 0xB2; // Play/Pause, next, previous, stop
                bool volumeKeysPressed = vkCode == 0xAD || vkCode == 0xAE || vkCode == 0xAF; // Mute, Volume Down, Volume Up

                // MainWindow.WndProc() also handles media and volume keys
                if (mediaKeysPressed || volumeKeysPressed)
                {
                    if (isKeyDown)
                    {
                        bool showMedia = mediaKeysPressed || (!SettingsManager.Current.MediaFlyoutVolumeKeysExcluded && volumeKeysPressed);
                        bool isVolumeKey = volumeKeysPressed;
                        int capturedVkCode = vkCode;

                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_isCleaningUp) return;

                            if (showMedia)
                                TryShowMediaFlyoutDebounced();

                            ShowVolumeFlyout();

                            if (isVolumeKey && SettingsManager.Current.VolumeControlEnabled && volumeMixerWindow != null)
                            {
                                volumeMixerWindow.ViewModel.ApplyVolumeKey(capturedVkCode);
                            }
                        });
                    }

                    if (volumeKeysPressed && SettingsManager.Current.VolumeControlEnabled && volumeMixerWindow != null)
                    {
                        // Windows never sees this key (swallowed below), so the native
                        // volume OSD can't appear next to our flyout — apply the step
                        // ourselves on the audio endpoint instead.
                        return (IntPtr)1; // swallow down and up alike
                    }
                }

                if (SettingsManager.Current.LockKeysEnabled && isKeyUp)
                {
                    string? lockResourceKey = vkCode switch
                    {
                        0x14 when SettingsManager.Current.LockKeysCapsEnabled => "LockWindow_CapsLock",
                        0x90 when SettingsManager.Current.LockKeysNumEnabled => "LockWindow_NumLock",
                        0x91 when SettingsManager.Current.LockKeysScrollEnabled => "LockWindow_ScrollLock",
                        0x2D when SettingsManager.Current.LockKeysInsertEnabled => "Insert",
                        _ => null
                    };

                    if (lockResourceKey != null)
                    {
                        int capturedVk = vkCode;
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (_isCleaningUp || FullscreenDetector.IsFullscreenApplicationRunning())
                                return;

                            bool isOn = capturedVk switch
                            {
                                0x14 => Keyboard.IsKeyToggled(Key.CapsLock),
                                0x90 => Keyboard.IsKeyToggled(Key.NumLock),
                                0x91 => Keyboard.IsKeyToggled(Key.Scroll),
                                0x2D => Keyboard.IsKeyToggled(Key.Insert),
                                _ => false
                            };

                            string? keyLabel = lockResourceKey == "Insert"
                                ? "Insert"
                                : TryFindResource(lockResourceKey)?.ToString();

                            if (string.IsNullOrEmpty(keyLabel))
                                return;

                            lockWindow ??= new LockWindow();
                            lockWindow.ShowLockFlyout(keyLabel, isOn);
                        });
                    }
                }
            }
        }
        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    // show the media flyout with debounce
    private bool TryShowMediaFlyoutDebounced()
    {
        long currentTime = Environment.TickCount64;
        // debounce to prevent hangs with rapid key presses
        if ((currentTime - _lastFlyoutTime) < 500) // 500ms debounce time
        {
            return false;
        }
        _lastFlyoutTime = currentTime;
        ShowMediaFlyout();
        return true;
    }

    private void ShowVolumeFlyout()
    {
        if (!SettingsManager.Current.VolumeControlEnabled)
            return;

        volumeMixerWindow?.ViewModel.SyncMasterFromDevice();
        volumeMixerWindow?.ShowFlyout();
    }

    /// <summary>
    /// Shows the media flyout.
    /// </summary>
    /// <param name="withVolume">
    /// Also shows the volume flyout, and hides it again when this call hides the media flyout.
    /// Passed by the manual triggers (tray icon, taskbar widget) so the two stay in sync;
    /// the media and volume key handlers already show both on their own.
    /// </param>
    public async void ShowMediaFlyout(bool toggleMode = false, bool forceShow = false, bool withVolume = false)
    {
        try
        {
            var activeSession = GetActiveMediaSession();
            if (activeSession == null ||
                (!forceShow && !SettingsManager.Current.MediaFlyoutEnabled) ||
                FullscreenDetector.IsFullscreenApplicationRunning())
                return;

            bool showVolumeTogether = withVolume && SettingsManager.Current.VolumeControlEnabled;

            // If in toggle mode and flyout is visible, close it
            if (toggleMode && Visibility == Visibility.Visible && !_isHiding)
            {
                if (showVolumeTogether)
                    volumeMixerWindow?.HideFlyout(); // start both close animations back to back

                CloseAnimation(this);
                _isHiding = true;
                cts.Cancel();
                cts.Dispose();
                cts = new CancellationTokenSource();
                var hideToken = cts.Token;
                await Task.Delay(getDuration(), hideToken);
                if (_isHiding && !hideToken.IsCancellationRequested)
                {
                    Hide();
                    if (_seekBarEnabled)
                        HandlePlayBackState(GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused);
                }
                return;
            }

            UpdateUI(activeSession);
            if (_seekBarEnabled && activeSession.ControlSession != null)
            {
                try
                {
                    HandlePlayBackState(activeSession.ControlSession.GetPlaybackInfo()?.PlaybackStatus);
                }
                catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
                {
                    Logger.Debug(ex, "Failed to read playback state in ShowMediaFlyout");
                }
            }

            if (nextUpWindow != null) // close NextUpWindow if it's open
            {
                nextUpWindow.Close();
                nextUpWindow = null;
            }

            if (_isHiding == true)
            {
                _isHiding = false;
                OpenAnimation(this, reserveNativeVolumeOsdSpace: true);
            }
            cts.Cancel();
            cts.Dispose();
            cts = new CancellationTokenSource();
            var token = cts.Token;
            Visibility = Visibility.Visible;
            WindowHelper.SetTopmost(this);

            if (showVolumeTogether)
                ShowVolumeFlyout(); // the media flyout is already on screen: both appear together

            while (!token.IsCancellationRequested)
            {
                await Task.Delay(100, token); // check if mouse is over every 100ms

                bool mouseOverMedia = WindowHelper.IsMouseOverWindow(this);
                bool mouseOverVolume = SettingsManager.Current.VolumeControlAboveMediaFlyout
                    && SettingsManager.Current.VolumeControlEnabled
                    && volumeMixerWindow != null
                    && volumeMixerWindow.IsVisible
                    && WindowHelper.IsMouseOverWindow(volumeMixerWindow); // sync with VolumeMixerWindow

                if (!mouseOverMedia && !mouseOverVolume && !_isSessionMenuOpen && !SettingsManager.Current.MediaFlyoutAlwaysDisplay)
                {
                    await Task.Delay(Math.Max(0, SettingsManager.Current.Duration), token);

                    mouseOverMedia = WindowHelper.IsMouseOverWindow(this);
                    mouseOverVolume = SettingsManager.Current.VolumeControlAboveMediaFlyout
                        && SettingsManager.Current.VolumeControlEnabled
                        && volumeMixerWindow != null
                        && volumeMixerWindow.IsVisible
                        && WindowHelper.IsMouseOverWindow(volumeMixerWindow);

                    if (!mouseOverMedia && !mouseOverVolume && !_isSessionMenuOpen)
                    {
                        CloseAnimation(this);
                        _isHiding = true;
                        await Task.Delay(getDuration(), token);
                        if (_isHiding == false || token.IsCancellationRequested) return;
                        Hide();
                        if (_seekBarEnabled)
                            HandlePlayBackState(GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused);
                        break;
                    }
                }
            }
        }
        catch (TaskCanceledException)
        {
            // task was canceled, do nothing
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Error in ShowMediaFlyout");
        }
    }

    private void UpdateMediaFlyoutCloseButtonVisibility()
    {
        MediaFlyoutCloseButton.Visibility = SettingsManager.Current.MediaFlyoutAlwaysDisplay && !SettingsManager.Current.CompactLayout ? Visibility.Visible : Visibility.Collapsed;
        ControlClose.Visibility = SettingsManager.Current.MediaFlyoutAlwaysDisplay && SettingsManager.Current.CompactLayout ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateUI(MediaSession? mediaSession)
    {
        if (_layout != SettingsManager.Current.CompactLayout ||
            _shuffleEnabled != SettingsManager.Current.ShuffleEnabled ||
            _repeatEnabled != SettingsManager.Current.RepeatEnabled ||
            _playerInfoEnabled != SettingsManager.Current.PlayerInfoEnabled ||
            _centerTitleArtist != SettingsManager.Current.CenterTitleArtist ||
            _seekBarEnabled != SettingsManager.Current.SeekbarEnabled ||
            _alwaysDisplay != SettingsManager.Current.MediaFlyoutAlwaysDisplay)
            UpdateUILayout();

        if (mediaSession == null)
        {
            Dispatcher.Invoke(() =>
            {
                UpdateMediaFlyoutCloseButtonVisibility();
                this.EnableBackdrop(); // ensures the backdrop is enabled as sometimes it gets disabled

                SongTitle.Text = "No media playing";
                SongArtist.Text = string.Empty;
                SongImage.ImageSource = null;
                SongImagePlaceholder.Visibility = Visibility.Visible;
                SymbolPlayPause.Symbol = Wpf.Ui.Controls.SymbolRegular.Stop16;
                ControlPlayPause.IsEnabled = false;
                ControlPlayPause.Opacity = 0.35;
                ControlBack.IsEnabled = ControlForward.IsEnabled = false;
                ControlBack.Opacity = ControlForward.Opacity = 0.35;
                SongInfoStackPanel.ToolTip = string.Empty;
            });
            return;
        }

        // sometimes mediaSession.ControlSession can be null
        var controlSession = mediaSession.ControlSession;
        if (controlSession == null)
            return;

        Dispatcher.Invoke(() =>
        {
            UpdateMediaFlyoutCloseButtonVisibility();
            this.EnableBackdrop(); // ensures the backdrop is enabled as sometimes it gets disabled

            try
            {
                var mediaProperties = controlSession.GetPlaybackInfo();
                bool zcympCtl = ZcympBridgeService.IsZcympSession(mediaSession.Id) && ZcympBridgeService.Instance.Repeat.HasValue;
                bool ytmActive = (SettingsManager.Current.YtmBridgeEnabled && IsYtmSession(mediaSession)) || zcympCtl;
                int? extRepeat = zcympCtl ? ZcympBridgeService.Instance.Repeat : _ytmRepeatState;
                if (mediaProperties != null)
                {
                    if (mediaProperties.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    {
                        SymbolPlayPause.Symbol = Wpf.Ui.Controls.SymbolRegular.Pause16;
                    }
                    else
                    {
                        SymbolPlayPause.Symbol = Wpf.Ui.Controls.SymbolRegular.Play16;
                    }

                    // pulse on play/pause flips
                    if (_lastFlyoutPauseState.HasValue && _lastFlyoutPauseState.Value !=
                        (mediaProperties.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing))
                    {
                        var scale = ControlPlayPause.RenderTransform as ScaleTransform ?? new ScaleTransform(1, 1);
                        ControlPlayPause.RenderTransform = scale;
                        ControlPlayPause.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
                        var pulse = new System.Windows.Media.Animation.DoubleAnimation(0.85, 1,
                            TimeSpan.FromMilliseconds(180))
                        {
                            EasingFunction = new System.Windows.Media.Animation.CubicEase
                            { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
                        };
                        scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, pulse);
                        scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, pulse);
                    }
                    _lastFlyoutPauseState =
                        mediaProperties.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                    ControlPlayPause.IsEnabled = mediaProperties.Controls.IsPlayEnabled || mediaProperties.Controls.IsPauseEnabled;
                    ControlPlayPause.Opacity = ControlPlayPause.IsEnabled ? 1 : 0.35;

                    ControlBack.IsEnabled = mediaProperties.Controls.IsPreviousEnabled;
                    ControlBack.Opacity = ControlBack.IsEnabled ? 1 : 0.35;

                    ControlForward.IsEnabled = mediaProperties.Controls.IsNextEnabled;
                    ControlForward.Opacity = ControlForward.IsEnabled ? 1 : 0.35;

                    if ((SettingsManager.Current.RepeatEnabled || ytmActive) && !SettingsManager.Current.CompactLayout)
                    {
                        ControlRepeat.Visibility = Visibility.Visible;
                        ControlRepeat.IsEnabled = mediaProperties.Controls.IsRepeatEnabled || ytmActive;
                        ControlRepeat.Opacity = ControlRepeat.IsEnabled ? 1 : 0.35;
                        if (ytmActive && extRepeat.HasValue)
                        {
                            // YT Music doesn't report repeat over SMTC — show the bridge state
                            (SymbolRepeat.Symbol, SymbolRepeat.Opacity) = extRepeat.Value switch
                            {
                                1 => (Wpf.Ui.Controls.SymbolRegular.ArrowRepeatAll24, 1.0),
                                2 => (Wpf.Ui.Controls.SymbolRegular.ArrowRepeat124, 1.0),
                                _ => (Wpf.Ui.Controls.SymbolRegular.ArrowRepeatAllOff24, 0.5),
                            };
                        }
                        else if (mediaProperties.AutoRepeatMode == global::Windows.Media.MediaPlaybackAutoRepeatMode.List)
                        {
                            SymbolRepeat.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowRepeatAll24;
                            SymbolRepeat.Opacity = 1;
                        }
                        else if (mediaProperties.AutoRepeatMode == global::Windows.Media.MediaPlaybackAutoRepeatMode.Track)
                        {
                            SymbolRepeat.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowRepeat124;
                            SymbolRepeat.Opacity = 1;
                        }
                        else if (mediaProperties.AutoRepeatMode == global::Windows.Media.MediaPlaybackAutoRepeatMode.None)
                        {
                            SymbolRepeat.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowRepeatAllOff24;
                            SymbolRepeat.Opacity = 0.5;
                        }
                    }
                    else ControlRepeat.Visibility = Visibility.Collapsed;

                    if ((SettingsManager.Current.ShuffleEnabled || ytmActive) && !SettingsManager.Current.CompactLayout)
                    {
                        ControlShuffle.Visibility = Visibility.Visible;
                        ControlShuffle.IsEnabled = mediaProperties.Controls.IsShuffleEnabled || ytmActive;
                        ControlShuffle.Opacity = ControlShuffle.IsEnabled ? 1 : 0.35;
                        if (ytmActive && !zcympCtl && _ytmShuffleState.HasValue)
                        {
                            // YT Music doesn't report shuffle over SMTC — show the bridge state
                            SymbolShuffle.Symbol = _ytmShuffleState.Value
                                ? Wpf.Ui.Controls.SymbolRegular.ArrowShuffle24
                                : Wpf.Ui.Controls.SymbolRegular.ArrowShuffleOff24;
                            SymbolShuffle.Opacity = _ytmShuffleState.Value ? 1.0 : 0.5;
                        }
                        else if (mediaProperties.IsShuffleActive == true)
                        {
                            SymbolShuffle.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowShuffle24;
                            SymbolShuffle.Opacity = 1;
                        }
                        else
                        {
                            SymbolShuffle.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowShuffleOff24;
                            SymbolShuffle.Opacity = 0.5;
                        }
                    }
                    else ControlShuffle.Visibility = Visibility.Collapsed;

                    if (SettingsManager.Current.PlayerInfoEnabled && !SettingsManager.Current.CompactLayout)
                    {
                        MediaIdButton.Visibility = Visibility.Visible;
                        (string title, ImageSource? Icon) = MediaPlayerData.GetAndCacheMediaPlayerData(mediaSession.Id);
                        MediaId.Text = title;
                        if (Icon != null)
                        {
                            MediaIdIcon.Source = Icon;
                            MediaIdIcon.Visibility = Visibility.Visible;
                        }
                        else
                        {
                            MediaIdIcon.Visibility = Visibility.Collapsed;
                        }
                    }
                    else MediaIdButton.Visibility = Visibility.Collapsed;

                    // background blurred image visibility setting
                    BackgroundImageStyle1.Visibility = SettingsManager.Current.MediaFlyoutBackgroundBlur == 1 ? Visibility.Visible : Visibility.Collapsed;
                    BackgroundImageStyle2.Visibility = SettingsManager.Current.MediaFlyoutBackgroundBlur == 2 ? Visibility.Visible : Visibility.Collapsed;
                    BackgroundImageStyle3.Visibility = SettingsManager.Current.MediaFlyoutBackgroundBlur == 3 ? Visibility.Visible : Visibility.Collapsed;

                    // acrylic effect setting
                    if (SettingsManager.Current.MediaFlyoutAcrylicWindowEnabled != _acrylicEnabled
                    || SettingsManager.Current.AppTheme != _themeOption) // if theme changes, reapply acrylic for updated background color
                    {
                        _acrylicEnabled = SettingsManager.Current.MediaFlyoutAcrylicWindowEnabled;
                        _themeOption = SettingsManager.Current.AppTheme;
                        ToggleBlur(); // called enabled but it actually toggles based on the setting
                    }
                }

                var songInfo = TryGetMediaProperties(controlSession);
                if (songInfo == null)
                {
                    if (BitmapHelper.SavedDominantColors.Count > 0)
                        ControlPlayPause.Background = BitmapHelper.SavedDominantColors.First();
                    return;
                }

                SongTitle.Text = songInfo.Title;
                SongArtist.Text = songInfo.Artist;
                var image = BitmapHelper.GetThumbnail(songInfo.Thumbnail ?? ZcympBridgeService.Instance.FallbackThumbnail(songInfo.Title));
                SongImage.ImageSource = image;

                // extract dominant colors after loading the current thumbnail, then color play/pause button
                var dominantColors = BitmapHelper.GetDominantColors(1);
                if (dominantColors.Count > 0)
                {
                    ControlPlayPause.Background = dominantColors.First();
                }

                // set tooltip
                SongInfoStackPanel.ToolTip = string.Empty;
                SongInfoStackPanel.ToolTip += !String.IsNullOrEmpty(songInfo.Title) ? songInfo.Title : string.Empty;
                SongInfoStackPanel.ToolTip += !String.IsNullOrEmpty(songInfo.Artist) ? "\n\n" + songInfo.Artist : string.Empty;

                // background blurred image
                if (SettingsManager.Current.MediaFlyoutBackgroundBlur != 0)
                {
                    // make image 1:1 aspect ratio so gradient masks work for non-square images
                    var croppedImage = BitmapHelper.CropToSquare(image);

                    switch (SettingsManager.Current.MediaFlyoutBackgroundBlur)
                    {
                        case 1:
                            BackgroundImageStyle1.Source = croppedImage;
                            break;
                        case 2:
                            BackgroundImageStyle2.Source = croppedImage;
                            break;
                        case 3:
                            BackgroundImageStyle3.Source = croppedImage;
                            break;
                    }
                }

                SongImagePlaceholder.Visibility = SongImage.ImageSource == null ? Visibility.Visible : Visibility.Collapsed;

                if (_seekBarEnabled)
                {
                    var timeline = controlSession.GetTimelineProperties();
                    if (timeline != null)
                    {
                        // State tracking
                        bool mediaSessionSupportsSeekbar = timeline.MaxSeekTime.TotalSeconds >= 1.0; // Heuristics

                        if (_mediaSessionSupportsSeekbar != mediaSessionSupportsSeekbar)
                        {
                            _mediaSessionSupportsSeekbar = mediaSessionSupportsSeekbar;
                            UpdateUILayout();
                            // Resize/reposition in place without re-entering ShowMediaFlyout
                            if (IsVisible && !_isHiding)
                            {
                                OpenAnimation(this, reserveNativeVolumeOsdSpace: true);
                                WindowHelper.SetTopmost(this);
                            }
                        }

                        if (mediaSessionSupportsSeekbar)
                        {
                            Seekbar.Maximum = timeline.MaxSeekTime.TotalSeconds;
                            SeekbarMaxDuration.Text = timeline.MaxSeekTime.ToString(timeline.MaxSeekTime.Hours > 0 ? @"hh\:mm\:ss" : @"mm\:ss");
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
            {
                Logger.Debug(ex, "Failed to update flyout UI from media session");
            }
        });
    }

    private void UpdateUILayout() // update the layout based on the settings
    {
        Dispatcher.Invoke(() =>
        {
            int extraWidth = SettingsManager.Current.RepeatEnabled ? 36 : 0;
            extraWidth += SettingsManager.Current.ShuffleEnabled ? 36 : 0;
            extraWidth += SettingsManager.Current.PlayerInfoEnabled ? 90 : 0;
            // keep minimum width at 72 even if all extra features are disabled to prevent the widget from being too small
            extraWidth = Math.Max(extraWidth, 72);

            int extraHeight = SettingsManager.Current.SeekbarEnabled && _mediaSessionSupportsSeekbar ? 36 : 0;

            if (SettingsManager.Current.CompactLayout) // compact layout
            {
                Height = 60 + extraHeight;
                Width = 400;
                BodyStackPanel.Orientation = Orientation.Horizontal;
                BodyStackPanel.Width = 300;
                ControlsStackPanelContainer.Margin = new Thickness(2, 0, 0, 0);
                ControlsStackPanelContainer.Width = 104;
                ControlsStackPanelContainer.HorizontalAlignment = HorizontalAlignment.Left;
                ControlsStackPanel.HorizontalAlignment = HorizontalAlignment.Left;
                MediaIdButton.Visibility = Visibility.Collapsed;
                SongImageBorder.Margin = new Thickness(0);
                SongImageBorder.Height = 36;
                SongInfoStackPanel.Margin = new Thickness(8, 0, 0, 0);
                SongInfoStackPanel.Width = 182;
                if (SettingsManager.Current.MediaFlyoutAlwaysDisplay)
                {
                    SongInfoStackPanel.Width -= 36;
                    ControlsStackPanelContainer.Width += 44;
                }
            }
            else // normal layout
            {
                bool centerControlsWithSongInfo = SettingsManager.Current.CenterTitleArtist && !SettingsManager.Current.PlayerInfoEnabled;
                Height = 112 + extraHeight;
                Width = 310 - 72 + extraWidth;
                BodyStackPanel.Orientation = Orientation.Vertical;
                BodyStackPanel.Width = 194 - 72 + extraWidth;
                ControlsStackPanelContainer.Margin = new Thickness(8, 8, 0, 0);
                ControlsStackPanelContainer.Width = double.NaN;
                ControlsStackPanelContainer.HorizontalAlignment = HorizontalAlignment.Stretch;
                ControlsStackPanel.HorizontalAlignment = centerControlsWithSongInfo ? HorizontalAlignment.Center : HorizontalAlignment.Left;
                MediaIdButton.Visibility = Visibility.Visible;
                SongImageBorder.Margin = new Thickness(6);
                SongImageBorder.Height = 82;
                SongInfoStackPanel.Margin = new Thickness(8, 0, 0, 0);
                SongInfoStackPanel.Width = 182 - 72 + extraWidth;
            }

            var alignment = SettingsManager.Current.CenterTitleArtist ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            SongTitle.HorizontalAlignment = alignment;
            SongArtist.HorizontalAlignment = alignment;

            SeekbarWrapper.Visibility = SettingsManager.Current.SeekbarEnabled ? Visibility.Visible : Visibility.Collapsed;
        });

        _layout = SettingsManager.Current.CompactLayout;
        _repeatEnabled = SettingsManager.Current.RepeatEnabled;
        _shuffleEnabled = SettingsManager.Current.ShuffleEnabled;
        _playerInfoEnabled = SettingsManager.Current.PlayerInfoEnabled;
        _centerTitleArtist = SettingsManager.Current.CenterTitleArtist;
        _seekBarEnabled = SettingsManager.Current.SeekbarEnabled;
        _alwaysDisplay = SettingsManager.Current.MediaFlyoutAlwaysDisplay;
    }

    private static bool IsClickInsideToggleButton(DependencyObject? source, DependencyObject stopAt)
    {
        while (source != null && source != stopAt)
        {
            if (source is ToggleButton)
                return true;

            source = source is Visual || source is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private async void MediaIdButton_Click(object sender, RoutedEventArgs e)
    {
        if (!SettingsManager.Current.PlayerInfoEnabled || SettingsManager.Current.CompactLayout) return;
        e.Handled = true;

        if (IsClickInsideToggleButton(e.OriginalSource as DependencyObject, MediaIdButton))
        {
            ShowSessionSwitcherMenu();
            return;
        }

        try
        {
            await TryOpenMediaPlayerAsync();
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Failed to open media player from MediaIdButton");
        }
    }

    private async void Back_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await TrySkipPreviousAsync();
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Back_Click failed");
        }
    }

    private async void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await TryTogglePlayPauseAsync();
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "PlayPause_Click failed");
        }
    }

    private async void Forward_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await TrySkipNextAsync();
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "Forward_Click failed");
        }
    }

    private async void Repeat_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var activeSession = GetActiveMediaSession();
            if (activeSession?.ControlSession == null) return;

            // YTM's repeat state isn't reflected over SMTC — route through the API bridge
            if ((SettingsManager.Current.YtmBridgeEnabled && IsYtmSession(activeSession)) || ZcympBridgeService.IsZcympSession(activeSession.Id))
            {
                await TryCycleRepeatAsync();
                return;
            }

            var playbackInfo = activeSession.ControlSession.GetPlaybackInfo();
            if (playbackInfo == null) return;

            if (playbackInfo.AutoRepeatMode == global::Windows.Media.MediaPlaybackAutoRepeatMode.None)
            {
                SymbolRepeat.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowRepeatAll24;
                await activeSession.ControlSession.TryChangeAutoRepeatModeAsync(global::Windows.Media.MediaPlaybackAutoRepeatMode.List);
            }
            else if (playbackInfo.AutoRepeatMode == global::Windows.Media.MediaPlaybackAutoRepeatMode.List)
            {
                SymbolRepeat.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowRepeat124;
                await activeSession.ControlSession.TryChangeAutoRepeatModeAsync(global::Windows.Media.MediaPlaybackAutoRepeatMode.Track);
            }
            else if (playbackInfo.AutoRepeatMode == global::Windows.Media.MediaPlaybackAutoRepeatMode.Track)
            {
                SymbolRepeat.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowRepeatAllOff24;
                await activeSession.ControlSession.TryChangeAutoRepeatModeAsync(global::Windows.Media.MediaPlaybackAutoRepeatMode.None);
            }
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Repeat_Click failed");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Unexpected error in Repeat_Click");
        }
    }

    private async void Shuffle_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var activeSession = GetActiveMediaSession();
            if (activeSession?.ControlSession == null) return;

            // YTM's shuffle state isn't reflected over SMTC — skip optimistic icon swap
            if ((SettingsManager.Current.YtmBridgeEnabled && IsYtmSession(activeSession)) || ZcympBridgeService.IsZcympSession(activeSession.Id))
            {
                await TryToggleShuffleAsync();
                return;
            }

            var playbackInfo = activeSession.ControlSession.GetPlaybackInfo();
            if (playbackInfo == null) return;

            if (playbackInfo.IsShuffleActive == true)
            {
                SymbolShuffle.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowShuffleOff24;
                await activeSession.ControlSession.TryChangeShuffleActiveAsync(false);
            }
            else
            {
                SymbolShuffle.Symbol = Wpf.Ui.Controls.SymbolRegular.ArrowShuffle24;
                await activeSession.ControlSession.TryChangeShuffleActiveAsync(true);
            }
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Shuffle_Click failed");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Unexpected error in Shuffle_Click");
        }
    }

    private void Seekbar_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isDragging) return;
        if (sender is not Slider slider) return;

        double thumbWidth = slider.Template.FindName("Thumb", slider) is Thumb thumb ? thumb.ActualWidth : 0;
        double trackWidth = slider.ActualWidth - thumbWidth;
        if (trackWidth <= 0) return;

        _isDragging = true;
        slider.CaptureMouse();

        System.Windows.Point clickPosition = e.GetPosition(slider);
        double ratio = (clickPosition.X - thumbWidth / 2) / trackWidth;
        ratio = Math.Max(0, Math.Min(1, ratio));
        double targetSeconds = ratio * slider.Maximum;
        // Bug: if the position is 0, then it will cause the position to not change when changing playback position
        if (targetSeconds == 0) targetSeconds = 1;
        Seekbar.Value = TimeSpan.FromSeconds(targetSeconds).TotalSeconds;
    }

    private async void Seekbar_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        try
        {
            if (sender is Slider slider && slider.IsMouseCaptured)
                slider.ReleaseMouseCapture();

            if (GetActiveMediaSession() is { } session && session.ControlSession != null)
            {
                var seekPosition = TimeSpan.FromSeconds(Seekbar.Value);
                if (seekPosition == TimeSpan.Zero) seekPosition = TimeSpan.FromSeconds(1);
                await session.ControlSession.TryChangePlaybackPositionAsync(seekPosition.Ticks);
            }
        }
        catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Debug(ex, "Seekbar seek failed");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Unexpected error in Seekbar_OnPreviewMouseLeftButtonUp");
        }
        finally
        {
            _isDragging = false;
        }
    }

    private void Seekbar_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isDragging) return;
        var timespan = TimeSpan.FromSeconds(e.NewValue);
        SeekbarCurrentDuration.Text = timespan.ToString(timespan.Hours > 0 ? @"hh\:mm\:ss" : @"mm\:ss");
    }

    private System.Windows.Threading.DispatcherTimer? _widgetTimeTimer;
    private bool? _lastFlyoutPauseState; // for the flyout play/pause pulse animation

    private void SeekbarUpdateUi(object? sender)
    {
        if (_isCleaningUp || Dispatcher.HasShutdownStarted) return;
        if (DateTime.Now.Subtract(_lastSelfUpdateTimestamp).TotalSeconds < 1) return;

        Dispatcher.BeginInvoke(() =>
        {
            if (_isCleaningUp || Dispatcher.HasShutdownStarted) return;

            bool isVisible = Visibility == Visibility.Visible;

            // keep the taskbar widget time ticking even when the flyout is hidden
            bool anyWidgetTimeEnabled = SettingsManager.Current.MonitorProfiles?.Any(m => m.TaskbarWidgetEnabled && m.TaskbarWidgetTimeEnabled) == true;
            if (anyWidgetTimeEnabled && !isVisible)
                UpdateTaskbarWidgetExtras();

            if (!_seekBarEnabled || !isVisible || _isDragging) return;
            if (GetActiveMediaSession() is not { } session || session.ControlSession == null) return;

            try
            {
                var timeline = session.ControlSession.GetTimelineProperties();
                if (timeline == null) return;

                var pos = timeline.Position + (DateTime.Now - timeline.LastUpdatedTime.DateTime);
                if (pos > timeline.EndTime)
                {
                    HandlePlayBackState(GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
                    return;
                }

                UpdateSeekbarCurrentDuration(pos);
            }
            catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
            {
                Logger.Debug(ex, "Failed to update seekbar from timeline");
            }
        });
    }

    private void UpdateSeekbarCurrentDuration(TimeSpan pos)
    {
        if (_isCleaningUp || Dispatcher.HasShutdownStarted) return;

        if (Dispatcher.CheckAccess())
        {
            Seekbar.Value = pos.TotalSeconds;
            SeekbarCurrentDuration.Text = pos.ToString(pos.Hours > 0 ? @"hh\:mm\:ss" : @"mm\:ss");
        }
        else
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_isCleaningUp) return;
                Seekbar.Value = pos.TotalSeconds;
                SeekbarCurrentDuration.Text = pos.ToString(pos.Hours > 0 ? @"hh\:mm\:ss" : @"mm\:ss");
            });
        }
    }

    private void HandlePlayBackState(GlobalSystemMediaTransportControlsSessionPlaybackStatus? status)
    {
        if (status == null) return;
        if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
        {
            if (_isActive) return;
            _isActive = true;
            _positionTimer.Change(0, _seekbarUpdateInterval);
        }
        else
        {
            if (!_isActive) return;
            _isActive = false;
            _positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void CleanupResources()
    {
        if (_isCleaningUp)
            return;
        _isCleaningUp = true;

        // try saving settings before exiting if window is still open
        // disabled because it caused too many issues (race conditions, shutdown exceptions), could look into another time
        //try
        //{
        //    SettingsManager.SaveSettings();
        //    Logger.Info("Settings saved successfully on cleanup");
        //}
        //catch (Exception ex)
        //{
        //    Logger.Error(ex, "Error while saving settings on cleanup");
        //}

        // should be handled automatically on app exit but just in case
        try
        {
            _displayRefreshTimer.Stop();
            _displayRefreshTimer.Tick -= DisplayRefreshTimer_Tick;

            // unsubscribe from events
            mediaManager.OnAnyMediaPropertyChanged -= MediaManager_OnAnyMediaPropertyChanged;
            mediaManager.OnAnyPlaybackStateChanged -= CurrentSession_OnPlaybackStateChanged;
            mediaManager.OnAnyTimelinePropertyChanged -= MediaManager_OnAnyTimelinePropertyChanged;
            mediaManager.OnAnySessionClosed -= MediaManager_OnAnySessionClosed;

            DisposeHeadsetControls();

            // dispose managed resources
            Classes.Services.Phone.PhoneReceiverService.Instance.Dispose();
            _widgetTimeTimer?.Stop();
            _positionTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _positionTimer?.Dispose();
            cts?.Cancel();
            cts?.Dispose();

            TaskbarVisualizerControl.DisposeVisualizer();

            // unhook hooks
            if (_hookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }

            DeregisterShellHookWindow(new WindowInteropHelper(this).Handle);

            // clean up other resources
            if (lockWindow?.IsLoaded == true)
                lockWindow.Close();

            if (nextUpWindow?.IsLoaded == true)
                nextUpWindow.Close();

            List<TaskbarWindow> windowsToClose;
            lock (_taskbarWindowsLock)
            {
                windowsToClose = [.. taskbarWindows];
                taskbarWindows.Clear();
            }
            foreach (var tw in windowsToClose)
            {
                if (tw.IsLoaded)
                    tw.Close();
            }

            if (volumeMixerWindow?.IsLoaded == true)
                volumeMixerWindow.Close();

            // restore native volume OSD
            VolumeMixerWindow.ShowVolumeOsd();

            // dispose mutex
            singleton?.Dispose();

            // flush and close NLog
            NLog.LogManager.Shutdown();
        }
        catch (ObjectDisposedException)
        {
            // harmless shutdown exceptions
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        try
        {
            CleanupResources();
        }
        finally
        {
            base.OnClosed(e);
        }
    }

    private void MicaWindow_MouseEnter(object sender, MouseEventArgs e) // keep the flyout open when mouse is over
    {
        ShowMediaFlyout();
    }

    private void NotifyIconQuit_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CleanupResources();
        }
        finally
        {
            Application.Current.Shutdown();
        }
    }

    private async Task<bool> WaitForExplorerReadyAsync(int timeoutMs = 60000)
    {
        var sw = Stopwatch.StartNew();

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
            if (taskbar != IntPtr.Zero &&
                GetWindowRect(taskbar, out NativeMethods.RECT rect) &&
                rect.Right > rect.Left &&
                rect.Bottom > rect.Top)
            {
                return true; // taskbar exists and has geometry
            }

            await Task.Delay(200);
        }

        return false;
    }

    private void ScheduleDisplayEnvironmentRefresh(string reason)
    {
        if (_isCleaningUp)
            return;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ScheduleDisplayEnvironmentRefresh(reason));
            return;
        }

        _pendingDisplayRefreshReason = reason;
        _displayRefreshTimer.Stop();
        _displayRefreshTimer.Start();
        Logger.Debug($"Scheduled display environment refresh: {reason}");
    }

    private void DisplayRefreshTimer_Tick(object? sender, EventArgs e)
    {
        _displayRefreshTimer.Stop();

        if (_displayRefreshInProgress || _isCleaningUp)
            return;

        _displayRefreshInProgress = true;
        try
        {
            RefreshDisplayEnvironment(_pendingDisplayRefreshReason);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to refresh windows after a display environment change");
        }
        finally
        {
            _displayRefreshInProgress = false;
        }
    }

    private void RefreshDisplayEnvironment(string reason)
    {
        var monitors = MonitorUtil.GetMonitors();
        if (monitors.Count == 0)
        {
            Logger.Warn($"Display environment refresh skipped because no monitors were found ({reason})");
            return;
        }

        Logger.Info($"Refreshing window DPI and placement after display change ({reason}); monitors={monitors.Count}");

        // Stop placement animations that were calculated for the previous work area.
        cts.Cancel();
        _isHiding = true;
        Hide();

        // Move the reusable main flyout to its current target monitor while hidden. This
        // makes WPF process the per-monitor DPI transition before the next animation.
        var targetMonitor = getSelectedMonitor();
        WindowHelper.SetPosition(this, targetMonitor.workArea.Left, targetMonitor.workArea.Top);
        InvalidateMeasure();
        InvalidateArrange();
        InvalidateVisual();
        UpdateLayout();
        SyncMainFlyoutSizeToCurrentDpi(new WindowInteropHelper(this).Handle);

        // These windows retain an HWND for their lifetime. Recreate them so they cannot
        // keep DPI, work-area, taskbar-parent, or UI Automation state from the old topology.
        if (lockWindow != null)
        {
            lockWindow.Close();
            lockWindow = null;
        }

        if (nextUpWindow != null)
        {
            nextUpWindow.Close();
            nextUpWindow = null;
        }

        if (volumeMixerWindow != null)
        {
            volumeMixerWindow.Close();
            volumeMixerWindow = new VolumeMixerWindow();
        }

        RecreateTaskbarWindow();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        // detect key presses from both keyboard hook and shell hook to show flyouts
        if (msg == WM_SHELLHOOK && wParam == HSHELL_APPCOMMAND)
        {
            int highWord = (int)(lParam >> 16);
            int cmd = highWord & 0x0FFF;
            int device = highWord & 0xF000;

            bool isMediaCommand = cmd switch
            {
                APPCOMMAND_MEDIA_PLAY_PAUSE => true,
                APPCOMMAND_MEDIA_NEXTTRACK => true,
                APPCOMMAND_MEDIA_PREVIOUSTRACK => true,
                APPCOMMAND_MEDIA_STOP => true,
                _ => false
            };

            bool isVolumeCommand = cmd switch
            {
                APPCOMMAND_VOLUME_MUTE => true,
                APPCOMMAND_VOLUME_DOWN => true,
                APPCOMMAND_VOLUME_UP => true,
                _ => false
            };

            if (!isMediaCommand && !isVolumeCommand)
                return 0;

            bool isKeyCommand = device == FAPPCOMMAND_KEY;
            bool isHeadsetCommand = device == FAPPCOMMAND_OEM;

            if (!isKeyCommand && !isHeadsetCommand)
                return 0;

            bool result = false;
            if (isMediaCommand || (!SettingsManager.Current.MediaFlyoutVolumeKeysExcluded && isVolumeCommand))
                result = TryShowMediaFlyoutDebounced();

            if (isVolumeCommand)
                ShowVolumeFlyout();

            if (!result && !isVolumeCommand)
            {
                return 0;
            }

            handled = true;
        }
        else if (msg == WM_TASKBARCREATED)
        {
            Logger.Warn("Explorer restart detected (TaskbarCreated)");

            ExplorerRestarting = true;

            // Defer recovery, do NOT touch tray/taskbar immediately
            Dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    // Wait for Explorer to actually stabilize
                    if (await WaitForExplorerReadyAsync())
                    {
                        ExplorerRestarting = false;
                        Logger.Info("Explorer stabilized, resuming taskbar integration");

                        // Now it is safe to recreate tray icon
                        RecreateTrayIconSafely();
                    }
                    else
                    {
                        Logger.Warn("Explorer did not stabilize within timeout; keeping integration disabled");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "Explorer recovery failed");
                }
            }, DispatcherPriority.Background);

            handled = true;
            return 0;
        }
        else if (msg == WM_DISPLAYCHANGE)
        {
            ScheduleDisplayEnvironmentRefresh("WM_DISPLAYCHANGE");
            return 0;
        }
        else if (msg == WM_DPICHANGED)
        {
            // Leave the message unhandled so WPF can update its internal DPI state,
            // then size the native HWND from the logical WPF dimensions exactly once.
            Dispatcher.BeginInvoke(() =>
            {
                InvalidateMeasure();
                InvalidateArrange();
                InvalidateVisual();
                UpdateLayout();
                SyncMainFlyoutSizeToCurrentDpi(hwnd);
            }, DispatcherPriority.Loaded);
            return 0;
        }
        else if (msg == WM_SETTINGCHANGE) // system settings changed
        {
            if (wParam.ToInt64() == SPI_SETWORKAREA)
            {
                ScheduleDisplayEnvironmentRefresh("WM_SETTINGCHANGE/SPI_SETWORKAREA");
                return 0;
            }

            string? changedSetting = lParam == IntPtr.Zero ? null : Marshal.PtrToStringUni(lParam);
            if (changedSetting == "SystemDockMode")
            {
                ScheduleDisplayEnvironmentRefresh($"WM_SETTINGCHANGE/{changedSetting}");
                return 0;
            }

            // check if the changed setting is related to theme or accent color
            if (changedSetting != "ImmersiveColorSet" && changedSetting != "WindowsThemeElement")
                return 0;

            Logger.Info($"System setting changed: {changedSetting}, from {msg}");

            try
            {
                // update theme for taskbar widget since it's independent from the main app theme
                ThemeManager.UpdateTaskbarWidget();
                // update Acrylic windows background colors
                WindowBlurHelper.AdjustBlurOpacityForAllWindows(SettingsManager.Current.AcrylicBlurOpacity);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to apply theme changes to taskbar widgets or Acrylic windows");
            }
            return 0;
        }

        return 0;
    }

    private void SyncMainFlyoutSizeToCurrentDpi(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;

        uint dpi = GetDpiForWindow(hwnd);
        if (dpi == 0)
            return;

        double dpiScale = dpi / 96.0;
        int pixelWidth = (int)Math.Ceiling(Width * dpiScale);
        int pixelHeight = (int)Math.Ceiling(Height * dpiScale);

        if (!SetWindowPos(
            hwnd,
            0,
            0,
            0,
            pixelWidth,
            pixelHeight,
            SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE))
        {
            Logger.Warn($"Failed to resize MainWindow for DPI; HWND=0x{hwnd.ToInt64():X}, DPI={dpi}, Size={pixelWidth}x{pixelHeight}, Win32Error={Marshal.GetLastWin32Error()}");
        }
    }

    private void RecreateTrayIconSafely()
    {
        try
        {
            nIcon.Visibility = Visibility.Collapsed;

            if (!SettingsManager.Current.NIconHide)
            {
                nIcon.Visibility = Visibility.Visible;
                nIcon.Register();
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to recreate tray icon safely");
        }
    }

    private async void MicaWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Hide();
        UpdateUILayout();
        ThemeManager.ApplySavedTheme();

        // add tray icon hook when taskbar resets
        try
        {
            HwndSource? source = PresentationSource.FromVisual(this) as HwndSource;
            if (source != null)
            {
                source.AddHook(WndProc);
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to initialize tray icon");
        }

        try
        {
            await LicenseManager.Instance.InitializeAsync();

            // Sync license status from LicenseManager to SettingsManager
            SettingsManager.Current.IsPremiumUnlocked = LicenseManager.Instance.IsPremiumUnlocked;
            SettingsManager.Current.IsStoreVersion = LicenseManager.Instance.IsStoreVersion;
            SettingsManager.SaveSettings();

            Logger.Info($"License synced on startup - Store: {SettingsManager.Current.IsStoreVersion}, Premium: {SettingsManager.Current.IsPremiumUnlocked}");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to initialize license");
        }

        BitmapHelper.GetDominantColors(1);
        volumeMixerWindow = new VolumeMixerWindow();
        CreateTaskbarWindows();
        UpdateTaskbar();

        // Add the experiments loading here (single startup fetch, after singleton & windows are ready)
        if (string.IsNullOrEmpty(_previousVersion))
        {
            await ExperimentsService.GetExperimentsAsync();
            OnboardingExperiment(_previousVersion);
        }
        else
        {
            _ = ExperimentsService.GetExperimentsAsync();
        }
    }

    private void CreateTaskbarWindows()
    {
        var monitors = MonitorUtil.GetMonitors();
        int count = Math.Max(1, monitors.Count);
        var created = new List<TaskbarWindow>(count);
        for (int i = 0; i < count; i++)
        {
            created.Add(new TaskbarWindow(i));
        }

        lock (_taskbarWindowsLock)
        {
            taskbarWindows.AddRange(created);
        }
    }

    public void RecreateTaskbarWindow()
    {
        try
        {
            Logger.Info("Recreating Taskbar Widget windows");

            List<TaskbarWindow> oldWindows;
            lock (_taskbarWindowsLock)
            {
                oldWindows = [.. taskbarWindows];
                taskbarWindows.Clear();
            }

            foreach (var tw in oldWindows)
            {
                try
                {
                    tw.Close();
                }
                catch { }
            }

            CreateTaskbarWindows();
            UpdateTaskbar();

            Logger.Info("Taskbar Widget windows recreated successfully");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to recreate Taskbar Widget windows");
        }
    }

    private void nIcon_LeftClick(Wpf.Ui.Tray.Controls.NotifyIcon sender, RoutedEventArgs e) // change the behavior of the tray icon
    {
        if (SettingsManager.Current.NIconLeftClick == 0)
        {
            openSettings(sender, e);
            //Wpf.Ui.Appearance.ApplicationThemeManager.Apply(ApplicationTheme.Light, WindowBackdropType.Mica); // to change the theme
            //ThemeService themeService = new ThemeService();
            //themeService.ChangeTheme(MicaWPF.Core.Enums.WindowsTheme.Light);
        }
        else if (SettingsManager.Current.NIconLeftClick == 1) ShowMediaFlyout(withVolume: true);
    }

    private Task PauseOtherSessions(MediaSession currentMediaSession)
    {
        return Task.WhenAll(
            mediaManager.CurrentMediaSessions.Values.Select(async session =>
            {
                if (session.Id != currentMediaSession.Id && session.ControlSession != null)
                {
                    try
                    {
                        if (session.ControlSession.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        {
                            await session.ControlSession.TryPauseAsync();
                        }
                    }
                    catch (Exception ex) when (ex is COMException or ObjectDisposedException or InvalidOperationException)
                    {
                        Logger.Debug(ex, "Failed to pause other session {0}", session.Id);
                    }
                }
            })
        );
    }
    internal void ToggleBlur()
    {
        if (SettingsManager.Current.MediaFlyoutAcrylicWindowEnabled)
        {
            WindowBlurHelper.EnableBlur(this);
        }
        else
        {
            WindowBlurHelper.DisableBlur(this);
        }
    }

    private void MediaFlyoutCloseButton_Click(object sender, RoutedEventArgs e)
    {
        // Use the updated ShowMediaFlyout method with toggle mode to close the flyout
        ShowMediaFlyout(toggleMode: true, withVolume: true);
    }
}