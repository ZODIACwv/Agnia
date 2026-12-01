using Agnia.Core;
using NAudio.Dsp;
using NAudio.Wave;

internal sealed class PlaybackEffects(ISampleProvider source) : ISampleProvider
{
    private sealed record Options(bool Normalize, float[] Gains);
    private Options _options = new(false, AudioLevel.EqualizerGains(null));
    private Options? _applied;
    private BiQuadFilter[][] _filters = [];
    private float _preamp = 1f;
    private float _gain = 1f;
    private bool _initializedGain;
    private int _reset;
    private AudioLevel.LoudnessMeter? _meter;

    public WaveFormat WaveFormat => source.WaveFormat;

    internal void Configure(bool normalize, float[] gains) =>
        Volatile.Write(ref _options, new Options(normalize, gains));

    internal void Reset() => Interlocked.Exchange(ref _reset, 1);

    public int Read(float[] buffer, int offset, int count)
    {
        var options = Volatile.Read(ref _options);
        bool reset = Interlocked.Exchange(ref _reset, 0) != 0;
        if (reset || !ReferenceEquals(options, _applied))
            Apply(options, reset);

        int read = source.Read(buffer, offset, count);
        if (read == 0 || !options.Normalize && _filters.Length == 0)
            return read;

        int channels = WaveFormat.Channels;
        for (int i = 0; i < read; i++)
        {
            float value = buffer[offset + i];
            if (_filters.Length != 0)
            {
                value *= _preamp;
                foreach (var filter in _filters[i % channels])
                    value = filter.Transform(value);
            }
            buffer[offset + i] = value;
        }

        int blockSize = options.Normalize ? Math.Max(1, WaveFormat.SampleRate / 20) * channels : read;
        for (int first = 0; first < read; first += blockSize)
        {
            int length = Math.Min(blockSize, read - first);
            float before = _gain;
            if (options.Normalize && _meter!.MeasureGain(buffer, offset + first, length) is { } target)
            {
                if (!_initializedGain)
                    before = _gain = target;
                else
                    _gain = AudioLevel.SmoothGain(_gain, target, length / (double)(WaveFormat.SampleRate * channels));
                _initializedGain = true;
            }

            int end = first + length;
            float delta = (_gain - before) / Math.Max(1, length / channels);
            for (int i = first; i < end; i += channels)
            {
                before += delta;
                for (int channel = 0; channel < channels && i + channel < end; channel++)
                    buffer[offset + i + channel] = Math.Clamp(buffer[offset + i + channel] * before, -0.98f, 0.98f);
            }
        }
        return read;
    }

    private void Apply(Options options, bool reset)
    {
        var bands = AudioLevel.EqualizerFrequencies.Select((frequency, index) => (Frequency: frequency, Gain: options.Gains[index]))
            .Where(band => band.Gain != 0f && band.Frequency < WaveFormat.SampleRate * 0.45f).ToArray();
        _filters = bands.Length == 0 ? [] : Enumerable.Range(0, WaveFormat.Channels)
            .Select(_ => bands.Select(band => BiQuadFilter.PeakingEQ(WaveFormat.SampleRate, band.Frequency, 0.85f, band.Gain)).ToArray())
            .ToArray();
        float boost = bands.Select(band => band.Gain).DefaultIfEmpty(0f).Max();
        _preamp = MathF.Pow(10f, -Math.Max(0f, boost) / 20f);
        if (reset || _applied?.Normalize != options.Normalize)
        {
            _gain = 1f;
            _initializedGain = false;
            _meter = options.Normalize ? new AudioLevel.LoudnessMeter(WaveFormat) : null;
        }
        _applied = options;
    }
}
