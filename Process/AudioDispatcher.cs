using NAudio.Wave;
using System.Diagnostics;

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
    public Action<string>? OnTrackChanged;
    public float Progress => _reader is { Length: > 0 } ? (float)_reader.Position / _reader.Length : 0;
    public string? NowPlaying => (uint)_currentIndex < (uint)_playlist.Count ? _playlist[_currentIndex] : null;
    public bool IsPlaying { get; private set; }
    public TimeSpan? CurrentTrackDuration => _reader?.TotalTime;
    public TimeSpan CurrentTime => _reader?.CurrentTime ?? TimeSpan.Zero;

    private IWavePlayer? _output;
    private AudioFileReader? _reader;
    private readonly List<string> _playlist = [];
    private int _currentIndex = -1;
    private float _volume = 0.75f;
    private bool _isChanging;

    public void SetPlaylist(IEnumerable<string> tracks)
    {
        string? currentPath = NowPlaying;

        _playlist.Clear();
        _playlist.AddRange(tracks);

        if (_playlist.Count == 0)
        {
            Stop();
            return;
        }

        if (currentPath is not null)
        {
            int idx = _playlist.FindIndex(p => string.Equals(p, currentPath, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _currentIndex = idx;
                return;
            }
        }

        _isChanging = true;
        StopInternal();

        _currentIndex = 0;
        var path = _playlist[_currentIndex];

        try
        {
            _reader = new AudioFileReader(path);
            _output = new WaveOutEvent();
            _output.Volume = _volume;
            _output.PlaybackStopped += OnPlaybackStopped;
            _output.Init(_reader);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error on {path}: {ex.Message}");
            IsPlaying = false;
        }
        finally { _isChanging = false; }
    }

    public void AddToPlaylist(IEnumerable<string> tracks)
    {
        foreach (var path in tracks)
        {
            if (!_playlist.Exists(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)))
                _playlist.Add(path);
        }
    }

    public void Next() => PlayIndex(_playlist.Count == 0 ? -1 : (_currentIndex + 1) % _playlist.Count);

    public void Previous()
    {
        if (_playlist.Count == 0) return;
        if (Progress * (_reader?.TotalTime.TotalSeconds ?? 0) > 5) { Seek(0); return; }
        PlayIndex((_currentIndex - 1 + _playlist.Count) % _playlist.Count);
    }

    private void PlayIndex(int index)
    {
        if (index < 0 || index >= _playlist.Count || _isChanging) return;

        _isChanging = true;
        StopInternal();

        _currentIndex = index;
        var path = _playlist[_currentIndex];

        try
        {
            _reader = new AudioFileReader(path);
            _output = new WaveOutEvent();
            _output.Volume = _volume;
            _output.PlaybackStopped += OnPlaybackStopped;
            _output.Init(_reader);
            _output.Play();
            IsPlaying = true;
            OnTrackChanged?.Invoke(path);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error on {path}: {ex.Message}");
            IsPlaying = false;
        }
        finally { _isChanging = false; }
    }

    public void PlaySpecificTrack(string path)
    {
        int index = _playlist.IndexOf(path);
        if (index < 0) return;
        PlayIndex(index);
    }

    private void OnPlaybackStopped(object? s, StoppedEventArgs e)
    {
        if (!IsPlaying || _isChanging) return;

        IsPlaying = false;
        Task.Run(Next);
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
    }

    public void Seek(double seconds) 
    { 
        if (_reader != null) 
            _reader.CurrentTime = TimeSpan.FromSeconds(seconds); 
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
    }
    
    public void Stop() 
    { 
        IsPlaying = false; 
        StopInternal(); 
        _currentIndex = -1; 
    }

    public void Dispose()
    {
        StopInternal();
        GC.SuppressFinalize(this);
    }
}