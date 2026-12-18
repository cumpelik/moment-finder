using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace MomentFinder.App.Services;

/// <summary>
/// The picture a movie opens with: its title and when it is from, in white on a picture of the movie itself
/// (its first shot, blurred and darkened) or on black. Drawn by the application, so it has its font.
/// </summary>
public static class MovieTitle
{
    /// <summary>Drawn at the size of the movie's frame and saved at twice that: it is zoomed on slowly like a photo.</summary>
    private const int Width = 1920, Height = 1080, Scale = 2;

    /// <summary>Must be called on the window's thread. background: a picture file to put behind the words, or null.</summary>
    public static void Save(string title, string when, string? background, string outPng)
    {
        var words = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Spacing = 18, Margin = new Thickness(160, 0) };
        if (title.Length > 0)
            words.Children.Add(new TextBlock
            {
                Text = title, FontSize = 104, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center,
            });
        if (when.Length > 0)
            words.Children.Add(new TextBlock
            {
                Text = when, FontSize = 52, Foreground = new SolidColorBrush(Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF)), TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
        var root = new Panel { Width = Width, Height = Height, Background = Brushes.Black };
        Bitmap? picture = null;
        try
        {
            if (background != null && File.Exists(background))
            {
                picture = new Bitmap(background);
                root.Children.Add(new Image { Source = picture, Stretch = Stretch.UniformToFill, Effect = new BlurEffect { Radius = 28 } });
                root.Children.Add(new Border { Background = new SolidColorBrush(Color.FromArgb(0x8C, 0, 0, 0)) });
            }
        }
        catch (Exception)
        {
            // A picture that does not open: the words stand on black.
        }
        root.Children.Add(words);
        root.Measure(new Size(Width, Height));
        root.Arrange(new Rect(0, 0, Width, Height));
        using var target = new RenderTargetBitmap(new PixelSize(Width * Scale, Height * Scale), new Vector(96 * Scale, 96 * Scale));
        target.Render(root);
        Directory.CreateDirectory(Path.GetDirectoryName(outPng)!);
        target.Save(outPng);
        picture?.Dispose();
    }
}
