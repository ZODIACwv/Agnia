using Agnia.Entities;
using Newtonsoft.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Agnia.Core;

internal sealed partial class SimilarityFeedback
{
    private sealed record TrainingState(string Signature, float[] Residual);
    private sealed record GenreTrainingState(string Signature, Dictionary<string, float[]> Weights);

    private static Dictionary<string, Dictionary<string, int>> NegativeNeighbors(IEnumerable<Rating> ratings)
    {
        var negatives = new Dictionary<string, Dictionary<string, int>>(Paths);
        void Add(string first, string second, int score)
        {
            if (!negatives.TryGetValue(first, out var neighbors))
                negatives[first] = neighbors = new Dictionary<string, int>(Paths);
            neighbors[second] = score;
        }

        foreach (var rating in ratings.Where(rating => rating.Source == RatingSource.Explicit && rating.Score < 0))
        {
            Add(rating.First, rating.Second, rating.Score);
            Add(rating.Second, rating.First, rating.Score);
        }
        return negatives;
    }

    private static void LearnNeighbors(float[] transform, Dictionary<string, float[]> vectors,
        Dictionary<string, string[]> links, List<Rating> ratings, int passes, CancellationToken token = default)
    {
        var negatives = NegativeNeighbors(ratings);
        if (vectors.Count < 3 || (!links.Keys.Any(vectors.ContainsKey) &&
            !negatives.Any(item => vectors.ContainsKey(item.Key) && item.Value.Keys.Any(vectors.ContainsKey))))
            return;

        var tracks = vectors.OrderBy(item => item.Key, Paths)
            .Select(item => new TrackPosition(item.Value) { Path = item.Key }).ToList();
        int bestCount = int.MaxValue;
        var best = (float[])transform.Clone();
        for (int pass = 0; pass <= passes; pass++)
        {
            token.ThrowIfCancellationRequested();
            var projected = vectors.ToDictionary(item => item.Key, item => ProjectVector(item.Value, transform), Paths);
            var order = Clasterizer.GetOrderedByDistanceTracks(tracks, track => projected[track.Path!]);
            var indices = order.Select((track, i) => (track.Path, i)).ToDictionary(item => item.Path!, item => item.i, Paths);
            var violations = new List<(string Anchor, string Closer, string Farther, float Strength)>();
            for (int i = 0; i + 1 < order.Count; i++)
            {
                string anchor = order[i].Path!;
                string next = order[i + 1].Path!;
                if (AreLinked(links, anchor, next))
                    continue;

                var forbidden = negatives.GetValueOrDefault(anchor);
                string? closer = null;
                float strength = 1f;
                if (links.TryGetValue(anchor, out var group))
                    closer = group.Where(path => indices.GetValueOrDefault(path, -1) > i)
                        .MinBy(path => Clasterizer.GetDistance(projected[anchor], projected[path]));
                if (closer is null && forbidden is not null && forbidden.TryGetValue(next, out int score))
                {
                    string? NearestAllowed(IEnumerable<TrackPosition> candidates) =>
                        candidates.Select(track => track.Path!).Where(path => !forbidden.ContainsKey(path))
                            .MinBy(path => Clasterizer.GetDistance(projected[anchor], projected[path]));
                    closer = NearestAllowed(order.Skip(i + 2)) ?? NearestAllowed(order.Take(i));
                    strength = -score / (float)MaxPairGrade;
                }
                if (closer is not null)
                    violations.Add((anchor, closer, next, strength));
            }

            if (violations.Count <= bestCount)
            {
                bestCount = violations.Count;
                transform.CopyTo(best, 0);
            }
            if (violations.Count == 0 || pass == passes)
                break;

            bool changed = false;
            foreach (var (anchor, closer, farther, strength) in violations)
                changed |= TrainTriplet(transform, vectors[anchor], vectors[closer], vectors[farther], strength);
            if (!changed)
                break;
        }
        best.CopyTo(transform, 0);
    }

    private static bool TrainTriplet(float[] transform, float[] anchor, float[] closer, float[] farther, float strength)
    {
        var near = new float[Dimensions];
        var far = new float[Dimensions];
        for (int i = 0; i < Dimensions; i++)
        {
            near[i] = anchor[i] - closer[i];
            far[i] = anchor[i] - farther[i];
        }

        var projectedNear = ProjectVector(near, transform);
        var projectedFar = ProjectVector(far, transform);
        float nearSquared = projectedNear.Sum(value => value * value);
        float farSquared = projectedFar.Sum(value => value * value);
        float scale = Math.Max(near.Sum(value => value * value), far.Sum(value => value * value));
        if (!float.IsFinite(scale) || scale < 1e-12f || nearSquared <= farSquared - 0.05f * scale ||
            near.AsSpan().SequenceEqual(far))
            return false;

        float step = 0.16f * strength / scale;
        for (int row = 0; row < Dimensions; row++)
            for (int col = 0; col < Dimensions; col++)
                transform[row * Dimensions + col] -= step * (projectedNear[row] * near[col] - projectedFar[row] * far[col]);
        BoundTransform(transform, 1.5f);
        return true;
    }

    private static void BoundTransform(float[] transform, float limit)
    {
        float norm = MathF.Sqrt(transform.Sum(value => value * value));
        if (norm <= limit)
            return;
        float scale = limit / norm;
        for (int i = 0; i < transform.Length; i++)
            transform[i] *= scale;
    }

    private static string TrainingSignature(object evidence, IEnumerable<KeyValuePair<string, float[]>> vectors)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Append(string value)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value));
            hash.AppendData([0]);
        }

        Append(ContrastiveEncoder.CacheFileName);
        Append(JsonConvert.SerializeObject(evidence));
        foreach (var (path, vector) in vectors.OrderBy(item => item.Key, Paths))
        {
            Append(path);
            hash.AppendData(MemoryMarshal.AsBytes(vector.AsSpan()));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string RankingSignature(PreparedFeedback model, Dictionary<string, float[]> vectors, bool transitions) =>
        TrainingSignature(new
        {
            Ratings = model.Ratings.Where(rating => transitions || !rating.Transition).ToArray(),
            Groups = model.Links.Values.Distinct().Select(group => group.Order(Paths).ToArray()).OrderBy(group => group[0], Paths).ToArray()
        }, vectors);

    internal async Task<bool> BackpropagateAsync(int iterations, CancellationToken token = default)
    {
        if (iterations is < 1 or > MaxTrainingIterations)
            throw new ArgumentOutOfRangeException(nameof(iterations));

        var model = _model;
        var vectors = _vectors;
        var data = _data;
        bool transitions = UseTransitions;
        var training = await Task.Run(() => Train(model, vectors, transitions, iterations, token), token);
        if (training is not { } result)
            return false;
        lock (_feedbackGate)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(data, _data) || !ReferenceEquals(model, _model))
                throw new InvalidOperationException("The library changed during training. Run training again with the current examples.");

            var next = data with
            {
                RankingTraining = result.Ranking ?? data.RankingTraining,
                GenreTraining = result.Genres.HasExamples ? result.Genres.Save() : data.GenreTraining,
                TempoTraining = result.Tempo.HasExamples ? result.Tempo.Save() : data.TempoTraining
            };
            WriteJson(_path, next);
            _data = next;
            _model = model with { Transform = result.Ranking?.Residual ?? model.Transform, Genres = result.Genres, Tempo = result.Tempo };
        }
        return true;
    }

    private static (TrainingState? Ranking, GenreClassifier Genres, TempoPredictor Tempo)? Train(PreparedFeedback model,
        Dictionary<string, float[]> vectors, bool transitions, int iterations, CancellationToken token)
    {
        var tempo = new TempoPredictor(model.Profiles, vectors);
        tempo.Restore(model.Tempo.Save());
        tempo.Train(iterations, token);

        var directions = RatingDirections(model.Ratings, vectors, model.Links, transitions);
        bool hasRankingExamples = directions.Length > 0 || model.Links.Values.Distinct()
            .Any(group => group.Count(vectors.ContainsKey) > 1);
        var transform = hasRankingExamples ? (float[]?)model.Transform?.Clone() ?? new float[Dimensions * Dimensions] : null;
        var genres = new GenreClassifier(model.Catalog, model.GenreExamples, vectors);
        if (transform is null && !genres.HasExamples && !tempo.HasExamples)
            return null;

        genres.Restore(model.Genres.Save());
        for (int pass = 0; transform is not null && pass < iterations; pass++)
        {
            token.ThrowIfCancellationRequested();
            TrainRatings(transform, directions, 1.5f);
            LearnNeighbors(transform, vectors, model.Links, model.Ratings, 1, token);
        }
        genres.Train(iterations, token);

        return (transform is null ? null : new TrainingState(RankingSignature(model, vectors, transitions), transform), genres, tempo);
    }
}
