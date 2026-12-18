using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MomentFinder.App.ViewModels;

namespace MomentFinder.App.Views;

/// <summary>
/// Memories: who, where, when and how much on top, and under it what that gives as pictures in the order they
/// play. A page in place of the photos, chosen on the left or opened for a person or a folder from their tabs.
/// </summary>
public partial class MemoriesPanel : UserControl
{
    public MemoriesPanel() => InitializeComponent();

    public MemoriesPanel(MemoriesViewModel vm) : this()
    {
        DataContext = vm;
        vm.Movies.OpenRequested += OnOpenMovie;
    }

    /// <summary>A finished video in the system's player, or its folder in the file manager.</summary>
    private async void OnOpenMovie(string file, bool play)
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            if (play && File.Exists(file)) await top.Launcher.LaunchFileInfoAsync(new FileInfo(file));
            else if (Path.GetDirectoryName(file) is { } folder && Directory.Exists(folder)) await top.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder));
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Nothing on this system opens it: the card says where the file is.
        }
    }

    private async void OnChooseMusic(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (await ChooseFolderAsync("The folder with your music") is { } folder && DataContext is MemoriesViewModel vm) vm.MusicFolder = folder;
    }

    private async void OnChooseMoviesFolder(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (await ChooseFolderAsync("The folder the videos are saved to") is { } folder && DataContext is MemoriesViewModel vm) vm.MoviesFolder = folder;
    }

    private async Task<string?> ChooseFolderAsync(string title)
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return null;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new Avalonia.Platform.Storage.FolderPickerOpenOptions { Title = title });
        return folders.Count > 0 ? Avalonia.Platform.Storage.StorageProviderExtensions.TryGetLocalPath(folders[0]) : null;
    }

    /// <summary>Somebody picked in the list: added to the chosen ones, and the list is back to choosing nobody.</summary>
    private void OnAddPerson(object? sender, SelectionChangedEventArgs e)
    {
        if (AddBox.SelectedItem is not MemoriesPerson person) return;
        Dispatcher.UIThread.Post(() =>
        {
            AddBox.SelectedItem = null;
            (DataContext as MemoriesViewModel)?.AddPerson(person);
        });
    }

    /// <summary>A shot came on screen: its picture is loaded.</summary>
    private void OnShotPrepared(object? sender, ItemsRepeaterElementPreparedEventArgs e)
    {
        if (e.Element.DataContext is ShotTile shot && DataContext is MemoriesViewModel vm) shot.Tile.Realize(vm.Thumbnails);
    }

    private void OnShotClearing(object? sender, ItemsRepeaterElementClearingEventArgs e) =>
        (e.Element.DataContext as ShotTile)?.Tile.Unrealize();
}
