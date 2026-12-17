using Avalonia;
using Avalonia.Controls;

namespace MomentFinder.App.Views;

/// <summary>
/// The notes above the photos: only the first one in sight shows (they are ordered by how much they matter),
/// the others wait behind a "+2 more" so the photos do not slide down. ShowAll stacks them all.
/// </summary>
public class OneAtATimePanel : Panel
{
    public static readonly StyledProperty<bool> ShowAllProperty = AvaloniaProperty.Register<OneAtATimePanel, bool>(nameof(ShowAll));
    public static readonly DirectProperty<OneAtATimePanel, int> WaitingProperty =
        AvaloniaProperty.RegisterDirect<OneAtATimePanel, int>(nameof(Waiting), p => p.Waiting);

    public bool ShowAll { get => GetValue(ShowAllProperty); set => SetValue(ShowAllProperty, value); }

    public static readonly DirectProperty<OneAtATimePanel, bool> HasWaitingProperty =
        AvaloniaProperty.RegisterDirect<OneAtATimePanel, bool>(nameof(HasWaiting), p => p.HasWaiting);

    private int _waiting;
    /// <summary>How many more there are than the first one.</summary>
    public int Waiting { get => _waiting; private set => SetAndRaise(WaitingProperty, ref _waiting, value); }

    private bool _hasWaiting;
    public bool HasWaiting { get => _hasWaiting; private set => SetAndRaise(HasWaitingProperty, ref _hasWaiting, value); }

    static OneAtATimePanel() => AffectsMeasure<OneAtATimePanel>(ShowAllProperty);

    public OneAtATimePanel() => ClipToBounds = true;

    private List<Control> Shown() => Children.Where(c => c.IsVisible).ToList();

    protected override Size MeasureOverride(Size availableSize)
    {
        var shown = Shown();
        var all = ShowAll;
        double width = 0, height = 0;
        foreach (var (child, i) in shown.Select((c, i) => (c, i)))
        {
            child.Measure(availableSize.WithHeight(double.PositiveInfinity));
            if (!all && i > 0) continue;
            width = Math.Max(width, child.DesiredSize.Width);
            height += child.DesiredSize.Height;
        }
        Waiting = Math.Max(0, shown.Count - 1);
        HasWaiting = Waiting > 0;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var shown = Shown();
        var all = ShowAll;
        double y = 0;
        foreach (var (child, i) in shown.Select((c, i) => (c, i)))
        {
            // The ones waiting are laid out below the edge, where the clip hides them.
            if (!all && i > 0)
            {
                child.Arrange(new Rect(0, finalSize.Height + 1, finalSize.Width, child.DesiredSize.Height));
                continue;
            }
            child.Arrange(new Rect(0, y, finalSize.Width, child.DesiredSize.Height));
            y += child.DesiredSize.Height;
        }
        return finalSize;
    }

    /// <summary>A note that comes or goes changes which one shows.</summary>
    protected override void ChildrenChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        base.ChildrenChanged(sender, e);
        foreach (var child in e.NewItems?.OfType<Control>() ?? [])
            child.PropertyChanged += (_, args) => { if (args.Property == IsVisibleProperty) InvalidateMeasure(); };
    }
}
