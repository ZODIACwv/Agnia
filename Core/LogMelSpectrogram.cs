using NAudio.Dsp;
using NAudio.Wave;
using System.IO;

namespace Agnia.Core;

internal static class LogMelSpectrogram
{
    internal const int Bins = 64;
    internal const int ClipFrames = 512;
    internal const int SampleRate = 22050;
    private const int FftBits = 10;
    private const int FftSize = 1 << FftBits;
    private const int Hop = 512;
    private static readonly float[] Window = Enumerable.Range(0, FftSize)
        .Select(i => (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / FftSize))).ToArray();
    private static readonly (int Start, float[] Weights)[] Filters = CreateFilters();

#if !ANDROID
    internal static float[] ReadTrack(string path)
    {
        using var reader = new AudioFileReader(path);
        using var resampler = new MediaFoundationResampler(reader, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1))
        {
            ResamplerQuality = 60
        };
        return ReadSamples(resampler.ToSampleProvider(), CancellationToken.None);
    }
#endif

    internal static float[] ReadSamples(ISampleProvider source, CancellationToken cancellationToken)
    {
        float[] frame = new float[FftSize];
        Complex[] spectrum = new Complex[FftSize];
        float[] power = new float[FftSize / 2 + 1];
        List<float> result = [];
        int read = ReadSamples(source, frame, 0);
        if (read == 0)
            throw new InvalidDataException("The track contains no decoded audio.");

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < FftSize; i++)
                spectrum[i] = new Complex { X = frame[i] * Window[i] };
            FastFourierTransform.FFT(true, FftBits, spectrum);
            for (int i = 0; i < power.Length; i++)
            {
                var bin = spectrum[i];
                // NAudio scales the forward FFT by 1/N. Match abs(rfft)^2 / N.
                power[i] = (bin.X * bin.X + bin.Y * bin.Y) * FftSize;
            }
            foreach (var (start, weights) in Filters)
            {
                float sum = 0;
                for (int i = 0; i < weights.Length; i++)
                    sum += weights[i] * power[start + i];
                result.Add((float)Math.Log(1.0 + 100.0 * sum));
            }

            if (read < FftSize)
                break;
            Array.Copy(frame, Hop, frame, 0, FftSize - Hop);
            if (ReadSamples(source, frame, FftSize - Hop) < FftSize)
                break;
        }
        return result.ToArray();
    }

    private static int ReadSamples(ISampleProvider source, float[] frame, int offset)
    {
        while (offset < frame.Length)
        {
            int count = source.Read(frame, offset, frame.Length - offset);
            if (count == 0)
                break;
            offset += count;
        }
        return offset;
    }

    private static (int, float[])[] CreateFilters()
    {
        static double Mel(double hz) => 2595 * Math.Log10(1 + hz / 700);
        double melMin = Mel(30);
        double melMax = Mel(10000);
        double[] edges = Enumerable.Range(0, Bins + 2)
            .Select(i => 700 * (Math.Pow(10, (melMin + (melMax - melMin) * i / (Bins + 1)) / 2595) - 1))
            .ToArray();
        var filters = new (int, float[])[Bins];
        for (int band = 0; band < Bins; band++)
        {
            var (left, center, right) = (edges[band], edges[band + 1], edges[band + 2]);
            int first = (int)Math.Ceiling(left * FftSize / SampleRate);
            int last = (int)Math.Floor(right * FftSize / SampleRate);
            float[] weights = new float[last - first + 1];
            for (int bin = first; bin <= last; bin++)
            {
                double hz = (double)bin * SampleRate / FftSize;
                weights[bin - first] = (float)Math.Max(0, Math.Min((hz - left) / (center - left), (right - hz) / (right - center)));
            }
            filters[band] = (first, weights);
        }
        return filters;
    }
}
