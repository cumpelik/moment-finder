using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MomentFinder.App.ViewModels;

namespace MomentFinder.App.Views;

/// <summary>
/// The memories show, full screen. Keys: Space pause / go on, Left / Right the one before / the next one,
/// Up / Down volume, M music, F full screen, Esc back. The bars come up when the mouse moves.
/// </summary>
public partial class MemoriesWindow : Window
{
    private readonly DispatcherTimer _hideBars;
    private MemoriesPlayerViewModel? _vm;
    private Point _lastPointer;

    public MemoriesWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        _hideBars = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _hideBars.Tick += (_, _) =>
        {
            if (Overlay.IsPointerOver || TopBar.IsPointerOver) return;
            _hideBars.Stop();
            Overlay.Opacity = 0;
            TopBar.Opacity = 0;
            Root.Cursor = new Cursor(StandardCursorType.None);
        };
        Root.PointerMoved += (_, e) =>
        {
            var p = e.GetPosition(this);
            // Some platforms send a move without a move (when the picture changes).
            if (Math.Abs(p.X - _lastPointer.X) + Math.Abs(p.Y - _lastPointer.Y) < 3) return;
            _lastPointer = p;
            ShowBars();
        };
        FullScreenButton.Click += (_, _) => ToggleFullScreen();
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _vm = DataContext as MemoriesPlayerViewModel;
        if (_vm == null) return;
        if (Screens.ScreenFromWindow(this) is { } screen) _vm.ScreenSize = screen.Bounds.Size;
        _vm.CloseRequested += Close;
        // A video draws into the same bitmap again and again: the image is told to draw it.
        _vm.StageA.FrameUpdated += ImageA.InvalidateVisual;
        _vm.StageB.FrameUpdated += ImageB.InvalidateVisual;
        _vm.Start();
        ShowBars();
        TakeKeyboard();
        // Opened by a click, whose release activates the window it was opened from again: once more later.
        DispatcherTimer.RunOnce(TakeKeyboard, TimeSpan.FromMilliseconds(350));
    }

    protected override void OnClosed(EventArgs e)
    {
        _hideBars.Stop();
        if (_vm != null)
        {
            _vm.CloseRequested -= Close;
            _vm.StageA.FrameUpdated -= ImageA.InvalidateVisual;
            _vm.StageB.FrameUpdated -= ImageB.InvalidateVisual;
        }
        base.OnClosed(e);
    }

    private void TakeKeyboard()
    {
        if (!IsVisible) return;
        Activate();
        Root.Focus();
    }

    private void ShowBars()
    {
        Overlay.Opacity = 1;
        TopBar.Opacity = 1;
        Root.Cursor = Cursor.Default;
        _hideBars.Stop();
        _hideBars.Start();
    }

    private void ToggleFullScreen() =>
        WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen;

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.F or Key.F11: ToggleFullScreen(); break;
            case Key.Space: _vm.TogglePause(); ShowBars(); break;
            case Key.Right: _vm.Next(); break;
            case Key.Left: _vm.Previous(); break;
            case Key.M when _vm.HasMusic: _vm.MusicOn = !_vm.MusicOn; ShowBars(); break;
            case Key.Up: _vm.ChangeVolume(5); ShowBars(); break;
            case Key.Down: _vm.ChangeVolume(-5); ShowBars(); break;
            default: return;
        }
        e.Handled = true;
    }
}
