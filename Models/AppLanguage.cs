namespace WatchiM.Models;

/// <summary>
/// Supported UI language codes persisted in AppSettings.Language.
/// Display names stay in their native script so users can always switch back easily.
/// </summary>
public static class AppLanguage
{
    public const string ZhCN = "zh-CN";
    public const string EnUS = "en-US";
    public const string JaJP = "ja-JP";
    public const string KoKR = "ko-KR";

    public static readonly IReadOnlyList<string> SupportedCodes = [ZhCN, EnUS, JaJP, KoKR];

    public static string Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return ZhCN;

        string trimmed = code.Trim();
        if (trimmed.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            return EnUS;
        if (trimmed.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
            return JaJP;
        if (trimmed.StartsWith("ko", StringComparison.OrdinalIgnoreCase))
            return KoKR;

        return ZhCN;
    }

    public static string GetNativeName(string? code) => Normalize(code) switch
    {
        EnUS => "English",
        JaJP => "日本語",
        KoKR => "한국어",
        _ => "简体中文"
    };
}
