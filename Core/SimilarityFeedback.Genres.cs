using System.Text;
using Newtonsoft.Json;

namespace Agnia.Core;

internal sealed record GenreDefinition(string Key, string Name, int DefaultGrade = 5, bool Deleted = false,
    string[]? PreviousNames = null);
internal sealed record PresetAssignment(string Key, Dictionary<string, int> GenreOverrides, int? TempoOverride)
{
    public int TempoScale => TrackProfile.MaxTempo;

    [JsonConstructor]
    private PresetAssignment(string key, Dictionary<string, int> genreOverrides, int? tempoOverride, int? tempoScale)
        : this(key, genreOverrides, tempoOverride is { } tempo ? TrackProfile.ReadTempo(tempo, tempoScale) : null) { }
}

internal sealed partial class SimilarityFeedback
{
    private sealed record GenreCatalog(Dictionary<string, GenreDefinition> Genres, Dictionary<string, GenreDefinition> Names,
        Dictionary<string, GenrePreset> Presets)
    {
        internal TrackProfile Canonicalize(TrackProfile profile, bool preserveZero = false)
        {
            var values = new Dictionary<string, int>(Paths);
            foreach (var (name, value) in profile.Genres)
            {
                var genre = Names.GetValueOrDefault(name);
                if (genre?.Deleted == true || (!preserveZero && value == 0))
                    continue;
                values[genre?.Name ?? name] = value;
            }
            return new TrackProfile(values, profile.Tempo);
        }

        internal TrackProfile Apply(PresetAssignment assignment)
        {
            var profile = Presets.GetValueOrDefault(assignment.Key)?.Profile ?? EmptyProfile();
            var values = new Dictionary<string, int>(profile.Genres, Paths);
            foreach (var (name, grade) in Canonicalize(new TrackProfile(assignment.GenreOverrides, 0), preserveZero: true).Genres)
                if (grade != 0)
                    values[name] = grade;
                else
                    values.Remove(name);
            return new TrackProfile(values, assignment.TempoOverride ?? profile.Tempo);
        }
    }

    private static TrackProfile EmptyProfile() => new(new Dictionary<string, int>(Paths), 0);

    // The generated key for a quick preset stays attached to its genre when the name is edited.
    private static string GenreKey(string name) => "genre:" + name.ToUpperInvariant();
    private static bool IsCatalogKey(string? key) => !string.IsNullOrWhiteSpace(key) && key.Length <= 160;

    internal static string? NormalizeCatalogName(string? input)
    {
        if (NormalizeName(input) is not { } name)
            return null;
        int index = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            if (Rune.IsLetter(rune))
                return name[..index] + Rune.ToUpperInvariant(rune).ToString() + name[(index + rune.Utf16SequenceLength)..];
            index += rune.Utf16SequenceLength;
        }
        return name;
    }

    internal IReadOnlyList<GenreDefinition> Genres() => _model.Catalog.Genres.Values.Where(genre => !genre.Deleted)
        .DistinctBy(genre => genre.Name, Paths).OrderBy(genre => genre.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    internal IReadOnlyList<string> GenreNames() => Genres().Select(genre => genre.Name).ToArray();

    internal IReadOnlyList<GenrePreset> Presets(bool includeGenreDefaults = false)
    {
        var presets = _model.Catalog.Presets.Values.Where(preset => includeGenreDefaults || !preset.IsGenre).ToArray();
        var displayNames = presets.Select(preset => preset.Name).ToHashSet(Paths);
        var seen = new HashSet<string>(Paths);
        var result = new List<GenrePreset>();
        foreach (var preset in presets.OrderBy(preset => preset.IsGenre).ThenBy(preset => preset.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            if (seen.Add(preset.Name))
            {
                result.Add(preset);
                continue;
            }
            int suffix = 2;
            string label;
            do { label = $"{preset.Name} ({suffix++})"; } while (!displayNames.Add(label));
            result.Add(preset with { Name = label });
        }
        return result;
    }

    internal GenrePreset? FindPreset(string key) => _model.Catalog.Presets.GetValueOrDefault(key);

    internal TrackProfile CanonicalProfile(TrackProfile profile, bool preserveZero = false) =>
        _model.Catalog.Canonicalize(profile, preserveZero);

    internal GenreDefinition SaveGenre(string? key, string input, int grade)
    {
        string name = NormalizeCatalogName(input) ?? throw new ArgumentException("Enter a genre name of up to 60 characters.");
        if (_model.Catalog.Names.TryGetValue(name, out var owner) && owner.Key != key && !owner.Deleted)
            throw new ArgumentException("A genre already uses that name or used it before.");
        var existing = key is not null ? _model.Catalog.Genres.GetValueOrDefault(key) : null;
        if (existing is null && owner is { Deleted: true } && Paths.Equals(owner.Name, name))
            existing = owner;
        var previousNames = existing is null || Paths.Equals(existing.Name, name) ? existing?.PreviousNames :
            NormalizeGenres((existing.PreviousNames ?? []).Append(existing.Name)).ToArray();
        string genreKey = GenreKey(name);
        if (existing is null && _model.Catalog.Genres.ContainsKey(genreKey))
            genreKey = $"genre:{Guid.NewGuid():N}";
        var genre = new GenreDefinition(existing?.Key ?? genreKey, name, Math.Clamp(grade, 0, 5), PreviousNames: previousNames);
        SaveGenreDefinition(genre);
        return genre;
    }

    internal void DeleteGenre(GenreDefinition genre)
    {
        var names = (genre.PreviousNames ?? []).Append(genre.Name).ToHashSet(Paths);
        Dictionary<string, int> RemoveGrade(Dictionary<string, int> grades) =>
            grades.Where(item => !names.Contains(item.Key)).ToDictionary(item => item.Key, item => item.Value, Paths);
        TrackProfile RemoveFromProfile(TrackProfile profile) => profile with { Genres = RemoveGrade(profile.Genres) };

        var profiles = _data.Profiles!.ToDictionary(item => item.Key, item => RemoveFromProfile(item.Value), Paths);
        var assigned = new Dictionary<string, PresetAssignment>(Paths);
        foreach (var (path, assignment) in _data.Assignments!)
            if (assignment.Key == genre.Key)
                profiles[path] = RemoveFromProfile(_model.Catalog.Apply(assignment));
            else
                assigned[path] = assignment with { GenreOverrides = RemoveGrade(assignment.GenreOverrides) };

        Commit(_data with
        {
            Genres = _data.Genres!.Where(item => item.Key != genre.Key).Append(genre with { Deleted = true }).ToList(),
            Presets = _data.Presets!.Select(item => item with { Profile = RemoveFromProfile(item.Profile) }).ToList(),
            Profiles = profiles,
            Assignments = assigned,
            CatalogUpdated = NextStamp(_data.CatalogUpdated),
            ProfilesUpdated = NextStamp(_data.ProfilesUpdated)
        });
    }

    private void SaveGenreDefinition(GenreDefinition genre)
    {
        var local = _data.Genres!.Where(item => item.Key != genre.Key).Append(genre).ToList();
        Commit(_data with { Genres = local, CatalogUpdated = NextStamp(_data.CatalogUpdated) });
    }

    internal GenrePreset SavePreset(string? key, string input, TrackProfile profile)
    {
        string name = NormalizeCatalogName(input) ?? throw new ArgumentException("Enter a preset name of up to 60 characters.");
        if (_data.Presets!.Any(preset => preset.Key != key && Paths.Equals(preset.Name, name)))
            throw new ArgumentException("A local preset already uses that name.");
        var saved = new GenrePreset(name, _model.Catalog.Canonicalize(NormalizeProfile(profile)), key ?? $"preset:{Guid.NewGuid():N}");
        var presets = _data.Presets!.Where(preset => preset.Key != saved.Key).Append(saved).ToList();
        var deleted = _data.DeletedPresets!.Where(item => item != saved.Key).ToList();
        Commit(_data with { Presets = presets, DeletedPresets = deleted, CatalogUpdated = NextStamp(_data.CatalogUpdated) });
        return saved;
    }

    internal void DeletePreset(GenrePreset preset)
    {
        var assignments = new Dictionary<string, PresetAssignment>(_data.Assignments!, Paths);
        var profiles = new Dictionary<string, TrackProfile>(_data.Profiles!, Paths);
        var affected = assignments.Where(item => item.Value.Key == preset.Key).ToArray();
        foreach (var (path, assignment) in affected)
        {
            profiles[path] = _model.Catalog.Apply(assignment);
            assignments.Remove(path);
        }
        Commit(_data with
        {
            Presets = _data.Presets!.Where(item => item.Key != preset.Key).ToList(),
            DeletedPresets = _data.DeletedPresets!.Append(preset.Key).Distinct().ToList(),
            Assignments = assignments,
            Profiles = profiles,
            CatalogUpdated = NextStamp(_data.CatalogUpdated),
            ProfilesUpdated = affected.Length == 0 ? _data.ProfilesUpdated : NextStamp(_data.ProfilesUpdated)
        });
    }

    internal PresetAssignment? AssignmentFor(string path)
    {
        if (!_data.Assignments!.TryGetValue(path, out var assignment))
            return null;
        var overrides = _model.Catalog.Canonicalize(new TrackProfile(assignment.GenreOverrides, 0), preserveZero: true);
        return assignment with { GenreOverrides = overrides.Genres };
    }

    private TrackProfile? LocalProfileFor(string path)
    {
        if (_data.Assignments!.TryGetValue(path, out var assignment))
            return _model.Catalog.Apply(assignment);
        return _data.Profiles!.TryGetValue(path, out var profile) ? _model.Catalog.Canonicalize(profile) : null;
    }

    internal bool SaveAssignment(string path, PresetAssignment assignment)
    {
        if (FindPreset(assignment.Key) is null)
            throw new ArgumentException("This preset is no longer available.");
        assignment = NormalizeAssignment(assignment);
        var previous = AssignmentFor(path);
        if (previous is not null && previous.Key == assignment.Key && previous.TempoOverride == assignment.TempoOverride &&
            previous.GenreOverrides.Count == assignment.GenreOverrides.Count &&
            previous.GenreOverrides.All(item => assignment.GenreOverrides.TryGetValue(item.Key, out int value) && item.Value == value))
            return false;
        var assignments = new Dictionary<string, PresetAssignment>(_data.Assignments!, Paths) { [path] = assignment };
        var profiles = new Dictionary<string, TrackProfile>(_data.Profiles!, Paths);
        profiles.Remove(path);
        Commit(_data with { Assignments = assignments, Profiles = profiles, ProfilesUpdated = NextStamp(_data.ProfilesUpdated) });
        return true;
    }

    private static PresetAssignment NormalizeAssignment(PresetAssignment assignment)
    {
        var overrides = new Dictionary<string, int>(Paths);
        foreach (var (name, value) in assignment.GenreOverrides ?? [])
            if (NormalizeCatalogName(name) is { } genre)
                overrides[genre] = Math.Clamp(value, -TrackProfile.MaxGenreGrade, TrackProfile.MaxGenreGrade);
        return assignment with
        {
            GenreOverrides = overrides,
            TempoOverride = assignment.TempoOverride is { } tempo ? Math.Clamp(tempo, 0, TrackProfile.MaxTempo) : null
        };
    }

    private static Dictionary<string, PresetAssignment> NormalizeAssignments(Dictionary<string, PresetAssignment>? assignments)
    {
        var result = new Dictionary<string, PresetAssignment>(Paths);
        foreach (var (path, assignment) in assignments ?? [])
            if (!string.IsNullOrWhiteSpace(path) && assignment is not null && IsCatalogKey(assignment.Key))
                result[path] = NormalizeAssignment(assignment);
        return result;
    }

    private static List<GenreDefinition> NormalizeGenreDefinitions(IEnumerable<GenreDefinition>? genres)
    {
        var result = new Dictionary<string, GenreDefinition>(StringComparer.Ordinal);
        foreach (var genre in genres ?? [])
            if (genre is not null && IsCatalogKey(genre.Key) && NormalizeCatalogName(genre.Name) is { } name)
                result[genre.Key] = genre with { Name = name, DefaultGrade = Math.Clamp(genre.DefaultGrade, 0, 5),
                    PreviousNames = NormalizeGenres(genre.PreviousNames).ToArray() };
        return result.Values.ToList();
    }

    private static List<string> NormalizePresetKeys(IEnumerable<string>? keys) =>
        (keys ?? []).Where(IsCatalogKey).Distinct().ToList();

    private static Dictionary<string, TrackProfile> ResolveProfiles(Dictionary<string, TrackProfile>? profiles,
        Dictionary<string, PresetAssignment>? assignments, GenreCatalog catalog)
    {
        var result = new Dictionary<string, TrackProfile>(Paths);
        foreach (var (path, profile) in profiles ?? [])
            result[path] = catalog.Canonicalize(profile);
        foreach (var (path, assignment) in assignments ?? [])
            result[path] = catalog.Apply(assignment);
        return result;
    }

    private static GenreCatalog BuildGenreCatalog(SavedFeedback data)
    {
        var contributors = data.Shared!.OrderBy(item => item.Value.CatalogUpdated).ThenBy(item => item.Key)
            .Select(item => item.Value).ToArray();
        var namedProfiles = data.Profiles!.Values.Concat(contributors.SelectMany(item => (item.Profiles ?? []).Values))
            .Concat(data.Presets!.Concat(contributors.SelectMany(item => item.Presets ?? [])).Select(preset => preset.Profile));
        var overrideNames = data.Assignments!.Values
            .Concat(contributors.SelectMany(item => (item.Assignments ?? []).Values))
            .SelectMany(assignment => assignment.GenreOverrides.Keys);
        var genres = TrackProfile.DefaultGenres.Concat(data.CustomGenres!).Concat(contributors.SelectMany(item => item.CustomGenres ?? []))
            .Concat(namedProfiles.SelectMany(profile => profile.Genres.Keys)).Concat(overrideNames)
            .Distinct(Paths).ToDictionary(GenreKey, name => new GenreDefinition(GenreKey(name), name), StringComparer.Ordinal);
        var definitions = contributors.SelectMany(item => item.Genres ?? []).Concat(data.Genres!);
        var names = new Dictionary<string, GenreDefinition>(Paths);
        foreach (var definition in genres.Values)
            names[definition.Name] = definition;
        foreach (var definition in definitions)
        {
            genres[definition.Key] = definition;
            foreach (string alias in (definition.PreviousNames ?? []).Append(definition.Name))
                names[alias] = definition;
        }
        foreach (var definition in genres.Values.ToArray())
            if (names[definition.Name].Key != definition.Key)
                genres.Remove(definition.Key);

        var presets = new Dictionary<string, GenrePreset>(StringComparer.Ordinal);
        void Apply(IEnumerable<GenrePreset>? source, IEnumerable<string>? deleted)
        {
            foreach (var preset in source ?? [])
                presets[preset.Key] = preset;
            foreach (var key in deleted ?? [])
                presets.Remove(key);
        }
        foreach (var contributor in contributors)
            Apply(contributor.Presets, contributor.DeletedPresets);
        Apply(data.Presets, data.DeletedPresets);
        var catalog = new GenreCatalog(genres, names, presets);
        foreach (var (key, preset) in presets.ToArray())
            presets[key] = preset with { Profile = catalog.Canonicalize(preset.Profile) };
        foreach (var genre in genres.Values.Where(genre => !genre.Deleted))
        {
            var profile = EmptyProfile();
            if (genre.DefaultGrade > 0)
                profile.Genres[genre.Name] = genre.DefaultGrade;
            presets[genre.Key] = new GenrePreset(genre.Name, profile, genre.Key, IsGenre: true);
        }
        return catalog;
    }
}
