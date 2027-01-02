using CommunityToolkit.Mvvm.ComponentModel;
using WatchiM.Services;

namespace WatchiM.Models;

/// <summary>
/// Stable dropdown choice item whose displayed Label updates in place on LanguageChanged
/// without replacing the ItemsSource collection or resetting ComboBox.SelectedValue.
/// </summary>
public sealed partial class LocalizedChoice<T> : ObservableObject
{
    public T Value { get; }
    private readonly string _resourceKey;

    [ObservableProperty]
    private string _label;

    public LocalizedChoice(T value, string resourceKey)
    {
        Value = value;
        _resourceKey = resourceKey;
        _label = LocalizationService.Instance.GetString(resourceKey);
    }

    public LocalizedChoice(T value, string literalLabel, bool isLiteral)
    {
        Value = value;
        _resourceKey = string.Empty;
        _label = literalLabel;
    }

    public void RefreshLabel()
    {
        if (!string.IsNullOrEmpty(_resourceKey))
        {
            Label = LocalizationService.Instance.GetString(_resourceKey);
        }
    }

    public override string ToString() => Label;
}
