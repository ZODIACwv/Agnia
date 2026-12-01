using Agnia.Core;
using Agnia.Entities;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace Agnia;

public partial class MainWindow
{
    private readonly HashSet<string> _askedGenreTracks = new(TrackPaths);
    private DateTime _nextGenrePrompt = DateTime.MinValue;
    private TrackPosition? _genrePromptTrack;
    private bool _trainingModel;

    private bool CheckGenrePrompt(TrackPosition track, string path)
    {
        if (_genrePromptTrack is not null)
        {
            if (!_similarity.ProfileFor(path).HasPositiveGenre)
                return true;
            CloseGenrePrompt();
        }
        if (DateTime.UtcNow < _nextGenrePrompt || _askedGenreTracks.Contains(path))
            return false;

        var suggestions = _similarity.SuggestGenres(path, track.Vector32);
        if (suggestions.Length == 0)
            return false;
        _askedGenreTracks.Add(path);
        _nextGenrePrompt = DateTime.UtcNow.AddMinutes(6);
        _genrePromptTrack = track;
        GenreSuggestions.ItemsSource = suggestions;
        PanelMotion.SetShown(GenrePrompt, true);
        return true;
    }

    private async void ConfirmGenre_Click(object sender, RoutedEventArgs e)
    {
        if (_genrePromptTrack is not { Path: { } path } track || !TrackPaths.Equals(path, _aud.NowPlaying) ||
            sender is not Button { DataContext: GenrePrediction suggestion })
            return;

        ShowTrackProfile(track);
        int draft = _genreDraftRevision;
        SetGenreRefinementLoading(true);
        try
        {
            var profile = await _similarity.RefineGenreAsync(path, suggestion.Genre.Key);
            RefreshPersonalizedMap();
            if (draft != _genreDraftRevision)
                return;
            if (profile is not null)
                ApplyGenreDraft(profile);
            else
                ProfileStatus.Text = "The genre draft is unavailable.";
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            if (draft == _genreDraftRevision)
                ProfileStatus.Text = "Could not prepare suggested genre ratings.";
        }
        finally
        {
            if (draft == _genreDraftRevision)
                SetGenreRefinementLoading(false);
        }
    }

    private void RejectGenre_Click(object sender, RoutedEventArgs e)
    {
        if (_genrePromptTrack is not { Path: { } path } track || !TrackPaths.Equals(path, _aud.NowPlaying) ||
            sender is not Button { DataContext: GenrePrediction suggestion } ||
            !UpdateFeedback(() => _similarity.RateGenre(path, suggestion.Genre.Key, matches: false)))
            return;

        RefreshTracklistQuery();
        GenreSuggestions.ItemsSource = _similarity.SuggestGenres(path, track.Vector32);
    }

    private void OtherGenre_Click(object sender, RoutedEventArgs e)
    {
        if (_genrePromptTrack is { Path: { } path } track && TrackPaths.Equals(path, _aud.NowPlaying))
            ShowTrackProfile(track);
        else
            CloseGenrePrompt();
    }

    private void SkipGenre_Click(object sender, RoutedEventArgs e) => CloseGenrePrompt();

    private void CloseGenrePrompt()
    {
        _genrePromptTrack = null;
        PanelMotion.SetShown(GenrePrompt, false);
    }

    private void SaveTrainingIterations(int iterations)
    {
        if (_canvasSettings.TrainingIterations != iterations)
        {
            _canvasSettings.TrainingIterations = iterations;
            _canvasSettings.Save();
        }
        if (TrainingIterationsInput.Text != iterations.ToString())
            TrainingIterationsInput.Text = iterations.ToString();
    }

    private void TrainingIterations_Changed(object sender, TextChangedEventArgs e)
    {
        if (TrainingIterationsInput is null || TrainModelButton is null)
            return;

        bool valid = int.TryParse(TrainingIterationsInput.Text, out int iterations) &&
            iterations is >= 1 and <= SimilarityFeedback.MaxTrainingIterations;
        TrainModelButton.IsEnabled = valid && !_trainingModel;
        if (_canvasSettingsReady && valid && _canvasSettings.TrainingIterations != iterations)
        {
            _canvasSettings.TrainingIterations = iterations;
            _canvasSettings.Save();
        }
    }

    private async void TrainModel_Click(object sender, RoutedEventArgs e) => await TrainModelAsync();

    private async Task TrainModelAsync()
    {
        if (_trainingModel || NowLoadingGrid.Visibility == Visibility.Visible)
            return;

        _trainingModel = true;
        TrainModelButton.IsEnabled = false;
        int iterations = _canvasSettings.TrainingIterations;
        TrainingStatus.Text = "Training…";
        try
        {
            if (await _similarity.BackpropagateAsync(iterations))
            {
                TrainingStatus.Text = $"Completed {iterations:N0} iterations.";
                RefreshPersonalizedMap();
            }
            else
            {
                TrainingStatus.Text = "Add tempo, genre, or similarity ratings, or link analyzed tracks first.";
                if (!PanelMotion.IsShown(CanvasSettingsPanel))
                    MessageBox.Show(this, TrainingStatus.Text, "Agnia", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            TrainingStatus.Text = ex.Message;
            if (!PanelMotion.IsShown(CanvasSettingsPanel))
                MessageBox.Show(this, ex.Message, "Agnia", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _trainingModel = false;
            TrainModelButton.IsEnabled = int.TryParse(TrainingIterationsInput.Text, out int value) &&
                value is >= 1 and <= SimilarityFeedback.MaxTrainingIterations;
        }
    }
}
