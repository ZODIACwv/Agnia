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
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;

namespace Agnia;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    public ObservableCollection<TrackPosition> TracksList { get; init; } = [];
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
            bool wasFiltering = !string.IsNullOrEmpty(_searchQuery);
            _searchQuery = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SearchPlaceholderVisibility));
            TracksView.Refresh();
            UpdateCanvasFilter();
            if (wasFiltering && string.IsNullOrEmpty(_searchQuery))
                ScrollToPlayingTrack();
        }
    }
    private string _searchQuery = string.Empty;
    public Visibility SearchPlaceholderVisibility =>
        string.IsNullOrEmpty(_searchQuery) ? Visibility.Visible : Visibility.Collapsed;
    private readonly Clasterizer _ctr = new();
    private readonly AudioDispatcher _aud = new();
    private string? _workingDirectoryPath;
    private Thread? _updatingTracksThread;
    private CancellationTokenSource? _loadCts;
    private bool _isInternalUpdate = false;
    private const double MinPlaylistWidth = 200;
    private bool _resizingPlaylist;
    private double _playlistResizeStartX;
    private double _playlistResizeStartWidth;
    private byte _playlistNameCut = 18;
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
        TracksView = CollectionViewSource.GetDefaultView(TracksList);
        TracksView.Filter = MatchesSearch;

        InitializeComponent();

        DataContext = this;
        InitializeTray();
        CurrentTrackNameLabel.Content = "";
        MapOverlay.TrackClicked += PlayTrack;
        MapOverlay.TrackHovered += OnMapTrackHovered;
        ApplyCanvasSettingsToUi();
        _canvasSettingsReady = true;
        _aud.OnTrackChanged += (path) => Dispatcher.InvokeAsync(() => SyncCurrentTrackUi(path));

        Slider_SetValue(0);
        Task.Run(async () => {
            while (true)
            {
                if (_aud.IsPlaying)
                    await Dispatcher.InvokeAsync(UpdatePlaybackProgress);
                await Task.Delay(200);
            }
        });
    }

    private void OnWindowInitialized(object sender, EventArgs e)
    {
        string path = GetTracksCachePath();
        if (File.Exists(path))
        {
            string data = File.ReadAllText(path);
            var tempTracksList = JsonConvert.DeserializeObject<ObservableCollection<TrackPosition>>(data);
            TracksList.Clear();
            if (tempTracksList is not null)
            {
                foreach (var track in tempTracksList)
                    TracksList.Add(track);
                RenumberTracks();
                TrackCache.Default.Upsert(TracksList);
                TrackCache.Default.Save();
                _aud.SetPlaylist(TracksList.Select(t => t.Path).Where(p => p is not null)!);
                MapOverlay.UpdateMap([.. TracksList]);
                UpdateTrackNameCuts();
                UpdateCanvasFilter();
            }
        }

        string workingDirCache = GetWorkingDirectoryCachePath();
        if (File.Exists(workingDirCache))
        {
            string cachedDir = File.ReadAllText(workingDirCache).Trim();
            if (cachedDir.Length > 0 && Directory.Exists(cachedDir))
                _workingDirectoryPath = cachedDir;
        }
        ApplyVolume(_canvasSettings.Volume);
        ApplySavedPlaylistWidth();
    }

    private void StartTrackUpdate(bool reset, IReadOnlyList<string>? extraFiles = null, string? extraDirectory = null)
    {
        if (_updatingTracksThread is not null)
            return;

        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        CancellationToken token = _loadCts.Token;
        _updatingTracksThread = new(() => UpdateTracksData(reset, extraFiles, extraDirectory, token));
        _updatingTracksThread.Start();
    }

    private void UpdateTracksData(bool reset, IReadOnlyList<string>? extraFiles, string? extraDirectory, CancellationToken token)
    {
        if (reset)
            _aud.Stop();

        List<TrackPosition> tracks = [];
        Dispatcher.Invoke(() =>
        {
            NowLoading = string.Empty;
            MapOverlay.Visibility = Visibility.Hidden;
            if (reset)
            {
                ResetPlayerUi();
                SearchQuery = string.Empty;
            }
            else
            {
                tracks.AddRange(TracksList);
            }
            NowLoadingGrid.Visibility = Visibility.Visible;
        });

        int existingCount = tracks.Count;
        Debug.WriteLine(NowLoadingGrid.Visibility);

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
            if (!addedNew)
            {
                Dispatcher.Invoke(FinishLoadingUi);
                return;
            }

            Clasterizer.CalculateCoordinates(tracks);
            tracks = Clasterizer.NormalizePositions(tracks);
            tracks = Clasterizer.GetOrderedByDistanceTracks(tracks);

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
        string? playingPath = _currentTrack?.Path ?? _aud.NowPlaying;

        TracksList.Clear();
        foreach (var track in tracks)
            TracksList.Add(track);
        RenumberTracks();

        var paths = TracksList.Where(t => t.Path != null).Select(t => t.Path!).ToList();
        _aud.SetPlaylist(paths);

        TrackCache.Default.Upsert(tracks);
        SaveTracksCache();
        TracksView.Refresh();

        if (reset)
            ResetPlayerUi();
        else
        {
            SetPlayingTrack(playingPath);
            UpdateTimeLabels();
        }

        MapOverlay.UpdateMap(tracks);
        UpdateTrackNameCuts();
        UpdateCanvasFilter();
        FinishLoadingUi();
    }

    private void FinishLoadingUi()
    {
        MapOverlay.Visibility = Visibility.Visible;
        DirIcon.Source = new BitmapImage(new(@"pack://application:,,,/Res/Dir.png"));
        NowLoadingGrid.Visibility = Visibility.Hidden;
    }

    private void CancelLoading_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_loadCts is null || _loadCts.IsCancellationRequested)
            return;
        _loadCts.Cancel();
        NowLoading = "Cancelling";
    }

    private void AddTrack_MouseUp(object sender, MouseButtonEventArgs e)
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

    private void AddFolder_MouseUp(object sender, MouseButtonEventArgs e)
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

    private void PurgePlaylist_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_updatingTracksThread is not null)
            return;

        _aud.Stop();
        StopMarquee();
        TracksList.Clear();
        MapOverlay.UpdateMap([]);
        ResetPlayerUi();
        SearchQuery = string.Empty;
        SaveTracksCache();
    }

    private void SaveTracksCache()
    {
        string dirPath = GetCacheDirectory();
        if (!Directory.Exists(dirPath))
            Directory.CreateDirectory(dirPath);

        File.WriteAllText(GetTracksCachePath(), JsonConvert.SerializeObject(TracksList));
        File.WriteAllText(GetWorkingDirectoryCachePath(), _workingDirectoryPath ?? string.Empty);
        TrackCache.Default.Save();
    }

    private void ResetPlayerUi()
    {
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
    }

    private void SyncCurrentTrackUi(string? path)
    {
        _lastTrackPath = path;
        SetPlayingTrack(path);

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
    }

    private void UpdateTimeLabels()
    {
        UpdateElapsedLabel();
        UpdateDurationLabel();
    }

    private bool MatchesSearch(object obj)
    {
        if (obj is not TrackPosition track)
            return false;
        if (string.IsNullOrWhiteSpace(_searchQuery))
            return true;

        string query = _searchQuery.Trim();
        if (track.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
            return true;
        if (track.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
            return true;
        if (track.Tooltip?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
            return true;
        if (track.Path is not null)
        {
            string fileName = Path.GetFileNameWithoutExtension(track.Path);
            if (fileName.Contains(query, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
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
        MapOverlay.HideFilteredPoints = _canvasSettings.HideFilteredPoints;
        MapOverlay.PointSize = _canvasSettings.PointSize;
        PointSizeValueLabel.Text = $"{Math.Round(_canvasSettings.PointSize)}";
        UpdatePointSizeSliderVisual();
    }

    private void OnMapTrackHovered(TrackPosition? track)
    {
        if (CanvasSettingsPanel.Visibility == Visibility.Visible
            || !_canvasSettings.ShowNameOnHover
            || track is null)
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
        bool open = CanvasSettingsPanel.Visibility != Visibility.Visible;
        CanvasSettingsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        PointSizePopup.IsOpen = false;
        if (open)
            CanvasHoverNamePanel.Visibility = Visibility.Collapsed;
    }

    private void CanvasSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (!_canvasSettingsReady)
            return;
        _canvasSettings.HideFilteredPoints = HideFilteredPointsCheck.IsChecked == true;
        _canvasSettings.ShowNameOnHover = ShowNameOnHoverCheck.IsChecked == true;
        MapOverlay.HideFilteredPoints = _canvasSettings.HideFilteredPoints;
        _canvasSettings.Save();
        if (!_canvasSettings.ShowNameOnHover)
            CanvasHoverNamePanel.Visibility = Visibility.Collapsed;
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

    private static string GetCacheDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VaDa");

    private static string GetTracksCachePath() => Path.Combine(GetCacheDirectory(), "TracksListCached.txt");

    private static string GetWorkingDirectoryCachePath() => Path.Combine(GetCacheDirectory(), "WorkingDirectory.txt");

    private double SliderReserveWidth => Math.Max(0, MinWidth - MinPlaylistWidth);

    private double MaxPlaylistWidth =>
        Math.Max(MinPlaylistWidth, ActualWidth - SliderReserveWidth);

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged)
            ClampPlaylistWidth();
    }

    private void PlaylistResize_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;
        _resizingPlaylist = true;
        _playlistResizeStartX = e.GetPosition(this).X;
        _playlistResizeStartWidth = PlaylistColumn.ActualWidth;
        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    private void PlaylistResize_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_resizingPlaylist || e.LeftButton != MouseButtonState.Pressed)
            return;

        double dx = e.GetPosition(this).X - _playlistResizeStartX;
        SetPlaylistWidth(_playlistResizeStartWidth + dx);
        e.Handled = true;
    }

    private void PlaylistResize_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_resizingPlaylist)
            return;
        _resizingPlaylist = false;
        if (sender is UIElement el && el.IsMouseCaptured)
            el.ReleaseMouseCapture();
        SaveUiState();
        e.Handled = true;
    }

    private void ClampPlaylistWidth()
    {
        double current = PlaylistColumn.Width.IsAbsolute
            ? PlaylistColumn.Width.Value
            : PlaylistColumn.ActualWidth;
        SetPlaylistWidth(current);
    }

    private void SetPlaylistWidth(double width)
    {
        double clamped = Math.Clamp(width, MinPlaylistWidth, MaxPlaylistWidth);
        if (Math.Abs(PlaylistColumn.Width.Value - clamped) > 0.5 || !PlaylistColumn.Width.IsAbsolute)
            PlaylistColumn.Width = new GridLength(clamped);
        _canvasSettings.PlaylistWidth = clamped;
        UpdateTrackNameCuts(clamped);
    }

    private void ApplySavedPlaylistWidth()
    {
        double width = Math.Max(MinPlaylistWidth, _canvasSettings.PlaylistWidth);
        PlaylistColumn.Width = new GridLength(width);
        UpdateTrackNameCuts(width);
    }

    private void SaveUiState()
    {
        double width = PlaylistColumn.Width.IsAbsolute
            ? PlaylistColumn.Width.Value
            : PlaylistColumn.ActualWidth;
        _canvasSettings.PlaylistWidth = Math.Clamp(width, MinPlaylistWidth, MaxPlaylistWidth);
        _canvasSettings.Volume = Math.Clamp(_volume, 0f, 1f);
        _canvasSettings.Save();
    }

    private void UpdateTrackNameCuts(double? playlistWidth = null)
    {
        double width = playlistWidth ?? (PlaylistColumn.Width.IsAbsolute
            ? PlaylistColumn.Width.Value
            : MinPlaylistWidth);
        int chars = (int)Math.Round(18.0 * width / MinPlaylistWidth);
        byte cut = (byte)Math.Clamp(chars, 8, 200);
        _playlistNameCut = cut;

        foreach (var track in TracksList)
        {
            if (track.Path is null)
                continue;
            string next = Clasterizer.FormatTrackName(track.Path, true, cut);
            if (track.Name != next)
                track.Name = next;
        }
    }

    private void RenumberTracks()
    {
        for (int i = 0; i < TracksList.Count; i++)
            TracksList[i].Number = i + 1;
    }

    private void ScrollToPlayingTrack()
    {
        if (_currentTrack is null)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            if (_currentTrack is null)
                return;
            if (TracksItemsControl.ItemContainerGenerator.ContainerFromItem(_currentTrack) is FrameworkElement el)
                el.BringIntoView();
        }, DispatcherPriority.Background);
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
        _marqueeOffset = 0;
        CurrentTrackNameLabel.Content = name.Length <= _marqueeVisibleLength
            ? name
            : WrapSlice(name, 0, _marqueeVisibleLength);

        if (_marqueeVisibleLength >= name.Length)
            return;

        _marqueeFull = name + new string(' ', 10);

        _marqueePhase = MarqueePhase.InitialPause;
        _marqueeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _marqueeTimer.Tick += OnMarqueeTick;
        _marqueeTimer.Start();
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
        if (_aud.IsPlaying)
        {
            PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Play.png"), new());
            _aud.Pause();
        }
        else
        {
            PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Stop.png"), new());
            _aud.Continue();
            SyncCurrentTrackUi(_aud.NowPlaying);
        }
    }

    private void Slider_ValueChanged(float e)
    {
        if (!_isInternalUpdate && _aud.NowPlaying is not null && _aud.CurrentTrackDuration.HasValue)
            _aud.Seek(e * _aud.CurrentTrackDuration.Value.TotalSeconds);
    }

    private void BackButton_MouseUp(object sender, MouseButtonEventArgs e) => _aud.Previous();
    private void ForwardButton_MouseUp(object sender, MouseButtonEventArgs e) => _aud.Next();

    private void UpdateValue(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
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

    private void TrackItem_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement el && el.DataContext is TrackPosition track)
            PlayTrack(track);
    }

    private void PlayTrack(TrackPosition track)
    {
        if (track.Path is null)
            return;

        _aud.PlaySpecificTrack(track.Path);
        UpdateTimeLabels();
        PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Stop.png"));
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

        _volume = (float)(1.0 - clampedY / height);
        VolumeProgress.Height = _volume * height;
        VolumeThumbTransform.Y = clampedY - 6;

        _aud.Volume = _volume;
        _canvasSettings.Volume = _volume;
        _canvasSettings.Save();
    }

    private void ApplyVolume(float volume, double sliderHeight = 80)
    {
        _volume = Math.Clamp(volume, 0f, 1f);
        _aud.Volume = _volume;
        VolumeProgress.Height = _volume * sliderHeight;
        VolumeThumbTransform.Y = (1.0 - _volume) * sliderHeight - 6;
    }

    private void TopestModeButtonClicked(object sender, MouseButtonEventArgs e)
    {
        _topestMode = !_topestMode;
        MainWindowForm.Topmost = _topestMode;
        if (_topestMode)
        {
            MainWindowForm.WindowState = WindowState.Normal;
            _srcWindowSize = new((float)MainWindowForm.Width, (float)MainWindowForm.Height);
            TopestModeButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/TopmostHighlighted.png"));
            MainWindowForm.Width = 0;
            MainWindowForm.Height = 0;
        }
        else
        {
            TopestModeButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Topmost.png"));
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
        PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Stop.png"), new());
    }

    private void TrayStop_Click(object sender, RoutedEventArgs e)
    {
        _aud.Pause();
        PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Play.png"), new());
    }

    private void TrayPrev_Click(object sender, RoutedEventArgs e)
    {
        _aud.Previous();
        PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Stop.png"), new());
    }

    private void TrayNext_Click(object sender, RoutedEventArgs e)
    {
        _aud.Next();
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
        SaveUiState();
        if (_forceExit)
        {
            _loadCts?.Cancel();
            TrackCache.Default.Upsert(TracksList);
            TrackCache.Default.Save();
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
        _trayIcon?.Dispose();
        _aud.Dispose();
    }
}
