using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Material.Icons;
using Material.Icons.Avalonia;

namespace MomentFinder.App.Views;

/// <summary>A button of the ribbon: a big icon with its name under it, so nothing has to be guessed from an icon alone.</summary>
public class RibbonButton : Button
{
    public static readonly StyledProperty<MaterialIconKind> IconProperty = AvaloniaProperty.Register<RibbonButton, MaterialIconKind>(nameof(Icon));
    public static readonly StyledProperty<string> TextProperty = AvaloniaProperty.Register<RibbonButton, string>(nameof(Text), "");

    public MaterialIconKind Icon { get => GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public string Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    protected override Type StyleKeyOverride => typeof(Button);

    public RibbonButton()
    {
        Classes.Add("rb");
        Content = RibbonFace.Make(this, IconProperty, TextProperty);
    }
}

/// <summary>A ribbon button that stays on (Upload, Tree, Who is who): looks pressed while it is on.</summary>
public class RibbonToggle : ToggleButton
{
    public static readonly StyledProperty<MaterialIconKind> IconProperty = RibbonButton.IconProperty.AddOwner<RibbonToggle>();
    public static readonly StyledProperty<string> TextProperty = RibbonButton.TextProperty.AddOwner<RibbonToggle>();

    public MaterialIconKind Icon { get => GetValue(IconProperty); set => SetValue(IconProperty, value); }
    public string Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    protected override Type StyleKeyOverride => typeof(ToggleButton);

    public RibbonToggle()
    {
        Classes.Add("rb");
        Content = RibbonFace.Make(this, IconProperty, TextProperty);
    }
}

internal static class RibbonFace
{
    public static Control Make(Control owner, AvaloniaProperty icon, AvaloniaProperty text)
    {
        var image = new MaterialIcon { Width = 22, Height = 22, HorizontalAlignment = HorizontalAlignment.Center };
        image.Bind(MaterialIcon.KindProperty, owner.GetObservable(icon));
        // Two short lines at most: a long name wraps instead of making the button wide.
        var label = new TextBlock
        {
            FontSize = 12, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap, MaxWidth = 92, MaxLines = 2,
        };
        label.Bind(TextBlock.TextProperty, owner.GetObservable(text));
        return new StackPanel { Spacing = 3, Children = { image, label } };
    }
}
