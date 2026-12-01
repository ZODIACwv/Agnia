using NAudio.Wave;

namespace Agnia.Core;

internal static class TimelineWaveform
{
    internal static float[] Read(ISampleProvider source, double duration, CancellationToken token)
    {
        const int bins = 192;
        if (!double.IsFinite(duration) || duration <= 0)
            return [];

        var format = source.WaveFormat;
        double samplesPerBin = Math.Max(1, duration * format.SampleRate * format.Channels / bins);
        var sums = new double[bins];
        var peaks = new float[bins];
        var counts = new long[bins];
        var buffer = new float[8192 * format.Channels];
        long offset = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            int i = 0;
            while (i < read)
            {
                int bin = Math.Min(bins - 1, (int)(offset / samplesPerBin));
                int end = bin == bins - 1 ? read : i + (int)Math.Min(read - i, Math.Max(1, Math.Ceiling((bin + 1) * samplesPerBin - offset)));
                counts[bin] += end - i;
                offset += end - i;
                for (; i < end; i++)
                {
                    float sample = float.IsFinite(buffer[i]) ? buffer[i] : 0f;
                    sums[bin] += (double)sample * sample;
                    peaks[bin] = Math.Max(peaks[bin], Math.Abs(sample));
                }
            }
        }

        var levels = new float[bins];
        for (int i = 0; i < bins; i++)
            if (counts[i] != 0)
                levels[i] = 0.9f * (float)Math.Sqrt(sums[i] / counts[i]) + 0.1f * peaks[i];
        var sorted = levels.Where(value => value > 0).Order().ToArray();
        if (sorted.Length == 0)
            return levels;

        float reference = sorted[(int)((sorted.Length - 1) * 0.97f)];
        for (int i = 0; i < bins; i++)
            levels[i] = Math.Min(1f, MathF.Log(1f + 7f * levels[i] / reference) / MathF.Log(8f));
        return levels;
    }

    internal static (float First, float Second) BezierHeights(float[] levels, int index)
    {
        float a = levels[index];
        float b = levels[index + 1];
        float min = Math.Min(a, b);
        float max = Math.Max(a, b);
        float before = levels[Math.Max(0, index - 1)];
        float after = levels[Math.Min(levels.Length - 1, index + 2)];
        return (Math.Clamp(a + (b - before) / 6f, min, max),
            Math.Clamp(b - (after - a) / 6f, min, max));
    }
}
