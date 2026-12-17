using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MomentFinder.App.ViewModels;

namespace MomentFinder.App.Views;

/// <summary>What MomentFinder does in the background: now, next (each with its own Pause) and before.</summary>
public partial class ActivityPanel : UserControl, IOverlayPanel
{
    public ActivityPanel() => InitializeComponent();

    public event Action? Closed;
    private bool _closed;
    private readonly ActivityViewModel? _vm;

    /// <param name="jobs">Opened for the uploads and changes in the cloud (Show, See why): their list is brought into sight.</param>
    public ActivityPanel(ActivityViewModel vm, bool jobs = false) : this()
    {
        _vm = vm;
        DataContext = vm;
        vm.Watch(true);
        _ = vm.Jobs.ReloadAsync();
        if (jobs) Dispatcher.UIThread.Post(() => JobsSection.BringIntoView(), DispatcherPriority.Loaded);
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _vm?.Watch(false);
        Closed?.Invoke();
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
