using NAudio.Wave;
using NAudio.Wave.SampleProviders;

internal sealed class PreviewAudio : IDisposable
{
    private readonly AudioFileReader _reader;
    private readonly WaveOutEvent _output = new() { DesiredLatency = 90, NumberOfBuffers = 3 };
    private readonly PlaybackEffects _effects;
    private bool _initialized;
    private float _volume;

    internal PreviewAudio(string path, float volume, bool normalize, float[] gains)
    {
        try
        {
            _reader = new AudioFileReader(path);
            _effects = new PlaybackEffects(_reader);
            ConfigureSound(normalize, gains);
            _volume = volume;
            _output.PlaybackStopped += (_, e) => Ended?.Invoke(e.Exception);
        }
        catch
        {
            _reader?.Dispose();
            _output.Dispose();
            throw;
        }
    }

    internal event Action<Exception?>? Ended;
    internal double Duration => _reader.TotalTime.TotalSeconds;
    internal TimeSpan Position
    {
        get => _reader.CurrentTime;
        set
        {
            _reader.CurrentTime = value;
            _effects.Reset();
        }
    }

    internal float Volume
    {
        set
        {
            _volume = value;
            if (_initialized)
                _output.Volume = value;
        }
    }
    internal void ConfigureSound(bool normalize, float[] gains) => _effects.Configure(normalize, gains);
    internal void Play()
    {
        if (!_initialized)
        {
            _output.Init(new SampleToWaveProvider(_effects));
            _initialized = true;
            _output.Volume = _volume;
        }
        _output.Play();
    }

    internal void Pause()
    {
        if (_initialized)
            _output.Pause();
    }

    public void Dispose()
    {
        _output.Dispose();
        _reader.Dispose();
    }
}
