using System.Windows;
using WatchiM.Models;
using Application = System.Windows.Application;

namespace WatchiM.Services;

/// <summary>
/// Hot-swappable localization service backed by XAML ResourceDictionaries (zh-CN / en-US / ja-JP / ko-KR).
/// Replaces the active language dictionary inside Application.Current.Resources.MergedDictionaries
/// so all {DynamicResource Str...} bindings update immediately without restarting Watchi M.
/// </summary>
public sealed class LocalizationService
{
    private static readonly Lazy<LocalizationService> LazyInstance = new(() => new LocalizationService());
    public static LocalizationService Instance => LazyInstance.Value;

    private readonly object _sync = new();
    private ResourceDictionary? _fallbackDictionary;
    private ResourceDictionary? _activeDictionary;
    private string _currentLanguage = AppLanguage.ZhCN;

    public string CurrentLanguage
    {
        get
        {
            lock (_sync)
            {
                return _currentLanguage;
            }
        }
    }

    public event EventHandler? LanguageChanged;

    private LocalizationService()
    {
    }

    public void SetLanguage(string? languageCode, bool notifyIfUnchanged = false)
    {
        string normalized = AppLanguage.Normalize(languageCode);
        bool changed;

        lock (_sync)
        {
            changed = !string.Equals(_currentLanguage, normalized, StringComparison.Ordinal);
            _currentLanguage = normalized;
            _fallbackDictionary ??= LoadDictionary(AppLanguage.ZhCN);
        }

        if (!changed && !notifyIfUnchanged && _activeDictionary != null)
            return;

        ResourceDictionary newDict = normalized == AppLanguage.ZhCN
            ? LoadDictionary(AppLanguage.ZhCN)
            : LoadDictionary(normalized);

        Application? app = Application.Current;
        if (app != null)
        {
            if (app.Dispatcher.CheckAccess())
            {
                SwapDictionary(app, newDict);
            }
            else
            {
                app.Dispatcher.Invoke(() => SwapDictionary(app, newDict));
            }
        }
        else
        {
            lock (_sync)
            {
                _activeDictionary = newDict;
            }
        }

        if (changed || notifyIfUnchanged)
        {
            if (app != null && !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.BeginInvoke(() => LanguageChanged?.Invoke(this, EventArgs.Empty));
            }
            else
            {
                LanguageChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public string GetString(string key, string? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(key))
            return fallback ?? string.Empty;

        lock (_sync)
        {
            if (_activeDictionary != null && _activeDictionary.Contains(key) && _activeDictionary[key] is string activeVal)
                return activeVal;

            if (_fallbackDictionary != null && _fallbackDictionary.Contains(key) && _fallbackDictionary[key] is string fbVal)
                return fbVal;
        }

        // Lazy fallback lookup if called before SetLanguage
        Application? app = Application.Current;
        if (app?.Resources != null && app.Resources.Contains(key) && app.Resources[key] is string appVal)
            return appVal;

        return fallback ?? key;
    }

    public string Format(string key, params object[] args)
    {
        string template = GetString(key);
        if (args.Length == 0)
            return template;

        try
        {
            return string.Format(template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    private void SwapDictionary(Application app, ResourceDictionary newDict)
    {
        var merged = app.Resources.MergedDictionaries;
        ResourceDictionary? previous;
        lock (_sync)
        {
            previous = _activeDictionary;
            _activeDictionary = newDict;
        }

        if (previous != null)
        {
            merged.Remove(previous);
        }

        // Insert right after base styles so any dynamic lookup resolves cleanly.
        merged.Add(newDict);
    }

    private static ResourceDictionary LoadDictionary(string code)
    {
        var uri = new Uri($"pack://application:,,,/Views/Languages/Strings.{code}.xaml", UriKind.Absolute);
        return new ResourceDictionary { Source = uri };
    }
}
