using CommunityToolkit.Mvvm.ComponentModel;

namespace WatchiM.Models;

/// <summary>
/// Named 10-band equalizer preset definition with observable active state.
/// </summary>
public partial class EqualizerPreset : ObservableObject
{
    public string Name { get; }
    public string DisplayName => LocalizeName(Name);
    public IReadOnlyList<double> Gains { get; }
    public bool IsCustom { get; }

    [ObservableProperty]
    private bool _isActive;

    public EqualizerPreset(string name, IReadOnlyList<double> gains, bool isActive = false, bool isCustom = false)
    {
        Name = name;
        Gains = gains.ToArray();
        _isActive = isActive;
        IsCustom = isCustom;
    }

    public void NotifyDisplayNameChanged() => OnPropertyChanged(nameof(DisplayName));

    public static string LocalizeName(string? name) => name switch
    {
        "原声" => Services.LocalizationService.Instance.GetString("StrEq_Original"),
        "重低音" => Services.LocalizationService.Instance.GetString("StrEq_Bass"),
        "人声" => Services.LocalizationService.Instance.GetString("StrEq_Vocal"),
        "清澈" => Services.LocalizationService.Instance.GetString("StrEq_Clear"),
        "影院" => Services.LocalizationService.Instance.GetString("StrEq_Cinema"),
        _ => name ?? string.Empty
    };

    public static IReadOnlyList<EqualizerPreset> CreateDefaults() =>
    [
        new("原声", [0, 0, 0, 0, 0, 0, 0, 0, 0, 0], isActive: true),
        new("重低音", [4.5, 4.0, 2.5, 1.0, -0.5, 0.0, 0.5, 1.0, 1.5, 1.0]),
        new("人声", [-2.5, -1.5, -0.5, 1.5, 3.0, 3.5, 2.5, 1.0, 0.0, -1.0]),
        new("清澈", [-1.0, -0.5, 0.0, 0.0, 0.5, 1.5, 2.5, 3.0, 3.0, 2.0]),
        new("影院", [4.0, 3.0, 1.5, 0.0, -1.5, -0.5, 1.5, 2.5, 3.0, 2.0])
    ];
}

/// <summary>
/// Serializable user-defined 10-band equalizer preset.
/// </summary>
public sealed class CustomEqualizerPresetData
{
    public string Name { get; set; } = string.Empty;
    public double[] Gains { get; set; } = new double[10];
}
