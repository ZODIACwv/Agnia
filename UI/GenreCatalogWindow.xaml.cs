using Agnia.Core;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace Agnia;

public partial class GenreCatalogWindow : Window
{
    private sealed record Entry(string Key, string Label);
    private sealed class Grade(string label, int value, bool isGenre = false, bool isTempo = false)
    {
        public string Label { get; } = label;
        public int Minimum => isGenre ? -TrackProfile.MaxGenreGrade : 0;
        public int Maximum => isTempo ? TrackProfile.MaxTempo : TrackProfile.MaxGenreGrade;
        public int Value { get; set; } = value;
    }

    private readonly SimilarityFeedback _similarity;
    private bool _editPresets;
    private bool _loading;
    private string? _key;
    private Grade[] _grades = [];

    internal GenreCatalogWindow(SimilarityFeedback similarity, string? selection = null)
    {
        _similarity = similarity;
        InitializeComponent();
        _editPresets = selection is { } key && _similarity.FindPreset(key) is { IsGenre: false };
        UpdateModeControls();
        RefreshEntries(selection);
    }

    internal bool Changed { get; private set; }

    private void RefreshEntries(string? select = null)
    {
        var entries = _editPresets
            ? _similarity.Presets().Select(preset => new Entry(preset.Key, preset.Name)).ToArray()
            : _similarity.Genres().Select(genre => new Entry(genre.Key, genre.Name)).ToArray();
        _loading = true;
        try
        {
            CatalogEntries.ItemsSource = entries;
            CatalogEntries.SelectedItem = entries.FirstOrDefault(item => item.Key == select) ?? entries.FirstOrDefault();
        }
        finally
        {
            _loading = false;
        }
        LoadEntry(CatalogEntries.SelectedItem as Entry);
    }

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        if (_editPresets == (sender == PresetMode))
            return;
        _editPresets = sender == PresetMode;
        UpdateModeControls();
        RefreshEntries();
    }

    private void UpdateModeControls()
    {
        GenreMode.Style = (Style)FindResource(_editPresets ? "PlayerButton" : "PlayerPrimaryButton");
        PresetMode.Style = (Style)FindResource(_editPresets ? "PlayerPrimaryButton" : "PlayerButton");
        NewEntry.Content = _editPresets ? "New preset" : "New genre";
    }

    private void Entry_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
            LoadEntry(CatalogEntries.SelectedItem as Entry);
    }

    private void LoadEntry(Entry? entry)
    {
        _key = entry?.Key;
        CatalogStatus.Text = string.Empty;
        DeleteEntry.IsEnabled = entry is not null;
        if (_editPresets)
        {
            var preset = _key is { } key ? _similarity.FindPreset(key) : null;
            CatalogName.Text = preset?.Name ?? string.Empty;
            _grades = [new Grade("Tempo", preset?.Profile.Tempo ?? 0, isTempo: true),
                .. _similarity.GenreNames().Select(genre => new Grade(genre, preset?.Profile.Genres.GetValueOrDefault(genre) ?? 0, isGenre: true))];
        }
        else
        {
            var genre = _similarity.Genres().FirstOrDefault(item => item.Key == _key);
            CatalogName.Text = genre?.Name ?? string.Empty;
            _grades = [new Grade("Default grade", genre?.DefaultGrade ?? 5)];
        }
        CatalogGrades.ItemsSource = _grades;
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        CatalogEntries.SelectedItem = null;
        LoadEntry(null);
        CatalogName.Focus();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string key;
            if (_editPresets)
            {
                var profile = new TrackProfile(_grades.Skip(1).ToDictionary(grade => grade.Label, grade => grade.Value, StringComparer.OrdinalIgnoreCase),
                    _grades[0].Value);
                key = _similarity.SavePreset(_key, CatalogName.Text, profile).Key;
            }
            else
                key = _similarity.SaveGenre(_key, CatalogName.Text, _grades[0].Value).Key;
            Changed = true;
            RefreshEntries(key);
            CatalogStatus.Text = "Saved.";
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            CatalogStatus.Text = ex.Message;
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_key is not { } key)
            return;
        string message = _editPresets ? "Delete this preset? Assigned tracks will keep their current values." :
            "Delete this genre? It will be removed from track ratings and presets.";
        if (MessageBox.Show(this, message, Title, MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        try
        {
            if (_editPresets && _similarity.FindPreset(key) is { } preset)
                _similarity.DeletePreset(preset);
            else if (!_editPresets && _similarity.Genres().FirstOrDefault(genre => genre.Key == key) is { } genre)
                _similarity.DeleteGenre(genre);
            Changed = true;
            RefreshEntries();
            CatalogStatus.Text = "Deleted.";
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            CatalogStatus.Text = ex.Message;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
