using NAudio.Dsp;
using NAudio.Wave;
using System.Diagnostics;
using System.IO;

namespace Agnia.Core;

internal class AudioCore
{
    const ushort windowSize = 2048;
    const ushort batchSize = 1024;
    const byte freqToBinsDivider = 16;

#if !ANDROID
    public static IEnumerable<float> ProcessAudio(string path)
    {
        using AudioFileReader r = new(path);
        var outFormat = new WaveFormat(22050, 1);
        using var resampler = new MediaFoundationResampler(r, outFormat);
        foreach (float value in ProcessSamples(resampler.ToSampleProvider(), CancellationToken.None))
            yield return value;
    }
#endif

    internal static IEnumerable<float> ProcessSamples(ISampleProvider sampleProvider, CancellationToken cancellationToken)
    {
        float[] buffer = new float[windowSize];
        Complex[] complexBuffer = new Complex[batchSize];

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = 0;
            while (read < windowSize)
            {
                int count = sampleProvider.Read(buffer, read, windowSize - read);
                if (count == 0)
                    break;
                read += count;
            }
            if (read < windowSize) break;

            for (int i = 0; i < batchSize; i++)
            {
                complexBuffer[i].X = buffer[i];
                complexBuffer[i].Y = 0;
            }

            FastFourierTransform.FFT(true, 10, complexBuffer);

            for (int i = 0; i < batchSize; i += freqToBinsDivider)
            {
                float sum = 0;
                for (int j = 0; j < freqToBinsDivider; j++)
                {
                    var c = complexBuffer[i + j];
                    sum += MathF.Sqrt(c.X * c.X + c.Y * c.Y);
                }
                yield return sum / freqToBinsDivider;
            }
        }
    }

#if !ANDROID
    internal static IEnumerable<string> GenerateBinFile(string inputPath, string outputPath)
    {
        var files = Clasterizer.CollectMp3Files(inputPath);

        using var fs = new FileStream(outputPath, FileMode.Create);
        using var writer = new BinaryWriter(fs);

        writer.Write(0);

        foreach (var file in files)
        {
            long countPos = fs.Position;
            writer.Write(0);
            int valuesWritten = 0;

            foreach (float val in ProcessAudio(file))
            {
                writer.Write(val);
                valuesWritten++;
            }

            long endPos = fs.Position;
            writer.BaseStream.Position = countPos;
            writer.Write(valuesWritten);
            writer.BaseStream.Position = endPos;

            yield return $"Processed {file}: {valuesWritten} values ({valuesWritten / 64} time frames @ 64 bins)";
        }
    }
#endif
}
