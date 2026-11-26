using Agnia.Core;
using Agnia.Entities;
using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Agnia;

public partial class TrackEditorWindow : Window
{
    private readonly TrackPosition _track;
    private readonly Action<TrackPosition, string> _rename;
    private string TrackPath => _track.Path!;
    private bool _exporting;

    internal TrackEditorWindow(TrackPosition track, float volume, Action<bool> previewChanged, Action<TrackPosition, string> rename)
    {
        _track = track;
        _rename = rename;
        InitializeComponent();
        LoadNameFields();
        Preview.Volume = volume;
        Preview.ExcerptChanged += RefreshExcerpt;
        Preview.ActiveChanged += previewChanged;
        Preview.SetSingleTrack(track);
        Closing += (_, e) => e.Cancel = _exporting;
        Closed += (_, _) => Preview.Stop();
    }

    internal void StopPreview() => Preview.Stop();

    internal float PreviewVolume { set => Preview.Volume = value; }

    private TrackFileName NameDraft => new(AlbumNumberInput.Text, TrackNameInput.Text, TrackArtistInput.Text);

    private void LoadNameFields()
    {
        TrackTitle.Text = Clasterizer.FormatTrackName(TrackPath, false);
        TrackTitle.ToolTip = TrackPath;
        var (number, title, artist) = TrackFileName.Parse(TrackPath);
        AlbumNumberInput.Text = number;
        TrackNameInput.Text = title;
        TrackArtistInput.Text = artist;
        RefreshRename();
    }

    private void NameFields_Changed(object sender, TextChangedEventArgs e)
    {
        if (RenameStatus is not null)
        {
            RenameStatus.Text = string.Empty;
            RefreshRename();
        }
    }

    private void RefreshRename()
    {
        bool valid = NameDraft.TryBuild(TrackPath, out var fileName, out var error);
        RenamePreview.Text = valid ? fileName : error;
        RenameButton.IsEnabled = !_exporting && valid && fileName != Path.GetFileName(TrackPath);
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (_exporting || !NameDraft.TryBuild(TrackPath, out var fileName, out _) || fileName == Path.GetFileName(TrackPath))
            return;
        Preview.Stop();
        try
        {
            _rename(_track, Path.Combine(Path.GetDirectoryName(TrackPath)!, fileName));
            LoadNameFields();
            RenameStatus.Text = "Track renamed.";
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            RenameStatus.Text = ex.Message;
        }
        finally
        {
            Preview.SetSingleTrack(_track, preserveRange: true);
        }
    }

    private void RefreshExcerpt()
    {
        var excerpt = Preview.Excerpt;
        ExportExcerpt.IsEnabled = !_exporting && excerpt.HasValue;
        ExcerptLabel.Text = excerpt is { } range
            ? $"Excerpt  {Format(range.Start)} – {Format(range.End)}"
            : string.Empty;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_exporting)
            return;
        bool exportExcerpt = sender is Button { Tag: "Excerpt" };
        var excerpt = exportExcerpt ? Preview.Excerpt : null;
        if (exportExcerpt && excerpt is null)
            return;
        var dialog = new SaveFileDialog
        {
            Title = "Export audio",
            FileName = Path.GetFileNameWithoutExtension(TrackPath) + (excerpt.HasValue ? " - excerpt" : " - export"),
            Filter = "WAV audio (*.wav)|*.wav|MP3 audio (*.mp3)|*.mp3|AAC audio (*.m4a)|*.m4a",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        Preview.Pause();
        _exporting = true;
        RefreshRename();
        ExportFullTrack.IsEnabled = ExportExcerpt.IsEnabled = false;
        ExportStatus.Text = "Exporting…";
        try
        {
            string source = TrackPath;
            await Task.Run(() => TrackExport.Save(source, dialog.FileName, excerpt));
            ExportStatus.Text = $"Saved {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            ExportStatus.Text = $"Export failed. {ex.Message}";
        }
        finally
        {
            _exporting = false;
            ExportFullTrack.IsEnabled = true;
            RefreshExcerpt();
            RefreshRename();
        }
    }

    private static string Format(double seconds) =>
        TimeSpan.FromSeconds(seconds).ToString(@"m\:ss\.f", CultureInfo.InvariantCulture);
}
