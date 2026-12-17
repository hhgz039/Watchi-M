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
            Title = "选择音频文件",
            Multiselect = true,
            Filter = "音频文件 (*.mp3;*.flac;*.wav;*.ogg;*.opus;*.m4a;*.aac;*.wma;*.aiff;*.aif)|*.mp3;*.flac;*.wav;*.ogg;*.opus;*.m4a;*.aac;*.wma;*.aiff;*.aif|所有文件 (*.*)|*.*"
        };

        Window? owner = ResolveOwner();
        bool? ok = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return ok == true ? dialog.FileNames : null;
    }

    public string? PickFolder()
        => PickFolder("选择音乐文件夹");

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
            Title = "选择歌词文件",
            Multiselect = false,
            Filter = "歌词文件 (*.lrc;*.txt)|*.lrc;*.txt|所有文件 (*.*)|*.*"
        };

        Window? owner = ResolveOwner();
        bool? ok = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return ok == true ? dialog.FileName : null;
    }
}
