using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using MomentFinder.App.ViewModels;
using MomentFinder.Library;

namespace MomentFinder.App.Views;

/// <summary>Download in the grid, the panel and the player: where to, then the downloads go on in the background.</summary>
public static class DownloadAsk
{
    /// <summary>One item: a file to save as (its own name offered). More: a folder, each under its own name.</summary>
    public static async Task AskAsync(Window owner, DownloadsViewModel downloads, IReadOnlyList<MediaItem> items)
    {
        if (items.Count == 0)
        {
            await Dialogs.InfoAsync(owner, "Download", "Select the photos and videos to download first (click them, Ctrl+click for more).");
            return;
        }
        var storage = owner.StorageProvider;
        var start = downloads.LastFolder is { } last && Directory.Exists(last)
            ? await storage.TryGetFolderFromPathAsync(last)
            : await storage.TryGetWellKnownFolderAsync(WellKnownFolder.Downloads);
        if (items.Count == 1)
        {
            var name = items[0].FileName;
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"Download {name}",
                SuggestedFileName = name,
                SuggestedStartLocation = start,
                DefaultExtension = Path.GetExtension(name).TrimStart('.'),
                ShowOverwritePrompt = true,
            });
            if (file?.TryGetLocalPath() is { } path) downloads.AddAs(items[0], path);
            return;
        }
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = $"Download {items.Count:N0} photos and videos to",
            SuggestedStartLocation = start,
        });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } folder) downloads.Add(items, folder);
    }

    /// <summary>The file in its folder, selected (Windows); elsewhere the folder opens.</summary>
    public static async void Show(Window owner, string path)
    {
        try
        {
            if (OperatingSystem.IsWindows() && File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));
                return;
            }
            var folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            if (folder != null && Directory.Exists(folder)) await owner.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder));
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Nothing opens it here: the card says where the files are.
        }
    }
}
