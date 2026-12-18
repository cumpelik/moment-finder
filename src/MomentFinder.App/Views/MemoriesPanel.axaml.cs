using Avalonia.Controls;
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

    public MemoriesPanel(MemoriesViewModel vm) : this() => DataContext = vm;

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
