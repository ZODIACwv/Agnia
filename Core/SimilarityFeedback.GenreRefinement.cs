namespace Agnia.Core;

internal sealed partial class SimilarityFeedback
{
    private readonly SemaphoreSlim _genreRefinement = new(1, 1);

    private static Dictionary<string, TrackProfile> GenreExamples(Dictionary<string, TrackProfile> profiles,
        Dictionary<string, string> lessons, GenreCatalog catalog, Func<string, string>? resolve = null)
    {
        if (lessons.Count == 0)
            return profiles;
        var examples = new Dictionary<string, TrackProfile>(profiles, Paths);
        foreach (var (stored, key) in lessons)
        {
            if (!catalog.Genres.TryGetValue(key, out var genre) || genre.Deleted)
                continue;
            string path = resolve?.Invoke(stored) ?? stored;
            var profile = examples.GetValueOrDefault(path) ?? EmptyProfile();
            if (profile.HasPositiveGenre || profile.Genres.GetValueOrDefault(genre.Name) < 0)
                continue;
            var grades = new Dictionary<string, int>(profile.Genres, Paths) { [genre.Name] = TrackProfile.MaxGenreGrade };
            examples[path] = profile with { Genres = grades };
        }
        return examples;
    }

    // The confirmation is training evidence. Draft grades belong to the editor until the user saves them.
    internal async Task<TrackProfile?> RefineGenreAsync(string path, string key)
    {
        await _genreRefinement.WaitAsync();
        try
        {
            lock (_feedbackGate)
            {
                if (!_vectors.ContainsKey(path) || !_model.Catalog.Genres.TryGetValue(key, out var genre) || genre.Deleted)
                    return null;
                var lessons = new Dictionary<string, string>(_data.GenreLessons!, Paths) { [path] = key };
                var updated = _data with { GenreLessons = lessons };
                WriteJson(_path, updated);
                _data = updated;
            }

            while (true)
            {
                SavedFeedback data;
                PreparedFeedback model;
                Dictionary<string, float[]> vectors;
                float[] vector;
                GenreDefinition genre;
                lock (_feedbackGate)
                {
                    (data, model, vectors) = (_data, _model, _vectors);
                    if (!vectors.TryGetValue(path, out vector!) ||
                        !model.Catalog.Genres.TryGetValue(key, out genre!) || genre.Deleted)
                        return null;
                }

                var result = await Task.Run(() =>
                {
                    var examples = GenreExamples(model.Profiles, data.GenreLessons!, model.Catalog);
                    var classifier = new GenreClassifier(model.Catalog, examples, vectors);
                    classifier.WarmStart(model.Genres);
                    classifier.Train(8, emphasize: path);
                    return (Examples: examples, Classifier: classifier);
                });

                lock (_feedbackGate)
                {
                    if (!ReferenceEquals(data, _data) || !ReferenceEquals(model, _model))
                        continue;
                    var updated = data with { GenreTraining = result.Classifier.Save() };
                    WriteJson(_path, updated);
                    _data = updated;
                    _model = model with { Genres = result.Classifier, GenreExamples = result.Examples };
                    return SuggestedProfile(ProfileFor(path), result.Classifier.ScoreGenres(vector), genre.Name);
                }
            }
        }
        finally
        {
            _genreRefinement.Release();
        }
    }

    private static TrackProfile SuggestedProfile(TrackProfile profile, Dictionary<string, float> scores, string winner)
    {
        var grades = new Dictionary<string, int>(profile.Genres, Paths);
        float chosenScore = scores.GetValueOrDefault(winner);
        int maximumOtherGrade = TrackProfile.MaxGenreGrade - 1;
        foreach (var (name, score) in scores)
        {
            if (grades.GetValueOrDefault(name) < 0)
                continue;
            int grade = (int)MathF.Round(maximumOtherGrade * MathF.Exp(Math.Min(0, score - chosenScore)));
            if (grade > 0)
                grades[name] = grade;
        }
        foreach (string name in grades.Where(item => item.Value > maximumOtherGrade).Select(item => item.Key).ToArray())
            grades[name] = maximumOtherGrade;
        grades[winner] = TrackProfile.MaxGenreGrade;
        return profile with { Genres = grades };
    }
}
