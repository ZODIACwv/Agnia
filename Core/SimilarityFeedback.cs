using Agnia.Entities;
using Newtonsoft.Json;
using System.Diagnostics;
using System.IO;

namespace Agnia.Core;

internal sealed partial class SimilarityFeedback
{
    private const int Dimensions = 32;
    private const int MaxTransitions = 512;
    private const int MaxAutomaticNeighborPasses = 14;
    internal const int DefaultTrainingIterations = 10;
    internal const int MaxTrainingIterations = 1000;
    internal const int MaxPairGrade = 5;
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private readonly string _path;
    private readonly object _feedbackGate = new();
    private SavedFeedback _data;
    private PreparedFeedback _model;
    private Dictionary<string, float[]> _vectors = new(Paths);
    internal bool UseTransitions { get; private set; }
    internal bool HasNeighborConstraints => _model.Links.Count > 0 ||
        _model.Ratings.Any(rating => rating.Source == RatingSource.Explicit && rating.Score < 0);

    private enum RatingSource { Explicit, Playlist, Profile, Transition }
    private sealed record Rating(string First, string Second, bool Close, bool Transition, bool Playlist = false, int TempoGap = 0,
        int? Grade = null)
    {
        [JsonIgnore]
        internal int Score => Grade ?? (Close ? MaxPairGrade : -MaxPairGrade);

        [JsonIgnore]
        internal RatingSource Source => Transition ? RatingSource.Transition :
            TempoGap > 0 ? RatingSource.Profile : Playlist ? RatingSource.Playlist : RatingSource.Explicit;
    }
    private sealed record PreparedFeedback(List<Rating> Ratings, Dictionary<string, string[]> Links,
        Dictionary<string, TrackProfile> Profiles, float[]? Transform, GenreCatalog Catalog, GenreClassifier Genres,
        TempoPredictor Tempo, Dictionary<string, TrackProfile> GenreExamples);

    internal SimilarityFeedback(string path, bool useTransitions)
    {
        _path = path;
        var saved = new SavedFeedback([], []);
        try
        {
            if (File.Exists(path))
            {
                string data = File.ReadAllText(path);
                saved = data.TrimStart().StartsWith('[')
                    ? new SavedFeedback(JsonConvert.DeserializeObject<List<Rating>>(data) ?? [], [])
                    : JsonConvert.DeserializeObject<SavedFeedback>(data) ?? saved;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to load similarity feedback: {ex.Message}");
        }
        _data = NormalizeData(saved);
        UseTransitions = useTransitions;
        _model = Prepare(_data, _vectors, useTransitions);
    }

    internal static bool ValidVector(float[]? vector) =>
        vector is { Length: Dimensions } && vector.All(float.IsFinite);

    internal void SetTransitions(bool enabled)
    {
        lock (_feedbackGate)
        {
            UseTransitions = enabled;
            _model = Prepare(_data, _vectors, enabled);
        }
    }

    internal void SetTracks(IEnumerable<TrackPosition> tracks)
    {
        lock (_feedbackGate)
        {
            _vectors = TrackVectors(tracks);
            _model = Prepare(_data, _vectors, UseTransitions);
        }
    }

    internal (Func<TrackPosition, float[]>? Project, Func<string?, string?, float>? PairWeight) PrepareForTracks(
        IEnumerable<TrackPosition> tracks)
    {
        var vectors = TrackVectors(tracks);
        var model = Prepare(_data, vectors, UseTransitions);
        return (Projector(model, vectors), PairWeights(model));
    }

    private static Dictionary<string, float[]> TrackVectors(IEnumerable<TrackPosition> tracks)
    {
        var vectors = new Dictionary<string, float[]>(Paths);
        foreach (var track in tracks)
            if (track.Path is not null && ValidVector(track.Vector32))
                vectors[track.Path] = track.Vector32;
        return vectors;
    }

    internal bool HasExplicitRating(string first, string second) =>
        AreLinked(first, second) || _data.Ratings.Any(r => r.Source == RatingSource.Explicit && Matches(r, first, second));

    internal Dictionary<string, int> ExplicitRatingsFor(string path)
    {
        var ratings = new Dictionary<string, int>(Paths);
        foreach (var rating in _data.Ratings.Where(r => r.Source == RatingSource.Explicit))
        {
            if (Paths.Equals(rating.First, path))
                ratings[rating.Second] = rating.Score;
            else if (Paths.Equals(rating.Second, path))
                ratings[rating.First] = rating.Score;
        }
        return ratings;
    }

    internal bool Add(TrackPosition anchor, IEnumerable<(TrackPosition Track, bool Close)> answers, bool transition = false)
    {
        if ((transition && !UseTransitions) || anchor.Path is null || !ValidVector(anchor.Vector32))
            return false;

        return AddRatings(answers.Where(answer => answer.Track.Path is not null && ValidVector(answer.Track.Vector32))
            .Select(answer => new Rating(anchor.Path, answer.Track.Path!, answer.Close, transition)));
    }

    internal bool SaveExplicitRatings(TrackPosition anchor, IEnumerable<(TrackPosition Track, int? Score)> changes)
    {
        if (anchor.Path is null || !ValidVector(anchor.Vector32))
            return false;

        var edits = changes.Where(edit => edit.Track.Path is not null && ValidVector(edit.Track.Vector32) &&
            !Paths.Equals(anchor.Path, edit.Track.Path)).ToDictionary(edit => edit.Track.Path!, edit => edit.Score, Paths);
        var next = _data.Ratings.Where(r => r.Source != RatingSource.Explicit ||
            !((Paths.Equals(r.First, anchor.Path) && edits.ContainsKey(r.Second)) ||
              (Paths.Equals(r.Second, anchor.Path) && edits.ContainsKey(r.First)))).ToList();
        return AddRatings(edits.Where(edit => edit.Value.HasValue)
            .Select(edit => ExplicitRating(anchor.Path, edit.Key, edit.Value!.Value)), next);
    }

    private static Rating ExplicitRating(string first, string second, int grade)
    {
        grade = Math.Clamp(grade, -MaxPairGrade, MaxPairGrade);
        return new Rating(first, second, grade > 0, false, Grade: grade);
    }

    internal bool TrainFromPlaylist(IEnumerable<TrackPosition> tracks)
    {
        var paths = tracks.Where(t => t.Path is not null && ValidVector(t.Vector32)).Select(t => t.Path!).ToArray();
        return AddRatings(paths.Zip(paths.Skip(1), (first, second) => new Rating(first, second, true, false, true)));
    }

    private bool AddRatings(IEnumerable<Rating> ratings, List<Rating>? next = null)
    {
        next ??= new List<Rating>(_data.Ratings);
        foreach (var rating in ratings)
        {
            if (Paths.Equals(rating.First, rating.Second) ||
                (rating.Source != RatingSource.Explicit && AreLinked(rating.First, rating.Second)))
                continue;

            var existing = next.Where(r => Matches(r, rating.First, rating.Second)).ToArray();
            if (existing.Any(r => r.Source < rating.Source ||
                (r.Source == rating.Source && r.Score == rating.Score &&
                 (!rating.Transition || Paths.Equals(r.First, rating.First)))))
                continue;

            if (!rating.Transition)
                next.RemoveAll(r => Matches(r, rating.First, rating.Second));
            next.Add(rating);
        }
        if (next.SequenceEqual(_data.Ratings))
            return false;

        int trimTransitions = next.Count(r => r.Transition) - MaxTransitions;
        next.RemoveAll(r => r.Transition && trimTransitions-- > 0);
        Commit(_data with { Ratings = next, SimilarityUpdated = NextStamp(_data.SimilarityUpdated) });
        return true;
    }

    internal bool IsLinked(string path) => _model.Links.ContainsKey(path);

    internal bool IsLocallyLinked(string path) => _data.Groups.Any(group => group.Contains(path, Paths));

    internal bool AreLocallyLinked(string first, string second) =>
        _data.Groups.Any(group => group.Contains(first, Paths) && group.Contains(second, Paths));

    private bool AreLinked(string first, string second) => AreLinked(_model.Links, first, second);

    private static bool AreLinked(Dictionary<string, string[]> links, string first, string second) =>
        links.TryGetValue(first, out var group) && links.TryGetValue(second, out var other) && ReferenceEquals(group, other);

    internal bool SetLinks(IEnumerable<string> paths, bool linked)
    {
        var selected = paths.ToHashSet(Paths);
        List<string[]> next;
        if (linked)
        {
            if (selected.Count < 2 ||
                _data.Groups.Any(group => selected.IsSubsetOf(group)))
                return false;
            next = new List<string[]>(_data.Groups);
            MergeGroup(next, selected);
        }
        else
        {
            if (!selected.Any(IsLocallyLinked))
                return false;
            next = _data.Groups.Select(group => group.Where(path => !selected.Contains(path)).ToArray())
                .Where(group => group.Length > 1).ToList();
        }
        Commit(_data with { Groups = next, SimilarityUpdated = NextStamp(_data.SimilarityUpdated) });
        return true;
    }

    private static void MergeGroup(List<string[]> groups, IEnumerable<string> paths)
    {
        var joined = paths.ToHashSet(Paths);
        if (joined.Count < 2)
            return;
        groups.RemoveAll(group =>
        {
            if (!group.Any(joined.Contains))
                return false;
            joined.UnionWith(group);
            return true;
        });
        groups.Add(joined.ToArray());
    }

    private static Dictionary<string, string[]> IndexGroups(List<string[]> groups)
    {
        var links = new Dictionary<string, string[]>(Paths);
        foreach (var group in groups)
            foreach (string path in group)
                links.Add(path, group);
        return links;
    }

    internal Func<TrackPosition, float[]>? Projector() => Projector(_model, _vectors);

    internal Func<string?, string?, float>? PairWeights() => PairWeights(_model);

    private Func<string?, string?, float>? PairWeights(PreparedFeedback model)
    {
        var links = model.Links;
        var negative = NegativeNeighbors(model.Ratings);
        var transitions = model.Ratings.Where(r => UseTransitions && r.Transition)
            .ToLookup(r => r.First, r => r.Second, Paths);
        if (links.Count == 0 && negative.Count == 0 && transitions.Count == 0)
            return null;
        return (from, to) =>
        {
            if (from is null || to is null)
                return 1f;
            if (AreLinked(links, from, to))
                return 0f;
            if (negative.TryGetValue(from, out var neighbors) && neighbors.ContainsKey(to))
                return float.PositiveInfinity;
            return transitions[from].Contains(to, Paths) ? 0.90f : 1f;
        };
    }

    private static Func<TrackPosition, float[]>? Projector(PreparedFeedback model, Dictionary<string, float[]> vectors)
    {
        var transform = model.Transform;
        var genres = model.Genres;
        if (transform is null && model.Links.Count == 0 && !genres.HasExamples)
            return null;

        var projected = new Dictionary<string, float[]>(Paths);
        foreach (var (path, vector) in vectors)
            projected.Add(path, genres.AppendFeatures(transform is null ? vector : ProjectVector(vector, transform), vector));
        foreach (var group in model.Links.Values.Distinct())
        {
            var available = group.Where(projected.ContainsKey).ToArray();
            if (available.Length < 2)
                continue;
            var center = new float[projected[available[0]].Length];
            foreach (string path in available)
                for (int i = 0; i < center.Length; i++)
                    center[i] += projected[path][i] / available.Length;
            foreach (string path in available)
                projected[path] = center;
        }

        return track => track.Path is { } path && projected.TryGetValue(path, out var vector)
            ? vector
            : genres.AppendFeatures(transform is not null && ValidVector(track.Vector32)
                ? ProjectVector(track.Vector32, transform) : track.Vector32, track.Vector32);
    }

    private static float[] ProjectVector(float[] vector, float[] transform)
    {
        var result = new float[Dimensions];
        for (int row = 0; row < Dimensions; row++)
        {
            float value = vector[row];
            for (int col = 0; col < Dimensions; col++)
                value += transform[row * Dimensions + col] * vector[col];
            result[row] = value;
        }
        return result;
    }

    private static bool Matches(Rating rating, string first, string second) =>
        (Paths.Equals(rating.First, first) && Paths.Equals(rating.Second, second)) ||
        (Paths.Equals(rating.First, second) && Paths.Equals(rating.Second, first));

    private static float[]? PairDirection(Rating rating, Dictionary<string, float[]> vectors)
    {
        if (!vectors.TryGetValue(rating.First, out var first) || !vectors.TryGetValue(rating.Second, out var second))
            return null;
        return PairDirection(first, second);
    }

    private static float[]? PairDirection(float[] first, float[] second)
    {
        float distance = Clasterizer.GetDistance(first, second);
        if (!float.IsFinite(distance) || distance < 1e-6f)
            return null;
        var direction = new float[Dimensions];
        for (int i = 0; i < direction.Length; i++)
            direction[i] = (first[i] - second[i]) / distance;
        return direction;
    }

    private static float[]? Fit(List<Rating> ratings, Dictionary<string, float[]> vectors,
        Dictionary<string, string[]> links, bool useTransitions)
    {
        var active = RatingDirections(ratings, vectors, links, useTransitions);
        if (active.Length == 0 && !links.Any(link => vectors.ContainsKey(link.Key)))
            return null;

        var matrix = new float[Dimensions * Dimensions];
        for (int pass = 0; pass < 5; pass++)
            TrainRatings(matrix, active);
        LearnNeighbors(matrix, vectors, links, ratings, MaxAutomaticNeighborPasses);
        return matrix;
    }

    private static (Rating Rating, float[] Direction)[] RatingDirections(List<Rating> ratings,
        Dictionary<string, float[]> vectors, Dictionary<string, string[]> links, bool useTransitions) =>
        ratings.Where(r => r.Score != 0 && (useTransitions || !r.Transition) && !AreLinked(links, r.First, r.Second))
            .OrderByDescending(r => r.Source)
            .Select(r => (Rating: r, Direction: PairDirection(r, vectors)))
            .Where(pair => pair.Direction is not null)
            .Select(pair => (pair.Rating, Direction: pair.Direction!)).ToArray();

    private static void TrainRatings(float[] matrix, (Rating Rating, float[] Direction)[] active, float limit = 0.7f)
    {
        foreach (var (rating, direction) in active)
        {
            float projection = 0;
            for (int row = 0; row < Dimensions; row++)
                for (int col = 0; col < Dimensions; col++)
                    projection += matrix[row * Dimensions + col] * direction[row] * direction[col];

            var (target, rate, shrink) = rating.Source switch
            {
                RatingSource.Transition => (-0.12f, 0.016f, 0.9998f),
                RatingSource.Playlist => (-0.25f, 0.07f, 0.999f),
                RatingSource.Profile => (0.14f + 0.0175f * rating.TempoGap, 0.06f, 0.9995f),
                _ => (rating.Score > 0 ? -0.35f : 0.35f, 0.20f, 0.998f)
            };
            float strength = rating.Source == RatingSource.Explicit ? Math.Abs(rating.Score) / (float)MaxPairGrade : 1f;
            float step = strength * rate * (target - projection);
            float decay = 1f - strength * (1f - shrink);
            for (int row = 0; row < Dimensions; row++)
                for (int col = 0; col < Dimensions; col++)
                {
                    int i = row * Dimensions + col;
                    matrix[i] = decay * matrix[i] + step * direction[row] * direction[col];
                }
            BoundTransform(matrix, limit);
        }
    }
}
