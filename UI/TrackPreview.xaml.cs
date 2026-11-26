using Agnia.Core;
using Agnia.Entities;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Agnia;

public partial class TrackPreview : UserControl
{
    private sealed record Source(string Name, string Path);
    private static readonly BitmapImage PlayIcon = LoadIcon("Play");
    private static readonly BitmapImage PauseIcon = LoadIcon("Stop");
    private const double TimelineInset = 4.5;
    private readonly DispatcherTimer _timer;
    private string? _path;
    private MediaPlayer? _player;
    private double _duration;
    private double _start;
    private double _end = 1;
    private bool _isPlaying;
    private bool _playWhenReady;
    private bool _updatingPosition;
    private float _volume = 1f;

    internal event Action<bool>? ActiveChanged;
    internal event Action? ExcerptChanged;
    internal (double Start, double End)? Excerpt => _duration > 0 ? (_start * _duration, _end * _duration) : null;

    internal float Volume
    {
        set
        {
            _volume = value;
            if (_player is not null)
                _player.Volume = value;
        }
    }

    public TrackPreview()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => UpdatePosition();
        Unloaded += (_, _) => Stop();
    }

    private static BitmapImage LoadIcon(string name)
    {
        var icon = new BitmapImage(new Uri($"pack://application:,,,/Res/{name}.png"));
        icon.Freeze();
        return icon;
    }

    internal void SetSingleTrack(TrackPosition? track, bool preserveRange = false)
    {
        Sources.Visibility = Visibility.Collapsed;
        SetSource(track?.Path, preserveRange);
    }

    internal void SetTracks(TrackPosition reference, TrackPosition candidate, bool selectCandidate)
    {
        Sources.Visibility = Visibility.Visible;
        var choices = new[]
        {
            new Source($"Reference · {Clasterizer.FormatTrackName(reference.Path!, false)}", reference.Path!),
            new Source($"Candidate · {Clasterizer.FormatTrackName(candidate.Path!, false)}", candidate.Path!)
        };
        Sources.ItemsSource = choices;
        Sources.SelectedIndex = selectCandidate ? 1 : 0;
    }

    private void Sources_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        SetSource((Sources.SelectedItem as Source)?.Path);

    private void SetSource(string? path, bool preserveRange = false)
    {
        if (string.Equals(_path, path, StringComparison.Ordinal))
        {
            if (preserveRange && path is not null && _player is null)
                OpenPreview(playWhenReady: false);
            return;
        }
        Stop();
        _path = path;
        if (!preserveRange)
        {
            _start = 0;
            _end = 1;
        }
        PreviewStatus.Text = string.Empty;
        PlayPreview.IsEnabled = path is not null;
        if (path is not null)
            OpenPreview(playWhenReady: false);
    }

    private void OpenPreview(bool playWhenReady)
    {
        if (_path is not { } path || !File.Exists(path))
        {
            PreviewStatus.Text = "File missing";
            return;
        }

        _playWhenReady = playWhenReady;
        var player = new MediaPlayer { Volume = _volume };
        _player = player;
        player.MediaOpened += (_, _) =>
        {
            if (!ReferenceEquals(player, _player))
                return;
            if (!player.NaturalDuration.HasTimeSpan || player.NaturalDuration.TimeSpan.TotalSeconds <= 0)
            {
                Stop("Preview unavailable");
                return;
            }

            _duration = player.NaturalDuration.TimeSpan.TotalSeconds;
            PreviewPosition.IsEnabled = true;
            RangeHandles.Visibility = RangeLine.Visibility = Visibility.Visible;
            SetPosition(_start, seek: true);
            UpdateRangeHandles();
            ExcerptChanged?.Invoke();
            if (_playWhenReady)
                Play();
        };
        player.MediaEnded += (_, _) =>
        {
            if (ReferenceEquals(player, _player) && _isPlaying)
                PauseAtEnd();
        };
        player.MediaFailed += (_, _) =>
        {
            if (ReferenceEquals(player, _player))
                Stop("Preview unavailable");
        };
        PreviewStatus.Text = "Opening…";
        try
        {
            player.Open(new Uri(Path.GetFullPath(path)));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            Stop("Preview unavailable");
        }
    }

    private void PlayPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_isPlaying)
            SetPlaying(false);
        else if (_player is null)
            OpenPreview(playWhenReady: true);
        else if (_duration == 0)
            _playWhenReady = !_playWhenReady;
        else
            Play();
    }

    private void Play()
    {
        _playWhenReady = false;
        if (PreviewPosition.Value < _start || PreviewPosition.Value >= _end)
            SetPosition(_start, seek: true);
        SetPlaying(true);
    }

    private void SetPlaying(bool active)
    {
        if (_isPlaying == active)
            return;
        _isPlaying = active;
        if (active)
        {
            ActiveChanged?.Invoke(true);
            _player?.Play();
            _timer.Start();
        }
        else
        {
            _timer.Stop();
            _player?.Pause();
            ActiveChanged?.Invoke(false);
        }
        PlayPreviewIcon.Source = active ? PauseIcon : PlayIcon;
        PlayPreview.ToolTip = active ? "Pause preview" : "Play preview";
        AutomationProperties.SetName(PlayPreview, (string)PlayPreview.ToolTip);
    }

    internal void Stop(string? status = null)
    {
        SetPlaying(false);
        var player = _player;
        _player = null;
        player?.Close();
        _playWhenReady = false;
        _duration = 0;
        PreviewPosition.IsEnabled = false;
        RangeHandles.Visibility = RangeLine.Visibility = Visibility.Hidden;
        SetPosition(0, seek: false);
        PreviewStatus.Text = status ?? string.Empty;
        ExcerptChanged?.Invoke();
    }

    internal void Pause() => SetPlaying(false);

    private void UpdatePosition()
    {
        if (_player is not { } player || _duration <= 0)
            return;
        double position = player.Position.TotalSeconds / _duration;
        if (position >= _end)
            PauseAtEnd();
        else
            SetPosition(position, seek: false);
    }

    private void PauseAtEnd()
    {
        SetPlaying(false);
        SetPosition(_end, seek: true);
    }

    private void SetPosition(double ratio, bool seek)
    {
        _updatingPosition = true;
        PreviewPosition.Value = ratio;
        _updatingPosition = false;
        if (seek && _player is { } player)
            player.Position = TimeSpan.FromSeconds(ratio * _duration);
        if (_duration > 0)
            PreviewStatus.Text = $"{Format(ratio * _duration)} / {Format(_duration)}";
    }

    private void PreviewPosition_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_updatingPosition && _duration > 0)
            SetPosition(Math.Clamp(e.NewValue, _start, _end), seek: true);
    }

    private double TimelineLength => Math.Max(1, PreviewTimeline.ActualWidth - TimelineInset * 2);

    private void RangeHandle_Dragged(object sender, DragDeltaEventArgs e)
    {
        double position = (Mouse.GetPosition(PreviewTimeline).X - TimelineInset) / TimelineLength;
        SetRangeBoundary(sender == RangeStart, position);
    }

    private void RangeHandle_KeyDown(object sender, KeyEventArgs e)
    {
        if (_duration <= 0 || e.Key is not (Key.Left or Key.Right))
            return;
        bool start = sender == RangeStart;
        SetRangeBoundary(start, (start ? _start : _end) + (e.Key == Key.Left ? -1 : 1) / _duration);
        e.Handled = true;
    }

    private void SetRangeBoundary(bool start, double position)
    {
        if (_duration <= 0)
            return;
        double gap = Math.Min(0.5, Math.Max(8 / TimelineLength, 0.10 / _duration));
        if (start)
            _start = Math.Clamp(position, 0, Math.Max(0, _end - gap));
        else
            _end = Math.Clamp(position, Math.Min(1, _start + gap), 1);

        double playhead = PreviewPosition.Value;
        if (playhead < _start || playhead >= _end)
            SetPosition(_start, seek: true);
        UpdateRangeHandles();
        ExcerptChanged?.Invoke();
    }

    private void PreviewTimeline_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateRangeHandles();

    private void UpdateRangeHandles()
    {
        double left = TimelineInset + _start * TimelineLength;
        double right = TimelineInset + _end * TimelineLength;
        Canvas.SetLeft(RangeStart, left - RangeStart.Width / 2);
        Canvas.SetLeft(RangeEnd, right - RangeEnd.Width / 2);
        Canvas.SetLeft(RangeHighlight, left);
        RangeHighlight.Width = right - left;
        RangeStart.ToolTip = $"Excerpt start · {Format(_start * _duration)}";
        RangeEnd.ToolTip = $"Excerpt end · {Format(_end * _duration)}";
    }

    private static string Format(double seconds) => $"{(long)(seconds / 60)}:{(int)seconds % 60:D2}";
}
