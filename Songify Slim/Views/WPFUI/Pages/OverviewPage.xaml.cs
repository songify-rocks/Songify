using System.Collections.Generic;
using System.Diagnostics;
using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Songify_Slim.Models;
using Songify_Slim.Models.Spotify;
using Songify_Slim.Util.Configuration;
using Songify_Slim.Util.General;
using Songify_Slim.Util.Spotify;
using Songify_Slim.Util.Songify;
using Songify_Slim.Util.UI;
using Songify_Slim.Views.WPFUI;
using Wpf.Ui.Controls;
using static Songify_Slim.Util.General.Enums;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Songify_Slim.Views.WPFUI.Pages;

public partial class OverviewPage
{
    internal ComboBox PlayerCombo => CbxPlayer;
    internal FrameworkElement WidgetCard => CardWidget;

    internal static OverviewPage Instance { get; private set; }

    private static string _pendingCanvasPath;

    private DispatcherTimer _updateTimer;
    private string _lastCoverUrl;
    private bool _playerDropdownInitialized;
    private string _lastUpNextFingerprint;
    private bool _canvasPlaying;
    private bool _stoppingCanvas;
    private bool _syncingTestMode;

    // Progress interpolation between fetch polls
    private string _progressSongId;

    private int _anchorProgressMs;
    private int _anchorDurationMs;
    private bool _anchorPlaying;
    private DateTime _anchorUtc = DateTime.MinValue;
    private int _lastPolledProgressMs = int.MinValue;
    private bool _lastPolledPlaying;

    private sealed class UpNextItem
    {
        public string Position { get; init; }
        public string Title { get; init; }
        public string Subtitle { get; init; }

        public string Requester { get; init; }
        public string CoverUrl { get; init; }
        public string SpotifyUrl { get; init; }

        /// <summary>Identity used to detect the queue moving forward (for the slide animation).</summary>
        public string Key { get; init; }
    }

    public OverviewPage()
    {
        InitializeComponent();
        Loaded += OverviewPage_Loaded;
        Unloaded += OverviewPage_Unloaded;
    }

    private void OverviewPage_Loaded(object sender, RoutedEventArgs e)
    {
        Instance = this;
        EnsurePlayerDropdown();
        SettingsUi.Refreshed += OnSettingsRefreshed;
        IsVisibleChanged += OverviewPage_IsVisibleChanged;
        SongifyPremiumService.StatusChanged += OnPremiumStatusChanged;
        AppFetchService.PlayerSourceChanged -= OnPlayerSourceChanged;
        AppFetchService.PlayerSourceChanged += OnPlayerSourceChanged;
        SpotifyLiveGate.Changed -= OnSpotifyLiveGateChanged;
        SpotifyLiveGate.Changed += OnSpotifyLiveGateChanged;

        UpdatePremiumButton();
        RefreshTestModeControls();
        UpdateNowPlaying();
        ApplyPendingCanvas();
        UpdateChecklist();
        _updateTimer = new DispatcherTimer
        {
            // Smooth progress between Spotify/player fetch polls
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _updateTimer.Tick += (_, __) => UpdateNowPlaying();
        _updateTimer.Start();
    }

    private void OverviewPage_Unloaded(object sender, RoutedEventArgs e)
    {
        SettingsUi.Refreshed -= OnSettingsRefreshed;
        IsVisibleChanged -= OverviewPage_IsVisibleChanged;
        SongifyPremiumService.StatusChanged -= OnPremiumStatusChanged;
        AppFetchService.PlayerSourceChanged -= OnPlayerSourceChanged;
        SpotifyLiveGate.Changed -= OnSpotifyLiveGateChanged;
        _updateTimer?.Stop();
        _canvasPlaying = false;
        StopCanvasPlayback();
        if (Instance == this)
            Instance = null;
    }

    public static void RefreshChecklist()
    {
        if (Instance == null)
            return;
        if (!Instance.Dispatcher.CheckAccess())
        {
            Instance.Dispatcher.Invoke(Instance.UpdateChecklist);
            return;
        }

        Instance.UpdateChecklist();
    }

    private void OnSettingsRefreshed() => RefreshChecklist();

    private void OnPlayerSourceChanged()
    {
        void Sync()
        {
            if (!_playerDropdownInitialized || CbxPlayer == null)
                return;

            BindPlayerDropdown();
            _playerDropdownInitialized = true;
            RefreshTestModeControls();
        }

        if (!Dispatcher.CheckAccess())
            Dispatcher.BeginInvoke(Sync);
        else
            Sync();
    }

    private void OnSpotifyLiveGateChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshTestModeControls);
            return;
        }

        RefreshTestModeControls();
    }

    private void RefreshTestModeControls()
    {
        bool show = SpotifyLiveGate.ShouldShowTestMode;
        if (StkSpotifyTestMode != null)
            StkSpotifyTestMode.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (TglTestMode != null)
        {
            _syncingTestMode = true;
            TglTestMode.IsChecked = show && GlobalObjects.TestMode;
            _syncingTestMode = false;
        }

        UpdateFetchPausedBanner();
    }

    private void TglTestMode_OnToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingTestMode || !IsLoaded)
            return;

        SpotifyLiveGate.SetTestMode(TglTestMode.IsChecked == true);
    }

    private void UpdateFetchPausedBanner()
    {
        if (BarSpotifyFetchPaused == null)
            return;

        bool paused = SpotifyLiveGate.IsFetchPaused;
        BarSpotifyFetchPaused.IsOpen = paused;
        BarSpotifyFetchPaused.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OverviewPage_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
            UpdateChecklist();
    }

    public static void NotifyCanvas(string path)
    {
        bool available = !string.IsNullOrWhiteSpace(path) && File.Exists(path) && Settings.DownloadCanvas;
        _pendingCanvasPath = available ? path : null;
        Instance?.ApplyPendingCanvas();
    }

    public static void NotifyCanvasStopped()
    {
        _pendingCanvasPath = null;
        Instance?.StopCanvasVisual();
    }

    private void ApplyPendingCanvas()
    {
        if (!Settings.DownloadCanvas)
        {
            StopCanvasVisual();
            return;
        }

        string path = _pendingCanvasPath;
        if (string.IsNullOrEmpty(path) && GlobalObjects.Canvas is { Item1: true })
            path = Path.Combine(GlobalObjects.RootDirectory, "canvas.mp4");

        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            StopCanvasVisual();
            return;
        }

        _pendingCanvasPath = path;
        PlayCanvas(path);
    }

    private void PlayCanvas(string path)
    {
        if (CanvasPlayer == null || CanvasHost == null)
            return;

        try
        {
            CanvasPlayer.Stop();
            CanvasPlayer.Source = null;
            CanvasPlayer.Volume = 0;
            CanvasPlayer.IsMuted = true;
            CanvasPlayer.Source = new Uri(path, UriKind.Absolute);
            CanvasPlayer.Position = TimeSpan.Zero;
            CanvasPlayer.Play();
            _canvasPlaying = true;
            ShowCanvasOverlay();
        }
        catch
        {
            StopCanvasVisual();
        }
    }

    private void StopCanvasVisual()
    {
        if (_stoppingCanvas)
            return;

        _stoppingCanvas = true;
        try
        {
            _canvasPlaying = false;
            StopCanvasPlayback();
            if (CanvasHost != null)
                CanvasHost.Visibility = Visibility.Collapsed;
            _lastCoverUrl = null;
            UpdateNowPlaying();
        }
        finally
        {
            _stoppingCanvas = false;
        }
    }

    private void StopCanvasPlayback()
    {
        if (CanvasPlayer == null)
            return;

        try
        {
            CanvasPlayer.Stop();
            CanvasPlayer.Source = null;
        }
        catch
        {
            // Ignore media shutdown errors (file already gone / not opened).
        }
    }

    private void ShowCanvasOverlay()
    {
        if (CanvasHost != null)
            CanvasHost.Visibility = Visibility.Visible;
        if (ImgCover != null)
            ImgCover.Visibility = Visibility.Collapsed;
        if (CoverPlaceholder != null)
            CoverPlaceholder.Visibility = Visibility.Collapsed;
    }

    private void CanvasPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (!_canvasPlaying || CanvasPlayer == null)
            return;

        CanvasPlayer.Position = TimeSpan.Zero;
        CanvasPlayer.Play();
    }

    private void CanvasPlayer_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (!_canvasPlaying)
            return;

        StopCanvasVisual();
    }

    private void EnsurePlayerDropdown()
    {
        if (_playerDropdownInitialized || CbxPlayer == null)
            return;

        BindPlayerDropdown();
        _playerDropdownInitialized = true;
    }

    private void BindPlayerDropdown()
    {
        bool ready = _playerDropdownInitialized;
        _playerDropdownInitialized = false;
        PlayerComboBinder.Bind(CbxPlayer, Settings.Player);
        _playerDropdownInitialized = ready;
    }

    private async void CbxPlayer_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_playerDropdownInitialized || !IsLoaded)
            return;

        if (CbxPlayer?.SelectedValue is not PlayerType selected)
            return;

        if (Settings.Player == selected)
            return;

        PlayerType previous = Settings.Player;
        Settings.Player = selected;

        // Apply new fetch interval/source immediately (also enables Pear WebSocket auto-connect).
        await Util.Songify.AppFetchService.ApplyPlayerSourceAsync(previous, selected);

        if (previous == PlayerType.BrowserCompanion)
        {
            BindPlayerDropdown();
            _playerDropdownInitialized = true;
        }

        // Force refresh visuals (cover might change source semantics).
        _lastCoverUrl = null;
        _lastUpNextFingerprint = null;
        ResetProgressAnchor();
        RefreshTestModeControls();
        UpdateNowPlaying();
        UpdateChecklist();
    }

    private void UpdateNowPlaying()
    {
        if (TxtNowPlaying == null) return;

        UpdateFetchPausedBanner();

        TrackInfo current = GlobalObjects.CurrentSong;
        SpotifyLink.SetUrl(GrdCover, current?.Url);
        SpotifyLink.SetUrl(TxtNowPlaying, current?.Url);
        SpotifyLink.SetUrl(TxtArtist, current?.Url);
        NowPlayingAttribution.Url = current?.Url;

        if (current != null)
        {
            SetNowPlayingText(
                string.IsNullOrEmpty(current.SongId) ? $"{current.Title}|{current.Artists}" : current.SongId,
                string.IsNullOrEmpty(current.Title) ? "?" : current.Title,
                current.Artists ?? "");

            // Album cover: null-safe (Albums can be null or empty; Image has Url)
            string coverUrl = null;
            if (current.Albums != null && current.Albums.Count > 0)
            {
                var img = current.Albums.FirstOrDefault();
                if (img != null && !string.IsNullOrEmpty(img.Url))
                    coverUrl = img.Url;
            }
            if (_canvasPlaying)
            {
                ShowCanvasOverlay();
            }
            else if (ImgCover != null)
            {
                if (CanvasHost != null)
                    CanvasHost.Visibility = Visibility.Collapsed;
                if (!string.IsNullOrEmpty(coverUrl) && coverUrl != _lastCoverUrl)
                {
                    try
                    {
                        SetCoverWithCrossfade(new BitmapImage(new Uri(coverUrl)));
                        _lastCoverUrl = coverUrl;
                        ImgCover.Visibility = Visibility.Visible;
                        if (CoverPlaceholder != null) CoverPlaceholder.Visibility = Visibility.Collapsed;
                    }
                    catch
                    {
                        ImgCover.Visibility = Visibility.Collapsed;
                        if (CoverPlaceholder != null) CoverPlaceholder.Visibility = Visibility.Visible;
                    }
                }
                else if (string.IsNullOrEmpty(coverUrl))
                {
                    ImgCover.Visibility = Visibility.Collapsed;
                    if (CoverPlaceholder != null) CoverPlaceholder.Visibility = Visibility.Visible;
                }
            }

            UpdateProgressUi(current);
        }
        else
        {
            SetNowPlayingText(
                null,
                TryFindResource("window_overview_nothing_playing") as string ?? "Nothing playing",
                "");
            if (_canvasPlaying)
            {
                ShowCanvasOverlay();
            }
            else
            {
                if (CanvasHost != null)
                    CanvasHost.Visibility = Visibility.Collapsed;
                if (ImgCover != null) ImgCover.Visibility = Visibility.Collapsed;
                if (CoverPlaceholder != null) CoverPlaceholder.Visibility = Visibility.Visible;
            }
            ClearProgressUi();
            _lastCoverUrl = null;
        }

        UpdateUpNext();
    }

    private void UpdateUpNext()
    {
        if (UpNextList == null || TxtUpNextEmpty == null)
            return;

        string currentId = GlobalObjects.CurrentSong?.SongId;
        List<RequestObject> queue = GlobalObjects.QueueTracks?
            .Where(t => t != null
                        && t.Played != -1
                        && (string.IsNullOrEmpty(currentId) || !string.Equals(t.Trackid, currentId, StringComparison.Ordinal)))
            .Take(3)
            .ToList()
            ?? [];

        string fingerprint = string.Join("|", queue.Select(t => $"{t.Trackid}:{t.Title}:{t.Requester}:{t.Albumcover}"));
        if (fingerprint == _lastUpNextFingerprint)
            return;

        _lastUpNextFingerprint = fingerprint;

        if (queue.Count == 0)
        {
            CancelUpNextAnimation();
            UpNextList.ItemsSource = null;
            UpNextList.Visibility = Visibility.Collapsed;
            TxtUpNextEmpty.Visibility = Visibility.Visible;
            return;
        }

        List<UpNextItem> items = [];
        for (int i = 0; i < queue.Count; i++)
        {
            RequestObject t = queue[i];
            string requester = t.Requester;
            bool showRequester = !string.IsNullOrWhiteSpace(requester)
                                 && !string.Equals(requester, "Spotify", StringComparison.OrdinalIgnoreCase)
                                 && !string.Equals(requester, "YouTube", StringComparison.OrdinalIgnoreCase)
                                 && !string.Equals(requester, "Skipping...", StringComparison.OrdinalIgnoreCase);

            string subtitle = t.Artist ?? "";

            items.Add(new UpNextItem
            {
                Position = $"{i + 1}",
                Title = string.IsNullOrWhiteSpace(t.Title) ? "?" : t.Title,
                Subtitle = subtitle,
                CoverUrl = t.Albumcover,
                SpotifyUrl = SpotifyLink.For(t),
                Requester = showRequester ? requester : "",
                Key = $"{t.Trackid}|{t.Title}"
            });
        }

        bool wasVisible = UpNextList.Visibility == Visibility.Visible;
        UpNextList.Visibility = Visibility.Visible;
        TxtUpNextEmpty.Visibility = Visibility.Collapsed;
        ShowUpNextItems(items, animate: wasVisible);
    }

    private void UpdateProgressUi(TrackInfo current)
    {
        int durationMs = current.DurationTotal > 0 ? current.DurationTotal : current.DurationMs;
        int polledProgress = Math.Max(0, current.Progress);
        if (durationMs > 0 && polledProgress > durationMs)
            polledProgress = durationMs;

        string songId = current.SongId ?? current.Title ?? "";
        bool songChanged = !string.Equals(songId, _progressSongId, StringComparison.Ordinal);
        bool stateChanged = songChanged
                            || polledProgress != _lastPolledProgressMs
                            || current.IsPlaying != _lastPolledPlaying
                            || durationMs != _anchorDurationMs;

        // Always re-anchor to the latest fetched playback state.
        if (stateChanged)
        {
            _progressSongId = songId;
            _anchorProgressMs = polledProgress;
            _anchorDurationMs = durationMs;
            _anchorPlaying = current.IsPlaying;
            _anchorUtc = DateTime.UtcNow;
            _lastPolledProgressMs = polledProgress;
            _lastPolledPlaying = current.IsPlaying;
        }

        if (_anchorDurationMs <= 0)
        {
            ClearProgressUi();
            return;
        }

        int displayMs = _anchorProgressMs;
        if (_anchorPlaying)
        {
            displayMs = _anchorProgressMs + (int)(DateTime.UtcNow - _anchorUtc).TotalMilliseconds;
            displayMs = Math.Clamp(displayMs, 0, _anchorDurationMs);
        }

        double pct = 100.0 * displayMs / _anchorDurationMs;
        if (TrackProgressBar != null)
        {
            TrackProgressBar.Visibility = Visibility.Visible;
            TrackProgressBar.Value = Math.Clamp(pct, 0, 100);
        }

        if (TxtElapsed != null) TxtElapsed.Text = FormatMs(displayMs);
        if (TxtDuration != null) TxtDuration.Text = FormatMs(_anchorDurationMs);
    }

    private void ClearProgressUi()
    {
        ResetProgressAnchor();
        if (TrackProgressBar != null)
        {
            TrackProgressBar.Value = 0;
            TrackProgressBar.Visibility = Visibility.Collapsed;
        }

        if (TxtElapsed != null) TxtElapsed.Text = "";
        if (TxtDuration != null) TxtDuration.Text = "";
    }

    private void ResetProgressAnchor()
    {
        _progressSongId = null;
        _anchorProgressMs = 0;
        _anchorDurationMs = 0;
        _anchorPlaying = false;
        _anchorUtc = DateTime.MinValue;
        _lastPolledProgressMs = int.MinValue;
        _lastPolledPlaying = false;
    }

    private static string FormatMs(int ms)
    {
        if (ms < 0) ms = 0;
        int totalSec = ms / 1000;
        int min = totalSec / 60;
        int sec = totalSec % 60;
        return $"{min}:{sec:D2}";
    }

    private void UpNextCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        BtnQueue_Click(sender, e);
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current.MainWindow is ShellWindow shell)
            shell.OpenSettings();
    }

    private async void BtnApiTokenSettings_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current.MainWindow is ShellWindow shell)
            await shell.OpenSettingsTabAsync("Config", "CardSongifyApiToken");
    }

    private void BtnGetApiToken_Click(object sender, RoutedEventArgs e)
    {
        AccountLinking.OpenSongifyTokenPage();
    }

    private void BtnQueue_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current.MainWindow is ShellWindow shell)
            shell.NavigateToQueue();
    }

    private void BtnTwitchConnect_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current.MainWindow is ShellWindow shell)
            shell.ConnectTwitch();
    }

    private void BtnSupport_Click(object sender, RoutedEventArgs e)
    {
        AccountLinking.OpenPremium();
    }

    private void OnPremiumStatusChanged()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdatePremiumButton);
            return;
        }

        UpdatePremiumButton();
    }

    private void UpdatePremiumButton()
    {
        if (BtnSupport == null)
            return;

        if (SongifyPremiumService.IsActive)
        {
            BtnSupport.Visibility = Visibility.Collapsed;
            return;
        }

        BtnSupport.Visibility = Visibility.Visible;
        BtnSupport.Content = TryFindResource("cta_premium") as string ?? "Songify Premium";
    }

    private void BtnDismissChecklist_Click(object sender, RoutedEventArgs e)
    {
        Settings.SetupChecklistDismissed = true;
        UpdateChecklist();
    }

    private void BtnDismissWidget_Click(object sender, RoutedEventArgs e)
    {
        Settings.WidgetPromoDismissed = true;
        UpdateChecklist();
    }

    private async void BtnContinueSetup_Click(object sender, RoutedEventArgs e)
    {
        Window owner = Window.GetWindow(this);
        if (owner == null)
            return;
        bool startTour = await GuidedSetup.ShowWizardAsync(owner);
        UpdateChecklist();
        if (startTour && owner is ShellWindow shell)
            await shell.StartSetupTourAsync();
    }

    private void BtnWidgetGallery_Click(object sender, RoutedEventArgs e)
        => AppActions.OpenWidgetGallery();

    private void BtnWidgetGenerator_Click(object sender, RoutedEventArgs e)
        => AppActions.OpenWidgetGenerator();

    private void BtnWidgetLocal_Click(object sender, RoutedEventArgs e)
    {
        GuidedSetup.EnsureWebServerRunning();
        AppActions.OpenWebServerUrl();
    }

    private void UpdateChecklist()
    {
        if (CardGettingStarted == null || PnlChecklistItems == null)
            return;

        bool showChecklist = GuidedSetup.ShouldShowChecklist();
        bool missingToken = !AccountLinking.HasSongifyApiToken();
        bool showWidget = !Settings.WidgetPromoDismissed;

        CardGettingStarted.Visibility = showChecklist ? Visibility.Visible : Visibility.Collapsed;
        if (CardApiToken != null)
            CardApiToken.Visibility = missingToken && !showChecklist ? Visibility.Visible : Visibility.Collapsed;
        if (CardWidget != null)
            CardWidget.Visibility = showWidget ? Visibility.Visible : Visibility.Collapsed;

        if (!showChecklist)
            return;

        PnlChecklistItems.Children.Clear();

        string goLabel = TryFindResource("setup_checklist_go") as string ?? "Go";
        foreach (SetupChecklistItem item in GuidedSetup.GetChecklistItems())
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8), LastChildFill = true };
            var go = new Button
            {
                Content = goLabel,
                MinWidth = 64,
                Padding = new Thickness(10, 2, 10, 2),
                Tag = item,
                VerticalAlignment = VerticalAlignment.Center
            };
            go.Click += ChecklistGo_Click;
            DockPanel.SetDock(go, Dock.Right);
            row.Children.Add(go);

            var icon = new SymbolIcon
            {
                Symbol = item.IsDone ? SymbolRegular.CheckmarkCircle24 : SymbolRegular.Circle24,
                FontSize = 16,
                Filled = item.IsDone,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            icon.SetResourceReference(
                Control.ForegroundProperty,
                item.IsDone ? "AccentTextFillColorPrimaryBrush" : "TextFillColorTertiaryBrush");
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);

            row.Children.Add(new TextBlock
            {
                Text = item.Title,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 13,
                Opacity = item.IsDone ? 0.7 : 1
            });
            PnlChecklistItems.Children.Add(row);
        }
    }

    private async void ChecklistGo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: SetupChecklistItem item } ||
            Application.Current.MainWindow is not ShellWindow shell)
            return;

        if (item.Id == "widget")
        {
            AppActions.OpenWidgetGallery();
            return;
        }

        await shell.OpenSettingsTabAsync(item.SettingsTab, item.FocusElement);
    }
}