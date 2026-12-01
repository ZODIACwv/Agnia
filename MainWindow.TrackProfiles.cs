using Agnia.Core;
using Agnia.Entities;
using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace Agnia;

public partial class MainWindow
{
    private sealed class ProfileSlider(string name, int value, bool hasPreset, bool overridden, bool isGenre = false) : INotifyPropertyChanged
    {
        public string Name { get; } = name;
        public int Minimum => isGenre ? -TrackProfile.MaxGenreGrade : 0;
        public int Maximum => isGenre ? TrackProfile.MaxGenreGrade : TrackProfile.MaxTempo;
        public int Value { get; set; } = value;
        public bool HasPreset { get; } = hasPreset;
        public bool IsOverride { get; private set; } = overridden;
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetOverride(bool enabled)
        {
            IsOverride = enabled;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOverride)));
        }
    }

    private sealed record PresetChoice(string Name, string? Key);
    private sealed record GenreFilterChoice(string Name, string? Genre);

    private readonly record struct TrackSearch(string Text, string? GenreTerm, bool GenreOnly, bool ExactGenre)
    {
        internal static TrackSearch Parse(string query)
        {
            string text = query.Trim();
            bool genreOnly = text.StartsWith("genre:", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("жанр:", StringComparison.OrdinalIgnoreCase);
            if (genreOnly)
                text = text[(text.IndexOf(':') + 1)..].Trim();
            bool exact = genreOnly && text.Length >= 2 && text[0] == '"' && text[^1] == '"';
            if (exact)
                text = text[1..^1];
            return new TrackSearch(text, SimilarityFeedback.NormalizeName(text), genreOnly, exact);
        }
    }

    private TrackPosition? _profileTrack;
    private ProfileSlider[] _profileSliders = [];
    private ProfileSlider? _profileTempo;
    private string? _draftPreset;
    private Dictionary<string, int> _genreOverrides = new(TrackPaths);
    private int? _tempoOverride;
    private bool _updatingPresets;
    private bool _updatingProfileRows;
    private int _genreDraftRevision;

    private void TrackProfile_Click(object sender, RoutedEventArgs e)
    {
        if (TrackProfilePopup.IsOpen)
        {
            CloseTrackProfile();
            return;
        }
        if (_currentTrack is { } track)
            ShowTrackProfile(track);
    }

    private void ShowTrackProfile(TrackPosition track)
    {
        if (track.Path is not { } path)
            return;
        CloseGenrePrompt();
        CloseTempoPrompt();
        _genreDraftRevision++;
        SetGenreRefinementLoading(false);
        _profileTrack = track;
        ProfileGenreInput.Clear();
        ProfileStatus.Text = string.Empty;
        var assignment = _similarity.AssignmentFor(path);
        _draftPreset = assignment is not null && _similarity.FindPreset(assignment.Key) is not null ? assignment.Key : null;
        _genreOverrides = assignment?.GenreOverrides ?? new Dictionary<string, int>(TrackPaths);
        _tempoOverride = assignment?.TempoOverride;
        var profile = _similarity.ProfileFor(path);
        int? estimate = _canvasSettings.AutoFillTempo && profile.Tempo == 0 ? _similarity.PredictTempo(track.Vector32) : null;
        if (estimate is { } tempo && _draftPreset is not null)
            _tempoOverride = tempo;
        LoadProfileDraft(estimate is { } predicted ? profile with { Tempo = predicted } : profile, estimate.HasValue);
        RefreshPresetChoices();
        TrackProfileTitle.Text = Clasterizer.FormatTrackName(path, false);
        TrackProfilePopup.IsOpen = true;
    }

    private void LoadProfileDraft(TrackProfile profile, bool estimated = false)
    {
        bool assigned = _draftPreset is not null;
        _profileTempo = new ProfileSlider(estimated ? "Tempo · estimated" : "Tempo", profile.Tempo,
            assigned, assigned && _tempoOverride.HasValue);
        _profileSliders = [.. _similarity.RankedGenreNames(_profileTrack?.Vector32, profile)
                .Select(genre => new ProfileSlider(genre, profile.Genres.GetValueOrDefault(genre), assigned,
                    assigned && _genreOverrides.ContainsKey(genre), isGenre: true))];
        FilterProfileSliders();
    }

    private TrackProfile ProfileDraft() => new(
        _profileSliders.ToDictionary(slider => slider.Name, slider => slider.Value, TrackPaths), _profileTempo!.Value);

    private void FilterProfileSliders()
    {
        if (ProfileSliders is null)
            return;
        string? query = SimilarityFeedback.NormalizeName(ProfileGenreInput.Text);
        _updatingProfileRows = true;
        try
        {
            if (ProfileTempo.ItemsSource is not ProfileSlider[] { Length: 1 } tempo || !ReferenceEquals(tempo[0], _profileTempo))
                ProfileTempo.ItemsSource = _profileTempo is { } row ? new[] { row } : null;
            ProfileSliders.ItemsSource = query is null ? _profileSliders :
                _profileSliders.Where(slider => slider.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        finally
        {
            _updatingProfileRows = false;
        }
    }

    private void ProfileGenreInput_Changed(object sender, TextChangedEventArgs e) => FilterProfileSliders();

    private void RefreshPresetChoices()
    {
        var choices = new List<PresetChoice> { new("No preset", null) };
        choices.AddRange(_similarity.Presets(includeGenreDefaults: true).Select(preset => new PresetChoice(preset.Name, preset.Key)));
        _updatingPresets = true;
        try
        {
            ProfilePresetPicker.ItemsSource = choices;
            ProfilePresetPicker.SelectedItem = choices.FirstOrDefault(choice => choice.Key == _draftPreset) ?? choices[0];
        }
        finally
        {
            _updatingPresets = false;
        }
    }

    private void ProfilePreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingPresets || _profileTrack is null || ProfilePresetPicker?.SelectedItem is not PresetChoice choice ||
            choice.Key == _draftPreset)
            return;
        var current = ProfileDraft();
        if (choice.Key is not { } key || _similarity.FindPreset(key) is not { } preset)
        {
            _draftPreset = null;
            _genreOverrides.Clear();
            _tempoOverride = null;
            LoadProfileDraft(current);
        }
        else
        {
            if (_draftPreset is null)
            {
                _genreOverrides.Clear();
                _tempoOverride = preset.IsGenre && current.Tempo > 0 ? current.Tempo : null;
            }
            _draftPreset = key;
            LoadPresetDraft(preset);
        }
        ProfileStatus.Text = string.Empty;
    }

    private void LoadPresetDraft(GenrePreset preset)
    {
        var values = new Dictionary<string, int>(preset.Profile.Genres, TrackPaths);
        foreach (var (genre, value) in _genreOverrides)
            values[genre] = value;
        LoadProfileDraft(new TrackProfile(values, _tempoOverride ?? preset.Profile.Tempo));
    }

    private void ProfileGrade_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingProfileRows || sender is not Slider { DataContext: ProfileSlider row } ||
            (!ReferenceEquals(row, _profileTempo) && !_profileSliders.Contains(row)) || row.Value == (int)e.NewValue)
            return;
        row.Value = (int)e.NewValue;
        ProfileStatus.Text = string.Empty;
        if (_draftPreset is null)
            return;
        if (ReferenceEquals(row, _profileTempo))
            _tempoOverride = row.Value;
        else
            _genreOverrides[row.Name] = row.Value;
        row.SetOverride(true);
    }

    private void ResetProfileGrade_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProfileSlider row } || _draftPreset is not { } key ||
            _similarity.FindPreset(key) is not { } preset)
            return;
        if (ReferenceEquals(row, _profileTempo))
            _tempoOverride = null;
        else
            _genreOverrides.Remove(row.Name);
        LoadPresetDraft(preset);
        ProfileStatus.Text = string.Empty;
    }

    private void TrackProfileSave_Click(object sender, RoutedEventArgs e)
    {
        if (_profileTrack?.Path is not { } path || _profileTempo is null)
            return;
        if (!_libraryByPath.ContainsKey(path))
        {
            ProfileStatus.Text = "This track is no longer in the library.";
            return;
        }
        try
        {
            bool changed = _draftPreset is { } key
                ? _similarity.SaveAssignment(path, new PresetAssignment(key, _genreOverrides, _tempoOverride))
                : _similarity.SaveProfile(path, ProfileDraft());
            if (changed)
            {
                RefreshTracklistQuery();
                RefreshPersonalizedMap();
            }
            CloseTrackProfile();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            ProfileStatus.Text = ex.Message;
        }
    }

    private void CloseTrackProfile_Click(object sender, RoutedEventArgs e) => CloseTrackProfile();

    private void CloseTrackProfile()
    {
        _genreDraftRevision++;
        SetGenreRefinementLoading(false);
        TrackProfilePopup.IsOpen = false;
        _profileTrack = null;
        TrackProfileButton.IsEnabled = _currentTrack is not null;
    }

    private void SetGenreRefinementLoading(bool loading)
    {
        PanelMotion.SetShown(ProfileLearning, loading, rise: 3);
        ProfileManage.IsEnabled = ProfilePresetPicker.IsEnabled = ProfileTempo.IsEnabled =
            ProfileSliders.IsEnabled = ProfileGenreInput.IsEnabled = ProfileSave.IsEnabled = !loading;
    }

    private void CancelGenreRefinement_Click(object sender, RoutedEventArgs e)
    {
        _genreDraftRevision++;
        SetGenreRefinementLoading(false);
        ProfileStatus.Text = "Suggestions discarded. Training continues.";
    }

    private void ApplyGenreDraft(TrackProfile suggested)
    {
        var current = ProfileDraft();
        if (_draftPreset is not null)
            foreach (var (name, grade) in suggested.Genres)
                if (current.Genres.GetValueOrDefault(name) != grade)
                    _genreOverrides[name] = grade;
        LoadProfileDraft(current with { Genres = suggested.Genres });
        ProfileStatus.Text = "Review the suggested grades and save to apply them.";
    }

    private void ManageGenres_Click(object sender, RoutedEventArgs e)
    {
        CloseGenrePrompt();
        CloseTempoPrompt();
        bool reopen = TrackProfilePopup.IsOpen && _profileTrack is not null;
        var draft = reopen ? ProfileDraft() : null;
        TrackProfilePopup.IsOpen = false;
        var dialog = new GenreCatalogWindow(_similarity, reopen ? _draftPreset : null) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Changed)
        {
            RefreshTracklistQuery();
            RefreshPersonalizedMap();
            if (GenreSearchPopup.IsOpen)
                RefreshGenreSearchChoices();
        }
        if (reopen)
        {
            _genreOverrides = _similarity.CanonicalProfile(new TrackProfile(_genreOverrides, 0), preserveZero: true).Genres;
            if (_draftPreset is { } key && _similarity.FindPreset(key) is { } preset)
                LoadPresetDraft(preset);
            else
            {
                _draftPreset = null;
                LoadProfileDraft(_similarity.CanonicalProfile(draft!));
            }
            RefreshPresetChoices();
            TrackProfilePopup.IsOpen = true;
        }
    }

    private void GenreSearch_Click(object sender, RoutedEventArgs e)
    {
        if (GenreSearchPopup.IsOpen)
        {
            GenreSearchPopup.IsOpen = false;
            return;
        }
        RefreshGenreSearchChoices();
        GenreSearchPopup.IsOpen = true;
        GenreSearchList.Focus();
    }

    private void RefreshGenreSearchChoices() =>
        GenreSearchList.ItemsSource = new[] { new GenreFilterChoice("All genres", null) }
            .Concat(_similarity.GenreNames().Select(genre => new GenreFilterChoice(genre, genre))).ToArray();

    private void GenreSearch_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GenreSearchList.SelectedItem is not GenreFilterChoice choice)
            return;
        SearchQuery = choice.Genre is { } genre ? $"genre:\"{genre}\"" : string.Empty;
    }

    private void CloseGenreSearch_Click(object sender, RoutedEventArgs e) => GenreSearchPopup.IsOpen = false;

    private void ShareExport_Click(object sender, RoutedEventArgs e)
    {
        bool genres = sender is Button { Tag: "Genres" };
        var dialog = new SaveFileDialog
        {
            Title = genres ? "Export track genres" : "Export similarity model",
            FileName = genres ? "Agnia genres" : "Agnia model",
            DefaultExt = genres ? ".agnia-genres.json" : ".agnia-model.json",
            Filter = ShareFilter(genres),
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            _similarity.Export(dialog.FileName, genres);
        }
        catch (Exception ex)
        {
            ShowShareError("Could not export data.", ex);
        }
    }

    private void ShareImport_Click(object sender, RoutedEventArgs e)
    {
        bool genres = sender is Button { Tag: "Genres" };
        var dialog = new OpenFileDialog
        {
            Title = genres ? "Merge track genres" : "Merge similarity models",
            Filter = ShareFilter(genres),
            Multiselect = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            bool changed = _similarity.Import(dialog.FileNames, genres);
            if (changed)
            {
                RefreshTracklistQuery();
                RefreshPersonalizedMap();
                if (GenreSearchPopup.IsOpen)
                    RefreshGenreSearchChoices();
            }
            MessageBox.Show(this, changed ? "Tester data merged." : "These files contain no new tester data.",
                "Agnia", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ShowShareError("Could not import data.", ex);
        }
    }

    private static string ShareFilter(bool genres) =>
        genres ? "Agnia genres (*.agnia-genres.json)|*.agnia-genres.json|JSON (*.json)|*.json" :
            "Agnia models (*.agnia-model.json)|*.agnia-model.json|JSON (*.json)|*.json";

    private void ShowShareError(string message, Exception ex)
    {
        Debug.WriteLine(ex);
        MessageBox.Show(this, $"{message}\n{ex.Message}", "Agnia", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
