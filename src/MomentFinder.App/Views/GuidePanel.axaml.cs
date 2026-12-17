using Avalonia.Controls;
using Avalonia.Interactivity;
using MomentFinder.App.ViewModels;

namespace MomentFinder.App.Views;

/// <summary>Getting started, step by step, and the everyday tasks: each with Show me, which goes to its place.</summary>
public partial class GuidePanel : UserControl, IOverlayPanel
{
    public GuidePanel() => InitializeComponent();

    public event Action? Closed;
    /// <summary>Show me was clicked: the panel is closed, and the main window goes to the place.</summary>
    public event Action<GuidePlace>? ShowMe;
    private bool _closed;

    public GuidePanel(MainViewModel vm) : this()
    {
        Steps.ItemsSource = vm.GuideSteps();
        Tasks.ItemsSource = vm.GuideTasks();
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        Closed?.Invoke();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void OnShowMe(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not GuideItem item) return;
        Close();
        ShowMe?.Invoke(item.Place);
    }
}
