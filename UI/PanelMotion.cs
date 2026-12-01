using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Agnia;

internal static class PanelMotion
{
    private sealed class State(FrameworkElement element)
    {
        internal bool Shown = element.Visibility == Visibility.Visible;
        internal readonly bool Interactive = element.IsHitTestVisible;
        internal int Revision;
        internal TranslateTransform? Offset;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, State> Panels = new();

    internal static bool IsShown(FrameworkElement element) =>
        Panels.TryGetValue(element, out var state) ? state.Shown : element.Visibility == Visibility.Visible;

    internal static void SetShown(FrameworkElement element, bool shown, double rise = 6)
    {
        var state = Panels.GetValue(element, panel => new State(panel));
        if (state.Shown == shown)
            return;

        state.Shown = shown;
        int revision = ++state.Revision;
        element.IsHitTestVisible = shown && state.Interactive;
        if (!SystemParameters.ClientAreaAnimation || !element.IsLoaded)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            if (state.Offset is { } previous)
            {
                previous.BeginAnimation(TranslateTransform.YProperty, null);
                previous.Y = 0;
            }
            element.Opacity = 1;
            element.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        bool alreadyVisible = element.Visibility == Visibility.Visible;
        double fromOpacity = alreadyVisible ? element.Opacity : 0;
        var offset = state.Offset ??= new TranslateTransform();
        element.RenderTransform = offset;
        double fromY = alreadyVisible ? offset.Y : rise;
        element.Visibility = Visibility.Visible;
        element.Opacity = shown ? 1 : 0;
        offset.Y = shown ? 0 : rise;
        int duration = shown ? 180 : 120;
        var fade = Transition(fromOpacity, shown ? 1 : 0, duration);
        if (!shown)
            fade.Completed += (_, _) =>
            {
                if (state.Revision == revision)
                    element.Visibility = Visibility.Collapsed;
            };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        offset.BeginAnimation(TranslateTransform.YProperty, Transition(fromY, shown ? 0 : rise, duration));
    }

    internal static void Enter(FrameworkElement element, double rise)
    {
        if (!SystemParameters.ClientAreaAnimation)
            return;

        var offset = new TranslateTransform();
        element.RenderTransform = offset;
        element.BeginAnimation(UIElement.OpacityProperty, Transition(0, 1, 180));
        offset.BeginAnimation(TranslateTransform.YProperty, Transition(rise, 0, 180));
    }

    internal static void Resize(FrameworkElement element, double height, bool animate)
    {
        double previous = element.Height;
        element.Height = height;
        element.BeginAnimation(FrameworkElement.HeightProperty,
            animate && SystemParameters.ClientAreaAnimation && element.IsLoaded ? Transition(previous, height, 180) : null);
    }

    private static DoubleAnimation Transition(double from, double to, int milliseconds) =>
        new(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
}
