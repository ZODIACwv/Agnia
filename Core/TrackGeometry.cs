using Accord.Statistics.Analysis;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using Agnia.Entities;

namespace Agnia.Core;

public partial class Clasterizer
{
    public static List<TrackPosition> GetOrderedByDistanceTracks(List<TrackPosition> allTracks,
        Func<TrackPosition, float[]>? project = null, Func<string?, string?, float>? transitionWeight = null,
        bool preserveFirstTrack = true)
    {
        if (allTracks.Count <= 1)
            return [.. allTracks];

        var vectors = allTracks.Select(t => project?.Invoke(t) ?? t.Vector32).ToArray();
        var remaining = Enumerable.Range(1, allTracks.Count - 1).ToList();
        var output = new List<TrackPosition>(allTracks.Count) { allTracks[0] };
        int current = 0;
        float Score(int from, int to)
        {
            float weight = transitionWeight?.Invoke(allTracks[from].Path, allTracks[to].Path) ?? 1f;
            if (weight == 0f)
                return float.NegativeInfinity;
            if (float.IsPositiveInfinity(weight))
                return weight;
            return GetDistance(vectors[from], vectors[to]) * weight;
        }

        while (remaining.Count > 0)
        {
            int next = 0;
            float closest = Score(current, remaining[0]);
            for (int i = 1; i < remaining.Count; i++)
            {
                float distance = Score(current, remaining[i]);
                if (distance < closest)
                {
                    closest = distance;
                    next = i;
                }
            }
            current = remaining[next];
            output.Add(allTracks[current]);
            remaining.RemoveAt(next);
        }

        return transitionWeight is null ? output : SeparateNegativeNeighbors(output, transitionWeight, preserveFirstTrack);
    }

    private static List<TrackPosition> SeparateNegativeNeighbors(List<TrackPosition> tracks,
        Func<string?, string?, float> weight, bool preserveFirstTrack)
    {
        int Conflict(TrackPosition first, TrackPosition second) =>
            float.IsPositiveInfinity(weight(first.Path, second.Path)) ? 1 : 0;

        if (!tracks.Zip(tracks.Skip(1), Conflict).Contains(1))
            return tracks;

        var blocks = new List<List<TrackPosition>>();
        foreach (var track in tracks)
        {
            if (blocks.Count == 0 || weight(blocks[^1][^1].Path, track.Path) != 0f)
                blocks.Add([]);
            blocks[^1].Add(track);
        }

        // Reverse whole blocks to replace a forbidden edge without breaking a link.
        bool improved;
        do
        {
            improved = false;
            for (int first = preserveFirstTrack ? 1 : 0; first < blocks.Count && !improved; first++)
            {
                var before = first > 0 ? blocks[first - 1][^1] : null;
                var start = blocks[first][0];
                int left = before is null ? 0 : Conflict(before, start);
                for (int last = first; last < blocks.Count; last++)
                {
                    if (last == first && blocks[first].Count == 1)
                        continue;
                    var end = blocks[last][^1];
                    var after = last + 1 < blocks.Count ? blocks[last + 1][0] : null;
                    int oldConflicts = left + (after is null ? 0 : Conflict(end, after));
                    if (oldConflicts == 0)
                        continue;
                    int newConflicts = (before is null ? 0 : Conflict(before, end)) +
                        (after is null ? 0 : Conflict(start, after));
                    if (newConflicts >= oldConflicts)
                        continue;

                    blocks.Reverse(first, last - first + 1);
                    for (int i = first; i <= last; i++)
                        blocks[i].Reverse();
                    improved = true;
                    break;
                }
            }
        } while (improved && blocks.Zip(blocks.Skip(1), (a, b) => Conflict(a[^1], b[0])).Contains(1));

        var result = blocks.SelectMany(block => block).ToList();
        if (result.Count <= 12 && result.Zip(result.Skip(1), Conflict).Contains(1))
            return FindConflictFreeOrder(result, weight, preserveFirstTrack) ?? result;
        return result;
    }

    private static List<TrackPosition>? FindConflictFreeOrder(List<TrackPosition> tracks,
        Func<string?, string?, float> weight, bool preserveFirstTrack)
    {
        int all = (1 << tracks.Count) - 1;
        var groups = new int[tracks.Count];
        var forbidden = new int[tracks.Count];
        for (int first = 0; first < tracks.Count; first++)
            for (int second = 0; second < tracks.Count; second++)
            {
                float pair = weight(tracks[first].Path, tracks[second].Path);
                if (pair == 0f)
                    groups[first] |= 1 << second;
                else if (float.IsPositiveInfinity(pair))
                    forbidden[first] |= 1 << second;
            }

        var order = new List<TrackPosition>(tracks.Count);
        var visited = new HashSet<(int Used, int Last)>();
        bool Search(int used, int last)
        {
            if (used == all)
                return true;
            if (!visited.Add((used, last)))
                return false;
            int remaining = all & ~used;
            int linked = last < 0 ? 0 : remaining & groups[last];
            int candidates = linked == 0 ? remaining : linked;
            if (last >= 0)
                candidates &= ~forbidden[last];
            else if (preserveFirstTrack)
                candidates &= 1;

            for (int next = 0; next < tracks.Count; next++)
            {
                int bit = 1 << next;
                if ((candidates & bit) == 0)
                    continue;
                order.Add(tracks[next]);
                if (Search(used | bit, next))
                    return true;
                order.RemoveAt(order.Count - 1);
            }
            return false;
        }

        return Search(0, -1) ? order : null;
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

    public static void CalculateCoordinates(List<TrackPosition> allTracks, Func<TrackPosition, float[]>? project = null)
    {
        if (allTracks.Count == 0)
            return;

        // PCA with 2 outputs needs at least 3 samples (rank of centered data is n-1).
        if (allTracks.Count < 3)
        {
            if (allTracks.Count == 2 && project is not null &&
                ReferenceEquals(project(allTracks[0]), project(allTracks[1])))
            {
                foreach (var track in allTracks)
                    (track.X, track.Y) = (0.0, 0.0);
                return;
            }
            PlaceOnCircle(allTracks);
            return;
        }

        try
        {
            double[][] matrix = [.. allTracks.Select(t => (project?.Invoke(t) ?? t.Vector32)
                .Select(v => (double)v).ToArray())];

            var pca = new PrincipalComponentAnalysis()
            {
                Method = ContrastiveEncoder.Available || project is not null
                    ? PrincipalComponentMethod.Center
                    : PrincipalComponentMethod.Standardize,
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
            if (project is not null)
                foreach (var group in allTracks.GroupBy(project, ReferenceEqualityComparer.Instance))
                {
                    var first = group.First();
                    foreach (var track in group.Skip(1))
                        (track.X, track.Y) = (first.X, first.Y);
                }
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
