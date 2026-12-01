using Agnia.Entities;
using System.Windows;

namespace Agnia;

public partial class MainWindow
{
    private readonly HashSet<string> _askedTempoTracks = new(TrackPaths);
    private DateTime _nextTempoPrompt;
    private TrackPosition? _tempoPromptTrack;

    private bool CheckTempoPrompt(TrackPosition track, string path)
    {
        if (_similarity.ProfileFor(path).Tempo > 0)
        {
            if (_tempoPromptTrack is not null)
                CloseTempoPrompt();
            return false;
        }
        if (_tempoPromptTrack is not null)
            return true;
        if (DateTime.UtcNow < _nextTempoPrompt || !_askedTempoTracks.Add(path))
            return false;

        int? estimate = _similarity.PredictTempo(track.Vector32);
        TempoPromptSlider.Value = estimate ?? 5;
        TempoPromptHint.Text = estimate is { } value ? $"Predicted {value} / 10" : "1 Slow · 10 Fast";
        _nextTempoPrompt = DateTime.UtcNow.AddMinutes(6);
        _tempoPromptTrack = track;
        PanelMotion.SetShown(TempoPrompt, true);
        return true;
    }

    private void SaveTempoPrompt_Click(object sender, RoutedEventArgs e)
    {
        if (_tempoPromptTrack?.Path is { } path && TrackPaths.Equals(path, _aud.NowPlaying))
            UpdateFeedback(() => _similarity.SaveTempo(path, (int)TempoPromptSlider.Value));
        CloseTempoPrompt();
    }

    private void SkipTempoPrompt_Click(object sender, RoutedEventArgs e) => CloseTempoPrompt();

    private void CloseTempoPrompt()
    {
        _tempoPromptTrack = null;
        PanelMotion.SetShown(TempoPrompt, false);
    }
}
