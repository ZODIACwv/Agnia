using System.Diagnostics;
using System.IO;
using Agnia.Entities;
using Newtonsoft.Json;

namespace Agnia.Core;

public sealed class CachedTrack
{
    public string FileName { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public float[] Vector32 { get; set; } = [];
    public double? X { get; set; }
    public double? Y { get; set; }
}

public sealed class TrackCache
{
    public static TrackCache Default { get; } = new();

    private readonly Dictionary<string, CachedTrack> _items = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly string _path;

    private TrackCache()
    {
        _path = Path.Combine(AppStorage.Root, ContrastiveEncoder.CacheFileName);
        Load();
    }

    public void Clear()
    {
        lock (_lock)
            _items.Clear();

        try
        {
            if (File.Exists(_path))
                File.Delete(_path);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to delete track cache: {ex.Message}");
        }
    }

    public bool TryGet(string fileName, out CachedTrack cached)
    {
        lock (_lock)
        {
            if (_items.TryGetValue(fileName, out var item) && item.Vector32 is { Length: > 0 })
            {
                cached = item;
                return true;
            }
        }

        cached = null!;
        return false;
    }

    public void Upsert(TrackPosition track)
    {
        string key = track.Path is { } path ? Clasterizer.GetEmbeddingCacheKey(path) : Clasterizer.GetTrackNameKey(track);
        if (key.Length == 0 || track.Vector32 is not { Length: > 0 })
            return;

        lock (_lock)
        {
            _items[key] = new CachedTrack
            {
                FileName = Clasterizer.GetTrackNameKey(track),
                DisplayName = track.Name,
                Vector32 = track.Vector32,
                X = track.X,
                Y = track.Y
            };
        }
    }

    public void Upsert(IEnumerable<TrackPosition> tracks)
    {
        foreach (var track in tracks)
            Upsert(track);
    }

    internal void RenameTrack(string oldPath, TrackPosition track)
    {
        lock (_lock)
        {
            _items.Remove(Clasterizer.GetEmbeddingCacheKey(oldPath));
            Upsert(track);
        }
    }

    public void Save()
    {
        try
        {
            Dictionary<string, CachedTrack> snapshot;
            lock (_lock)
                snapshot = new(_items, StringComparer.OrdinalIgnoreCase);

            string? dir = Path.GetDirectoryName(_path);
            if (dir is not null && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            File.WriteAllText(_path, JsonConvert.SerializeObject(snapshot));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to save track cache: {ex.Message}");
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
                return;

            var loaded = JsonConvert.DeserializeObject<Dictionary<string, CachedTrack>>(File.ReadAllText(_path));
            if (loaded is null)
                return;

            lock (_lock)
            {
                foreach (var (key, value) in loaded)
                {
                    if (value.Vector32 is not { Length: > 0 })
                        continue;
                    string name = string.IsNullOrWhiteSpace(value.FileName) ? key : value.FileName;
                    value.FileName = name;
                    _items[key] = value;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to load track cache: {ex.Message}");
        }
    }
}
