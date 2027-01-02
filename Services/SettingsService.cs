using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using WatchiM.Models;
using Screen = System.Windows.Forms.Screen;

namespace WatchiM.Services;

/// <summary>
/// Persists application settings atomically to JSON with backup recovery and validates window coordinates.
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _settingsDir;
    private readonly string _settingsPath;
    private readonly string _backupPath;
    private readonly SemaphoreSlim _saveLock = new(1, 1);

    public string? LastLoadWarning { get; private set; }

    public SettingsService()
    {
        string appData = string.Empty;
        try { appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData); } catch { }
        if (string.IsNullOrWhiteSpace(appData))
        {
            appData = Path.GetTempPath();
        }

        _settingsDir = Path.Combine(appData, "Watchi M");
        _settingsPath = Path.Combine(_settingsDir, "settings.json");
        _backupPath = Path.Combine(_settingsDir, "settings.json.bak");
    }

    public AppSettings Load()
    {
        LastLoadWarning = null;
        if (!File.Exists(_settingsPath))
        {
            if (File.Exists(_backupPath) && TryDeserialize(_backupPath, out AppSettings? fromBak))
            {
                LastLoadWarning = "StrSettings_MissingBackupRestored";
                return Sanitize(fromBak);
            }
            return Sanitize(new AppSettings());
        }

        if (TryDeserialize(_settingsPath, out AppSettings? loaded))
        {
            return Sanitize(loaded);
        }

        // Preserve corrupted config before attempting backup restoration.
        try
        {
            string corruptBackup = Path.Combine(_settingsDir, $"settings.json.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}");
            File.Move(_settingsPath, corruptBackup, overwrite: true);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[SettingsService] Failed to archive corrupted settings: {ex.Message}");
        }

        if (File.Exists(_backupPath) && TryDeserialize(_backupPath, out AppSettings? recovered))
        {
            LastLoadWarning = "StrSettings_CorruptBackupRestored";
            return Sanitize(recovered);
        }

        LastLoadWarning = "StrSettings_CorruptReset";
        return Sanitize(new AppSettings());
    }

    private static bool TryDeserialize(string path, out AppSettings? result)
    {
        result = null;
        try
        {
            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
                return false;

            result = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return result != null;
        }
        catch
        {
            return false;
        }
    }

    private static AppSettings Sanitize(AppSettings? settings)
    {
        settings ??= new AppSettings();
        settings.PlaylistPaths ??= [];
        settings.PlaylistPaths = settings.PlaylistPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        settings.LibraryFolders ??= [];
        settings.LibraryFolders = settings.LibraryFolders.Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
        settings.CustomEqualizerPresets ??= [];

        if (settings.EqualizerGains == null || settings.EqualizerGains.Length != 10)
        {
            settings.EqualizerGains = new double[10];
        }
        else
        {
            for (int i = 0; i < 10; i++)
            {
                settings.EqualizerGains[i] = SanitizeFinite(settings.EqualizerGains[i], 0.0, -12.0, 12.0, allowNegative: true);
            }
        }

        var sanitizedCustomPresets = new List<CustomEqualizerPresetData>();
        var seenPresetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in settings.CustomEqualizerPresets)
        {
            if (preset == null || string.IsNullOrWhiteSpace(preset.Name))
                continue;

            string trimmedName = preset.Name.Trim();
            if (!seenPresetNames.Add(trimmedName))
                continue;

            var cleanGains = new double[10];
            if (preset.Gains != null)
            {
                for (int i = 0; i < 10 && i < preset.Gains.Length; i++)
                {
                    cleanGains[i] = SanitizeFinite(preset.Gains[i], 0.0, -12.0, 12.0, allowNegative: true);
                }
            }

            sanitizedCustomPresets.Add(new CustomEqualizerPresetData
            {
                Name = trimmedName,
                Gains = cleanGains
            });
        }

        settings.CustomEqualizerPresets = sanitizedCustomPresets;
        if (settings.ActiveEqualizerPresetName != null)
        {
            settings.ActiveEqualizerPresetName = settings.ActiveEqualizerPresetName.Trim();
        }

        settings.Volume = SanitizeFinite(settings.Volume, 0.8, 0.0, 1.0);
        settings.CrossfadeSeconds = SanitizeFinite(settings.CrossfadeSeconds, 0.0, 0.0, 12.0);
        settings.VinylSecondsPerRevolution = SanitizeFinite(settings.VinylSecondsPerRevolution, 8.0, 4.0, 16.0);
        settings.PlayerScale = SanitizeFinite(settings.PlayerScale, 1.0, 0.65, 1.60);
        settings.PlayerFontSize = SanitizeFinite(settings.PlayerFontSize, 22.0, 16.0, 32.0);
        settings.LyricLineSpacing = SanitizeFinite(settings.LyricLineSpacing, 5.0, 0.0, 18.0);
        settings.Lyrics3DAngle = SanitizeFinite(settings.Lyrics3DAngle, 38.0, -45.0, 65.0, allowNegative: true);
        settings.LyricOutlineStrength = SanitizeFinite(settings.LyricOutlineStrength, 12.0, 0.0, 100.0);
        settings.LibraryWidth = SanitizeFinite(settings.LibraryWidth, 900.0, 780.0, 1800.0);
        settings.LibraryHeight = SanitizeFinite(settings.LibraryHeight, 580.0, 520.0, 1200.0);
        settings.LibraryFontSize = SanitizeFinite(settings.LibraryFontSize, 13.0, 11.0, 18.0);
        settings.GlassOpacityPercent = SanitizeFinite(settings.GlassOpacityPercent, 70.0, 35.0, 100.0);
        settings.Language = AppLanguage.Normalize(settings.Language);

        if (!Enum.IsDefined(settings.PlaybackMode))
            settings.PlaybackMode = PlaybackMode.ListLoop;
        if (!Enum.IsDefined(settings.LyricDisplayMode))
            settings.LyricDisplayMode = LyricDisplayMode.Classic;
        if (settings.Is3DLyricsEnabled && settings.LyricDisplayMode == LyricDisplayMode.Classic)
            settings.LyricDisplayMode = LyricDisplayMode.UltraTilt3D;
        if (!Enum.IsDefined(settings.VinylSpindleMode))
            settings.VinylSpindleMode = VinylSpindleMode.FrostedCap;
        if (!Enum.IsDefined(settings.VinylDisplayMode))
            settings.VinylDisplayMode = VinylDisplayMode.Classic;
        if (!Enum.IsDefined(settings.PlayerModelKind))
            settings.PlayerModelKind = PlayerModelKind.DaFeiYu;
        if (!Enum.IsDefined(settings.LibrarySortMode))
            settings.LibrarySortMode = LibrarySortMode.AddedDate;
        if (!Enum.IsDefined(settings.LibraryLayoutMode))
            settings.LibraryLayoutMode = LibraryLayoutMode.TwoColumn;
        if (!Enum.IsDefined(settings.PerformanceMode))
            settings.PerformanceMode = PerformanceMode.Auto;

        return settings;
    }

    private static double SanitizeFinite(double value, double fallback, double min, double max, bool allowNegative = false)
    {
        if (!double.IsFinite(value))
            return fallback;
        if (!allowNegative && value < 0)
            return fallback;
        if (min > 0 && value <= 0)
            return fallback;
        return Math.Clamp(value, min, max);
    }

    public void Save(AppSettings settings)
    {
        string json;
        try
        {
            json = JsonSerializer.Serialize(settings, JsonOptions);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[SettingsService] Serialize failed: {ex.Message}");
            return;
        }

        _saveLock.Wait();
        try
        {
            WriteAtomicSettings(json);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[SettingsService] Save failed: {ex.Message}");
        }
        finally
        {
            _saveLock.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings)
    {
        string json;
        try
        {
            json = JsonSerializer.Serialize(settings, JsonOptions);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[SettingsService] Serialize failed: {ex.Message}");
            return;
        }

        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await WriteAtomicSettingsAsync(json).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[SettingsService] SaveAsync failed: {ex.Message}");
        }
        finally
        {
            _saveLock.Release();
        }
    }

    private void WriteAtomicSettings(string json)
    {
        Directory.CreateDirectory(_settingsDir);
        string tmp = _settingsPath + ".tmp";
        File.WriteAllText(tmp, json);
        if (File.Exists(_settingsPath))
        {
            File.Copy(_settingsPath, _backupPath, overwrite: true);
        }
        File.Move(tmp, _settingsPath, overwrite: true);
    }

    private async Task WriteAtomicSettingsAsync(string json)
    {
        Directory.CreateDirectory(_settingsDir);
        string tmp = _settingsPath + ".tmp";
        await File.WriteAllTextAsync(tmp, json).ConfigureAwait(false);
        if (File.Exists(_settingsPath))
        {
            File.Copy(_settingsPath, _backupPath, overwrite: true);
        }
        File.Move(tmp, _settingsPath, overwrite: true);
    }

    public static (double Left, double Top) EnsureWithinWorkArea(
        double? savedLeft,
        double? savedTop,
        double windowWidth,
        double windowHeight)
    {
        double safeW = double.IsFinite(windowWidth) && windowWidth > 0 ? windowWidth : 800.0;
        double safeH = double.IsFinite(windowHeight) && windowHeight > 0 ? windowHeight : 320.0;

        if (savedLeft.HasValue && savedTop.HasValue &&
            double.IsFinite(savedLeft.Value) && double.IsFinite(savedTop.Value))
        {
            var candidate = new Rect(savedLeft.Value, savedTop.Value, safeW, safeH);
            double vLeft = SystemParameters.VirtualScreenLeft;
            double vTop = SystemParameters.VirtualScreenTop;
            double vWidth = Math.Max(safeW, SystemParameters.VirtualScreenWidth);
            double vHeight = Math.Max(safeH, SystemParameters.VirtualScreenHeight);
            var virtualBounds = new Rect(vLeft, vTop, vWidth, vHeight);

            if (virtualBounds.IntersectsWith(candidate))
            {
                double minX = vLeft - safeW * 0.35;
                double maxX = Math.Max(minX, vLeft + vWidth - safeW * 0.65);
                double minY = vTop;
                double maxY = Math.Max(minY, vTop + vHeight - Math.Min(safeH, vHeight) * 0.65);
                return (Math.Clamp(savedLeft.Value, minX, maxX), Math.Clamp(savedTop.Value, minY, maxY));
            }
        }

        // Default: gracefully centered horizontally, slightly above center vertically on primary work area.
        Rect primary = SystemParameters.WorkArea;
        double left = primary.Left + Math.Max(0, (primary.Width - safeW) * 0.5);
        double top = primary.Top + Math.Max(0, (primary.Height - safeH) * 0.42);
        return (left, top);
    }
}
