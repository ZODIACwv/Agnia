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
    private readonly Action<bool> _previewChanged;
    private string TrackPath => _track.Path!;
    private bool _exporting;
    private PreviewAudio? _cutPlayer;
    private string? _cutPath;
    private bool _cutPlaying;
    private int _previewVersion;
    private float _volume;
    private bool _normalize;
    private float[] _gains = AudioLevel.EqualizerGains(null);

    internal void ConfigureSound(bool normalize, float[] gains)
    {
        (_normalize, _gains) = (normalize, gains);
        Preview.ConfigureSound(normalize, gains);
        _cutPlayer?.ConfigureSound(normalize, gains);
    }

    internal TrackEditorWindow(TrackPosition track, float volume, Action<bool> previewChanged, Action<TrackPosition, string> rename)
    {
        _track = track;
        _rename = rename;
        _previewChanged = previewChanged;
        InitializeComponent();
        LoadNameFields();
        PreviewVolume = volume;
        Preview.ExcerptChanged += RefreshExcerpt;
        Preview.ActiveChanged += active =>
        {
            if (active)
                StopCutPreview(resume: false);
            _previewChanged(active);
        };
        Preview.SetSingleTrack(track);
        Closing += (_, e) => e.Cancel = _exporting;
        Closed += (_, _) => StopPreview();
    }

    internal void StopPreview()
    {
        _previewVersion++;
        Preview.Stop();
        StopCutPreview();
    }

    internal float PreviewVolume
    {
        set
        {
            _volume = value;
            Preview.Volume = value;
            if (_cutPlayer is not null)
                _cutPlayer.Volume = value;
        }
    }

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
        StopPreview();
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
        bool canCut = excerpt is { } cut && AudioCutSampleProvider.CanCut(Preview.Duration, cut.Start, cut.End);
        PreviewCut.IsEnabled = _cutPlayer is not null || !_exporting && canCut;
        ExportCut.IsEnabled = !_exporting && canCut;
        ExcerptLabel.Text = excerpt is { } range
            ? $"Selection  {Format(range.Start)} – {Format(range.End)}"
            : string.Empty;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_exporting)
            return;
        bool cut = sender is Button { Tag: "Cut" };
        bool useSelection = cut || sender is Button { Tag: "Excerpt" };
        var excerpt = useSelection ? Preview.Excerpt : null;
        if (useSelection && excerpt is null)
            return;
        var dialog = new SaveFileDialog
        {
            Title = cut ? "Save track without selection" : "Export audio",
            FileName = Path.GetFileNameWithoutExtension(TrackPath) + (cut ? " - cut" : useSelection ? " - excerpt" : " - export"),
            Filter = "WAV audio (*.wav)|*.wav|MP3 audio (*.mp3)|*.mp3|AAC audio (*.m4a)|*.m4a",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        Preview.Pause();
        StopCutPreview();
        SetBusy(true);
        ExportStatus.Text = "Exporting…";
        try
        {
            string source = TrackPath;
            await Task.Run(() => TrackExport.Save(source, dialog.FileName, excerpt,
                cut ? TrackExport.SelectionMode.Remove : TrackExport.SelectionMode.Keep));
            ExportStatus.Text = $"Saved {Path.GetFileName(dialog.FileName)}";
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            ExportStatus.Text = $"Export failed. {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _exporting = busy;
        ExportFullTrack.IsEnabled = !busy;
        RefreshExcerpt();
        RefreshRename();
    }

    private async void PreviewCut_Click(object sender, RoutedEventArgs e)
    {
        if (_cutPlayer is not null)
        {
            StopCutPreview();
            return;
        }
        if (_exporting || Preview.Excerpt is not { } range)
            return;
        Preview.Pause();
        SetBusy(true);
        string temporary = Path.Combine(Path.GetTempPath(), $"agnia-cut-{Guid.NewGuid():N}.wav");
        int version = ++_previewVersion;
        try
        {
            string source = TrackPath;
            await Task.Run(() => TrackExport.Save(source, temporary, range, TrackExport.SelectionMode.PreviewRemoval));
            if (version != _previewVersion)
                return;

            var player = new PreviewAudio(temporary, _volume, _normalize, _gains);
            _cutPath = temporary;
            _cutPlayer = player;
            player.Ended += error => Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(player, _cutPlayer))
                    return;
                StopCutPreview();
                if (error is not null)
                    ExportStatus.Text = "Cut preview unavailable.";
            });
            _cutPlaying = true;
            _previewChanged(true);
            player.Play();
            PreviewCut.Content = "Stop cut preview";
            ExportStatus.Text = "Previewing audio around the cut.";
        }
        catch (Exception ex)
        {
            StopCutPreview();
            ExportStatus.Text = ex.Message;
        }
        finally
        {
            if (_cutPath != temporary)
                DeleteCutPreview(temporary);
            SetBusy(false);
        }
    }

    private void StopCutPreview(bool resume = true)
    {
        if (_cutPlayer is not { } player)
            return;
        _cutPlayer = null;
        player.Dispose();
        if (_cutPath is { } path)
            DeleteCutPreview(path);
        _cutPath = null;
        PreviewCut.Content = "Preview cut";
        ExportStatus.Text = string.Empty;
        if (resume && _cutPlaying)
            _previewChanged(false);
        _cutPlaying = false;
        RefreshExcerpt();
    }

    private static void DeleteCutPreview(string path)
    {
        try { File.Delete(path); }
        catch (IOException ex) { Debug.WriteLine(ex); }
        catch (UnauthorizedAccessException ex) { Debug.WriteLine(ex); }
    }

    private static string Format(double seconds) =>
        TimeSpan.FromSeconds(seconds).ToString(@"m\:ss\.f", CultureInfo.InvariantCulture);
}
