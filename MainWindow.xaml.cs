using Agnia.Core;
using Agnia.Entities;
using Microsoft.Win32;
using Newtonsoft.Json;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;

namespace Agnia;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    public ObservableCollection<TrackPosition> TracksList => _libraryTracks;
    public ICollectionView TracksView { get; }

    private TrackPosition? _currentTrack;
    public string NowLoading { 
        get => _nowLoading;
        set
        {
            _nowLoading = Clasterizer.FormatTrackName(value, true, 35);
            OnPropertyChanged();
        }
    }
    private string _nowLoading = "Nothing";
    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (_searchQuery == value)
                return;
            bool wasSearching = !string.IsNullOrWhiteSpace(_searchQuery);
            bool isSearching = !string.IsNullOrWhiteSpace(value);
            string? center = null;
            if (!_syncingWorkspace && _activeTab is { } tab)
            {
                if (wasSearching && !isSearching)
                    center = tab.SearchFocus ?? tab.SelectionAnchor ?? _currentTrack?.Path;
                if (wasSearching != isSearching)
                    tab.SearchFocus = null;
                tab.RevealedTrack = null;
            }
            _searchQuery = value;
            _trackSearch = TrackSearch.Parse(value);
            if (_activeTab is not null)
                _activeTab.Search = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SearchPlaceholderVisibility));
            RefreshTracklistQuery();
            if (center is not null && (_activeTab?.FollowPlayback != true || _currentTrack is null))
                CenterTracklistOn(center);
        }
    }
    private string _searchQuery = string.Empty;
    private TrackSearch _trackSearch = TrackSearch.Parse(string.Empty);
    public Visibility SearchPlaceholderVisibility =>
        string.IsNullOrEmpty(_searchQuery) ? Visibility.Visible : Visibility.Collapsed;
    private readonly Clasterizer _ctr = new();
    private readonly AudioDispatcher _aud = new();
    private readonly DispatcherTimer _playbackTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private string? _workingDirectoryPath;
    private Thread? _updatingTracksThread;
    private CancellationTokenSource? _loadCts;
    private bool _isInternalUpdate = false;
    private const double MinTracklistWidth = 200;
    private const double MinPlaylistPaneWidth = 200;
    private const double MinCenterWidth = 330;
    private bool _resizingTracklist;
    private double _tracklistResizeStartX;
    private double _tracklistResizeStartWidth;
    private double _playlistResizeStartX;
    private double _playlistResizeStartWidth;
    private int _playlistVisibilityRevision;
    private bool _topestMode = false;
    private Vector2 _srcWindowSize = new(0, 0);
    private TaskbarIcon? _trayIcon;
    private MenuItem? _trayShowItem;
    private bool _forceExit;
    private string? _lastTrackPath;
    private DispatcherTimer? _marqueeTimer;
    private string _marqueeFull = string.Empty;
    private int _marqueeOffset;
    private int _marqueeVisibleLength;
    private MarqueePhase _marqueePhase;
    private enum MarqueePhase { Idle, InitialPause, Scrolling, EndPause }
    private readonly CanvasSettings _canvasSettings = CanvasSettings.Load();
    private bool _canvasSettingsReady;
    private const double MinPointSize = 4;
    private const double MaxPointSize = 24;
    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public MainWindow()
    {
        _similarity = new SimilarityFeedback(
            Path.Combine(AppStorage.Root, "SimilarityRatings.json"),
            _canvasSettings.LearnFromManualSwitches);
        TracksView = CollectionViewSource.GetDefaultView(TracksList);
        TracksView.Filter = MatchesSearch;

        InitializeComponent();
        Closed += (_, _) => _waveformRead?.Cancel();

        DataContext = this;
        InitializeTray();
        CurrentTrackNameLabel.Content = "";
        MapOverlay.TrackClicked += OnMapTrackClicked;
        MapOverlay.TrackHovered += OnMapTrackHovered;
        SuggestionPreview.ActiveChanged += PreviewActiveChanged;
        ApplyCanvasSettingsToUi();
        InitializeTracklists();
        LoadCachedLibrary();
        _canvasSettingsReady = true;
        _aud.DispatchPlayback = action => Dispatcher.InvokeAsync(action);
        _aud.OnTrackChanged += PlaybackChanged;
        Loaded += (_, _) =>
        {
            if (_similarity.HasNeighborConstraints || _similarity.Projector() is not null)
                RefreshPersonalizedMap();
        };

        Slider_SetValue(0);
        _playbackTimer.Tick += (_, _) =>
        {
            if (_aud.IsPlaying)
                UpdatePlaybackProgress();
        };
        _playbackTimer.Start();
    }

    private sealed record CachedLibrary(string ModelCache, List<TrackPosition> Tracks);

    private void LoadCachedLibrary()
    {
        string path = GetTracksCachePath();
        if (File.Exists(path))
        {
            CachedLibrary? library;
            try
            {
                string data = File.ReadAllText(path);
                library = data.TrimStart().StartsWith('[')
                    ? new CachedLibrary("TracksGlobalCache.json", JsonConvert.DeserializeObject<List<TrackPosition>>(data) ?? [])
                    : JsonConvert.DeserializeObject<CachedLibrary>(data);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Failed to load cached tracklist: {ex.Message}");
                library = null;
            }
            if (library is { Tracks: not null })
            {
                var tracks = library.Tracks.Where(track => track is not null && File.Exists(track.Path))
                    .DistinctBy(track => track.Path, TrackPaths).ToList();
                if (library.ModelCache == ContrastiveEncoder.CacheFileName)
                {
                    _similarity.SetTracks(tracks);
                    ReplaceTrackList(tracks);
                    TrackCache.Default.Upsert(tracks);
                    TrackCache.Default.Save();
                    MapOverlay.UpdateMap(tracks);
                    UpdateCanvasFilter();
                }
                else if (tracks.Count > 0)
                {
                    var paths = tracks.Select(track => track.Path!).ToArray();
                    Dispatcher.InvokeAsync(() => StartTrackUpdate(reset: true, extraFiles: paths, requireComplete: true));
                }
            }
        }

        string workingDirCache = GetWorkingDirectoryCachePath();
        if (File.Exists(workingDirCache))
        {
            string cachedDir = File.ReadAllText(workingDirCache).Trim();
            if (cachedDir.Length > 0 && Directory.Exists(cachedDir))
                _workingDirectoryPath = cachedDir;
        }
        ApplySoundSettings();
        ApplyVolume(_canvasSettings.Volume);
        ApplyPaneVisibility();
    }

    private void StartTrackUpdate(bool reset, IReadOnlyList<string>? extraFiles = null, string? extraDirectory = null,
        bool requireComplete = false)
    {
        if (_updatingTracksThread is not null)
            return;

        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        CancellationToken token = _loadCts.Token;
        _updatingTracksThread = new(() => UpdateTracksData(reset, extraFiles, extraDirectory, token, requireComplete))
        {
            IsBackground = true
        };
        _updatingTracksThread.Start();
    }

    private void UpdateTracksData(bool reset, IReadOnlyList<string>? extraFiles, string? extraDirectory, CancellationToken token,
        bool requireComplete)
    {
        List<TrackPosition> tracks = [];
        Dispatcher.Invoke(() =>
        {
            CancelSimilarityPrompt(resumePreview: !reset);
            CloseGenrePrompt();
            CloseTempoPrompt();
            NowLoading = string.Empty;
            MapOverlay.Visibility = Visibility.Hidden;
            if (reset)
            {
                _aud.Stop();
                ResetPlayerUi();
            }
            else
            {
                tracks.AddRange(TracksList);
            }
            NowLoadingGrid.Visibility = Visibility.Visible;
            UpdatePlaylistActions();
        });

        int existingCount = tracks.Count;

        try
        {
            IEnumerable<TrackPosition> incoming;
            if (extraFiles is { Count: > 0 })
            {
                incoming = reset
                    ? _ctr.ProcessFiles(extraFiles)
                    : _ctr.AppendFiles(extraFiles, tracks);
            }
            else
            {
                string? dir = extraDirectory ?? _workingDirectoryPath;
                incoming = reset
                    ? _ctr.ProcessDirectory(dir)
                    : _ctr.AppendDirectory(dir, tracks);
            }

            foreach (var track in incoming)
            {
                if (token.IsCancellationRequested)
                    break;
                Dispatcher.Invoke(() => NowLoading = track.Path ?? "???");
                tracks.Add(track);
            }

            bool addedNew = tracks.Count > existingCount;
            if (!addedNew || (requireComplete && token.IsCancellationRequested))
            {
                Dispatcher.Invoke(FinishLoadingUi);
                return;
            }

            var (project, pairWeight) = Dispatcher.Invoke(() =>
                _similarity.PrepareForTracks(tracks));
            Clasterizer.CalculateCoordinates(tracks, project);
            tracks = Clasterizer.NormalizePositions(tracks);
            tracks = Clasterizer.GetOrderedByDistanceTracks(tracks, project, pairWeight, preserveFirstTrack: false);

            Dispatcher.Invoke(() => ApplyLoadedTracks(tracks, reset));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to update tracks: {ex}");
            Dispatcher.Invoke(FinishLoadingUi);
        }
        finally
        {
            _updatingTracksThread = null;
        }
    }

    private void ApplyLoadedTracks(List<TrackPosition> tracks, bool reset)
    {
        _similarity.SetTracks(tracks);
        ReplaceTrackList(tracks);

        TrackCache.Default.Upsert(tracks);
        SaveTracksCache();

        if (reset)
            ResetPlayerUi();
        else
            UpdateTimeLabels();

        MapOverlay.UpdateMap(tracks);
        UpdateCanvasFilter();
        FinishLoadingUi();
    }

    private void FinishLoadingUi()
    {
        MapOverlay.Visibility = Visibility.Visible;
        NowLoadingGrid.Visibility = Visibility.Hidden;
        UpdatePlaylistActions();
        if (_refreshSimilarityAfterLoad)
        {
            _refreshSimilarityAfterLoad = false;
            RefreshPersonalizedMap();
        }
    }

    private void CancelLoading_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_loadCts is null || _loadCts.IsCancellationRequested)
            return;
        _loadCts.Cancel();
        NowLoading = "Cancelling";
    }

    private void AddTrack_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingTracksThread is not null)
            return;

        var dialog = new OpenFileDialog
        {
            Title = "Select tracks",
            Filter = "MP3 files (*.mp3)|*.mp3|All files (*.*)|*.*",
            Multiselect = true
        };
        if (dialog.ShowDialog() != true || dialog.FileNames.Length == 0)
            return;

        StartTrackUpdate(reset: false, extraFiles: dialog.FileNames);
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingTracksThread is not null)
            return;

        var dialog = new OpenFolderDialog
        {
            Title = "Select folder to add"
        };
        if (dialog.ShowDialog() != true)
            return;

        StartTrackUpdate(reset: false, extraDirectory: dialog.FolderName);
    }

    private void PurgeTracklist_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingTracksThread is not null)
            return;

        _aud.Stop();
        StopMarquee();
        ReplaceTrackList([]);
        _similarity.SetTracks([]);
        MapOverlay.UpdateMap([]);
        ResetPlayerUi();
        SearchQuery = string.Empty;
        SaveTracksCache();
    }

    private void SaveTracksCache()
    {
        SaveLibraryCache();
        File.WriteAllText(GetWorkingDirectoryCachePath(), _workingDirectoryPath ?? string.Empty);
        TrackCache.Default.Save();
    }

    private void SaveLibraryCache()
    {
        string dirPath = GetCacheDirectory();
        if (!Directory.Exists(dirPath))
            Directory.CreateDirectory(dirPath);

        string path = GetTracksCachePath();
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary,
                JsonConvert.SerializeObject(new CachedLibrary(ContrastiveEncoder.CacheFileName, [.. TracksList])));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private void ResetPlayerUi()
    {
        CancelPendingPlay();
        CancelSimilarityPrompt(resumePreview: false);
        CloseGenrePrompt();
        CloseTempoPrompt();
        _trackListening.Reset();
        _transitionSource = null;
        SetPlayingTrack(null);
        _lastTrackPath = null;

        StopMarquee();
        CurrentTrackNameLabel.Content = string.Empty;
        PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Play.png"));
        Slider_SetValue(0);
        TrackElapsedLabel.Content = "0:00";
        TrackDurationLabel.Content = "0:00";
    }

    private void SetPlayingTrack(string? path)
    {
        var previous = _currentTrack;
        TrackPosition? playing = null;
        foreach (var track in TracksList)
        {
            bool isThis = path is not null
                && string.Equals(track.Path, path, StringComparison.OrdinalIgnoreCase);
            if (track.IsPlaying != isThis)
                track.IsPlaying = isThis;
            if (isThis)
                playing = track;
        }
        _currentTrack = playing;
        LoadPlaybackWaveform(playing?.Path);
        TrackProfileButton.IsEnabled = playing is not null || TrackProfilePopup.IsOpen;
        UpdatePlaylistRowPlayback();
        EditTrackButton.IsEnabled = TrackForEditing() is not null;
        TrackFeedbackButton.IsEnabled = playing is not null && TracksList.Count > 1 &&
            SimilarityFeedback.ValidVector(playing.Vector32);
        if (_activeTab?.FollowPlayback == true && !ReferenceEquals(previous, playing) && !_syncingWorkspace &&
            !string.IsNullOrWhiteSpace(SearchQuery))
        {
            RefreshTracklistQuery();
            return;
        }
        UpdateTabPositions();
        CenterFollowedTrack();
    }

    private void SyncCurrentTrackUi(string? path)
    {
        _lastTrackPath = path;
        SetPlayingTrack(path);
        if (_currentTrack is not null && _aud.IsPlaying && !_trackListening.IsRunning)
            _trackListening.Start();

        if (_currentTrack?.Path is not null)
            StartMarquee(Clasterizer.FormatTrackName(_currentTrack.Path, false));
        else
            StopMarquee();

        UpdateTimeLabels();
    }

    private void UpdatePlaybackProgress()
    {
        Slider_SetValue((float)_aud.Progress);
        UpdateElapsedLabel();
        CheckSimilarityFeedback();
    }

    private void UpdateTimeLabels()
    {
        UpdateElapsedLabel();
        UpdateDurationLabel();
    }

    private bool MatchesSearch(object obj) =>
        obj is TrackPosition track && (track.IsPinned || MatchesTracklistQuery(_activeTab, track, _trackSearch));

    private bool MatchesTracklistQuery(TracklistTab? tab, TrackPosition track, TrackSearch search) =>
        (tab is not null && track.Path is { } path &&
         (TrackPaths.Equals(tab.RevealedTrack, path) || (tab.FollowPlayback && TrackPaths.Equals(_currentTrack?.Path, path)))) ||
        MatchesQuery(track, search);

    private bool MatchesQuery(TrackPosition track, TrackSearch search)
    {
        if (search.Text.Length == 0)
            return true;
        bool genreMatches = track.Path is { } path && search.GenreTerm is { } genre &&
            _similarity.MatchesGenre(path, genre, search.ExactGenre);
        return search.GenreOnly ? genreMatches : genreMatches ||
            track.Name?.Contains(search.Text, StringComparison.OrdinalIgnoreCase) == true ||
            track.Description?.Contains(search.Text, StringComparison.OrdinalIgnoreCase) == true ||
            track.Tooltip?.Contains(search.Text, StringComparison.OrdinalIgnoreCase) == true;
    }

    private void UpdateCanvasFilter()
    {
        bool searching = !string.IsNullOrWhiteSpace(_searchQuery);
        foreach (var track in TracksList)
            track.IsFilteredOut = searching && !MatchesSearch(track);
    }

    private void ApplyCanvasSettingsToUi()
    {
        HideFilteredPointsCheck.IsChecked = _canvasSettings.HideFilteredPoints;
        ShowNameOnHoverCheck.IsChecked = _canvasSettings.ShowNameOnHover;
        AskForSimilarityCheck.IsChecked = _canvasSettings.AskForSimilarity;
        LearnFromSwitchesCheck.IsChecked = _canvasSettings.LearnFromManualSwitches;
        AutoFillTempoCheck.IsChecked = _canvasSettings.AutoFillTempo;
        AlwaysShowWaveformCheck.IsChecked = _canvasSettings.AlwaysShowWaveform;
        WaveformStylePicker.SelectedIndex = _canvasSettings.WaveformBars ? 1 : 0;
        UpdateWaveform();
        TrainingIterationsInput.Text = _canvasSettings.TrainingIterations.ToString();
        MapOverlay.HideFilteredPoints = _canvasSettings.HideFilteredPoints;
        MapOverlay.PointSize = _canvasSettings.PointSize;
        PointSizeValueLabel.Text = $"{Math.Round(_canvasSettings.PointSize)}";
        UpdatePointSizeSliderVisual();
    }

    private void OnMapTrackHovered(TrackPosition? track)
    {
        if (!_canvasSettings.ShowNameOnHover || track is null)
        {
            CanvasHoverNamePanel.Visibility = Visibility.Collapsed;
            return;
        }

        string name = track.Path is not null
            ? Clasterizer.FormatTrackName(track.Path, false)
            : (track.Name ?? string.Empty);
        CanvasHoverNameText.Text = name;
        CanvasHoverNamePanel.Visibility = string.IsNullOrWhiteSpace(name)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void CanvasSettingsButton_MouseUp(object sender, MouseButtonEventArgs e)
    {
        PanelMotion.SetShown(CanvasSettingsPanel, !PanelMotion.IsShown(CanvasSettingsPanel), rise: -6);
        PointSizePopup.IsOpen = false;
    }

    private void CanvasSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (!_canvasSettingsReady)
            return;
        _canvasSettings.HideFilteredPoints = HideFilteredPointsCheck.IsChecked == true;
        _canvasSettings.ShowNameOnHover = ShowNameOnHoverCheck.IsChecked == true;
        _canvasSettings.AskForSimilarity = AskForSimilarityCheck.IsChecked == true;
        _canvasSettings.LearnFromManualSwitches = LearnFromSwitchesCheck.IsChecked == true;
        _canvasSettings.AutoFillTempo = AutoFillTempoCheck.IsChecked == true;
        _canvasSettings.AlwaysShowWaveform = AlwaysShowWaveformCheck.IsChecked == true;
        UpdateWaveform();
        if (!_canvasSettings.AskForSimilarity)
            CancelSimilarityPrompt();
        if (_similarity.UseTransitions != _canvasSettings.LearnFromManualSwitches)
        {
            _transitionSource = null;
            _similarity.SetTransitions(_canvasSettings.LearnFromManualSwitches);
            RefreshPersonalizedMap();
        }
        MapOverlay.HideFilteredPoints = _canvasSettings.HideFilteredPoints;
        _canvasSettings.Save();
        OnMapTrackHovered(MapOverlay.HoveredTrack);
    }

    private void ClearTrackCache_MouseUp(object sender, MouseButtonEventArgs e)
    {
        TrackCache.Default.Clear();

        try
        {
            string playlistCache = GetTracksCachePath();
            if (File.Exists(playlistCache))
                File.Delete(playlistCache);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to delete playlist cache: {ex.Message}");
        }
    }

    private void PointSizeHit_MouseUp(object sender, MouseButtonEventArgs e)
    {
        PointSizePopup.IsOpen = !PointSizePopup.IsOpen;
        if (PointSizePopup.IsOpen)
            Dispatcher.BeginInvoke(UpdatePointSizeSliderVisual, DispatcherPriority.Loaded);
        e.Handled = true;
    }

    private void PointSizeSlider_MouseDown(object s, MouseButtonEventArgs e) => UpdatePointSizeFromMouse(s, e);
    private void PointSizeSlider_MouseMove(object s, MouseEventArgs e) => UpdatePointSizeFromMouse(s, e);

    private void UpdatePointSizeFromMouse(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
            return;

        double width = PointSizeSliderBar.ActualWidth;
        if (width <= 0)
            return;
        double x = Math.Clamp(e.GetPosition(PointSizeSliderBar).X, 0, width);
        double size = MinPointSize + (x / width) * (MaxPointSize - MinPointSize);
        _canvasSettings.PointSize = size;
        MapOverlay.PointSize = size;
        PointSizeValueLabel.Text = $"{Math.Round(size)}";
        UpdatePointSizeSliderVisual();
        if (_canvasSettingsReady)
            _canvasSettings.Save();
    }

    private void UpdatePointSizeSliderVisual()
    {
        double width = PointSizeSliderBar.ActualWidth;
        if (width <= 0)
            width = 156;
        double t = (_canvasSettings.PointSize - MinPointSize) / (MaxPointSize - MinPointSize);
        double x = Math.Clamp(t, 0, 1) * width;
        PointSizeProgress.Width = x;
        PointSizeThumbTransform.X = x;
    }

    private static string FormatPlaybackTime(TimeSpan time)
    {
        int minutes = (int)Math.Floor(time.TotalMinutes);
        return $"{minutes}:{time.Seconds:D2}";
    }

    private static string GetCacheDirectory() => AppStorage.Root;

    private static string GetTracksCachePath() => Path.Combine(GetCacheDirectory(), "TracksListCached.txt");

    private static string GetWorkingDirectoryCachePath() => Path.Combine(GetCacheDirectory(), "WorkingDirectory.txt");

    private double LayoutWidth => MainLayout.ActualWidth > 0 ? MainLayout.ActualWidth : Width - 16;

    private double MaxTracklistWidth =>
        Math.Max(MinTracklistWidth, LayoutWidth - MinCenterWidth - PlaylistPane.Width);

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && MainLayout is not null)
            ApplyPaneWidths(e.NewSize.Width - Math.Max(0, ActualWidth - LayoutWidth));
    }

    private void MapOverlay_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (CanvasSettingsPanel is not null)
            CanvasSettingsPanel.MaxHeight = Math.Max(70, e.NewSize.Height - 62);
    }

    private void TracklistResize_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;
        _resizingTracklist = true;
        _tracklistResizeStartX = e.GetPosition(this).X;
        _tracklistResizeStartWidth = TracklistColumn.ActualWidth;
        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    private void TracklistResize_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_resizingTracklist || e.LeftButton != MouseButtonState.Pressed)
            return;

        double dx = e.GetPosition(this).X - _tracklistResizeStartX;
        SetTracklistWidth(_tracklistResizeStartWidth + dx);
        e.Handled = true;
    }

    private void TracklistResize_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_resizingTracklist)
            return;
        _resizingTracklist = false;
        if (sender is UIElement el && el.IsMouseCaptured)
            el.ReleaseMouseCapture();
        SaveUiState();
        e.Handled = true;
    }

    private void SetTracklistWidth(double width)
    {
        double clamped = Math.Clamp(width, MinTracklistWidth, MaxTracklistWidth);
        if (Math.Abs(TracklistColumn.Width.Value - clamped) > 0.5 || !TracklistColumn.Width.IsAbsolute)
            TracklistColumn.Width = new GridLength(clamped);
        _canvasSettings.PlaylistWidth = clamped;
    }

    private void ApplyPaneWidths(double width)
    {
        double leftLimit = Math.Max(MinTracklistWidth, width - MinCenterWidth -
            (_canvasSettings.ShowPlaylist ? MinPlaylistPaneWidth : 0));
        double left = Math.Clamp(_canvasSettings.PlaylistWidth, MinTracklistWidth, leftLimit);
        TracklistColumn.Width = new GridLength(left);
        double rightLimit = Math.Max(MinPlaylistPaneWidth, width - MinCenterWidth - left);
        PlaylistPane.Width = _canvasSettings.ShowPlaylist
            ? Math.Clamp(_canvasSettings.PlaylistPaneWidth, MinPlaylistPaneWidth, rightLimit)
            : 0;
    }

    private void ApplyPaneVisibility(bool animate = false)
    {
        bool show = _canvasSettings.ShowPlaylist;
        double previous = PlaylistPane.IsVisible ? PlaylistPane.Width : 0;
        int revision = ++_playlistVisibilityRevision;
        PlaylistPane.BeginAnimation(WidthProperty, null);
        MinWidth = show ? 760 : 550;
        TogglePlaylist.Content = show ? "Playlist ›" : "‹ Playlist";
        TogglePlaylist.ToolTip = show ? "Hide playlist" : "Show playlist";
        ApplyPaneWidths(Math.Max(LayoutWidth, MinWidth - 16));
        double target = PlaylistPane.Width;

        if (!animate || !IsLoaded || !SystemParameters.ClientAreaAnimation || Math.Abs(previous - target) < 1)
        {
            Finish();
            return;
        }

        PlaylistPane.Visibility = Visibility.Visible;
        PlaylistPane.IsHitTestVisible = false;
        PlaylistResizeGrip.Visibility = Visibility.Collapsed;
        var unfold = new DoubleAnimation(previous, target, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        unfold.Completed += (_, _) => Finish();
        PlaylistPane.BeginAnimation(WidthProperty, unfold, HandoffBehavior.SnapshotAndReplace);

        void Finish()
        {
            if (revision != _playlistVisibilityRevision)
                return;
            PlaylistPane.Visibility = PlaylistResizeGrip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            PlaylistPane.IsHitTestVisible = show;
        }
    }

    private void TogglePlaylist_Click(object sender, RoutedEventArgs e)
    {
        _canvasSettings.ShowPlaylist = !_canvasSettings.ShowPlaylist;
        if (!_canvasSettings.ShowPlaylist && _playingPlaylist is not null)
        {
            _playingPlaylist = null;
            UpdatePlaybackList();
        }
        ApplyPaneVisibility(animate: true);
        SaveUiState();
    }

    private void PlaylistResize_Started(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
    {
        _playlistResizeStartX = Mouse.GetPosition(this).X;
        _playlistResizeStartWidth = PlaylistColumn.ActualWidth;
    }

    private void PlaylistResize_Dragged(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        double width = _playlistResizeStartWidth + _playlistResizeStartX - Mouse.GetPosition(this).X;
        double maximum = Math.Max(MinPlaylistPaneWidth, LayoutWidth - MinCenterWidth - TracklistColumn.Width.Value);
        _canvasSettings.PlaylistPaneWidth = Math.Clamp(width, MinPlaylistPaneWidth, maximum);
        PlaylistPane.Width = _canvasSettings.PlaylistPaneWidth;
    }

    private void PlaylistResize_Completed(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (e.Canceled)
        {
            _canvasSettings.PlaylistPaneWidth = _playlistResizeStartWidth;
            ApplyPaneWidths(LayoutWidth);
        }
        SaveUiState();
    }

    private void SaveUiState()
    {
        _canvasSettings.Volume = Math.Clamp(_volume, 0f, 1f);
        _canvasSettings.Save();
    }

    private void StartMarquee(string fullName)
    {
        StopMarquee();
        string name = fullName ?? string.Empty;
        if (name.Length == 0)
        {
            CurrentTrackNameLabel.Content = string.Empty;
            return;
        }

        _marqueeVisibleLength = CountFittingChars(name);
        bool fits = name.Length <= _marqueeVisibleLength;
        CurrentTrackNameLabel.HorizontalContentAlignment = fits ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        CurrentTrackNameLabel.Content = fits
            ? name
            : WrapSlice(name, 0, _marqueeVisibleLength);

        if (fits)
            return;

        _marqueeFull = name + new string(' ', 10);

        _marqueePhase = MarqueePhase.InitialPause;
        _marqueeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _marqueeTimer.Tick += OnMarqueeTick;
        _marqueeTimer.Start();
    }

    private void CurrentTrackName_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && _currentTrack?.Path is { } path)
            StartMarquee(Clasterizer.FormatTrackName(path, false));
    }

    private void StopMarquee()
    {
        if (_marqueeTimer is not null)
        {
            _marqueeTimer.Stop();
            _marqueeTimer.Tick -= OnMarqueeTick;
            _marqueeTimer = null;
        }
        _marqueePhase = MarqueePhase.Idle;
        _marqueeFull = string.Empty;
        _marqueeOffset = 0;
        CurrentTrackNameLabel.Content = string.Empty;
    }

    private void OnMarqueeTick(object? sender, EventArgs e)
    {
        if (_marqueeTimer is null || _marqueeFull.Length == 0)
            return;

        switch (_marqueePhase)
        {
            case MarqueePhase.InitialPause:
                _marqueePhase = MarqueePhase.Scrolling;
                _marqueeTimer.Interval = TimeSpan.FromMilliseconds(100);
                AdvanceMarquee();
                break;
            case MarqueePhase.Scrolling:
                AdvanceMarquee();
                if (_marqueeOffset == 0)
                {
                    _marqueePhase = MarqueePhase.EndPause;
                    _marqueeTimer.Interval = TimeSpan.FromSeconds(2);
                }
                break;
            case MarqueePhase.EndPause:
                _marqueePhase = MarqueePhase.Scrolling;
                _marqueeTimer.Interval = TimeSpan.FromMilliseconds(100);
                AdvanceMarquee();
                break;
        }
    }

    private void AdvanceMarquee()
    {
        _marqueeOffset = (_marqueeOffset + 1) % _marqueeFull.Length;
        CurrentTrackNameLabel.Content = WrapSlice(_marqueeFull, _marqueeOffset, _marqueeVisibleLength);
    }

    private static string WrapSlice(string text, int offset, int length)
    {
        if (text.Length == 0 || length <= 0)
            return string.Empty;
        length = Math.Min(length, text.Length);
        offset %= text.Length;
        if (offset + length <= text.Length)
            return text.Substring(offset, length);
        int tail = text.Length - offset;
        return string.Concat(text.AsSpan(offset), text.AsSpan(0, length - tail));
    }

    private int CountFittingChars(string text)
    {
        double maxWidth = CurrentTrackNameLabel.ActualWidth
            - CurrentTrackNameLabel.Padding.Left
            - CurrentTrackNameLabel.Padding.Right;
        if (maxWidth < 16)
            maxWidth = 380;

        var typeface = new Typeface(
            CurrentTrackNameLabel.FontFamily,
            CurrentTrackNameLabel.FontStyle,
            CurrentTrackNameLabel.FontWeight,
            CurrentTrackNameLabel.FontStretch);
        double dpi = VisualTreeHelper.GetDpi(CurrentTrackNameLabel).PixelsPerDip;

        int lo = 1, hi = text.Length, fit = 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            var formatted = new FormattedText(
                text[..mid],
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                CurrentTrackNameLabel.FontSize,
                Brushes.White,
                dpi);
            if (formatted.Width <= maxWidth)
            {
                fit = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return Math.Clamp(fit, 1, text.Length);
    }

    private void PlayButton_MouseUp(object sender, MouseButtonEventArgs e)
    {
        CancelPendingPlay();
        StopPreview();
        ToggleMainPlayback();
    }

    private void ToggleMainPlayback()
    {
        if (_aud.IsPlaying)
        {
            PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Play.png"), new());
            _aud.Pause();
            _trackListening.Stop();
        }
        else
        {
            _aud.Continue();
            if (_aud.IsPlaying)
            {
                _trackListening.Start();
                PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Stop.png"));
            }
        }
    }

    private void Slider_ValueChanged(float e)
    {
        if (!_isInternalUpdate && _aud.NowPlaying is not null && _aud.CurrentTrackDuration.HasValue)
            _aud.Seek(e * _aud.CurrentTrackDuration.Value.TotalSeconds);
    }

    private void BackButton_MouseUp(object sender, MouseButtonEventArgs e)
    {
        CancelPendingPlay();
        StopPreview();
        _aud.Previous(manual: true);
    }

    private void ForwardButton_MouseUp(object sender, MouseButtonEventArgs e)
    {
        CancelPendingPlay();
        StopPreview();
        _aud.Next(manual: true);
    }

    private void UpdateValue(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && TrackTimelineBar.ActualWidth > 0)
        {
            double pos = e.GetPosition(TrackTimelineBar).X;
            double width = Math.Max(0, Math.Min(pos, TrackTimelineBar.ActualWidth));

            PartProgress.Width = width;
            ThumbTransform.X = width;
            float finalValue = (float)(width / TrackTimelineBar.ActualWidth);
            Slider_ValueChanged(finalValue);
            UpdateElapsedLabel();
        }
    }
    private void Slider_SetValue(float value)
    {
        _isInternalUpdate = true;

        double width = value * TrackTimelineBar.ActualWidth;
        PartProgress.Width = width;
        ThumbTransform.X = width;
        _isInternalUpdate = false;
    }

    private void Slider_MouseDown(object s, MouseButtonEventArgs e) => UpdateValue(s, e);

    private void Slider_MouseMove(object s, MouseEventArgs e) => UpdateValue(s, e);

    private void TrackTimeline_SizeChanged(object sender, SizeChangedEventArgs e) => Slider_SetValue(_aud.Progress);

    private void UpdateElapsedLabel()
    {
        TrackElapsedLabel.Content = FormatPlaybackTime(_aud.CurrentTime);
    }

    private void UpdateDurationLabel()
    {
        TrackDurationLabel.Content = _aud.CurrentTrackDuration is TimeSpan dur
            ? FormatPlaybackTime(dur)
            : "0:00";
    }

    private void PlayTrack(TrackPosition track, TrackPlaylist? playlist = null, Guid? entryId = null, bool toggleCurrent = false)
    {
        CancelPendingPlay();
        if (!File.Exists(track.Path))
            return;

        StopPreview();
        if (toggleCurrent && TrackPaths.Equals(track.Path, _aud.NowPlaying) &&
            (entryId is null || (entryId == _aud.CurrentEntryId && ReferenceEquals(playlist, _playingPlaylist))))
        {
            ToggleMainPlayback();
            return;
        }
        if (!ReferenceEquals(_playingPlaylist, playlist))
        {
            _playingPlaylist = playlist;
            UpdatePlaybackList();
        }
        if (entryId is { } id)
            _aud.PlayPlaylistEntry(id);
        else
            _aud.PlaySpecificTrack(track.Path!, manual: true);
    }

    private float _volume = 0.75f;

    private void VolumeIcon_MouseEnter(object sender, MouseEventArgs e)
        => VolumePopup.IsOpen = true;

    private void VolumeIcon_MouseLeave(object sender, MouseEventArgs e)
    {
        Task.Delay(120).ContinueWith(_ => Dispatcher.InvokeAsync(() =>
        {
            if (!VolumePopupBorder.IsMouseOver)
                VolumePopup.IsOpen = false;
        }));
    }

    private void VolumePopup_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!VolumeIconPanel.IsMouseOver)
            VolumePopup.IsOpen = false;
    }

    private void VolumeSlider_MouseDown(object s, MouseButtonEventArgs e) => UpdateVolumeValue(s, e);
    private void VolumeSlider_MouseMove(object s, MouseEventArgs e) => UpdateVolumeValue(s, e);

    private void UpdateVolumeValue(object _, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;

        double height = VolumeSliderBar.ActualHeight;
        double clampedY = Math.Clamp(e.GetPosition(VolumeSliderBar).Y, 0, height);

        ApplyVolume((float)(1.0 - clampedY / height));
        _canvasSettings.Volume = _volume;
        _canvasSettings.Save();
    }

    private void ApplyVolume(float volume)
    {
        _volume = Math.Clamp(volume, 0f, 1f);
        _aud.Volume = _volume;
        SuggestionPreview.Volume = _volume;
        if (_ratingWindow is not null)
            _ratingWindow.PreviewVolume = _volume;
        if (_editorWindow is not null)
            _editorWindow.PreviewVolume = _volume;
        VolumeProgress.Height = _volume * VolumeSliderBar.Height;
        VolumeThumbTransform.Y = (1.0 - _volume) * VolumeSliderBar.Height - 6;
    }

    private void TopestModeButtonClicked(object sender, RoutedEventArgs e)
    {
        _topestMode = !_topestMode;
        MainWindowForm.Topmost = _topestMode;
        if (_topestMode)
        {
            MainWindowForm.WindowState = WindowState.Normal;
            _srcWindowSize = new((float)MainWindowForm.Width, (float)MainWindowForm.Height);
            TopestModeButton.Foreground = (Brush)FindResource("PlayerAccent");
            MainWindowForm.Width = 0;
            MainWindowForm.Height = 0;
        }
        else
        {
            TopestModeButton.ClearValue(Control.ForegroundProperty);
            MainWindowForm.Width = _srcWindowSize.X;
            MainWindowForm.Height = _srcWindowSize.Y;
        }
    }

    private void InitializeTray()
    {
        var trayMenu = (ContextMenu)FindResource("TrayContextMenu");
        _trayShowItem = trayMenu.Items.OfType<MenuItem>().FirstOrDefault(m => (string?)m.Header == "Show");
        _trayIcon = new TaskbarIcon
        {
            IconSource = new BitmapImage(new Uri("pack://application:,,,/Res/AgniaNew.ico")),
            ToolTipText = "Agnia",
            Visibility = Visibility.Visible,
            ContextMenu = trayMenu
        };

        _trayIcon.TrayMouseDoubleClick += (_, __) => RestoreFromTray();
    }

    private void TrayMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (_trayShowItem is not null)
            _trayShowItem.Visibility = IsVisible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void TrayShow_Click(object sender, RoutedEventArgs e) => RestoreFromTray();

    private void RestoreFromTray()
    {
        Show();
        ShowInTaskbar = true;
        WindowState = WindowState.Normal;
        Activate();
        PlayButton.Source = new BitmapImage(new Uri("pack://application:,,,/Res/" + (_aud.IsPlaying ? "Stop.png" : "Play.png")));
        if (_trayShowItem is not null)
            _trayShowItem.Visibility = Visibility.Collapsed;
    }

    private void TrayPlay_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingPlay();
        StopPreview();
        if (!_aud.IsPlaying)
        {
            if (_aud.NowPlaying != null)
                _aud.Continue();
            else if (_lastTrackPath != null)
                _aud.PlaySpecificTrack(_lastTrackPath);
            else if (TracksList.Count > 0)
            {
                var first = TracksList.FirstOrDefault(t => t.Path != null)?.Path;
                if (first != null)
                    _aud.PlaySpecificTrack(first);
            }
        }
        if (_aud.IsPlaying && !TrackPaths.Equals(_currentTrack?.Path, _aud.NowPlaying))
            SyncCurrentTrackUi(_aud.NowPlaying);
        if (_aud.IsPlaying)
        {
            _trackListening.Start();
            PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Stop.png"));
        }
    }

    private void TrayStop_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingPlay();
        StopPreview(resumePlayback: false);
        _aud.Pause();
        _trackListening.Stop();
        PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Play.png"), new());
    }

    private void TrayPrev_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingPlay();
        StopPreview();
        _aud.Previous(manual: true);
        PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Stop.png"), new());
    }

    private void TrayNext_Click(object sender, RoutedEventArgs e)
    {
        CancelPendingPlay();
        StopPreview();
        _aud.Next(manual: true);
        PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Stop.png"), new());
    }

    private void TrayExit_Click(object sender, RoutedEventArgs e)
    {
        _forceExit = true;
        _aud.Stop();
        _trayIcon?.Dispose();
        Close();
    }

    private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        CancelPendingPlay();
        CancelSimilarityPrompt(resumePreview: !_forceExit);
        SaveUiState();
        SaveTracklists();
        if (_forceExit)
        {
            _loadCts?.Cancel();
            TrackCache.Default.Upsert(TracksList);
            TrackCache.Default.Save();
            _playbackTimer.Stop();
            _trayIcon?.Dispose();
            _aud.Dispose();
            return;
        }
        if (_aud.IsPlaying)
        {
            e.Cancel = true;
            Hide();
            ShowInTaskbar = false;
            return;
        }
        TrackCache.Default.Upsert(TracksList);
        TrackCache.Default.Save();
        _playbackTimer.Stop();
        _trayIcon?.Dispose();
        _aud.Dispose();
    }
}
