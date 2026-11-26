using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Agnia.Core;
using Agnia.Entities;

namespace Agnia;

public class TracksMap : UserControl
{
    private const double VirtualWidth  = 1000;
    private const double VirtualHeight = 1000;
    private const double DragThreshold = 4;
    private const double MinimumPointHitRadius = 4;
    private const double FilteredOpacity = 0.12;

    private readonly Canvas _innerCanvas = new() { Width = VirtualWidth, Height = VirtualHeight };
    private readonly Canvas _rootCanvas  = new() { Background = Brushes.Transparent };

    private readonly ScaleTransform     _fitScale   = new();
    private readonly ScaleTransform     _userScale  = new(1, 1);
    private readonly TranslateTransform _userPan    = new();

    private Point _panOrigin;
    private bool  _isPointerDown;
    private bool  _didPan;
    private TrackPosition? _pressedTrack;
    private TrackPosition? _hoveredTrack;

    private double _pointSize = 12;
    private bool _hideFilteredPoints;

    public event Action<TrackPosition>? TrackClicked;
    public event Action<TrackPosition?>? TrackHovered;
    internal TrackPosition? HoveredTrack => _hoveredTrack;

    private TrackPosition[] _tracks = [];
    private readonly List<(TrackPosition Track, PropertyChangedEventHandler Handler)> _playSubscriptions = [];

    public double PointSize
    {
        get => _pointSize;
        set
        {
            _pointSize = Math.Clamp(value, 4, 24);
            UpdateEllipseSizes();
        }
    }

    public bool HideFilteredPoints
    {
        get => _hideFilteredPoints;
        set
        {
            _hideFilteredPoints = value;
            RefreshPointAppearance();
        }
    }

    public TracksMap()
    {
        var transform = new TransformGroup();
        transform.Children.Add(_fitScale);
        transform.Children.Add(_userScale);
        transform.Children.Add(_userPan);

        _innerCanvas.RenderTransform = transform;
        _rootCanvas.Children.Add(_innerCanvas);
        Content = _rootCanvas;
        ClipToBounds = true;

        SizeChanged  += (_, _) => { RecalculateFitScale(); UpdateEllipseSizes(); };
        Loaded       += (_, _) => { RecalculateFitScale(); UpdateEllipseSizes(); };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                SetHovered(null);
                return;
            }
            RecalculateFitScale();
            UpdateEllipseSizes();
            Dispatcher.BeginInvoke(() =>
            {
                RecalculateFitScale();
                UpdateEllipseSizes();
                RefreshHover();
            }, DispatcherPriority.Loaded);
        };

        _rootCanvas.MouseWheel += OnMouseWheel;
        _rootCanvas.MouseDown  += OnMouseDown;
        _rootCanvas.AddHandler(Mouse.MouseMoveEvent, new MouseEventHandler(OnMouseMove), handledEventsToo: true);
        _rootCanvas.MouseEnter += (_, _) => RefreshHover();
        _rootCanvas.MouseUp    += OnMouseUp;
        _rootCanvas.MouseLeave += (_, _) => SetHovered(null);
        _rootCanvas.LostMouseCapture += (_, _) =>
        {
            ResetPointerDrag();
            RefreshHover();
        };
    }

    public void UpdateMap(List<TrackPosition> tracks)
    {
        _tracks = [.. tracks];
        RebuildEllipses();
        RecalculateFitScale();
        UpdateEllipseSizes();
        Dispatcher.BeginInvoke(() =>
        {
            RecalculateFitScale();
            UpdateEllipseSizes();
            RefreshHover();
        }, DispatcherPriority.Loaded);
    }

    public void RefreshPointAppearance()
    {
        foreach (UIElement child in _innerCanvas.Children)
        {
            if (child is Ellipse ellipse && ellipse.Tag is TrackPosition track)
                ApplyAppearance(ellipse, track);
        }
    }

    private void RebuildEllipses()
    {
        UnsubscribePlayHandlers();
        _innerCanvas.Children.Clear();
        SetHovered(null);

        foreach (var track in _tracks)
        {
            if (track.X is null || track.Y is null) continue;

            double cx = track.X.Value * VirtualWidth;
            double cy = track.Y.Value * VirtualHeight;
            double radius = _pointSize / 2;

            var ellipse = new Ellipse
            {
                Width   = _pointSize,
                Height  = _pointSize,
                Cursor  = Cursors.Hand,
                Tag     = track,
            };
            ApplyAppearance(ellipse, track);

            PropertyChangedEventHandler handler = (_, e) =>
            {
                if (e.PropertyName is nameof(TrackPosition.IsPlaying)
                    or nameof(TrackPosition.IsFilteredOut))
                    ApplyAppearance(ellipse, track);
            };
            track.PropertyChanged += handler;
            _playSubscriptions.Add((track, handler));

            Canvas.SetLeft(ellipse, cx - radius);
            Canvas.SetTop (ellipse, cy - radius);
            _innerCanvas.Children.Add(ellipse);
        }

        UpdateEllipseSizes();
    }

    private void ApplyAppearance(Ellipse ellipse, TrackPosition track)
    {
        bool filtered = track.IsFilteredOut && !track.IsPlaying;
        ellipse.Visibility = filtered && _hideFilteredPoints
            ? Visibility.Collapsed
            : Visibility.Visible;
        ellipse.Opacity = filtered ? FilteredOpacity : 1;
        ellipse.Fill = PlayingBrush(track.IsPlaying);
        Panel.SetZIndex(ellipse, track.IsPlaying ? 1 : 0);
    }

    private void UnsubscribePlayHandlers()
    {
        foreach (var (track, handler) in _playSubscriptions)
            track.PropertyChanged -= handler;
        _playSubscriptions.Clear();
    }

    private static readonly Brush TrackPoint = MakePointBrush("#00C8DC");
    private static readonly Brush PlayingPoint = MakePointBrush("#1DB954");

    private static Brush PlayingBrush(bool isPlaying) => isPlaying ? PlayingPoint : TrackPoint;

    private static Brush MakePointBrush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    private void RecalculateFitScale()
    {
        if (ActualWidth == 0 || ActualHeight == 0) return;

        double sx = ActualWidth  / VirtualWidth;
        double sy = ActualHeight / VirtualHeight;
        double s  = Math.Min(sx, sy);

        _fitScale.ScaleX = s;
        _fitScale.ScaleY = s;

        _innerCanvas.Margin = new Thickness(
            (ActualWidth  - VirtualWidth  * s) / 2,
            (ActualHeight - VirtualHeight * s) / 2,
            0, 0);
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        const double zoomFactor = 1.15;
        const double minZoom    = 0.2;
        const double maxZoom    = 12.0;

        Point mouseOnRoot = e.GetPosition(_rootCanvas);
        Point local = e.GetPosition(_innerCanvas);

        double delta = e.Delta > 0 ? zoomFactor : 1.0 / zoomFactor;
        double newScale = Math.Clamp(_userScale.ScaleX * delta, minZoom, maxZoom);
        if (Math.Abs(newScale - _userScale.ScaleX) < 1e-6)
        {
            e.Handled = true;
            return;
        }

        _userScale.ScaleX = newScale;
        _userScale.ScaleY = newScale;
        UpdateEllipseSizes();

        Point localOnRoot = _innerCanvas.TranslatePoint(local, _rootCanvas);
        _userPan.X += mouseOnRoot.X - localOnRoot.X;
        _userPan.Y += mouseOnRoot.Y - localOnRoot.Y;
        RefreshHover();

        e.Handled = true;
    }

    private void UpdateEllipseSizes()
    {
        double invScale = 1.0 / Math.Max(_userScale.ScaleX, 0.001);
        double diameter = _pointSize * invScale;
        double radius = diameter / 2.0;

        foreach (UIElement child in _innerCanvas.Children)
        {
            if (child is not Ellipse ellipse || ellipse.Tag is not TrackPosition track) continue;
            if (track.X is null || track.Y is null) continue;

            ellipse.Width = diameter;
            ellipse.Height = diameter;

            double cx = track.X.Value * VirtualWidth;
            double cy = track.Y.Value * VirtualHeight;

            Canvas.SetLeft(ellipse, cx - radius);
            Canvas.SetTop(ellipse, cy - radius);
        }
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        _isPointerDown = true;
        _didPan = false;
        _panOrigin = e.GetPosition(_rootCanvas);
        _pressedTrack = TrackAt(_panOrigin);
        if (!_rootCanvas.CaptureMouse())
            ResetPointerDrag();
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPointerDown)
        {
            SetHovered(TrackAt(e.GetPosition(_rootCanvas)));
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            ResetPointerDrag();
            _rootCanvas.ReleaseMouseCapture();
            RefreshHover();
            return;
        }

        Point current = e.GetPosition(_rootCanvas);
        if (!_didPan)
        {
            double dx = current.X - _panOrigin.X;
            double dy = current.Y - _panOrigin.Y;
            if (dx * dx + dy * dy < DragThreshold * DragThreshold)
                return;

            _didPan = true;
            _rootCanvas.Cursor = Cursors.SizeAll;
            SetHovered(null);
        }

        _userPan.X += current.X - _panOrigin.X;
        _userPan.Y += current.Y - _panOrigin.Y;
        _panOrigin = current;
        e.Handled = true;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPointerDown || e.ChangedButton != MouseButton.Left) return;

        bool playPressed = !_didPan && _pressedTrack is not null;
        TrackPosition? track = _pressedTrack;

        ResetPointerDrag();
        _rootCanvas.ReleaseMouseCapture();
        RefreshHover();
        e.Handled = true;

        if (playPressed && track is not null)
            TrackClicked?.Invoke(track);
    }

    private void ResetPointerDrag()
    {
        _isPointerDown = _didPan = false;
        _pressedTrack = null;
        _rootCanvas.Cursor = null;
    }

    private void RefreshHover()
    {
        if (!_isPointerDown)
            SetHovered(_rootCanvas.IsMouseOver ? TrackAt(Mouse.GetPosition(_rootCanvas)) : null);
    }

    private TrackPosition? TrackAt(Point pointer)
    {
        if (!new Rect(_rootCanvas.RenderSize).Contains(pointer))
            return null;
        if (_rootCanvas.InputHitTest(pointer) is Ellipse { Tag: TrackPosition hit })
            return hit;

        Point local = _rootCanvas.TranslatePoint(pointer, _innerCanvas);
        double scale = Math.Max(0.001, _fitScale.ScaleX * _userScale.ScaleX);
        double threshold = MinimumPointHitRadius / scale;
        double closest = threshold * threshold;
        TrackPosition? nearby = null;
        foreach (var child in _innerCanvas.Children)
        {
            if (child is not Ellipse { Visibility: Visibility.Visible, Tag: TrackPosition { X: { } x, Y: { } y } track })
                continue;
            double dx = local.X - x * VirtualWidth;
            double dy = local.Y - y * VirtualHeight;
            double distance = dx * dx + dy * dy;
            if (distance < closest)
                (nearby, closest) = (track, distance);
        }
        return nearby;
    }

    private void SetHovered(TrackPosition? track)
    {
        if (ReferenceEquals(_hoveredTrack, track))
            return;
        _hoveredTrack = track;
        TrackHovered?.Invoke(track);
    }
}
