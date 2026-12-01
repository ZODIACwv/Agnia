namespace Agnia.Core;

internal sealed record GenrePrediction(GenreDefinition Genre, float Confidence)
{
    public string Label => $"{Genre.Name} · {Confidence:P1}";
    public string RejectionLabel => $"Reject {Genre.Name}";
}

internal sealed partial class SimilarityFeedback
{
    private sealed class GenreClassifier
    {
        private const float FeatureWeight = 0.35f;
        private const int Bias = Dimensions;
        private sealed record Example(string Path, float[] Input, int[] Grades, bool HasPositive);

        private readonly Dictionary<string, float[]> _weights;
        private readonly GenreDefinition[] _trained;
        private readonly float[][] _trainedWeights;
        private readonly int[] _suggestible;
        private readonly Example[] _examples;
        private readonly Dictionary<string, float[]> _vectors;
        private string? _signature;

        internal bool HasExamples => _examples.Length > 0;

        internal GenreClassifier(GenreCatalog catalog, Dictionary<string, TrackProfile> profiles,
            Dictionary<string, float[]> vectors)
        {
            _vectors = vectors;
            var genres = catalog.Genres.Values.Where(genre => !genre.Deleted).OrderBy(genre => genre.Key, StringComparer.Ordinal).ToArray();
            _weights = genres.ToDictionary(genre => genre.Key, _ => new float[Dimensions + 1], StringComparer.Ordinal);
            var labeled = profiles.Where(item => vectors.ContainsKey(item.Key) && item.Value.Genres.Count > 0)
                .OrderBy(item => item.Key, Paths).ToArray();
            var names = labeled.SelectMany(item => item.Value.Genres.Keys).ToHashSet(Paths);
            var positive = labeled.SelectMany(item => item.Value.Genres.Where(grade => grade.Value > 0).Select(grade => grade.Key))
                .ToHashSet(Paths);
            _trained = genres.Where(genre => names.Contains(genre.Name)).ToArray();
            _trainedWeights = _trained.Select(genre => _weights[genre.Key]).ToArray();
            _suggestible = Enumerable.Range(0, _trained.Length).Where(i => positive.Contains(_trained[i].Name)).ToArray();
            _examples = labeled.Select(item => new Example(item.Key, NormalizeAudioVector(vectors[item.Key]),
                _trained.Select(genre => item.Value.Genres.GetValueOrDefault(genre.Name)).ToArray(), item.Value.HasPositiveGenre))
                .Where(example => example.Grades.Any(grade => grade != 0)).ToArray();
        }

        private string Signature => _signature ??= TrainingSignature(
            new { Version = 2, Genres = _trained.Select(genre => genre.Key), Profiles = _examples.Select(example => example.Grades) },
            _examples.Select(example => KeyValuePair.Create(example.Path, _vectors[example.Path])));

        internal bool Restore(GenreTrainingState? state)
        {
            if (state?.Weights is not { } saved || state.Signature != Signature ||
                _trained.Any(genre => !saved.TryGetValue(genre.Key, out var row) ||
                    row is not { Length: Dimensions + 1 } || row.Any(value => !float.IsFinite(value) || Math.Abs(value) > 8f)))
                return false;

            foreach (var genre in _trained)
                saved[genre.Key].CopyTo(_weights[genre.Key], 0);
            return true;
        }

        internal GenreTrainingState Save() =>
            new(Signature, _trained.ToDictionary(genre => genre.Key, genre => (float[])_weights[genre.Key].Clone(), StringComparer.Ordinal));

        internal void WarmStart(GenreClassifier previous)
        {
            foreach (var genre in _trained)
                if (previous._weights.TryGetValue(genre.Key, out var row))
                    row.CopyTo(_weights[genre.Key], 0);
        }

        internal void Train(int epochs, CancellationToken token = default, string? emphasize = null)
        {
            if (!HasExamples)
                return;

            var gradient = _trainedWeights.Select(row => new float[row.Length]).ToArray();
            float emphasis = emphasize is null ? 1f : Math.Max(4f, _examples.Length * 0.08f);
            float rate = 1.2f / (_examples.Length + emphasis - 1f);
            for (int epoch = 0; epoch < epochs; epoch++)
            {
                foreach (var row in gradient)
                    Array.Clear(row);
                foreach (var example in _examples)
                {
                    token.ThrowIfCancellationRequested();
                    for (int genre = 0; genre < _trained.Length; genre++)
                    {
                        int grade = example.Grades[genre];
                        // Unmarked genres get a weak contrast only on examples with a confirmed genre.
                        // An explicit exclusion is stronger, and trains even on a track with no positive labels.
                        float strength = grade == 0 ? (example.HasPositive ? 0.15f : 0f) :
                            Math.Abs(grade) / (float)TrackProfile.MaxGenreGrade;
                        if (strength == 0f)
                            continue;
                        float probability = Sigmoid(Logit(_trainedWeights[genre], example.Input));
                        float exampleWeight = emphasize is not null && Paths.Equals(example.Path, emphasize) ? emphasis : 1f;
                        float error = (probability - (grade > 0 ? 1f : 0f)) * strength * exampleWeight;
                        var row = gradient[genre];
                        for (int col = 0; col < Dimensions; col++)
                            row[col] += error * example.Input[col];
                        row[Bias] += error;
                    }
                }
                for (int genre = 0; genre < _trained.Length; genre++)
                    for (int col = 0; col <= Dimensions; col++)
                        _trainedWeights[genre][col] = Math.Clamp(_trainedWeights[genre][col] - rate * gradient[genre][col], -8f, 8f);
            }
        }

        internal GenrePrediction[] Predict(float[] vector, TrackProfile profile)
        {
            if (_suggestible.Length < 2 || !ValidVector(vector))
                return [];
            var input = NormalizeAudioVector(vector);
            var scores = _suggestible.Select(index => Logit(_trainedWeights[index], input)).ToArray();
            float max = scores.Max();
            for (int i = 0; i < scores.Length; i++)
                scores[i] = MathF.Exp(scores[i] - max);
            float sum = scores.Sum();
            return _suggestible.Select((index, i) => new GenrePrediction(_trained[index], scores[i] / sum))
                .Where(item => !profile.Genres.ContainsKey(item.Genre.Name))
                .OrderByDescending(item => item.Confidence).Take(3).ToArray();
        }

        internal Dictionary<string, float> ScoreGenres(float[]? vector)
        {
            if (!ValidVector(vector))
                return new Dictionary<string, float>(Paths);
            var input = NormalizeAudioVector(vector!);
            return _suggestible.ToDictionary(index => _trained[index].Name, index => Logit(_trainedWeights[index], input), Paths);
        }

        internal float[] AppendFeatures(float[] position, float[] audio)
        {
            if (!HasExamples)
                return position;
            var result = new float[Dimensions + _trained.Length];
            Array.Copy(position, result, Math.Min(position.Length, Dimensions));
            if (ValidVector(audio))
            {
                var input = NormalizeAudioVector(audio);
                float scale = FeatureWeight / MathF.Sqrt(_trained.Length);
                for (int i = 0; i < _trained.Length; i++)
                    result[Dimensions + i] = scale * Sigmoid(Logit(_trainedWeights[i], input));
            }
            return result;
        }

        private static float Sigmoid(float value) => 1f / (1f + MathF.Exp(-value));

        private static float Logit(float[] weights, float[] input)
        {
            float score = weights[Bias];
            for (int i = 0; i < Dimensions; i++)
                score += weights[i] * input[i];
            return score;
        }

    }

    internal GenrePrediction[] SuggestGenres(string path, float[] vector)
    {
        var profile = ProfileFor(path);
        return profile.HasPositiveGenre ? [] : _model.Genres.Predict(vector, profile);
    }

    internal string[] RankedGenreNames(float[]? vector, TrackProfile profile)
    {
        var scores = _model.Genres.ScoreGenres(vector);
        return GenreNames().Concat(profile.Genres.Keys).Distinct(Paths)
            .OrderBy(name => profile.Genres.GetValueOrDefault(name) < 0)
            .ThenByDescending(name => scores.GetValueOrDefault(name, float.NegativeInfinity))
            .ThenBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal bool RateGenre(string path, string key, bool matches)
    {
        if (!_model.Catalog.Genres.TryGetValue(key, out var genre) || genre.Deleted)
            return false;

        int grade = matches ? Math.Max(1, genre.DefaultGrade) : -TrackProfile.MaxGenreGrade;
        if (AssignmentFor(path) is { } assignment && FindPreset(assignment.Key) is not null)
        {
            assignment.GenreOverrides[genre.Name] = grade;
            return SaveAssignment(path, assignment);
        }

        var profile = ProfileFor(path);
        var grades = new Dictionary<string, int>(profile.Genres, Paths) { [genre.Name] = grade };
        return SaveProfile(path, profile with { Genres = grades });
    }
}
