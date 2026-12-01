using System.Diagnostics;
using System.IO;
using Agnia.Entities;

namespace Agnia.Core;

public partial class Clasterizer
{
    private readonly Lazy<EncoderInference> legacyEncoder =
        new(() => new(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "model.onnx")));

    public float[] GetPosition(string path)
    {
        return ContrastiveEncoder.Available
            ? ContrastiveEncoder.EncodeTrack(path)
            : legacyEncoder.Value.GetCoordinates(AudioCore.ProcessAudio(path).ToArray());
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

    internal static string GetEmbeddingCacheKey(string path) =>
        ContrastiveEncoder.Available ? Path.GetFullPath(path) : GetTrackNameKey(path);

    private static bool IsMp3(string path) =>
        path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);

    private TrackPosition? TryProcessTrack(string trackPath)
    {
        if (!File.Exists(trackPath))
            return null;

        string key = GetEmbeddingCacheKey(trackPath);
        if (TrackCache.Default.TryGet(key, out var cached))
        {
            return new TrackPosition(cached.Vector32)
            {
                Name = FormatTrackName(trackPath, false),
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
                Name = FormatTrackName(trackPath, false),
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
}
