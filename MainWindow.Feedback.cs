using Agnia.Core;
using Agnia.Entities;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace Agnia;

public partial class MainWindow
{
    private static readonly StringComparer TrackPaths = StringComparer.OrdinalIgnoreCase;
    private readonly SimilarityFeedback _similarity;
    private readonly HashSet<string> _askedTracks = new(TrackPaths);
    private readonly Stopwatch _trackListening = new();
    private DateTime _nextSimilarityPrompt = DateTime.MinValue;
    private (TrackPosition Anchor, TrackPosition Candidate)? _suggestion;
    private TrackPosition? _transitionSource;
    private int _similarityRevision;
    private bool _refreshSimilarityAfterLoad;
    private SimilarityRatingWindow? _ratingWindow;
    private TrackEditorWindow? _editorWindow;
    private string? _previewReference;

    private void PlaybackChanged(AudioDispatcher.PlaybackChange change)
    {
        CancelSimilarityPrompt(resumePreview: false);
        CloseGenrePrompt();
        CloseTempoPrompt();
        double previousListening = _trackListening.Elapsed.TotalSeconds;
        _trackListening.Restart();
        SyncCurrentTrackUi(change.Path);
        PlayButton.Source = new BitmapImage(new Uri(@"pack://application:,,,/Res/Stop.png"));
        _transitionSource = null;
        if (_similarity.UseTransitions && change.Manual && Math.Min(change.PreviousTime.TotalSeconds, previousListening) >= 15 &&
            change.PreviousPath is { } previous && !TrackPaths.Equals(previous, change.Path))
            _transitionSource = TracksList.FirstOrDefault(track => TrackPaths.Equals(track.Path, previous));
    }

    private void CheckSimilarityFeedback()
    {
        if (_currentTrack is not { Path: { } path } anchor || !TrackPaths.Equals(path, _aud.NowPlaying) ||
            !_trackListening.IsRunning || NowLoadingGrid.Visibility == Visibility.Visible)
            return;

        double listened = Math.Min(_aud.CurrentTime.TotalSeconds, _trackListening.Elapsed.TotalSeconds);
        if (_transitionSource is { } source && listened >= 15)
        {
            _transitionSource = null;
            ApplyFeedback(source, [(anchor, true)], transition: true);
        }

        if (listened < 30 || !IsVisible || WindowState == WindowState.Minimized || _ratingWindow is not null ||
            _editorWindow is not null || TrackProfilePopup.IsOpen || _suggestion is not null ||
            !SimilarityFeedback.ValidVector(anchor.Vector32))
            return;

        if (_genrePromptTrack is null && (IsActive || _tempoPromptTrack is not null) && CheckTempoPrompt(anchor, path))
            return;

        if ((IsActive || _genrePromptTrack is not null) && CheckGenrePrompt(anchor, path))
            return;

        if (!_canvasSettings.AskForSimilarity || DateTime.UtcNow < _nextSimilarityPrompt || _askedTracks.Contains(path))
            return;

        _askedTracks.Add(path);
        var project = _similarity.Projector() ?? (track => track.Vector32);
        float[] vector = project(anchor);
        var candidates = FeedbackChoices(anchor)
            .Where(track => !_similarity.HasExplicitRating(path, track.Path!))
            .Select(track => (Track: track, Distance: Clasterizer.GetDistance(vector, project(track))))
            .OrderBy(item => item.Distance).Select(item => item.Track).ToList();
        if (candidates.Count == 0)
            return;

        int nearEnd = Math.Clamp(candidates.Count / 8, 1, 8);
        int index = Random.Shared.Next(nearEnd);
        if (candidates.Count > 1 && Random.Shared.Next(2) == 0)
        {
            int middleStart = Math.Max(nearEnd, candidates.Count / 3);
            int middleEnd = Math.Max(middleStart + 1, candidates.Count * 2 / 3);
            index = Random.Shared.Next(middleStart, middleEnd);
        }
        var candidate = candidates[index];
        _suggestion = (anchor, candidate);
        _nextSimilarityPrompt = DateTime.UtcNow.AddMinutes(6);
        SimilarityCandidate.Text = Clasterizer.FormatTrackName(candidate.Path!, false);
        SuggestionPreview.SetTracks(anchor, candidate, selectCandidate: true);
        SimilarityScore.Value = 0;
        PanelMotion.SetShown(SimilarityPrompt, true);
    }

    private IEnumerable<TrackPosition> FeedbackChoices(TrackPosition anchor) =>
        TracksList.Where(track => track.Path is not null && !TrackPaths.Equals(track.Path, anchor.Path) &&
            SimilarityFeedback.ValidVector(track.Vector32));

    private void TrackFeedback_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTrack is not null)
            ShowTrackRating(_currentTrack);
    }

    private async void ShowTrackRating(TrackPosition anchor)
    {
        if (anchor.Path is null || _ratingWindow is not null || !SimilarityFeedback.ValidVector(anchor.Vector32) ||
            NowLoadingGrid.Visibility == Visibility.Visible)
            return;

        CancelSimilarityPrompt();
        CloseGenrePrompt();
        CloseTempoPrompt();
        var dialog = new SimilarityRatingWindow(anchor, FeedbackChoices(anchor),
            _similarity.ExplicitRatingsFor(anchor.Path), _volume, PreviewActiveChanged,
            _canvasSettings.TrainingIterations, SaveTrainingIterations) { Owner = this };
        _ratingWindow = dialog;
        ApplySoundSettings();
        bool confirmed;
        try
        {
            confirmed = dialog.ShowDialog() == true;
        }
        finally
        {
            _ratingWindow = null;
        }
        if (!confirmed || !TracksList.Contains(anchor))
            return;
        var changes = dialog.Changes;
        if (changes.Length > 0 && !UpdateFeedback(() => _similarity.SaveExplicitRatings(anchor, changes)))
            return;
        if (dialog.TrainingRequested)
            await TrainModelAsync();
    }

    private void SimilarityAnswer_Click(object sender, RoutedEventArgs e)
    {
        if (_suggestion is not { } suggestion)
            return;

        int grade = (int)SimilarityScore.Value;
        CancelSimilarityPrompt();
        if (TrackPaths.Equals(suggestion.Anchor.Path, _aud.NowPlaying))
            UpdateFeedback(() => _similarity.SaveExplicitRatings(suggestion.Anchor, [(suggestion.Candidate, grade)]));
    }

    private void SkipSimilarity_Click(object sender, RoutedEventArgs e) => CancelSimilarityPrompt();

    private void PreviewActiveChanged(bool active)
    {
        if (active)
        {
            if (_aud.IsPlaying)
            {
                _previewReference = _aud.NowPlaying;
                _trackListening.Stop();
                _aud.Pause();
            }
            return;
        }

        string? reference = _previewReference;
        _previewReference = null;
        if (reference is not null && TrackPaths.Equals(reference, _aud.NowPlaying))
        {
            _aud.Continue();
            _trackListening.Start();
        }
    }

    private void StopPreview(bool resumePlayback = true)
    {
        if (!resumePlayback)
            _previewReference = null;
        SuggestionPreview.Stop();
        _ratingWindow?.StopPreview();
        _editorWindow?.StopPreview();
    }

    private TrackPosition? TrackForEditing() =>
        (TracklistItems.SelectedItems.Count == 1 ? TracklistItems.SelectedItem as ITrackListRow : null)?.Track ??
        (PlaylistItems.SelectedItems.Count == 1 ? PlaylistItems.SelectedItem as ITrackListRow : null)?.Track ??
        _currentTrack;

    private void EditTrack_Click(object sender, RoutedEventArgs e)
    {
        if (TrackForEditing() is { } track)
            ShowTrackEditor(track);
    }

    private void ShowTrackEditor(TrackPosition track)
    {
        CancelPendingPlay();
        if (_editorWindow is not null || !File.Exists(track.Path))
            return;
        CancelSimilarityPrompt();
        CloseGenrePrompt();
        CloseTempoPrompt();
        var dialog = new TrackEditorWindow(track, _volume, PreviewActiveChanged, RenameLibraryTrack) { Owner = this };
        _editorWindow = dialog;
        ApplySoundSettings();
        try
        {
            dialog.ShowDialog();
        }
        finally
        {
            _editorWindow = null;
        }
    }

    private void CancelSimilarityPrompt(bool resumePreview = true)
    {
        StopPreview(resumePreview);
        _suggestion = null;
        PanelMotion.SetShown(SimilarityPrompt, false);
    }

    private void ApplyFeedback(TrackPosition anchor, IEnumerable<(TrackPosition Track, bool Close)> answers, bool transition = false) =>
        UpdateFeedback(() => _similarity.Add(anchor, answers, transition), showError: !transition);

    private bool UpdateFeedback(Func<bool> save, bool showError = true)
    {
        try
        {
            if (save())
            {
                RefreshPersonalizedMap();
                return true;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to save similarity feedback: {ex.Message}");
            if (showError)
                MessageBox.Show(this, "The similarity changes could not be saved.", "Agnia", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        return false;
    }

    private async void RefreshPersonalizedMap()
    {
        int revision = ++_similarityRevision;
        if (NowLoadingGrid.Visibility == Visibility.Visible)
        {
            _refreshSimilarityAfterLoad = true;
            return;
        }
        if (TracksList.Count == 0)
            return;

        var original = TracksList.ToArray();
        var copies = original.Select(track => new TrackPosition(track.Vector32) { Path = track.Path }).ToList();
        var byCopy = new Dictionary<TrackPosition, TrackPosition>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < original.Length; i++)
            byCopy.Add(copies[i], original[i]);
        var project = _similarity.Projector();
        var pairWeight = _similarity.PairWeights();
        try
        {
            var ordered = await Task.Run(() =>
            {
                Clasterizer.CalculateCoordinates(copies, project);
                Clasterizer.NormalizePositions(copies);
                return Clasterizer.GetOrderedByDistanceTracks(copies, project, pairWeight, preserveFirstTrack: false);
            });
            if (revision != _similarityRevision || NowLoadingGrid.Visibility == Visibility.Visible ||
                !TracksList.SequenceEqual(original, ReferenceEqualityComparer.Instance))
                return;

            var tracks = ordered.Select(copy =>
            {
                var track = byCopy[copy];
                (track.X, track.Y) = (copy.X, copy.Y);
                return track;
            }).ToList();
            ReplaceTrackList(tracks);
            MapOverlay.UpdateMap(tracks);
            UpdateCanvasFilter();
            SaveTracksCache();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to refresh similarity map: {ex}");
        }
    }
}
