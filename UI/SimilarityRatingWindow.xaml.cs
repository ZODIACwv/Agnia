using Agnia.Core;
using Agnia.Entities;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Agnia;

public partial class SimilarityRatingWindow : Window
{
    private sealed class Choice(TrackPosition track, int? existing) : INotifyPropertyChanged
    {
        private readonly int? _existing = existing;
        public string Name { get; } = Clasterizer.FormatTrackName(track.Path!, false);
        public TrackPosition Track { get; } = track;
        public int? Rating { get; private set; } = existing;
        public string RatingLabel => Rating is { } grade ? grade.ToString("+0;-0;0") : string.Empty;
        public int? RatingSign => Rating is { } grade ? Math.Sign(grade) : null;
        public bool Changed => Rating != _existing;
        public bool IsPlaying { get; private set; }
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void SetRating(int? rating)
        {
            Rating = rating;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RatingLabel)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RatingSign)));
        }

        internal void SetPlaying(bool playing)
        {
            IsPlaying = playing;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPlaying)));
        }
    }

    private readonly List<Choice> _choices;
    private readonly ICollectionView _choicesView;
    private readonly HashSet<Choice> _selected = [];
    private Choice? _focusedChoice;
    private Choice? _playingChoice;
    private bool _refreshingFilter;
    private string _query = string.Empty;
    private int? _ratingFilter;
    private readonly Action<int> _saveIterations;
    internal bool TrainingRequested { get; private set; }

    internal SimilarityRatingWindow(TrackPosition anchor, IEnumerable<TrackPosition> choices,
        IReadOnlyDictionary<string, int> savedRatings, float volume, Action<bool> previewChanged,
        int iterations, Action<int> saveIterations)
    {
        _choices = choices.Select(track => new Choice(track,
                savedRatings.TryGetValue(track.Path!, out int grade) ? grade : null))
            .OrderBy(choice => choice.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        _choicesView = new ListCollectionView(_choices);
        _saveIterations = saveIterations;
        InitializeComponent();
        RatingIterations.Text = iterations.ToString();
        Title = $"Rate similarity · {Clasterizer.FormatTrackName(anchor.Path!, false)}";
        _choicesView.Filter = item => item is Choice choice && (_selected.Contains(choice) || MatchesFilter(choice));
        TrackChoices.ItemsSource = _choicesView;
        Preview.Volume = volume;
        Preview.SetSingleTrack(null);
        Preview.ActiveChanged += active =>
        {
            if (active && _focusedChoice is { } current)
            {
                _playingChoice = current;
                _playingChoice.SetPlaying(true);
            }
            else if (_playingChoice is { } playing)
            {
                _playingChoice = null;
                playing.SetPlaying(false);
            }
            previewChanged(active);
        };
        Loaded += (_, _) => TrackSearch.Focus();
        Closed += (_, _) => Preview.Stop();
    }

    internal (TrackPosition Track, int? Score)[] Changes =>
        _choices.Where(choice => choice.Changed).Select(choice => (choice.Track, choice.Rating)).ToArray();

    internal void StopPreview() => Preview.Stop();

    internal float PreviewVolume { set => Preview.Volume = value; }

    internal void ConfigureSound(bool normalize, float[] gains) => Preview.ConfigureSound(normalize, gains);

    private bool MatchesFilter(Choice choice) =>
        (_ratingFilter is null || choice.RatingSign == _ratingFilter) &&
        choice.Name.Contains(_query, StringComparison.CurrentCultureIgnoreCase);

    private void TrackSearch_Changed(object sender, TextChangedEventArgs e)
    {
        _query = ((TextBox)sender).Text.Trim();
        if (TrackChoices is not null)
            RefreshFilter();
    }

    private void RatingFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != RatingFilter)
            return;
        _ratingFilter = RatingFilter.SelectedIndex switch { 1 => 1, 2 => -1, 3 => 0, _ => null };
        if (TrackChoices is not null)
            RefreshFilter();
    }

    private void RefreshFilter()
    {
        _refreshingFilter = true;
        try
        {
            _choicesView.Refresh();
            foreach (var choice in _selected)
                if (!TrackChoices.SelectedItems.Contains(choice))
                    TrackChoices.SelectedItems.Add(choice);
            if (_focusedChoice is not null)
                TrackChoices.ScrollIntoView(_focusedChoice);
        }
        finally
        {
            _refreshingFilter = false;
        }
    }

    private void TrackChoices_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingFilter || e.OriginalSource != TrackChoices)
            return;

        var removed = e.RemovedItems.OfType<Choice>().ToArray();
        _selected.ExceptWith(removed);
        _selected.UnionWith(e.AddedItems.OfType<Choice>());
        var next = e.AddedItems.OfType<Choice>().LastOrDefault() ??
            (_focusedChoice is { } previous && _selected.Contains(previous) ? previous : TrackChoices.SelectedItem as Choice);
        if (!ReferenceEquals(_focusedChoice, next))
        {
            bool animate = (_focusedChoice is null) != (next is null);
            _focusedChoice = next;
            Preview.SetSingleTrack(next?.Track);
            if (animate)
                AnimatePreview(next is not null);
        }
        var grades = _selected.Select(choice => choice.Rating).Distinct().Take(2).ToArray();
        PairScore.Value = grades.Length == 1 ? grades[0] ?? 0 : 0;
        UpdateRatingActions();
        if (removed.Any(choice => !MatchesFilter(choice)))
            Dispatcher.InvokeAsync(RefreshFilter, DispatcherPriority.DataBind);
    }

    private void AnimatePreview(bool show)
    {
        if (show)
            PreviewPane.Visibility = Visibility.Visible;
        var duration = TimeSpan.FromMilliseconds(160);
        var opacity = new DoubleAnimation(show ? 1 : 0, duration);
        opacity.Completed += (_, _) =>
        {
            if (!show && _focusedChoice is null)
                PreviewPane.Visibility = Visibility.Collapsed;
        };
        PreviewPane.BeginAnimation(OpacityProperty, opacity);
        PreviewScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(show ? 1 : 0.001, duration)
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void TrackChoices_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || _selected.Count == 0)
            return;
        TrackChoices.UnselectAll();
        e.Handled = true;
    }

    private void Mark_Click(object sender, RoutedEventArgs e)
    {
        int? rating = ReferenceEquals(sender, ClearRating) ? null : (int)PairScore.Value;
        foreach (var choice in _selected)
            choice.SetRating(rating);
        UpdateRatingActions();
    }

    private void UpdateRatingActions()
    {
        ClearRating.Visibility = _selected.Any(choice => choice.Rating.HasValue) ? Visibility.Visible : Visibility.Collapsed;
        SaveRating.IsEnabled = _choices.Any(choice => choice.Changed);
        TrainRatings.Content = SaveRating.IsEnabled ? "Save and train" : "Train";
    }

    private void SaveRating_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void RatingIterations_Changed(object sender, TextChangedEventArgs e)
    {
        if (RatingIterations is null || TrainRatings is null)
            return;
        bool valid = int.TryParse(RatingIterations.Text, out int iterations) &&
            iterations is >= 1 and <= SimilarityFeedback.MaxTrainingIterations;
        TrainRatings.IsEnabled = valid;
        if (valid)
            _saveIterations(iterations);
    }

    private void TrainRatings_Click(object sender, RoutedEventArgs e)
    {
        TrainingRequested = true;
        DialogResult = true;
    }
}
