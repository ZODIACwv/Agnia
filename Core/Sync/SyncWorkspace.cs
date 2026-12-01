using System.IO;
using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Globalization;
using Agnia.Core;

namespace Agnia.Sync;

internal sealed record SyncTrack(string Id, string FileName, long Length, float[]? Vector = null);
internal sealed record SyncEntry(Guid Id, string Track, int Position, bool Deleted, SyncRevision Revision);
internal sealed record SyncEdit(string? Value, SyncRevision Revision);
internal sealed record SyncPlaylist(Guid Id, string Name, bool Deleted, SyncRevision Revision, Dictionary<Guid, SyncEntry> Entries);
internal sealed record PlaylistView(Guid Id, string Name, IReadOnlyList<(Guid Id, string Track)> Entries);
internal sealed record SyncRevision(long Clock, Guid Device) : IComparable<SyncRevision>
{
    public int CompareTo(SyncRevision? other)
    {
        if (other is null)
            return 1;
        int result = Clock.CompareTo(other.Clock);
        return result == 0 ? Device.CompareTo(other.Device) : result;
    }
}

internal sealed record SyncState(Guid Device, long Clock, Dictionary<Guid, SyncPlaylist> Playlists,
    Dictionary<string, SyncEdit>? FeedbackEdits = null, HashSet<string>? ObservedTracks = null)
{
    internal static SyncState Open(string path)
    {
        if (!File.Exists(path))
            return new(Guid.NewGuid(), 0, []);
        using var input = File.OpenRead(path);
        var state = JsonSerializer.Deserialize<SyncState>(input) ?? throw new InvalidDataException("Invalid Agnia sync state.");
        state.Validate();
        return state;
    }

    internal void Save(string path) => SyncFiles.WriteJson(path, this);

    internal SyncState Observe(IReadOnlyList<PlaylistView> current, IReadOnlySet<string> knownTracks)
    {
        var next = new Dictionary<Guid, SyncPlaylist>(Playlists);
        long clock = Clock;
        SyncRevision Rev() => new(++clock, Device);
        var seen = current.Select(list => list.Id).ToHashSet();
        foreach (var list in current)
        {
            var existing = next.GetValueOrDefault(list.Id);
            var entries = new Dictionary<Guid, SyncEntry>(existing?.Entries ?? []);
            string? name = list.Name.Trim();
            if (string.IsNullOrEmpty(name))
                name = "Playlist";
            var playlist = existing is null || existing.Deleted || existing.Name != name
                ? new SyncPlaylist(list.Id, name, false, Rev(), entries)
                : existing with { Entries = entries };
            // Keep the original positions of unavailable tracks and avoid stamping a list
            // when its visible order has not changed.
            var indexed = list.Entries.Select(e => e.Id).ToHashSet();
            var oldVisible = entries.Values.Where(e => !e.Deleted && knownTracks.Contains(e.Track) &&
                    (ObservedTracks?.Contains(e.Track) != false || indexed.Contains(e.Id)))
                .OrderBy(e => e.Position).ThenBy(e => e.Revision).ThenBy(e => e.Id).ToArray();
            bool reordered = !oldVisible.Select(e => e.Id).SequenceEqual(list.Entries.Select(e => e.Id));
            var positions = oldVisible.Select(e => e.Position).Distinct().Order().ToArray();
            for (int index = 0; index < list.Entries.Count; index++)
            {
                var (id, track) = list.Entries[index];
                var old = entries.GetValueOrDefault(id);
                int position = !reordered && old is not null ? old.Position
                    : index < positions.Length ? positions[index] : positions.LastOrDefault(-1) + 1 + index - positions.Length;
                if (old is null || old.Track != track || old.Position != position || old.Deleted)
                    entries[id] = new(id, track, position, false, Rev());
            }
            foreach (var entry in oldVisible.Where(e => !indexed.Contains(e.Id)))
                entries[entry.Id] = entry with { Deleted = true, Revision = Rev() };
            next[list.Id] = playlist;
        }
        foreach (var list in Playlists.Values.Where(p => !p.Deleted && !seen.Contains(p.Id)))
            next[list.Id] = list with { Deleted = true, Revision = Rev() };
        return this with { Clock = clock, Playlists = next };
    }

    internal SyncState ObserveFeedback(Dictionary<string, string> current, Func<string, bool> canObserve)
    {
        long clock = Clock;
        var edits = new Dictionary<string, SyncEdit>(FeedbackEdits ?? []);
        foreach (var (key, value) in current)
            if (!edits.TryGetValue(key, out var old) || old.Value != value)
                edits[key] = new(value, new(++clock, Device));
        foreach (var (key, edit) in FeedbackEdits ?? [])
            if (edit.Value is not null && !current.ContainsKey(key) && canObserve(key))
                edits[key] = new(null, new(++clock, Device));
        return this with { Clock = clock, FeedbackEdits = edits };
    }

    internal bool ObserveTrackName(string id) =>
        ObservedTracks?.Contains(id) != false || FeedbackEdits?.ContainsKey("name:" + id) != true;

    internal bool CanObserveDeletion(string key, IReadOnlySet<string> available) =>
        key.Split(':').Skip(1).All(id => available.Contains(id) && ObservedTracks?.Contains(id) != false);

    internal void Validate()
    {
        bool Valid(SyncRevision? revision) => revision is { Clock: > 0 } &&
            revision.Clock <= Clock && revision.Device != Guid.Empty;
        if (Device == Guid.Empty || Clock < 0 || Clock > long.MaxValue / 2 || Playlists is null ||
            ObservedTracks?.Any(id => !SyncFiles.IsTrackId(id)) == true)
            throw new InvalidDataException("Invalid Agnia sync workspace.");
        foreach (var (id, playlist) in Playlists)
        {
            if (id == Guid.Empty || playlist is null || playlist.Id != id || !Valid(playlist.Revision) ||
                string.IsNullOrWhiteSpace(playlist.Name) || playlist.Entries is null)
                throw new InvalidDataException("Invalid playlist in Agnia sync workspace.");
            foreach (var (entryId, entry) in playlist.Entries)
                if (entryId == Guid.Empty || entry is null || entry.Id != entryId || entry.Position < 0 ||
                    !SyncFiles.IsTrackId(entry.Track) || !Valid(entry.Revision))
                    throw new InvalidDataException("Invalid playlist entry in Agnia sync workspace.");
        }
        foreach (var (key, edit) in FeedbackEdits ?? [])
        {
            bool validKey = key.Split(':') switch
            {
                ["name" or "profile", var track] => SyncFiles.IsTrackId(track),
                ["rating" or "link", var first, var second] =>
                    SyncFiles.IsTrackId(first) && SyncFiles.IsTrackId(second) && string.CompareOrdinal(first, second) < 0,
                _ => false
            };
            if (!validKey || edit is null || !Valid(edit.Revision) ||
                (key.StartsWith("link:", StringComparison.Ordinal) && edit.Value is not (null or "true")) ||
                (key.StartsWith("rating:", StringComparison.Ordinal) && edit.Value is not null && !TryRatingScore(edit.Value, out _)))
                throw new InvalidDataException("Invalid feedback edit in Agnia sync workspace.");
        }
    }

    internal static bool TryRatingScore(string value, out int score)
    {
        if (bool.TryParse(value, out bool close))
        {
            score = close ? SimilarityFeedback.MaxPairGrade : -SimilarityFeedback.MaxPairGrade;
            return true;
        }
        return int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out score) &&
            score is >= -SimilarityFeedback.MaxPairGrade and <= SimilarityFeedback.MaxPairGrade;
    }

    internal SyncState Merge(SyncState remote)
    {
        long clock = Math.Max(Clock, remote.Clock);
        var next = new Dictionary<Guid, SyncPlaylist>(Playlists);
        foreach (var (id, received) in remote.Playlists)
        {
            clock = Math.Max(clock, received.Revision.Clock);
            var local = next.GetValueOrDefault(id);
            var merged = local is null || received.Revision.CompareTo(local.Revision) > 0 ? received : local;
            var entries = new Dictionary<Guid, SyncEntry>(local?.Entries ?? []);
            foreach (var (entryId, entry) in received.Entries)
            {
                clock = Math.Max(clock, entry.Revision.Clock);
                if (!entries.TryGetValue(entryId, out var old) || entry.Revision.CompareTo(old.Revision) > 0)
                    entries[entryId] = entry;
            }
            next[id] = merged with { Entries = entries };
        }
        var edits = new Dictionary<string, SyncEdit>(FeedbackEdits ?? []);
        foreach (var (key, edit) in remote.FeedbackEdits ?? [])
        {
            clock = Math.Max(clock, edit.Revision.Clock);
            if (!edits.TryGetValue(key, out var old) || edit.Revision.CompareTo(old.Revision) > 0)
                edits[key] = edit;
        }
        return this with { Clock = clock, Playlists = next, FeedbackEdits = edits };
    }

    internal IEnumerable<PlaylistView> Visible(IReadOnlySet<string> knownTracks) =>
        Playlists.Values.Where(p => !p.Deleted)
            .Select(p => new PlaylistView(p.Id, p.Name, p.Entries.Values.Where(e => !e.Deleted && knownTracks.Contains(e.Track))
                .OrderBy(e => e.Position).ThenBy(e => e.Revision).ThenBy(e => e.Id)
                .Select(e => (e.Id, e.Track)).ToArray()));
}

internal static class SyncFiles
{
    internal static bool IsTrackId(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    internal static async Task<string> HashAsync(Stream stream, CancellationToken token) =>
        Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));

    internal static async Task<(long Length, string Id)> CopyAudioAsync(Stream source, string path, CancellationToken token,
        long? expectedLength = null)
    {
        await using var destination = File.Create(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        long length = 0;
        try
        {
            int read;
            while ((read = await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
            {
                length += read;
                if (length > expectedLength)
                    throw new InvalidDataException("The audio entry exceeds its declared length.");
                hash.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            }
            return (length, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static void WriteJson<T>(string path, T value)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temporary))
                JsonSerializer.Serialize(stream, value);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
