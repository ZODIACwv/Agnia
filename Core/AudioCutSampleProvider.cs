using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Agnia.Core;

internal sealed class AudioCutSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly long _first, _last;
    private readonly float[] _skipBuffer;
    private long _position;

    public WaveFormat WaveFormat => _source.WaveFormat;

    internal static bool CanCut(double duration, double start, double end) =>
        double.IsFinite(duration) && double.IsFinite(start) && double.IsFinite(end) &&
        start >= 0 && end <= duration && end - start >= 0.01 && start + (duration - end) >= 0.01;

    internal AudioCutSampleProvider(ISampleProvider source, double duration, double start, double end)
    {
        if (!CanCut(duration, start, end))
            throw new ArgumentException("Select at least 0.01 seconds to remove and keep at least 0.01 seconds of audio.");
        _source = source;
        var format = source.WaveFormat;
        _first = (long)Math.Round(start * format.SampleRate) * format.Channels;
        _last = (long)Math.Round(end * format.SampleRate) * format.Channels;
        _skipBuffer = new float[4096 * format.Channels];
    }

    internal static ISampleProvider Preview(ISampleProvider source, double duration, double start, double end)
    {
        var cut = new AudioCutSampleProvider(source, duration, start, end);
        double before = Math.Min(3, start);
        double after = Math.Min(3, duration - end);
        return new OffsetSampleProvider(cut)
        {
            SkipOver = TimeSpan.FromSeconds(start - before),
            Take = TimeSpan.FromSeconds(before + after)
        };
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (count == 0)
            return 0;
        int kept = 0;
        if (_position < _first)
        {
            int requested = (int)Math.Min(count, _first - _position);
            kept = _source.Read(buffer, offset, requested);
            _position += kept;
            if (kept < requested || kept == count)
                return kept;
        }
        while (_position < _last)
        {
            int skipped = _source.Read(_skipBuffer, 0, (int)Math.Min(_last - _position, _skipBuffer.Length));
            if (skipped == 0)
                return kept;
            _position += skipped;
        }
        int read = _source.Read(buffer, offset + kept, count - kept);
        _position += read;
        return kept + read;
    }
}
