using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AutoLuma.Models;

public sealed class MonitorInfo : INotifyPropertyChanged
{
    private int _currentBrightness;
    private int _offset;
    private bool _isExcludedFromAuto;
    private int _learnedPointCount;
    private string _statusNote = string.Empty;

    /// <summary>Stable identifier used for persisting per-monitor offsets and exclusions.</summary>
    public required string Id { get; init; }

    /// <summary>Display name shown in the UI (e.g., "Built-in Display" or "DELL U2723QE").</summary>
    public required string FriendlyName { get; init; }

    /// <summary>GDI device name (e.g., \\.\DISPLAY1).</summary>
    public required string GdiDeviceName { get; init; }

    /// <summary>Normalized device hardware path or WMI instance ID.</summary>
    public string DevicePath { get; init; } = string.Empty;

    public int DisplayIndex { get; init; }
    public bool IsPrimary { get; init; }
    public bool IsInternal { get; init; }
    public DisplayControlMethod ControlMethod { get; init; }
    public bool IsControllable => ControlMethod != DisplayControlMethod.Unsupported;

    public int MinHardwareLevel { get; init; }
    public int MaxHardwareLevel { get; init; } = 100;

    public int CurrentBrightness
    {
        get => _currentBrightness;
        set
        {
            int clamped = Math.Clamp(value, 0, 100);
            if (_currentBrightness != clamped)
            {
                _currentBrightness = clamped;
                OnPropertyChanged();
            }
        }
    }

    public int Offset
    {
        get => _offset;
        set
        {
            int clamped = Math.Clamp(value, -50, 50);
            if (_offset != clamped)
            {
                _offset = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(OffsetDisplay));
            }
        }
    }

    public bool IsExcludedFromAuto
    {
        get => _isExcludedFromAuto;
        set
        {
            if (_isExcludedFromAuto != value)
            {
                _isExcludedFromAuto = value;
                OnPropertyChanged();
            }
        }
    }

    public int LearnedPointCount
    {
        get => _learnedPointCount;
        set
        {
            int clamped = Math.Max(0, value);
            if (_learnedPointCount != clamped)
            {
                _learnedPointCount = clamped;
                OnPropertyChanged();
            }
        }
    }

    public string StatusNote
    {
        get => _statusNote;
        set
        {
            if (_statusNote != value)
            {
                _statusNote = value;
                OnPropertyChanged();
            }
        }
    }

    public string ControlMethodLabel => ControlMethod switch
    {
        DisplayControlMethod.Wmi => "WMI",
        DisplayControlMethod.DdcCi => "DDC/CI",
        _ => "Unsupported"
    };

    public string OffsetDisplay => Offset == 0 ? "0%" : Offset > 0 ? $"+{Offset}%" : $"{Offset}%";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
