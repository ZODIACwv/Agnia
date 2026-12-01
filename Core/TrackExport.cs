using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.IO;

namespace Agnia.Core;

internal static class TrackExport
{
    internal enum SelectionMode { Keep, Remove, PreviewRemoval }

    internal static void Save(string source, string destination, (double Start, double End)? excerpt,
        SelectionMode mode = SelectionMode.Keep)
    {
        destination = Path.GetFullPath(destination);
        if (string.Equals(Path.GetFullPath(source), destination, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a different file name to keep the original track.");

        string extension = Path.GetExtension(destination).ToLowerInvariant();
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".agnia-{Guid.NewGuid():N}{extension}");
        try
        {
            using var reader = new AudioFileReader(source);
            ISampleProvider samples = reader;
            if (excerpt is { } range)
            {
                double end = Math.Min(range.End, reader.TotalTime.TotalSeconds);
                if (!double.IsFinite(range.Start) || !double.IsFinite(end) || range.Start < 0 || end - range.Start < 0.01)
                    throw new ArgumentException("Choose an excerpt at least 0.01 seconds long.");
                double duration = reader.TotalTime.TotalSeconds;
                samples = mode switch
                {
                    SelectionMode.Remove => new AudioCutSampleProvider(reader, duration, range.Start, end),
                    SelectionMode.PreviewRemoval => AudioCutSampleProvider.Preview(reader, duration, range.Start, end),
                    _ => new OffsetSampleProvider(reader)
                    {
                        SkipOver = TimeSpan.FromSeconds(range.Start),
                        Take = TimeSpan.FromSeconds(end - range.Start)
                    }
                };
            }

            if (extension is ".mp3" or ".m4a" && samples.WaveFormat.SampleRate is not (44100 or 48000))
                samples = new WdlResamplingSampleProvider(samples, 44100);
            var audio = new SampleToWaveProvider16(samples);
            switch (extension)
            {
                case ".wav": WaveFileWriter.CreateWaveFile(temporary, audio); break;
                case ".mp3": MediaFoundationEncoder.EncodeToMp3(audio, temporary, 192000); break;
                case ".m4a": MediaFoundationEncoder.EncodeToAac(audio, temporary, 160000); break;
                default: throw new ArgumentException("Choose WAV, MP3, or M4A.");
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
