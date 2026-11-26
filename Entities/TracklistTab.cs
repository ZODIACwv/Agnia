using Newtonsoft.Json;
using System.ComponentModel;

namespace Agnia.Entities;

internal sealed class TracklistTab : INotifyPropertyChanged
{
    public string Name { get; set; } = "Library";
    public string Search { get; set; } = string.Empty;
    public double Offset { get; set; }
    public string[] Selection { get; set; } = [];
    public string? SelectionAnchor { get; set; }
    public string? SearchFocus { get; set; }
    public bool FollowPlayback { get; set; }
    internal string? RevealedTrack { get; set; }
    public HashSet<string> Pins { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Guid PlaylistId { get; set; }
    public List<string>? Playlist { get; set; }
    public bool ShouldSerializePlaylist() => false;

    [JsonIgnore]
    public string Header { get; private set; } = string.Empty;

    [JsonIgnore]
    public string PositionInfo { get; private set; } = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void UpdatePosition(int tracklistPosition, int playlistPosition)
    {
        string header = tracklistPosition > 0 ? $"{Name} · {tracklistPosition}" : Name;
        string info = tracklistPosition > 0 ? $"Tracklist position for the current track · {tracklistPosition}" : Name;
        if (playlistPosition > 0)
            info += $"\nPlaylist position for the current track · {playlistPosition}";

        if (Header != header)
        {
            Header = header;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Header)));
        }
        if (PositionInfo != info)
        {
            PositionInfo = info;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PositionInfo)));
        }
    }
}

internal sealed class TrackPlaylist : INotifyPropertyChanged
{
    private string _name = "Playlist";

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name
    {
        get => _name;
        set
        {
            if (_name == value)
                return;
            _name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }
    public List<TrackPlaylistEntry> Entries { get; set; } = [];
    [JsonProperty("Tracks", NullValueHandling = NullValueHandling.Ignore)]
    public List<string>? LegacyTracks { get; set; }
    public string[] Selection { get; set; } = [];
    public string? SelectionAnchor { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed record TrackPlaylistEntry(Guid Id, string Path)
{
    [JsonIgnore]
    internal string Key => Id.ToString("N");
}

internal interface ITrackListRow
{
    TrackPosition Track { get; }
    string SelectionKey { get; }
}

internal sealed class PlaylistTrackRow(TrackPlaylistEntry entry, TrackPosition track) : ITrackListRow, INotifyPropertyChanged
{
    internal TrackPlaylistEntry Entry { get; } = entry;
    public TrackPosition Track { get; } = track;
    public string SelectionKey => Entry.Key;
    public bool IsPinnedBoundary => false;
    public string ListNumber
    {
        get => _listNumber;
        internal set
        {
            if (_listNumber == value)
                return;
            _listNumber = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ListNumber)));
        }
    }
    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (_isPlaying == value)
                return;
            _isPlaying = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPlaying)));
        }
    }

    private bool _isPlaying;
    private string _listNumber = string.Empty;
    public event PropertyChangedEventHandler? PropertyChanged;
}
