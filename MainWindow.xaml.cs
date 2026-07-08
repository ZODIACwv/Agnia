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
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;

namespace Agnia;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    public ObservableCollection<TrackPosition> TracksList { get; init; } = [];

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
    private readonly Clasterizer _ctr = new();
    private readonly AudioDispatcher _aud = new();
    private string? _workingDirectoryPath;
    private Thread? _updatingTracksThread;
    private bool _isInternalUpdate = false;
    private bool _topestMode = false;
    private Vector2 _srcWindowSize = new(0, 0);
    private TaskbarIcon? _trayIcon;
    private bool _forceExit;
    private string? _lastTrackPath;
    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public MainWindow()
    {
        InitializeComponent();

        DataContext = this;
        InitializeTray();
        CurrentTrackNameLabel.Content = "";
        _aud.OnTrackChanged += (path) => Dispatcher.InvokeAsync(() => {
            UpdateDurationLabel();
            _lastTrackPath = path;
            if (_currentTrack is not null)
                _currentTrack.IsPlaying = false;
            _currentTrack = TracksList.FirstOrDefault(t => t.Path == path);
            if (_currentTrack is not null)
            {
                _currentTrack.IsPlaying = true;
                CurrentTrackNameLabel.Content = Clasterizer.FormatTrackName(_currentTrack.Path ?? "", false);
            }
        });

        Slider_SetValue(0);
        Task.Run(async () => {
            while (true)
            {
                if (_aud.IsPlaying)
                    await Dispatcher.InvokeAsync(() => Slider_SetValue((float)_aud.Progress));
                await Task.Delay(200);
            }
        });
    }

    private void OnWindowInitialized(object sender, EventArgs e)
    {
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VaDa",
            "TracksListCached.txt"
        );
        if (File.Exists(path))
        {
            string data = File.ReadAllText(path);
            var tempTracksList = JsonConvert.DeserializeObject<ObservableCollection<TrackPosition>>(data);
            TracksList.Clear();
            if (tempTracksList is null) return;
            foreach (var track in tempTracksList)
                TracksList.Add(track);
            _aud.SetPlaylist(TracksList.Select(t => t.Path).Where(p => p is not null)!);
            MapOverlay.UpdateMap([.. TracksList]);
        }
        ManuallySetVolumeValueToMaximum(80);
    }

    private void UpdateTracksData()
    {
        _aud.Stop();
        Dispatcher.Invoke(() =>
        {
            NowLoading = string.Empty;
            MapOverlay.UpdateMap([]);
            NowLoadingGrid.Visibility = Visibility.Visible;
        });

        List<TrackPosition>? tracks = [];
        Debug.WriteLine(NowLoadingGrid.Visibility);
        foreach (var track in _ctr.ProcessDirectory(_workingDirectoryPath))
        {
            Dispatcher.Invoke(() => NowLoading = track.Path ?? "???");
            tracks.Add(track);
        }
        tracks = Clasterizer.NormalizePositions(tracks);
        tracks = Clasterizer.GetOrderedByDistanceTracks(tracks);

        Dispatcher.Invoke(() =>
        {
            TracksList.Clear();
            foreach (var track in tracks)
                TracksList.Add(track);

            var paths = TracksList.Where(t => t.Path != null).Select(t => t.Path!).ToList();
            _aud.SetPlaylist(paths);

            string cachedTracks = JsonConvert.SerializeObject(TracksList);
            string dirPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VaDa"
            );
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VaDa",
                "TracksListCached.txt"
            );
            if (!Directory.Exists(dirPath))
                Directory.CreateDirectory(dirPath);
            File.WriteAllText(path, cachedTracks);

            DirIcon.Source = new BitmapImage(new(@"pack://application:,,,/Res/Dir.png"));
            UpdateDurationLabel();
            if (tracks is not null)
                MapOverlay.UpdateMap(tracks);
            NowLoadingGrid.Visibility = Visibility.Hidden;
        });

        _updatingTracksThread = null;
    }

    private void OpenChangeWorkingDirectoryDialog(object sender, MouseButtonEventArgs e)
    {
        if (_updatingTracksThread is not null) return;
        DirIcon ??= (Image)FindName("DirIcon");
        DirIcon.Source = new BitmapImage(new(@"pack://application:,,,/Res/LoadingCircle.png"), new());
        var dialog = new OpenFolderDialog()
        {
            Title = "Select playlist folder"
        };
        if (dialog.ShowDialog() == true)
        {
            _workingDirectoryPath = dialog.FolderName;
            _updatingTracksThread = new(UpdateTracksData);
            _updatingTracksThread.Start();
        }
        else
            DirIcon.Source = new BitmapImage(new(@"pack://application:,,,/Res/Dir.png"), new());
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
            UpdateDurationLabel();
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

    private void UpdateDurationLabel()
    {

        if (_aud.CurrentTrackDuration is not null)
        {
            TimeSpan dur = _aud.CurrentTrackDuration.Value;
            TrackDurationLabel.Content = string.Join(':', Math.Floor(dur.TotalMinutes), dur.Seconds > 9 ? dur.Seconds : "0" + dur.Seconds);
        }
    }

    private void TrackItem_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement el && el.DataContext is TrackPosition track)
        {
            if (track.Path is not null)
                _aud.PlaySpecificTrack(track.Path);

            UpdateDurationLabel();
            PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Stop.png"));
        }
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
    }

    private void ManuallySetVolumeValueToMaximum(double height = 80)
    {
        VolumeProgress.Height = height;
        VolumeThumbTransform.Y = -6;
        _aud.Volume = 1;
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
        _trayIcon = new TaskbarIcon
        {
            IconSource = new BitmapImage(new Uri("pack://application:,,,/Res/Icon.png")),
            ToolTipText = "Agnia",
            Visibility = Visibility.Visible
        };

        var playItem = new MenuItem { Header = "Play" };
        playItem.Click += (_, __) =>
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
        };

        var stopItem = new MenuItem { Header = "Stop" };
        stopItem.Click += (_, __) =>
        {
            _aud.Pause();
            PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Play.png"), new());
        };

        var prevItem = new MenuItem { Header = "Previous" };
        prevItem.Click += (_, __) =>
        {
            _aud.Previous();
            PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Stop.png"), new());
        };

        var nextItem = new MenuItem { Header = "Next" };
        nextItem.Click += (_, __) =>
        {
            _aud.Next();
            PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/Stop.png"), new());
        };

        var exitItem = new MenuItem { Header = "Exit" };
        exitItem.Click += (_, __) =>
        {
            _forceExit = true;
            _aud.Stop();
            _trayIcon?.Dispose();
            Close();
        };

        _trayIcon.ContextMenu = new ContextMenu { Items = { playItem, stopItem, prevItem, nextItem, exitItem } };

        _trayIcon.TrayMouseDoubleClick += (_, __) =>
        {
            Show();
            ShowInTaskbar = true;
            WindowState = WindowState.Normal;
            Activate();
            PlayButton.Source = new BitmapImage(new(@"pack://application:,,,/Res/" + (_aud.IsPlaying ? "Stop.png" : "Play.png")), new());
        };
    }

    private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_forceExit)
        {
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
        _trayIcon?.Dispose();
        _aud.Dispose();
    }
}
