using System.Diagnostics;
using System.IO;

namespace Agnia.NeuralNetwork;

internal static class DatasetGenerator
{
    internal static void GenerateBin(string inputPath, string outputPath)
    {
        var files = Directory.GetFiles(inputPath, "*.mp3");

        // FileMode.Create всегда затирает старый файл, это правильно
        using var fs = new FileStream(outputPath, FileMode.Create);
        using var writer = new BinaryWriter(fs);

        foreach (var file in files)
        {
            writer.Write((uint)file.GetHashCode());

            long countPos = fs.Position;
            writer.Write(0); // Заглушка под количество фреймов

            int framesInThisTrack = 0;

            foreach (float val in AudioProcessor.ProcessAudio(file))
            {
                writer.Write(val);
                framesInThisTrack++;
            }

            // КРИТИЧНО: Сначала сбрасываем буфер райтера на диск
            writer.Flush();

            long endPos = fs.Position;

            // Прыгаем назад через BaseStream, так надежнее
            writer.BaseStream.Position = countPos;
            writer.Write(framesInThisTrack);

            // Возвращаемся в конец
            writer.BaseStream.Position = endPos;

            Debug.WriteLine($"Processed {file}: {framesInThisTrack} frames");
        }
    }
}
