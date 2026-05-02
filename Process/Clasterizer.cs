using Accord.Statistics.Analysis;
using System.IO;
using System.Numerics;
using Agnia.Entities;
using Agnia.NeuralNetwork;

namespace Agnia.Process;

public class Clasterizer
{
    private readonly EncoderInference encoder = new("C:\\Projects\\Visual Studio\\CSharp\\Agnia\\model.onnx");

    public float[] GetPosition(string path)
    {
        float[] data = [.. AudioProcessor.ProcessAudio(path)];
        float[] pos = encoder.GetCoordinates(data);

        return pos;
    }

    public IEnumerable<TrackPosition> ProcessDirectory(string? dirPath)
    {
        if (!Directory.Exists(dirPath) || dirPath is null) yield break;

        List<TrackPosition> tracks = [];

        foreach (var trackPath in Directory.GetFiles(dirPath))
        {
            TrackPosition track = new(GetPosition(trackPath))
            {
                Name = FormatTrackName(trackPath),
                Tooltip = trackPath,
                Path = trackPath
            };
            yield return track;
            tracks.Add(track);
        }

        CalculateCoordinates(tracks);
    }

    public static List<TrackPosition> GetOrderedByDistanceTracks(List<TrackPosition> allTracks)
    {
        if (allTracks.Count == 0) return [];
        List<TrackPosition> output = [];
        output.Add(allTracks[0]);
        allTracks.RemoveAt(0);

        while (allTracks.Count > 1)
        {
            output.Add(GetNeighbors(output.Last(), allTracks, 1).First());
            allTracks.Remove(output.Last());
        }

        output.Add(allTracks.Last());
        return output;
    }

    public static IEnumerable<TrackPosition> GetNeighbors(TrackPosition target, List<TrackPosition> allTracks, int count = 2) => 
        allTracks
            .Where(t => t != target)
            .OrderBy(t => GetDistance(target.Vector32!, t.Vector32!))
            .Take(count);

    public static float GetDistance(float[] vectorA, float[] vectorB)
    {
        float sum = 0;
        int i = 0;
        int vCount = Vector<float>.Count;

        // SIMD цикл
        for (; i <= vectorA.Length - vCount; i += vCount)
        {
            var va = new Vector<float>(vectorA, i);
            var vb = new Vector<float>(vectorB, i);
            var diff = va - vb;
            sum += System.Numerics.Vector.Dot(diff, diff);
        }

        // Добивка остатка
        for (; i < vectorA.Length; i++)
        {
            float diff = vectorA[i] - vectorB[i];
            sum += diff * diff;
        }

        return MathF.Sqrt(sum);
    }

    public static List<TrackPosition> NormalizePositions(List<TrackPosition> tracks)
    {
        double scope = Math.Max(
            tracks.Max(x => Math.Abs(x.X ?? 0.0)),
            tracks.Max(y => Math.Abs(y.Y ?? 0.0))
        ) * 2;
        foreach (var track in tracks)
        {
            track.X = track.X / scope + 0.5;
            track.Y = track.Y / scope + 0.5;
        }
        return tracks;
    }

    private static void CalculateCoordinates(List<TrackPosition> allTracks)
    {
        // 1. Готовим матрицу: Строки - треки, Столбцы - 32 фичи из нейронки
        // Важно: Accord любит double, так что кастим
        double[][] matrix = [.. allTracks.Select(t => t.Vector32!.Select(v => (double)v).ToArray())];

        // 2. Настраиваем PCA
        var pca = new PrincipalComponentAnalysis()
        {
            Method = PrincipalComponentMethod.Standardize, // Центрирует и нормирует (важно для нейронок)
            NumberOfOutputs = 2
        };

        // 3. Учимся на всем датасете сразу (получаем структуру латентного пространства)
        var result = pca.Learn(matrix);

        // 4. Трансформируем (схлопываем) все данные в 2D
        double[][] projection = result.Transform(matrix);

        // 5. Раскидываем X и Y обратно по трекам
        for (int i = 0; i < allTracks.Count; i++)
        {
            allTracks[i].X = projection[i][0];
            allTracks[i].Y = projection[i][1];
        }
    }

    public static string FormatTrackName(string path, bool cut = true, byte cutLength = 18)
    {
        string s = path.Trim().Split('\\').Last().Replace(".mp3", string.Empty);
        if (s.Length > cutLength && cut)
            s = s[..cutLength] + "...";
        return s;
    }
}
