using CommunityToolkit.Mvvm.ComponentModel;
using Remote.UI.Resources;

namespace Remote.UI.ViewModels.Sessions;

public sealed partial class SshMonitorMeterViewModel : LocalizedObservableObject
{
    private readonly string _labelResourceKey;

    public SshMonitorMeterViewModel(string labelResourceKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(labelResourceKey);
        _labelResourceKey = labelResourceKey;
    }

    public string Label => Resources.Strings.Get(_labelResourceKey);

    [ObservableProperty]
    private double _value;

    private LocalizedMessage? _detailMessage;
    private string _detailText = string.Empty;
    private LocalizedMessage? _placeholderMessage;
    private string _placeholderText = string.Empty;

    [ObservableProperty]
    private bool _isValueVisible;

    [ObservableProperty]
    private bool _isPlaceholderVisible;

    public string Detail => _detailMessage?.Text ?? _detailText;

    public string Placeholder => _placeholderMessage?.Text ?? _placeholderText;

    public void Update(double value, string detail)
    {
        Value = Math.Clamp(value, 0, 100);
        SetDetail(null, detail);
        SetPlaceholder(null, string.Empty);
        IsValueVisible = true;
        IsPlaceholderVisible = false;
    }

    public void Update(double value, LocalizedMessage detail)
    {
        Value = Math.Clamp(value, 0, 100);
        SetDetail(detail, string.Empty);
        SetPlaceholder(null, string.Empty);
        IsValueVisible = true;
        IsPlaceholderVisible = false;
    }

    public void ShowPlaceholder(string placeholder, string? detail = null)
    {
        Value = 0;
        SetDetail(null, detail ?? string.Empty);
        SetPlaceholder(null, placeholder);
        IsValueVisible = false;
        IsPlaceholderVisible = true;
    }

    public void ShowPlaceholder(
        LocalizedMessage placeholder,
        LocalizedMessage? detail = null)
    {
        Value = 0;
        SetDetail(detail, string.Empty);
        SetPlaceholder(placeholder, string.Empty);
        IsValueVisible = false;
        IsPlaceholderVisible = true;
    }

    protected override void RefreshLocalizedProperties()
    {
        base.RefreshLocalizedProperties();
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(Placeholder));
    }

    private void SetDetail(LocalizedMessage? message, string text)
    {
        _detailMessage = message;
        _detailText = text;
        OnPropertyChanged(nameof(Detail));
    }

    private void SetPlaceholder(LocalizedMessage? message, string text)
    {
        _placeholderMessage = message;
        _placeholderText = text;
        OnPropertyChanged(nameof(Placeholder));
    }
}
