using Newtonsoft.Json;
using System.IO;
using System.Text;

namespace Agnia.Core;

internal sealed record TrackProfile(Dictionary<string, int> Genres, int Tempo)
{
    internal const int MaxGenreGrade = 5;
    internal const int MaxTempo = 10;
    internal bool HasPositiveGenre => Genres.Values.Any(grade => grade > 0);
    public int TempoScale => MaxTempo;

    [JsonConstructor]
    private TrackProfile(Dictionary<string, int> genres, int tempo, int? tempoScale)
        : this(genres, ReadTempo(tempo, tempoScale)) { }

    internal static int ReadTempo(int value, int? scale) =>
        scale is null or 5 ? Math.Clamp(value, 0, 5) * 2 : Math.Clamp(value, 0, MaxTempo);

    internal static IReadOnlyList<string> DefaultGenres { get; } =
        ["Electronic", "Rock", "Pop", "Hip-hop", "Metal", "Jazz", "Classical", "Folk", "Ambient",
         "Blues", "Country", "Drum & bass", "Funk", "House", "Indie", "Punk", "R&B", "Reggae",
         "Soul", "Soundtrack", "Techno", "Trance", "Шансон"];
}

internal sealed record GenrePreset(string Name, TrackProfile Profile, string Key = "", bool IsGenre = false);

internal sealed partial class SimilarityFeedback
{
    private const int ShareVersion = 1;

    private sealed record PortableWeights(string Encoder, float[] Residual);
    private sealed record TesterData(DateTimeOffset? SimilarityUpdated, List<Rating>? Ratings, List<string[]>? Groups,
        DateTimeOffset? ProfilesUpdated, Dictionary<string, TrackProfile>? Profiles,
        DateTimeOffset? CatalogUpdated = null, List<string>? CustomGenres = null, List<GenrePreset>? Presets = null,
        List<GenreDefinition>? Genres = null, List<string>? DeletedPresets = null,
        Dictionary<string, PresetAssignment>? Assignments = null);
    private sealed record ShareFile(int Version, string Kind, Dictionary<Guid, TesterData> Testers, PortableWeights? Weights);
    private sealed record SavedFeedback(List<Rating> Ratings, List<string[]> Groups,
        Guid Author = default, DateTimeOffset? SimilarityUpdated = null, DateTimeOffset? ProfilesUpdated = null,
        Dictionary<string, TrackProfile>? Profiles = null, Dictionary<Guid, TesterData>? Shared = null,
        PortableWeights? Weights = null, DateTimeOffset? CatalogUpdated = null,
        List<string>? CustomGenres = null, List<GenrePreset>? Presets = null,
        Dictionary<string, string>? RenamedTracks = null, List<GenreDefinition>? Genres = null,
        List<string>? DeletedPresets = null, Dictionary<string, PresetAssignment>? Assignments = null,
        TrainingState? RankingTraining = null, GenreTrainingState? GenreTraining = null, TempoTrainingState? TempoTraining = null,
        Dictionary<string, string>? GenreLessons = null);

    internal bool MatchesGenre(string path, string query, bool exact)
    {
        if (!_model.Profiles.TryGetValue(path, out var profile))
            return false;
        if (_model.Catalog.Names.TryGetValue(query, out var definition))
        {
            if (definition.Deleted)
                return false;
            query = definition.Name;
        }
        return exact ? profile.Genres.GetValueOrDefault(query) > 0 :
            profile.Genres.Any(genre => genre.Value > 0 && genre.Key.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    internal TrackProfile ProfileFor(string path)
    {
        return LocalProfileFor(path) ?? _model.Profiles.GetValueOrDefault(path) ?? EmptyProfile();
    }

    internal bool SaveProfile(string path, TrackProfile profile)
    {
        var next = new Dictionary<string, TrackProfile>(_data.Profiles!, Paths);
        var assignments = new Dictionary<string, PresetAssignment>(_data.Assignments!, Paths);
        profile = _model.Catalog.Canonicalize(NormalizeProfile(profile));
        bool changed = assignments.Remove(path);
        if (profile.Genres.Count == 0 && profile.Tempo == 0)
        {
            if (!next.Remove(path) && !changed)
                return false;
        }
        else
        {
            if (!changed && next.TryGetValue(path, out var existing) && SameProfile(existing, profile))
                return false;
            next[path] = profile;
        }

        Commit(_data with { Profiles = next, Assignments = assignments, ProfilesUpdated = NextStamp(_data.ProfilesUpdated) });
        return true;
    }

    internal void Export(string path, bool genresOnly)
    {
        if (Paths.Equals(Path.GetFullPath(path), Path.GetFullPath(_path)))
            throw new IOException("Choose a different file name for the export.");
        // Persist the author identifier even when exporting older feedback for the first time.
        PersistFeedbackSnapshot();
        WriteJson(path, CreateShare(genresOnly));
    }

    private ShareFile CreateShare(bool genresOnly)
    {
        var testers = new Dictionary<Guid, TesterData>(_data.Shared!)
        {
            [_data.Author] = new TesterData(_data.SimilarityUpdated, _data.Ratings, _data.Groups, _data.ProfilesUpdated, _data.Profiles,
                _data.CatalogUpdated, _data.CustomGenres, _data.Presets, _data.Genres, _data.DeletedPresets, _data.Assignments)
        };
        if (genresOnly)
        {
            testers = testers.Where(item => item.Value.ProfilesUpdated.HasValue || item.Value.CatalogUpdated.HasValue)
                .ToDictionary(item => item.Key, item =>
                item.Value with { SimilarityUpdated = null, Ratings = null, Groups = null });
        }

        var weights = !genresOnly && _model.Transform is { } learned ? new PortableWeights(ContrastiveEncoder.CacheFileName, learned) : null;
        return new ShareFile(ShareVersion, genresOnly ? "genres" : "model", testers, weights);
    }

    internal bool Import(IEnumerable<string> paths, bool genresOnly)
    {
        var files = paths.Select(path =>
        {
            var file = JsonConvert.DeserializeObject<ShareFile>(File.ReadAllText(path));
            if (file is null || file.Version != ShareVersion || file.Testers is null ||
                file.Kind != (genresOnly ? "genres" : "model"))
                throw new InvalidDataException($"{Path.GetFileName(path)} is not a compatible Agnia {(genresOnly ? "genre" : "model")} export.");
            return file;
        }).ToArray();

        return Import(files, genresOnly);
    }

    private bool Import(IReadOnlyList<ShareFile> files, bool genresOnly)
    {
        var shared = new Dictionary<Guid, TesterData>(_data.Shared!);
        bool updated = false;
        foreach (var (author, received) in files.SelectMany(file => file.Testers))
        {
            if (author == Guid.Empty || author == _data.Author || received is null)
                continue;
            var existing = shared.GetValueOrDefault(author) ?? new TesterData(null, null, null, null, null);
            var merged = existing;
            if (!genresOnly && received.SimilarityUpdated is { } similarityStamp &&
                (existing.SimilarityUpdated is null || similarityStamp > existing.SimilarityUpdated))
            {
                merged = merged with
                {
                    SimilarityUpdated = similarityStamp,
                    Ratings = NormalizeRatings(received.Ratings),
                    Groups = NormalizeGroups(received.Groups)
                };
            }
            if (received.ProfilesUpdated is { } profileStamp &&
                (existing.ProfilesUpdated is null || profileStamp > existing.ProfilesUpdated))
                merged = merged with { ProfilesUpdated = profileStamp, Profiles = NormalizeProfiles(received.Profiles),
                    Assignments = NormalizeAssignments(received.Assignments) };
            if (received.CatalogUpdated is { } catalogStamp &&
                (existing.CatalogUpdated is null || catalogStamp > existing.CatalogUpdated))
            {
                merged = merged with
                {
                    CatalogUpdated = catalogStamp,
                    CustomGenres = NormalizeGenres(received.CustomGenres),
                    Presets = NormalizePresets(received.Presets, author),
                    Genres = NormalizeGenreDefinitions(received.Genres),
                    DeletedPresets = NormalizePresetKeys(received.DeletedPresets)
                };
            }
            if (!ReferenceEquals(merged, existing))
            {
                shared[author] = merged;
                updated = true;
            }
        }

        var weights = _data.Weights;
        if (!genresOnly && (updated || weights is null) &&
            files.Select(file => file.Weights).LastOrDefault(item => CompatibleWeights(item) is not null) is { } candidate &&
            (weights?.Residual.SequenceEqual(candidate.Residual) != true))
        {
            weights = candidate;
            updated = true;
        }
        if (!updated)
            return false;
        var updatedData = _data with { Shared = shared, Weights = weights };
        if (_data.Assignments!.Count > 0)
        {
            var catalog = BuildGenreCatalog(updatedData);
            var detached = _data.Assignments.Where(item => _model.Catalog.Presets.ContainsKey(item.Value.Key) &&
                !catalog.Presets.ContainsKey(item.Value.Key)).ToArray();
            if (detached.Length > 0)
            {
                var profiles = new Dictionary<string, TrackProfile>(_data.Profiles!, Paths);
                var assignments = new Dictionary<string, PresetAssignment>(_data.Assignments, Paths);
                foreach (var (path, assignment) in detached)
                {
                    profiles[path] = catalog.Canonicalize(_model.Catalog.Apply(assignment));
                    assignments.Remove(path);
                }
                updatedData = updatedData with { Profiles = profiles, Assignments = assignments,
                    ProfilesUpdated = NextStamp(_data.ProfilesUpdated) };
            }
        }
        Commit(updatedData);
        return true;
    }

    private void Commit(SavedFeedback data)
    {
        lock (_feedbackGate)
        {
            var deleted = data.Genres!.Where(genre => genre.Deleted).Select(genre => genre.Key).ToHashSet(StringComparer.Ordinal);
            data = data with
            {
                GenreLessons = _data.GenreLessons!.Where(item => !deleted.Contains(item.Value)).ToDictionary(item => item.Key, item => item.Value, Paths),
                GenreTraining = _data.GenreTraining
            };
            var model = Prepare(data, _vectors, UseTransitions);
            WriteJson(_path, data);
            _data = data;
            _model = model;
        }
    }

    private void PersistFeedbackSnapshot()
    {
        lock (_feedbackGate)
            WriteJson(_path, _data);
    }

    internal void RenameTrack(string source, string destination)
    {
        lock (_feedbackGate)
            RenameTrackLocked(source, destination);
    }

    private void RenameTrackLocked(string source, string destination)
    {
        string Rename(string path) => Paths.Equals(path, source) ? destination : path;

        var ratings = _data.Ratings.Select(rating => rating with { First = Rename(rating.First), Second = Rename(rating.Second) }).ToList();
        var groups = NormalizeGroups(_data.Groups.Select(group => group.Select(Rename).ToArray()));
        var profiles = new Dictionary<string, TrackProfile>(_data.Profiles!, Paths);
        bool profileChanged = profiles.Remove(source, out var profile);
        if (profileChanged)
            profiles[destination] = profile!;
        var assignments = new Dictionary<string, PresetAssignment>(_data.Assignments!, Paths);
        if (assignments.Remove(source, out var assignment))
        {
            assignments[destination] = assignment;
            profileChanged = true;
        }

        var aliases = (_data.RenamedTracks ?? []).ToDictionary(item => item.Key, item => Rename(item.Value), Paths);
        if (!Paths.Equals(source, destination))
            aliases[source] = destination;
        aliases.Remove(destination);
        var lessons = new Dictionary<string, string>(_data.GenreLessons!, Paths);
        if (lessons.Remove(source, out string? learnedGenre))
            lessons[destination] = learnedGenre;

        var updated = _data with
        {
            Ratings = ratings,
            Groups = groups,
            Profiles = profiles,
            Assignments = assignments,
            RenamedTracks = aliases,
            GenreLessons = lessons,
            SimilarityUpdated = ratings.SequenceEqual(_data.Ratings) && !_data.Groups.Any(group => group.Contains(source, Paths))
                ? _data.SimilarityUpdated : NextStamp(_data.SimilarityUpdated),
            ProfilesUpdated = profileChanged ? NextStamp(_data.ProfilesUpdated) : _data.ProfilesUpdated
        };
        var vectors = new Dictionary<string, float[]>(_vectors, Paths);
        if (vectors.Remove(source, out var vector))
            vectors[destination] = vector;
        var model = Prepare(updated, vectors, UseTransitions);
        WriteJson(_path, updated);
        _data = updated;
        _vectors = vectors;
        _model = model;
    }

    private static void WriteJson(string path, object value)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonConvert.SerializeObject(value, new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Ignore
            }));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static DateTimeOffset NextStamp(DateTimeOffset? previous)
    {
        var now = DateTimeOffset.UtcNow;
        return previous is { } old && now <= old ? old.AddTicks(1) : now;
    }

    private static SavedFeedback NormalizeData(SavedFeedback saved)
    {
        var ratings = NormalizeRatings(saved.Ratings);
        var groups = NormalizeGroups(saved.Groups);
        var profiles = NormalizeProfiles(saved.Profiles);
        Guid localAuthor = saved.Author == Guid.Empty ? Guid.NewGuid() : saved.Author;
        var shared = new Dictionary<Guid, TesterData>();
        foreach (var (author, evidence) in saved.Shared ?? [])
            if (author != Guid.Empty && author != saved.Author && evidence is not null)
                shared[author] = evidence with
                {
                    Ratings = NormalizeRatings(evidence.Ratings),
                    Groups = NormalizeGroups(evidence.Groups),
                    Profiles = NormalizeProfiles(evidence.Profiles),
                    CustomGenres = NormalizeGenres(evidence.CustomGenres),
                    Presets = NormalizePresets(evidence.Presets, author),
                    Genres = NormalizeGenreDefinitions(evidence.Genres),
                    DeletedPresets = NormalizePresetKeys(evidence.DeletedPresets),
                    Assignments = NormalizeAssignments(evidence.Assignments)
                };

        return new SavedFeedback(ratings, groups, localAuthor,
            saved.SimilarityUpdated ?? (ratings.Count + groups.Count > 0 ? DateTimeOffset.UtcNow : null),
            saved.ProfilesUpdated ?? (profiles.Count > 0 ? DateTimeOffset.UtcNow : null), profiles, shared,
            CompatibleWeights(saved.Weights) is null ? null : saved.Weights, saved.CatalogUpdated,
            NormalizeGenres(saved.CustomGenres), NormalizePresets(saved.Presets, localAuthor),
            (saved.RenamedTracks ?? []).Where(item => !string.IsNullOrWhiteSpace(item.Key) &&
                !string.IsNullOrWhiteSpace(item.Value)).GroupBy(item => item.Key, Paths)
                .ToDictionary(group => group.Key, group => group.Last().Value, Paths),
            NormalizeGenreDefinitions(saved.Genres), NormalizePresetKeys(saved.DeletedPresets), NormalizeAssignments(saved.Assignments),
            saved.RankingTraining, saved.GenreTraining, saved.TempoTraining,
            (saved.GenreLessons ?? []).Where(item => !string.IsNullOrWhiteSpace(item.Key) && IsCatalogKey(item.Value))
                .GroupBy(item => item.Key, Paths).ToDictionary(group => group.Key, group => group.Last().Value, Paths));
    }

    private static float[]? CompatibleWeights(PortableWeights? weights) =>
        weights is { Residual.Length: Dimensions * Dimensions } && weights.Encoder == ContrastiveEncoder.CacheFileName &&
        weights.Residual.All(value => float.IsFinite(value) && Math.Abs(value) <= 4) ? weights.Residual : null;

    private static List<Rating> NormalizeRatings(IEnumerable<Rating>? values) =>
        (values ?? []).Where(rating => rating is not null && rating.TempoGap == 0 &&
            !string.IsNullOrWhiteSpace(rating.First) && !string.IsNullOrWhiteSpace(rating.Second) &&
            !Paths.Equals(rating.First, rating.Second)).Select(rating => rating.Grade.HasValue && rating.Source == RatingSource.Explicit
                ? ExplicitRating(rating.First, rating.Second, rating.Grade.Value) : rating with { Grade = null }).ToList();

    private static List<string[]> NormalizeGroups(IEnumerable<string[]>? values)
    {
        var groups = new List<string[]>();
        foreach (var group in values ?? [])
            if (group is not null)
                MergeGroup(groups, group.Where(path => !string.IsNullOrWhiteSpace(path)));
        return groups;
    }

    private static Dictionary<string, TrackProfile> NormalizeProfiles(Dictionary<string, TrackProfile>? values)
    {
        var profiles = new Dictionary<string, TrackProfile>(Paths);
        foreach (var (path, profile) in values ?? [])
            if (!string.IsNullOrWhiteSpace(path) && profile is not null)
                profiles[path] = NormalizeProfile(profile);
        return profiles;
    }

    private static TrackProfile NormalizeProfile(TrackProfile profile)
    {
        var genres = new Dictionary<string, int>(Paths);
        foreach (var (key, value) in profile.Genres ?? [])
            if (value != 0 && NormalizeCatalogName(key) is { } genre)
            {
                int grade = Math.Clamp(value, -TrackProfile.MaxGenreGrade, TrackProfile.MaxGenreGrade);
                if (Math.Abs(grade) >= Math.Abs(genres.GetValueOrDefault(genre)))
                    genres[genre] = grade;
            }
        return new TrackProfile(genres, Math.Clamp(profile.Tempo, 0, TrackProfile.MaxTempo));
    }

    internal static string? NormalizeName(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;
        string name = string.Join(" ", input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (name.Length > 60 || name.Any(char.IsControl))
            return null;
        try
        {
            return name.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static List<string> NormalizeGenres(IEnumerable<string>? genres) =>
        (genres ?? []).Select(NormalizeCatalogName).OfType<string>().Distinct(Paths).ToList();

    private static List<GenrePreset> NormalizePresets(IEnumerable<GenrePreset>? presets, Guid author)
    {
        var result = new Dictionary<string, GenrePreset>(StringComparer.Ordinal);
        foreach (var preset in presets ?? [])
            if (preset is { Profile: not null } && NormalizeCatalogName(preset.Name) is { } name)
            {
                string key = IsCatalogKey(preset.Key) ? preset.Key : $"preset:{author:N}:{name.ToUpperInvariant()}";
                result[key] = new GenrePreset(name, NormalizeProfile(preset.Profile), key);
            }
        return result.Values.ToList();
    }

    private static bool SameProfile(TrackProfile first, TrackProfile second) =>
        first.Tempo == second.Tempo && first.Genres.Count == second.Genres.Count &&
        first.Genres.All(genre => second.Genres.GetValueOrDefault(genre.Key) == genre.Value);

    private static PreparedFeedback Prepare(SavedFeedback data, Dictionary<string, float[]> vectors, bool useTransitions)
    {
        // File names match moved tracks only when the name is unambiguous in the destination library.
        var names = vectors.Keys.GroupBy(path => Path.GetFileName(path), Paths).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.First(), Paths);
        var aliases = data.RenamedTracks!;
        var oldNames = aliases.Where(item => vectors.ContainsKey(item.Value)).GroupBy(item => Path.GetFileName(item.Key), Paths)
            .Select(group => (group.Key, Paths: group.Select(item => item.Value).Distinct(Paths).Take(2).ToArray()))
            .Where(group => group.Paths.Length == 1).ToDictionary(group => group.Key, group => group.Paths[0], Paths);
        string Resolve(string path)
        {
            if (vectors.ContainsKey(path))
                return path;
            if (aliases.TryGetValue(path, out string? renamed) && vectors.ContainsKey(renamed))
                return renamed;
            string name = Path.GetFileName(path);
            return names.GetValueOrDefault(name) ?? oldNames.GetValueOrDefault(name) ?? path;
        }

        var contributions = data.Shared!.OrderBy(item => item.Key).Select(item => item.Value).ToArray();
        var ratings = MergeRatings(new[] { data.Ratings }.Concat(contributions.Select(evidence => evidence.Ratings ?? [])), Resolve);
        var groups = new List<string[]>();
        foreach (var group in data.Groups.Concat(contributions.SelectMany(evidence => evidence.Groups ?? [])))
            MergeGroup(groups, group.Select(Resolve));
        var links = IndexGroups(groups);
        var catalog = BuildGenreCatalog(data);
        var profiles = MergeProfiles(new[] { ResolveProfiles(data.Profiles, data.Assignments, catalog) }
            .Concat(contributions.Select(evidence => ResolveProfiles(evidence.Profiles, evidence.Assignments, catalog))), Resolve);
        var tempo = new TempoPredictor(profiles, vectors);
        if (tempo.HasExamples && !tempo.Restore(data.TempoTraining))
            tempo.Train(48);
        ratings.AddRange(ProfileRatings(profiles, vectors, links, ratings));
        var genreExamples = GenreExamples(profiles, data.GenreLessons!, catalog, Resolve);
        var genres = new GenreClassifier(catalog, genreExamples, vectors);
        if (genres.HasExamples && !genres.Restore(data.GenreTraining))
            genres.Train(24);
        var model = new PreparedFeedback(ratings, links, profiles, null, catalog, genres, tempo, genreExamples);
        var training = data.RankingTraining;
        var transform = training is { Residual.Length: Dimensions * Dimensions } &&
            training.Residual.All(value => float.IsFinite(value) && Math.Abs(value) <= 1.5f) &&
            training.Signature == RankingSignature(model, vectors, useTransitions)
                ? training.Residual : Fit(ratings, vectors, links, useTransitions) ?? CompatibleWeights(data.Weights);
        return model with { Transform = transform };
    }

    private static (string First, string Second) PairKey(string first, string second) =>
        Paths.Compare(first, second) <= 0 ? (first.ToUpperInvariant(), second.ToUpperInvariant()) :
            (second.ToUpperInvariant(), first.ToUpperInvariant());

    private static List<Rating> MergeRatings(IEnumerable<List<Rating>> sources, Func<string, string> resolve)
    {
        var votes = sources.SelectMany(source => source.Select(rating =>
            rating with { First = resolve(rating.First), Second = resolve(rating.Second) })
            .Where(rating => !Paths.Equals(rating.First, rating.Second))
            .GroupBy(rating => (PairKey(rating.First, rating.Second), rating.Source, Direction: rating.Transition ? rating.First.ToUpperInvariant() : ""))
            .Select(group => group.Last()));

        var output = new List<Rating>();
        foreach (var pair in votes.GroupBy(rating => PairKey(rating.First, rating.Second)))
        {
            var explicitVotes = pair.Where(rating => rating.Source == RatingSource.Explicit).ToArray();
            if (explicitVotes.Length > 0)
            {
                var first = explicitVotes[0];
                output.Add(ExplicitRating(first.First, first.Second, AverageGrade(explicitVotes.Select(rating => rating.Score))));
            }
            else if (pair.FirstOrDefault(rating => rating.Source == RatingSource.Playlist) is { } playlist)
                output.Add(playlist);
            else
                output.AddRange(pair.DistinctBy(rating => rating.First, Paths));
        }
        return output;
    }

    private static Dictionary<string, TrackProfile> MergeProfiles(IEnumerable<Dictionary<string, TrackProfile>> sources,
        Func<string, string> resolve)
    {
        var votes = sources.SelectMany(source => source.Select(item => (Path: resolve(item.Key), Profile: item.Value))
            .GroupBy(item => item.Path, Paths).Select(group => group.Last()));
        var profiles = new Dictionary<string, TrackProfile>(Paths);
        foreach (var track in votes.GroupBy(item => item.Path, Paths))
        {
            var genres = track.SelectMany(item => item.Profile.Genres).GroupBy(item => item.Key, Paths)
                .Select(group => (group.Key, Grade: AverageGrade(group.Select(item => item.Value))))
                .Where(item => item.Grade != 0).ToDictionary(item => item.Key, item => item.Grade, Paths);
            profiles[track.Key] = new TrackProfile(genres, AverageGrade(track.Select(item => item.Profile.Tempo).Where(value => value > 0)));
        }
        return profiles;
    }

    private static int AverageGrade(IEnumerable<int> grades) =>
        (int)Math.Round(grades.DefaultIfEmpty(0).Average(), MidpointRounding.AwayFromZero);

    private static IEnumerable<Rating> ProfileRatings(Dictionary<string, TrackProfile> profiles,
        Dictionary<string, float[]> vectors, Dictionary<string, string[]> links, List<Rating> ratings)
    {
        var labeled = profiles.Where(item => item.Value.Tempo > 0 && item.Value.HasPositiveGenre && vectors.ContainsKey(item.Key))
            .OrderBy(item => item.Key, Paths).Select(item =>
            {
                int max = item.Value.Genres.Values.Max();
                var genres = item.Value.Genres.Where(genre => genre.Value == max).Select(genre => genre.Key).ToHashSet(Paths);
                return (Path: item.Key, item.Value.Tempo, Genres: genres);
            }).ToArray();
        if (labeled.Select(item => item.Tempo).Distinct().Take(2).Count() < 2)
            yield break;

        var used = ratings.Where(rating => rating.Source == RatingSource.Explicit)
            .Select(rating => PairKey(rating.First, rating.Second)).ToHashSet();
        for (int i = 0; i < labeled.Length; i++)
        {
            var first = labeled[i];
            int added = 0;
            for (int offset = 1; offset < labeled.Length && added < 6; offset++)
            {
                var second = labeled[(i + offset) % labeled.Length];
                int tempoGap = Math.Abs(first.Tempo - second.Tempo);
                if (tempoGap == 0 || first.Genres.Overlaps(second.Genres) || AreLinked(links, first.Path, second.Path) ||
                    !used.Add(PairKey(first.Path, second.Path)))
                    continue;
                added++;
                yield return new Rating(first.Path, second.Path, false, false, TempoGap: tempoGap);
            }
        }
    }
}
