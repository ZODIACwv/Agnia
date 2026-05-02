using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Agnia.Entities;

namespace Agnia;

public class TracksMap : UserControl
{
    private const double diameterMultiplier = 2;

    // Виртуальное пространство — позиции треков будут в этих координатах
    private const double VirtualWidth  = 1000;
    private const double VirtualHeight = 1000;
    private const double EllipseRadius = 5;

    // Два слоя: нижний — контент, верхний — прозрачная область для захвата мыши
    private readonly Canvas _innerCanvas = new() { Width = VirtualWidth, Height = VirtualHeight };
    private readonly Canvas _rootCanvas  = new() { Background = Brushes.Transparent };

    // Трансформы: сначала масштаб под размер контрола, поверх — зум и паннинг от пользователя
    private readonly ScaleTransform     _fitScale   = new();
    private readonly ScaleTransform     _userScale  = new(1, 1);
    private readonly TranslateTransform _userPan    = new();

    private Point _panOrigin;
    private bool  _isPanning;

    private TrackPosition[] _tracks = [];

    public TracksMap()
    {
        var transform = new TransformGroup();
        transform.Children.Add(_fitScale);    // базовое масштабирование под контрол
        transform.Children.Add(_userScale);   // зум от колёсика
        transform.Children.Add(_userPan);     // паннинг от перетаскивания

        _innerCanvas.RenderTransform = transform;
        _rootCanvas.Children.Add(_innerCanvas);
        Content = _rootCanvas;
        ClipToBounds = true;

        SizeChanged  += (_, _) => RecalculateFitScale();
        Loaded       += (_, _) => RecalculateFitScale();

        _rootCanvas.MouseWheel += OnMouseWheel;
        _rootCanvas.MouseDown  += OnMouseDown;
        _rootCanvas.MouseMove  += OnMouseMove;
        _rootCanvas.MouseUp    += OnMouseUp;
    }

    // ──────────────────────────────────────────────────────────────────
    // Публичный API
    // ──────────────────────────────────────────────────────────────────

    public void UpdateMap(List<TrackPosition> tracks)
    {
        _tracks = [.. tracks];
        RebuildEllipses();
    }

    // ──────────────────────────────────────────────────────────────────
    // Построение эллипсов
    // ──────────────────────────────────────────────────────────────────

    private void RebuildEllipses()
    {
        _innerCanvas.Children.Clear();

        foreach (var track in _tracks)
        {
            if (track.X is null || track.Y is null) continue;

            // Координаты центра в виртуальном пространстве
            double cx = track.X.Value * VirtualWidth;
            double cy = track.Y.Value * VirtualHeight;

            var ellipse = new Ellipse
            {
                Width   = EllipseRadius * 2,
                Height  = EllipseRadius * 2,
                Fill    = track.IsPlaying ? Brushes.LimeGreen : new SolidColorBrush(Color.FromRgb(0, 200, 220)),
                Cursor  = Cursors.Hand,
                ToolTip = BuildToolTip(track),
                Tag     = track,
            };

            // Подписываемся на смену IsPlaying чтобы перекрашивать без пересборки
            track.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TrackPosition.IsPlaying))
                    ellipse.Fill = track.IsPlaying
                        ? Brushes.LimeGreen
                        : new SolidColorBrush(Color.FromRgb(0, 200, 220));
            };

            Canvas.SetLeft(ellipse, cx - EllipseRadius);
            Canvas.SetTop (ellipse, cy - EllipseRadius);

            _innerCanvas.Children.Add(ellipse);
        }
    }

    private static ToolTip BuildToolTip(TrackPosition track)
    {
        var panel = new StackPanel { Margin = new Thickness(4) };

        if (track.Name is not null)
            panel.Children.Add(new TextBlock
            {
                Text       = track.Name,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
            });

        if (track.Tooltip is not null)
            panel.Children.Add(new TextBlock
            {
                Text       = track.Tooltip,
                Foreground = new SolidColorBrush(Color.FromRgb(180, 180, 180)),
                FontStyle  = FontStyles.Italic,
            });

        return new ToolTip
        {
            Content    = panel,
            Background = new SolidColorBrush(Color.FromRgb(30, 30, 30)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(80, 80, 80)),
        };
    }

    // ──────────────────────────────────────────────────────────────────
    // Масштабирование под размер контрола
    // ──────────────────────────────────────────────────────────────────

    private void RecalculateFitScale()
    {
        if (ActualWidth == 0 || ActualHeight == 0) return;

        double sx = ActualWidth  / VirtualWidth;
        double sy = ActualHeight / VirtualHeight;
        double s  = Math.Min(sx, sy);   // uniform fit

        _fitScale.ScaleX = s;
        _fitScale.ScaleY = s;

        // Центрируем виртуальный канвас
        _innerCanvas.Margin = new Thickness(
            (ActualWidth  - VirtualWidth  * s) / 2,
            (ActualHeight - VirtualHeight * s) / 2,
            0, 0);
    }

    // ──────────────────────────────────────────────────────────────────
    // Зум колёсиком (к точке курсора)
    // ──────────────────────────────────────────────────────────────────

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        const double zoomFactor = 1.15;
        const double minZoom    = 0.2;
        const double maxZoom    = 12.0;

        double delta = e.Delta > 0 ? zoomFactor : 1.0 / zoomFactor;

        double newScale = Math.Clamp(_userScale.ScaleX * delta, minZoom, maxZoom);
        double actual   = newScale / _userScale.ScaleX;

        Point pivot = e.GetPosition(_rootCanvas);

        _userPan.X = pivot.X - actual * (pivot.X - _userPan.X);
        _userPan.Y = pivot.Y - actual * (pivot.Y - _userPan.Y);

        _userScale.ScaleX = newScale;
        _userScale.ScaleY = newScale;

        UpdateEllipseSizes();

        e.Handled = true;
    }

    private void UpdateEllipseSizes()
    {
        double invScale = 1.0 / _userScale.ScaleX;
        double diameter = EllipseRadius * 2 * invScale * diameterMultiplier;
        double radiusV = EllipseRadius * invScale;

        foreach (UIElement child in _innerCanvas.Children)
        {
            if (child is not Ellipse ellipse || ellipse.Tag is not TrackPosition track) continue;
            if (track.X is null || track.Y is null) continue;

            ellipse.Width = diameter;
            ellipse.Height = diameter;

            double cx = track.X.Value * VirtualWidth;
            double cy = track.Y.Value * VirtualHeight;

            Canvas.SetLeft(ellipse, cx - radiusV);
            Canvas.SetTop(ellipse, cy - radiusV);
        }
    }

    // ──────────────────────────────────────────────────────────────────
    // Паннинг левой кнопкой мыши
    // ──────────────────────────────────────────────────────────────────

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        // Если клик попал прямо в эллипс — не начинаем паннинг
        if (e.OriginalSource is Ellipse) return;

        _isPanning  = true;
        _panOrigin  = e.GetPosition(_rootCanvas);
        _rootCanvas.CaptureMouse();
        _rootCanvas.Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning || e.LeftButton != MouseButtonState.Pressed) return;

        Point current = e.GetPosition(_rootCanvas);

        _userPan.X += current.X - _panOrigin.X;
        _userPan.Y += current.Y - _panOrigin.Y;

        _panOrigin = current;
        e.Handled  = true;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning) return;

        _isPanning = false;
        _rootCanvas.ReleaseMouseCapture();
        _rootCanvas.Cursor = Cursors.Arrow;
        e.Handled = true;
    }
}