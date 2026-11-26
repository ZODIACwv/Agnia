using System.ComponentModel;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;

namespace Agnia.Entities;

public class TrackPosition(float[] vector32) : INotifyPropertyChanged, ITrackListRow
{
    public float[] Vector32 { get; init; } = vector32;

    public string? Name
    {
        get => _name;
        set
        {
            _name = value;
            OnPropertyChanged();
        }
    }
    public string? Description
    {
        get => _description;
        set
        {
            _description = value;
            OnPropertyChanged();
        }
    }
    public string? Tooltip
    {
        get => _tooltip;
        set
        {
            _tooltip = value;
            OnPropertyChanged();
        }
    }
    public string? Path
    {
        get => _path;
        set
        {
            if (_path == value)
                return;
            _path = value;
            OnPropertyChanged();
        }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            _isPlaying = value;
            OnPropertyChanged();
        }
    }

    public bool IsFilteredOut
    {
        get => _isFilteredOut;
        set
        {
            if (_isFilteredOut == value)
                return;
            _isFilteredOut = value;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    public TrackPosition Track => this;

    [JsonIgnore]
    public string SelectionKey => Path ?? string.Empty;

    [JsonIgnore]
    public string ListNumber
    {
        get => _listNumber;
        internal set
        {
            if (_listNumber == value)
                return;
            _listNumber = value;
            OnPropertyChanged();
        }
    }

    internal static string FormatListNumber(int index) => index < 0 ? string.Empty : $"{index + 1}. ";

    [JsonIgnore]
    public bool IsPinnedBoundary
    {
        get => _isPinnedBoundary;
        internal set
        {
            if (_isPinnedBoundary == value)
                return;
            _isPinnedBoundary = value;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    public bool IsPinned
    {
        get => _isPinned;
        internal set
        {
            if (_isPinned == value)
                return;
            _isPinned = value;
            OnPropertyChanged();
        }
    }

    internal int LibraryOrder { get; set; }

    [JsonIgnore]
    public bool IsLinked
    {
        get => _isLinked;
        internal set
        {
            if (_isLinked == value)
                return;
            _isLinked = value;
            OnPropertyChanged();
        }
    }

    public double? X { get; set; }
    public double? Y { get; set; }

    private string? _name;
    private string? _description;
    private string? _tooltip;
    private string? _path;
    private bool _isPlaying = false;
    private bool _isFilteredOut;
    private bool _isPinned;
    private bool _isLinked;
    private bool _isPinnedBoundary;
    private string _listNumber = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
