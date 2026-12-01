using Agnia.Core;
using NAudio.Wave;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Agnia;

public partial class MainWindow
{
    private readonly Dictionary<(string Path, long Stamp), float[]> _waveforms = new();
    private CancellationTokenSource? _waveformRead;
    private float[]? _waveform;
    private string? _waveformTrack;
    private bool _timelineHovered;
    private bool _waveformSpaceOpen;

    private async void LoadPlaybackWaveform(string? path)
    {
        if (TrackPaths.Equals(_waveformTrack, path))
            return;
        _waveformRead?.Cancel();
        _waveformTrack = path;
        _waveform = null;
        UpdateWaveform();
        if (path is null)
            return;

        var request = new CancellationTokenSource();
        _waveformRead = request;
        try
        {
            var key = (path, File.GetLastWriteTimeUtc(path).Ticks);
            if (!_waveforms.TryGetValue(key, out var levels))
            {
                levels = await Task.Run(() =>
                {
                    using var reader = new AudioFileReader(path);
                    return TimelineWaveform.Read(reader, reader.TotalTime.TotalSeconds, request.Token);
                }, request.Token);
                if (request.IsCancellationRequested)
                    return;
                if (_waveforms.Count >= 32)
                    _waveforms.Remove(_waveforms.Keys.First());
                _waveforms[key] = levels;
            }
            _waveform = levels;
            UpdateWaveform();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { Debug.WriteLine($"Timeline waveform unavailable: {ex.Message}"); }
        finally
        {
            if (ReferenceEquals(_waveformRead, request))
                _waveformRead = null;
            request.Dispose();
        }
    }

    private void Timeline_MouseEnter(object sender, MouseEventArgs e)
    {
        _timelineHovered = true;
        UpdateWaveform();
    }

    private void Timeline_MouseLeave(object sender, MouseEventArgs e)
    {
        _timelineHovered = false;
        UpdateWaveform();
    }

    private void UpdateWaveform()
    {
        bool always = _canvasSettings.AlwaysShowWaveform;
        bool show = _waveform is { Length: > 0 } && (always || _timelineHovered);
        bool expand = always || show;
        if (expand != _waveformSpaceOpen)
        {
            _waveformSpaceOpen = expand;
            PanelMotion.Resize(WaveformSpace, expand ? 34 : 0, animate: _canvasSettingsReady);
        }
        if (_waveform is not null)
            TrackWaveform.Update(_waveform, _canvasSettings.WaveformBars);
        PanelMotion.SetShown(TrackWaveform, show, rise: 5);
    }

    private void WaveformStyle_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_canvasSettingsReady)
            return;
        _canvasSettings.WaveformBars = WaveformStylePicker.SelectedIndex == 1;
        UpdateWaveform();
        _canvasSettings.Save();
    }
}
