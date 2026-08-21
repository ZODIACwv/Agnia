using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Agnia.Entities;

public record TrackPosition(float[] Vector32) : INotifyPropertyChanged
{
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
        set => _path = value;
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

    public int Number
    {
        get => _number;
        set
        {
            if (_number == value)
                return;
            _number = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(NumberLabel));
        }
    }

    public string NumberLabel => _number > 0 ? $"{_number}. " : string.Empty;

    public double? X { get; set; }
    public double? Y { get; set; }

    private string? _name;
    private string? _description;
    private string? _tooltip;
    private string? _path;
    private bool _isPlaying = false;
    private bool _isFilteredOut;
    private int _number;

    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
