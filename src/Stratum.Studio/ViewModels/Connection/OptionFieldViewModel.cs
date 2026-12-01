using System.Collections;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Stratum.Studio.ViewModels.Connection;

internal enum OptionFieldKind { Toggle, Integer, Bytes, Duration, Choice, Text, ReadOnlyText }

internal sealed partial class OptionFieldViewModel : ObservableObject, INotifyDataErrorInfo
{
    private readonly object _defaultValue;
    [ObservableProperty] public partial string Text { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsOn { get; set; }
    [ObservableProperty] public partial string? SelectedChoice { get; set; }
    [ObservableProperty] public partial bool IsChanged { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }
    public string Name { get; }
    public OptionFieldKind Kind { get; }
    public IReadOnlyList<string> Choices { get; }
    public bool IsReadOnly { get; }
    public bool HasErrors => Error is not null;
    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

    public OptionFieldViewModel(string name, OptionFieldKind kind, object defaultValue, IReadOnlyList<string>? choices = null, bool isReadOnly = false)
    {
        Name = name;
        Kind = kind;
        _defaultValue = defaultValue;
        Choices = choices ?? [];
        IsReadOnly = isReadOnly || kind == OptionFieldKind.ReadOnlyText;
        Reset();
    }

    public void Reset()
    {
        SetValue(_defaultValue);
        SetError(null);
    }

    public void SetValue(object value)
    {
        Text = Kind == OptionFieldKind.Bytes ? FormatBytes(Convert.ToInt64(value, CultureInfo.InvariantCulture)) : value is TimeSpan duration ? $"{duration.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)} ms" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        IsOn = value is true;
        SelectedChoice = Choices.Count > 0 ? value.ToString() : null;
        UpdateChanged();
    }

    public IEnumerable GetErrors(string? propertyName) => Error is null ? Array.Empty<string>() : new[] { Error };
    public void SetError(string? error)
    {
        Error = error;
        OnPropertyChanged(nameof(HasErrors));
        ErrorsChanged?.Invoke(this, new(nameof(Text)));
    }
    partial void OnTextChanged(string value) => UpdateChanged();
    partial void OnIsOnChanged(bool value) => UpdateChanged();
    partial void OnSelectedChoiceChanged(string? value) => UpdateChanged();
    private void UpdateChanged() => IsChanged = !TryRead(out object? value) || !Equals(value, _defaultValue);

    private static string FormatBytes(long bytes)
    {
        // Use integral binary units so editable defaults never lose bytes through rounding.
        string[] units = ["B", "KiB", "MiB", "GiB"];
        int unit = 0;
        while (bytes != 0 && bytes % 1024 == 0 && unit < units.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{bytes} {units[unit]}");
    }

    public bool TryRead(out object? value)
    {
        if (_defaultValue is bool) { value = IsOn; return true; }
        if (_defaultValue is SyncMode) { bool valid = Enum.TryParse(SelectedChoice, out SyncMode sync) && Enum.IsDefined(sync); value = sync; return valid; }
        if (_defaultValue is BlockCompression) { bool valid = Enum.TryParse(SelectedChoice, out BlockCompression compression) && Enum.IsDefined(compression); value = compression; return valid; }
        if (_defaultValue is string) { value = Text; return true; }
        string input = Text.Trim();
        decimal multiplier = 1;
        string[] suffixes = Kind == OptionFieldKind.Bytes ? ["GiB", "MiB", "KiB", "B"] : Kind == OptionFieldKind.Duration ? ["ms", "s"] : [];
        foreach (string suffix in suffixes)
        {
            if (!input.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { continue; }
            multiplier = suffix switch { "GiB" => 1073741824, "MiB" => 1048576, "KiB" => 1024, "s" => 1000, _ => 1 };
            input = input[..^suffix.Length].Trim();
            break;
        }
        value = null;
        if (!decimal.TryParse(input, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number)) { return false; }
        try
        {
            decimal scaled = checked(number * multiplier);
            if (_defaultValue is TimeSpan) { value = TimeSpan.FromMilliseconds((double)scaled); return true; }
            if (scaled != decimal.Truncate(scaled)) { return false; }
            value = _defaultValue is int ? (object)checked((int)scaled) : checked((long)scaled);
            return true;
        }
        catch (Exception error) when (error is OverflowException or ArgumentException) { return false; }
    }
}
