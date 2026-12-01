using Agnia.Sync;
using System.Globalization;
using Newtonsoft.Json;
using System.IO;

namespace Agnia.Core;

internal sealed partial class SimilarityFeedback
{
    private const string PortablePrefix = "agnia:";
    private sealed record SyncProfile(TrackProfile Profile, PresetAssignment? Assignment);

    internal Dictionary<string, string> ObservePersonalFeedback(Func<string, string?> idFor)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string path in _data.Profiles!.Keys.Concat(_data.Assignments!.Keys).Distinct(Paths))
            if (idFor(path) is { } id && LocalProfileFor(path) is { } profile)
                result["profile:" + id] = ProfileJson(profile, AssignmentFor(path));
        foreach (var rating in _data.Ratings.Where(rating => rating.Source == RatingSource.Explicit))
            if (idFor(rating.First) is { } first && idFor(rating.Second) is { } second && first != second)
            {
                result[PairEditKey("rating", first, second)] = rating.Score switch
                {
                    MaxPairGrade => "true",
                    -MaxPairGrade => "false",
                    _ => rating.Score.ToString(CultureInfo.InvariantCulture)
                };
            }
        foreach (var group in _data.Groups)
        {
            var ids = group.Select(idFor).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            for (int i = 1; i < ids.Length; i++)
                result[PairEditKey("link", ids[0], ids[i])] = "true";
        }
        return result;
    }

    internal bool ApplyPersonalFeedback(SyncState workspace, Func<string, string?> pathFor, Func<string, string?> idFor)
    {
        var profiles = new Dictionary<string, TrackProfile>(_data.Profiles!, Paths);
        var assignments = new Dictionary<string, PresetAssignment>(_data.Assignments!, Paths);
        var ratings = _data.Ratings.Where(r => r.Source == RatingSource.Explicit)
            .GroupBy(r => PairKey(r.First, r.Second)).ToDictionary(group => group.Key, group => group.Last());
        var links = new Dictionary<(string First, string Second), string[]>();
        var previousLinks = new HashSet<(string First, string Second)>();
        foreach (var group in _data.Groups)
        {
            var members = group.Select(path => (Path: path, Id: idFor(path))).OrderBy(item => item.Id is null)
                .ThenBy(item => item.Id ?? item.Path, StringComparer.Ordinal).ToArray();
            for (int i = 1; i < members.Length; i++)
            {
                string first = members[0].Path;
                string second = members[i].Path;
                var pair = PairKey(first, second);
                previousLinks.Add(pair);
                if (members[0].Id is null || members[i].Id is null || members[0].Id == members[i].Id)
                    links[pair] = [first, second];
            }
        }
        bool profilesChanged = false;
        bool ratingsChanged = false;
        foreach (var (key, edit) in workspace.FeedbackEdits ?? [])
        {
            string[] segments = key.Split(':');
            if (segments.Length < 2 || pathFor(segments[1]) is not { } first)
                continue;
            if (segments is ["profile", _])
            {
                if (edit.Value is null)
                {
                    profilesChanged |= profiles.Remove(first);
                    profilesChanged |= assignments.Remove(first);
                }
                else if (LocalProfileFor(first) is not { } old || ProfileJson(old, AssignmentFor(first)) != edit.Value)
                {
                    var profile = JsonConvert.DeserializeObject<SyncProfile>(edit.Value)
                        ?? throw new InvalidDataException("Invalid Agnia track profile.");
                    if (profile.Assignment is { } assignment && FindPreset(assignment.Key) is not null)
                    {
                        profiles.Remove(first);
                        assignments[first] = NormalizeAssignment(assignment);
                    }
                    else
                    {
                        profiles[first] = _model.Catalog.Canonicalize(NormalizeProfile(profile.Profile));
                        assignments.Remove(first);
                    }
                    profilesChanged = true;
                }
            }
            if (segments is ["rating" or "link", _, var secondId] && pathFor(secondId) is { } second && !Paths.Equals(first, second))
            {
                var pair = PairKey(first, second);
                if (segments[0] == "link")
                {
                    if (edit.Value is not null)
                        links.TryAdd(pair, [first, second]);
                }
                else if (edit.Value is null)
                    ratingsChanged |= ratings.Remove(pair);
                else if (SyncState.TryRatingScore(edit.Value, out int score) && ratings.GetValueOrDefault(pair)?.Score != score)
                {
                    ratings[pair] = ExplicitRating(first, second, score);
                    ratingsChanged = true;
                }
            }
        }
        bool linksChanged = !previousLinks.SetEquals(links.Keys);
        if (!profilesChanged && !ratingsChanged && !linksChanged)
            return false;
        Commit(_data with
        {
            Profiles = profiles,
            Assignments = assignments,
            ProfilesUpdated = profilesChanged ? NextStamp(_data.ProfilesUpdated) : _data.ProfilesUpdated,
            Ratings = ratingsChanged ? [.. _data.Ratings.Where(r => r.Source != RatingSource.Explicit), .. ratings.Values] : _data.Ratings,
            Groups = linksChanged ? NormalizeGroups(links.Values) : _data.Groups,
            SimilarityUpdated = ratingsChanged || linksChanged ? NextStamp(_data.SimilarityUpdated) : _data.SimilarityUpdated
        });
        return true;
    }

    internal string ExportForSync(Func<string, string?> idFor)
    {
        PersistFeedbackSnapshot();
        var share = CreateShare(genresOnly: false);
        var users = new Dictionary<Guid, TesterData>();
        foreach (var (author, tester) in share.Testers)
        {
            var contribution = tester;
            if (author == _data.Author)
                contribution = tester with
                {
                    ProfilesUpdated = null,
                    Profiles = null,
                    Assignments = null,
                    Groups = null,
                    Ratings = tester.Ratings?.Where(r => r.Source != RatingSource.Explicit).ToList()
                };
            users[author] = MapTester(contribution, path => idFor(path) ?? PortableId(path));
        }
        return JsonConvert.SerializeObject(share with { Testers = users });
    }

    internal bool ImportForSync(string json, Func<string, string?> pathFor)
    {
        var share = JsonConvert.DeserializeObject<ShareFile>(json);
        if (share is null || share.Version != ShareVersion || share.Kind != "model" || share.Testers is null)
            throw new InvalidDataException("Invalid Agnia feedback for sync.");
        var users = share.Testers.Where(user => user.Value is not null).ToDictionary(user => user.Key,
            user => MapTester(user.Value, id => SyncFiles.IsTrackId(id) ? pathFor(id) ?? PortablePrefix + id : null));
        return Import([share with { Testers = users }], genresOnly: false);
    }

    internal void BindSyncedTracks(IEnumerable<(string Id, string Path)> tracks)
    {
        var aliases = new Dictionary<string, string>(_data.RenamedTracks!, Paths);
        bool changed = false;
        foreach (var (id, path) in tracks)
        {
            string portable = PortablePrefix + id;
            if (aliases.GetValueOrDefault(portable) == path)
                continue;
            aliases[portable] = path;
            changed = true;
        }
        if (changed)
            Commit(_data with { RenamedTracks = aliases });
    }

    private static string? PortableId(string path)
    {
        string id = path.StartsWith(PortablePrefix, StringComparison.Ordinal) ? path[PortablePrefix.Length..] : path;
        return SyncFiles.IsTrackId(id) ? id : null;
    }

    private static string PairEditKey(string type, string first, string second) =>
        string.CompareOrdinal(first, second) < 0 ? $"{type}:{first}:{second}" : $"{type}:{second}:{first}";

    private static TesterData MapTester(TesterData tester, Func<string, string?> map)
    {
        var ratings = tester.Ratings?.Select(rating => (Rating: rating, First: map(rating.First), Second: map(rating.Second)))
            .Where(item => item.First is not null && item.Second is not null && !Paths.Equals(item.First, item.Second))
            .Select(item => item.Rating with { First = item.First!, Second = item.Second! }).ToList();
        var groups = tester.Groups?.Select(group => group.Select(map).OfType<string>().Distinct(Paths).ToArray())
            .Where(group => group.Length > 1).ToList();
        Dictionary<string, T>? MapDictionary<T>(Dictionary<string, T>? source) =>
            source?.Select(item => (Path: map(item.Key), item.Value)).Where(item => item.Path is not null)
                .GroupBy(item => item.Path!, Paths).ToDictionary(group => group.Key, group => group.First().Value, Paths);
        return tester with
        {
            Ratings = ratings, Groups = groups, Profiles = MapDictionary(tester.Profiles),
            Assignments = MapDictionary(tester.Assignments)
        };
    }

    private static string ProfileJson(TrackProfile profile, PresetAssignment? assignment)
    {
        static Dictionary<string, int> Ordered(Dictionary<string, int> values) => values
            .OrderBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
        return JsonConvert.SerializeObject(new SyncProfile(profile with { Genres = Ordered(profile.Genres) },
            assignment is null ? null : assignment with { GenreOverrides = Ordered(assignment.GenreOverrides) }));
    }
}
