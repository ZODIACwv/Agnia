using NAudio.Dsp;
using NAudio.Wave;

namespace Agnia.Core;

internal static class AudioLevel
{
    internal static readonly int[] EqualizerFrequencies = [60, 250, 1000, 4000, 12000];
    internal const float EqualizerLimit = 12f;

    internal static float[] EqualizerGains(float[]? saved) =>
        EqualizerFrequencies.Select((_, i) => saved is not null && i < saved.Length && float.IsFinite(saved[i])
            ? Math.Clamp(saved[i], -EqualizerLimit, EqualizerLimit) : 0f).ToArray();

    internal static float SmoothGain(float current, float target, double seconds)
    {
        double timeConstant = target < current ? 0.065 : 0.42;
        return current + (target - current) * (float)(1 - Math.Exp(-seconds / timeConstant));
    }

    internal sealed class LoudnessMeter(WaveFormat format)
    {
        private readonly BiQuadFilter[] _highPass = Enumerable.Range(0, format.Channels)
            .Select(_ => BiQuadFilter.HighPassFilter(format.SampleRate, 60, 0.65f)).ToArray();
        private readonly BiQuadFilter[] _shelf = Enumerable.Range(0, format.Channels)
            .Select(_ => BiQuadFilter.HighShelf(format.SampleRate, Math.Min(1500, format.SampleRate * 0.4f), 1f, 4f)).ToArray();
        private int _channel;

        internal float? MeasureGain(float[] buffer, int offset, int count)
        {
            double squares = 0;
            float peak = 0;
            for (int i = offset; i < offset + count; i++)
            {
                float raw = buffer[i];
                peak = Math.Max(peak, Math.Abs(raw));
                float weighted = _shelf[_channel].Transform(_highPass[_channel].Transform(raw));
                squares += (double)weighted * weighted;
                if (++_channel == _highPass.Length)
                    _channel = 0;
            }
            double rms = count > 0 ? Math.Sqrt(squares / count) : 0;
            if (rms < 0.0015 || peak == 0)
                return null;
            return Math.Min((float)Math.Clamp(0.126 / rms, 0.10, 4.0), 0.97f / peak);
        }
    }

    internal sealed class LoudnessTimeline
    {
        private const double BlockSeconds = 0.125;
        private const int StartupBlocks = 8;
        private readonly List<float?> _gains = [];
        private readonly TaskCompletionSource<float?> _initial = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task<float?> InitialGain => _initial.Task;
        internal void Complete() => _initial.TrySetResult(null);

        internal void Analyze(ISampleProvider source, CancellationToken token)
        {
            var format = source.WaveFormat;
            var meter = new LoudnessMeter(format);
            int frames = Math.Max(1, (int)Math.Round(format.SampleRate * BlockSeconds));
            var buffer = new float[frames * format.Channels];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                float? gain = meter.MeasureGain(buffer, 0, read);
                lock (_gains)
                {
                    _gains.Add(gain);
                    if (_gains.Count <= StartupBlocks && (gain.HasValue || _gains.Count == StartupBlocks))
                        _initial.TrySetResult(gain);
                }
            }
            Complete();
        }

        internal float? GainAt(double seconds)
        {
            double block = Math.Max(0, seconds) / BlockSeconds;
            int index = (int)block;
            lock (_gains)
            {
                if (index >= _gains.Count)
                    return _gains.Count > 0 && index == _gains.Count ? _gains[^1] : null;
                var current = _gains[index];
                var next = index + 1 < _gains.Count ? _gains[index + 1] : null;
                if (current is { } first && next is { } second)
                    return first + (second - first) * (float)(block - index);
                // Set the gain before the first sound after a quiet lead-in.
                return current ?? next ?? (index + 2 < _gains.Count ? _gains[index + 2] : null);
            }
        }
    }
}
