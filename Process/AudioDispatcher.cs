using NAudio.Wave;
using System.Diagnostics;
using Agnia.Core;
using NAudio.Wave.SampleProviders;

public class AudioDispatcher : IDisposable
{
    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0f, 1f);
            if (_output is WaveOutEvent waveOut)
                waveOut.Volume = _volume;
        }
    }
    public record PlaybackChange(string Path, string? PreviousPath, TimeSpan PreviousTime, bool Manual);
    internal record QueueEntry(string Path, Guid? Id = null);
    internal record RenamePlayback(Guid? EntryId, TimeSpan Time, bool WasPlaying);
    public Action<PlaybackChange>? OnTrackChanged;
    public Action<Action>? DispatchPlayback;
    public float Progress => _reader is { Length: > 0 } ? (float)_reader.Position / _reader.Length : 0;
    public string? NowPlaying { get; private set; }
    internal Guid? CurrentEntryId { get; private set; }
    public bool IsPlaying { get; private set; }
    public TimeSpan? CurrentTrackDuration => _reader?.TotalTime;
    public TimeSpan CurrentTime => _reader?.CurrentTime ?? TimeSpan.Zero;

    private IWavePlayer? _output;
    private AudioFileReader? _reader;
    private PlaybackEffects? _effects;
    private float[] _equalizer = AudioLevel.EqualizerGains(null);
    private bool _normalize;
    private readonly List<QueueEntry> _playlist = [];
    private int _currentIndex = -1;
    private float _volume = 0.75f;
    private bool _isChanging;

    internal void ConfigureSound(bool normalize, float[]? equalizer)
    {
        _normalize = normalize;
        _equalizer = AudioLevel.EqualizerGains(equalizer);
        _effects?.Configure(_normalize, _equalizer);
    }

    public void SetPlaylist(IEnumerable<string> tracks) => SetPlaylist(tracks.Select(path => new QueueEntry(path)));

    internal void SetPlaylist(IEnumerable<QueueEntry> tracks)
    {
        _playlist.Clear();
        _playlist.AddRange(tracks);

        if (_playlist.Count == 0)
        {
            Stop();
            return;
        }

        _currentIndex = CurrentEntryId is { } entryId
            ? _playlist.FindIndex(entry => entry.Id == entryId)
            : -1;
        if (_currentIndex < 0)
            _currentIndex = _playlist.FindIndex(entry => entry.Id is null &&
                string.Equals(entry.Path, NowPlaying, StringComparison.OrdinalIgnoreCase));
        if (_currentIndex >= 0)
            CurrentEntryId = _playlist[_currentIndex].Id;
    }

    public void AddToPlaylist(IEnumerable<string> tracks)
    {
        foreach (var path in tracks)
        {
            _playlist.Add(new QueueEntry(path));
        }
    }

    public void Next(bool manual = false) =>
        PlayIndex(_playlist.Count == 0 ? -1 : (_currentIndex + 1) % _playlist.Count, manual);

    public void Previous(bool manual = false)
    {
        if (_playlist.Count == 0) return;
        if (Progress * (_reader?.TotalTime.TotalSeconds ?? 0) > 5) { Seek(0); return; }
        PlayIndex((_currentIndex <= 0 ? _playlist.Count : _currentIndex) - 1, manual);
    }

    private void PlayIndex(int index, bool manual)
    {
        if (index < 0 || index >= _playlist.Count) return;
        OpenTrack(_playlist[index], index, manual);
    }

    private void OpenTrack(QueueEntry entry, int index, bool manual, bool play = true,
        TimeSpan? position = null, bool notify = true)
    {
        if (_isChanging) return;
        string? previous = IsPlaying ? NowPlaying : null;
        TimeSpan previousTime = previous is null ? TimeSpan.Zero : CurrentTime;

        _isChanging = true;
        StopInternal();

        _currentIndex = index;
        var path = entry.Path;

        try
        {
            _reader = new AudioFileReader(path);
            if (position is { } offset)
                _reader.CurrentTime = offset <= _reader.TotalTime ? offset : _reader.TotalTime;
            _output = new WaveOutEvent();
            _output.Volume = _volume;
            _output.PlaybackStopped += OnPlaybackStopped;
            _effects = new PlaybackEffects(_reader);
            _effects.Configure(_normalize, _equalizer);
            _output.Init(new SampleToWaveProvider(_effects));
            if (play)
                _output.Play();
            NowPlaying = path;
            CurrentEntryId = entry.Id;
            IsPlaying = play;
            if (notify)
                OnTrackChanged?.Invoke(new PlaybackChange(path, previous, previousTime, manual));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error on {path}: {ex.Message}");
            IsPlaying = false;
            NowPlaying = null;
            CurrentEntryId = null;
            StopInternal();
        }
        finally { _isChanging = false; }
    }

    public void PlaySpecificTrack(string path, bool manual = false)
    {
        int index = _playlist.FindIndex(candidate => string.Equals(candidate.Path, path, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;
        PlayIndex(index, manual);
    }

    internal void PlayPlaylistEntry(Guid id) => PlayIndex(_playlist.FindIndex(entry => entry.Id == id), manual: true);

    internal RenamePlayback? ReleaseForRename(string path)
    {
        if (!string.Equals(path, NowPlaying, StringComparison.OrdinalIgnoreCase))
            return null;
        var checkpoint = new RenamePlayback(CurrentEntryId, CurrentTime, IsPlaying);
        Stop();
        return checkpoint;
    }

    internal void RestoreAfterRename(string path, RenamePlayback checkpoint)
    {
        int index = _playlist.FindIndex(entry => entry.Id == checkpoint.EntryId &&
            string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase));
        OpenTrack(new QueueEntry(path, checkpoint.EntryId), index, manual: false, play: checkpoint.WasPlaying,
            position: checkpoint.Time, notify: false);
    }

    private void OnPlaybackStopped(object? s, StoppedEventArgs e)
    {
        void Advance()
        {
            if (!ReferenceEquals(s, _output) || !IsPlaying || _isChanging)
                return;
            IsPlaying = false;
            Next();
        }

        if (DispatchPlayback is not null)
            DispatchPlayback(Advance);
        else
            Task.Run(Advance);
    }

    private void StopInternal()
    {
        if (_output != null)
        {
            _output.PlaybackStopped -= OnPlaybackStopped;
            _output.Volume = _volume;
            _output.Stop();
            _output.Dispose();
            _output = null;
        }
        _reader?.Dispose();
        _reader = null;
        _effects = null;
    }

    public void Seek(double seconds) 
    { 
        if (_reader != null)
        {
            _reader.CurrentTime = TimeSpan.FromSeconds(seconds);
            _effects?.Reset();
        }
    }

    public void Pause() 
    { 
        IsPlaying = false; 
        _output?.Pause(); 
    }
    
    public void Continue() 
    { 
        if (_output != null) 
        { 
            IsPlaying = true; 
            _output.Play(); 
        }
        else if (_playlist.Count > 0)
        {
            PlayIndex(Math.Max(_currentIndex, 0), manual: false);
        }
    }
    
    public void Stop() 
    { 
        IsPlaying = false; 
        StopInternal(); 
        _currentIndex = -1; 
        NowPlaying = null;
        CurrentEntryId = null;
    }

    public void Dispose()
    {
        StopInternal();
        GC.SuppressFinalize(this);
    }
}
