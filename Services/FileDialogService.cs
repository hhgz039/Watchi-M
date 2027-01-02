using System.Windows;
using Microsoft.Win32;
using Application = System.Windows.Application;

namespace WatchiM.Services;

/// <summary>
/// Provides native Windows file and folder picker dialogs for WPF.
/// </summary>
public sealed class FileDialogService
{
    private static Window? ResolveOwner()
    {
        Window? main = Application.Current?.MainWindow;
        return main is { IsVisible: true } ? main : null;
    }

    public string[]? PickAudioFiles()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = LocalizationService.Instance.GetString("StrDlg_PickAudioTitle"),
            Multiselect = true,
            Filter = LocalizationService.Instance.GetString("StrDlg_AudioFilter")
        };

        Window? owner = ResolveOwner();
        bool? ok = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return ok == true ? dialog.FileNames : null;
    }

    public string? PickFolder()
        => PickFolder(LocalizationService.Instance.GetString("StrDlg_PickMusicFolder"));

    public string? PickFolder(string title, string? initialDirectory = null)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = title,
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(initialDirectory) && System.IO.Directory.Exists(initialDirectory))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        Window? owner = ResolveOwner();
        bool? ok = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return ok == true ? dialog.FolderName : null;
    }

    public string? PickLrcFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = LocalizationService.Instance.GetString("StrDlg_PickLrcTitle"),
            Multiselect = false,
            Filter = LocalizationService.Instance.GetString("StrDlg_LrcFilter")
        };

        Window? owner = ResolveOwner();
        bool? ok = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return ok == true ? dialog.FileName : null;
    }
}
