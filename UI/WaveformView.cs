using Agnia.Core;
using System.Windows;
using System.Windows.Media;

namespace Agnia;

public sealed class WaveformView : FrameworkElement
{
    private static readonly Brush Fill = Gradient(0x24, 0xA8);
    private static readonly Pen Outline = new(Gradient(0x3B, 0xC8), 0.9);
    private float[] _levels = [];
    private bool _bars;

    internal void Update(float[]? levels, bool bars)
    {
        _levels = levels ?? [];
        _bars = bars;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (_levels.Length < 2 || width < 2 || height < 2)
            return;

        if (_bars)
        {
            int count = Math.Clamp((int)(width / 5), 1, _levels.Length);
            double step = width / count;
            for (int i = 0; i < count; i++)
            {
                float level = 0;
                for (int bin = i * _levels.Length / count; bin < (i + 1) * _levels.Length / count; bin++)
                    level = Math.Max(level, _levels[bin]);
                double size = height * level;
                if (size > 0)
                    dc.DrawRoundedRectangle(Fill, null, new Rect(i * step, height - size, Math.Max(1, step - 1.5), size), 1, 1);
            }
            return;
        }

        var wave = new StreamGeometry();
        double spacing = width / (_levels.Length - 1);
        double Y(float value) => (1f - value) * height;
        using (var context = wave.Open())
        {
            context.BeginFigure(new Point(0, height), isFilled: true, isClosed: true);
            context.LineTo(new Point(0, Y(_levels[0])), isStroked: false, isSmoothJoin: false);
            for (int i = 0; i + 1 < _levels.Length; i++)
            {
                var (first, second) = TimelineWaveform.BezierHeights(_levels, i);
                context.BezierTo(new Point((i + 1d / 3) * spacing, Y(first)),
                    new Point((i + 2d / 3) * spacing, Y(second)), new Point((i + 1) * spacing, Y(_levels[i + 1])),
                    isStroked: true, isSmoothJoin: true);
            }
            context.LineTo(new Point(width, height), isStroked: false, isSmoothJoin: false);
        }
        dc.DrawGeometry(Fill, Outline, wave);
    }

    private static Brush Gradient(byte top, byte bottom)
    {
        var brush = new LinearGradientBrush(Color.FromArgb(top, 0x83, 0xC4, 0xA4),
            Color.FromArgb(bottom, 0x83, 0xC4, 0xA4), new Point(0, 0), new Point(0, 1));
        brush.Freeze();
        return brush;
    }
}
