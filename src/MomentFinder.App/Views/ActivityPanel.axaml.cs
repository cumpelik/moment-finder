using Avalonia.Controls;
using Avalonia.Threading;
using MomentFinder.App.ViewModels;

namespace MomentFinder.App.Views;

/// <summary>
/// What MomentFinder does in the background: now, next (each with its own Pause) and before. A page in place of the
/// photos, chosen on the left like Who is this; it reads often only while it is shown (MainViewModel says Watch).
/// </summary>
public partial class ActivityPanel : UserControl
{
    public ActivityPanel() => InitializeComponent();

    public ActivityPanel(ActivityViewModel vm) : this() => DataContext = vm;

    /// <summary>Opened for the uploads and changes in the cloud (Show, See why): their list is brought into sight.</summary>
    public void ShowJobs() => Dispatcher.UIThread.Post(() => JobsSection.BringIntoView(), DispatcherPriority.Loaded);

    /// <summary>Opened for everything: from the top.</summary>
    public void ShowTop() => Scroll.Offset = default;
}
