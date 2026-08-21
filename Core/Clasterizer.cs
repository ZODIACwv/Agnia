using Accord.Statistics.Analysis;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using Agnia.Entities;

namespace Agnia.Core;

public class Clasterizer
{
    private readonly EncoderInference encoder = new(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "model.onnx"));

    public float[] GetPosition(string path)
    {
        float[] data = [.. AudioCore.ProcessAudio(path)];
        float[] pos = encoder.GetCoordinates(data);

        return pos;
    }

    /// <summary>
    /// Recursively collects every .mp3 under <paramref name="dirPath"/>.
    /// Inaccessible subfolders are skipped rather than aborting the scan.
    /// </summary>
    public static List<string> CollectMp3Files(string dirPath)
    {
        List<string> files = [];
        if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
            return files;

        Stack<string> stack = new();
        stack.Push(dirPath);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current, "*.mp3"))
                    files.Add(file);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Cannot read files in '{current}': {ex.Message}");
            }

            try
            {
                foreach (var sub in Directory.EnumerateDirectories(current))
                    stack.Push(sub);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Cannot read directories in '{current}': {ex.Message}");
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    /// <summary>
    /// Encodes every mp3 in the directory (recursive). Existing tracks are ignored —
    /// the caller is expected to replace its list. Coordinates are not assigned here;
    /// call <see cref="CalculateCoordinates"/> on the full set afterwards.
    /// </summary>
    public IEnumerable<TrackPosition> ProcessDirectory(string? dirPath) =>
        ProcessFiles(CollectMp3Files(dirPath ?? string.Empty));

    /// <summary>
    /// Encodes only mp3 files whose names are not already present in
    /// <paramref name="existingTracks"/>. Already processed tracks are left untouched.
    /// </summary>
    public IEnumerable<TrackPosition> AppendDirectory(string? dirPath, IEnumerable<TrackPosition> existingTracks) =>
        AppendFiles(CollectMp3Files(dirPath ?? string.Empty), existingTracks);

    /// <summary>
    /// Encodes the given files from scratch (no skip). Intended for a full reload
    /// of an explicit file list.
    /// </summary>
    public IEnumerable<TrackPosition> ProcessFiles(IEnumerable<string> filePaths)
    {
        foreach (var trackPath in filePaths.Where(IsMp3))
        {
            var track = TryProcessTrack(trackPath);
            if (track is not null)
                yield return track;
        }
    }

    /// <summary>
    /// Encodes only files whose names are not already in <paramref name="existingTracks"/>.
    /// Comparison is by file name (without path), case-insensitive.
    /// </summary>
    public IEnumerable<TrackPosition> AppendFiles(IEnumerable<string> filePaths, IEnumerable<TrackPosition> existingTracks)
    {
        HashSet<string> existingNames = new(
            existingTracks.Select(GetTrackNameKey).Where(n => n.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        foreach (var trackPath in filePaths.Where(IsMp3))
        {
            if (existingNames.Contains(GetTrackNameKey(trackPath)))
                continue;

            var track = TryProcessTrack(trackPath);
            if (track is null)
                continue;

            existingNames.Add(GetTrackNameKey(trackPath));
            yield return track;
        }
    }

    public static string GetTrackNameKey(TrackPosition track) =>
        track.Path is not null ? GetTrackNameKey(track.Path) : (track.Name ?? string.Empty);

    public static string GetTrackNameKey(string path) =>
        Path.GetFileName(path);

    private static bool IsMp3(string path) =>
        path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);

    private TrackPosition? TryProcessTrack(string trackPath)
    {
        string key = GetTrackNameKey(trackPath);
        if (TrackCache.Default.TryGet(key, out var cached))
        {
            return new TrackPosition(cached.Vector32)
            {
                Name = FormatTrackName(trackPath),
                Tooltip = trackPath,
                Path = trackPath,
                X = cached.X,
                Y = cached.Y
            };
        }

        try
        {
            var track = new TrackPosition(GetPosition(trackPath))
            {
                Name = FormatTrackName(trackPath),
                Tooltip = trackPath,
                Path = trackPath
            };
            TrackCache.Default.Upsert(track);
            return track;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to process '{trackPath}': {ex.Message}");
            return null;
        }
    }

    public static List<TrackPosition> GetOrderedByDistanceTracks(List<TrackPosition> allTracks)
    {
        if (allTracks.Count <= 1)
            return [.. allTracks];

        List<TrackPosition> remaining = [.. allTracks];
        List<TrackPosition> output = [remaining[0]];
        remaining.RemoveAt(0);

        while (remaining.Count > 0)
        {
            var next = GetNeighbors(output.Last(), remaining, 1).First();
            output.Add(next);
            int idx = remaining.FindIndex(t => ReferenceEquals(t, next));
            if (idx >= 0)
                remaining.RemoveAt(idx);
            else
                remaining.RemoveAt(0);
        }

        return output;
    }

    public static IEnumerable<TrackPosition> GetNeighbors(TrackPosition target, List<TrackPosition> allTracks, int count = 2) =>
        allTracks
            .Where(t => !ReferenceEquals(t, target))
            .OrderBy(t => GetDistance(target.Vector32!, t.Vector32!))
            .Take(count);

    public static float GetDistance(float[] vectorA, float[] vectorB)
    {
        float sum = 0;
        int i = 0;
        int vCount = Vector<float>.Count;

        for (; i <= vectorA.Length - vCount; i += vCount)
        {
            var va = new Vector<float>(vectorA, i);
            var vb = new Vector<float>(vectorB, i);
            var diff = va - vb;
            sum += Vector.Dot(diff, diff);
        }

        for (; i < vectorA.Length; i++)
        {
            float diff = vectorA[i] - vectorB[i];
            sum += diff * diff;
        }

        return MathF.Sqrt(sum);
    }

    public static List<TrackPosition> NormalizePositions(List<TrackPosition> tracks)
    {
        if (tracks.Count == 0)
            return tracks;

        double maxAbs = Math.Max(
            tracks.Max(x => Math.Abs(x.X ?? 0.0)),
            tracks.Max(y => Math.Abs(y.Y ?? 0.0))
        );

        if (maxAbs < 1e-12)
        {
            foreach (var track in tracks)
            {
                track.X = 0.5;
                track.Y = 0.5;
            }
            return tracks;
        }

        double scope = maxAbs * 2;
        foreach (var track in tracks)
        {
            track.X = track.X / scope + 0.5;
            track.Y = track.Y / scope + 0.5;
        }
        return tracks;
    }

    public static void CalculateCoordinates(List<TrackPosition> allTracks)
    {
        if (allTracks.Count == 0)
            return;

        // PCA with 2 outputs needs at least 3 samples (rank of centered data is n-1).
        if (allTracks.Count < 3)
        {
            PlaceOnCircle(allTracks);
            return;
        }

        try
        {
            double[][] matrix = [.. allTracks.Select(t => t.Vector32!.Select(v => (double)v).ToArray())];

            var pca = new PrincipalComponentAnalysis()
            {
                Method = PrincipalComponentMethod.Standardize,
                NumberOfOutputs = 2
            };

            var result = pca.Learn(matrix);
            double[][] projection = result.Transform(matrix);

            for (int i = 0; i < allTracks.Count; i++)
            {
                allTracks[i].X = projection[i][0];
                allTracks[i].Y = projection[i][1];
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"PCA failed ({allTracks.Count} tracks): {ex.Message}");
            PlaceOnCircle(allTracks);
        }
    }

    private static void PlaceOnCircle(List<TrackPosition> tracks)
    {
        if (tracks.Count == 1)
        {
            tracks[0].X = 0;
            tracks[0].Y = 0;
            return;
        }

        for (int i = 0; i < tracks.Count; i++)
        {
            double angle = 2 * Math.PI * i / tracks.Count;
            tracks[i].X = Math.Cos(angle);
            tracks[i].Y = Math.Sin(angle);
        }
    }

    public static string FormatTrackName(string path, bool cut = true, byte cutLength = 18)
    {
        string s = Path.GetFileNameWithoutExtension(path);
        if (s.Length > cutLength && cut)
            s = s[..cutLength] + "...";
        return s;
    }
}
