using Agnia.Core;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Agnia;

public partial class MainWindow
{
    private void SoundSettings_Click(object sender, RoutedEventArgs e)
    {
        CloseTempoPrompt();
        CloseGenrePrompt();
        var gains = AudioLevel.EqualizerGains(_canvasSettings.EqualizerGains);
        var rows = new StackPanel { Margin = new Thickness(14) };
        var normalize = new CheckBox
        {
            Content = new TextBlock { Text = "Normalize loudness during playback", Foreground = (Brush)FindResource("PlayerControlText") },
            IsChecked = _canvasSettings.NormalizeSound,
            Margin = new Thickness(0, 0, 0, 13)
        };
        rows.Children.Add(normalize);
        rows.Children.Add(new TextBlock { Text = "Equalizer", FontWeight = FontWeights.SemiBold });
        void ApplySound()
        {
            _canvasSettings.NormalizeSound = normalize.IsChecked == true;
            _canvasSettings.EqualizerGains = gains;
            ApplySoundSettings();
        }
        normalize.Checked += (_, _) => ApplySound();
        normalize.Unchecked += (_, _) => ApplySound();

        for (int i = 0; i < gains.Length; i++)
        {
            int band = i;
            int frequency = AudioLevel.EqualizerFrequencies[band];
            string label = frequency < 1000 ? $"{frequency} Hz" : $"{frequency / 1000} kHz";
            var row = new DockPanel { Margin = new Thickness(0, 5, 0, 3) };
            rows.Children.Add(row);
            var frequencyLabel = new TextBlock { Text = label, Width = 62, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(frequencyLabel, Dock.Left);
            row.Children.Add(frequencyLabel);
            var value = new TextBlock { Text = $"{gains[band]:+0;-0;0} dB", Width = 55, TextAlignment = TextAlignment.Right };
            DockPanel.SetDock(value, Dock.Right);
            row.Children.Add(value);
            var slider = new Slider
            {
                Minimum = -AudioLevel.EqualizerLimit, Maximum = AudioLevel.EqualizerLimit, Value = gains[band],
                TickFrequency = 1, SmallChange = 1, LargeChange = 1, IsSnapToTickEnabled = true, IsMoveToPointEnabled = true,
                Style = (Style)FindResource("PlayerPreviewSlider")
            };
            AutomationProperties.SetName(slider, label);
            slider.ValueChanged += (_, change) =>
            {
                gains[band] = (float)change.NewValue;
                value.Text = $"{change.NewValue:+0;-0;0} dB";
                ApplySound();
            };
            row.Children.Add(slider);
        }

        var window = new Window
        {
            Owner = this, Title = "Sound settings", Content = rows, Width = 355, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("PlayerWindowBackground"), Foreground = (Brush)FindResource("PlayerControlText"),
            FontFamily = new FontFamily("Bahnschrift")
        };
        window.Loaded += (_, _) => PanelMotion.Enter(rows, rise: 5);
        window.Closed += (_, _) => _canvasSettings.Save();
        window.ShowDialog();
    }

    private void ApplySoundSettings()
    {
        bool normalize = _canvasSettings.NormalizeSound;
        var gains = AudioLevel.EqualizerGains(_canvasSettings.EqualizerGains);
        _aud.ConfigureSound(normalize, gains);
        SuggestionPreview.ConfigureSound(normalize, gains);
        _ratingWindow?.ConfigureSound(normalize, gains);
        _editorWindow?.ConfigureSound(normalize, gains);
    }
}
